using CocAutoplay.Core;

namespace CocAutoplay.Engine;

/// <summary>
/// Thrown when starting or advancing multiplayer base search fails while the game is still in front.
/// </summary>
public sealed class SearchException : Exception
{
    public SearchException(string message) : base(message)
    {
    }

    public SearchException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>
/// Scouted loot available on a multiplayer target base.
/// </summary>
public readonly record struct LootOffer(int Gold, int Elixir, int Dark)
{
    public const int DarkWorth = 100;

    /// <summary>
    /// Combined loot score where 1 Dark Elixir counts as 100 Gold/Elixir (matching <c>farmbot/tasks/search.py</c>).
    /// </summary>
    public long TotalValue => (long)Gold + Elixir + ((long)Dark * DarkWorth);
}

/// <summary>
/// Multiplayer loot evaluation and guarded search startup matching Python <c>farmbot/tasks/search.py</c>.
/// </summary>
public static class SearchTask
{
    /// <summary>
    /// Computes effective lower range bounds when <see cref="SearchConfig.RangeEnabled"/> is active.
    /// </summary>
    public static (int Gold, int Elixir, int Dark) EffectiveFloors(SearchConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        if (!cfg.RangeEnabled)
        {
            return (cfg.MinGold, cfg.MinElixir, cfg.MinDark);
        }

        static int FloorFor(int rangeFloor, int target) =>
            rangeFloor > 0 && rangeFloor < target ? rangeFloor : target;

        return (
            FloorFor(cfg.RangeGold, cfg.MinGold),
            FloorFor(cfg.RangeElixir, cfg.MinElixir),
            FloorFor(cfg.RangeDark, cfg.MinDark));
    }

    /// <summary>
    /// Evaluates whether <paramref name="offer"/> meets <paramref name="cfg"/> minimums, including
    /// <c>match_any</c>, <c>range_enabled</c> with <c>range_mode</c> (<c>"any"</c>, <c>"all"</c>,
    /// or <c>"balanced"</c>), <c>min_total_loot</c>, and dead-base rules.
    /// </summary>
    public static bool MeetsMinimums(LootOffer offer, SearchConfig cfg, bool isDead = false)
    {
        ArgumentNullException.ThrowIfNull(cfg);

        if (cfg.DeadBaseOnly && !isDead)
        {
            return false;
        }

        var checks = new List<bool>(3);
        if (cfg.MinGold > 0) checks.Add(offer.Gold >= cfg.MinGold);
        if (cfg.MinElixir > 0) checks.Add(offer.Elixir >= cfg.MinElixir);
        if (cfg.MinDark > 0) checks.Add(offer.Dark >= cfg.MinDark);

        var minTotal = cfg.MinTotalLoot;
        var deadTotal = cfg.DeadMinTotal;
        bool enough = checks.Count == 0
            ? !(minTotal > 0 || (isDead && deadTotal > 0))
            : (cfg.MatchAny ? checks.Any(static c => c) : checks.All(static c => c));

        if (checks.Count > 0 && !enough && cfg.RangeEnabled && !cfg.MatchAny)
        {
            var (loG, loE, loD) = EffectiveFloors(cfg);
            if (offer.Gold >= loG && offer.Elixir >= loE && offer.Dark >= loD)
            {
                var mode = (cfg.RangeMode ?? "balanced").Trim().ToLowerInvariant();
                if (mode == "any")
                {
                    enough = true;
                }
                else if (mode == "all")
                {
                    // Strict "all" requires every primary minimum to pass.
                    enough = checks.All(static c => c);
                }
                else
                {
                    var combinedTarget = ((long)cfg.MinGold + loG + cfg.MinElixir + loE) / 2;
                    enough = ((long)offer.Gold + offer.Elixir) >= combinedTarget;
                }
            }
        }

        if (minTotal > 0)
        {
            var totalOk = offer.TotalValue >= minTotal;
            if (cfg.MatchAny)
            {
                enough = enough || totalOk;
            }
            else if (cfg.MinGold <= 0 && cfg.MinElixir <= 0 && cfg.MinDark <= 0)
            {
                enough = totalOk;
            }
            else
            {
                enough = enough && totalOk;
            }
        }

        if (!enough && isDead && deadTotal > 0)
        {
            enough = offer.TotalValue >= deadTotal;
        }

        return enough;
    }

    /// <summary>
    /// Starts multiplayer search and force-checks foreground app ownership before throwing
    /// <see cref="SearchException"/>, preventing intruder popups (e.g. Chrome) from reporting
    /// as false search failures.
    /// </summary>
    public static async Task StartSearchAsync(
        GameSession session,
        Func<CancellationToken, Task<bool>> findMatchOrClickBattle,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(findMatchOrClickBattle);

        cancellationToken.ThrowIfCancellationRequested();
        session.Watcher.ThrowIfInterrupted();

        var started = await findMatchOrClickBattle(cancellationToken).ConfigureAwait(false);
        if (!started)
        {
            // Force a fresh foreground check so a Chrome/Play Store steal raises GameNotInFrontException.
            await session.CheckInFrontAsync(force: true, cancellationToken).ConfigureAwait(false);
            throw new SearchException("Battle or Find a Match button did not open search.");
        }
    }
}
