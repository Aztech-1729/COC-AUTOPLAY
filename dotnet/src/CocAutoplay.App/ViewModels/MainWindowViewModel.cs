using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using CocAutoplay.App.Services;
using CocAutoplay.Core;
using CocAutoplay.Engine;

namespace CocAutoplay.App.ViewModels;

public sealed partial class MainWindowViewModel : ViewModelBase, IDisposable, IAsyncDisposable
{
    private static readonly IBrush EmeraldSoft = new SolidColorBrush(Color.Parse("#244ADE80"));
    private static readonly IBrush EmeraldBorder = new SolidColorBrush(Color.Parse("#554ADE80"));
    private static readonly IBrush EmeraldFg = new SolidColorBrush(Color.Parse("#4ADE80"));
    private static readonly IBrush CyanSoft = new SolidColorBrush(Color.Parse("#29FACC15"));
    private static readonly IBrush CyanBorder = new SolidColorBrush(Color.Parse("#66FACC15"));
    private static readonly IBrush CyanFg = new SolidColorBrush(Color.Parse("#FDE047"));
    private static readonly IBrush GoldSoft = new SolidColorBrush(Color.Parse("#26F59E0B"));
    private static readonly IBrush GoldBorder = new SolidColorBrush(Color.Parse("#66F59E0B"));
    private static readonly IBrush GoldFg = new SolidColorBrush(Color.Parse("#FDE047"));
    private static readonly IBrush RoseSoft = new SolidColorBrush(Color.Parse("#29FB7185"));
    private static readonly IBrush RoseBorder = new SolidColorBrush(Color.Parse("#66FB7185"));
    private static readonly IBrush RoseFg = new SolidColorBrush(Color.Parse("#FECDD3"));
    private static readonly IBrush SlateSoft = new SolidColorBrush(Color.Parse("#24D4A359"));
    private static readonly IBrush SlateBorder = new SolidColorBrush(Color.Parse("#44D4A359"));
    private static readonly IBrush SlateFg = new SolidColorBrush(Color.Parse("#E7D8C5"));

    private readonly WorkspaceDataService _dataService;
    private readonly List<BattleRowViewModel> _allBattles = [];
    private readonly List<EventRowViewModel> _allEvents = [];
    private CancellationTokenSource? _discoveryCts;
    private CancellationTokenSource? _benchmarkCts;

    private AppPage _activePage = AppPage.Dashboard;
    private string _botState = "Ready";
    private string _headerStatusText = "Idle — ready to run";
    private string _heroHeadline = "Ready to farm";
    private string _heroDescription = "Local profiles, multi-DB history.db recall, read-only LDPlayer discovery, DirectML benchmark, and FrameWatcher telemetry.";
    private string _selectedPresetTitle = "Hero-Only Dark Push";
    private string _historySearchText = string.Empty;
    private bool _showHistoryEvents; // synced with _historyMode
    private bool _historyModeInitialized;
    private bool _suppressHistorySourceReload;
    private string _selectedHistorySourceKey = "all";
    private HistorySourceOptionViewModel? _selectedHistorySource;
    private bool _heroOnlyMode = true;
    private bool _frameWatcherEnabled;
    private string _frameWatcherLastInterruptLine = "Last interrupt: none";
    private string _copyMcpButtonText = "Copy Command";
    private string _copyTomlButtonText = "Copy TOML";

    private long _sessionGold;
    private long _sessionElixir;
    private long _sessionDark;
    private double _goldFraction;
    private double _elixirFraction;
    private double _darkFraction;
    private string _totalBattlesText = "0";
    private string _totalStarsHint = "0 stars total";
    private string _avgDarkText = "0";
    private string _lastAttackLabel = "LAST ATTACK";
    private string _lastAttackSummary = "No attacks recorded yet";
    private string _lastAttackLoot = "—";

    private string _historyTotalBattles = "0";
    private string _historyTotalGold = "0";
    private string _historyTotalElixir = "0";
    private string _historyTotalDark = "0";
    private string _historyEventsCountCaption = "0 events logged";
    private string _historySourceCaption = "No history.db found";
    private string _historyEmptyHint = "Start a farm session in Python or drop history.db in the workspace root to inspect live battles.";
    private string _historyEventsEmptyHint = "No event rows matching the current filter.";
    private string _farmsSourcePill = "No profiles configured";
    private string _dbConnectionLine = "history.db: standby";
    private string _lootSourceCaption = "Live summary from history.db";
    private string _visionModelStatusLine = "Checking local assets...";
    private string _directMlBadgeText = "FALLBACK CPU";
    private bool _directMlReady;
    private bool _vlmConfigured;
    private bool _suppressToggleEvents;
    private bool _suppressFarmToggleEvents;
    private bool _isStoppingFarms;
    private string _farmRunnerBadgeLine = "FarmRunner: idle";
    private bool _streamScrcpyAvailable;
    private string _streamProbeBadgeText = "ADB FALLBACK";
    private string _streamProbeSummary = "ADB screencap fallback";
    private string _streamProbeDetail = "Awaiting ScrcpyFrameStream availability probe.";
    private string _vlmEndpointDisplay = "Not configured (disabled — safe default)";
    private string _vlmModelDisplay = "Model: default (not set)";
    private string _vlmKeyPresenceDisplay = "API key env var: not set";

    private bool _isDiscoveringLdPlayer;
    private string _discoveryStatusBadgeText = "IDLE";
    private string _discoveryStatusState = "idle";
    private string _discoveryStatusMessage = "Click Discover LDPlayer to run a read-only ldconsole.exe list2 scan (never launches or modifies VMs).";
    private string _discoveryConsolePathLine = string.Empty;

    private bool _isBenchmarkRunning;
    private string _benchmarkProviderBadgeText = "STANDBY";
    private string _benchmarkBadgeState = "standby";
    private string _benchmarkP50Text = "—";
    private string _benchmarkP95Text = "—";
    private string _benchmarkClassCountText = "—";
    private string _benchmarkDetailLine = "Runs 1 warm-up + 5 timed v5_640.onnx frames on background thread (skipped on startup & smoke tests).";

    private bool _disposed;

    public Func<string, Task>? CopyToClipboardHandler { get; set; }

    public ObservableCollection<FarmCardViewModel> Farms { get; } = [];
    public ObservableCollection<FarmCardViewModel> FarmsPreview { get; } = [];
    public ObservableCollection<DiscoveredInstanceViewModel> DiscoveredInstances { get; } = [];
    public ObservableCollection<StrategyPresetViewModel> StrategyPresets { get; } = [];
    public ObservableCollection<EventLogItemViewModel> EventLog { get; } = [];
    public ObservableCollection<HistorySourceOptionViewModel> HistorySources { get; } = [];
    public ObservableCollection<BattleRowViewModel> FilteredBattles { get; } = [];
    public ObservableCollection<EventRowViewModel> FilteredEvents { get; } = [];
    public ObservableCollection<UpgradeToggleItemViewModel> UpgradeToggles { get; } = [];
    public ObservableCollection<UpgradePriorityItemViewModel> UpgradePriorities { get; } = [];

    public RelayCommand NavigateCommand { get; }
    public RelayCommand StartCommand { get; }
    public RelayCommand PauseCommand { get; }
    public RelayCommand StopCommand { get; }
    public RelayCommand ProbeStreamCommand { get; }
    public RelayCommand ApplyPresetCommand { get; }
    public RelayCommand ClearLogCommand { get; }
    public RelayCommand AppendHeartbeatCommand { get; }
    public RelayCommand ReloadFarmsCommand { get; }
    public RelayCommand DiscoverLdPlayerCommand { get; }
    public RelayCommand RefreshHistoryCommand { get; }
    public RelayCommand SetHistoryModeCommand { get; }
    public RelayCommand MovePriorityUpCommand { get; }
    public RelayCommand MovePriorityDownCommand { get; }
    public RelayCommand CopyMcpCommand { get; }
    public RelayCommand CopyUpgradeOrderTomlCommand { get; }
    public RelayCommand ResetHeroOnlyCommand { get; }
    public RelayCommand RunBenchmarkCommand { get; }
    public RelayCommand TestWatcherSignalCommand { get; }
    public RelayCommand ClearWatcherInterruptCommand { get; }

    public MainWindowViewModel() : this(new WorkspaceDataService(), enableLivePolling: true)
    {
    }

    public MainWindowViewModel(bool enableLivePolling) : this(new WorkspaceDataService(), enableLivePolling)
    {
    }

