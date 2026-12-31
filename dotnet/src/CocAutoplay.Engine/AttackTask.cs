using System.Globalization;
using CocAutoplay.Core;
using CocAutoplay.Vision;

namespace CocAutoplay.Engine;

/// <summary>
/// Single clamped troop or spell deployment coordinate in the canonical <c>860x672</c> frame space.
/// </summary>
public readonly record struct DeployPoint(int X, int Y, string Side, string Role);

/// <summary>
/// Deterministic multi-phase deployment plan produced from a <see cref="BasePlanner"/> <see cref="AttackPlan"/>.
/// </summary>
public sealed record BattlePlan(
    string EntryCorner,
    IReadOnlyList<DeployPoint> Funnel,
    IReadOnlyList<DeployPoint> Waves,
    IReadOnlyList<DeployPoint> Spells,
    bool FullNoSurrender);

/// <summary>
/// Deterministic battle planning, early-exit evaluation, and history recording.
/// </summary>
public static class AttackTask
{
    public const int ScreenWidth = 860;
    public const int ScreenHeight = 672;

    private const int MarginX = 24;
    private const int MarginTop = 24;
    private const int MarginBottom = 96; // keep clear of troop deployment bar
    private const int FunnelCount = 2;
    private const int SpellCount = 3;
    private const double FunnelHalfSpan = 110.0;
    private const double WaveHalfSpan = 80.0;
    private const double MaxNormalizedDiagonal = 1.4142135623730951;

    private static readonly double[] WaveNormalizedPositions = [0.0, 0.25, 0.5, 0.75, 1.0];

    /// <summary>
    /// Computes deterministic funnel, main wave, and spell target points clamped safely within <c>860x672</c>.
    /// </summary>
    public static BattlePlan BuildPlan(AttackPlan plan, bool fullNoSurrender = false)
    {
        ArgumentNullException.ThrowIfNull(plan);

        var side = NormalizeCorner(plan.EntryCorner);
        var nx = float.IsFinite(plan.EntryNormalizedX) ? Math.Clamp(plan.EntryNormalizedX, 0.08f, 0.92f) : 0.15f;
        var ny = float.IsFinite(plan.EntryNormalizedY) ? Math.Clamp(plan.EntryNormalizedY, 0.08f, 0.80f) : 0.15f;

        double anchorX = Math.Clamp(nx * (ScreenWidth - 1), MarginX, ScreenWidth - 1 - MarginX);
        double anchorY = Math.Clamp(ny * (ScreenHeight - 1), MarginTop, ScreenHeight - 1 - MarginBottom);

        const double coreX = ScreenWidth * 0.50;
        const double coreY = ScreenHeight * 0.44;

        double dx = coreX - anchorX;
        double dy = coreY - anchorY;
        double len = Math.Sqrt((dx * dx) + (dy * dy));
        if (len < 1e-3)
        {
            dx = 1.0;
            dy = 1.0;
            len = Math.Sqrt(2.0);
        }

        double ux = dx / len;
        double uy = dy / len;
        double tx = -uy;
        double ty = ux;

        var (funnelStart, funnelEnd) = ComputeSpreadRange(anchorX, anchorY, tx, ty, FunnelHalfSpan);
        var funnel = new DeployPoint[FunnelCount];
        funnel[0] = MakePoint(anchorX + (tx * funnelStart), anchorY + (ty * funnelStart), side, "funnel");
        funnel[1] = MakePoint(anchorX + (tx * funnelEnd), anchorY + (ty * funnelEnd), side, "funnel");

        double waveBaseX = Math.Clamp(anchorX + (ux * 22.0), MarginX, ScreenWidth - 1 - MarginX);
        double waveBaseY = Math.Clamp(anchorY + (uy * 22.0), MarginTop, ScreenHeight - 1 - MarginBottom);
        var (waveStart, waveEnd) = ComputeSpreadRange(waveBaseX, waveBaseY, tx, ty, WaveHalfSpan);
        double waveSpan = waveEnd - waveStart;

        var waves = new DeployPoint[WaveNormalizedPositions.Length];
        for (int i = 0; i < WaveNormalizedPositions.Length; i++)
        {
            double offset = waveStart + (waveSpan * WaveNormalizedPositions[i]);
            waves[i] = MakePoint(
                waveBaseX + (tx * offset),
                waveBaseY + (ty * offset),
                side,
                "main_wave");
        }

        var spells = new DeployPoint[SpellCount];
        spells[0] = MakePoint(anchorX + (dx * 0.42) - (tx * 36.0), anchorY + (dy * 0.42) - (ty * 36.0), side, "spell");
        spells[1] = MakePoint(anchorX + (dx * 0.62) + (tx * 36.0), anchorY + (dy * 0.62) + (ty * 36.0), side, "spell");
        spells[2] = MakePoint(anchorX + (dx * 0.85), anchorY + (dy * 0.85), side, "spell");

        return new BattlePlan(side, funnel, waves, spells, fullNoSurrender);
    }

