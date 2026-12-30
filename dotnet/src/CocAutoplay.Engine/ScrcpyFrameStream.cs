using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using CocAutoplay.Adb;

namespace CocAutoplay.Engine;

/// <summary>
/// Result of probing local <c>ffmpeg</c> and <c>scrcpy-server</c> availability.
/// </summary>
public sealed record ScrcpyAvailability(
    bool IsAvailable,
    string ProviderName,
    string Summary,
    string? FfmpegPath,
    string? ScrcpyServerPath,
    string? MissingReason = null);

/// <summary>
/// Abstraction over a streaming frame producer process for clean test injection.
/// </summary>
public interface IStreamProcess : IDisposable
{
    Stream StandardOutput { get; }
    bool HasExited { get; }
    void KillTree();
}

/// <summary>
/// Options controlling <see cref="ScrcpyFrameStream"/> capture and fallback behavior.
/// </summary>
public sealed record ScrcpyStreamOptions(
    string? FfmpegPath = null,
    string? ScrcpyServerPath = null,
    string? DeviceSerial = null,
    int MaxSize = 860,
    int MaxFps = 15,
    int BitRate = 4_000_000,
    int? ServerPort = null,
    TimeSpan? FrameReadTimeout = null,
    TimeSpan? RestartCooldown = null,
    string AdbPath = "adb");

/// <summary>
/// High-throughput <see cref="IFrameStream"/> reading PNG frames from a streaming process
/// (default: <c>adb exec-out screenrecord</c> piped directly into <c>ffmpeg</c> with
/// <c>CreateNoWindow = true</c>, <c>ArgumentList</c>, zero shell interpolation) into a bounded
/// drop-oldest <see cref="Channel{T}"/> (capacity <c>2</c>), automatically falling back to
/// <see cref="AdbScreencapStream"/> whenever unavailable or interrupted.
/// </summary>
public sealed partial class ScrcpyFrameStream : IFrameStream
{
    public const int DefaultChannelCapacity = 2;
    public const int MaxFrameBytes = 32 * 1024 * 1024;
    public const string ScrcpyProviderName = "scrcpy_h264";
    public const string FallbackProviderName = "adb_screencap";
    public const string AvailableSummary = "scrcpy+ffmpeg available";
    public const string FallbackSummary = "ADB screencap fallback";

    public static readonly TimeSpan DefaultFrameReadTimeout = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan DefaultRestartCooldown = TimeSpan.FromSeconds(15);

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private readonly Lock _sync = new();
    private readonly IFrameStream _fallback;
    private readonly bool _ownsFallback;
    private readonly ScrcpyStreamOptions _options;
    private readonly Func<ScrcpyStreamOptions, CancellationToken, IStreamProcess?> _processFactory;
    private readonly bool _useCustomFactory;
    private readonly TimeSpan _frameReadTimeout;
    private readonly TimeSpan _restartCooldown;
    private readonly Func<double> _clock;
    private readonly Channel<byte[]> _frames;

    private IStreamProcess? _process;
    private CancellationTokenSource? _pumpCts;
    private Task? _pumpTask;
    private bool _usingFallback;
    private string? _lastFallbackReason;
    private double _nextRetryAt = double.NegativeInfinity;
    private bool _disposed;

    public string ProviderName
    {
        get
        {
            lock (_sync)
            {
                return _usingFallback || _process is null ? FallbackProviderName : ScrcpyProviderName;
            }
        }
    }

    public bool IsUsingFallback
    {
        get
        {
            lock (_sync)
            {
                return _usingFallback;
            }
        }
    }

    public string? LastFallbackReason
    {
        get
        {
            lock (_sync)
            {
                return _lastFallbackReason;
            }
        }
    }

    public int BufferedFrameCount => _frames.Reader.Count;
    public int ChannelCapacity { get; }

