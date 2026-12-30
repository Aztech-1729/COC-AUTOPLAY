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

    /// <summary>
    /// Computes deterministic funnel, main wave, and spell target points clamped safely within <c>860x672</c>.
    /// </summary>
    public static BattlePlan BuildPlan(AttackPlan plan, bool fullNoSurrender = false)
    {
        ArgumentNullException.ThrowIfNull(plan);

        var side = NormalizeCorner(plan.EntryCorner);
        var nx = float.IsFinite(plan.EntryNormalizedX) ? Math.Clamp(plan.EntryNormalizedX, 0.08f, 0.92f) : 0.15f;
        var ny = float.IsFinite(plan.EntryNormalizedY) ? Math.Clamp(plan.EntryNormalizedY, 0.08f, 0.80f) : 0.15f;

        double anchorX = nx * (ScreenWidth - 1);
        double anchorY = ny * (ScreenHeight - 1);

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

        var funnel = new DeployPoint[]
        {
            MakePoint(anchorX - (tx * 110.0), anchorY - (ty * 110.0), side, "funnel"),
            MakePoint(anchorX + (tx * 110.0), anchorY + (ty * 110.0), side, "funnel"),
        };

        var waveOffsets = new[] { -80.0, -40.0, 0.0, 40.0, 80.0 };
        var waves = new DeployPoint[waveOffsets.Length];
        for (int i = 0; i < waveOffsets.Length; i++)
        {
            waves[i] = MakePoint(
                anchorX + (ux * 22.0) + (tx * waveOffsets[i]),
                anchorY + (uy * 22.0) + (ty * waveOffsets[i]),
                side,
                "main_wave");
        }

        var spells = new DeployPoint[]
        {
            MakePoint(anchorX + (dx * 0.42) - (tx * 36.0), anchorY + (dy * 0.42) - (ty * 36.0), side, "spell"),
            MakePoint(anchorX + (dx * 0.62) + (tx * 36.0), anchorY + (dy * 0.62) + (ty * 36.0), side, "spell"),
            MakePoint(anchorX + (dx * 0.85), anchorY + (dy * 0.85), side, "spell"),
        };

        return new BattlePlan(side, funnel, waves, spells, fullNoSurrender);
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
        var summary = $"G={record.Gold:N0} E={record.Elixir:N0} D={record.Dark:N0}"
            + (record.Stars.HasValue ? $" stars={record.Stars.Value}" : string.Empty)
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
