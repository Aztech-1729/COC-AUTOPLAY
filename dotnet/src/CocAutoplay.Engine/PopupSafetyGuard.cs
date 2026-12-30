using CocAutoplay.Vision;
using OpenCvSharp;

namespace CocAutoplay.Engine;

/// <summary>
/// Action classification returned by <see cref="PopupSafetyGuard"/>.
/// </summary>
public enum PopupActionKind
{
    None,
    Tap,
    Refuse
}

/// <summary>
/// Result of evaluating a screen (or pre-matched templates) for safety-sensitive modals
/// before any generic <c>Okay</c> or <c>Confirm</c> dismissal runs.
/// </summary>
public sealed record PopupDismissAction(
    PopupActionKind Kind,
    string Modal,
    string? TemplateName = null,
    int X = 0,
    int Y = 0,
    string Reason = "")
{
    public static PopupDismissAction None { get; } = new(PopupActionKind.None, string.Empty);

    public bool Handled => Kind != PopupActionKind.None;

    public bool ShouldTap => Kind == PopupActionKind.Tap;
}

/// <summary>
/// Summary returned by <see cref="PopupSafetyGuard.ClearPopupsAsync"/>.
/// </summary>
public sealed record PopupCleanupResult(
    int HandledCount,
    bool Refused,
    string? RefusedReason = null);

/// <summary>
/// Safe modal dismissal guard mirroring Python <c>eb3ea49</c> (<c>farmbot/tasks/village.py</c>):
/// <list type="bullet">
///   <item><description><c>Confirm Exit</c> MUST run before any <c>Okay</c>/generic dismiss and taps <c>buttons/confirm_exit_cancel</c> ONLY (never <c>buttons/okay</c>).</description></item>
///   <item><description><c>Buy Deal?</c> (<c>buttons/buy_deal_title</c>) MUST close via the nearest <c>buttons/close</c> (<c>X</c>) ONLY (never <c>buttons/confirm</c> or <c>buttons/okay</c>).</description></item>
/// </list>
/// </summary>
public static class PopupSafetyGuard
{
    public const string ConfirmExitTitleTemplate = "buttons/confirm_exit_title";
    public const string ConfirmExitCancelTemplate = "buttons/confirm_exit_cancel";
    public const string BuyDealTitleTemplate = "buttons/buy_deal_title";
    public const string CloseTemplate = "buttons/close";
    public const string OkayTemplate = "buttons/okay";
    public const string ConfirmTemplate = "buttons/confirm";
    public const string TraderTitleTemplate = "trader/title";
    public const string TraderFreeLabelTemplate = "trader/free_label";
    public const string GemIconTemplate = "icons/gem";

    public const double DefaultThreshold = 0.85;
    public const double DefaultCloseThreshold = 0.80;
    public const int DefaultMaxRounds = 5;
    public const int CanonicalBuyDealReferenceWidth = 1177;
    public const int CanonicalBuyDealCloseOffsetX = 250;

    public static readonly TimeSpan DefaultSettleDelay = TimeSpan.FromMilliseconds(1500);

    private static readonly string[] ConfirmExitTitleQuery = [ConfirmExitTitleTemplate];
    private static readonly string[] ConfirmExitCancelQuery = [ConfirmExitCancelTemplate];
    private static readonly string[] BuyDealTitleQuery = [BuyDealTitleTemplate];
    private static readonly string[] CloseQuery = [CloseTemplate];
    private static readonly string[] OkayQuery = [OkayTemplate];
    private static readonly string[] GemIconQuery = [GemIconTemplate];
    private static readonly Func<TimeSpan, CancellationToken, Task> DefaultDelayAsync =
        static (span, token) => span <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(span, token);

