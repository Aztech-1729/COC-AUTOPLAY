using CocAutoplay.Core;

namespace CocAutoplay.Engine;

public enum RoundStatus
{
    Completed,
    Paused,
    NoMatchFound,
    RestartedAndRecovered
}

/// <summary>
/// Summary returned by <see cref="VillageCycle.RunRoundAsync"/> for one full farm round.
/// </summary>
public sealed record RoundOutcome(
    RoundStatus Status,
    string Reason,
    DateTimeOffset? PauseUntilUtc = null,
    int Restarts = 0,
    int ResourcesCollected = 0,
    int SeasonPassClaimed = 0,
    bool SeasonPassSkippedCooldown = false,
    int UpgradesStarted = 0,
    int SearchesPerformed = 0,
    LootOffer? MatchedOffer = null,
    BattleRecord? Battle = null);

public sealed record SeasonPassVisitResult(
    int ClaimedCount,
    byte[] BeforeBadgeBytes,
    byte[] AfterBadgeBytes);

public sealed record UpgradeRoundResult(
    int UpgradesStarted,
    bool DarkFull,
    bool ElixirFull,
    IReadOnlyList<DateTimeOffset> ActiveBuilderEndsUtc,
    bool AllBuildersBusy = false);

public sealed record ScoutResult(
    LootOffer Offer,
    bool IsDead = false);

/// <summary>
/// Injectable hooks for each stage inside <see cref="VillageCycle.RunRoundAsync"/>.
/// </summary>
public sealed record VillageCycleHooks(
    Func<CancellationToken, Task<int>>? CollectResourcesAsync = null,
    Func<CancellationToken, Task<byte[]>>? ReadSeasonPassBadgeAsync = null,
    Func<byte[], CancellationToken, Task<SeasonPassVisitResult>>? ClaimSeasonPassAsync = null,
    SeasonPassCooldown? SeasonPassCooldown = null,
    Func<CancellationToken, Task<bool>>? ClickBuildAndWaitCloseAsync = null,
    Func<CancellationToken, Task<UpgradeRoundResult>>? RunUpgradesAsync = null,
    Func<CancellationToken, Task<bool>>? StartSearchButtonAsync = null,
    Func<int, CancellationToken, Task<ScoutResult?>>? ScoutBaseAsync = null,
    Func<CancellationToken, Task<bool>>? NextBaseAsync = null,
    Func<CancellationToken, Task>? ReturnToVillageAsync = null,
    BattleHooks? BattleHooks = null,
    Func<DateTimeOffset>? UtcNow = null,
    bool FullNoSurrender = false,
    int MaxForegroundRestarts = 2,
    int? MaxSearchesOverride = null);

/// <summary>
/// Single-round village orchestrator tying together foreground recovery, resource collection,
/// Season Pass cooldown auto-claim, Build list + hero-only auto-stop upgrades, guarded loot
/// search, and live battle execution.
/// </summary>
public static class VillageCycle
{
    public const int DefaultMaxForegroundRestarts = 2;