    public MainWindowViewModel(WorkspaceDataService dataService, bool enableLivePolling = true)
    {
        _dataService = dataService;
        _dataService.FrameWatcherInterrupt += OnFrameWatcherInterrupt;
        _dataService.FarmStatusChanged += OnFarmStatusChanged;

        NavigateCommand = new RelayCommand(param =>
        {
            if (param is string pageName && Enum.TryParse<AppPage>(pageName, true, out var page))
                ActivePage = page;
        });

        StartCommand = new RelayCommand(ToggleStart, () => CanStartOrResume);
        PauseCommand = new RelayCommand(PauseFarms, () => CanPause);
        StopCommand = new RelayCommand(() => _ = StopFarmsAsync(), () => CanStop);
        ProbeStreamCommand = new RelayCommand(RefreshStreamProbe);
        ApplyPresetCommand = new RelayCommand(param =>
        {
            if (param is StrategyPresetViewModel preset)
                SelectPreset(preset);
        });
        ClearLogCommand = new RelayCommand(() =>
        {
            _dataService.ClearRollingContext();
            RefreshEventLogView();
        });
        AppendHeartbeatCommand = new RelayCommand(() =>
        {
            RecordEvent("ok", "console", "Manual heartbeat verified in RollingContext ring buffer.");
        });
        ReloadFarmsCommand = new RelayCommand(LoadFarms);
        DiscoverLdPlayerCommand = new RelayCommand(() => _ = DiscoverLdPlayerAsync(), () => CanDiscoverLdPlayer);
        RefreshHistoryCommand = new RelayCommand(LoadHistory);
        SetHistoryModeCommand = new RelayCommand(param =>
        {
            if (param is string mode)
                SetHistoryMode(mode);
        });
        MovePriorityUpCommand = new RelayCommand(param =>
        {
            if (param is UpgradePriorityItemViewModel item)
                MovePriority(item, -1);
        });
        MovePriorityDownCommand = new RelayCommand(param =>
        {
            if (param is UpgradePriorityItemViewModel item)
                MovePriority(item, 1);
        });
        CopyMcpCommand = new RelayCommand(() => _ = CopyMcpSnippetAsync());
        CopyUpgradeOrderTomlCommand = new RelayCommand(() => _ = CopyUpgradeOrderTomlAsync());
        ResetHeroOnlyCommand = new RelayCommand(ResetHeroOnlyDefaults);
        RunBenchmarkCommand = new RelayCommand(() => _ = RunBenchmarkAsync(), () => CanRunBenchmark);
        TestWatcherSignalCommand = new RelayCommand(SendTestWatcherSignal, () => CanTestWatcherSignal);
        ClearWatcherInterruptCommand = new RelayCommand(ClearWatcherInterrupt, () => CanTestWatcherSignal);

        InitializePresets();
        InitializeUpgrades();
        LoadEnvironmentStatus();
        RefreshStreamProbe(logEvent: false);
        LoadFarms();
        LoadHistory();
        InitializeLiveCenter(enableLivePolling);
        SyncIntelligenceFarms(reloadSelected: true);
        if (enableLivePolling)
            EnsureRewardsLoadedIfLive();

        RecordEvent("ready", "system", "Desktop ready (.NET 10, Avalonia 11).");
        if (Farms.Count > 0)
            RecordEvent("info", "profiles", $"Loaded {Farms.Count} farm card(s) ({FarmsSourcePill}).");
        RecordEvent("info", "history", _dbConnectionLine);
    }

    public AppPage ActivePage
    {
        get => _activePage;
        set
        {
            if (!SetProperty(ref _activePage, value))
                return;
            OnPropertyChanged(nameof(IsDashboardActive));
            OnPropertyChanged(nameof(IsLiveActive));
            OnPropertyChanged(nameof(IsFarmsActive));
            OnPropertyChanged(nameof(IsHistoryActive));
            OnPropertyChanged(nameof(IsUpgradesActive));
            OnPropertyChanged(nameof(IsRewardsActive));
            OnPropertyChanged(nameof(IsIntelligenceActive));
            OnPropertyChanged(nameof(IsSettingsActive));
            OnPropertyChanged(nameof(IsAccountDetailActive));
            OnPropertyChanged(nameof(ActivePageTitle));
            if (value == AppPage.Rewards)
                EnsureRewardsLoadedIfLive();
            else if (value == AppPage.Intelligence)
                EnsureIntelligenceLoaded();
            UpdateSidebarAccountSelection();
        }
    }

    public string ActivePageTitle => ActivePage switch
    {
        AppPage.Dashboard => "Overview",
        AppPage.Live => "Live Video",
        AppPage.Farms => "Farms & Diagnostics",
        AppPage.History => "History & Logs",
        AppPage.Upgrades => "Upgrades",
        AppPage.Rewards => "Free Rewards",
        AppPage.Intelligence => "Intelligence",
        AppPage.Settings => "Settings",
        AppPage.AccountDetail => SelectedAccountTile?.AccountName ?? "Account",
        _ => "Overview"
    };

    public bool IsDashboardActive => ActivePage == AppPage.Dashboard;
    public bool IsLiveActive => ActivePage == AppPage.Live;
    public bool IsFarmsActive => ActivePage == AppPage.Farms;
    public bool IsHistoryActive => ActivePage == AppPage.History;
    public bool IsUpgradesActive => ActivePage == AppPage.Upgrades;
    public bool IsRewardsActive => ActivePage == AppPage.Rewards;
    public bool IsIntelligenceActive => ActivePage == AppPage.Intelligence;
    public bool IsSettingsActive => ActivePage == AppPage.Settings;
    public bool IsAccountDetailActive => ActivePage == AppPage.AccountDetail;

    public string BotState
    {
        get => _botState;
        private set
        {
            if (!SetProperty(ref _botState, value))
                return;
            OnPropertyChanged(nameof(StatusBadgeText));
            OnPropertyChanged(nameof(StatusAccentBrush));
            OnPropertyChanged(nameof(StatusSoftBrush));
            OnPropertyChanged(nameof(StatusBorderBrush));
            OnPropertyChanged(nameof(StartButtonText));
            OnPropertyChanged(nameof(CanStartOrResume));
            OnPropertyChanged(nameof(CanPause));
            OnPropertyChanged(nameof(CanStop));
            StartCommand.RaiseCanExecuteChanged();
            PauseCommand.RaiseCanExecuteChanged();
            StopCommand.RaiseCanExecuteChanged();
        }
    }

    public string StatusBadgeText => BotState.ToUpperInvariant();

    private static readonly IBrush RunningAccentBrush = new SolidColorBrush(Color.Parse("#E0AC3A"));
    private static readonly IBrush PausedAccentBrush = new SolidColorBrush(Color.Parse("#D99A2E"));
    private static readonly IBrush StoppedAccentBrush = new SolidColorBrush(Color.Parse("#DB5B5B"));
    private static readonly IBrush ReadyAccentBrush = new SolidColorBrush(Color.Parse("#3FB968"));

    public IBrush StatusAccentBrush => BotState switch
    {
        "Running" => RunningAccentBrush,
        "Paused" => PausedAccentBrush,
        "Stopped" => StoppedAccentBrush,
        _ => ReadyAccentBrush
    };

    public IBrush StatusSoftBrush => BotState switch
    {
        "Running" => CyanSoft,
        "Paused" => GoldSoft,
        "Stopped" => RoseSoft,
        _ => EmeraldSoft
    };

    public IBrush StatusBorderBrush => BotState switch
    {
        "Running" => CyanBorder,
        "Paused" => GoldBorder,
        "Stopped" => RoseBorder,
        _ => EmeraldBorder
    };

    public string StartButtonText => BotState == "Running" ? "Running..." : BotState == "Paused" ? "Resume" : "Start";
    public bool CanStartOrResume => !_isStoppingFarms && BotState != "Running";
    public bool CanPause => !_isStoppingFarms && BotState == "Running";
    public bool CanStop => !_isStoppingFarms && BotState is "Running" or "Paused";

    public string FarmRunnerBadgeLine
    {
        get => _farmRunnerBadgeLine;
        private set => SetProperty(ref _farmRunnerBadgeLine, value);
    }

    public string StreamProbeBadgeText { get => _streamProbeBadgeText; private set => SetProperty(ref _streamProbeBadgeText, value); }
    public IBrush StreamProbeBadgeBg => _streamScrcpyAvailable ? EmeraldSoft : GoldSoft;
    public IBrush StreamProbeBadgeBorder => _streamScrcpyAvailable ? EmeraldBorder : GoldBorder;
    public IBrush StreamProbeBadgeFg => _streamScrcpyAvailable ? EmeraldFg : GoldFg;
    public string StreamProbeSummary { get => _streamProbeSummary; private set => SetProperty(ref _streamProbeSummary, value); }
    public IBrush StreamProbeSummaryFg => _streamScrcpyAvailable ? EmeraldFg : GoldFg;
    public string StreamProbeDetail { get => _streamProbeDetail; private set => SetProperty(ref _streamProbeDetail, value); }

