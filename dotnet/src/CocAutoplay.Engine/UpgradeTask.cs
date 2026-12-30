using CocAutoplay.Core;

namespace CocAutoplay.Engine;

/// <summary>
/// Decision returned by upgrade loop guards indicating whether farming should pause.
/// </summary>
public readonly record struct UpgradeDecision(bool ShouldPause, string Reason, DateTimeOffset? PauseUntilUtc);

/// <summary>
/// Upgrade safety guards mirroring Python commit <c>515aeb6</c> (hero-only auto-stop
/// and focus-verified Build list opening).
/// </summary>
public static class UpgradeTask
{
    /// <summary>
    /// Exact parity with Python <c>515aeb6</c>: when hero-only mode is active, no hero started,
    /// both Dark and Elixir storages are full, and at least one builder/hero is still running,
    /// pause until the soonest builder finishes instead of looping attacks forever.
    /// </summary>
    public static UpgradeDecision EvaluateHeroOnlyStop(
        UpgradeConfig cfg,
        int upgradesStarted,
        bool darkFull,
        bool elixirFull,
        IReadOnlyList<DateTimeOffset> activeBuilderEndsUtc,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        ArgumentNullException.ThrowIfNull(activeBuilderEndsUtc);

        if (!cfg.IsHeroOnly)
        {
            return new UpgradeDecision(false, "not in hero-only mode", null);
        }

        if (upgradesStarted > 0)
        {
            return new UpgradeDecision(false, "upgrade already started this round", null);
        }

        if (!darkFull || !elixirFull)
        {
            return new UpgradeDecision(false, "hero resources not yet full", null);
        }

        DateTimeOffset? soonest = null;
        for (int i = 0; i < activeBuilderEndsUtc.Count; i++)
        {
            var end = activeBuilderEndsUtc[i];
            if (end <= nowUtc)
            {
                continue;
            }
            if (soonest is null || end < soonest.Value)
            {
                soonest = end;
            }
        }

        if (soonest is null)
        {
            return new UpgradeDecision(false, "no active builders finishing in the future", null);
        }

        return new UpgradeDecision(
            ShouldPause: true,
            Reason: "Hero-only mode has full dark & elixir with nothing startable; pausing until soonest builder finishes",
            PauseUntilUtc: soonest);
    }

    /// <summary>
    /// Attempts to open the Build list and force-checks foreground app ownership whenever
    /// the build click or close-button wait fails, preventing focus steals (e.g. Chrome)
    /// from being misreported as a missing Build list.
    /// </summary>
    public static async Task<bool> OpenBuildListAsync(
        GameSession session,
        Func<CancellationToken, Task<bool>> clickBuildAndWaitClose,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(clickBuildAndWaitClose);

        cancellationToken.ThrowIfCancellationRequested();
        session.Watcher.ThrowIfInterrupted();

        var opened = await clickBuildAndWaitClose(cancellationToken).ConfigureAwait(false);
        if (!opened)
        {
            await session.CheckInFrontAsync(force: true, cancellationToken).ConfigureAwait(false);
            session.RecordEvent("upgrade", "Build list did not open", screen: "village");
            return false;
        }

        return true;
    }
}