    public ScrcpyFrameStream(
        AdbDevice device,
        ScrcpyStreamOptions? options = null,
        Func<ScrcpyStreamOptions, CancellationToken, IStreamProcess?>? processFactory = null,
        int channelCapacity = DefaultChannelCapacity,
        Func<double>? clock = null)
        : this(
            fallback: new AdbScreencapStream(device),
            options: (options ?? new ScrcpyStreamOptions()) with
            {
                DeviceSerial = string.IsNullOrWhiteSpace(options?.DeviceSerial) ? device.Serial : options.DeviceSerial,
                ServerPort = options?.ServerPort ?? device.ServerPort,
                AdbPath = string.IsNullOrWhiteSpace(options?.AdbPath) ? device.AdbPath : options.AdbPath,
            },
            processFactory: processFactory,
            channelCapacity: channelCapacity,
            clock: clock,
            ownsFallback: true)
    {
    }

    public ScrcpyFrameStream(
        IFrameStream fallback,
        ScrcpyStreamOptions? options = null,
        Func<ScrcpyStreamOptions, CancellationToken, IStreamProcess?>? processFactory = null,
        int channelCapacity = DefaultChannelCapacity,
        Func<double>? clock = null,
        bool ownsFallback = false)
    {
        ArgumentNullException.ThrowIfNull(fallback);
        if (channelCapacity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(channelCapacity), "Channel capacity must be at least 1.");
        }

        _fallback = fallback;
        _ownsFallback = ownsFallback;
        _options = options ?? new ScrcpyStreamOptions();
        _useCustomFactory = processFactory is not null;
        _processFactory = processFactory ?? StartDefaultProcess;
        _frameReadTimeout = _options.FrameReadTimeout ?? DefaultFrameReadTimeout;
        _restartCooldown = _options.RestartCooldown ?? DefaultRestartCooldown;
        _clock = clock ?? MonotonicSeconds;
        ChannelCapacity = channelCapacity;