    /// <summary>
    /// Computes deterministic funnel, main wave, and spell target points scaled to
    /// <paramref name="targetWidth"/> x <paramref name="targetHeight"/>.
    /// </summary>
    public static BattlePlan BuildPlan(
        AttackPlan plan,
        int targetWidth,
        int targetHeight,
        bool fullNoSurrender = false)
    {
        var canonical = BuildPlan(plan, fullNoSurrender);
        return ScalePlan(canonical, targetWidth, targetHeight);
    }

    /// <summary>
    /// Scales a canonical <c>860x672</c> <see cref="DeployPoint"/> to <paramref name="targetWidth"/> x <paramref name="targetHeight"/>.
    /// Returns the point unchanged when target dimensions are non-positive or match <c>860x672</c>.
    /// </summary>
    public static DeployPoint ScalePoint(DeployPoint point, int targetWidth, int targetHeight)
    {
        if (targetWidth <= 0 || targetHeight <= 0 ||
            (targetWidth == ScreenWidth && targetHeight == ScreenHeight))
        {
            return point;
        }

        int x = Math.Clamp((int)Math.Round(point.X * (targetWidth / (double)ScreenWidth)), 0, targetWidth - 1);
        int y = Math.Clamp((int)Math.Round(point.Y * (targetHeight / (double)ScreenHeight)), 0, targetHeight - 1);
        return point with { X = x, Y = y };
    }

    /// <summary>
    /// Scales all funnel, wave, and spell coordinates of a canonical <see cref="BattlePlan"/>
    /// to <paramref name="targetWidth"/> x <paramref name="targetHeight"/>.
    /// </summary>
    public static BattlePlan ScalePlan(BattlePlan plan, int targetWidth, int targetHeight)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (targetWidth <= 0 || targetHeight <= 0 ||
            (targetWidth == ScreenWidth && targetHeight == ScreenHeight))
        {
            return plan;
        }

        var funnel = new DeployPoint[plan.Funnel.Count];
        for (int i = 0; i < plan.Funnel.Count; i++)
        {
            funnel[i] = ScalePoint(plan.Funnel[i], targetWidth, targetHeight);
        }

        var waves = new DeployPoint[plan.Waves.Count];
        for (int i = 0; i < plan.Waves.Count; i++)
        {
            waves[i] = ScalePoint(plan.Waves[i], targetWidth, targetHeight);
        }

        var spells = new DeployPoint[plan.Spells.Count];
        for (int i = 0; i < plan.Spells.Count; i++)
        {
            spells[i] = ScalePoint(plan.Spells[i], targetWidth, targetHeight);
        }

