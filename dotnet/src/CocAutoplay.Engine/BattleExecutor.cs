using System.Diagnostics;
using System.Globalization;
using CocAutoplay.Core;
using CocAutoplay.Vision;
using OpenCvSharp;

namespace CocAutoplay.Engine;

/// <summary>
/// Deployment bar card slot detected or supplied for a live battle.
/// </summary>
public sealed record BattleCardSlot(
    string Kind,
    int X,
    int Y,
    int Count = 1,
    string Label = "");

/// <summary>
/// Snapshot returned while polling an active battle for completion or early-exit rules.
/// </summary>
public sealed record BattlePollState(
    bool Ended,
    LootOffer RemainingLoot,
    bool StoragesFull = false,
    int? Stars = null,
    double? Damage = null,
    string Result = "");

/// <summary>
/// Injectable hooks enabling full unit testing of <see cref="BattleExecutor"/> with
/// zero live ADB calls or delays, while defaulting to <see cref="GameSession"/> and
/// <see cref="TemplateMatcher"/>/<see cref="LootDigitReader"/> in production.
/// </summary>
public sealed record BattleHooks(
    Func<CancellationToken, Task<byte[]?>>? CaptureFrameAsync = null,
    Func<int, int, CancellationToken, Task>? TapAsync = null,
    Func<TimeSpan, CancellationToken, Task>? DelayAsync = null,
    Func<byte[]?, CancellationToken, Task<IReadOnlyList<BattleCardSlot>>>? DiscoverCardsAsync = null,
    Func<byte[]?, LootOffer, CancellationToken, Task<BattlePollState>>? PollBattleAsync = null,
    Func<BattlePollState, LootOffer, double, CancellationToken, Task<BattleRecord?>>? ReadFinalResultAsync = null,
    Func<CancellationToken, Task<bool>>? ClickSurrenderAsync = null,
    Func<CancellationToken, Task<bool>>? ClickReturnHomeAsync = null,
    Func<double>? ClockSeconds = null,
    TemplateMatcher? Templates = null,
    IReadOnlyList<GlyphTemplate>? LootGlyphs = null,
    string? StrategyArm = null,
    TimeSpan? PollInterval = null,
    TimeSpan? ActionDelay = null,
    TimeSpan? WaveDelay = null,
    TimeSpan? SpellDelay = null,
    int? MaxPollIterations = null)
{
    /// <summary>
    /// Optional ONNX card detector used by <see cref="CardBarSlotMapper"/> when
    /// <see cref="DiscoverCardsAsync"/> is not overridden.
    /// </summary>
    public OnnxDetector? CardDetector { get; init; }

    /// <summary>
    /// Optional ONNX card classifier (<c>coc_cards_v4.onnx</c>) used by <see cref="CardBarSlotMapper"/>
    /// when <see cref="DiscoverCardsAsync"/> is not overridden.
    /// </summary>
    public CardClassifier? CardClassifier { get; init; }
}

/// <summary>
/// End-to-end live battle execution layer reusing <see cref="GameSession"/>,
/// <see cref="TemplateMatcher"/>, <see cref="LootDigitReader"/>, <see cref="AttackTask"/>,
/// and optional <see cref="OnnxDetector"/>.
/// </summary>
public static class BattleExecutor
{
    public static readonly TimeSpan DefaultActionDelay = TimeSpan.FromMilliseconds(90);
    public static readonly TimeSpan DefaultWaveDelay = TimeSpan.FromMilliseconds(350);
    public static readonly TimeSpan DefaultSpellDelay = TimeSpan.FromMilliseconds(220);
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(1);

    private const double EarlyPollWindowMaxSeconds = 15.0;
    private const double EarlyPollWindowRatio = 0.15;
    private const double EarlyPollFactor = 0.65;
    private const double MidBattlePollFactor = 1.60;
    private const double EndBattlePollProgress = 0.78;
    private const double EndBattleLootShare = 0.85;
    private const double EndBattlePollFactor = 0.55;

    private sealed record TemplateAliasRule(
        string[] Primary,
        string[] DirectoryFallbacks,
        string[] LegacyFallbacks);

