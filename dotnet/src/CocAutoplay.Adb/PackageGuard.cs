namespace CocAutoplay.Adb;

/// <summary>
/// Port of farmbot/bot.py's intruder detection rules protecting Android system,
/// launcher, and emulator core packages from being force-stopped.
/// </summary>
public static class PackageGuard
{
    public static readonly IReadOnlySet<string> ProtectedPackages =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "android",
            "com.android.systemui",
            "com.android.settings",
        };

    public static readonly IReadOnlyList<string> ProtectedPrefixes =
    [
        "com.ldmnq.",
        "com.bluestacks.",
        "com.bignox.",
    ];

    /// <summary>
    /// Returns true if <paramref name="packageName"/> is a protected Android system,
    /// launcher, or emulator core package that must never be force-stopped.
    /// </summary>
    public static bool IsProtectedPackage(string? packageName)
    {
        if (string.IsNullOrWhiteSpace(packageName))
        {
            return false;
        }

        var low = packageName.Trim().ToLowerInvariant();
        if (ProtectedPackages.Contains(low))
        {
            return true;
        }

        if (low.Contains("launcher", StringComparison.Ordinal) ||
            low.Contains("lawnchair", StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var prefix in ProtectedPrefixes)
        {
            if (low.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns true when <paramref name="front"/> is a non-game, non-system, non-launcher app
    /// (such as Chrome, Play Store, browsers, or ad apps) that is safe to force-stop.
    /// </summary>
    public static bool IsIntruderPackage(string? front, string? gamePackage)
    {
        if (string.IsNullOrWhiteSpace(front))
        {
            return false;
        }

        var trimmed = front.Trim();
        if (!string.IsNullOrWhiteSpace(gamePackage) &&
            string.Equals(trimmed, gamePackage.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !IsProtectedPackage(trimmed);
    }
}
