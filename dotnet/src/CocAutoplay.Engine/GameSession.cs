using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using CocAutoplay.Adb;
using CocAutoplay.Core;
using CocAutoplay.Vision;

namespace CocAutoplay.Engine;

/// <summary>
/// Thrown when another Android app has taken focus from the target game package.
/// </summary>
public sealed class GameNotInFrontException : Exception
{
    public string Package { get; }

    public GameNotInFrontException(string package, string? message = null, Exception? innerException = null)
        : base(message ?? $"{package} is in front instead of the game; not continuing.", innerException)
    {
        Package = package ?? string.Empty;
    }
}

/// <summary>
/// Coordinates ADB actions, throttled foreground checks, frame capture, background
/// interruption watching, history logging, System 2 fallback consultation, and optional
/// ONNX detection for a single emulator session.
/// </summary>
public sealed partial class GameSession : IDisposable
{
    public static readonly TimeSpan DefaultFrontCheckInterval = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan DefaultRestartStopDelay = TimeSpan.FromMilliseconds(1500);

    private readonly Lock _stateLock = new();
    private readonly Func<double> _clock;
    private readonly Func<string, CancellationToken, Task>? _launchApp;
    private readonly IAdbRunner? _launchRunner;
    private readonly TimeSpan _restartStopDelay;
    private readonly bool _ownsResources;

    private double _lastFrontCheck = double.NegativeInfinity;
    private bool _disposed;

    public AdbDevice Device { get; }
    public IFrameStream FrameStream { get; }
    public FrameWatcher Watcher { get; }
    public HistoryStore? History { get; }
    public RollingContext Rolling { get; }
    public System2Advisor? Advisor { get; }
    public OnnxDetector? Detector { get; }
    public string GamePackage { get; }
    public string FarmName { get; }
    public string AccountName { get; }
    public TimeSpan FrontCheckInterval { get; }
    public string ProviderName => FrameStream.ProviderName;
    public bool HasDetector => Detector is not null;

    public GameSession(
        AdbDevice device,
        IFrameStream frameStream,
        FrameWatcher watcher,
        HistoryStore? history = null,
        RollingContext? rolling = null,
        System2Advisor? advisor = null,
        OnnxDetector? detector = null,
        string gamePackage = CoreConstants.DefaultGamePackage,
        string farmName = "",
        string accountName = "",
        TimeSpan? frontCheckInterval = null,
        TimeSpan? restartStopDelay = null,
        Func<double>? clock = null,
        Func<string, CancellationToken, Task>? launchApp = null,
        IAdbRunner? launchRunner = null,
        bool ownsResources = false)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(frameStream);
        ArgumentNullException.ThrowIfNull(watcher);