    private static readonly Dictionary<string, TemplateAliasRule> ButtonAliasRules =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["return_home"] = new(
                ["buttons/return_home/return_home", "buttons/return_home/claim_reward"],
                ["buttons/return_home"],
                ["battle/return_home"]),
            ["buttons/return_home"] = new(
                ["buttons/return_home/return_home", "buttons/return_home/claim_reward"],
                ["buttons/return_home"],
                ["battle/return_home"]),
            ["battle/return_home"] = new(
                ["buttons/return_home/return_home", "buttons/return_home/claim_reward"],
                ["buttons/return_home"],
                ["battle/return_home"]),
            ["battle_end"] = new(
                ["buttons/return_home/return_home", "buttons/return_home/claim_reward"],
                ["buttons/return_home"],
                ["battle/return_home", "battle/end"]),
            ["battle/end"] = new(
                ["buttons/return_home/return_home", "buttons/return_home/claim_reward"],
                ["buttons/return_home"],
                ["battle/return_home", "battle/end"]),
            ["lockout_return_home"] = new(
                ["buttons/lockout_return_home"],
                [],
                ["buttons/return_home/return_home", "buttons/return_home"]),
            ["buttons/lockout_return_home"] = new(
                ["buttons/lockout_return_home"],
                [],
                ["buttons/return_home/return_home", "buttons/return_home"]),
            ["end_battle"] = new(
                ["buttons/end_battle/end_battle_860x672", "buttons/end_battle/end_battle", "buttons/end_battle/surrender"],
                ["buttons/end_battle"],
                ["buttons/surrender"]),
            ["buttons/end_battle"] = new(
                ["buttons/end_battle/end_battle_860x672", "buttons/end_battle/end_battle", "buttons/end_battle/surrender"],
                ["buttons/end_battle"],
                ["buttons/surrender"]),
            ["surrender"] = new(
                ["buttons/end_battle/surrender", "buttons/end_battle/end_battle_860x672", "buttons/end_battle/end_battle"],
                ["buttons/end_battle"],
                ["buttons/surrender"]),
            ["buttons/surrender"] = new(
                ["buttons/end_battle/surrender", "buttons/end_battle/end_battle_860x672", "buttons/end_battle/end_battle"],
                ["buttons/end_battle"],
                ["buttons/surrender"]),
            ["okay"] = new(
                ["buttons/okay/large", "buttons/okay/small"],
                ["buttons/okay"],
                []),
            ["buttons/okay"] = new(
                ["buttons/okay/large", "buttons/okay/small"],
                ["buttons/okay"],
                []),
            ["surrender_ok"] = new(
                ["buttons/okay/large", "buttons/okay/small"],
                ["buttons/okay"],
                ["buttons/confirm"]),
            ["confirm"] = new(["buttons/confirm"], [], []),
            ["buttons/confirm"] = new(["buttons/confirm"], [], []),
            ["confirm_exit_title"] = new(["buttons/confirm_exit_title"], [], []),
            ["buttons/confirm_exit_title"] = new(["buttons/confirm_exit_title"], [], []),
            ["confirm_exit_cancel"] = new(["buttons/confirm_exit_cancel"], [], []),
            ["buttons/confirm_exit_cancel"] = new(["buttons/confirm_exit_cancel"], [], []),
            ["buy_deal_title"] = new([], ["buttons/buy_deal_title"], []),
            ["buttons/buy_deal_title"] = new([], ["buttons/buy_deal_title"], []),
            ["close"] = new([], ["buttons/close"], []),
            ["buttons/close"] = new([], ["buttons/close"], []),
            ["trader_title"] = new(["trader/title"], [], []),
            ["trader/title"] = new(["trader/title"], [], []),
            ["trader_free"] = new(["trader/free_label"], [], []),
            ["trader/free_label"] = new(["trader/free_label"], [], []),
            ["attack"] = new(["buttons/attack"], [], []),
            ["army_attack"] = new(["buttons/attack"], [], []),
            ["buttons/attack"] = new(["buttons/attack"], [], []),
            ["battle"] = new(
                ["buttons/battle/battle", "buttons/battle/battle_sword"],
                ["buttons/battle"],
                []),
            ["buttons/battle"] = new(
                ["buttons/battle/battle", "buttons/battle/battle_sword"],
                ["buttons/battle"],
                []),
            ["next"] = new(["buttons/next"], [], []),
            ["buttons/next"] = new(["buttons/next"], [], []),
            ["find_match"] = new(["buttons/find_match"], [], []),
            ["buttons/find_match"] = new(["buttons/find_match"], [], []),
            ["chest_skip"] = new(["buttons/chest_skip"], [], []),
            ["buttons/chest_skip"] = new(["buttons/chest_skip"], [], []),
            ["chest_tap"] = new(["buttons/chest_tap"], [], []),
            ["buttons/chest_tap"] = new(["buttons/chest_tap"], [], []),
            ["event_chest"] = new(["buttons/event_chest"], [], []),
            ["buttons/event_chest"] = new(["buttons/event_chest"], [], []),
            ["continue"] = new(["buttons/continue"], [], []),
            ["buttons/continue"] = new(["buttons/continue"], [], []),
            ["pick_reward"] = new(["buttons/pick_reward"], [], []),
            ["buttons/pick_reward"] = new(["buttons/pick_reward"], [], []),
            ["star_bonus_claim"] = new(["buttons/star_bonus_claim"], [], []),
            ["buttons/star_bonus_claim"] = new(["buttons/star_bonus_claim"], [], []),
            ["daily_reward_claim"] = new(["buttons/daily_reward_claim"], [], []),
            ["buttons/daily_reward_claim"] = new(["buttons/daily_reward_claim"], [], []),
            ["unable_to_attack"] = new(["buttons/unable_to_attack"], [], []),
            ["buttons/unable_to_attack"] = new(["buttons/unable_to_attack"], [], []),
            ["layout_obstructed"] = new(["buttons/layout_obstructed"], [], []),
            ["buttons/layout_obstructed"] = new(["buttons/layout_obstructed"], [], []),
            ["obstructed_attack"] = new(["buttons/obstructed_attack"], [], []),
            ["buttons/obstructed_attack"] = new(["buttons/obstructed_attack"], [], []),
            ["speed_1x"] = new(["buttons/speed_1x"], [], []),
            ["buttons/speed_1x"] = new(["buttons/speed_1x"], [], []),
            ["speed_4x"] = new(["buttons/speed_4x"], [], []),
            ["buttons/speed_4x"] = new(["buttons/speed_4x"], [], []),
            ["try_again"] = new(["buttons/try_again"], [], []),
            ["buttons/try_again"] = new(["buttons/try_again"], [], []),
            ["reload"] = new(["buttons/reload"], [], []),
            ["buttons/reload"] = new(["buttons/reload"], [], []),
            ["new_content"] = new(["buttons/new_content"], [], []),
            ["buttons/new_content"] = new(["buttons/new_content"], [], []),
            ["new_content_refresh"] = new(["buttons/new_content_refresh"], [], []),
            ["buttons/new_content_refresh"] = new(["buttons/new_content_refresh"], [], []),
        };

    // Canonical 860x672 loot bar and battle action aliases backed by real templates/buttons/ entries.
    private static readonly Rect GoldLootRoi = new(40, 56, 130, 26);
    private static readonly Rect ElixirLootRoi = new(40, 86, 130, 26);
    private static readonly Rect DarkLootRoi = new(40, 116, 110, 24);
    private static readonly string[] ReturnHomeEndTemplates = ["battle_end", "return_home"];
    private static readonly string[] SurrenderTemplates = ["end_battle", "surrender"];
    private static readonly string[] ConfirmTemplates = ["okay", "confirm"];
    private static readonly string[] ReturnHomeTemplates = ["return_home", "lockout_return_home"];
    private static readonly string[] Speed1xTemplates = ["speed_1x"];
    private static readonly string[] Speed4xTemplates = ["speed_4x"];
    private static readonly TimeSpan ReturnHomeWaitTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan ReturnHomePollInterval = TimeSpan.FromMilliseconds(500);
    private static readonly Func<TimeSpan, CancellationToken, Task> DefaultDelayAsync =
        static (span, token) => span <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(span, token);
    private static readonly Dictionary<string, double> EmptyCornerScores =
        new(4, StringComparer.OrdinalIgnoreCase)
        {
            ["nw"] = 0.0,
            ["ne"] = 0.0,
            ["sw"] = 0.0,
            ["se"] = 0.0,
        };
    private const int DefaultReturnHomeX = 430;
    private const int DefaultReturnHomeY = 580;

    /// <summary>
    /// Expands a logical button alias (e.g. <c>"lockout_return_home"</c>, <c>"confirm"</c>,
    /// <c>"attack"</c>, <c>"next"</c>, <c>"find_match"</c>, <c>"chest_skip"</c>, <c>"chest_tap"</c>)
    /// or legacy template path onto real <c>templates/buttons/</c> paths while retaining
    /// backward-compatible fallbacks for unit tests.
    /// </summary>
    public static IReadOnlyList<string> ResolveTemplateAliases(string nameOrAlias)
    {
        string normalized = NormalizeTemplateKey(nameOrAlias);
        if (normalized.Length == 0)
        {
            return [];
        }

        if (!ButtonAliasRules.TryGetValue(normalized, out TemplateAliasRule? rule))
        {
            return [normalized];
        }

        List<string> expanded = new(rule.Primary.Length + rule.DirectoryFallbacks.Length + rule.LegacyFallbacks.Length);
        AddUnique(expanded, rule.Primary);
        AddUnique(expanded, rule.DirectoryFallbacks);
        AddUnique(expanded, rule.LegacyFallbacks);
        return expanded;
    }

    /// <summary>
    /// Resolves aliases against <paramref name="templates"/> and returns only the ordered
    /// template names that actually exist on disk. Directory fallbacks are appended only
    /// when none of a rule's exact primary files exist (avoiding false hits such as
    /// <c>buttons/return_home/war_map.png</c> during live multiplayer battle polling).
    /// </summary>
    public static IReadOnlyList<string> ResolveExistingTemplates(
        TemplateMatcher? templates,
        IEnumerable<string> namesOrAliases)
    {
        ArgumentNullException.ThrowIfNull(namesOrAliases);
        if (templates is null)
        {
            return [];
        }

        List<string> resolved = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        foreach (string raw in namesOrAliases)
        {
            string normalized = NormalizeTemplateKey(raw);
            if (normalized.Length == 0)
            {
                continue;
            }

            if (!ButtonAliasRules.TryGetValue(normalized, out TemplateAliasRule? rule))
            {
                if (seen.Add(normalized) && templates.HasTemplate(normalized))
                {
                    resolved.Add(normalized);
                }
                continue;
            }

            bool matchedPrimary = false;
            for (int i = 0; i < rule.Primary.Length; i++)
            {
                string candidate = rule.Primary[i];
                if (templates.HasTemplate(candidate))
                {
                    matchedPrimary = true;
                    if (seen.Add(candidate))
                    {
                        resolved.Add(candidate);
                    }
                }
            }

            if (!matchedPrimary)
            {
                for (int i = 0; i < rule.DirectoryFallbacks.Length; i++)
                {
                    string dirCandidate = rule.DirectoryFallbacks[i];
                    if (seen.Add(dirCandidate) && templates.HasTemplate(dirCandidate))
                    {
                        resolved.Add(dirCandidate);
                    }
                }
            }

            for (int i = 0; i < rule.LegacyFallbacks.Length; i++)
            {
                string legacy = rule.LegacyFallbacks[i];
                if (seen.Add(legacy) && templates.HasTemplate(legacy))
                {
                    resolved.Add(legacy);
                }
            }
        }

        return resolved;
    }

    /// <summary>
    /// Finds the highest-scoring matching button after alias resolution against real
    /// <c>templates/buttons/</c> entries, returning <c>null</c> if none exist or match.
    /// </summary>
    public static TemplateMatch? FindBestButton(
        TemplateMatcher? templates,
        Mat screen,
        IEnumerable<string> namesOrAliases,
        double threshold = 0.80,
        Rect? region = null)
    {
        ArgumentNullException.ThrowIfNull(screen);
        ArgumentNullException.ThrowIfNull(namesOrAliases);

        if (templates is null || screen.Empty())
        {
            return null;
        }

        IReadOnlyList<string> candidates = ResolveExistingTemplates(templates, namesOrAliases);
        return candidates.Count == 0
            ? null
            : templates.FindBest(screen, candidates, threshold: threshold, region: region);
    }

    /// <summary>
    /// Computes an adaptive battle poll delay anchored on <paramref name="baseInterval"/>:
    /// polls faster right after deployment and near battle end / high loot share, and relaxes
    /// mid-battle to reduce CPU/battery load across multi-farm runs.
    /// </summary>
    public static TimeSpan ComputeAdaptivePollDelay(
        TimeSpan baseInterval,
        double elapsedSeconds,
        double battleTimeoutSeconds,
        double lootedShare = 0.0)
    {
        if (baseInterval <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        double elapsed = double.IsFinite(elapsedSeconds) ? Math.Max(0.0, elapsedSeconds) : 0.0;
        double timeout = double.IsFinite(battleTimeoutSeconds) && battleTimeoutSeconds > 0.0
            ? battleTimeoutSeconds
            : 180.0;
        double share = double.IsFinite(lootedShare) ? Math.Clamp(lootedShare, 0.0, 1.0) : 0.0;
        double progress = Math.Clamp(elapsed / timeout, 0.0, 1.0);
        double earlyWindow = Math.Min(EarlyPollWindowMaxSeconds, timeout * EarlyPollWindowRatio);

        double factor;
        if (progress >= EndBattlePollProgress || share >= EndBattleLootShare)
        {
            factor = EndBattlePollFactor;
        }
        else if (elapsed <= earlyWindow)
        {
            factor = EarlyPollFactor;
        }
        else
        {
            factor = MidBattlePollFactor;
        }

        long ticks = Math.Max(1L, (long)Math.Round(baseInterval.Ticks * factor));
        return TimeSpan.FromTicks(ticks);
    }

    /// <summary>
    /// Executes a complete battle from scout frame capture through deployment phases,
    /// completion polling, Return Home tap, and <see cref="HistoryStore"/> /
    /// <see cref="RollingContext"/> recording.
    /// </summary>
    public static async Task<BattleRecord> ExecuteBattleAsync(
        GameSession session,
        AttackConfig cfg,
        LootOffer initialOffer,
        bool fullNoSurrender,
        CancellationToken ct,
        BattleHooks? hooks = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(cfg);

        var h = hooks ?? new BattleHooks();
        var clock = h.ClockSeconds ?? MonotonicSeconds;
        var captureFrame = h.CaptureFrameAsync ?? session.ReadFrameAsync;
        var tap = h.TapAsync ?? session.TapAsync;
        var delay = h.DelayAsync ?? DefaultDelayAsync;
        var discoverCards = h.DiscoverCardsAsync ?? ((frame, token) => DefaultDiscoverCardsAsync(frame, h.Templates, h.CardDetector, h.CardClassifier, token));
        var pollBattle = h.PollBattleAsync ?? ((frame, last, token) => DefaultPollBattleAsync(frame, last, h.Templates, h.LootGlyphs, token));
        // Defense in depth: never even bind a surrender delegate when fullNoSurrender is active.
        Func<CancellationToken, Task<bool>>? clickSurrender = fullNoSurrender
            ? null
            : (h.ClickSurrenderAsync ?? (token => DefaultClickSurrenderAsync(captureFrame, tap, delay, h.Templates, token)));

        var actionDelay = h.ActionDelay ?? DefaultActionDelay;
        var waveDelay = h.WaveDelay ?? DefaultWaveDelay;
        var spellDelay = h.SpellDelay ?? DefaultSpellDelay;
        var pollInterval = h.PollInterval ?? DefaultPollInterval;

        var startSeconds = clock();

        // Phase 1: Scout frame & battle plan (scale only when scoutFrame decodes to valid non-empty dimensions).
        GuardStep(session, ct);
        var scoutFrame = await captureFrame(ct).ConfigureAwait(false);
        bool hasFrameDims = TryDecodeImageDimensions(scoutFrame, out int frameWidth, out int frameHeight);
        var plan = BuildBattlePlan(session, cfg, scoutFrame, fullNoSurrender, hasFrameDims, frameWidth, frameHeight);
        var (fallbackReturnX, fallbackReturnY) = hasFrameDims
            ? ScaleCanonicalPoint(DefaultReturnHomeX, DefaultReturnHomeY, frameWidth, frameHeight)
            : (DefaultReturnHomeX, DefaultReturnHomeY);
        var clickReturnHome = h.ClickReturnHomeAsync ?? (token => DefaultClickReturnHomeAsync(
            captureFrame,
            tap,
            delay,
            h.Templates,
            clock,
            fallbackReturnX,
            fallbackReturnY,
            token));

        // Phase 2: Card bar discovery (single-pass partition, zero empty list allocations).
        GuardStep(session, ct);
        var cards = await discoverCards(scoutFrame, ct).ConfigureAwait(false);
        var (troops, sieges, heroes, ccCards, spells) = PartitionCards(cards);

        session.RecordEvent(
            kind: "battle_start",
            message: string.Create(CultureInfo.InvariantCulture, $"Battle started corner={plan.EntryCorner} fullNoSurrender={fullNoSurrender} G={initialOffer.Gold:N0} E={initialOffer.Elixir:N0} D={initialOffer.Dark:N0}"),
            screen: "battle",
            meta: new Dictionary<string, object?>
            {
                ["entry_corner"] = plan.EntryCorner,
                ["full_no_surrender"] = fullNoSurrender,
                ["has_detector"] = session.HasDetector,
            });

        var anchor = plan.Waves.Count > 0
            ? plan.Waves[plan.Waves.Count / 2]
            : (plan.Funnel.Count > 0 ? plan.Funnel[0] : new DeployPoint(140, 140, plan.EntryCorner, "fallback"));

        // Phase 3: Funnel deployment.
        GuardStep(session, ct);
        if (troops.Count > 0 && plan.Funnel.Count > 0)
        {
            var funnelCard = troops[0];
            await tap(funnelCard.X, funnelCard.Y, ct).ConfigureAwait(false);
            foreach (var pt in plan.Funnel)
            {
                GuardStep(session, ct);
                await tap(pt.X, pt.Y, ct).ConfigureAwait(false);
                if (actionDelay > TimeSpan.Zero)
                {
                    await delay(actionDelay, ct).ConfigureAwait(false);
                }
            }
        }

        // Phase 4: Main wave batches (deploy all troop cards, wall breakers/tanks first, spread across EffectiveSides).
        GuardStep(session, ct);
        if (troops.Count > 0 && plan.Waves.Count > 0)
        {
            var orderedTroops = OrderTroopsForDeployment(troops);
            var waveCount = Math.Clamp(cfg.Waves, 1, 5);
            var maxPerCard = cfg.MaxBatchesPerCard > 0 ? cfg.MaxBatchesPerCard : 12;
            var tapsPerBatch = Math.Clamp(cfg.TapsPerBatch, 1, maxPerCard);
            var sideWaveSets = BuildWavePointSets(
                cfg,
                plan,
                hasFrameDims ? frameWidth : AttackTask.ScreenWidth,
                hasFrameDims ? frameHeight : AttackTask.ScreenHeight);
            var cardTapsUsed = new int[orderedTroops.Count];

            for (int w = 0; w < waveCount; w++)
            {
                bool deployedAnyInWave = false;
                for (int c = 0; c < orderedTroops.Count; c++)
                {
                    int remaining = maxPerCard - cardTapsUsed[c];
                    if (remaining <= 0)
                    {
                        continue;
                    }

                    GuardStep(session, ct);
                    var card = orderedTroops[c];
                    await tap(card.X, card.Y, ct).ConfigureAwait(false);

                    int tapsThisCard = Math.Min(tapsPerBatch, remaining);
                    for (int i = 0; i < tapsThisCard; i++)
                    {
                        GuardStep(session, ct);
                        var sidePoints = sideWaveSets[i % sideWaveSets.Count];
                        var pt = sidePoints[(i / sideWaveSets.Count) % sidePoints.Count];
                        await tap(pt.X, pt.Y, ct).ConfigureAwait(false);
                        cardTapsUsed[c]++;
                        deployedAnyInWave = true;
                        if (actionDelay > TimeSpan.Zero)
                        {
                            await delay(actionDelay, ct).ConfigureAwait(false);
                        }
                    }
                }

                if (deployedAnyInWave && waveDelay > TimeSpan.Zero && w < waveCount - 1)
                {
                    await delay(waveDelay, ct).ConfigureAwait(false);
                }
            }
        }

        // Phase 5: Siege -> Heroes -> Clan Castle.
        GuardStep(session, ct);
        if (cfg.UseSiege && sieges.Count > 0)
        {
            foreach (var siege in sieges)
            {
                GuardStep(session, ct);
                await tap(siege.X, siege.Y, ct).ConfigureAwait(false);
                await tap(anchor.X, anchor.Y, ct).ConfigureAwait(false);
                if (actionDelay > TimeSpan.Zero)
                {
                    await delay(actionDelay, ct).ConfigureAwait(false);
                }
            }
        }

        GuardStep(session, ct);
        foreach (var hero in heroes)
        {
            GuardStep(session, ct);
            await tap(hero.X, hero.Y, ct).ConfigureAwait(false);
            await tap(anchor.X, anchor.Y, ct).ConfigureAwait(false);
            if (actionDelay > TimeSpan.Zero)
            {
                await delay(actionDelay, ct).ConfigureAwait(false);
            }
        }

        GuardStep(session, ct);
        foreach (var cc in ccCards)
        {
            GuardStep(session, ct);
            await tap(cc.X, cc.Y, ct).ConfigureAwait(false);
            await tap(anchor.X, anchor.Y, ct).ConfigureAwait(false);
            if (actionDelay > TimeSpan.Zero)
            {
                await delay(actionDelay, ct).ConfigureAwait(false);
            }
        }

        // Phase 6: Smart spell targets (filtered by cfg.Spells) + Speed-Up (4x).
        GuardStep(session, ct);
        var filteredSpells = FilterSpellsByConfig(spells, cfg.Spells);
        if (filteredSpells.Count > 0 && plan.Spells.Count > 0)
        {
            for (int s = 0; s < filteredSpells.Count; s++)
            {
                GuardStep(session, ct);
                var spell = filteredSpells[s];
                var drops = Math.Max(1, spell.Count);
                await tap(spell.X, spell.Y, ct).ConfigureAwait(false);
                for (int d = 0; d < drops; d++)
                {
                    GuardStep(session, ct);
                    var target = plan.Spells[(s + d) % plan.Spells.Count];
                    await tap(target.X, target.Y, ct).ConfigureAwait(false);
                    if (spellDelay > TimeSpan.Zero)
                    {
                        await delay(spellDelay, ct).ConfigureAwait(false);
                    }
                }
            }
        }

        bool speedUpTapped = false;
        if (cfg.SpeedUp && h.Templates is not null && scoutFrame is { Length: > 0 })
        {
            GuardStep(session, ct);
            speedUpTapped = await TryTapSpeedUpOnFrameAsync(scoutFrame, tap, h.Templates, ct).ConfigureAwait(false);
        }

        // Phase 7: Hero abilities.
        GuardStep(session, ct);
        if (cfg.HeroAbilities && heroes.Count > 0)
        {
            var abilityDelay = cfg.HeroAbilityDelay > 0.0
                ? TimeSpan.FromSeconds(Math.Min(cfg.HeroAbilityDelay, Math.Max(1.0, cfg.BattleTimeout)))
                : TimeSpan.Zero;
            if (abilityDelay > TimeSpan.Zero)
            {
                await delay(abilityDelay, ct).ConfigureAwait(false);
            }

            foreach (var hero in heroes)
            {
                GuardStep(session, ct);
                await tap(hero.X, hero.Y, ct).ConfigureAwait(false);
                if (actionDelay > TimeSpan.Zero)
                {
                    await delay(actionDelay, ct).ConfigureAwait(false);
                }
            }
        }

        // Phase 8: Poll battle completion with PopupSafetyGuard, adaptive delay, and strict fullNoSurrender guard.
        var battleTimeout = cfg.BattleTimeout > 0.0 ? cfg.BattleTimeout : 180.0;
        var maxIterations = h.MaxPollIterations ?? int.MaxValue;
        var initialTotalLoot = initialOffer.TotalValue;
        var lastPoll = new BattlePollState(Ended: false, RemainingLoot: initialOffer);
        var endedEarly = false;
        var timedOut = false;
        var popupRefused = false;

        for (int iter = 0; iter < maxIterations; iter++)
        {
            GuardStep(session, ct);
            var frame = await captureFrame(ct).ConfigureAwait(false);

            if (h.Templates is not null && frame is { Length: > 0 })
            {
                var safety = PopupSafetyGuard.EvaluateFrameBytes(h.Templates, frame, allowGenericOkay: false);
                if (safety.Handled)
                {
                    if (safety.ShouldTap)
                    {
                        GuardStep(session, ct);
                        await tap(safety.X, safety.Y, ct).ConfigureAwait(false);
                        session.RecordEvent(
                            kind: "popup_dismissed",
                            message: safety.Reason,
                            screen: "battle",
                            meta: new Dictionary<string, object?>
                            {
                                ["modal"] = safety.Modal,
                                ["template"] = safety.TemplateName ?? string.Empty,
                                ["x"] = safety.X,
                                ["y"] = safety.Y,
                            });

                        if (pollInterval > TimeSpan.Zero)
                        {
                            await delay(pollInterval, ct).ConfigureAwait(false);
                        }
                        continue;
                    }

                    session.RecordEvent(
                        kind: "popup_refused",
                        message: safety.Reason,
                        screen: "battle",
                        meta: new Dictionary<string, object?> { ["modal"] = safety.Modal });
                    popupRefused = true;
                    break;
                }
            }

            lastPoll = await pollBattle(frame, lastPoll.RemainingLoot, ct).ConfigureAwait(false);

            var elapsed = Math.Max(0.0, clock() - startSeconds);
            if (lastPoll.Ended)
            {
                break;
            }

            if (!speedUpTapped && cfg.SpeedUp && h.Templates is not null && frame is { Length: > 0 })
            {
                GuardStep(session, ct);
                speedUpTapped = await TryTapSpeedUpOnFrameAsync(frame, tap, h.Templates, ct).ConfigureAwait(false);
            }

            if (!fullNoSurrender && clickSurrender is not null)
            {
                var shouldEndEarly = AttackTask.ShouldEndEarly(
                    cfg,
                    lastPoll.RemainingLoot,
                    initialOffer,
                    elapsed,
                    lastPoll.StoragesFull,
                    fullNoSurrender: false);

                if (shouldEndEarly)
                {
                    GuardStep(session, ct);
                    endedEarly = await clickSurrender(ct).ConfigureAwait(false);
                    break;
                }
            }

            if (elapsed >= battleTimeout)
            {
                timedOut = true;
                break;
            }

            if (pollInterval > TimeSpan.Zero)
            {
                double lootedShare = 0.0;
                if (initialTotalLoot > 0)
                {
                    long remainingTotal = Math.Max(0L, lastPoll.RemainingLoot.TotalValue);
                    lootedShare = 1.0 - ((double)remainingTotal / initialTotalLoot);
                }

                var adaptiveDelay = ComputeAdaptivePollDelay(pollInterval, elapsed, battleTimeout, lootedShare);
                if (adaptiveDelay > TimeSpan.Zero)
                {
                    await delay(adaptiveDelay, ct).ConfigureAwait(false);
                }
            }
        }

        // Phase 9: Return Home and record result (skip blind Return Home when a guarded modal refused dismissal).
        GuardStep(session, ct);
        if (!popupRefused)
        {
            await clickReturnHome(ct).ConfigureAwait(false);
        }

        var totalDuration = Math.Max(0.0, clock() - startSeconds);
        BattleRecord? finalRecord = null;
        if (h.ReadFinalResultAsync is not null)
        {
            finalRecord = await h.ReadFinalResultAsync(lastPoll, initialOffer, totalDuration, ct).ConfigureAwait(false);
        }

        var record = finalRecord ?? BuildDefaultBattleRecord(
            session,
            initialOffer,
            lastPoll,
            totalDuration,
            endedEarly,
            timedOut,
            fullNoSurrender,
            h.StrategyArm,
            popupRefused);

        if (record.Notes.Length == 0 && fullNoSurrender)
        {
            record = record with { Notes = "full_no_surrender=true" };
        }

        var battleId = AttackTask.RecordResult(session, session.FarmName, session.AccountName, record);
        return battleId > 0 ? record with { Id = battleId } : record;
    }

    private static BattlePlan BuildBattlePlan(
        GameSession session,
        AttackConfig cfg,
        byte[]? scoutFrame,
        bool fullNoSurrender,
        bool hasFrameDims,
        int frameWidth,
        int frameHeight)
    {
        if (session.Detector is not null && scoutFrame is { Length: > 0 })
        {
            try
            {
                using var mat = Cv2.ImDecode(scoutFrame, ImreadModes.Color);
                if (!mat.Empty())
                {
                    var detections = session.Detector.Detect(mat);
                    var detectedPlan = AttackTask.PlanFromDetections(
                        detections,
                        mat.Cols,
                        mat.Rows,
                        fullNoSurrender: fullNoSurrender);
                    return hasFrameDims
                        ? AttackTask.ScalePlan(detectedPlan, frameWidth, frameHeight)
                        : detectedPlan;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Fall back to deterministic corner plan if frame decode or ONNX fails.
            }
        }

        var corner = cfg.EffectiveSides[0];
        var (nx, ny) = CornerCoordinates(corner);
        var fallbackPlan = new AttackPlan(
            corner,
            nx,
            ny,
            EmptyCornerScores,
            $"Fallback corner plan '{corner}' (detector unavailable or empty scout frame).",
            new BaseScanSummary(0, null, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, new Dictionary<string, int>(), null));
        return hasFrameDims
            ? AttackTask.BuildPlan(fallbackPlan, frameWidth, frameHeight, fullNoSurrender)
            : AttackTask.BuildPlan(fallbackPlan, fullNoSurrender);
    }

    private static Task<IReadOnlyList<BattleCardSlot>> DefaultDiscoverCardsAsync(
        byte[]? scoutFrame,
        TemplateMatcher? templates,
        OnnxDetector? cardDetector,
        CardClassifier? cardClassifier,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (scoutFrame is { Length: > 0 } && (templates is not null || cardDetector is not null || cardClassifier is not null))
        {
            try
            {
                using var screen = Cv2.ImDecode(scoutFrame, ImreadModes.Color);
                if (!screen.Empty())
                {
                    return Task.FromResult(CardBarSlotMapper.DiscoverCardSlots(
                        screen,
                        templates,
                        cardDetector,
                        cardClassifier: cardClassifier));
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Fall back cleanly to default troop slot on invalid frame bytes.
            }
        }

        return Task.FromResult<IReadOnlyList<BattleCardSlot>>([CardBarSlotMapper.ComputeFallbackTroopSlot()]);
    }

    private static Task<BattlePollState> DefaultPollBattleAsync(
        byte[]? frame,
        LootOffer lastRemaining,
        TemplateMatcher? templates,
        IReadOnlyList<GlyphTemplate>? lootGlyphs,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (frame is null || frame.Length == 0 || (templates is null && (lootGlyphs is null || lootGlyphs.Count == 0)))
        {
            return Task.FromResult(new BattlePollState(false, lastRemaining));
        }

        Mat mat;
        try
        {
            mat = Cv2.ImDecode(frame, ImreadModes.Color);
        }
        catch (OpenCvSharpException)
        {
            return Task.FromResult(new BattlePollState(false, lastRemaining));
        }

        using (mat)
        {
            if (mat.Empty())
            {
                return Task.FromResult(new BattlePollState(false, lastRemaining));
            }

            if (templates is not null)
            {
                var safety = PopupSafetyGuard.EvaluateScreen(templates, mat, allowGenericOkay: false);
                if (safety.Handled)
                {
                    return Task.FromResult(new BattlePollState(false, lastRemaining));
                }
            }

            bool ended = FindBestButton(templates, mat, ReturnHomeEndTemplates, threshold: 0.80) is not null;
            var remaining = lastRemaining;

            if (!ended && lootGlyphs is { Count: > 0 })
            {
                var goldRoi = ScaleLootRoi(GoldLootRoi, mat.Cols, mat.Rows);
                var elixirRoi = ScaleLootRoi(ElixirLootRoi, mat.Cols, mat.Rows);
                var darkRoi = ScaleLootRoi(DarkLootRoi, mat.Cols, mat.Rows);

                var gold = TryReadLootRoi(mat, goldRoi, lootGlyphs);
                var elixir = TryReadLootRoi(mat, elixirRoi, lootGlyphs);
                var dark = TryReadLootRoi(mat, darkRoi, lootGlyphs);
                remaining = new LootOffer(
                    Gold: gold.HasValue ? (int)Math.Clamp(gold.Value, 0, int.MaxValue) : lastRemaining.Gold,
                    Elixir: elixir.HasValue ? (int)Math.Clamp(elixir.Value, 0, int.MaxValue) : lastRemaining.Elixir,
                    Dark: dark.HasValue ? (int)Math.Clamp(dark.Value, 0, int.MaxValue) : lastRemaining.Dark);
            }

            return Task.FromResult(new BattlePollState(ended, remaining));
        }
    }

    private static long? TryReadLootRoi(Mat screen, Rect requestedRoi, IReadOnlyList<GlyphTemplate> glyphs)
    {
        int x0 = Math.Max(0, requestedRoi.X);
        int y0 = Math.Max(0, requestedRoi.Y);
        int x1 = Math.Min(screen.Cols, requestedRoi.X + requestedRoi.Width);
        int y1 = Math.Min(screen.Rows, requestedRoi.Y + requestedRoi.Height);
        if (x1 <= x0 || y1 <= y0)
        {
            return null;
        }

        using var crop = new Mat(screen, new Rect(x0, y0, x1 - x0, y1 - y0));
        return LootDigitReader.ReadLootFromTemplates(crop, glyphs);
    }

    private static async Task<bool> DefaultClickSurrenderAsync(
        Func<CancellationToken, Task<byte[]?>> captureFrame,
        Func<int, int, CancellationToken, Task> tap,
        Func<TimeSpan, CancellationToken, Task> delay,
        TemplateMatcher? templates,
        CancellationToken ct)
    {
        if (templates is null)
        {
            return false;
        }

        var frame = await captureFrame(ct).ConfigureAwait(false);
        if (frame is null || frame.Length == 0)
        {
            return false;
        }

        using (var screen = Cv2.ImDecode(frame, ImreadModes.Color))
        {
            if (screen.Empty())
            {
                return false;
            }
            var endBtn = FindBestButton(templates, screen, SurrenderTemplates, threshold: 0.80);
            if (endBtn is null)
            {
                return false;
            }
            await tap(endBtn.Value.X, endBtn.Value.Y, ct).ConfigureAwait(false);
        }

        await delay(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
        var confirmFrame = await captureFrame(ct).ConfigureAwait(false);
        if (confirmFrame is { Length: > 0 })
        {
            using var confirmMat = Cv2.ImDecode(confirmFrame, ImreadModes.Color);
            if (!confirmMat.Empty())
            {
                // Defense in depth: never tap Okay/Confirm if Confirm Exit, Buy Deal?, or a gem-cost modal intercepted the screen.
                var safety = PopupSafetyGuard.EvaluateScreen(templates, confirmMat, allowGenericOkay: false);
                if (safety.Handled)
                {
                    if (safety.ShouldTap)
                    {
                        await tap(safety.X, safety.Y, ct).ConfigureAwait(false);
                    }
                    return false;
                }

                // Fail closed for zero-gem policy whenever confirming surrender via Okay/Confirm.
                if (ResolveExistingTemplates(templates, [PopupSafetyGuard.GemIconTemplate]).Count == 0)
                {
                    return false;
                }

                if (FindBestButton(templates, confirmMat, [PopupSafetyGuard.GemIconTemplate], threshold: PopupSafetyGuard.DefaultThreshold) is not null)
                {
                    var closeBtn = FindBestButton(templates, confirmMat, [PopupSafetyGuard.CloseTemplate], threshold: PopupSafetyGuard.DefaultCloseThreshold);
                    if (closeBtn is not null)
                    {
                        await tap(closeBtn.Value.X, closeBtn.Value.Y, ct).ConfigureAwait(false);
                    }
                    return false;
                }

                var okBtn = FindBestButton(templates, confirmMat, ConfirmTemplates, threshold: 0.80);
                if (okBtn is not null)
                {
                    await tap(okBtn.Value.X, okBtn.Value.Y, ct).ConfigureAwait(false);
                }
            }
        }

        return true;
    }

    private static async Task<bool> DefaultClickReturnHomeAsync(
        Func<CancellationToken, Task<byte[]?>> captureFrame,
        Func<int, int, CancellationToken, Task> tap,
        Func<TimeSpan, CancellationToken, Task> delay,
        TemplateMatcher? templates,
        Func<double> clock,
        int fallbackX,
        int fallbackY,
        CancellationToken ct)
    {
        if (templates is not null)
        {
            double startSeconds = clock();
            const int maxAttempts = 8;
            double waitedSeconds = 0.0;
            bool lastFrameHadSafetyModal = false;

            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                var frame = await captureFrame(ct).ConfigureAwait(false);
                if (frame is null || frame.Length == 0)
                {
                    break;
                }

                using var screen = Cv2.ImDecode(frame, ImreadModes.Color);
                if (screen.Empty())
                {
                    break;
                }

                var safety = PopupSafetyGuard.EvaluateScreen(templates, screen, allowGenericOkay: false);
                if (safety.Handled)
                {
                    lastFrameHadSafetyModal = true;
                    if (safety.ShouldTap)
                    {
                        await tap(safety.X, safety.Y, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        return false;
                    }
                }
                else
                {
                    lastFrameHadSafetyModal = false;
                    var btn = FindBestButton(templates, screen, ReturnHomeTemplates, threshold: 0.80);
                    if (btn is not null)
                    {
                        await tap(btn.Value.X, btn.Value.Y, ct).ConfigureAwait(false);
                        return true;
                    }
                }

                double elapsedSeconds = Math.Max(waitedSeconds, clock() - startSeconds);
                if (elapsedSeconds >= ReturnHomeWaitTimeout.TotalSeconds || attempt == maxAttempts - 1)
                {
                    break;
                }

                await delay(ReturnHomePollInterval, ct).ConfigureAwait(false);
                waitedSeconds += ReturnHomePollInterval.TotalSeconds;
            }

            if (lastFrameHadSafetyModal)
            {
                return false;
            }
        }

        await tap(fallbackX, fallbackY, ct).ConfigureAwait(false);
        return true;
    }

    private static bool TryDecodeImageDimensions(byte[]? frameBytes, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (frameBytes is null || frameBytes.Length == 0)
        {
            return false;
        }

        try
        {
            using var mat = Cv2.ImDecode(frameBytes, ImreadModes.Color);
            if (!mat.Empty() && mat.Cols > 0 && mat.Rows > 0)
            {
                width = mat.Cols;
                height = mat.Rows;
                return true;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Preserve canonical coordinates for synthetic/unreadable byte buffers.
        }

        return false;
    }

    private static (int X, int Y) ScaleCanonicalPoint(int x, int y, int targetWidth, int targetHeight)
    {
        if (targetWidth <= 0 || targetHeight <= 0 ||
            (targetWidth == AttackTask.ScreenWidth && targetHeight == AttackTask.ScreenHeight))
        {
            return (x, y);
        }

        int sx = Math.Clamp((int)Math.Round(x * (targetWidth / (double)AttackTask.ScreenWidth)), 0, targetWidth - 1);
        int sy = Math.Clamp((int)Math.Round(y * (targetHeight / (double)AttackTask.ScreenHeight)), 0, targetHeight - 1);
        return (sx, sy);
    }

    private static Rect ScaleLootRoi(Rect roi, int targetWidth, int targetHeight)
    {
        if (targetWidth <= 0 || targetHeight <= 0 ||
            (targetWidth == AttackTask.ScreenWidth && targetHeight == AttackTask.ScreenHeight))
        {
            return roi;
        }

        double sx = targetWidth / (double)AttackTask.ScreenWidth;
        double sy = targetHeight / (double)AttackTask.ScreenHeight;
        int x = Math.Clamp((int)Math.Round(roi.X * sx), 0, Math.Max(0, targetWidth - 1));
        int y = Math.Clamp((int)Math.Round(roi.Y * sy), 0, Math.Max(0, targetHeight - 1));
        int w = Math.Max(1, (int)Math.Round(roi.Width * sx));
        int h = Math.Max(1, (int)Math.Round(roi.Height * sy));
        return new Rect(x, y, Math.Min(w, targetWidth - x), Math.Min(h, targetHeight - y));
    }

    private static IReadOnlyList<BattleCardSlot> OrderTroopsForDeployment(IReadOnlyList<BattleCardSlot> troops)
    {
        if (troops.Count <= 1)
        {
            return troops;
        }

        bool anyKnownPriority = false;
        for (int i = 0; i < troops.Count; i++)
        {
            if (GetTroopDeployPriority(troops[i].Label) != 2)
            {
                anyKnownPriority = true;
                break;
            }
        }

        if (!anyKnownPriority)
        {
            return troops;
        }

        return troops
            .OrderBy(static c => GetTroopDeployPriority(c.Label))
            .ToArray();
    }

    private static int GetTroopDeployPriority(string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
        {
            return 2;
        }

        string norm = label.Trim().ToLowerInvariant();
        if (norm.Contains("wall_breaker", StringComparison.Ordinal))
        {
            return 0;
        }

        if (norm is "giant" or "golem" or "ice_golem" or "lava_hound" or "yeti" or "root_rider" or
            "pekka" or "electro_titan" or "meteor_golem" or "giant_wizard_squad" or "golem_witch_squad" or "pekka_titan_squad" ||
            norm.Contains("giant", StringComparison.Ordinal) ||
            norm.Contains("golem", StringComparison.Ordinal) ||
            norm.Contains("hound", StringComparison.Ordinal))
        {
            return 1;
        }

        if (norm is "archer" or "wizard" or "minion" or "healer" or "druid" or "headhunter" or
            "apprentice_warden" or "thrower" or "healer_squad" or "minion_squad")
        {
            return 3;
        }

        return 2;
    }

    private static IReadOnlyList<IReadOnlyList<DeployPoint>> BuildWavePointSets(
        AttackConfig cfg,
        BattlePlan plan,
        int targetWidth,
        int targetHeight)
    {
        bool spread = string.Equals(cfg.Placement, "spread", StringComparison.OrdinalIgnoreCase);
        if (!spread || cfg.EffectiveSides.Count <= 1)
        {
            return [plan.Waves];
        }

        var sets = new List<IReadOnlyList<DeployPoint>>(cfg.EffectiveSides.Count)
        {
            plan.Waves,
        };

        foreach (string rawSide in cfg.EffectiveSides)
        {
            string normalized = (rawSide ?? string.Empty).Trim().ToLowerInvariant();
            if (normalized.Length == 0 || string.Equals(normalized, plan.EntryCorner, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            sets.Add(AttackTask.BuildSideWaves(normalized, targetWidth, targetHeight));
        }

        return sets;
    }

    private static IReadOnlyList<BattleCardSlot> FilterSpellsByConfig(
        IReadOnlyList<BattleCardSlot> spells,
        string? spellsSetting)
    {
        if (spells.Count == 0)
        {
            return spells;
        }

        string mode = (spellsSetting ?? "auto").Trim().ToLowerInvariant();
        if (mode is "none" or "off")
        {
            return Array.Empty<BattleCardSlot>();
        }

        if (mode == "bat")
        {
            var bats = new List<BattleCardSlot>(spells.Count);
            for (int i = 0; i < spells.Count; i++)
            {
                if (IsBatSpell(spells[i].Label))
                {
                    bats.Add(spells[i]);
                }
            }
            return bats;
        }

        if (mode is "earthquake" or "earthquakes" or "quake")
        {
            var chosen = new List<BattleCardSlot>(spells.Count);
            for (int i = 0; i < spells.Count; i++)
            {
                string label = spells[i].Label;
                if (IsBatSpell(label) || IsEarthquakeSpell(label))
                {
                    chosen.Add(spells[i]);
                }
            }
            return chosen;
        }

        // "all" / "auto" (and unknown fallback): cast all discovered spells.
        return spells;
    }

    private static bool IsBatSpell(string? label) =>
        !string.IsNullOrWhiteSpace(label) &&
        label.Contains("bat", StringComparison.OrdinalIgnoreCase);

    private static bool IsEarthquakeSpell(string? label) =>
        !string.IsNullOrWhiteSpace(label) &&
        (label.Contains("earthquake", StringComparison.OrdinalIgnoreCase) ||
         label.Contains("quake", StringComparison.OrdinalIgnoreCase));

    private static async Task<bool> TryTapSpeedUpOnFrameAsync(
        byte[]? frame,
        Func<int, int, CancellationToken, Task> tap,
        TemplateMatcher templates,
        CancellationToken ct)
    {
        if (frame is null || frame.Length == 0 ||
            ResolveExistingTemplates(templates, Speed1xTemplates).Count == 0)
        {
            return false;
        }

        try
        {
            using var screen = Cv2.ImDecode(frame, ImreadModes.Color);
            if (screen.Empty())
            {
                return false;
            }

            var speed1x = FindBestButton(templates, screen, Speed1xTemplates, threshold: 0.78);
            if (speed1x is null)
            {
                return false;
            }

            var speed4x = FindBestButton(templates, screen, Speed4xTemplates, threshold: 0.78);
            if (speed4x is not null && speed4x.Value.Score >= speed1x.Value.Score)
            {
                return true;
            }

            await tap(speed1x.Value.X, speed1x.Value.Y, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    private static BattleRecord BuildDefaultBattleRecord(
        GameSession session,
        LootOffer initialOffer,
        BattlePollState lastPoll,
        double durationS,
        bool endedEarly,
        bool timedOut,
        bool fullNoSurrender,
        string? strategyArm,
        bool popupRefused = false)
    {
        var goldLooted = Math.Max(0, initialOffer.Gold - lastPoll.RemainingLoot.Gold);
        var elixirLooted = Math.Max(0, initialOffer.Elixir - lastPoll.RemainingLoot.Elixir);
        var darkLooted = Math.Max(0, initialOffer.Dark - lastPoll.RemainingLoot.Dark);

        string result;
        if (popupRefused)
        {
            result = "popup_refused";
        }
        else if (!string.IsNullOrWhiteSpace(lastPoll.Result))
        {
            result = lastPoll.Result;
        }
        else if (endedEarly)
        {
            result = "early_exit";
        }
        else if (timedOut)
        {
            result = "timeout";
        }
        else if (lastPoll.Stars is >= 1)
        {
            result = "win";
        }
        else if (lastPoll.Ended)
        {
            result = "complete";
        }
        else
        {
            result = "complete";
        }

        return new BattleRecord(
            Ts: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
            Farm: session.FarmName,
            Account: session.AccountName,
            Gold: goldLooted,
            Elixir: elixirLooted,
            Dark: darkLooted,
            Stars: lastPoll.Stars,
            Damage: lastPoll.Damage,
            DurationS: Math.Round(durationS, 2),
            StrategyArm: strategyArm ?? string.Empty,
            Result: result,
            Notes: fullNoSurrender ? "full_no_surrender=true" : string.Empty);
    }

    private static (
        IReadOnlyList<BattleCardSlot> Troops,
        IReadOnlyList<BattleCardSlot> Sieges,
        IReadOnlyList<BattleCardSlot> Heroes,
        IReadOnlyList<BattleCardSlot> CcCards,
        IReadOnlyList<BattleCardSlot> Spells) PartitionCards(IReadOnlyList<BattleCardSlot> cards)
    {
        List<BattleCardSlot>? troops = null;
        List<BattleCardSlot>? sieges = null;
        List<BattleCardSlot>? heroes = null;
        List<BattleCardSlot>? ccCards = null;
        List<BattleCardSlot>? spells = null;

        for (int i = 0; i < cards.Count; i++)
        {
            var card = cards[i];
            var kind = card.Kind;
            if (string.Equals(kind, "troop", StringComparison.OrdinalIgnoreCase))
            {
                (troops ??= new List<BattleCardSlot>()).Add(card);
            }
            else if (string.Equals(kind, "siege", StringComparison.OrdinalIgnoreCase))
            {
                (sieges ??= new List<BattleCardSlot>()).Add(card);
            }
            else if (string.Equals(kind, "hero", StringComparison.OrdinalIgnoreCase))
            {
                (heroes ??= new List<BattleCardSlot>()).Add(card);
            }
            else if (string.Equals(kind, "cc", StringComparison.OrdinalIgnoreCase))
            {
                (ccCards ??= new List<BattleCardSlot>()).Add(card);
            }
            else if (string.Equals(kind, "spell", StringComparison.OrdinalIgnoreCase))
            {
                (spells ??= new List<BattleCardSlot>()).Add(card);
            }
        }

        return (
            troops ?? (IReadOnlyList<BattleCardSlot>)Array.Empty<BattleCardSlot>(),
            sieges ?? (IReadOnlyList<BattleCardSlot>)Array.Empty<BattleCardSlot>(),
            heroes ?? (IReadOnlyList<BattleCardSlot>)Array.Empty<BattleCardSlot>(),
            ccCards ?? (IReadOnlyList<BattleCardSlot>)Array.Empty<BattleCardSlot>(),
            spells ?? (IReadOnlyList<BattleCardSlot>)Array.Empty<BattleCardSlot>());
    }

    private static (float X, float Y) CornerCoordinates(string? corner) =>
        (corner ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "ne" => (0.85f, 0.15f),
            "sw" => (0.15f, 0.85f),
            "se" => (0.85f, 0.85f),
            _ => (0.15f, 0.15f),
        };

    private static void GuardStep(GameSession session, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        session.Watcher.ThrowIfInterrupted();
    }

    private static string NormalizeTemplateKey(string? nameOrAlias)
    {
        if (string.IsNullOrWhiteSpace(nameOrAlias))
        {
            return string.Empty;
        }

        string normalized = nameOrAlias.Trim().Replace('\\', '/').TrimStart('/');
        if (normalized.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[..^4];
        }

        return normalized;
    }

    private static void AddUnique(List<string> target, string[] items)
    {
        for (int i = 0; i < items.Length; i++)
        {
            string item = items[i];
            if (!target.Contains(item, StringComparer.OrdinalIgnoreCase))
            {
                target.Add(item);
            }
        }
    }

    private static double MonotonicSeconds() =>
        Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
}
