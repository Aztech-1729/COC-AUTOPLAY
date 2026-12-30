using System.Collections.Concurrent;
using System.Globalization;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace CocAutoplay.App.Services;

/// <summary>
/// Loads Town Hall art resources from <c>avares://CocAutoplay.App/Assets/th{level}.png</c>
/// with safe cached fallback when images are absent, and provides Town Hall storage caps.
/// </summary>
public static class TownHallAssetHelper
{
    private static readonly ConcurrentDictionary<int, Bitmap?> BitmapCache = new();

    public static Bitmap? GetTownHallBitmap(int townHall)
    {
        if (townHall <= 0)
            return null;

        return BitmapCache.GetOrAdd(townHall, static th => TryLoadTownHallBitmap(th));
    }

    private static Bitmap? TryLoadTownHallBitmap(int townHall)
    {
        try
        {
            var uri = new Uri($"avares://CocAutoplay.App/Assets/th{townHall}.png");
            if (!AssetLoader.Exists(uri))
                return null;

            using var stream = AssetLoader.Open(uri);
            return new Bitmap(stream);
        }
        catch
        {
            // Safe graceful fallback when asset files are not yet merged or headless tests skip platform assets.
            return null;
        }
    }

    public static (long GoldCap, long ElixirCap, long DarkCap) GetStorageCaps(
        int townHall,
        long currentGold = 0,
        long currentElixir = 0,
        long currentDark = 0)
    {
        var (g, e, d) = townHall switch
        {
            <= 6 => (2_000_000L, 2_000_000L, 10_000L),
            7 => (4_000_000L, 4_000_000L, 20_000L),
            8 => (6_000_000L, 6_000_000L, 80_000L),
            9 => (8_000_000L, 8_000_000L, 190_000L),
            10 => (9_000_000L, 9_000_000L, 190_000L),
            11 => (10_000_000L, 10_000_000L, 200_000L),
            12 => (14_000_000L, 14_000_000L, 240_000L),
            13 => (18_000_000L, 18_000_000L, 300_000L),
            14 => (20_000_000L, 20_000_000L, 300_000L),
            15 => (22_000_000L, 22_000_000L, 350_000L),
            16 => (23_000_000L, 23_000_000L, 360_000L),
            >= 17 => (24_000_000L, 24_000_000L, 400_000L),
        };

        if (townHall <= 0)
        {
            g = Math.Max(10_000_000L, currentGold);
            e = Math.Max(10_000_000L, currentElixir);
            d = Math.Max(200_000L, currentDark);
        }
        else
        {
            if (currentGold > g) g = currentGold;
            if (currentElixir > e) e = currentElixir;
            if (currentDark > d) d = currentDark;
        }

        return (g, e, d);
    }

    public static double ComputeFillPercent(long value, long cap) =>
        cap <= 0 || value <= 0 ? 0.0 : Math.Clamp((double)value * 100.0 / cap, 0.0, 100.0);

    public static string FormatExactRatio(long value, long cap) =>
        $"{Math.Max(0L, value).ToString("N0", CultureInfo.InvariantCulture)} / {Math.Max(0L, cap).ToString("N0", CultureInfo.InvariantCulture)}";

    public static string FormatPercent(double pct) =>
        $"{Math.Round(Math.Clamp(pct, 0.0, 100.0)).ToString("0", CultureInfo.InvariantCulture)}%";
}