    /// <summary>
    /// Computes the horizontal offset from the <c>Buy Deal?</c> title center to the inner
    /// modal's top-right red <c>X</c>, matching Python's <c>title.x + 250</c> at <c>1177px</c> width.
    /// </summary>
    public static int ComputeBuyDealCloseOffsetX(int screenWidth) =>
        screenWidth > 0
            ? Math.Max(1, (int)Math.Round(CanonicalBuyDealCloseOffsetX * (screenWidth / (double)CanonicalBuyDealReferenceWidth)))
            : CanonicalBuyDealCloseOffsetX;

    /// <summary>
    /// Pure safety decision function evaluated in strict priority order:
    /// <c>Confirm Exit</c> &gt; <c>Buy Deal?</c> &gt; optional generic <c>Okay</c>.
    /// </summary>
    public static PopupDismissAction EvaluateMatches(
        TemplateMatch? confirmExitTitle,
        TemplateMatch? confirmExitCancel,
        TemplateMatch? buyDealTitle,
        IReadOnlyList<TemplateMatch>? closeButtons,
        TemplateMatch? okayButton = null,
        int screenWidth = CanonicalBuyDealReferenceWidth,
        bool allowGenericOkay = false,
        bool hasGemIcon = false)
    {
        // 1. Confirm Exit ("Do you want to quit the game?") MUST run before any Okay/generic dismiss.
        if (confirmExitTitle is not null)
        {
            if (confirmExitCancel is { } cancel)
            {
                return new PopupDismissAction(
                    PopupActionKind.Tap,
                    Modal: "confirm_exit",
                    TemplateName: cancel.Name,
                    X: cancel.X,
                    Y: cancel.Y,
                    Reason: "Confirm Exit popup detected: tapping Cancel (never Okay).");
            }

            return new PopupDismissAction(
                PopupActionKind.Refuse,
                Modal: "confirm_exit",
                Reason: "Confirm Exit popup detected, but Cancel button was not found — refusing to tap Okay.");
        }

        // 2. Trader "Buy Deal?" modal MUST close via nearest red X ONLY (never Confirm/Okay).
        if (buyDealTitle is { } dealTitle)
        {
            TemplateMatch? targetClose = FindNearestCloseToBuyDeal(dealTitle, closeButtons, screenWidth);
            if (targetClose is { } close)
            {
                return new PopupDismissAction(
                    PopupActionKind.Tap,
                    Modal: "buy_deal",
                    TemplateName: close.Name,
                    X: close.X,
                    Y: close.Y,
                    Reason: "Buy Deal? confirmation popup detected: closing via nearest X (no purchase).");
            }

            return new PopupDismissAction(
                PopupActionKind.Refuse,
                Modal: "buy_deal",
                Reason: "Buy Deal? confirmation popup detected, but X button was not found — refusing to tap Confirm/Okay.");
        }

        // 3. Zero-gem safety guard: never tap generic Okay when a gem icon is visible on the modal.
        if (hasGemIcon)
        {
            if (closeButtons is { Count: > 0 })
            {
                TemplateMatch close = closeButtons[0];
                return new PopupDismissAction(
                    PopupActionKind.Tap,
                    Modal: "gem_modal",
                    TemplateName: close.Name,
                    X: close.X,
                    Y: close.Y,
                    Reason: "Gem-cost modal detected: closing via X (zero-gem policy).");
            }

            return new PopupDismissAction(
                PopupActionKind.Refuse,
                Modal: "gem_modal",
                Reason: "Gem-cost modal detected, but X button was not found — refusing to tap Okay.");
        }

        // 4. Generic Okay is permitted ONLY when neither safety-critical modal matched.
        if (allowGenericOkay && okayButton is { } okay)
        {
            return new PopupDismissAction(
                PopupActionKind.Tap,
                Modal: "generic_okay",
                TemplateName: okay.Name,
                X: okay.X,
                Y: okay.Y,
                Reason: "Generic Okay popup detected.");
        }

        return PopupDismissAction.None;
    }