    public string HeaderStatusText
    {
        get => _headerStatusText;
        private set => SetProperty(ref _headerStatusText, value);
    }

    public string HeroHeadline
    {
        get => _heroHeadline;
        private set => SetProperty(ref _heroHeadline, value);
    }

    public string HeroDescription
    {
        get => _heroDescription;
        private set => SetProperty(ref _heroDescription, value);
    }

    public string SelectedPresetTitle
    {
        get => _selectedPresetTitle;
        private set => SetProperty(ref _selectedPresetTitle, value);
    }

    public string ActiveProfileLine => $"Profiles: {Farms.Count} loaded ({FarmsSourcePill})";
    public string DbConnectionLine
    {
        get => _dbConnectionLine;
        private set => SetProperty(ref _dbConnectionLine, value);
    }

    public string WatcherBadgeLine => FrameWatcherEnabled
        ? (_dataService.IsFrameWatcherRunning ? "FrameWatcher: running" : "FrameWatcher: armed")
        : "FrameWatcher: standby";

    public string FarmsSourcePill
    {
        get => _farmsSourcePill;
        private set
        {
            if (SetProperty(ref _farmsSourcePill, value))
                OnPropertyChanged(nameof(ActiveProfileLine));
        }
    }

    public string FarmsSummaryCaption => $"{Farms.Count(f => f.IsEnabled)} of {Farms.Count} enabled • Toggle switches on Farms";

    // LDPlayer read-only discovery properties
    public bool IsDiscoveringLdPlayer
    {
        get => _isDiscoveringLdPlayer;
        private set
        {
            if (!SetProperty(ref _isDiscoveringLdPlayer, value))
                return;
            OnPropertyChanged(nameof(CanDiscoverLdPlayer));
            OnPropertyChanged(nameof(DiscoverLdPlayerButtonText));
            DiscoverLdPlayerCommand.RaiseCanExecuteChanged();
        }
    }

    public bool CanDiscoverLdPlayer => !_isDiscoveringLdPlayer;
    public string DiscoverLdPlayerButtonText => _isDiscoveringLdPlayer ? "Scanning..." : "Discover LDPlayer";

    public string DiscoveryStatusBadgeText
    {
        get => _discoveryStatusBadgeText;
        private set => SetProperty(ref _discoveryStatusBadgeText, value);
    }

    public IBrush DiscoveryBadgeBg => _discoveryStatusState switch
    {
        "found" => EmeraldSoft,
        "scanning" => CyanSoft,
        "error" => RoseSoft,
        "empty" => GoldSoft,
        _ => SlateSoft
    };

    public IBrush DiscoveryBadgeBorder => _discoveryStatusState switch
    {
        "found" => EmeraldBorder,
        "scanning" => CyanBorder,
        "error" => RoseBorder,
        "empty" => GoldBorder,
        _ => SlateBorder
    };

    public IBrush DiscoveryBadgeFg => _discoveryStatusState switch
    {
        "found" => EmeraldFg,
        "scanning" => CyanFg,
        "error" => RoseFg,
        "empty" => GoldFg,
        _ => SlateFg
    };

    public string DiscoveryStatusMessage
    {
        get => _discoveryStatusMessage;
        private set => SetProperty(ref _discoveryStatusMessage, value);
    }

    public string DiscoveryConsolePathLine
    {
        get => _discoveryConsolePathLine;
        private set
        {
            if (SetProperty(ref _discoveryConsolePathLine, value))
                OnPropertyChanged(nameof(HasDiscoveryConsolePath));
        }
    }

    public bool HasDiscoveryConsolePath => !string.IsNullOrWhiteSpace(_discoveryConsolePathLine);
    public bool HasDiscoveredInstances => DiscoveredInstances.Count > 0;
    public bool ShowDiscoveryEmptyMessage => DiscoveredInstances.Count == 0;

    // Dashboard gauges & KPIs
    public string GoldGaugeText => FarmCardViewModel.FormatLootCompact(_sessionGold);
    public string ElixirGaugeText => FarmCardViewModel.FormatLootCompact(_sessionElixir);
    public string DarkGaugeText => FarmCardViewModel.FormatLootCompact(_sessionDark);
    public string GoldGaugeSubtitle => _sessionGold > 0 ? $"{_sessionGold.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} total" : "Target 12M";
    public string ElixirGaugeSubtitle => _sessionElixir > 0 ? $"{_sessionElixir.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} total" : "Target 12M";
    public string DarkGaugeSubtitle => _sessionDark > 0 ? $"{_sessionDark.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} total" : "Target 180k";
    public double GoldGaugeFraction => _goldFraction;
    public double ElixirGaugeFraction => _elixirFraction;
    public double DarkGaugeFraction => _darkFraction;
    public string LootSourceCaption
    {
        get => _lootSourceCaption;
        private set => SetProperty(ref _lootSourceCaption, value);
    }

    public string TotalBattlesText
    {
        get => _totalBattlesText;
        private set => SetProperty(ref _totalBattlesText, value);
    }

    public string TotalStarsHint
    {
        get => _totalStarsHint;
        private set => SetProperty(ref _totalStarsHint, value);
    }

    public string AvgDarkText
    {
        get => _avgDarkText;
        private set => SetProperty(ref _avgDarkText, value);
    }

    public string HeroHoldStatusText => HeroOnlyMode ? "LOCKED" : "MIXED";

    public string LastAttackLabel
    {
        get => _lastAttackLabel;
        private set => SetProperty(ref _lastAttackLabel, value);
    }

    public string LastAttackSummary
    {
        get => _lastAttackSummary;
        private set => SetProperty(ref _lastAttackSummary, value);
    }

    public string LastAttackLoot
    {
        get => _lastAttackLoot;
        private set => SetProperty(ref _lastAttackLoot, value);
    }

    public string RollingCountCaption => $"{EventLog.Count} / {CoreConstants.DefaultRollingLength} ring slots active";

    public HistorySourceOptionViewModel? SelectedHistorySource
    {
        get => _selectedHistorySource;
        set
        {
            if (!SetProperty(ref _selectedHistorySource, value))
                return;
            if (_suppressHistorySourceReload || value is null)
                return;
            _selectedHistorySourceKey = value.Key;
            LoadHistory();
        }
    }

    public bool ShowHistoryEvents => _historyMode == "events";

    public string BattlesTabLabel => $"Battles ({_allBattles.Count})";
    public string EventsTabLabel => $"Events ({_allEvents.Count})";

    public string HistorySearchText
    {
        get => _historySearchText;
        set
        {
            if (SetProperty(ref _historySearchText, value))
                ApplyHistoryFilter();
        }
    }

    public bool IsHistoryEmpty => FilteredBattles.Count == 0;
    public bool IsEventsEmpty => FilteredEvents.Count == 0;
    public string HistoryTotalBattles { get => _historyTotalBattles; private set => SetProperty(ref _historyTotalBattles, value); }
    public string HistoryTotalGold { get => _historyTotalGold; private set => SetProperty(ref _historyTotalGold, value); }
    public string HistoryTotalElixir { get => _historyTotalElixir; private set => SetProperty(ref _historyTotalElixir, value); }
    public string HistoryTotalDark { get => _historyTotalDark; private set => SetProperty(ref _historyTotalDark, value); }
    public string HistoryEventsCountCaption { get => _historyEventsCountCaption; private set => SetProperty(ref _historyEventsCountCaption, value); }
    public string HistorySourceCaption { get => _historySourceCaption; private set => SetProperty(ref _historySourceCaption, value); }
    public string HistoryEmptyHint { get => _historyEmptyHint; private set => SetProperty(ref _historyEmptyHint, value); }
    public string HistoryEventsEmptyHint { get => _historyEventsEmptyHint; private set => SetProperty(ref _historyEventsEmptyHint, value); }

    public bool HeroOnlyMode
    {
        get => _heroOnlyMode;
        set
        {
            if (!SetProperty(ref _heroOnlyMode, value))
                return;
            OnPropertyChanged(nameof(HeroOnlyModeBadge));
            OnPropertyChanged(nameof(HeroHoldStatusText));
            ApplyHeroOnlyToToggles(value);
            RecordEvent("hero", "upgrades", value
                ? "Hero-Only mode enabled — buildings/walls deferred to protect Dark & Gold reserve."
                : "Mixed upgrade mode enabled — builders may fall back to lower priority ranks.");
        }
    }