        return plan with
        {
            Funnel = funnel,
            Waves = waves,
            Spells = spells,
        };
    }

    /// <summary>
    /// Builds deterministic main-wave deploy points for a single corner (<c>nw</c>, <c>ne</c>,
    /// <c>sw</c>, or <c>se</c>) scaled to <paramref name="targetWidth"/> x <paramref name="targetHeight"/>.
    /// </summary>
    public static IReadOnlyList<DeployPoint> BuildSideWaves(
        string corner,
        int targetWidth = ScreenWidth,
        int targetHeight = ScreenHeight)
    {
        string normalized = NormalizeCorner(corner);
        (float nx, float ny) = normalized switch
        {
            "ne" => (0.85f, 0.15f),
            "sw" => (0.15f, 0.85f),
            "se" => (0.85f, 0.85f),
            _ => (0.15f, 0.15f),
        };

        var dummy = new AttackPlan(
            normalized,
            nx,
            ny,
            new Dictionary<string, double>(0),
            string.Empty,
            new BaseScanSummary(0, null, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, new Dictionary<string, int>()));

        return BuildPlan(dummy, targetWidth, targetHeight).Waves;
    }

    /// <summary>
    /// Computes a deterministic confidence score in <c>[0, 1]</c> reflecting threat/Air Sweeper
    /// avoidance of the selected entry corner and proximity to the detected Town Hall.
    /// </summary>
    public static double ComputeEntryConfidence(AttackPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        var entryCorner = NormalizeCorner(plan.EntryCorner);
        double nx = float.IsFinite(plan.EntryNormalizedX) ? Math.Clamp(plan.EntryNormalizedX, 0.0f, 1.0f) : 0.15;
        double ny = float.IsFinite(plan.EntryNormalizedY) ? Math.Clamp(plan.EntryNormalizedY, 0.0f, 1.0f) : 0.15;

        int airSweeperCount = plan.Summary?.AirSweeperCount ?? 0;

        // Single-pass scan over corner threat scores with zero allocations.
        int validCorners = 0;
        double maxScore = double.NegativeInfinity;
        double chosenScore = double.NaN;
        double minScore = double.PositiveInfinity;

        var scores = plan.CornerThreatScores;
        if (scores is not null)
        {
            if (scores.TryGetValue(entryCorner, out double direct) && double.IsFinite(direct))
            {
                chosenScore = Math.Max(0.0, direct);
            }

            foreach (var kvp in scores)
            {
                if (!double.IsFinite(kvp.Value))
                {
                    continue;
                }

                double val = Math.Max(0.0, kvp.Value);
                validCorners++;
                if (val > maxScore)
                {
                    maxScore = val;
                }
                if (val < minScore)
                {
                    minScore = val;
                }
                if (double.IsNaN(chosenScore) && string.Equals(kvp.Key?.Trim(), entryCorner, StringComparison.OrdinalIgnoreCase))
                {
                    chosenScore = val;
                }
            }
        }

        double sweeperAvoidance;
        if (validCorners == 0 || !double.IsFinite(maxScore) || maxScore <= 1e-9)
        {
            sweeperAvoidance = 0.50;
        }
        else
        {
            if (double.IsNaN(chosenScore))
            {
                chosenScore = minScore;
            }

            double relativeAvoidance = Math.Clamp((maxScore - chosenScore) / maxScore, 0.0, 1.0);
            double absoluteSafety = 1.0 / (1.0 + (chosenScore / 12.0));
            sweeperAvoidance = airSweeperCount > 0
                ? (0.70 * relativeAvoidance) + (0.30 * absoluteSafety)
                : (0.55 * relativeAvoidance) + (0.45 * absoluteSafety);
        }

        double thProximity = 0.50;
        if (plan.Summary?.TownHallCenter is { } thCenter &&
            float.IsFinite(thCenter.X) &&
            float.IsFinite(thCenter.Y))
        {
            bool alreadyNormalized = thCenter.X is >= 0f and <= 1f && thCenter.Y is >= 0f and <= 1f;
            double thNx = alreadyNormalized
                ? thCenter.X
                : Math.Clamp(thCenter.X / (double)ScreenWidth, 0.0, 1.0);
            double thNy = alreadyNormalized
                ? thCenter.Y
                : Math.Clamp(thCenter.Y / (double)ScreenHeight, 0.0, 1.0);

            double dx = thNx - nx;
            double dy = thNy - ny;
            double dist = Math.Sqrt((dx * dx) + (dy * dy));
            thProximity = Math.Clamp(1.0 - (dist / MaxNormalizedDiagonal), 0.0, 1.0);
        }

        double confidence = (0.70 * sweeperAvoidance) + (0.30 * thProximity);
        return Math.Round(Math.Clamp(confidence, 0.0, 1.0), 4);
    }

    /// <summary>
    /// Convenience pipeline combining <see cref="BasePlanner.PlanAttack"/> and <see cref="BuildPlan"/>.
    /// </summary>
    public static BattlePlan PlanFromDetections(
        IReadOnlyList<Detection> detections,
        int imageWidth,
        int imageHeight,
        int? townHallLevel = null,
        IReadOnlyList<SweeperArc>? sweeperArcs = null,
        bool fullNoSurrender = false)
    {
        var plan = BasePlanner.PlanAttack(detections, imageWidth, imageHeight, townHallLevel, sweeperArcs);
        return BuildPlan(plan, fullNoSurrender);
    }

    /// <summary>
    /// Evaluates whether an ongoing battle should end early. Always returns <c>false</c> when
    /// <paramref name="fullNoSurrender"/> is true or when every early-exit rule is disabled.
    /// </summary>
    public static bool ShouldEndEarly(
        AttackConfig cfg,
        LootOffer remaining,
        LootOffer initial,
        double elapsedSeconds,
        bool storagesFull,
        bool fullNoSurrender)
    {
        ArgumentNullException.ThrowIfNull(cfg);

        if (fullNoSurrender)
        {
            return false;
        }

        if (cfg.EndWhenFull && storagesFull)
        {
            return true;
        }

        if (cfg.EndAtLootShare > 0.0)
        {
            var initialTotal = initial.TotalValue;
            if (initialTotal > 0)
            {
                var remainingTotal = Math.Max(0L, remaining.TotalValue);
                var lootedShare = 1.0 - ((double)remainingTotal / initialTotal);
                if (lootedShare >= cfg.EndAtLootShare)
                {
                    return true;
                }
            }
        }

        if (cfg.EndWhenNoLoot && cfg.NoLootSeconds > 0.0 && elapsedSeconds >= cfg.NoLootSeconds)
        {
            if (initial.TotalValue > 0 && remaining.TotalValue <= 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Persists a completed battle record to <see cref="GameSession.History"/> (when configured)
    /// and pushes a matching <c>battle</c> summary event into the session history/rolling log.
    /// </summary>
    public static long RecordResult(GameSession session, string farm, string account, BattleRecord record)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(record);

        var farmName = !string.IsNullOrEmpty(farm) ? farm : (record.Farm.Length > 0 ? record.Farm : session.FarmName);
        var accountName = !string.IsNullOrEmpty(account) ? account : (record.Account.Length > 0 ? record.Account : session.AccountName);
        var ts = record.Ts > 0.0 ? record.Ts : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        var summary = string.Create(CultureInfo.InvariantCulture, $"G={record.Gold:N0} E={record.Elixir:N0} D={record.Dark:N0}")
            + (record.Stars.HasValue ? string.Create(CultureInfo.InvariantCulture, $" stars={record.Stars.Value}") : string.Empty)
            + (record.Result.Length > 0 ? $" ({record.Result})" : string.Empty);

        long battleId = 0L;
        if (session.History is not null)
        {
            battleId = session.History.RecordBattle(
                farm: farmName,
                account: accountName,
                gold: record.Gold,
                elixir: record.Elixir,
                dark: record.Dark,
                stars: record.Stars,
                damage: record.Damage,
                durationS: record.DurationS,
                strategyArm: record.StrategyArm,
                result: record.Result,
                notes: record.Notes,
                ts: ts);

            session.History.RecordEvent(
                kind: "battle",
                message: summary,
                farm: farmName,
                account: accountName,
                screen: "battle_end",
                meta: new Dictionary<string, object?>
                {
                    ["battle_id"] = battleId,
                    ["gold"] = record.Gold,
                    ["elixir"] = record.Elixir,
                    ["dark"] = record.Dark,
                    ["stars"] = record.Stars,
                    ["result"] = record.Result
                },
                ts: ts);

            if (!ReferenceEquals(session.Rolling, session.History.Rolling))
            {
                session.Rolling.Push(new HistoryEvent(
                    Ts: ts,
                    Farm: farmName,
                    Account: accountName,
                    Kind: "battle",
                    Screen: "battle_end",
                    Message: summary));
            }
            return battleId;
        }

        session.Rolling.Push(new HistoryEvent(
            Ts: ts,
            Farm: farmName,
            Account: accountName,
            Kind: "battle",
            Screen: "battle_end",
            Message: summary));
        return battleId;
    }

    private static (double Start, double End) ComputeSpreadRange(
        double baseX,
        double baseY,
        double tx,
        double ty,
        double halfSpan)
    {
        const double minX = MarginX;
        const double maxX = ScreenWidth - 1 - MarginX;
        const double minY = MarginTop;
        const double maxY = ScreenHeight - 1 - MarginBottom;

        double cx = Math.Clamp(baseX, minX, maxX);
        double cy = Math.Clamp(baseY, minY, maxY);

        double tMin = double.NegativeInfinity;
        double tMax = double.PositiveInfinity;

        if (Math.Abs(tx) > 1e-9)
        {
            double a = (minX - cx) / tx;
            double b = (maxX - cx) / tx;
            tMin = Math.Max(tMin, Math.Min(a, b));
            tMax = Math.Min(tMax, Math.Max(a, b));
        }

        if (Math.Abs(ty) > 1e-9)
        {
            double a = (minY - cy) / ty;
            double b = (maxY - cy) / ty;
            tMin = Math.Max(tMin, Math.Min(a, b));
            tMax = Math.Min(tMax, Math.Max(a, b));
        }

        if (!double.IsFinite(tMin) || !double.IsFinite(tMax) || tMin > tMax)
        {
            return (-halfSpan, halfSpan);
        }

        double desiredWidth = halfSpan * 2.0;
        double availableWidth = tMax - tMin;
        if (availableWidth <= desiredWidth)
        {
            return (tMin, tMax);
        }

        double start = Math.Clamp(-halfSpan, tMin, tMax - desiredWidth);
        return (start, start + desiredWidth);
    }

    private static DeployPoint MakePoint(double x, double y, string side, string role)
    {
        var clampedX = Math.Clamp((int)Math.Round(x), MarginX, ScreenWidth - 1 - MarginX);
        var clampedY = Math.Clamp((int)Math.Round(y), MarginTop, ScreenHeight - 1 - MarginBottom);
        return new DeployPoint(clampedX, clampedY, side, role);
    }

    private static string NormalizeCorner(string? corner) =>
        (corner ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "nw" => "nw",
            "ne" => "ne",
            "sw" => "sw",
            "se" => "se",
            _ => "nw",
        };
}