    /// <summary>
    /// Evaluates a decoded BGR/BGRA screen frame using <see cref="TemplateMatcher"/> and
    /// <see cref="BattleExecutor.ResolveExistingTemplates"/> directory conventions.
    /// </summary>
    public static PopupDismissAction EvaluateScreen(
        TemplateMatcher? templates,
        Mat? screen,
        double threshold = DefaultThreshold,
        double closeThreshold = DefaultCloseThreshold,
        bool allowGenericOkay = false)
    {
        if (templates is null || screen is null || screen.Empty())
        {
            return PopupDismissAction.None;
        }

        // 1. Check Confirm Exit first; never look up buttons/okay when it matches.
        TemplateMatch? confirmExitTitle = BattleExecutor.FindBestButton(templates, screen, ConfirmExitTitleQuery, threshold);
        if (confirmExitTitle is not null)
        {
            TemplateMatch? cancel = BattleExecutor.FindBestButton(templates, screen, ConfirmExitCancelQuery, threshold);
            return EvaluateMatches(
                confirmExitTitle,
                cancel,
                buyDealTitle: null,
                closeButtons: null,
                okayButton: null,
                screenWidth: screen.Cols,
                allowGenericOkay: false);
        }

        // 2. Check Buy Deal? second; collect all buttons/close variants and select the nearest X.
        TemplateMatch? buyDealTitle = BattleExecutor.FindBestButton(templates, screen, BuyDealTitleQuery, threshold);
        if (buyDealTitle is not null)
        {
            IReadOnlyList<TemplateMatch> closeButtons = FindAllButtons(templates, screen, CloseQuery, closeThreshold);
            return EvaluateMatches(
                confirmExitTitle: null,
                confirmExitCancel: null,
                buyDealTitle,
                closeButtons,
                okayButton: null,
                screenWidth: screen.Cols,
                allowGenericOkay: false);
        }

        // 3. Optional generic Okay fallback only after safety checks pass (fail closed if icons/gem template missing).
        if (allowGenericOkay)
        {
            if (BattleExecutor.ResolveExistingTemplates(templates, GemIconQuery).Count == 0)
            {
                return new PopupDismissAction(
                    PopupActionKind.Refuse,
                    Modal: "gem_guard_missing",
                    Reason: "Zero-gem guard template 'icons/gem' is missing — refusing generic Okay tap.");
            }

            bool hasGem = BattleExecutor.FindBestButton(templates, screen, GemIconQuery, threshold) is not null;
            if (hasGem)
            {
                IReadOnlyList<TemplateMatch> closeButtons = FindAllButtons(templates, screen, CloseQuery, closeThreshold);
                return EvaluateMatches(
                    confirmExitTitle: null,
                    confirmExitCancel: null,
                    buyDealTitle: null,
                    closeButtons: closeButtons,
                    okayButton: null,
                    screenWidth: screen.Cols,
                    allowGenericOkay: true,
                    hasGemIcon: true);
            }

            TemplateMatch? okay = BattleExecutor.FindBestButton(templates, screen, OkayQuery, threshold);
            return EvaluateMatches(
                confirmExitTitle: null,
                confirmExitCancel: null,
                buyDealTitle: null,
                closeButtons: null,
                okayButton: okay,
                screenWidth: screen.Cols,
                allowGenericOkay: true,
                hasGemIcon: false);
        }

        return PopupDismissAction.None;
    }

    /// <summary>
    /// Evaluates encoded PNG/image frame bytes safely, returning <see cref="PopupDismissAction.None"/>
    /// when templates or frame bytes are absent or invalid.
    /// </summary>
    public static PopupDismissAction EvaluateFrameBytes(
        TemplateMatcher? templates,
        byte[]? frameBytes,
        double threshold = DefaultThreshold,
        double closeThreshold = DefaultCloseThreshold,
        bool allowGenericOkay = false)
    {
        if (templates is null || frameBytes is null || frameBytes.Length == 0)
        {
            return PopupDismissAction.None;
        }

        try
        {
            using var screen = Cv2.ImDecode(frameBytes, ImreadModes.Color);
            return EvaluateScreen(templates, screen, threshold, closeThreshold, allowGenericOkay);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return PopupDismissAction.None;
        }
    }