    public string HeroOnlyModeBadge => HeroOnlyMode ? "PROTECTED" : "FLEXIBLE";

    public string PriorityOrderSummary
    {
        get
        {
            var active = UpgradePriorities.Where(p => p.IsEnabled).OrderBy(p => p.Rank).Select(p => p.Key);
            return "order = [" + string.Join(", ", active.Select(k => $"\"{k}\"")) + "]";
        }
    }

    public string VisionModelStatusLine { get => _visionModelStatusLine; private set => SetProperty(ref _visionModelStatusLine, value); }
    public string DirectMlBadgeText { get => _directMlBadgeText; private set => SetProperty(ref _directMlBadgeText, value); }
    public IBrush DirectMlBadgeBg => _directMlReady ? EmeraldSoft : GoldSoft;
    public IBrush DirectMlBadgeBorder => _directMlReady ? EmeraldBorder : GoldBorder;
    public IBrush DirectMlBadgeFg => _directMlReady ? EmeraldFg : GoldFg;

    // DirectML ONNX benchmark properties
    public bool IsBenchmarkRunning
    {
        get => _isBenchmarkRunning;
        private set
        {
            if (!SetProperty(ref _isBenchmarkRunning, value))
                return;
            OnPropertyChanged(nameof(CanRunBenchmark));
            OnPropertyChanged(nameof(BenchmarkButtonText));
            RunBenchmarkCommand.RaiseCanExecuteChanged();
        }
    }

    public bool CanRunBenchmark => !_isBenchmarkRunning;
    public string BenchmarkButtonText => _isBenchmarkRunning ? "Benchmarking..." : "Run Benchmark";

    public string BenchmarkProviderBadgeText
    {
        get => _benchmarkProviderBadgeText;
        private set => SetProperty(ref _benchmarkProviderBadgeText, value);
    }

    public IBrush BenchmarkBadgeBg => _benchmarkBadgeState switch
    {
        "dml" => EmeraldSoft,
        "cpu" => GoldSoft,
        "running" => CyanSoft,
        "error" => RoseSoft,
        _ => SlateSoft
    };

    public IBrush BenchmarkBadgeBorder => _benchmarkBadgeState switch
    {
        "dml" => EmeraldBorder,
        "cpu" => GoldBorder,
        "running" => CyanBorder,
        "error" => RoseBorder,
        _ => SlateBorder
    };

    public IBrush BenchmarkBadgeFg => _benchmarkBadgeState switch
    {
        "dml" => EmeraldFg,
        "cpu" => GoldFg,
        "running" => CyanFg,
        "error" => RoseFg,
        _ => SlateFg
    };

    public string BenchmarkP50Text { get => _benchmarkP50Text; private set => SetProperty(ref _benchmarkP50Text, value); }
    public string BenchmarkP95Text { get => _benchmarkP95Text; private set => SetProperty(ref _benchmarkP95Text, value); }
    public string BenchmarkClassCountText { get => _benchmarkClassCountText; private set => SetProperty(ref _benchmarkClassCountText, value); }
    public string BenchmarkDetailLine { get => _benchmarkDetailLine; private set => SetProperty(ref _benchmarkDetailLine, value); }

    public string VlmBadgeText => _vlmConfigured ? "CONFIGURED" : "DISABLED (SAFE)";
    public IBrush VlmBadgeBg => _vlmConfigured ? CyanSoft : SlateSoft;
    public IBrush VlmBadgeBorder => _vlmConfigured ? CyanBorder : SlateBorder;
    public IBrush VlmBadgeFg => _vlmConfigured ? CyanFg : SlateFg;
    public string VlmEndpointDisplay { get => _vlmEndpointDisplay; private set => SetProperty(ref _vlmEndpointDisplay, value); }
    public string VlmModelDisplay { get => _vlmModelDisplay; private set => SetProperty(ref _vlmModelDisplay, value); }
    public string VlmKeyPresenceDisplay { get => _vlmKeyPresenceDisplay; private set => SetProperty(ref _vlmKeyPresenceDisplay, value); }

    public string McpCommandSnippet => "python -m farmbot mcp";
    public string CopyMcpButtonText { get => _copyMcpButtonText; private set => SetProperty(ref _copyMcpButtonText, value); }
    public string CopyTomlButtonText { get => _copyTomlButtonText; private set => SetProperty(ref _copyTomlButtonText, value); }

    public bool FrameWatcherEnabled
    {
        get => _frameWatcherEnabled;
        set
        {
            if (!SetProperty(ref _frameWatcherEnabled, value))
                return;

            if (value)
            {
                _dataService.StartFrameWatcher();
                RecordEvent("ok", "watcher",
                    $"FrameWatcher loop started ({(int)WorkspaceDataService.WatcherPollInterval.TotalMilliseconds}ms interval; no ADB probes attached).");
            }
            else
            {
                _ = StopFrameWatcherSafeAsync();
                FrameWatcherLastInterruptLine = "Last interrupt: none";
                RecordEvent("info", "watcher", "FrameWatcher loop stopped and returned to standby.");
            }

            OnPropertyChanged(nameof(WatcherBadgeLine));
            OnPropertyChanged(nameof(FrameWatcherBadgeText));
            OnPropertyChanged(nameof(FrameWatcherBadgeBg));
            OnPropertyChanged(nameof(FrameWatcherBadgeBorder));
            OnPropertyChanged(nameof(FrameWatcherBadgeFg));
            OnPropertyChanged(nameof(FrameWatcherLoopStatus));
            OnPropertyChanged(nameof(CanTestWatcherSignal));
            TestWatcherSignalCommand.RaiseCanExecuteChanged();
            ClearWatcherInterruptCommand.RaiseCanExecuteChanged();
        }
    }

    public bool CanTestWatcherSignal => FrameWatcherEnabled && !_disposed;
    public string FrameWatcherBadgeText => FrameWatcherEnabled ? "RUNNING" : "STANDBY";
    public IBrush FrameWatcherBadgeBg => FrameWatcherEnabled ? EmeraldSoft : SlateSoft;
    public IBrush FrameWatcherBadgeBorder => FrameWatcherEnabled ? EmeraldBorder : SlateBorder;
    public IBrush FrameWatcherBadgeFg => FrameWatcherEnabled ? EmeraldFg : SlateFg;
    public string FrameWatcherLoopStatus => FrameWatcherEnabled
        ? $"Loop: active ({(int)WorkspaceDataService.WatcherPollInterval.TotalMilliseconds}ms poll) • idle (no ADB capture)"
        : "Loop: stopped (standby)";
    public string FrameWatcherLastInterruptLine
    {
        get => _frameWatcherLastInterruptLine;
        private set => SetProperty(ref _frameWatcherLastInterruptLine, value);
    }

    private void InitializePresets()
    {
        StrategyPresetViewModel CreatePreset(string id, string title, string subtitle, string icon, string accent, bool selected = false)
        {
            StrategyPresetViewModel? preset = null;
            preset = new StrategyPresetViewModel
            {
                Id = id,
                Title = title,
                Subtitle = subtitle,
                IconGlyph = icon,
                AccentHex = accent,
                IsSelected = selected,
                ApplyCommand = new RelayCommand(() => SelectPreset(preset!))
            };
            return preset;
        }

        StrategyPresets.Add(CreatePreset("hero-dark", "Hero-Only Dark Push", "Reserve gold • hold builders for heroes", "♛", "#A78BFA", selected: true));
        StrategyPresets.Add(CreatePreset("max-farm", "Max Farm + Auto Upgrades", "Fill storages & keep builders busy", "▶", "#34D399"));
        StrategyPresets.Add(CreatePreset("dead-base", "Dead-Base Speed Hunt", "Fast next-delay collector raids", "⚡", "#FBBF24"));
        StrategyPresets.Add(CreatePreset("trophy", "War / Trophy Push", "High-star tactical corner entries", "★", "#38BDF8"));
    }