        if (_frameReadTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "FrameReadTimeout must be positive.");
        }
        if (_restartCooldown < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "RestartCooldown cannot be negative.");
        }

        _frames = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(channelCapacity)
        {
            SingleWriter = true,
            SingleReader = false,
            FullMode = BoundedChannelFullMode.DropOldest,
        });
    }

    /// <summary>
    /// Safely probes whether both <c>ffmpeg</c> and <c>scrcpy-server</c> are present on disk/PATH.
    /// Never spawns processes or invokes a shell.
    /// </summary>
    public static ScrcpyAvailability ProbeAvailability(
        string? ffmpegPath = null,
        string? scrcpyServerPath = null)
    {
        string? resolvedFfmpeg = ResolveExecutablePath(
            ffmpegPath,
            OperatingSystem.IsWindows() ? ["ffmpeg.exe", "ffmpeg"] : ["ffmpeg"]);

        string? resolvedServer = ResolveScrcpyServerPath(scrcpyServerPath, resolvedFfmpeg);

        if (resolvedFfmpeg is not null && resolvedServer is not null)
        {
            return new ScrcpyAvailability(
                IsAvailable: true,
                ProviderName: ScrcpyProviderName,
                Summary: AvailableSummary,
                FfmpegPath: resolvedFfmpeg,
                ScrcpyServerPath: resolvedServer,
                MissingReason: null);
        }

        List<string> missing = [];
        if (resolvedFfmpeg is null) missing.Add("ffmpeg");
        if (resolvedServer is null) missing.Add("scrcpy-server");

        return new ScrcpyAvailability(
            IsAvailable: false,
            ProviderName: FallbackProviderName,
            Summary: FallbackSummary,
            FfmpegPath: resolvedFfmpeg,
            ScrcpyServerPath: resolvedServer,
            MissingReason: $"Missing {string.Join(" and ", missing)}.");
    }

    /// <summary>
    /// Builds a shell-free <see cref="ProcessStartInfo"/> for <c>adb exec-out screenrecord</c> H.264 streaming.
    /// </summary>
    public static ProcessStartInfo BuildAdbH264StartInfo(ScrcpyStreamOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.DeviceSerial) || !SafeSerialRegex().IsMatch(options.DeviceSerial.Trim()))
        {
            throw new ArgumentException($"Invalid device serial: '{options.DeviceSerial}'.", nameof(options));
        }

        var psi = new ProcessStartInfo
        {
            FileName = string.IsNullOrWhiteSpace(options.AdbPath) ? "adb" : options.AdbPath.Trim(),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        if (options.ServerPort is int port and > 0 and <= 65535)
        {
            psi.ArgumentList.Add("-P");
            psi.ArgumentList.Add(port.ToString(CultureInfo.InvariantCulture));
        }

        var clampedSize = Math.Clamp(options.MaxSize, 160, 4096);
        var clampedBitRate = Math.Clamp(options.BitRate, 100_000, 50_000_000);

        psi.ArgumentList.Add("-s");
        psi.ArgumentList.Add(options.DeviceSerial.Trim());
        psi.ArgumentList.Add("exec-out");
        psi.ArgumentList.Add("screenrecord");
        psi.ArgumentList.Add("--output-format=h264");
        psi.ArgumentList.Add("--bit-rate");
        psi.ArgumentList.Add(clampedBitRate.ToString(CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("--size");
        psi.ArgumentList.Add($"{clampedSize}x{Math.Max(160, (clampedSize * 9) / 16)}");
        psi.ArgumentList.Add("-");
        return psi;
    }

    /// <summary>
    /// Builds a shell-free <see cref="ProcessStartInfo"/> for <c>ffmpeg</c> decoding H.264 stdin into PNG frames.
    /// </summary>
    public static ProcessStartInfo BuildFfmpegStartInfo(string ffmpegPath, ScrcpyStreamOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ffmpegPath);
        ArgumentNullException.ThrowIfNull(options);

        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath.Trim(),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        var fps = Math.Clamp(options.MaxFps, 1, 60);
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("h264");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add("pipe:0");
        psi.ArgumentList.Add("-vf");
        psi.ArgumentList.Add($"fps={fps.ToString(CultureInfo.InvariantCulture)}");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("image2pipe");
        psi.ArgumentList.Add("-vcodec");
        psi.ArgumentList.Add("png");
        psi.ArgumentList.Add("-");
        return psi;
    }

    /// <summary>
    /// Ensures the streaming producer is running when available (no-op if already running or in cooldown).
    /// Returns <c>true</c> if the stream backend is active.
    /// </summary>
    public bool TryStartStream()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_process is not null && _pumpTask is { IsCompleted: false })
            {
                return true;
            }
            if (_clock() < _nextRetryAt)
            {
                return false;
            }
            // Wait to launch a new writer until any previous pump has stopped so SingleWriter stays invariant.
            if (_pumpTask is { IsCompleted: false })
            {
                return false;
            }
        }

        ScrcpyStreamOptions effectiveOptions = _options;
        if (!_useCustomFactory)
        {
            var probe = ProbeAvailability(_options.FfmpegPath, _options.ScrcpyServerPath);
            if (!probe.IsAvailable)
            {
                EnterFallback(probe.MissingReason ?? "scrcpy+ffmpeg unavailable");
                return false;
            }
            effectiveOptions = _options with
            {
                FfmpegPath = probe.FfmpegPath,
                ScrcpyServerPath = probe.ScrcpyServerPath,
            };
        }

        IStreamProcess? started;
        var cts = new CancellationTokenSource();
        try
        {
            started = _processFactory(effectiveOptions, cts.Token);
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        {
            cts.Dispose();
            EnterFallback($"stream launch failed: {ex.Message}");
            return false;
        }

        if (started is null)
        {
            cts.Dispose();
            EnterFallback("stream process factory returned null");
            return false;
        }

        IStreamProcess? previousProcess;
        CancellationTokenSource? previousCts;
        Task? previousTask;

        lock (_sync)
        {
            if (_disposed)
            {
                cts.Dispose();
                SafeKillAndDispose(started);
                return false;
            }

            if (_pumpTask is { IsCompleted: false })
            {
                cts.Dispose();
                SafeKillAndDispose(started);
                return false;
            }

            previousProcess = _process;
            previousCts = _pumpCts;
            previousTask = _pumpTask;

            _process = started;
            _pumpCts = cts;
            _usingFallback = false;
            _lastFallbackReason = null;

            var token = cts.Token;
            _pumpTask = Task.Run(() => RunPumpAsync(started, token), CancellationToken.None);
        }

        DisposeCtsAfterTask(previousCts, previousTask);
        SafeKillAndDispose(previousProcess);
        return true;
    }

    public async Task<byte[]?> ReadFrameAsync(CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
        }
        cancellationToken.ThrowIfCancellationRequested();

        // Fast path: drain already-buffered newest frame immediately.
        if (_frames.Reader.TryRead(out var ready))
        {
            return ready;
        }

        if (!TryStartStream())
        {
            return await _fallback.ReadFrameAsync(cancellationToken).ConfigureAwait(false);
        }

        if (_frames.Reader.TryRead(out var buffered))
        {
            return buffered;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_frameReadTimeout);

        try
        {
            if (await _frames.Reader.WaitToReadAsync(timeoutCts.Token).ConfigureAwait(false) &&
                _frames.Reader.TryRead(out var frame))
            {
                return frame;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            EnterFallback($"stream frame read timed out after {_frameReadTimeout.TotalMilliseconds:F0} ms");
            return await _fallback.ReadFrameAsync(cancellationToken).ConfigureAwait(false);
        }

        // Channel closed or stream dropped.
        EnterFallback("stream ended unexpectedly");
        return await _fallback.ReadFrameAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the next complete PNG frame from <paramref name="stream"/> using strict PNG chunk framing.
    /// Returns <c>null</c> on clean EOF.
    /// </summary>
    public static async Task<byte[]?> ReadNextPngAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        if (!await SeekPngSignatureAsync(stream, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        using var frameBuffer = new MemoryStream(64 * 1024);
        frameBuffer.Write(PngSignature, 0, PngSignature.Length);

        var header = new byte[8];
        while (true)
        {
            if (!await ReadExactAsync(stream, header, cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            uint length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0, 4));
            if (length > MaxFrameBytes || frameBuffer.Length + 12L + length > MaxFrameBytes)
            {
                throw new InvalidDataException($"PNG chunk length {length} exceeds safe frame limit.");
            }

            frameBuffer.Write(header, 0, header.Length);

            var dataPlusCrcLength = checked((int)length + 4);
            var payload = new byte[dataPlusCrcLength];
            if (!await ReadExactAsync(stream, payload, cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            frameBuffer.Write(payload, 0, payload.Length);

            if (header[4] == (byte)'I' &&
                header[5] == (byte)'E' &&
                header[6] == (byte)'N' &&
                header[7] == (byte)'D')
            {
                return frameBuffer.ToArray();
            }
        }
    }

    public void Dispose()
    {
        IStreamProcess? proc;
        CancellationTokenSource? pumpCts;
        Task? pumpTask;

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            proc = _process;
            _process = null;
            pumpCts = _pumpCts;
            _pumpCts = null;
            pumpTask = _pumpTask;
            _pumpTask = null;
        }

        _frames.Writer.TryComplete();

        if (pumpCts is not null)
        {
            try
            {
                pumpCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        SafeKillAndDispose(proc);
        DisposeCtsAfterTask(pumpCts, pumpTask);

        if (_ownsFallback)
        {
            _fallback.Dispose();
        }
    }

    private async Task RunPumpAsync(IStreamProcess process, CancellationToken cancellationToken)
    {
        string? dropReason = null;
        try
        {
            var output = process.StandardOutput;
            while (!cancellationToken.IsCancellationRequested)
            {
                var frame = await ReadNextPngAsync(output, cancellationToken).ConfigureAwait(false);
                if (frame is null)
                {
                    dropReason = "stream EOF";
                    break;
                }

                _frames.Writer.TryWrite(frame);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException or Win32Exception)
        {
            dropReason = $"stream dropped: {ex.Message}";
        }
        finally
        {
            bool shouldFallback;
            lock (_sync)
            {
                shouldFallback = !_disposed && ReferenceEquals(_process, process);
                if (shouldFallback)
                {
                    _process = null;
                    _usingFallback = true;
                    _lastFallbackReason = dropReason ?? "stream closed";
                    _nextRetryAt = _clock() + _restartCooldown.TotalSeconds;
                }
            }

            SafeKillAndDispose(process);
        }
    }

    private void EnterFallback(string reason)
    {
        IStreamProcess? procToKill;
        CancellationTokenSource? ctsToDispose;
        Task? pumpTask;

        lock (_sync)
        {
            _usingFallback = true;
            _lastFallbackReason = reason;
            _nextRetryAt = _clock() + _restartCooldown.TotalSeconds;
            procToKill = _process;
            _process = null;
            ctsToDispose = _pumpCts;
            _pumpCts = null;
            pumpTask = _pumpTask;
            _pumpTask = null;
        }

        if (ctsToDispose is not null)
        {
            try
            {
                ctsToDispose.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        SafeKillAndDispose(procToKill);
        DisposeCtsAfterTask(ctsToDispose, pumpTask);
    }

    private static IStreamProcess? StartDefaultProcess(ScrcpyStreamOptions options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(options.FfmpegPath) || string.IsNullOrWhiteSpace(options.DeviceSerial))
        {
            return null;
        }

        var adbPsi = BuildAdbH264StartInfo(options);
        var ffmpegPsi = BuildFfmpegStartInfo(options.FfmpegPath, options);

        Process? adbProcess = null;
        Process? ffmpegProcess = null;
        try
        {
            adbProcess = Process.Start(adbPsi);
            if (adbProcess is null)
            {
                return null;
            }

            ffmpegProcess = Process.Start(ffmpegPsi);
            if (ffmpegProcess is null)
            {
                TryKillTree(adbProcess);
                adbProcess.Dispose();
                return null;
            }

            return new PipedStreamProcess(adbProcess, ffmpegProcess);
        }
        catch
        {
            if (ffmpegProcess is not null)
            {
                TryKillTree(ffmpegProcess);
                ffmpegProcess.Dispose();
            }
            if (adbProcess is not null)
            {
                TryKillTree(adbProcess);
                adbProcess.Dispose();
            }
            throw;
        }
    }

    private static async Task<bool> SeekPngSignatureAsync(Stream stream, CancellationToken cancellationToken)
    {
        var single = new byte[1];
        int matched = 0;

        while (matched < PngSignature.Length)
        {
            int read = await stream.ReadAsync(single.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }

            byte b = single[0];
            if (b == PngSignature[matched])
            {
                matched++;
            }
            else
            {
                matched = b == PngSignature[0] ? 1 : 0;
            }
        }

        return true;
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }
            offset += read;
        }
        return true;
    }

    private static void SafeKillAndDispose(IStreamProcess? process)
    {
        if (process is null)
        {
            return;
        }

        try
        {
            process.KillTree();
        }
        catch
        {
            // Best-effort process tree termination.
        }

        try
        {
            process.Dispose();
        }
        catch
        {
        }
    }

    private static void TryKillTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or Win32Exception)
        {
        }
    }

    private static void DisposeCtsAfterTask(CancellationTokenSource? cts, Task? task)
    {
        if (cts is null)
        {
            return;
        }
        if (task is null || task.IsCompleted)
        {
            cts.Dispose();
            return;
        }

        _ = task.ContinueWith(
            static (_, state) => ((CancellationTokenSource)state!).Dispose(),
            cts,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static string? ResolveExecutablePath(string? explicitPath, string[] candidateFileNames)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return SafeFileExists(explicitPath.Trim());
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return null;
        }

        foreach (var rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var fileName in candidateFileNames)
            {
                var found = SafeCombineExists(rawDir, fileName);
                if (found is not null)
                {
                    return found;
                }
            }
        }

        return null;
    }

    private static string? ResolveScrcpyServerPath(string? explicitPath, string? resolvedFfmpegPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return SafeFileExists(explicitPath.Trim());
        }

        string[] candidates = ["scrcpy-server", "scrcpy-server.jar"];

        var envPath = Environment.GetEnvironmentVariable("SCRCPY_SERVER_PATH");
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            var fromEnv = SafeFileExists(envPath.Trim());
            if (fromEnv is not null)
            {
                return fromEnv;
            }
        }

        List<string> searchDirs = [AppContext.BaseDirectory];
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            searchDirs.Add(Path.Combine(localAppData, "scrcpy"));
        }
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            searchDirs.Add(Path.Combine(userProfile, "scoop", "shims"));
        }
        searchDirs.Add(@"C:\ProgramData\chocolatey\bin");
        searchDirs.Add(@"C:\ffmpeg\bin");
        if (!string.IsNullOrWhiteSpace(resolvedFfmpegPath))
        {
            var ffmpegDir = Path.GetDirectoryName(resolvedFfmpegPath);
            if (!string.IsNullOrWhiteSpace(ffmpegDir))
            {
                searchDirs.Add(ffmpegDir);
            }
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            searchDirs.AddRange(pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        foreach (var dir in searchDirs)
        {
            foreach (var name in candidates)
            {
                var found = SafeCombineExists(dir, name);
                if (found is not null)
                {
                    return found;
                }
            }
        }

        return null;
    }

    private static string? SafeFileExists(string path)
    {
        try
        {
            if (path.IndexOf('\0') >= 0)
            {
                return null;
            }
            var full = Path.GetFullPath(path);
            return File.Exists(full) ? full : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? SafeCombineExists(string directory, string fileName)
    {
        try
        {
            if (directory.IndexOf('\0') >= 0)
            {
                return null;
            }
            var full = Path.GetFullPath(Path.Combine(directory, fileName));
            return File.Exists(full) ? full : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static double MonotonicSeconds() =>
        Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    [GeneratedRegex(@"^[A-Za-z0-9._:\-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeSerialRegex();

    private sealed class PipedStreamProcess : IStreamProcess
    {
        private readonly Process _adbProcess;
        private readonly Process _ffmpegProcess;
        private readonly CancellationTokenSource _pipeCts = new();
        private readonly Task _pipeTask;
        private readonly Task _adbErrTask;
        private readonly Task _ffmpegErrTask;
        private int _disposed;

        public Stream StandardOutput => _ffmpegProcess.StandardOutput.BaseStream;

        public bool HasExited
        {
            get
            {
                try
                {
                    return _ffmpegProcess.HasExited || _adbProcess.HasExited;
                }
                catch (InvalidOperationException)
                {
                    return true;
                }
            }
        }

        public PipedStreamProcess(Process adbProcess, Process ffmpegProcess)
        {
            _adbProcess = adbProcess;
            _ffmpegProcess = ffmpegProcess;
            var token = _pipeCts.Token;

            _pipeTask = Task.Run(() => PumpVideoAsync(token), CancellationToken.None);
            _adbErrTask = DrainStreamAsync(_adbProcess.StandardError.BaseStream, token);
            _ffmpegErrTask = DrainStreamAsync(_ffmpegProcess.StandardError.BaseStream, token);
        }

        public void KillTree()
        {
            try
            {
                _pipeCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            TryKillTree(_ffmpegProcess);
            TryKillTree(_adbProcess);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            KillTree();
            var allTasks = Task.WhenAll(_pipeTask, _adbErrTask, _ffmpegErrTask);
            var adb = _adbProcess;
            var ffmpeg = _ffmpegProcess;
            var cts = _pipeCts;
            if (allTasks.IsCompleted)
            {
                ffmpeg.Dispose();
                adb.Dispose();
                cts.Dispose();
            }
            else
            {
                _ = allTasks.ContinueWith(
                    static (_, state) =>
                    {
                        var (a, f, c) = ((Process, Process, CancellationTokenSource))state!;
                        f.Dispose();
                        a.Dispose();
                        c.Dispose();
                    },
                    (adb, ffmpeg, cts),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }

        private async Task PumpVideoAsync(CancellationToken cancellationToken)
        {
            try
            {
                await _adbProcess.StandardOutput.BaseStream
                    .CopyToAsync(_ffmpegProcess.StandardInput.BaseStream, 64 * 1024, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch
            {
                // Expected on stream stop or pipe close.
            }
            finally
            {
                try
                {
                    _ffmpegProcess.StandardInput.Close();
                }
                catch
                {
                }
            }
        }

        private static async Task DrainStreamAsync(Stream stream, CancellationToken cancellationToken)
        {
            var discard = new byte[4096];
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    int read = await stream.ReadAsync(discard.AsMemory(), cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }
                }
            }
            catch
            {
            }
        }
    }
}
