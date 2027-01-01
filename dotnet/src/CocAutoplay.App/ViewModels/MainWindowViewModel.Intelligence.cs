using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Media;
using CocAutoplay.App.Services;

namespace CocAutoplay.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private bool _suppressIntelligenceFarmReload;
    private bool _intelligenceInitialized;
    private IntelligenceFarmOptionViewModel? _selectedIntelligenceFarm;
    private RelayCommand? _refreshIntelligenceCommand;

    private string _intelSourceBadgeText = "NO DATA";
    private IBrush _intelSourceBadgeBg = new SolidColorBrush(Color.Parse("#1D1A16"));
    private IBrush _intelSourceBadgeBorder = new SolidColorBrush(Color.Parse("#332E29"));
    private IBrush _intelSourceBadgeFg = new SolidColorBrush(Color.Parse("#9B9186"));

    private string _intelSubtitleText = "Per-farm self-learning bandit metrics, trend, failure diagnostics, and companion evolution feed.";
    private string _intelLearnerPathLine = "star_learner.json: not resolved";
    private string _intelCompanionPathLine = "intelligence.json: not resolved";
    private string _intelWarningLine = string.Empty;
    private bool _intelHasWarning;

    private bool _intelLearnerFound;
    private bool _intelCompanionFound;

    private string _intelTotalEpisodesText = "—";
    private string _intelEpisodesHintText = "star_learner.json not found";
    private string _intelArchetypesCountText = "—";
    private string _intelBestOverallArmText = "—";
    private string _intelAvgRewardText = "—";
    private string _intelTripleRateHintText = "No rated episodes";
    private string _intelAnomaliesText = "—";
    private string _intelFailureSourceHint = "No learner data";

    private string _intelTrendCaption = "No episodes recorded";
    private string _intelTrendAvgDamageText = "—";
    private string _intelTrendTripleRateText = "—";
    private string _intelTrendSpanText = "—";

    private string _intelEvolutionStatusText = "Not exported (intelligence.json not found)";
    private string _intelEvolutionBadgeText = "UNAVAILABLE";
    private string _intelLearnerVersionText = "—";
    private string _intelVisionStatusText = "Not exported (intelligence.json not found)";
    private string _intelAgentsStatusText = "Not exported (intelligence.json not found)";
    private string _intelCompanionBadgeText = "MISSING";
    private string _intelReplayEmptyHint = "No intelligence.json replay events exported for this farm.";
    private string _intelVersionsEmptyHint = "No model or strategy versions exported in intelligence.json.";
    private string _intelStrategiesEmptyHint = "No star_learner.json found for this farm yet.";
    private string _intelFailuresEmptyHint = "No star_learner.json found for this farm yet.";
    private string _intelEpisodesEmptyHint = "No learner episodes recorded for this farm yet.";

    public ObservableCollection<IntelligenceFarmOptionViewModel> IntelligenceFarms { get; } = [];
    public ObservableCollection<StrategyArchetypeCardViewModel> IntelligenceArchetypes { get; } = [];
    public ObservableCollection<HistoryTrendBarViewModel> IntelligenceTrendBars { get; } = [];
    public ObservableCollection<FailureReasonRowViewModel> IntelligenceFailures { get; } = [];
    public ObservableCollection<ReplayEventRowViewModel> IntelligenceReplayEvents { get; } = [];
    public ObservableCollection<EvolutionVersionRowViewModel> IntelligenceVersions { get; } = [];
    public ObservableCollection<LearnerEpisodeRowViewModel> IntelligenceRecentEpisodes { get; } = [];

    public RelayCommand RefreshIntelligenceCommand =>
        _refreshIntelligenceCommand ??= new RelayCommand(RefreshIntelligence);

    public IntelligenceFarmOptionViewModel? SelectedIntelligenceFarm
    {
        get => _selectedIntelligenceFarm;
        set
        {
            if (!SetProperty(ref _selectedIntelligenceFarm, value))
                return;
            if (!_suppressIntelligenceFarmReload)
                LoadSelectedFarmIntelligence();
        }
    }

    public string IntelSourceBadgeText { get => _intelSourceBadgeText; private set => SetProperty(ref _intelSourceBadgeText, value); }
    public IBrush IntelSourceBadgeBg { get => _intelSourceBadgeBg; private set => SetProperty(ref _intelSourceBadgeBg, value); }
    public IBrush IntelSourceBadgeBorder { get => _intelSourceBadgeBorder; private set => SetProperty(ref _intelSourceBadgeBorder, value); }
    public IBrush IntelSourceBadgeFg { get => _intelSourceBadgeFg; private set => SetProperty(ref _intelSourceBadgeFg, value); }

    public string IntelSubtitleText { get => _intelSubtitleText; private set => SetProperty(ref _intelSubtitleText, value); }
    public string IntelLearnerPathLine { get => _intelLearnerPathLine; private set => SetProperty(ref _intelLearnerPathLine, value); }
    public string IntelCompanionPathLine { get => _intelCompanionPathLine; private set => SetProperty(ref _intelCompanionPathLine, value); }
    public string IntelWarningLine { get => _intelWarningLine; private set => SetProperty(ref _intelWarningLine, value); }
    public bool IntelHasWarning { get => _intelHasWarning; private set => SetProperty(ref _intelHasWarning, value); }

    public string IntelTotalEpisodesText { get => _intelTotalEpisodesText; private set => SetProperty(ref _intelTotalEpisodesText, value); }
    public string IntelEpisodesHintText { get => _intelEpisodesHintText; private set => SetProperty(ref _intelEpisodesHintText, value); }
    public string IntelArchetypesCountText { get => _intelArchetypesCountText; private set => SetProperty(ref _intelArchetypesCountText, value); }
    public string IntelBestOverallArmText { get => _intelBestOverallArmText; private set => SetProperty(ref _intelBestOverallArmText, value); }
    public string IntelAvgRewardText { get => _intelAvgRewardText; private set => SetProperty(ref _intelAvgRewardText, value); }
    public string IntelTripleRateHintText { get => _intelTripleRateHintText; private set => SetProperty(ref _intelTripleRateHintText, value); }
    public string IntelAnomaliesText { get => _intelAnomaliesText; private set => SetProperty(ref _intelAnomaliesText, value); }
    public string IntelFailureSourceHint { get => _intelFailureSourceHint; private set => SetProperty(ref _intelFailureSourceHint, value); }

    public string IntelTrendCaption { get => _intelTrendCaption; private set => SetProperty(ref _intelTrendCaption, value); }
    public string IntelTrendAvgDamageText { get => _intelTrendAvgDamageText; private set => SetProperty(ref _intelTrendAvgDamageText, value); }
    public string IntelTrendTripleRateText { get => _intelTrendTripleRateText; private set => SetProperty(ref _intelTrendTripleRateText, value); }
    public string IntelTrendSpanText { get => _intelTrendSpanText; private set => SetProperty(ref _intelTrendSpanText, value); }

    public string IntelEvolutionStatusText { get => _intelEvolutionStatusText; private set => SetProperty(ref _intelEvolutionStatusText, value); }
    public string IntelEvolutionBadgeText { get => _intelEvolutionBadgeText; private set => SetProperty(ref _intelEvolutionBadgeText, value); }
    public string IntelLearnerVersionText { get => _intelLearnerVersionText; private set => SetProperty(ref _intelLearnerVersionText, value); }
    public string IntelVisionStatusText { get => _intelVisionStatusText; private set => SetProperty(ref _intelVisionStatusText, value); }
    public string IntelAgentsStatusText { get => _intelAgentsStatusText; private set => SetProperty(ref _intelAgentsStatusText, value); }
    public string IntelCompanionBadgeText { get => _intelCompanionBadgeText; private set => SetProperty(ref _intelCompanionBadgeText, value); }

    public string IntelReplayEmptyHint { get => _intelReplayEmptyHint; private set => SetProperty(ref _intelReplayEmptyHint, value); }
    public string IntelVersionsEmptyHint { get => _intelVersionsEmptyHint; private set => SetProperty(ref _intelVersionsEmptyHint, value); }
    public string IntelStrategiesEmptyHint { get => _intelStrategiesEmptyHint; private set => SetProperty(ref _intelStrategiesEmptyHint, value); }
    public string IntelFailuresEmptyHint { get => _intelFailuresEmptyHint; private set => SetProperty(ref _intelFailuresEmptyHint, value); }
    public string IntelEpisodesEmptyHint { get => _intelEpisodesEmptyHint; private set => SetProperty(ref _intelEpisodesEmptyHint, value); }

    public bool IntelHasArchetypes => IntelligenceArchetypes.Count > 0;
    public bool IntelHasTrendBars => IntelligenceTrendBars.Count > 0;
    public bool IntelHasFailures => IntelligenceFailures.Count > 0;
    public bool IntelHasReplayEvents => IntelligenceReplayEvents.Count > 0;
    public bool IntelHasVersions => IntelligenceVersions.Count > 0;
    public bool IntelHasRecentEpisodes => IntelligenceRecentEpisodes.Count > 0;
    public bool IntelLearnerFound { get => _intelLearnerFound; private set => SetProperty(ref _intelLearnerFound, value); }
    public bool IntelCompanionFound { get => _intelCompanionFound; private set => SetProperty(ref _intelCompanionFound, value); }

    public void RefreshIntelligence()
    {
        SyncIntelligenceFarms(reloadSelected: true);
    }

    public void ApplyIntelligenceSnapshot(FarmIntelligenceSnapshot snapshot)
    {
        var ic = CultureInfo.InvariantCulture;
        var learner = snapshot.Learner;
        var companion = snapshot.Companion;

        IntelLearnerFound = learner.Found && !learner.ParseError;
        IntelCompanionFound = companion.Found && !companion.ParseError;

        IntelLearnerPathLine = string.IsNullOrWhiteSpace(learner.FilePath)
            ? "star_learner.json: not resolved"
            : learner.Found
                ? $"star_learner.json: {CompactDisplayPath(learner.FilePath)}"
                : $"star_learner.json: missing ({CompactDisplayPath(learner.FilePath)})";

        IntelCompanionPathLine = string.IsNullOrWhiteSpace(companion.FilePath)
            ? "intelligence.json: not resolved"
            : companion.Found
                ? $"intelligence.json: {CompactDisplayPath(companion.FilePath)}"
                : $"intelligence.json: missing ({CompactDisplayPath(companion.FilePath)})";

        var warnings = new List<string>();
        if (learner.ParseError && !string.IsNullOrWhiteSpace(learner.ErrorMessage))
            warnings.Add(learner.ErrorMessage);
        if (companion.ParseError && !string.IsNullOrWhiteSpace(companion.ErrorMessage))
            warnings.Add(companion.ErrorMessage);
        IntelHasWarning = warnings.Count > 0;
        IntelWarningLine = string.Join(" · ", warnings);

        UpdateIntelligenceHeaderBadge(learner, companion);

        // KPI strip & strategy metrics
        IntelligenceArchetypes.Clear();
        if (!learner.Found)
        {
            IntelTotalEpisodesText = "—";
            IntelEpisodesHintText = "star_learner.json not found";
            IntelArchetypesCountText = "—";
            IntelBestOverallArmText = "No learner data";
            IntelAvgRewardText = "—";
            IntelTripleRateHintText = "No rated episodes";
            IntelAnomaliesText = "—";
            IntelFailureSourceHint = "star_learner.json missing";
            IntelLearnerVersionText = "—";
            IntelStrategiesEmptyHint = "No star_learner.json found for this farm yet. Run battles with learning enabled to populate strategy metrics.";
            IntelFailuresEmptyHint = "No star_learner.json found for this farm yet.";
            IntelEpisodesEmptyHint = "No star_learner.json found for this farm yet.";
        }
        else if (learner.ParseError)
        {
            IntelTotalEpisodesText = "ERR";
            IntelEpisodesHintText = learner.ErrorMessage ?? "Malformed star_learner.json";
            IntelArchetypesCountText = "—";
            IntelBestOverallArmText = "Parse error";
            IntelAvgRewardText = "—";
            IntelTripleRateHintText = "Unable to read";
            IntelAnomaliesText = "—";
            IntelFailureSourceHint = "Parse error";
            IntelLearnerVersionText = "ERR";
            IntelStrategiesEmptyHint = learner.ErrorMessage ?? "Could not parse star_learner.json.";
            IntelFailuresEmptyHint = learner.ErrorMessage ?? "Could not parse star_learner.json.";
            IntelEpisodesEmptyHint = learner.ErrorMessage ?? "Could not parse star_learner.json.";
        }
        else
        {
            IntelTotalEpisodesText = learner.TotalEpisodes.ToString("N0", ic);
            IntelEpisodesHintText = learner.History.Count > 0
                ? $"{learner.History.Count.ToString("N0", ic)} in history window"
                : "No history rows stored";
            IntelArchetypesCountText = learner.Archetypes.Count.ToString("N0", ic);
            IntelLearnerVersionText = learner.Version.HasValue
                ? $"Schema v{learner.Version.Value.ToString(ic)}"
                : "Schema unversioned";

            var bestArmGlobal = learner.Archetypes
                .SelectMany(static a => a.Arms)
                .Where(static arm => arm.Count > 0 && arm.MeanReward.HasValue)
                .GroupBy(static arm => arm.Arm, StringComparer.OrdinalIgnoreCase)
                .Select(g => new
                {
                    Arm = g.Key,
                    TotalN = g.Sum(static x => x.Count),
                    WeightedReward = g.Sum(static x => x.MeanReward!.Value * x.Count) / Math.Max(1, g.Sum(static x => x.Count))
                })
                .OrderByDescending(static x => x.WeightedReward)
                .ThenByDescending(static x => x.TotalN)
                .FirstOrDefault();

            IntelBestOverallArmText = bestArmGlobal is not null
                ? $"Top arm: {bestArmGlobal.Arm.Replace('_', ' ')} ({bestArmGlobal.WeightedReward.ToString("0.00", ic)})"
                : "No arms evaluated yet";

            var ratedRewards = learner.History.Where(static e => e.Reward.HasValue).Select(static e => e.Reward!.Value).ToList();
            IntelAvgRewardText = ratedRewards.Count > 0
                ? ratedRewards.Average().ToString("0.000", ic)
                : "—";

            var ratedStars = learner.History.Where(static e => e.Stars.HasValue).Select(static e => e.Stars!.Value).ToList();
            if (ratedStars.Count > 0)
            {
                var triples = ratedStars.Count(static s => s >= 3);
                var pct = 100.0 * triples / ratedStars.Count;
                IntelTripleRateHintText = $"{pct.ToString("0.#", ic)}% 3★ ({triples.ToString(ic)}/{ratedStars.Count.ToString(ic)})";
            }
            else
            {
                IntelTripleRateHintText = "No star ratings recorded";
            }

            IntelAnomaliesText = learner.AnomaliesCount.HasValue
                ? learner.AnomaliesCount.Value.ToString("N0", ic)
                : "0";
            IntelFailureSourceHint = learner.FailureSourceLabel;

            foreach (var arch in learner.Archetypes)
            {
                var armRows = arch.Arms.Select(a =>
                {
                    var topFail = a.Failures
                        .OrderByDescending(static kv => kv.Value)
                        .ThenBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                        .Take(2)
                        .Select(static kv => $"{kv.Key.Replace('_', ' ')} ({kv.Value})")
                        .ToList();

                    return new StrategyArmRowViewModel
                    {
                        Arm = a.Arm,
                        IsBest = !string.IsNullOrWhiteSpace(arch.BestArm) &&
                                 string.Equals(a.Arm, arch.BestArm, StringComparison.OrdinalIgnoreCase),
                        Episodes = a.Count,
                        MeanReward = a.MeanReward,
                        LastReward = a.LastReward,
                        StarsSum = a.StarsSum,
                        TopFailureSummary = topFail.Count > 0 ? string.Join(", ", topFail) : "—"
                    };
                }).ToList();

                IntelligenceArchetypes.Add(new StrategyArchetypeCardViewModel
                {
                    RawArchetype = arch.Archetype,
                    DisplayTitle = FormatArchetypeTitle(arch.Archetype),
                    BestArm = arch.BestArm,
                    TotalEpisodes = arch.TotalEpisodes,
                    Arms = armRows
                });
            }

            IntelStrategiesEmptyHint = "star_learner.json is present, but no archetype arms have been recorded yet.";
            IntelFailuresEmptyHint = "No failure tags recorded for this farm.";
            IntelEpisodesEmptyHint = "star_learner.json is present, but history is empty.";
        }

        // History trend bars (chronological, last 28 episodes)
        IntelligenceTrendBars.Clear();
        IntelligenceRecentEpisodes.Clear();
        if (learner.Found && !learner.ParseError && learner.History.Count > 0)
        {
            var window = learner.History.Count > 28
                ? learner.History.Skip(learner.History.Count - 28).ToList()
                : learner.History.ToList();

            for (var i = 0; i < window.Count; i++)
            {
                var ep = window[i];
                var fraction = ep.Reward.HasValue
                    ? Math.Clamp(ep.Reward.Value, 0.0, 1.0)
                    : ep.Damage.HasValue
                        ? Math.Clamp(ep.Damage.Value / 100.0, 0.0, 1.0)
                        : ep.Stars.HasValue
                            ? Math.Clamp(ep.Stars.Value / 3.0, 0.0, 1.0)
                            : 0.12;
                var height = 8.0 + (fraction * 60.0);

                var timeLabel = FormatCompactTimestamp(ep.TimeRaw);
                var starPart = ep.Stars.HasValue ? $"{ep.Stars.Value}★" : "stars n/a";
                var dmgPart = ep.Damage.HasValue ? $"{ep.Damage.Value:0}%" : "dmg n/a";
                var rewPart = ep.Reward.HasValue ? $"r={ep.Reward.Value:0.00}" : "r=n/a";
                var failPart = ep.Failures.Count > 0 ? $" • {string.Join(", ", ep.Failures)}" : string.Empty;

                IntelligenceTrendBars.Add(new HistoryTrendBarViewModel
                {
                    Index = i + 1,
                    TimeDisplay = timeLabel,
                    Arm = ep.Arm,
                    Reward = ep.Reward,
                    Stars = ep.Stars,
                    Damage = ep.Damage,
                    FailureCount = ep.Failures.Count,
                    BarHeight = height,
                    TooltipText = $"{timeLabel} • {ep.Arm.Replace('_', ' ')} • {starPart} • {dmgPart} • {rewPart}{failPart}"
                });
            }

            var dmgValues = learner.History.Where(static e => e.Damage.HasValue).Select(static e => e.Damage!.Value).ToList();
            IntelTrendAvgDamageText = dmgValues.Count > 0
                ? $"{dmgValues.Average().ToString("0.#", ic)}%"
                : "—";

            var starValues = learner.History.Where(static e => e.Stars.HasValue).Select(static e => e.Stars!.Value).ToList();
            IntelTrendTripleRateText = starValues.Count > 0
                ? $"{(100.0 * starValues.Count(static s => s >= 3) / starValues.Count).ToString("0.#", ic)}%"
                : "—";

            var firstTs = FormatCompactTimestamp(window[0].TimeRaw);
            var lastTs = FormatCompactTimestamp(window[^1].TimeRaw);
            IntelTrendSpanText = firstTs == lastTs ? firstTs : $"{firstTs} → {lastTs}";
            IntelTrendCaption = window.Count == learner.History.Count
                ? $"Last {window.Count.ToString(ic)} episode(s)"
                : $"Latest {window.Count.ToString(ic)} of {learner.History.Count.ToString(ic)} episodes";

            foreach (var ep in learner.History.AsEnumerable().Reverse().Take(25))
            {
                IntelligenceRecentEpisodes.Add(new LearnerEpisodeRowViewModel
                {
                    TimeDisplay = FormatCompactTimestamp(ep.TimeRaw),
                    Archetype = FormatArchetypeTitle(ep.Archetype),
                    Arm = string.IsNullOrWhiteSpace(ep.Arm) ? "—" : ep.Arm.Replace('_', ' '),
                    Reward = ep.Reward,
                    Stars = ep.Stars,
                    Damage = ep.Damage,
                    Taken = ep.Taken,
                    FailuresSummary = ep.Failures.Count > 0 ? string.Join(", ", ep.Failures.Select(static f => f.Replace('_', ' '))) : "—",
                    HasFailures = ep.Failures.Count > 0
                });
            }
        }
        else
        {
            IntelTrendCaption = learner.Found && !learner.ParseError ? "No episodes recorded yet" : "Unavailable";
            IntelTrendAvgDamageText = "—";
            IntelTrendTripleRateText = "—";
            IntelTrendSpanText = "—";
        }

        // Failure reasons
        IntelligenceFailures.Clear();
        if (learner.Found && !learner.ParseError && learner.FailureCounts.Count > 0)
        {
            var totalFailures = Math.Max(1, learner.FailureCounts.Values.Sum());
            var maxCount = Math.Max(1, learner.FailureCounts.Values.Max());
            foreach (var kv in learner.FailureCounts
                         .OrderByDescending(static x => x.Value)
                         .ThenBy(static x => x.Key, StringComparer.OrdinalIgnoreCase)
                         .Take(12))
            {
                IntelligenceFailures.Add(new FailureReasonRowViewModel
                {
                    Tag = kv.Key,
                    Count = kv.Value,
                    SharePercent = 100.0 * kv.Value / totalFailures,
                    BarFraction = Math.Clamp((double)kv.Value / maxCount, 0.04, 1.0)
                });
            }
        }

        // Companion intelligence.json: evolution status, versions, replay event timeline, vision & agents
        IntelligenceReplayEvents.Clear();
        IntelligenceVersions.Clear();

        if (!companion.Found)
        {
            IntelCompanionBadgeText = "MISSING";
            IntelEvolutionBadgeText = "UNAVAILABLE";
            IntelEvolutionStatusText = "Not exported (intelligence.json not found beside star_learner.json).";
            IntelVisionStatusText = "Not exported (intelligence.json not found).";
            IntelAgentsStatusText = "Not exported (intelligence.json not found).";
            IntelReplayEmptyHint = "No intelligence.json found beside star_learner.json. Companion Python exports battle replay events here.";
            IntelVersionsEmptyHint = "No intelligence.json found beside star_learner.json.";
        }
        else if (companion.ParseError)
        {
            IntelCompanionBadgeText = "ERROR";
            IntelEvolutionBadgeText = "PARSE ERROR";
            IntelEvolutionStatusText = companion.ErrorMessage ?? "Could not parse intelligence.json.";
            IntelVisionStatusText = "Unavailable (parse error).";
            IntelAgentsStatusText = "Unavailable (parse error).";
            IntelReplayEmptyHint = companion.ErrorMessage ?? "Could not parse intelligence.json.";
            IntelVersionsEmptyHint = companion.ErrorMessage ?? "Could not parse intelligence.json.";
        }
        else
        {
            IntelCompanionBadgeText = "LINKED";
            IntelEvolutionBadgeText = !string.IsNullOrWhiteSpace(companion.Status) ? "ACTIVE" : "NO STATUS";
            IntelEvolutionStatusText = companion.Status ?? "Not reported in intelligence.json.";
            IntelVisionStatusText = companion.Vision ?? "Not reported in intelligence.json.";
            IntelAgentsStatusText = companion.Agents ?? "Not reported in intelligence.json.";

            for (var i = 0; i < companion.Events.Count; i++)
            {
                IntelligenceReplayEvents.Add(new ReplayEventRowViewModel
                {
                    Step = i + 1,
                    Text = companion.Events[i]
                });
            }
            IntelReplayEmptyHint = "intelligence.json is present, with 0 replay events exported.";

            for (var i = 0; i < companion.Versions.Count; i++)
            {
                IntelligenceVersions.Add(new EvolutionVersionRowViewModel
                {
                    Index = i + 1,
                    VersionText = companion.Versions[i],
                    IsCurrent = i == companion.Versions.Count - 1
                });
            }
            IntelVersionsEmptyHint = "intelligence.json is present, with 0 versions exported.";
        }

        OnPropertyChanged(nameof(IntelHasArchetypes));
        OnPropertyChanged(nameof(IntelHasTrendBars));
        OnPropertyChanged(nameof(IntelHasFailures));
        OnPropertyChanged(nameof(IntelHasReplayEvents));
        OnPropertyChanged(nameof(IntelHasVersions));
        OnPropertyChanged(nameof(IntelHasRecentEpisodes));
    }

    private void UpdateIntelligenceHeaderBadge(StarLearnerSnapshot learner, CompanionIntelligenceSnapshot companion)
    {
        if (learner.ParseError || companion.ParseError)
        {
            IntelSourceBadgeText = "PARTIAL ERROR";
            IntelSourceBadgeBg = RoseSoft;
            IntelSourceBadgeBorder = RoseBorder;
            IntelSourceBadgeFg = RoseFg;
        }
        else if (learner.Found && companion.Found)
        {
            IntelSourceBadgeText = "LEARNER + INTEL";
            IntelSourceBadgeBg = EmeraldSoft;
            IntelSourceBadgeBorder = EmeraldBorder;
            IntelSourceBadgeFg = EmeraldFg;
        }
        else if (learner.Found)
        {
            IntelSourceBadgeText = "LEARNER ONLY";
            IntelSourceBadgeBg = GoldSoft;
            IntelSourceBadgeBorder = GoldBorder;
            IntelSourceBadgeFg = GoldFg;
        }
        else if (companion.Found)
        {
            IntelSourceBadgeText = "INTEL ONLY";
            IntelSourceBadgeBg = CyanSoft;
            IntelSourceBadgeBorder = CyanBorder;
            IntelSourceBadgeFg = CyanFg;
        }
        else
        {
            IntelSourceBadgeText = "NO DATA";
            IntelSourceBadgeBg = new SolidColorBrush(Color.Parse("#1D1A16"));
            IntelSourceBadgeBorder = new SolidColorBrush(Color.Parse("#332E29"));
            IntelSourceBadgeFg = new SolidColorBrush(Color.Parse("#9B9186"));
        }
    }

    private void SyncIntelligenceFarms(bool reloadSelected)
    {
        var liveCandidates = LiveAccounts
            .Select(static t => (t.FarmNumber, t.AccountName, t.InstanceDir))
            .ToList();

        var discovered = IntelligenceService.DiscoverFarms(_dataService.WorkspaceRoot, liveCandidates);
        var previousKey = _selectedIntelligenceFarm?.Key;

        _suppressIntelligenceFarmReload = true;
        try
        {
            IntelligenceFarms.Clear();
            foreach (var c in discovered)
            {
                IntelligenceFarms.Add(new IntelligenceFarmOptionViewModel
                {
                    Key = c.Key,
                    Label = c.Label,
                    FarmNumber = c.FarmNumber,
                    InstanceDir = c.InstanceDir
                });
            }

            IntelligenceFarmOptionViewModel? match = null;
            if (!string.IsNullOrWhiteSpace(previousKey))
                match = IntelligenceFarms.FirstOrDefault(f => string.Equals(f.Key, previousKey, StringComparison.OrdinalIgnoreCase));

            match ??= IntelligenceFarms.FirstOrDefault();
            _selectedIntelligenceFarm = match;
            OnPropertyChanged(nameof(SelectedIntelligenceFarm));
        }
        finally
        {
            _suppressIntelligenceFarmReload = false;
        }

        _intelligenceInitialized = true;
        if (reloadSelected)
            LoadSelectedFarmIntelligence();
    }

    private void LoadSelectedFarmIntelligence()
    {
        var selected = _selectedIntelligenceFarm;
        if (selected is null)
        {
            var empty = IntelligenceService.LoadFarm("none", "No farm selected", null, _dataService.WorkspaceRoot);
            IntelSubtitleText = "No farm directory discovered yet. Select or configure a farm to inspect star_learner.json and intelligence.json.";
            ApplyIntelligenceSnapshot(empty);
            return;
        }

        var snapshot = IntelligenceService.LoadFarm(
            selected.Key,
            selected.Label,
            selected.InstanceDir,
            _dataService.WorkspaceRoot);

        IntelSubtitleText = string.IsNullOrWhiteSpace(snapshot.ResolvedDirectory)
            ? $"{selected.Label} · unresolved path"
            : $"{selected.Label} · {CompactDisplayPath(snapshot.ResolvedDirectory)}";
        ApplyIntelligenceSnapshot(snapshot);
    }

    private void EnsureIntelligenceLoaded()
    {
        if (!_intelligenceInitialized || IntelligenceFarms.Count == 0)
            SyncIntelligenceFarms(reloadSelected: true);
        else
            LoadSelectedFarmIntelligence();
    }

    private static string FormatArchetypeTitle(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "Unknown archetype";
        return string.Join(" · ", raw.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static part => part.Replace('_', ' ')));
    }

    private static string FormatCompactTimestamp(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "—";
        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dto))
            return dto.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
        return raw.Length > 16 ? raw[..16] : raw;
    }

    private static string CompactDisplayPath(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
            return "—";
        if (fullPath.Length <= 72)
            return fullPath;
        var parts = fullPath.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 3)
            return fullPath;
        return $"…{Path.DirectorySeparatorChar}{string.Join(Path.DirectorySeparatorChar, parts[^3..])}";
    }
}