    private void InitializeUpgrades()
    {
        void SyncPriority(UpgradeToggleItemViewModel changed)
        {
            var p = UpgradePriorities.FirstOrDefault(x => x.Key == changed.Key);
            if (p is not null)
                p.IsEnabled = changed.IsEnabled;
            OnPropertyChanged(nameof(PriorityOrderSummary));
            if (!_suppressToggleEvents)
                RecordEvent("upgrade", "upgrades", $"{changed.Title} set to {(changed.IsEnabled ? "ON" : "OFF")}.");
        }

        UpgradeToggles.Add(new UpgradeToggleItemViewModel
        {
            Key = "hero",
            Title = "Heroes",
            Description = "Prioritize Barbarian King, Archer Queen, Grand Warden, Royal Champion & Minion Prince.",
            AccentHex = "#A78BFA",
            Tag = "DARK / ELIXIR",
            IsEnabled = true,
            OnChanged = SyncPriority
        });
        UpgradeToggles.Add(new UpgradeToggleItemViewModel
        {
            Key = "town_hall",
            Title = "Town Hall",
            Description = "Allow automatic Town Hall upgrade when eligible.",
            AccentHex = "#FBBF24",
            Tag = "GOLD",
            IsEnabled = false,
            OnChanged = SyncPriority
        });
        UpgradeToggles.Add(new UpgradeToggleItemViewModel
        {
            Key = "building",
            Title = "Buildings & Defenses",
            Description = "Disabled automatically while Hero-Only mode is active to prevent wasting builders.",
            AccentHex = "#38BDF8",
            Tag = "GOLD / ELIXIR",
            IsEnabled = false,
            OnChanged = SyncPriority
        });
        UpgradeToggles.Add(new UpgradeToggleItemViewModel
        {
            Key = "wall",
            Title = "Walls",
            Description = "Dump excess loot into walls while strictly reserving search.min_own_gold_share.",
            AccentHex = "#34D399",
            Tag = "EXCESS LOOT",
            IsEnabled = false,
            OnChanged = SyncPriority
        });
        UpgradeToggles.Add(new UpgradeToggleItemViewModel
        {
            Key = "lab",
            Title = "Laboratory Research",
            Description = "Keep lab researching preferred troops/spells without touching builder slots.",
            AccentHex = "#C084FC",
            Tag = "ELIXIR / DARK",
            IsEnabled = true,
            OnChanged = SyncPriority
        });
        UpgradeToggles.Add(new UpgradeToggleItemViewModel
        {
            Key = "pet",
            Title = "Pet House",
            Description = "Upgrade unlocked Hero Pets when spare Dark Elixir exceeds hero reserve.",
            AccentHex = "#2DD4BF",
            Tag = "DARK",
            IsEnabled = true,
            OnChanged = SyncPriority
        });

        UpgradePriorityItemViewModel CreatePriority(int rank, string key, string label, string hint, string accent, bool enabled)
        {
            UpgradePriorityItemViewModel? item = null;
            item = new UpgradePriorityItemViewModel
            {
                Rank = rank,
                Key = key,
                Label = label,
                ResourceHint = hint,
                AccentHex = accent,
                IsEnabled = enabled,
                MoveUpCommand = new RelayCommand(() => MovePriority(item!, -1)),
                MoveDownCommand = new RelayCommand(() => MovePriority(item!, 1))
            };
            return item;
        }

        UpgradePriorities.Add(CreatePriority(1, "hero", "Heroes", "Dark Elixir / Elixir", "#A78BFA", true));
        UpgradePriorities.Add(CreatePriority(2, "pet", "Pet House", "Dark Elixir (spare)", "#2DD4BF", true));
        UpgradePriorities.Add(CreatePriority(3, "lab", "Laboratory", "Elixir / Dark Elixir", "#C084FC", true));
        UpgradePriorities.Add(CreatePriority(4, "town_hall", "Town Hall", "Gold", "#FBBF24", false));
        UpgradePriorities.Add(CreatePriority(5, "building", "Buildings", "Gold / Elixir", "#38BDF8", false));
        UpgradePriorities.Add(CreatePriority(6, "wall", "Walls", "Excess Gold / Elixir", "#34D399", false));
        foreach (var item in UpgradePriorities)
            item.TotalCount = UpgradePriorities.Count;
    }

    private void ResetHeroOnlyDefaults()
    {
        var defaultOrder = new[] { "hero", "pet", "lab", "town_hall", "building", "wall" };
        var enabledKeys = new HashSet<string>(StringComparer.Ordinal) { "hero", "pet", "lab" };

        _suppressToggleEvents = true;
        try
        {
            _heroOnlyMode = true;
            OnPropertyChanged(nameof(HeroOnlyMode));
            OnPropertyChanged(nameof(HeroOnlyModeBadge));
            OnPropertyChanged(nameof(HeroHoldStatusText));

            foreach (var toggle in UpgradeToggles)
                toggle.IsEnabled = enabledKeys.Contains(toggle.Key);

            var sorted = UpgradePriorities
                .OrderBy(p => Array.IndexOf(defaultOrder, p.Key))
                .ToList();
            for (var i = 0; i < sorted.Count; i++)
            {
                var currentIdx = UpgradePriorities.IndexOf(sorted[i]);
                if (currentIdx != i)
                    UpgradePriorities.Move(currentIdx, i);
                sorted[i].TotalCount = sorted.Count;
                sorted[i].Rank = i + 1;
                sorted[i].IsEnabled = enabledKeys.Contains(sorted[i].Key);
            }
        }
        finally
        {
            _suppressToggleEvents = false;
        }

        OnPropertyChanged(nameof(PriorityOrderSummary));
        RecordEvent("hero", "upgrades", "Reset to Hero-Only defaults (hero → pet → lab).");
    }

    private void ApplyHeroOnlyToToggles(bool heroOnly)
    {
        _suppressToggleEvents = true;
        try
        {
            foreach (var toggle in UpgradeToggles)
            {
                if (toggle.Key == "hero")
                    toggle.IsEnabled = true;
                else if (toggle.Key is "building" or "wall" or "town_hall")
                    toggle.IsEnabled = !heroOnly && toggle.IsEnabled;
            }
        }
        finally
        {
            _suppressToggleEvents = false;
        }
        OnPropertyChanged(nameof(PriorityOrderSummary));
    }

    private void MovePriority(UpgradePriorityItemViewModel item, int delta)
    {
        var idx = UpgradePriorities.IndexOf(item);
        var next = idx + delta;
        if (idx < 0 || next < 0 || next >= UpgradePriorities.Count)
            return;

        UpgradePriorities.Move(idx, next);
        for (var i = 0; i < UpgradePriorities.Count; i++)
            UpgradePriorities[i].Rank = i + 1;

        OnPropertyChanged(nameof(PriorityOrderSummary));
        RecordEvent("upgrade", "priority", $"Moved {item.Label} to rank #{item.Rank}.");
    }

    private void ToggleStart()
    {
        if (_disposed || _isStoppingFarms)
            return;

        if (BotState == "Paused")
        {
            var resumed = 0;
            foreach (var name in _dataService.ActiveFarmStates.Keys.ToList())
            {
                if (_dataService.ResumeFarmController(name))
                    resumed++;
            }

            foreach (var farm in Farms.Where(f => f.IsEnabled))
            {
                var st = _dataService.GetFarmState(farm.Name);
                if (st is null || st.State is FarmRunState.Stopped or FarmRunState.Faulted or FarmRunState.Idle)
                {
                    _dataService.StartFarmController(farm.Name, SelectedPresetTitle);
                    resumed++;
                }
            }

            BotState = "Running";
            HeaderStatusText = $"Resumed {Math.Max(1, resumed)} farm loop(s): {SelectedPresetTitle}";
            HeroHeadline = "Telemetry active";
            HeroDescription = "FarmRunner loops active with no ADB/emulator commands attached. Monitoring RollingContext, history.db, and opt-in FrameWatcher.";
            RecordEvent("ok", "runner", $"Resumed FarmRunner ({resumed} farm(s), preset: {SelectedPresetTitle}).");
            UpdateFarmRunnerBadge();
            return;
        }

        var targets = Farms.Where(f => f.IsEnabled).Select(f => f.Name).ToList();
        if (targets.Count == 0)
            targets.Add("console");

        foreach (var target in targets)
            _dataService.StartFarmController(target, SelectedPresetTitle);

        BotState = "Running";
        HeaderStatusText = $"Active: {SelectedPresetTitle} ({targets.Count} farm(s), no ADB attached)";
        HeroHeadline = "Telemetry active";
        HeroDescription = "FarmRunner manages live Start/Pause/Stop farm state transitions safely without invoking ADB or emulators unless explicitly attached.";
        RecordEvent("ok", "runner", $"Started FarmRunner for {targets.Count} farm(s) ({SelectedPresetTitle}; no ADB attached).");
        UpdateFarmRunnerBadge();
    }