    /// <summary>
    /// Repeatedly checks for and safely dismisses popups using <paramref name="evaluateAsync"/>
    /// (or <paramref name="templates"/> over captured frames). Stops immediately on
    /// <see cref="PopupActionKind.Refuse"/> so callers never click blindly into an unguarded modal.
    /// </summary>
    public static async Task<PopupCleanupResult> ClearPopupsAsync(
        GameSession session,
        Func<CancellationToken, Task<PopupDismissAction>> evaluateAsync,
        Func<int, int, CancellationToken, Task>? tapAsync = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        int maxRounds = DefaultMaxRounds,
        TimeSpan? settleDelay = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(evaluateAsync);

        var tap = tapAsync ?? session.TapAsync;
        var delay = delayAsync ?? DefaultDelayAsync;
        var settle = settleDelay ?? DefaultSettleDelay;
        int rounds = Math.Max(0, maxRounds);
        int handled = 0;

        for (int round = 0; round < rounds; round++)
        {
            ct.ThrowIfCancellationRequested();
            session.Watcher.ThrowIfInterrupted();

            PopupDismissAction action = await evaluateAsync(ct).ConfigureAwait(false);
            if (!action.Handled)
            {
                break;
            }

            if (action.Kind == PopupActionKind.Refuse)
            {
                session.RecordEvent(
                    kind: "popup_refused",
                    message: action.Reason,
                    screen: "popup",
                    meta: new Dictionary<string, object?>
                    {
                        ["modal"] = action.Modal,
                    });
                return new PopupCleanupResult(handled, Refused: true, RefusedReason: action.Reason);
            }

            ct.ThrowIfCancellationRequested();
            session.Watcher.ThrowIfInterrupted();
            await tap(action.X, action.Y, ct).ConfigureAwait(false);
            handled++;

            session.RecordEvent(
                kind: "popup_dismissed",
                message: action.Reason,
                screen: "popup",
                meta: new Dictionary<string, object?>
                {
                    ["modal"] = action.Modal,
                    ["template"] = action.TemplateName ?? string.Empty,
                    ["x"] = action.X,
                    ["y"] = action.Y,
                });

            if (settle > TimeSpan.Zero && round < rounds - 1)
            {
                await delay(settle, ct).ConfigureAwait(false);
            }
        }

        return new PopupCleanupResult(handled, Refused: false);
    }

    private static TemplateMatch? FindNearestCloseToBuyDeal(
        TemplateMatch title,
        IReadOnlyList<TemplateMatch>? closeButtons,
        int screenWidth)
    {
        if (closeButtons is null || closeButtons.Count == 0)
        {
            return null;
        }

        int targetX = title.X + ComputeBuyDealCloseOffsetX(screenWidth);
        int targetY = title.Y;

        TemplateMatch? best = null;
        int bestDistance = int.MaxValue;
        for (int i = 0; i < closeButtons.Count; i++)
        {
            TemplateMatch candidate = closeButtons[i];
            int dist = Math.Abs(candidate.Y - targetY) + Math.Abs(candidate.X - targetX);
            if (dist < bestDistance)
            {
                bestDistance = dist;
                best = candidate;
            }
        }

        return best;
    }

    private static IReadOnlyList<TemplateMatch> FindAllButtons(
        TemplateMatcher templates,
        Mat screen,
        IEnumerable<string> namesOrAliases,
        double threshold)
    {
        IReadOnlyList<string> candidates = BattleExecutor.ResolveExistingTemplates(templates, namesOrAliases);
        if (candidates.Count == 0)
        {
            return [];
        }

        List<TemplateMatch> matches = [];
        for (int i = 0; i < candidates.Count; i++)
        {
            IReadOnlyList<TemplateMatch> found = templates.FindAll(screen, candidates[i], threshold: threshold);
            for (int j = 0; j < found.Count; j++)
            {
                matches.Add(found[j]);
            }
        }

        return matches;
    }
}
