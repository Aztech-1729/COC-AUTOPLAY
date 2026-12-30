using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;

namespace CocAutoplay.Adb;

/// <summary>
/// High-level async wrapper around the stock ADB CLI with sibling-safe server restart
/// and package safety guards.
/// </summary>
public sealed partial class AdbDevice
{
    public const int DefaultServerPort = 15037;

    public static readonly TimeSpan DefaultDevicesTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DefaultKillDelay = TimeSpan.FromMilliseconds(500);
    public static readonly TimeSpan DefaultStartDelay = TimeSpan.FromMilliseconds(1000);

    private readonly IAdbRunner _runner;
    private readonly string[] _serverArgs;
    private readonly TimeSpan _killDelay;
    private readonly TimeSpan _startDelay;

    public string Serial { get; }
    public string AdbPath { get; }
    public int? ServerPort { get; }

    public AdbDevice(
        string serial,
        string adbPath = "adb",
        IAdbRunner? runner = null,
        int? serverPort = null,
        TimeSpan? killDelay = null,
        TimeSpan? startDelay = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);
        ArgumentException.ThrowIfNullOrWhiteSpace(adbPath);

        if (serverPort is < 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(serverPort), "Server port must be between 0 and 65535.");
        }

        if (killDelay is { } kd && kd < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(killDelay), "Delay cannot be negative.");
        }

        if (startDelay is { } sd && sd < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(startDelay), "Delay cannot be negative.");
        }

        Serial = serial.Trim();
        AdbPath = adbPath;
        ServerPort = serverPort is > 0 ? serverPort : null;
        _runner = runner ?? new ProcessAdbRunner();
        _serverArgs = ServerPort is int port
            ? ["-P", port.ToString(CultureInfo.InvariantCulture)]
            : [];
        _killDelay = killDelay ?? DefaultKillDelay;
        _startDelay = startDelay ?? DefaultStartDelay;
    }

    /// <summary>
    /// Parses <c>adb devices</c> output (handling CRLF/LF and <c>*</c> daemon banners)
    /// and returns unique online (<c>device</c> state) serials in order.
    /// </summary>
    public static IReadOnlyList<string> ParseOnlineDevices(string output)
    {
        if (string.IsNullOrEmpty(output))
        {
            return [];
        }

        var devices = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var inList = false;

        foreach (var rawLine in output.Split(["\r\n", "\n"], StringSplitOptions.None))
        {
            var stripped = rawLine.Trim();
            if (stripped.Length == 0 || stripped.StartsWith('*'))
            {
                continue;
            }

            if (stripped.StartsWith("List of devices", StringComparison.Ordinal))
            {
                inList = true;
                continue;
            }

            if (!inList)
            {
                continue;
            }

            var parts = stripped.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 &&
                string.Equals(parts[1], "device", StringComparison.Ordinal) &&
                seen.Add(parts[0]))
            {
                devices.Add(parts[0]);
            }
        }

        return devices;
    }

    /// <summary>
    /// Parses the focused package from <c>dumpsys window</c> output (matching Python's
    /// <c>foreground_package()</c>, including stripping <c>Panel:</c> prefixes).
    /// </summary>
    public static string ParseForegroundPackage(string output)
    {
        if (string.IsNullOrEmpty(output))
        {
            return string.Empty;
        }

        foreach (var line in output.Split(["\r\n", "\n"], StringSplitOptions.None))
        {
            if (!line.Contains("mCurrentFocus", StringComparison.Ordinal) &&
                !line.Contains("mFocusedApp", StringComparison.Ordinal))
            {
                continue;
            }

            var tokens = line.Replace('}', ' ').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            foreach (var token in tokens)
            {
                var slash = token.IndexOf('/');
                if (slash <= 0)
                {
                    continue;
                }

                var packageName = token[..slash];
                var colon = packageName.LastIndexOf(':');
                if (colon >= 0)
                {
                    packageName = packageName[(colon + 1)..];
                }

                if (packageName.Length > 0)
                {
                    return packageName;
                }
            }
        }

        return string.Empty;
    }

    /// <summary>
    /// Lists all online serials reported by this ADB server.
    /// </summary>
    public async Task<IReadOnlyList<string>> ListOnlineDevicesAsync(CancellationToken cancellationToken = default)
    {
        var result = await _runner
            .RunAsync(AdbPath, BuildServerArgs("devices"), DefaultDevicesTimeout, cancellationToken)
            .ConfigureAwait(false);

        EnsureSuccess(result, "adb devices");
        return ParseOnlineDevices(result.StdOutText);
    }

    /// <summary>
    /// Returns online serials other than <see cref="Serial"/>, or <c>null</c> if
    /// <c>adb devices</c> returned a non-zero exit code.
    /// </summary>
    public async Task<IReadOnlyList<string>?> OtherOnlineDevicesAsync(CancellationToken cancellationToken = default)
    {
        var result = await _runner
            .RunAsync(AdbPath, BuildServerArgs("devices"), DefaultDevicesTimeout, cancellationToken)
            .ConfigureAwait(false);

        if (!result.IsSuccess)
        {
            return null;
        }

        var all = ParseOnlineDevices(result.StdOutText);
        var others = new List<string>(all.Count);
        foreach (var serial in all)
        {
            if (!string.Equals(serial, Serial, StringComparison.Ordinal))
            {
                others.Add(serial);
            }
        }

        return others;
    }

    /// <summary>
    /// Restarts the ADB server only when no sibling device is online and checking devices
    /// did not fail due to IO, launch, or timeout errors.
    /// Returns <c>true</c> if restart commands were executed, <c>false</c> if skipped.
    /// </summary>
    public async Task<bool> RestartServerIfAloneAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        IReadOnlyList<string>? others;
        try
        {
            others = await OtherOnlineDevicesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsRecoverableAdbFailure(ex))
        {
            return false;
        }

        if (others is { Count: > 0 })
        {
            return false;
        }

        await TryRunServerVerbAsync("kill-server", _killDelay, cancellationToken).ConfigureAwait(false);
        await TryRunServerVerbAsync("start-server", _startDelay, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Returns the package currently focused on screen, or an empty string if none is found.
    /// </summary>
    public async Task<string> GetForegroundPackageAsync(CancellationToken cancellationToken = default)
    {
        var result = await RunDeviceAsync(["shell", "dumpsys", "window"], cancellationToken).ConfigureAwait(false);
        EnsureSuccess(result, "dumpsys window");
        return ParseForegroundPackage(result.StdOutText);
    }

    /// <summary>
    /// Force-stops <paramref name="packageName"/> after validating package name syntax
    /// and refusing Android system, launcher, and emulator core packages.
    /// </summary>
    public async Task StopAppAsync(string packageName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageName);

        var trimmed = packageName.Trim();
        if (!SafePackageNameRegex().IsMatch(trimmed))
        {
            throw new ArgumentException($"Invalid Android package name: '{packageName}'.", nameof(packageName));
        }

        if (PackageGuard.IsProtectedPackage(trimmed))
        {
            throw new InvalidOperationException($"Refusing to force-stop protected package '{trimmed}'.");
        }

        var result = await RunDeviceAsync(["shell", "am", "force-stop", trimmed], cancellationToken)
            .ConfigureAwait(false);
        EnsureSuccess(result, $"am force-stop {trimmed}");
    }

    /// <summary>
    /// Sends a single tap at (<paramref name="x"/>, <paramref name="y"/>).
    /// </summary>
    public async Task TapAsync(int x, int y, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(x);
        ArgumentOutOfRangeException.ThrowIfNegative(y);

        var result = await RunDeviceAsync(
            [
                "shell", "input", "tap",
                x.ToString(CultureInfo.InvariantCulture),
                y.ToString(CultureInfo.InvariantCulture),
            ],
            cancellationToken).ConfigureAwait(false);

        EnsureSuccess(result, $"input tap {x} {y}");
    }

    /// <summary>
    /// Sends a straight swipe from (<paramref name="x1"/>, <paramref name="y1"/>) to
    /// (<paramref name="x2"/>, <paramref name="y2"/>) over <paramref name="durationMs"/>.
    /// </summary>
    public async Task SwipeAsync(
        int x1,
        int y1,
        int x2,
        int y2,
        int durationMs = 300,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(x1);
        ArgumentOutOfRangeException.ThrowIfNegative(y1);
        ArgumentOutOfRangeException.ThrowIfNegative(x2);
        ArgumentOutOfRangeException.ThrowIfNegative(y2);
        ArgumentOutOfRangeException.ThrowIfNegative(durationMs);

        var result = await RunDeviceAsync(
            [
                "shell", "input", "swipe",
                x1.ToString(CultureInfo.InvariantCulture),
                y1.ToString(CultureInfo.InvariantCulture),
                x2.ToString(CultureInfo.InvariantCulture),
                y2.ToString(CultureInfo.InvariantCulture),
                durationMs.ToString(CultureInfo.InvariantCulture),
            ],
            cancellationToken).ConfigureAwait(false);

        EnsureSuccess(result, $"input swipe {x1} {y1} {x2} {y2} {durationMs}");
    }

    /// <summary>
    /// Captures a PNG screenshot via <c>adb exec-out screencap -p</c>.
    /// </summary>
    public async Task<byte[]> ScreencapAsync(CancellationToken cancellationToken = default)
    {
        var result = await RunDeviceAsync(["exec-out", "screencap", "-p"], cancellationToken)
            .ConfigureAwait(false);

        EnsureSuccess(result, "exec-out screencap -p");
        if (result.StdOut.Length == 0)
        {
            throw new AdbException("screencap returned empty image bytes.");
        }

        return result.StdOut;
    }

    private async Task TryRunServerVerbAsync(string verb, TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await _runner
                .RunAsync(AdbPath, BuildServerArgs(verb), DefaultDevicesTimeout, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsRecoverableAdbFailure(ex))
        {
            // Best-effort verb execution when recovering a wedged server, matching Python behavior.
        }

        if (delay > TimeSpan.Zero)
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
    }

    private Task<AdbCommandResult> RunDeviceAsync(string[] args, CancellationToken cancellationToken) =>
        _runner.RunAsync(AdbPath, BuildDeviceArgs(args), DefaultCommandTimeout, cancellationToken);

    private string[] BuildServerArgs(params string[] args)
    {
        var combined = new string[_serverArgs.Length + args.Length];
        _serverArgs.CopyTo(combined, 0);
        args.CopyTo(combined, _serverArgs.Length);
        return combined;
    }

    private string[] BuildDeviceArgs(string[] args)
    {
        var combined = new string[_serverArgs.Length + 2 + args.Length];
        _serverArgs.CopyTo(combined, 0);
        combined[_serverArgs.Length] = "-s";
        combined[_serverArgs.Length + 1] = Serial;
        args.CopyTo(combined, _serverArgs.Length + 2);
        return combined;
    }

    private static void EnsureSuccess(AdbCommandResult result, string description)
    {
        if (!result.IsSuccess)
        {
            var err = result.StdErr.Trim();
            throw new AdbException($"adb {description} failed ({result.ExitCode}): {err}");
        }
    }

    private static bool IsRecoverableAdbFailure(Exception ex) =>
        ex is IOException
            or Win32Exception
            or InvalidOperationException
            or UnauthorizedAccessException
            or TimeoutException
            or AdbException;

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z0-9_]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex SafePackageNameRegex();
}