    private void PauseFarms()
    {
        if (_disposed || _isStoppingFarms || BotState != "Running")
            return;

        var paused = 0;
        foreach (var name in _dataService.ActiveFarmStates.Keys.ToList())
        {
            if (_dataService.PauseFarmController(name))
                paused++;
        }

        BotState = "Paused";
        HeaderStatusText = $"Paused ({paused} farm(s))";
        HeroHeadline = "Paused";
        HeroDescription = "FarmRunner loops are paused cleanly at their async gate. Resume anytime or Stop to release loop resources.";
        RecordEvent("info", "runner", $"Paused {paused} active FarmRunner loop(s).");
        UpdateFarmRunnerBadge();
    }

    private async Task StopFarmsAsync()
    {
        if (_disposed || _isStoppingFarms)
            return;

        _isStoppingFarms = true;
        HeaderStatusText = "Stopping FarmRunner loops...";
        OnPropertyChanged(nameof(CanStartOrResume));
        OnPropertyChanged(nameof(CanPause));
        OnPropertyChanged(nameof(CanStop));
        StartCommand.RaiseCanExecuteChanged();
        PauseCommand.RaiseCanExecuteChanged();
        StopCommand.RaiseCanExecuteChanged();

        try
        {
            await _dataService.StopAllFarmsAsync(TimeSpan.FromSeconds(3));
            if (_disposed)
                return;

            PostToUi(() =>
            {
                BotState = "Stopped";
                HeaderStatusText = "Stopped cleanly";
                HeroHeadline = "Session stopped";
                HeroDescription = "All FarmRunner loops stopped and cleaned up. Press Start to launch telemetry again.";
                RecordEvent("info", "runner", "Stopped all FarmRunner loops cleanly.");
                UpdateFarmRunnerBadge();
            });
        }
        finally
        {
            if (!_disposed)
            {
                PostToUi(() =>
                {
                    _isStoppingFarms = false;
                    OnPropertyChanged(nameof(CanStartOrResume));
                    OnPropertyChanged(nameof(CanPause));
                    OnPropertyChanged(nameof(CanStop));
                    StartCommand.RaiseCanExecuteChanged();
                    PauseCommand.RaiseCanExecuteChanged();
                    StopCommand.RaiseCanExecuteChanged();
                });
            }
        }
    }

    private void OnFarmStatusChanged(string farmName, string status)
    {
        if (_disposed)
            return;

        PostToUi(() =>
        {
            if (_disposed)
                return;

            var snap = _dataService.GetFarmState(farmName);
            var card = Farms.FirstOrDefault(f => string.Equals(f.Name, farmName, StringComparison.OrdinalIgnoreCase));
            if (card is not null && snap is not null)
            {
                card.SetRunnerState(snap.State switch
                {
                    FarmRunState.Idle => "READY",
                    _ => snap.State.ToString().ToUpperInvariant()
                });
            }

            UpdateFarmRunnerBadge();

            // Log concise transitions/errors without flooding every heartbeat.
            if (status is "Starting" or "Running" or "Paused" or "Stopping" or "Stopped"
                || status.StartsWith("Faulted:", StringComparison.Ordinal)
                || status.StartsWith("Retrying", StringComparison.Ordinal)
                || status.Contains("no ADB", StringComparison.OrdinalIgnoreCase))
            {
                var kind = status.StartsWith("Faulted:", StringComparison.Ordinal)
                    ? "error"
                    : status is "Running" ? "ok" : "info";
                RecordEvent(kind, farmName, $"FarmRunner: {status}");
            }
        });
    }

    private void UpdateFarmRunnerBadge()
    {
        var states = _dataService.ActiveFarmStates.Values;
        var running = states.Count(s => s.State is FarmRunState.Starting or FarmRunState.Running);
        var paused = states.Count(s => s.State == FarmRunState.Paused);
        var faulted = states.Count(s => s.State == FarmRunState.Faulted);

        FarmRunnerBadgeLine = (running, paused, faulted) switch
        {
            (> 0, > 0, _) => $"FarmRunner: {running} running, {paused} paused",
            (> 0, 0, _) => $"FarmRunner: {running} running",
            (0, > 0, _) => $"FarmRunner: {paused} paused",
            (0, 0, > 0) => $"FarmRunner: {faulted} faulted",
            _ => "FarmRunner: idle"
        };
    }

    private void RefreshStreamProbe() => RefreshStreamProbe(logEvent: true);

    private void RefreshStreamProbe(bool logEvent)
    {
        var probe = _dataService.ProbeFrameStream();
        _streamScrcpyAvailable = probe.ScrcpyAvailable;
        StreamProbeBadgeText = probe.BadgeText;
        StreamProbeSummary = probe.SummaryText;
        StreamProbeDetail = probe.DetailText;
        OnPropertyChanged(nameof(StreamProbeBadgeBg));
        OnPropertyChanged(nameof(StreamProbeBadgeBorder));
        OnPropertyChanged(nameof(StreamProbeBadgeFg));
        OnPropertyChanged(nameof(StreamProbeSummaryFg));

        if (logEvent)
            RecordEvent(probe.ScrcpyAvailable ? "ok" : "info", "stream", $"Stream probe: {probe.SummaryText}");
    }

    private void SelectPreset(StrategyPresetViewModel preset)
    {
        foreach (var p in StrategyPresets)
            p.IsSelected = ReferenceEquals(p, preset);

        SelectedPresetTitle = preset.Title;
        if (preset.Id == "hero-dark")
            HeroOnlyMode = true;
        else if (preset.Id == "max-farm")
            HeroOnlyMode = false;

        RecordEvent("preset", "strategy", $"Applied preset '{preset.Title}' ({preset.Subtitle}).");
    }

    private void LoadFarms()
    {
        _suppressFarmToggleEvents = true;
        try
        {
            var result = _dataService.LoadFarmProfiles();
            Farms.Clear();
            FarmsPreview.Clear();
            foreach (var card in result.Cards)
            {
                var snap = _dataService.GetFarmState(card.Name);
                if (snap is not null && snap.State != FarmRunState.Idle)
                    card.SetRunnerState(snap.State.ToString().ToUpperInvariant());

                card.PropertyChanged += (_, args) =>
                {
                    if (_suppressFarmToggleEvents || args.PropertyName != nameof(FarmCardViewModel.IsEnabled))
                        return;

                    OnPropertyChanged(nameof(FarmsSummaryCaption));
                    if (card.IsEnabled)
                    {
                        if (BotState == "Running")
                            _dataService.StartFarmController(card.Name, SelectedPresetTitle);
                        RecordEvent("info", card.Name, BotState == "Running"
                            ? "Farm toggled ON — started in FarmRunner."
                            : "Farm toggled ON.");
                    }
                    else
                    {
                        if (BotState is "Running" or "Paused")
                            _ = _dataService.StopFarmControllerAsync(card.Name, TimeSpan.FromSeconds(2));
                        RecordEvent("info", card.Name, BotState is "Running" or "Paused"
                            ? "Farm toggled OFF — stopping in FarmRunner."
                            : "Farm toggled OFF.");
                    }
                };
                Farms.Add(card);
            }

            foreach (var preview in Farms.Take(4))
                FarmsPreview.Add(preview);

            FarmsSourcePill = result.SourceLabel;
            OnPropertyChanged(nameof(FarmsSummaryCaption));
            OnPropertyChanged(nameof(ActiveProfileLine));
            UpdateFarmRunnerBadge();
        }
        finally
        {
            _suppressFarmToggleEvents = false;
        }
    }