        var interval = frontCheckInterval ?? DefaultFrontCheckInterval;
        if (interval < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(frontCheckInterval), "Front check interval cannot be negative.");
        }

        var stopDelay = restartStopDelay ?? DefaultRestartStopDelay;
        if (stopDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(restartStopDelay), "Restart stop delay cannot be negative.");
        }

        Device = device;
        FrameStream = frameStream;
        Watcher = watcher;
        History = history;
        Rolling = rolling ?? history?.Rolling ?? new RollingContext();
        Advisor = advisor;
        Detector = detector;
        GamePackage = (gamePackage ?? string.Empty).Trim();
        FarmName = farmName ?? string.Empty;
        AccountName = accountName ?? string.Empty;
        FrontCheckInterval = interval;
        _restartStopDelay = stopDelay;
        _clock = clock ?? MonotonicSeconds;
        _launchApp = launchApp;
        _launchRunner = launchRunner;
        _ownsResources = ownsResources;
    }

    /// <summary>
    /// Checks whether a frame changed meaningfully compared to a prior frame buffer
    /// using <see cref="FrameDiff.ComputeChangeRatio"/>.
    /// </summary>
    public static bool HasFrameChanged(
        ReadOnlySpan<byte> before,
        ReadOnlySpan<byte> after,
        int channels = 3,
        int threshold = 25,
        double minChangeRatio = 0.01) =>
        FrameDiff.ComputeChangeRatio(before, after, channels, threshold) >= minChangeRatio;

    /// <summary>
    /// Reads a frame from the configured <see cref="IFrameStream"/> after checking watcher aborts.
    /// </summary>
    public Task<byte[]?> ReadFrameAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        Watcher.ThrowIfInterrupted();
        return FrameStream.ReadFrameAsync(cancellationToken);
    }

    /// <summary>
    /// Verifies that <see cref="GamePackage"/> is still the focused Android package.
    /// Throttled to <see cref="FrontCheckInterval"/> (3 s by default) unless <paramref name="force"/> is true.
    /// </summary>
    public async Task CheckInFrontAsync(bool force = false, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        if (GamePackage.Length == 0)
        {
            return;
        }

        var now = _clock();
        if (!force)
        {
            lock (_stateLock)
            {
                if (now - _lastFrontCheck < FrontCheckInterval.TotalSeconds)
                {
                    return;
                }
            }
        }

        var front = await Device.GetForegroundPackageAsync(cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(front) &&
            !string.Equals(front.Trim(), GamePackage, StringComparison.OrdinalIgnoreCase))
        {
            var pkg = front.Trim();
            lock (_stateLock)
            {
                _lastFrontCheck = double.NegativeInfinity;
            }

            var message = string.Equals(pkg, FrameWatcher.PlayStorePackage, StringComparison.OrdinalIgnoreCase)
                ? $"Google Play ({pkg}) is in front instead of {GamePackage}; not tapping."
                : $"{pkg} is in front instead of {GamePackage} (it crashed or closed); not tapping.";
            throw new GameNotInFrontException(pkg, message);
        }

        lock (_stateLock)
        {
            _lastFrontCheck = now;
        }
    }

    /// <summary>
    /// Checks watcher abort and foreground game ownership, then taps (<paramref name="x"/>, <paramref name="y"/>).
    /// </summary>
    public async Task TapAsync(int x, int y, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        Watcher.ThrowIfInterrupted();

        await CheckInFrontAsync(force: false, cancellationToken).ConfigureAwait(false);
        Watcher.ThrowIfInterrupted();

        await Device.TapAsync(x, y, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Checks watcher abort and foreground game ownership, then swipes from
    /// (<paramref name="x1"/>, <paramref name="y1"/>) to (<paramref name="x2"/>, <paramref name="y2"/>).
    /// </summary>
    public async Task SwipeAsync(
        int x1,
        int y1,
        int x2,
        int y2,
        int durationMs = 300,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        Watcher.ThrowIfInterrupted();

        await CheckInFrontAsync(force: false, cancellationToken).ConfigureAwait(false);
        Watcher.ThrowIfInterrupted();

        await Device.SwipeAsync(x1, y1, x2, y2, durationMs, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Force-stops any non-system, non-launcher intruder app currently in front (Chrome,
    /// Play Store, ad browsers), records a <c>game_restart</c> event, stops the game,
    /// and relaunches it cleanly. Returns the stopped intruder package, if any.
    /// </summary>
    public async Task<string?> RestartGameAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        if (GamePackage.Length == 0)
        {
            throw new InvalidOperationException("GamePackage must be configured before restarting the game.");
        }

        string? intruder = null;
        try
        {
            var front = await Device.GetForegroundPackageAsync(cancellationToken).ConfigureAwait(false);
            if (PackageGuard.IsIntruderPackage(front, GamePackage))
            {
                intruder = front.Trim();
                await Device.StopAppAsync(intruder, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is AdbException or IOException or TimeoutException)
        {
            // Best-effort intruder dismissal; never block game relaunch on transient probe errors.
        }

        var restartMessage = intruder is not null
            ? $"Restarting {GamePackage} (stopped intruder {intruder})"
            : $"Restarting {GamePackage}";

        RecordEvent(
            kind: "game_restart",
            message: restartMessage,
            meta: new Dictionary<string, object?>
            {
                ["package"] = GamePackage,
                ["intruder"] = intruder ?? string.Empty
            });

        try
        {
            await Device.StopAppAsync(GamePackage, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is AdbException or IOException or TimeoutException)
        {
            // Game may already be stopped or crashed.
        }

        if (_restartStopDelay > TimeSpan.Zero)
        {
            await Task.Delay(_restartStopDelay, cancellationToken).ConfigureAwait(false);
        }

        await LaunchGameAsync(GamePackage, cancellationToken).ConfigureAwait(false);

        lock (_stateLock)
        {
            _lastFrontCheck = double.NegativeInfinity;
        }
        Watcher.ClearInterrupt();

        return intruder;
    }

    /// <summary>
    /// Safely consults the optional <see cref="System2Advisor"/> only when configured and enabled.
    /// </summary>
    public async Task<System2Decision> ConsultSystem2Async(
        string trigger,
        byte[]? framePng,
        string contextSummary = "",
        int screenWidth = System2Advisor.DefaultWidth,
        int screenHeight = System2Advisor.DefaultHeight,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        if (Advisor is null || !Advisor.Config.Enabled)
        {
            return new System2Decision(action: "noop", reason: "system2 disabled", source: "disabled");
        }

        var context = string.IsNullOrWhiteSpace(contextSummary)
            ? System2Advisor.BuildSharedContext(Rolling.Snapshot(), trigger)
            : contextSummary;

        Func<string, string?>? recallFn = History is null
            ? null
            : q =>
            {
                var hits = History.RecallHistory(
                    query: q,
                    farm: FarmName.Length > 0 ? FarmName : null,
                    limit: 5);
                if (hits.Count == 0)
                {
                    return null;
                }
                return string.Join('\n', hits.Select(e => $"{e.Kind}: {e.Message}"));
            };

        try
        {
            return await Advisor
                .AnalyzeAsync(framePng, trigger, context, screenWidth, screenHeight, recallFn, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var safe = System2Advisor.RedactSecret(ex.Message, Advisor.Config.ApiKey);
            return new System2Decision(action: "noop", reason: $"system2 error: {safe}", source: "error");
        }
    }

    /// <summary>
    /// Records an event to <see cref="History"/> (if attached) and ensures <see cref="Rolling"/> reflects it once.
    /// </summary>
    public void RecordEvent(
        string kind,
        string message,
        string screen = "",
        IDictionary<string, object?>? meta = null,
        string framePath = "")
    {
        var nowTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        if (History is not null)
        {
            var id = History.RecordEvent(
                kind: kind,
                message: message,
                farm: FarmName,
                account: AccountName,
                screen: screen,
                meta: meta,
                framePath: framePath,
                ts: nowTs);

            if (!ReferenceEquals(Rolling, History.Rolling))
            {
                Rolling.Push(new HistoryEvent(
                    Id: id,
                    Ts: nowTs,
                    Farm: FarmName,
                    Account: AccountName,
                    Kind: kind,
                    Screen: screen,
                    Message: message,
                    Meta: meta is null ? null : new Dictionary<string, object?>(meta),
                    FramePath: framePath));
            }
            return;
        }

        Rolling.Push(new HistoryEvent(
            Ts: nowTs,
            Farm: FarmName,
            Account: AccountName,
            Kind: kind,
            Screen: screen,
            Message: message,
            Meta: meta is null ? null : new Dictionary<string, object?>(meta),
            FramePath: framePath));
    }

    public void Dispose()
    {
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
        }

        if (_ownsResources)
        {
            Watcher.Dispose();
            FrameStream.Dispose();
            Detector?.Dispose();
            Advisor?.Dispose();
            History?.Dispose();
        }
    }

    private async Task LaunchGameAsync(string packageName, CancellationToken cancellationToken)
    {
        if (!SafePackageNameRegex().IsMatch(packageName))
        {
            throw new ArgumentException($"Invalid Android package name: '{packageName}'.", nameof(packageName));
        }

        if (_launchApp is not null)
        {
            await _launchApp(packageName, cancellationToken).ConfigureAwait(false);
            return;
        }

        var runner = _launchRunner ?? new ProcessAdbRunner();
        var args = new List<string>(12);
        if (Device.ServerPort is int port)
        {
            args.Add("-P");
            args.Add(port.ToString(CultureInfo.InvariantCulture));
        }
        args.Add("-s");
        args.Add(Device.Serial);
        args.Add("shell");
        args.Add("monkey");
        args.Add("-p");
        args.Add(packageName);
        args.Add("-c");
        args.Add("android.intent.category.LAUNCHER");
        args.Add("1");

        var result = await runner
            .RunAsync(Device.AdbPath, args, AdbDevice.DefaultCommandTimeout, cancellationToken)
            .ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            throw new AdbException($"adb launch {packageName} failed ({result.ExitCode}): {result.StdErr.Trim()}");
        }
    }

    private static double MonotonicSeconds() =>
        Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z0-9_]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex SafePackageNameRegex();
}
