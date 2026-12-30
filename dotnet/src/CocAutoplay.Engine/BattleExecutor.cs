using System.Diagnostics;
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
    int? MaxPollIterations = null);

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

    // Canonical 860x672 loot bar and Return Home ROIs used by default template/glyph readers.
    private static readonly Rect GoldLootRoi = new(40, 56, 130, 26);
    private static readonly Rect ElixirLootRoi = new(40, 86, 130, 26);
    private static readonly Rect DarkLootRoi = new(40, 116, 110, 24);
    private const int DefaultReturnHomeX = 430;
    private const int DefaultReturnHomeY = 580;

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
        var delay = h.DelayAsync ?? (static (span, token) => span <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(span, token));
        var discoverCards = h.DiscoverCardsAsync ?? ((frame, token) => DefaultDiscoverCardsAsync(frame, h.Templates, token));
        var pollBattle = h.PollBattleAsync ?? ((frame, last, token) => DefaultPollBattleAsync(frame, last, h.Templates, h.LootGlyphs, token));
        var clickSurrender = h.ClickSurrenderAsync ?? (token => DefaultClickSurrenderAsync(captureFrame, tap, delay, h.Templates, token));
        var clickReturnHome = h.ClickReturnHomeAsync ?? (token => DefaultClickReturnHomeAsync(captureFrame, tap, h.Templates, token));

        var actionDelay = h.ActionDelay ?? DefaultActionDelay;
        var waveDelay = h.WaveDelay ?? DefaultWaveDelay;
        var spellDelay = h.SpellDelay ?? DefaultSpellDelay;
        var pollInterval = h.PollInterval ?? DefaultPollInterval;

        var startSeconds = clock();

        // Phase 1: Scout frame & battle plan.
        GuardStep(session, ct);
        var scoutFrame = await captureFrame(ct).ConfigureAwait(false);
        var plan = BuildBattlePlan(session, cfg, scoutFrame, fullNoSurrender);

        // Phase 2: Card bar discovery.
        GuardStep(session, ct);
        var cards = await discoverCards(scoutFrame, ct).ConfigureAwait(false);
        var troops = FilterCards(cards, "troop");
        var sieges = FilterCards(cards, "siege");
        var heroes = FilterCards(cards, "hero");
        var ccCards = FilterCards(cards, "cc");
        var spells = FilterCards(cards, "spell");

        session.RecordEvent(
            kind: "battle_start",
            message: $"Battle started corner={plan.EntryCorner} fullNoSurrender={fullNoSurrender} G={initialOffer.Gold:N0} E={initialOffer.Elixir:N0} D={initialOffer.Dark:N0}",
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

        // Phase 4: Main wave batches.
        GuardStep(session, ct);
        if (troops.Count > 0 && plan.Waves.Count > 0)
        {
            var waveCount = Math.Clamp(cfg.Waves, 1, 5);
            var maxPerCard = cfg.MaxBatchesPerCard > 0 ? cfg.MaxBatchesPerCard : 12;
            var tapsPerWave = Math.Clamp(cfg.TapsPerBatch, 1, maxPerCard);

            for (int w = 0; w < waveCount; w++)
            {
                GuardStep(session, ct);
                var card = troops[w % troops.Count];
                await tap(card.X, card.Y, ct).ConfigureAwait(false);

                for (int i = 0; i < tapsPerWave; i++)
                {
                    GuardStep(session, ct);
                    var pt = plan.Waves[i % plan.Waves.Count];
                    await tap(pt.X, pt.Y, ct).ConfigureAwait(false);
                    if (actionDelay > TimeSpan.Zero)
                    {
                        await delay(actionDelay, ct).ConfigureAwait(false);
                    }
                }

                if (waveDelay > TimeSpan.Zero && w < waveCount - 1)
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

        // Phase 6: Smart spell targets.
        GuardStep(session, ct);
        if (spells.Count > 0 && plan.Spells.Count > 0)
        {
            for (int s = 0; s < spells.Count; s++)
            {
                GuardStep(session, ct);
                var spell = spells[s];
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

        // Phase 8: Poll battle completion respecting fullNoSurrender.
        var battleTimeout = cfg.BattleTimeout > 0.0 ? cfg.BattleTimeout : 180.0;
        var maxIterations = h.MaxPollIterations ?? int.MaxValue;
        var lastPoll = new BattlePollState(Ended: false, RemainingLoot: initialOffer);
        var endedEarly = false;
        var timedOut = false;

        for (int iter = 0; iter < maxIterations; iter++)
        {
            GuardStep(session, ct);
            var frame = await captureFrame(ct).ConfigureAwait(false);
            lastPoll = await pollBattle(frame, lastPoll.RemainingLoot, ct).ConfigureAwait(false);

            var elapsed = Math.Max(0.0, clock() - startSeconds);
            if (lastPoll.Ended)
            {
                break;
            }

            var shouldEndEarly = AttackTask.ShouldEndEarly(
                cfg,
                lastPoll.RemainingLoot,
                initialOffer,
                elapsed,
                lastPoll.StoragesFull,
                fullNoSurrender);

            if (shouldEndEarly && !fullNoSurrender)
            {
                GuardStep(session, ct);
                await clickSurrender(ct).ConfigureAwait(false);
                endedEarly = true;
                break;
            }

            if (elapsed >= battleTimeout)
            {
                timedOut = true;
                break;
            }

            if (pollInterval > TimeSpan.Zero)
            {
                await delay(pollInterval, ct).ConfigureAwait(false);
            }
        }

        // Phase 9: Return Home and record result.
        GuardStep(session, ct);
        await clickReturnHome(ct).ConfigureAwait(false);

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
            h.StrategyArm);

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
        bool fullNoSurrender)
    {
        if (session.Detector is not null && scoutFrame is { Length: > 0 })
        {
            try
            {
                using var mat = Cv2.ImDecode(scoutFrame, ImreadModes.Color);
                if (!mat.Empty())
                {
                    var detections = session.Detector.Detect(mat);
                    return AttackTask.PlanFromDetections(
                        detections,
                        mat.Cols,
                        mat.Rows,
                        fullNoSurrender: fullNoSurrender);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Fall back to deterministic corner plan if frame decode or ONNX fails.
            }
        }

        var corner = cfg.EffectiveSides[0];
        var (nx, ny) = CornerCoordinates(corner);
        var scores = new Dictionary<string, double>(4, StringComparer.OrdinalIgnoreCase)
        {
            ["nw"] = 0.0,
            ["ne"] = 0.0,
            ["sw"] = 0.0,
            ["se"] = 0.0,
        };
        var fallbackPlan = new AttackPlan(
            corner,
            nx,
            ny,
            scores,
            $"Fallback corner plan '{corner}' (detector unavailable or empty scout frame).",
            new BaseScanSummary(0, null, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, new Dictionary<string, int>(), null));
        return AttackTask.BuildPlan(fallbackPlan, fullNoSurrender);
    }

    private static Task<IReadOnlyList<BattleCardSlot>> DefaultDiscoverCardsAsync(
        byte[]? scoutFrame,
        TemplateMatcher? templates,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var slots = new List<BattleCardSlot>();

        if (templates is not null && scoutFrame is { Length: > 0 })
        {
            using var screen = Cv2.ImDecode(scoutFrame, ImreadModes.Color);
            if (!screen.Empty())
            {
                var cardBar = new Rect(0, Math.Max(0, screen.Rows - 110), screen.Cols, Math.Min(110, screen.Rows));
                TryAddCardTemplate(templates, screen, cardBar, "cards/troop", "troop", slots);
                TryAddCardTemplate(templates, screen, cardBar, "cards/siege", "siege", slots);
                TryAddCardTemplate(templates, screen, cardBar, "cards/hero", "hero", slots);
                TryAddCardTemplate(templates, screen, cardBar, "cards/cc", "cc", slots);
                TryAddCardTemplate(templates, screen, cardBar, "cards/spell", "spell", slots);
            }
        }

        if (slots.Count == 0)
        {
            slots.Add(new BattleCardSlot("troop", 110, 622, 1, "default_troop"));
        }

        return Task.FromResult<IReadOnlyList<BattleCardSlot>>(slots);
    }

    private static void TryAddCardTemplate(
        TemplateMatcher templates,
        Mat screen,
        Rect cardBar,
        string templateName,
        string kind,
        List<BattleCardSlot> slots)
    {
        foreach (var hit in templates.FindAll(screen, templateName, threshold: 0.78, region: cardBar, maxMatches: 8))
        {
            slots.Add(new BattleCardSlot(kind, hit.X, hit.Y, 1, hit.Name));
        }
    }

    private static Task<BattlePollState> DefaultPollBattleAsync(
        byte[]? frame,
        LootOffer lastRemaining,
        TemplateMatcher? templates,
        IReadOnlyList<GlyphTemplate>? lootGlyphs,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (frame is null || frame.Length == 0)
        {
            return Task.FromResult(new BattlePollState(false, lastRemaining));
        }

        using var mat = Cv2.ImDecode(frame, ImreadModes.Color);
        if (mat.Empty())
        {
            return Task.FromResult(new BattlePollState(false, lastRemaining));
        }

        bool ended = templates?.FindBest(mat, ["buttons/return_home", "battle/return_home", "battle/end"], threshold: 0.80) is not null;
        var remaining = lastRemaining;

        if (!ended && lootGlyphs is { Count: > 0 })
        {
            var gold = TryReadLootRoi(mat, GoldLootRoi, lootGlyphs);
            var elixir = TryReadLootRoi(mat, ElixirLootRoi, lootGlyphs);
            var dark = TryReadLootRoi(mat, DarkLootRoi, lootGlyphs);
            remaining = new LootOffer(
                Gold: gold.HasValue ? (int)Math.Clamp(gold.Value, 0, int.MaxValue) : lastRemaining.Gold,
                Elixir: elixir.HasValue ? (int)Math.Clamp(elixir.Value, 0, int.MaxValue) : lastRemaining.Elixir,
                Dark: dark.HasValue ? (int)Math.Clamp(dark.Value, 0, int.MaxValue) : lastRemaining.Dark);
        }

        return Task.FromResult(new BattlePollState(ended, remaining));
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
            var endBtn = templates.FindBest(screen, ["buttons/end_battle", "buttons/surrender"], threshold: 0.80);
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
            var okBtn = confirmMat.Empty()
                ? null
                : templates.FindBest(confirmMat, ["buttons/okay", "buttons/confirm"], threshold: 0.80);
            if (okBtn is not null)
            {
                await tap(okBtn.Value.X, okBtn.Value.Y, ct).ConfigureAwait(false);
            }
        }

        return true;
    }

    private static async Task<bool> DefaultClickReturnHomeAsync(
        Func<CancellationToken, Task<byte[]?>> captureFrame,
        Func<int, int, CancellationToken, Task> tap,
        TemplateMatcher? templates,
        CancellationToken ct)
    {
        if (templates is not null)
        {
            var frame = await captureFrame(ct).ConfigureAwait(false);
            if (frame is { Length: > 0 })
            {
                using var screen = Cv2.ImDecode(frame, ImreadModes.Color);
                var btn = screen.Empty()
                    ? null
                    : templates.FindBest(screen, ["buttons/return_home", "battle/return_home"], threshold: 0.80);
                if (btn is not null)
                {
                    await tap(btn.Value.X, btn.Value.Y, ct).ConfigureAwait(false);
                    return true;
                }
            }
        }

        await tap(DefaultReturnHomeX, DefaultReturnHomeY, ct).ConfigureAwait(false);
        return true;
    }

    private static BattleRecord BuildDefaultBattleRecord(
        GameSession session,
        LootOffer initialOffer,
        BattlePollState lastPoll,
        double durationS,
        bool endedEarly,
        bool timedOut,
        bool fullNoSurrender,
        string? strategyArm)
    {
        var goldLooted = Math.Max(0, initialOffer.Gold - lastPoll.RemainingLoot.Gold);
        var elixirLooted = Math.Max(0, initialOffer.Elixir - lastPoll.RemainingLoot.Elixir);
        var darkLooted = Math.Max(0, initialOffer.Dark - lastPoll.RemainingLoot.Dark);

        string result;
        if (!string.IsNullOrWhiteSpace(lastPoll.Result))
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

    private static List<BattleCardSlot> FilterCards(IReadOnlyList<BattleCardSlot> cards, string kind)
    {
        var list = new List<BattleCardSlot>();
        for (int i = 0; i < cards.Count; i++)
        {
            if (string.Equals(cards[i].Kind, kind, StringComparison.OrdinalIgnoreCase))
            {
                list.Add(cards[i]);
            }
        }
        return list;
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

    private static double MonotonicSeconds() =>
        Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
}