    private async Task DiscoverLdPlayerAsync()
    {
        if (_disposed || _isDiscoveringLdPlayer)
            return;

        _discoveryCts?.Cancel();
        _discoveryCts?.Dispose();
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        _discoveryCts = cts;

        IsDiscoveringLdPlayer = true;
        SetDiscoveryBadge("SCANNING", "scanning");
        DiscoveryStatusMessage = "Running read-only ldconsole.exe list2 scan...";
        HeaderStatusText = "Discovering LDPlayer instances (read-only)...";
        RecordEvent("info", "ldplayer", "Started read-only LDPlayer discovery (ldconsole.exe list2).");

        try
        {
            var result = await _dataService.DiscoverLdPlayerInstancesAsync(token);
            if (_disposed || token.IsCancellationRequested)
                return;

            PostToUi(() =>
            {
                DiscoveredInstances.Clear();
                foreach (var inst in result.Instances)
                {
                    DiscoveredInstances.Add(new DiscoveredInstanceViewModel
                    {
                        Index = inst.Index,
                        Title = string.IsNullOrWhiteSpace(inst.Title) ? $"LDPlayer {inst.Index}" : inst.Title,
                        Serial = inst.Serial,
                        IsRunning = inst.IsRunning,
                        Pid = inst.Pid,
                        Width = inst.Width,
                        Height = inst.Height,
                        Dpi = inst.Dpi
                    });
                }

                OnPropertyChanged(nameof(HasDiscoveredInstances));
                OnPropertyChanged(nameof(ShowDiscoveryEmptyMessage));

                DiscoveryConsolePathLine = result.ConsoleFound && !string.IsNullOrWhiteSpace(result.ConsolePath)
                    ? result.ConsolePath
                    : string.Empty;
                DiscoveryStatusMessage = result.StatusMessage;

                if (result.Failed)
                {
                    SetDiscoveryBadge("ERROR", "error");
                    HeaderStatusText = "LDPlayer discovery failed";
                    RecordEvent("error", "ldplayer", result.StatusMessage);
                }
                else if (result.Instances.Count > 0)
                {
                    SetDiscoveryBadge($"FOUND {result.Instances.Count}", "found");
                    HeaderStatusText = $"Discovered {result.Instances.Count} LDPlayer instance(s)";
                    RecordEvent("ok", "ldplayer", result.StatusMessage);
                }
                else
                {
                    SetDiscoveryBadge("NOT FOUND", "empty");
                    HeaderStatusText = "No LDPlayer instances detected";
                    RecordEvent("info", "ldplayer", result.StatusMessage);
                }
            });
        }
        catch (OperationCanceledException)
        {
            // Disposed or superseded by a newer scan.
        }
        finally
        {
            if (!_disposed)
            {
                PostToUi(() => IsDiscoveringLdPlayer = false);
            }
        }
    }

    private async Task RunBenchmarkAsync()
    {
        if (_disposed || _isBenchmarkRunning)
            return;

        _benchmarkCts?.Cancel();
        _benchmarkCts?.Dispose();
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        _benchmarkCts = cts;

        IsBenchmarkRunning = true;
        SetBenchmarkBadge("RUNNING", "running");
        BenchmarkP50Text = "—";
        BenchmarkP95Text = "—";
        BenchmarkClassCountText = "—";
        BenchmarkDetailLine = "Loading v5_640.onnx and running 1 warm-up + 5 timed frames on background Task.Run...";
        HeaderStatusText = "Running DirectML ONNX benchmark...";
        RecordEvent("info", "vision", "Started DirectML ONNX benchmark (v5_640.onnx, 1 warm-up + 5 frames).");

        try
        {
            var result = await _dataService.RunVisionBenchmarkAsync(token);
            if (_disposed || token.IsCancellationRequested)
                return;

            PostToUi(() =>
            {
                BenchmarkDetailLine = result.SummaryMessage;
                BenchmarkClassCountText = result.ClassCount > 0 ? result.ClassCount.ToString() : "—";

                if (result.Success)
                {
                    var isDml = string.Equals(result.Provider, "DmlExecutionProvider", StringComparison.OrdinalIgnoreCase);
                    SetBenchmarkBadge(result.Provider, isDml ? "dml" : "cpu");
                    BenchmarkP50Text = $"{result.P50Ms:0.0} ms";
                    BenchmarkP95Text = $"{result.P95Ms:0.0} ms";
                    VisionModelStatusLine = $"v5_640.onnx • {result.Provider} • {result.ClassCount} classes ({result.InputWidth}×{result.InputHeight})";
                    HeaderStatusText = $"Benchmark done: {result.Provider} p50 {result.P50Ms:0.0}ms / p95 {result.P95Ms:0.0}ms";
                    RecordEvent("ok", "vision",
                        $"ONNX benchmark complete: {result.Provider} | p50={result.P50Ms:0.0}ms | p95={result.P95Ms:0.0}ms | classes={result.ClassCount}.");
                }
                else
                {
                    var state = string.Equals(result.Provider, "Unavailable", StringComparison.OrdinalIgnoreCase) ? "standby" : "error";
                    SetBenchmarkBadge(result.Provider.ToUpperInvariant(), state);
                    BenchmarkP50Text = "—";
                    BenchmarkP95Text = "—";
                    HeaderStatusText = "ONNX benchmark unavailable";
                    RecordEvent("error", "vision", result.SummaryMessage);
                }
            });
        }
        catch (OperationCanceledException)
        {
            // Disposed or superseded by a newer benchmark.
        }
        finally
        {
            if (!_disposed)
            {
                PostToUi(() => IsBenchmarkRunning = false);
            }
        }
    }

    private void SendTestWatcherSignal()
    {
        if (!_dataService.TriggerTestWatcherSignal())
        {
            RecordEvent("info", "watcher", "FrameWatcher is not running; enable toggle first.");
        }
    }

    private void ClearWatcherInterrupt()
    {
        _dataService.ClearWatcherInterrupt();
        FrameWatcherLastInterruptLine = "Last interrupt: none";
        RecordEvent("info", "watcher", "Cleared FrameWatcher interrupt latch.");
    }

    private void OnFrameWatcherInterrupt(InterruptEvent ev)
    {
        if (_disposed)
            return;

        PostToUi(() =>
        {
            if (_disposed)
                return;

            FrameWatcherLastInterruptLine = $"Last interrupt: [{ev.Kind}] {ev.Reason}";
            RefreshEventLogView();
        });
    }