    public static async Task<RoundOutcome> RunRoundAsync(
        GameSession session,
        FarmProfile profile,
        CancellationToken ct,
        VillageCycleHooks? hooks = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(profile);

        var h = hooks ?? new VillageCycleHooks();
        var utcNow = h.UtcNow ?? (static () => DateTimeOffset.UtcNow);
        var maxRestarts = Math.Max(0, h.MaxForegroundRestarts);

        // 1. Force foreground verification with bounded intruder restart recovery.
        int restarts = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await session.CheckInFrontAsync(force: true, ct).ConfigureAwait(false);
                break;
            }
            catch (GameNotInFrontException) when (restarts < maxRestarts)
            {
                restarts++;
                await session.RestartGameAsync(ct).ConfigureAwait(false);
            }
        }

        session.Watcher.ThrowIfInterrupted();

        // 2. Collect resources (optional hook).
        int resourcesCollected = 0;
        if (h.CollectResourcesAsync is not null)
        {
            ct.ThrowIfCancellationRequested();
            session.Watcher.ThrowIfInterrupted();
            resourcesCollected = Math.Max(0, await h.CollectResourcesAsync(ct).ConfigureAwait(false));
        }

        // 3. Season Pass auto-claim with unchanged-badge 1-hour cooldown.
        int seasonPassClaimed = 0;
        bool seasonPassSkipped = false;
        if (h.ClaimSeasonPassAsync is not null)
        {
            ct.ThrowIfCancellationRequested();
            session.Watcher.ThrowIfInterrupted();

            var cooldown = h.SeasonPassCooldown ?? new SeasonPassCooldown();
            var badgeBytes = h.ReadSeasonPassBadgeAsync is not null
                ? await h.ReadSeasonPassBadgeAsync(ct).ConfigureAwait(false)
                : [];
            var now = utcNow();

            if (!cooldown.ShouldCheck(badgeBytes, now))
            {
                seasonPassSkipped = true;
                session.RecordEvent("season_pass", "Skipping Season Pass (badge unchanged within cooldown)", screen: "village");
            }
            else
            {
                var visit = await h.ClaimSeasonPassAsync(badgeBytes, ct).ConfigureAwait(false);
                seasonPassClaimed = Math.Max(0, visit.ClaimedCount);
                cooldown.RecordCheck(seasonPassClaimed, visit.BeforeBadgeBytes, visit.AfterBadgeBytes, now);
            }
        }

        // 4. Open Build list, run upgrades, and honor hero-only auto-stop / all-builders-busy pause.
        int upgradesStarted = 0;
        var upgradeCfg = profile.EffectiveUpgrade;
        if (upgradeCfg.Enabled && h.RunUpgradesAsync is not null)
        {
            ct.ThrowIfCancellationRequested();
            session.Watcher.ThrowIfInterrupted();

            bool listReady = true;
            if (h.ClickBuildAndWaitCloseAsync is not null)
            {
                listReady = await UpgradeTask
                    .OpenBuildListAsync(session, h.ClickBuildAndWaitCloseAsync, ct)
                    .ConfigureAwait(false);
            }

            if (listReady)
            {
                var upgradeResult = await h.RunUpgradesAsync(ct).ConfigureAwait(false);
                upgradesStarted = Math.Max(0, upgradeResult.UpgradesStarted);
                var now = utcNow();

                var heroStop = UpgradeTask.EvaluateHeroOnlyStop(
                    upgradeCfg,
                    upgradesStarted,
                    upgradeResult.DarkFull,
                    upgradeResult.ElixirFull,
                    upgradeResult.ActiveBuilderEndsUtc,
                    now);

                if (heroStop.ShouldPause)
                {
                    session.RecordEvent("upgrade", heroStop.Reason, screen: "village");
                    return new RoundOutcome(
                        Status: RoundStatus.Paused,
                        Reason: heroStop.Reason,
                        PauseUntilUtc: heroStop.PauseUntilUtc,
                        Restarts: restarts,
                        ResourcesCollected: resourcesCollected,
                        SeasonPassClaimed: seasonPassClaimed,
                        SeasonPassSkippedCooldown: seasonPassSkipped,
                        UpgradesStarted: upgradesStarted);
                }

                if (upgradeResult.AllBuildersBusy && upgradesStarted == 0)
                {
                    var soonest = FindSoonestFuture(upgradeResult.ActiveBuilderEndsUtc, now);
                    const string reason = "All builders are busy; pausing until soonest builder finishes";
                    session.RecordEvent("upgrade", reason, screen: "village");
                    return new RoundOutcome(
                        Status: RoundStatus.Paused,
                        Reason: reason,
                        PauseUntilUtc: soonest,
                        Restarts: restarts,
                        ResourcesCollected: resourcesCollected,
                        SeasonPassClaimed: seasonPassClaimed,
                        SeasonPassSkippedCooldown: seasonPassSkipped,
                        UpgradesStarted: 0);
                }
            }
        }

        // 5. Guarded search startup + loot minimum scout loop.
        var searchCfg = profile.EffectiveSearch;
        if (h.StartSearchButtonAsync is not null)
        {
            await SearchTask.StartSearchAsync(session, h.StartSearchButtonAsync, ct).ConfigureAwait(false);
        }

        int searchesPerformed = 0;
        LootOffer? matchedOffer = null;
        if (h.ScoutBaseAsync is not null)
        {
            int maxSearches = Math.Max(1, h.MaxSearchesOverride ?? searchCfg.MaxSearches);
            for (int attempt = 1; attempt <= maxSearches; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                session.Watcher.ThrowIfInterrupted();

                var scout = await h.ScoutBaseAsync(attempt, ct).ConfigureAwait(false);
                if (scout is null)
                {
                    break;
                }

                searchesPerformed = attempt;
                if (SearchTask.MeetsMinimums(scout.Offer, searchCfg, scout.IsDead))
                {
                    matchedOffer = scout.Offer;
                    break;
                }

                if (attempt < maxSearches && h.NextBaseAsync is not null)
                {
                    var moved = await h.NextBaseAsync(ct).ConfigureAwait(false);
                    if (!moved)
                    {
                        await session.CheckInFrontAsync(force: true, ct).ConfigureAwait(false);
                        break;
                    }
                }
            }
        }

        if (matchedOffer is null)
        {
            if (h.ReturnToVillageAsync is not null)
            {
                await h.ReturnToVillageAsync(ct).ConfigureAwait(false);
            }

            return new RoundOutcome(
                Status: RoundStatus.NoMatchFound,
                Reason: $"No base met loot minimums after {searchesPerformed} search(es)",
                PauseUntilUtc: null,
                Restarts: restarts,
                ResourcesCollected: resourcesCollected,
                SeasonPassClaimed: seasonPassClaimed,
                SeasonPassSkippedCooldown: seasonPassSkipped,
                UpgradesStarted: upgradesStarted,
                SearchesPerformed: searchesPerformed);
        }

        // 6. Execute live battle honoring FullNoSurrender.
        var battle = await BattleExecutor
            .ExecuteBattleAsync(session, profile.EffectiveAttack, matchedOffer.Value, h.FullNoSurrender, ct, h.BattleHooks)
            .ConfigureAwait(false);

        var finalStatus = restarts > 0 ? RoundStatus.RestartedAndRecovered : RoundStatus.Completed;
        var summary = restarts > 0
            ? $"Round completed after {restarts} foreground restart(s)"
            : "Round completed";

        return new RoundOutcome(
            Status: finalStatus,
            Reason: summary,
            PauseUntilUtc: null,
            Restarts: restarts,
            ResourcesCollected: resourcesCollected,
            SeasonPassClaimed: seasonPassClaimed,
            SeasonPassSkippedCooldown: seasonPassSkipped,
            UpgradesStarted: upgradesStarted,
            SearchesPerformed: searchesPerformed,
            MatchedOffer: matchedOffer,
            Battle: battle);
    }

    private static DateTimeOffset? FindSoonestFuture(IReadOnlyList<DateTimeOffset> ends, DateTimeOffset nowUtc)
    {
        DateTimeOffset? soonest = null;
        for (int i = 0; i < ends.Count; i++)
        {
            var end = ends[i];
            if (end <= nowUtc)
            {
                continue;
            }
            if (soonest is null || end < soonest.Value)
            {
                soonest = end;
            }
        }
        return soonest;
    }
}
