using System.Globalization;
using Avalonia.Media;

namespace CocAutoplay.App.ViewModels;

public sealed class IntelligenceFarmOptionViewModel
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    public required int FarmNumber { get; init; }
    public required string InstanceDir { get; init; }

    public override string ToString() => Label;
}

public sealed class StrategyArmRowViewModel
{
    private static readonly IBrush BestBg = new SolidColorBrush(Color.Parse("#122117"));
    private static readonly IBrush BestBorder = new SolidColorBrush(Color.Parse("#275336"));
    private static readonly IBrush BestFg = new SolidColorBrush(Color.Parse("#3FB968"));
    private static readonly IBrush NormalBg = new SolidColorBrush(Color.Parse("#1D1A16"));
    private static readonly IBrush NormalBorder = new SolidColorBrush(Color.Parse("#332E29"));
    private static readonly IBrush NormalFg = new SolidColorBrush(Color.Parse("#B5ABA0"));

    public required string Arm { get; init; }
    public required bool IsBest { get; init; }
    public required int Episodes { get; init; }
    public required double? MeanReward { get; init; }
    public required double? LastReward { get; init; }
    public required int? StarsSum { get; init; }
    public required string TopFailureSummary { get; init; }

    public string ArmDisplay => Arm.Replace('_', ' ');
    public string EpisodesDisplay => Episodes.ToString("N0", CultureInfo.InvariantCulture);
    public string MeanRewardDisplay => MeanReward.HasValue
        ? MeanReward.Value.ToString("0.000", CultureInfo.InvariantCulture)
        : "—";
    public string LastRewardDisplay => LastReward.HasValue
        ? LastReward.Value.ToString("0.000", CultureInfo.InvariantCulture)
        : "—";
    public string AvgStarsDisplay => Episodes > 0 && StarsSum.HasValue
        ? ((double)StarsSum.Value / Episodes).ToString("0.00", CultureInfo.InvariantCulture) + "★"
        : "—";
    public double RewardBarWidth => MeanReward.HasValue
        ? Math.Clamp(MeanReward.Value, 0.0, 1.0) * 100.0
        : 0.0;
    public IBrush BadgeBg => IsBest ? BestBg : NormalBg;
    public IBrush BadgeBorder => IsBest ? BestBorder : NormalBorder;
    public IBrush BadgeFg => IsBest ? BestFg : NormalFg;
    public string BadgeText => IsBest ? "BEST" : "ARM";
}

public sealed class StrategyArchetypeCardViewModel
{
    public required string RawArchetype { get; init; }
    public required string DisplayTitle { get; init; }
    public required string? BestArm { get; init; }
    public required int TotalEpisodes { get; init; }
    public required IReadOnlyList<StrategyArmRowViewModel> Arms { get; init; }

    public string BestArmDisplay => string.IsNullOrWhiteSpace(BestArm)
        ? "Untested"
        : BestArm.Replace('_', ' ');
    public string EpisodesBadge => TotalEpisodes == 1
        ? "1 ep"
        : $"{TotalEpisodes.ToString("N0", CultureInfo.InvariantCulture)} eps";
}

public sealed class HistoryTrendBarViewModel
{
    private static readonly IBrush ThreeStarBrush = new SolidColorBrush(Color.Parse("#3FB968"));
    private static readonly IBrush MidStarBrush = new SolidColorBrush(Color.Parse("#D9A434"));
    private static readonly IBrush ZeroStarBrush = new SolidColorBrush(Color.Parse("#DB5B5B"));
    private static readonly IBrush UnknownBrush = new SolidColorBrush(Color.Parse("#6E655B"));

    public required int Index { get; init; }
    public required string TimeDisplay { get; init; }
    public required string Arm { get; init; }
    public required double? Reward { get; init; }
    public required int? Stars { get; init; }
    public required double? Damage { get; init; }
    public required int FailureCount { get; init; }
    public required double BarHeight { get; init; }
    public required string TooltipText { get; init; }

    public IBrush BarBrush => Stars switch
    {
        >= 3 => ThreeStarBrush,
        >= 1 => MidStarBrush,
        0 => ZeroStarBrush,
        _ => Reward.HasValue && Reward.Value >= 0.70 ? ThreeStarBrush
            : Reward.HasValue && Reward.Value >= 0.35 ? MidStarBrush
            : Reward.HasValue ? ZeroStarBrush
            : UnknownBrush
    };
}

public sealed class FailureReasonRowViewModel
{
    public required string Tag { get; init; }
    public required int Count { get; init; }
    public required double SharePercent { get; init; }
    public required double BarFraction { get; init; }

    public string TagDisplay => Tag.Replace('_', ' ');
    public string CountDisplay => Count.ToString("N0", CultureInfo.InvariantCulture);
    public string ShareDisplay => $"{SharePercent.ToString("0.#", CultureInfo.InvariantCulture)}%";
}

public sealed class ReplayEventRowViewModel
{
    public required int Step { get; init; }
    public required string Text { get; init; }

    public string StepDisplay => $"#{Step.ToString("00", CultureInfo.InvariantCulture)}";
}

public sealed class EvolutionVersionRowViewModel
{
    public required int Index { get; init; }
    public required string VersionText { get; init; }
    public required bool IsCurrent { get; init; }

    public string TagText => IsCurrent ? "CURRENT" : $"v-{Index}";
}

public sealed class LearnerEpisodeRowViewModel
{
    private static readonly IBrush OkFg = new SolidColorBrush(Color.Parse("#3FB968"));
    private static readonly IBrush MidFg = new SolidColorBrush(Color.Parse("#E0AC3A"));
    private static readonly IBrush BadFg = new SolidColorBrush(Color.Parse("#DB5B5B"));
    private static readonly IBrush MutedFg = new SolidColorBrush(Color.Parse("#9B9186"));

    public required string TimeDisplay { get; init; }
    public required string Archetype { get; init; }
    public required string Arm { get; init; }
    public required double? Reward { get; init; }
    public required int? Stars { get; init; }
    public required double? Damage { get; init; }
    public required double? Taken { get; init; }
    public required string FailuresSummary { get; init; }
    public required bool HasFailures { get; init; }

    public string RewardDisplay => Reward.HasValue
        ? Reward.Value.ToString("0.000", CultureInfo.InvariantCulture)
        : "—";
    public string StarsDisplay => Stars.HasValue
        ? $"{Stars.Value.ToString(CultureInfo.InvariantCulture)}★"
        : "—";
    public string DamageDisplay => Damage.HasValue
        ? $"{Damage.Value.ToString("0", CultureInfo.InvariantCulture)}%"
        : "—";
    public string TakenDisplay => Taken.HasValue
        ? $"{(Taken.Value * 100.0).ToString("0", CultureInfo.InvariantCulture)}%"
        : "—";
    public IBrush StarsBrush => Stars switch
    {
        >= 3 => OkFg,
        >= 1 => MidFg,
        0 => BadFg,
        _ => MutedFg
    };
    public IBrush FailuresBrush => HasFailures ? BadFg : MutedFg;
}