    private async Task StopFrameWatcherSafeAsync()
    {
        try
        {
            await _dataService.StopFrameWatcherAsync();
            if (!_disposed)
            {
                PostToUi(() =>
                {
                    OnPropertyChanged(nameof(WatcherBadgeLine));
                    OnPropertyChanged(nameof(FrameWatcherLoopStatus));
                });
            }
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                RecordEvent("error", "watcher", $"FrameWatcher stop error: {ex.GetType().Name}");
            }
        }
    }

    private void SetDiscoveryBadge(string text, string state)
    {
        _discoveryStatusState = state;
        DiscoveryStatusBadgeText = text;
        OnPropertyChanged(nameof(DiscoveryBadgeBg));
        OnPropertyChanged(nameof(DiscoveryBadgeBorder));
        OnPropertyChanged(nameof(DiscoveryBadgeFg));
    }

    private void SetBenchmarkBadge(string text, string state)
    {
        _benchmarkBadgeState = state;
        BenchmarkProviderBadgeText = text;
        OnPropertyChanged(nameof(BenchmarkBadgeBg));
        OnPropertyChanged(nameof(BenchmarkBadgeBorder));
        OnPropertyChanged(nameof(BenchmarkBadgeFg));
    }

    private void LoadHistory()
    {
        var snapshot = _dataService.LoadHistorySnapshot(_selectedHistorySourceKey);

        _suppressHistorySourceReload = true;
        try
        {
            HistorySources.Clear();
            foreach (var opt in snapshot.Sources)
                HistorySources.Add(opt);

            var matched = HistorySources.FirstOrDefault(o =>
                string.Equals(o.Key, _selectedHistorySourceKey, StringComparison.OrdinalIgnoreCase))
                ?? HistorySources.FirstOrDefault();
            _selectedHistorySource = matched;
            _selectedHistorySourceKey = matched?.Key ?? "all";
            OnPropertyChanged(nameof(SelectedHistorySource));
        }
        finally
        {
            _suppressHistorySourceReload = false;
        }

        if (_liveTelemetryLoaded)
        {
            ApplyLiveBattleAggregation();
        }
        else
        {
            _allBattles.Clear();
            _allBattles.AddRange(snapshot.Battles);
        }
        _allEvents.Clear();
        _allEvents.AddRange(snapshot.Events);

        if (!_historyModeInitialized)
        {
            _historyModeInitialized = true;
            _historyMode = (snapshot.TotalBattles == 0 && _csvBattles.Count == 0 && snapshot.TotalEvents > 0)
                ? "events"
                : "battles";
            _showHistoryEvents = _historyMode == "events";
            OnPropertyChanged(nameof(ShowHistoryEvents));
            OnPropertyChanged(nameof(ShowHistoryBattles));
            OnPropertyChanged(nameof(ShowHistoryConsole));
        }

        HistorySourceCaption = snapshot.SourceLabel;
        HistoryEmptyHint = snapshot.EmptyHint;
        HistoryEventsCountCaption = $"{snapshot.TotalEvents:N0} events logged";
        HistoryEventsEmptyHint = snapshot.DbFound
            ? "No events matching the current filter."
            : snapshot.EmptyHint;

        DbConnectionLine = snapshot.DbFound
            ? snapshot.TotalBattles > 0
                ? $"history.db: {snapshot.TotalBattles} battles • {snapshot.TotalEvents} events"
                : $"history.db: {snapshot.SourceCount} DBs • {snapshot.TotalEvents} events"
            : "history.db: not found";

        _sessionGold = snapshot.TotalGold;
        _sessionElixir = snapshot.TotalElixir;
        _sessionDark = snapshot.TotalDark;
        _goldFraction = snapshot.TotalGold > 0 ? Math.Clamp(snapshot.TotalGold / 12_000_000.0, 0.04, 1.0) : 0.0;
        _elixirFraction = snapshot.TotalElixir > 0 ? Math.Clamp(snapshot.TotalElixir / 12_000_000.0, 0.04, 1.0) : 0.0;
        _darkFraction = snapshot.TotalDark > 0 ? Math.Clamp(snapshot.TotalDark / 180_000.0, 0.04, 1.0) : 0.0;

        LootSourceCaption = snapshot.DbFound
            ? snapshot.TotalBattles > 0
                ? $"Aggregated from {snapshot.TotalBattles} battle(s) • {snapshot.SourceCount} DBs"
                : $"Read-only across {snapshot.SourceCount} DBs ({snapshot.TotalEvents} events • 0 battles)"
            : "Standby — drop history.db in workspace root to show live totals";

        TotalBattlesText = snapshot.TotalBattles.ToString("N0");
        TotalStarsHint = snapshot.TotalBattles > 0
            ? $"{snapshot.TotalStars:N0} total stars"
            : $"{snapshot.TotalEvents:N0} events logged";
        AvgDarkText = snapshot.TotalBattles > 0
            ? FarmCardViewModel.FormatCompact((int)(snapshot.TotalDark / Math.Max(1, snapshot.TotalBattles)))
            : "0";

        if (snapshot.Battles.Count > 0)
        {
            var latest = snapshot.Battles[0];
            LastAttackLabel = "LAST ATTACK";
            LastAttackSummary = $"{latest.Farm} ({latest.Account}) • {latest.StarsDisplay} • {latest.DamageDisplay}";
            LastAttackLoot = $"{FarmCardViewModel.FormatCompact((int)Math.Min(int.MaxValue, latest.Gold))} G  /  " +
                             $"{FarmCardViewModel.FormatCompact((int)Math.Min(int.MaxValue, latest.Elixir))} E  /  " +
                             $"{FarmCardViewModel.FormatCompact((int)Math.Min(int.MaxValue, latest.Dark))} D";
        }
        else if (snapshot.Events.Count > 0)
        {
            var latestEv = snapshot.Events[0];
            LastAttackLabel = "LATEST EVENT";
            LastAttackSummary = $"{latestEv.Farm} • {latestEv.Message}";
            LastAttackLoot = latestEv.TimeDisplay;
        }
        else
        {
            LastAttackLabel = "LAST ATTACK";
            LastAttackSummary = "No attacks recorded yet";
            LastAttackLoot = "—";
        }

        HistoryTotalBattles = snapshot.TotalBattles.ToString("N0");
        HistoryTotalGold = FarmCardViewModel.FormatLootCompact(snapshot.TotalGold);
        HistoryTotalElixir = FarmCardViewModel.FormatLootCompact(snapshot.TotalElixir);
        HistoryTotalDark = FarmCardViewModel.FormatLootCompact(snapshot.TotalDark);

        OnPropertyChanged(nameof(BattlesTabLabel));
        OnPropertyChanged(nameof(EventsTabLabel));
        OnPropertyChanged(nameof(GoldGaugeText));
        OnPropertyChanged(nameof(ElixirGaugeText));
        OnPropertyChanged(nameof(DarkGaugeText));
        OnPropertyChanged(nameof(GoldGaugeSubtitle));
        OnPropertyChanged(nameof(ElixirGaugeSubtitle));
        OnPropertyChanged(nameof(DarkGaugeSubtitle));
        OnPropertyChanged(nameof(GoldGaugeFraction));
        OnPropertyChanged(nameof(ElixirGaugeFraction));
        OnPropertyChanged(nameof(DarkGaugeFraction));

        ApplyHistoryFilter();
    }

    private void ApplyHistoryFilter()
    {
        var query = (HistorySearchText ?? string.Empty).Trim().ToLowerInvariant();

        FilteredBattles.Clear();
        foreach (var row in _allBattles)
        {
            if (!MatchesBattleFilters(row, query))
                continue;
            FilteredBattles.Add(row);
        }

        FilteredEvents.Clear();
        foreach (var ev in _allEvents)
        {
            if (!MatchesEventFilters(ev, query))
                continue;
            FilteredEvents.Add(ev);
        }

        FilterConsoleLogsCore(query);

        OnPropertyChanged(nameof(IsHistoryEmpty));
        OnPropertyChanged(nameof(IsEventsEmpty));
        OnPropertyChanged(nameof(IsConsoleEmpty));
    }

    private void LoadEnvironmentStatus()
    {
        var env = _dataService.InspectRuntimeStatus();
        _directMlReady = env.DirectMlAvailable;
        DirectMlBadgeText = env.DirectMlAvailable ? "DIRECTML READY" : "CPU FALLBACK";
        VisionModelStatusLine = env.VisionModelSummary;
        _vlmConfigured = env.VlmConfigured;
        VlmEndpointDisplay = env.VlmEndpointDisplay;
        VlmModelDisplay = env.VlmModelDisplay;
        VlmKeyPresenceDisplay = env.VlmKeyPresenceDisplay;

        OnPropertyChanged(nameof(DirectMlBadgeBg));
        OnPropertyChanged(nameof(DirectMlBadgeBorder));
        OnPropertyChanged(nameof(DirectMlBadgeFg));
        OnPropertyChanged(nameof(VlmBadgeText));
        OnPropertyChanged(nameof(VlmBadgeBg));
        OnPropertyChanged(nameof(VlmBadgeBorder));
        OnPropertyChanged(nameof(VlmBadgeFg));
    }

    private void RecordEvent(string kind, string farm, string message)
    {
        _dataService.AppendEvent(kind, farm, message);
        PostToUi(RefreshEventLogView);
    }

    private void RefreshEventLogView()
    {
        EventLog.Clear();
        foreach (var item in _dataService.GetRecentEvents().Reverse())
            EventLog.Add(item);
        OnPropertyChanged(nameof(RollingCountCaption));
    }

    private async Task CopyMcpSnippetAsync()
    {
        try
        {
            if (CopyToClipboardHandler is not null)
            {
                await CopyToClipboardHandler(McpCommandSnippet);
                CopyMcpButtonText = "Copied!";
                RecordEvent("ok", "mcp", "Copied stdio command: python -m farmbot mcp");
                await Task.Delay(1600);
                if (!_disposed)
                    CopyMcpButtonText = "Copy Command";
            }
        }
        catch (Exception ex)
        {
            if (!_disposed)
                RecordEvent("error", "mcp", $"Clipboard copy failed: {ex.GetType().Name}");
        }
    }

    private async Task CopyUpgradeOrderTomlAsync()
    {
        try
        {
            var snippet = $"[upgrade]\nhero_only = {(HeroOnlyMode ? "true" : "false")}\n{PriorityOrderSummary}";
            if (CopyToClipboardHandler is not null)
            {
                await CopyToClipboardHandler(snippet);
                CopyTomlButtonText = "Copied!";
                RecordEvent("ok", "upgrades", $"Copied TOML preview: {PriorityOrderSummary}");
                await Task.Delay(1600);
                if (!_disposed)
                    CopyTomlButtonText = "Copy TOML";
            }
        }
        catch (Exception ex)
        {
            if (!_disposed)
                RecordEvent("error", "upgrades", $"Clipboard copy failed: {ex.GetType().Name}");
        }
    }

    private static void PostToUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
            action();
        else
            Dispatcher.UIThread.Post(action);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _dataService.FrameWatcherInterrupt -= OnFrameWatcherInterrupt;
        _dataService.FarmStatusChanged -= OnFarmStatusChanged;

        _discoveryCts?.Cancel();
        _discoveryCts?.Dispose();
        _discoveryCts = null;

        _benchmarkCts?.Cancel();
        _benchmarkCts?.Dispose();
        _benchmarkCts = null;

        DisposeRewards();
        DisposeLive();
        _dataService.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;

        DisposeRewards();
        DisposeLive();
        _dataService.FrameWatcherInterrupt -= OnFrameWatcherInterrupt;
        _dataService.FarmStatusChanged -= OnFarmStatusChanged;

        _discoveryCts?.Cancel();
        _discoveryCts?.Dispose();
        _discoveryCts = null;

        _benchmarkCts?.Cancel();
        _benchmarkCts?.Dispose();
        _benchmarkCts = null;

        await _dataService.DisposeAsync().ConfigureAwait(false);
    }
}
