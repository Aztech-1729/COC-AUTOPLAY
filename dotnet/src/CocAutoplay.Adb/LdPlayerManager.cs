using System.Globalization;

namespace CocAutoplay.Adb;

/// <summary>
/// Read-only snapshot of an LDPlayer emulator instance reported by <c>ldconsole.exe list2</c>.
/// </summary>
public sealed record EmulatorInstance(
    int Index,
    string Title,
    string Serial,
    bool IsRunning,
    int Pid,
    int VmPid = -1,
    int Width = 0,
    int Height = 0,
    int Dpi = 0,
    long TopHwnd = 0,
    long BindHwnd = 0);

/// <summary>
/// Pure parser and read-only instance discovery wrapper for LDPlayer's <c>ldconsole.exe list2</c>.
/// Never launches, stops, modifies, or writes configuration for any VM.
/// </summary>
public sealed class LdPlayerManager
{
    public const int BaseAdbPort = 5555;
    public const string ConsoleExeName = "ldconsole.exe";

    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    private static readonly string[] DefaultRoots =
    [
        @"C:\LDPlayer",
        @"D:\LDPlayer",
        @"C:\Program Files\LDPlayer",
    ];

    private readonly string _consolePath;
    private readonly IAdbRunner _runner;

    public string ConsolePath => _consolePath;

    public LdPlayerManager(string consolePath, IAdbRunner? runner = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(consolePath);
        _consolePath = consolePath;
        _runner = runner ?? new ProcessAdbRunner();
    }

    /// <summary>
    /// Computes LDPlayer's fixed local ADB serial for an instance index (<c>127.0.0.1:5555 + 2*index</c>).
    /// </summary>
    public static string SerialForIndex(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        return $"127.0.0.1:{BaseAdbPort + (2 * index)}";
    }

    /// <summary>
    /// Parses <c>ldconsole.exe list2</c> CSV lines:
    /// <c>index,title,top_hwnd,bind_hwnd,started,pid,vbox_pid,width,height,dpi</c>.
    /// </summary>
    public static IReadOnlyList<EmulatorInstance> ParseList2(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        var instances = new List<EmulatorInstance>();
        foreach (var rawLine in text.Split(["\r\n", "\n"], StringSplitOptions.None))
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            var parts = trimmed.Split(',');
            if (parts.Length < 10 || !IsAsciiDigits(parts[0]))
            {
                continue;
            }

            if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var index) ||
                !int.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) ||
                !int.TryParse(parts[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out var vmPid) ||
                !int.TryParse(parts[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out var width) ||
                !int.TryParse(parts[8], NumberStyles.Integer, CultureInfo.InvariantCulture, out var height) ||
                !int.TryParse(parts[9], NumberStyles.Integer, CultureInfo.InvariantCulture, out var dpi))
            {
                continue;
            }

            long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var topHwnd);
            long.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var bindHwnd);

            instances.Add(new EmulatorInstance(
                Index: index,
                Title: parts[1],
                Serial: SerialForIndex(index),
                IsRunning: string.Equals(parts[4], "1", StringComparison.Ordinal),
                Pid: pid,
                VmPid: vmPid,
                Width: width,
                Height: height,
                Dpi: dpi,
                TopHwnd: topHwnd,
                BindHwnd: bindHwnd));
        }

        return instances;
    }

    /// <summary>
    /// Queries <c>ldconsole.exe list2</c> without mutating any running emulator instances.
    /// </summary>
    public async Task<IReadOnlyList<EmulatorInstance>> ListInstancesAsync(CancellationToken cancellationToken = default)
    {
        var result = await _runner
            .RunAsync(_consolePath, ["list2"], DefaultTimeout, cancellationToken)
            .ConfigureAwait(false);

        if (!result.IsSuccess)
        {
            throw new AdbException($"ldconsole list2 failed ({result.ExitCode}): {result.StdErr.Trim()}");
        }

        return ParseList2(result.StdOutText);
    }

    /// <summary>
    /// Pure filesystem probe for a default <c>ldconsole.exe</c> installation path.
    /// Returns <c>null</c> if none is found.
    /// </summary>
    public static string? FindDefaultConsolePath()
    {
        var candidates = new List<string>();
        foreach (var root in DefaultRoots)
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            try
            {
                foreach (var dir in Directory.EnumerateDirectories(root))
                {
                    var console = Path.Combine(dir, ConsoleExeName);
                    if (File.Exists(console))
                    {
                        candidates.Add(console);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Skip unreadable directories safely.
            }
        }

        return candidates.Count > 0 ? candidates[0] : null;
    }

    private static bool IsAsciiDigits(string value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        foreach (var c in value)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }
}
