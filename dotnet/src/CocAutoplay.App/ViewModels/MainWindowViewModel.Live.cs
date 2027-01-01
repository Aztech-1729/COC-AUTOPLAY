using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using Avalonia.Media;
using Avalonia.Threading;
using CocAutoplay.App.Services;
using CocAutoplay.Core;

namespace CocAutoplay.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly BotWorkerManager _workerManager = new();
    private readonly AutonomousScheduler _scheduler = new();
    private readonly List<CsvBattleEntry> _csvBattles = [];
    private readonly List<ConsoleLogRowViewModel> _allConsoleLogs = [];
    private DispatcherTimer? _livePollTimer;
    private DispatcherTimer? _countdownTimer;
    private DispatcherTimer? _schedulerTimer;
    private bool _schedulerActionInFlight;
    private bool _autoRotateEnabled;
    private bool _autoQuitVmAfterRun = true;
    private int _maxConcurrentVms = 1;
    private long _minFreeRamMb = 2200;
    private string _memoryReadoutText = "RAM —";
    private string _schedulerStatusText = "Manual mode — auto-rotate off";
    private string _schedulerBadgeText = "MANUAL";
    private CancellationTokenSource? _liveStreamCts;
    private bool _livePollingEnabled;
    private bool _isRefreshingLive;
    private bool _isLiveStreamActive;
    private bool _liveTelemetryLoaded;
    private bool _showTodayLoot;
    private bool _showUpgradeTimers = true;
    private string _historyMode = "battles";
    private string _severityFilter = "all";
    private string _selectedStreamSpeed = "60 FPS";
    private FullLiveTelemetry? _latestTelemetry;
    private int _lastBattleCount = -1;
    private string _lastProfilesSignature = string.Empty;
    private long _farmLogOffset = -1;
    private int _lastLogFarmNumber;
    private LiveAccountTileViewModel[] _runningTileSnapshot = [];
    private static readonly System.Text.RegularExpressions.Regex FarmLogLineRegex = new(
        @"^\d{4}-\d{2}-\d{2}\s+(?<time>\d{2}:\d{2}:\d{2})(?:,\d+)?\s+(?<level>[A-Z]+)\s+(?:\[farm\s+(?<farm>\d+)\]\s+)?(?:[a-zA-Z0-9_.]+:\s+)?(?<msg>.*)$",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private LiveAccountTileViewModel? _selectedAccountTile;
    private readonly Dictionary<int, NativeWindowCapture> _nativeCaptures = [];

    private static readonly (int DataId, string ShortName, string FullName)[] AllHeroRoster =
    [
        (28000000, "King", "Barbarian King"),
        (28000001, "Queen", "Archer Queen"),
        (28000002, "Warden", "Grand Warden"),
        (28000004, "RC", "Royal Champion"),
        (28000006, "MP", "Minion Prince")
    ];

    private string _totalActiveUpgradesText = "0";
    private string _heroesUpgradingCountText = "0";
    private string _labPetsUpgradingCountText = "0";
    private string _soonestUpgradeTitle = "—";
    private string _soonestUpgradeCountdown = "—";

    private string _totalAccountsText = "0";
    private string _onlineAccountsChipText = "0 ONLINE";
    private string _activeBotsHintText = "0 bot workers running";
    private string _todayRaidsBadgeText = "0 today";
    private string _liveThreeStarRateText = "—";
    private string _liveAvgDamageHint = "Avg damage: —";
    private string _openIssuesCountText = "0";
    private string _openIssuesHintText = "All systems nominal";
    private string _headerSummaryBadgeText = "0 Accounts • 0 Online";
    private string _workerRuntimeStatusLine = "Python .venv check pending";

    public ObservableCollection<LiveAccountTileViewModel> LiveAccounts { get; } = [];
    public ObservableCollection<DiagnosticIssueViewModel> DiagnosticIssues { get; } = [];
    public ObservableCollection<DiagnosticIssueViewModel> VisibleDiagnosticIssues { get; } = [];
    public ObservableCollection<ConsoleLogRowViewModel> FilteredConsoleLogs { get; } = [];
    public ObservableCollection<RaidBarViewModel> RecentRaidBars { get; } = [];
    public ObservableCollection<ActiveUpgradeRowViewModel> SoonestUpgrades { get; } = [];
    public IReadOnlyList<string> StreamSpeedOptions { get; } = ["60 FPS", "30 FPS", "15 FPS", "5 FPS"];

    private bool _showInfoDiagnostics;
    private int _diagnosticActionableCount;
    private int _diagnosticInfoCount;
    private string _diagnosticsBadgeText = "0 issues";
    private string _historyPageSubtitle = "All raids from attacks.csv and history.db";
    private string _recentRaidsCaption = "Last 16 raids";
    private string _sidebarFooterSummary = "0 acc · 0 online";
    private bool _hasAnyAccountExtras;
    private string _dashboardAuditSummaryText = string.Empty;
    private string _dashboardAuditAlertsText = string.Empty;
    private bool _dashboardHasAuditAlerts;
    private string _dashboardBbIdleText = string.Empty;
    private bool _dashboardHasBbIdle;
    private string _dashboardMagicFullText = string.Empty;
    private bool _dashboardHasMagicFull;
    public string DiagnosticsBadgeText { get => _diagnosticsBadgeText; private set => SetProperty(ref _diagnosticsBadgeText, value); }
    public string HistoryPageSubtitle { get => _historyPageSubtitle; private set => SetProperty(ref _historyPageSubtitle, value); }
    public string RecentRaidsCaption { get => _recentRaidsCaption; private set => SetProperty(ref _recentRaidsCaption, value); }
    public string SidebarFooterSummary { get => _sidebarFooterSummary; private set => SetProperty(ref _sidebarFooterSummary, value); }
    public bool HasAnyAccountExtras { get => _hasAnyAccountExtras; private set => SetProperty(ref _hasAnyAccountExtras, value); }
    public string DashboardAuditSummaryText { get => _dashboardAuditSummaryText; private set => SetProperty(ref _dashboardAuditSummaryText, value); }
    public string DashboardAuditAlertsText { get => _dashboardAuditAlertsText; private set => SetProperty(ref _dashboardAuditAlertsText, value); }
    public bool DashboardHasAuditAlerts { get => _dashboardHasAuditAlerts; private set => SetProperty(ref _dashboardHasAuditAlerts, value); }
    public string DashboardBbIdleText { get => _dashboardBbIdleText; private set => SetProperty(ref _dashboardBbIdleText, value); }
    public bool DashboardHasBbIdle { get => _dashboardHasBbIdle; private set => SetProperty(ref _dashboardHasBbIdle, value); }
    public string DashboardMagicFullText { get => _dashboardMagicFullText; private set => SetProperty(ref _dashboardMagicFullText, value); }
    public bool DashboardHasMagicFull { get => _dashboardHasMagicFull; private set => SetProperty(ref _dashboardHasMagicFull, value); }

    public RelayCommand RefreshLiveCommand { get; private set; } = null!;
    public RelayCommand ToggleLivePollingCommand { get; private set; } = null!;
    public RelayCommand ToggleLiveStreamCommand { get; private set; } = null!;
    public RelayCommand SnapshotAllVmsCommand { get; private set; } = null!;
    public RelayCommand StopAllWorkersCommand { get; private set; } = null!;
    public RelayCommand SetLootScopeCommand { get; private set; } = null!;
    public RelayCommand SetSeverityFilterCommand { get; private set; } = null!;
    public RelayCommand ClearConsoleCommand { get; private set; } = null!;
    public RelayCommand OpenConsoleCommand { get; private set; } = null!;
    public RelayCommand SetUpgradesTabCommand { get; private set; } = null!;
    public RelayCommand ResetBreakersCommand { get; private set; } = null!;
    public RelayCommand BackToOverviewCommand { get; private set; } = null!;
    public RelayCommand ToggleInfoDiagnosticsCommand { get; private set; } = null!;

    public bool ShowInfoDiagnostics
    {
        get => _showInfoDiagnostics;
        set
        {
            if (SetProperty(ref _showInfoDiagnostics, value))
            {
                OnPropertyChanged(nameof(InfoDiagnosticsToggleText));
                RefreshVisibleDiagnostics();
            }
        }
    }

    public int DiagnosticActionableCount { get => _diagnosticActionableCount; private set => SetProperty(ref _diagnosticActionableCount, value); }
    public int DiagnosticInfoCount
    {
        get => _diagnosticInfoCount;
        private set
        {
            if (SetProperty(ref _diagnosticInfoCount, value))
            {
                OnPropertyChanged(nameof(HasInfoDiagnostics));
                OnPropertyChanged(nameof(InfoDiagnosticsToggleText));
            }
        }
    }

    public bool HasInfoDiagnostics => _diagnosticInfoCount > 0;
    public bool HasVisibleDiagnosticIssues => VisibleDiagnosticIssues.Count > 0;
    public string InfoDiagnosticsToggleText => _showInfoDiagnostics
        ? "Hide info"
        : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"+{_diagnosticInfoCount} info");

    private void RefreshVisibleDiagnostics()
    {
        DiagnosticActionableCount = DiagnosticFilterHelper.CountActionable(DiagnosticIssues);
        DiagnosticInfoCount = DiagnosticFilterHelper.CountInfo(DiagnosticIssues);

        VisibleDiagnosticIssues.Clear();
        foreach (var item in DiagnosticFilterHelper.Filter(DiagnosticIssues, _showInfoDiagnostics))
            VisibleDiagnosticIssues.Add(item);

        OnPropertyChanged(nameof(HasDiagnosticIssues));
        OnPropertyChanged(nameof(HasVisibleDiagnosticIssues));
    }

    public LiveAccountTileViewModel? SelectedAccountTile
    {
        get => _selectedAccountTile;
        set
        {
            if (!SetProperty(ref _selectedAccountTile, value))
                return;
            UpdateSidebarAccountSelection();
            if (ActivePage == AppPage.AccountDetail)
                OnPropertyChanged(nameof(ActivePageTitle));
        }
    }

    private void UpdateSidebarAccountSelection()
    {
        var highlightActive = ActivePage == AppPage.AccountDetail;
        for (var i = 0; i < LiveAccounts.Count; i++)
        {
            var tile = LiveAccounts[i];
            tile.IsSelected = highlightActive && ReferenceEquals(tile, _selectedAccountTile);
        }
    }

    public void SelectAccount(LiveAccountTileViewModel tile)
    {
        if (!string.IsNullOrWhiteSpace(tile.InstanceDir))
            tile.Extras = LiveTelemetryService.ReadExtrasJson(tile.InstanceDir);
        RebuildRosterIfNeeded(tile, _dataService.WorkspaceRoot, tile.InstanceDir, tile.AccountName);
        RefreshUpgradeOptimizerIfNeeded(tile, _dataService.WorkspaceRoot, tile.InstanceDir, tile.AccountName);
        var cfgPath = ProfileConfigEditor.ResolveConfigPath(_dataService.WorkspaceRoot, tile.InstanceDir, tile.AccountName);
        tile.LoadEditableConfig(_dataService.WorkspaceRoot, cfgPath);
        SelectedAccountTile = tile;
        ActivePage = AppPage.AccountDetail;
        UpdateSidebarAccountSelection();
        UpdateDashboardExtrasSummary();
    }

    public IReadOnlyList<int> MaxVmOptions { get; } = [1, 2, 3, 4];

    public bool AutoRotateEnabled
    {
        get => _autoRotateEnabled;
        set
        {
            if (SetProperty(ref _autoRotateEnabled, value))
            {
                OnPropertyChanged(nameof(SchedulerBadgeBg));
                OnPropertyChanged(nameof(SchedulerBadgeBorder));
                OnPropertyChanged(nameof(SchedulerBadgeFg));
                SchedulerBadgeText = value ? "AUTO" : "MANUAL";
                SchedulerStatusText = value ? "Evaluating timers & RAM..." : "Manual mode — auto-rotate off";
                RecordEvent("info", "scheduler", value
                    ? $"Auto-rotate enabled (max {_maxConcurrentVms} VM, min {_minFreeRamMb / 1024.0:0.0} GB free RAM)."
                    : "Auto-rotate disabled (manual control).");
                if (value)
                    _ = EvaluateAutonomousSchedulerAsync();
            }
        }
    }

    public bool AutoQuitVmAfterRun
    {
        get => _autoQuitVmAfterRun;
        set => SetProperty(ref _autoQuitVmAfterRun, value);
    }

    public int SelectedMaxConcurrentVms
    {
        get => _maxConcurrentVms;
        set => SetProperty(ref _maxConcurrentVms, Math.Clamp(value, 1, 4));
    }

    public long SelectedMinFreeRamMb
    {
        get => _minFreeRamMb;
        set => SetProperty(ref _minFreeRamMb, Math.Clamp(value, 512, 8192));
    }

    public string MemoryReadoutText { get => _memoryReadoutText; private set => SetProperty(ref _memoryReadoutText, value); }
    public string SchedulerStatusText { get => _schedulerStatusText; private set => SetProperty(ref _schedulerStatusText, value); }
    public string SchedulerBadgeText { get => _schedulerBadgeText; private set => SetProperty(ref _schedulerBadgeText, value); }
    public IBrush SchedulerBadgeBg => AutoRotateEnabled ? EmeraldSoft : SlateSoft;
    public IBrush SchedulerBadgeBorder => AutoRotateEnabled ? EmeraldBorder : SlateBorder;
    public IBrush SchedulerBadgeFg => AutoRotateEnabled ? EmeraldFg : SlateFg;

    public bool ShowUpgradeTimers
    {
        get => _showUpgradeTimers;
        private set
        {
            if (SetProperty(ref _showUpgradeTimers, value))
                OnPropertyChanged(nameof(ShowUpgradeStrategy));
        }
    }

    public bool ShowUpgradeStrategy => !_showUpgradeTimers;
    public string TotalActiveUpgradesText { get => _totalActiveUpgradesText; private set => SetProperty(ref _totalActiveUpgradesText, value); }
    public string HeroesUpgradingCountText { get => _heroesUpgradingCountText; private set => SetProperty(ref _heroesUpgradingCountText, value); }
    public string LabPetsUpgradingCountText { get => _labPetsUpgradingCountText; private set => SetProperty(ref _labPetsUpgradingCountText, value); }
    public string SoonestUpgradeTitle { get => _soonestUpgradeTitle; private set => SetProperty(ref _soonestUpgradeTitle, value); }
    public string SoonestUpgradeCountdown { get => _soonestUpgradeCountdown; private set => SetProperty(ref _soonestUpgradeCountdown, value); }
    public string UpgradeTimersTabLabel => $"Live Timers ({TotalActiveUpgradesText})";

    public bool LivePollingEnabled
    {
        get => _livePollingEnabled;
        private set
        {
            if (SetProperty(ref _livePollingEnabled, value))
            {
                OnPropertyChanged(nameof(LivePollingLabel));
                OnPropertyChanged(nameof(LivePulseDotBrush));
            }
        }
    }

    public string LivePollingLabel => LivePollingEnabled ? "LIVE 4s" : "PAUSED";
    public IBrush LivePulseDotBrush => LivePollingEnabled ? EmeraldFg : GoldFg;

    public bool IsLiveStreamActive
    {
        get => _isLiveStreamActive;
        private set
        {
            if (SetProperty(ref _isLiveStreamActive, value))
            {
                OnPropertyChanged(nameof(LiveStreamToggleText));
                OnPropertyChanged(nameof(LiveStreamBadgeText));
                OnPropertyChanged(nameof(LiveStreamBadgeBg));
                OnPropertyChanged(nameof(LiveStreamBadgeBorder));
                OnPropertyChanged(nameof(LiveStreamBadgeFg));
            }
        }
    }

    public string LiveStreamToggleText => IsLiveStreamActive ? "■ Stop Video" : "▶ Start Live Video";
    public string LiveStreamBadgeText => IsLiveStreamActive ? "STREAMING" : "STANDBY";
    public IBrush LiveStreamBadgeBg => IsLiveStreamActive ? EmeraldSoft : SlateSoft;
    public IBrush LiveStreamBadgeBorder => IsLiveStreamActive ? EmeraldBorder : SlateBorder;
    public IBrush LiveStreamBadgeFg => IsLiveStreamActive ? EmeraldFg : SlateFg;

    public string SelectedStreamSpeed
    {
        get => _selectedStreamSpeed;
        set => SetProperty(ref _selectedStreamSpeed, value);
    }

    public bool ShowTodayLoot
    {
        get => _showTodayLoot;
        private set
        {
            if (SetProperty(ref _showTodayLoot, value))
            {
                OnPropertyChanged(nameof(ShowAllTimeLoot));
                RefreshLootGaugesFromTelemetry();
            }
        }
    }

    public bool ShowAllTimeLoot => !_showTodayLoot;

    public bool ShowHistoryBattles => _historyMode == "battles";
    public bool ShowHistoryConsole => _historyMode == "console";
    public bool IsConsoleEmpty => FilteredConsoleLogs.Count == 0;
    public string ConsoleTabLabel => $"Live Console ({_allConsoleLogs.Count})";

    public bool FilterAllActive => _severityFilter == "all";
    public bool FilterIssuesActive => _severityFilter == "issues";
    public bool FilterThreeStarActive => _severityFilter == "3star";

    public string TotalAccountsText { get => _totalAccountsText; private set => SetProperty(ref _totalAccountsText, value); }
    public string OnlineAccountsChipText { get => _onlineAccountsChipText; private set => SetProperty(ref _onlineAccountsChipText, value); }
    public string ActiveBotsHintText { get => _activeBotsHintText; private set => SetProperty(ref _activeBotsHintText, value); }
    public string TodayRaidsBadgeText { get => _todayRaidsBadgeText; private set => SetProperty(ref _todayRaidsBadgeText, value); }
    public string LiveThreeStarRateText { get => _liveThreeStarRateText; private set => SetProperty(ref _liveThreeStarRateText, value); }
    public string LiveAvgDamageHint { get => _liveAvgDamageHint; private set => SetProperty(ref _liveAvgDamageHint, value); }
    public string OpenIssuesCountText { get => _openIssuesCountText; private set => SetProperty(ref _openIssuesCountText, value); }
    public string OpenIssuesHintText { get => _openIssuesHintText; private set => SetProperty(ref _openIssuesHintText, value); }
    public string HeaderSummaryBadgeText { get => _headerSummaryBadgeText; private set => SetProperty(ref _headerSummaryBadgeText, value); }
    public string WorkerRuntimeStatusLine { get => _workerRuntimeStatusLine; private set => SetProperty(ref _workerRuntimeStatusLine, value); }
    public bool HasDiagnosticIssues => DiagnosticIssues.Count > 0;

    private void InitializeLiveCenter(bool enableLivePolling)
    {
        RefreshLiveCommand = new RelayCommand(() => _ = RefreshLiveTelemetryAsync(queryLdPlayer: true));
        ToggleLivePollingCommand = new RelayCommand(ToggleLivePolling);
        ToggleLiveStreamCommand = new RelayCommand(ToggleLiveStream);
        SnapshotAllVmsCommand = new RelayCommand(() => _ = SnapshotAllRunningVmsAsync());
        StopAllWorkersCommand = new RelayCommand(() =>
        {
            _workerManager.StopAll();
            RefreshWorkerPhasesOnTiles();
            RecordEvent("info", "workers", "Stopped all live bot workers.");
        });
        SetLootScopeCommand = new RelayCommand(param =>
        {
            if (param is string scope)
                ShowTodayLoot = string.Equals(scope, "today", StringComparison.OrdinalIgnoreCase);
        });
        SetSeverityFilterCommand = new RelayCommand(param =>
        {
            if (param is string filter)
            {
                _severityFilter = filter.Trim().ToLowerInvariant();
                OnPropertyChanged(nameof(FilterAllActive));
                OnPropertyChanged(nameof(FilterIssuesActive));
                OnPropertyChanged(nameof(FilterThreeStarActive));
                ApplyHistoryFilter();
            }
        });
        ClearConsoleCommand = new RelayCommand(() =>
        {
            _workerManager.ClearLogs();
            _farmLogOffset = GetCurrentFarmLogLength();
            _allConsoleLogs.Clear();
            FilteredConsoleLogs.Clear();
            OnPropertyChanged(nameof(ConsoleTabLabel));
            OnPropertyChanged(nameof(IsConsoleEmpty));
        });
        OpenConsoleCommand = new RelayCommand(() =>
        {
            SetHistoryMode("console");
            ActivePage = AppPage.History;
        });
        SetUpgradesTabCommand = new RelayCommand(param =>
        {
            if (param is string tab)
                ShowUpgradeTimers = !string.Equals(tab, "strategy", StringComparison.OrdinalIgnoreCase);
        });
        ResetBreakersCommand = new RelayCommand(() =>
        {
            foreach (var tile in LiveAccounts)
                _scheduler.ResetBreaker(tile.FarmNumber);
            RecordEvent("info", "scheduler", "Reset circuit breakers for all accounts.");
            if (AutoRotateEnabled)
                _ = EvaluateAutonomousSchedulerAsync();
        });
        BackToOverviewCommand = new RelayCommand(() => ActivePage = AppPage.Dashboard);
        ToggleInfoDiagnosticsCommand = new RelayCommand(() => ShowInfoDiagnostics = !ShowInfoDiagnostics);
        UpdateMemoryReadout();

        _workerManager.LogLineReceived += OnWorkerLogLine;
        _workerManager.FarmPhaseChanged += OnWorkerPhaseChanged;

        // Populate immediate account tiles so first frame is never blank.
        var initialRoot = _dataService.WorkspaceRoot;
        var initialVenv = LiveTelemetryService.FindPythonVenv(initialRoot);
        WorkerRuntimeStatusLine = initialVenv is not null
            ? "Python .venv ready • live bot control enabled"
            : "Python .venv missing — telemetry read-only";

        if (enableLivePolling)
        {
            LivePollingEnabled = true;
            // Open directly on the Live Video wall & auto-start streaming so all online VMs show immediately.
            ActivePage = AppPage.Live;
            _livePollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            _livePollTimer.Tick += (_, _) => _ = RefreshLiveTelemetryAsync(queryLdPlayer: true);
            _livePollTimer.Start();
            _countdownTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _countdownTimer.Tick += (_, _) => TickAllUpgradeCountdowns();
            _countdownTimer.Start();
            _schedulerTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(12) };
            _schedulerTimer.Tick += (_, _) =>
            {
                UpdateMemoryReadout();
                if (AutoRotateEnabled)
                    _ = EvaluateAutonomousSchedulerAsync();
            };
            _schedulerTimer.Start();
            _ = RefreshLiveTelemetryAsync(queryLdPlayer: true);
            StartLiveVideoLoop();
        }
        else
        {
            LivePollingEnabled = false;
            // Fast offline CSV/JSON load with zero subprocesses in smoke tests.
            _ = RefreshLiveTelemetryAsync(queryLdPlayer: false);
        }
    }

    private void SetHistoryMode(string mode)
    {
        var normalized = mode.Trim().ToLowerInvariant() switch
        {
            "events" => "events",
            "console" => "console",
            _ => "battles"
        };
        _historyMode = normalized;
        _showHistoryEvents = normalized == "events";
        OnPropertyChanged(nameof(ShowHistoryBattles));
        OnPropertyChanged(nameof(ShowHistoryEvents));
        OnPropertyChanged(nameof(ShowHistoryConsole));
        OnPropertyChanged(nameof(IsHistoryEmpty));
        OnPropertyChanged(nameof(IsEventsEmpty));
        OnPropertyChanged(nameof(IsConsoleEmpty));
    }

    public async Task RefreshLiveTelemetryAsync(bool queryLdPlayer = true)
    {
        if (_disposed || _isRefreshingLive)
            return;

        _isRefreshingLive = true;
        try
        {
            var sig = ComputeProfilesSignature(_dataService.WorkspaceRoot);
            List<FarmCardViewModel> cards;
            if (Dispatcher.UIThread.CheckAccess())
            {
                if (!string.IsNullOrEmpty(_lastProfilesSignature) &&
                    !string.Equals(sig, _lastProfilesSignature, StringComparison.Ordinal) &&
                    !_disposed)
                {
                    LoadFarms();
                }
                _lastProfilesSignature = sig;
                cards = _disposed ? [] : Farms.ToList();
            }
            else
            {
                cards = await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_disposed)
                        return new List<FarmCardViewModel>();
                    if (!string.IsNullOrEmpty(_lastProfilesSignature) &&
                        !string.Equals(sig, _lastProfilesSignature, StringComparison.Ordinal))
                    {
                        LoadFarms();
                    }
                    _lastProfilesSignature = sig;
                    return Farms.ToList();
                });
            }
            if (_disposed)
                return;

            var snap = await LiveTelemetryService
                .CollectAsync(_dataService.WorkspaceRoot, cards, queryLdPlayer)
                .ConfigureAwait(false);

            if (_disposed)
                return;

            PostToUi(() => ApplyTelemetrySnapshot(snap));
        }
        catch
        {
            // Keep prior telemetry visible on transient IO errors.
        }
        finally
        {
            _isRefreshingLive = false;
        }
    }

    private void ApplyTelemetrySnapshot(FullLiveTelemetry snap)
    {
        if (_disposed)
            return;

        _latestTelemetry = snap;
        _liveTelemetryLoaded = true;

        _csvBattles.Clear();
        _csvBattles.AddRange(snap.AllBattles);

        // Keep existing LiveAccountTileViewModel instances alive so live Bitmap frames are never flashed away!
        var seen = new HashSet<int>();
        foreach (var acc in snap.Accounts)
        {
            seen.Add(acc.FarmNumber);
            var existingIdx = -1;
            LiveAccountTileViewModel? tile = null;
            for (var idx = 0; idx < LiveAccounts.Count; idx++)
            {
                if (LiveAccounts[idx].FarmNumber == acc.FarmNumber)
                {
                    existingIdx = idx;
                    tile = LiveAccounts[idx];
                    break;
                }
            }

            if (tile is null)
            {
                tile = CreateLiveTile(acc);
                LiveAccounts.Add(tile);
            }
            else if (!string.Equals(tile.AccountName, acc.AccountName, StringComparison.Ordinal) ||
                     !string.Equals(tile.Serial, acc.Serial, StringComparison.Ordinal) ||
                     tile.LdPlayerIndex != acc.LdPlayerIndex)
            {
                // AccountName/Serial/LdPlayerIndex are init-only; swap tile in place when a farm binds to a new profile (e.g. "LDPlayer 14" -> "Rocky").
                var oldTile = tile;
                var wasSelected = ReferenceEquals(oldTile, _selectedAccountTile);
                tile = CreateLiveTile(acc);
                LiveAccounts[existingIdx] = tile;
                if (wasSelected)
                    SelectedAccountTile = tile;
                oldTile.Dispose();
            }

            tile.InstanceDir = acc.InstanceDir;
            tile.VmRunning = acc.VmRunning;
            tile.VmPid = acc.VmPid;
            tile.TopHwnd = acc.TopHwnd;
            tile.BindHwnd = acc.BindHwnd;
            tile.TownHall = acc.TownHall;
            tile.PlayerTag = acc.PlayerTag;
            tile.ActiveUpgrades = acc.ActiveUpgradesCount;
            tile.TotalAttacks = acc.TotalAttacks;
            tile.AttacksToday = acc.AttacksToday;
            tile.ThreeStarLast20 = acc.ThreeStarLast20;
            tile.Last20Count = acc.Last20Count;
            tile.AvgDamageLast20 = acc.AvgDamageLast20;
            tile.GoldBefore = acc.GoldBefore;
            tile.ElixirBefore = acc.ElixirBefore;
            tile.DarkBefore = acc.DarkBefore;
            tile.Heroes = acc.Heroes;
            tile.RecentBattles = acc.RecentBattles;
            tile.TotalUpgradableCount = acc.UpgradableNames.Count;
            tile.UpgradableDate = acc.UpgradableDate;
            tile.HasConfigSnapshot = acc.HasConfigSnapshot;
            tile.UpgradeEnabled = acc.UpgradeEnabled;
            tile.HeroOnlyConfig = acc.HeroOnlyConfig;
            tile.SearchMinDark = acc.SearchMinDark;
            tile.Extras = acc.Extras;
            tile.BuildersBusyCount = acc.ActiveUpgrades.Count(static u =>
                !u.IsHelperCooldown && u.Category is "Hero" or "Building" or "Trap");
            tile.WorkerRunning = _workerManager.IsFarmWorkerRunning(acc.FarmNumber);
            tile.BotPhase = _workerManager.GetFarmPhase(acc.FarmNumber);
            tile.IssueCount = snap.Issues.Count(i => i.FarmNumber == acc.FarmNumber);

            if (acc.LatestBattle is { } lb)
            {
                var g = Math.Max(0, lb.GoldGained);
                var e = Math.Max(0, lb.ElixirGained);
                var d = Math.Max(0, lb.DarkGained);
                var lootText = (g == 0 && e == 0 && d == 0)
                    ? "no loot diff"
                    : d > 0 && g == 0 && e == 0
                        ? $"{FarmCardViewModel.FormatLootCompact(d)}D"
                        : $"{FarmCardViewModel.FormatLootCompact(g)}G / {FarmCardViewModel.FormatLootCompact(e)}E";
                tile.LastRaidSummary = string.Create(CultureInfo.InvariantCulture, $"{lb.Stars}★ {lb.Damage:0}% · {lootText}");
                tile.LastRaidTime = lb.Timestamp.LocalDateTime.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
            }
            else
            {
                tile.LastRaidSummary = "No raids recorded yet";
                tile.LastRaidTime = "—";
            }

            if (acc.Heroes.Count > 0)
            {
                tile.HeroesCompact = string.Join("   ",
                    acc.Heroes.Select(h => $"{LiveTelemetryService.ShortHeroLabel(h.Name)} {h.Level}{(h.TimerSeconds > 0 ? "↑" : "")}"));
            }
            else
            {
                tile.HeroesCompact = "No village.json hero export";
            }

            if (acc.UpgradableNames.Count > 0)
            {
                var upgradingHeroLabels = acc.ActiveUpgrades
                    .Where(static u => u.Category == "Hero")
                    .Select(static u => LiveTelemetryService.ShortHeroLabel(u.Name))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var heroesReady = acc.UpgradableNames
                    .Where(LiveTelemetryService.IsHeroName)
                    .Select(LiveTelemetryService.ShortHeroLabel)
                    .Where(label => !upgradingHeroLabels.Contains(label))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var heroesUpgradingCount = upgradingHeroLabels.Count;
                tile.FreeHeroesCount = heroesReady.Count;
                tile.UpgradableSummary = heroesReady.Count > 0
                    ? $"Free heroes: {string.Join(", ", heroesReady)}"
                    : heroesUpgradingCount > 0
                        ? $"All {heroesUpgradingCount} listed heroes busy"
                        : $"{acc.UpgradableNames.Count} upgradable ({acc.UpgradableDate})";
            }
            else
            {
                tile.FreeHeroesCount = 0;
                tile.UpgradableSummary = "No upgradable.json";
            }

            if (!acc.VmRunning)
            {
                if (tile.HasLiveFrame)
                    tile.SetPooledLiveFrame(null);
                tile.StreamMeta = "VM offline — click Launch VM";
            }
            else if (!tile.HasLiveFrame)
            {
                tile.StreamMeta = "VM online — click Start Live Video";
            }

            // Sync active upgrade countdown rows only when export timestamp or count changed (preserves zero-flicker ticking).
            var exportAge = acc.ExportUtc is { } eu
                ? (DateTimeOffset.UtcNow - eu).TotalHours switch
                {
                    < 1.0 => string.Create(CultureInfo.InvariantCulture, $"Synced {(DateTimeOffset.UtcNow - eu).TotalMinutes:0}m ago"),
                    var hrs => string.Create(CultureInfo.InvariantCulture, $"Synced {hrs:0.0}h ago")
                }
                : "No village.json";
            tile.ExportAgeLine = exportAge;

            var needsRebuild = tile.ActiveUpgradeRows.Count != acc.ActiveUpgrades.Count;
            if (!needsRebuild)
            {
                for (var i = 0; i < acc.ActiveUpgrades.Count; i++)
                {
                    if (tile.ActiveUpgradeRows[i].EndUtc != acc.ActiveUpgrades[i].EndUtc ||
                        tile.ActiveUpgradeRows[i].Name != acc.ActiveUpgrades[i].Name)
                    {
                        needsRebuild = true;
                        break;
                    }
                }
            }

            if (needsRebuild)
            {
                tile.ActiveUpgradeRows.Clear();
                foreach (var up in acc.ActiveUpgrades)
                {
                    var row = new ActiveUpgradeRowViewModel
                    {
                        AccountName = acc.AccountName,
                        Name = up.Name,
                        Category = up.Category,
                        CurrentLevel = up.CurrentLevel,
                        TargetLevel = up.TargetLevel,
                        IsHelperCooldown = up.IsHelperCooldown,
                        IsGoblinExtra = up.IsGoblinExtra,
                        ExportUtc = up.ExportUtc,
                        EndUtc = up.EndUtc,
                        InitialDurationSeconds = up.TimerSeconds
                    };
                    row.Tick(DateTimeOffset.UtcNow);
                    tile.ActiveUpgradeRows.Add(row);
                }
                tile.NotifyUpgradeRowsChanged();
            }

            RebuildRosterIfNeeded(tile, _dataService.WorkspaceRoot, acc.InstanceDir, acc.AccountName);
            RebuildHeroCardsIfNeeded(tile, acc);
            RefreshUpgradeOptimizerIfNeeded(tile, _dataService.WorkspaceRoot, acc.InstanceDir, acc.AccountName);
            var cfgPath = ProfileConfigEditor.ResolveConfigPath(_dataService.WorkspaceRoot, acc.InstanceDir, acc.AccountName);
            tile.LoadEditableConfig(_dataService.WorkspaceRoot, cfgPath);
            RebuildAccountRecentRaidsIfNeeded(tile, acc);
        }

        TickAllUpgradeCountdowns();
        TailFarmbotLogFile();

        for (var i = LiveAccounts.Count - 1; i >= 0; i--)
        {
            if (!seen.Contains(LiveAccounts[i].FarmNumber))
            {
                var removed = LiveAccounts[i];
                if (ReferenceEquals(removed, _selectedAccountTile))
                {
                    SelectedAccountTile = null;
                    if (ActivePage == AppPage.AccountDetail)
                        ActivePage = AppPage.Dashboard;
                }
                LiveAccounts.RemoveAt(i);
                removed.Dispose();
            }
        }
        UpdateSidebarAccountSelection();

        DiagnosticIssues.Clear();
        foreach (var issue in snap.Issues)
        {
            var captured = issue;
            DiagnosticIssues.Add(new DiagnosticIssueViewModel
            {
                Severity = captured.Severity,
                AccountName = captured.AccountName,
                FarmNumber = captured.FarmNumber,
                Title = captured.Title,
                Detail = captured.Detail,
                ActionHint = captured.ActionHint,
                InspectCommand = new RelayCommand(() =>
                {
                    if (captured.FarmNumber > 0)
                    {
                        var isRaidIssue =
                            (captured.Title.Contains("OCR", StringComparison.OrdinalIgnoreCase) &&
                             captured.Title.Contains("raid", StringComparison.OrdinalIgnoreCase)) ||
                            captured.Title.Contains("0★", StringComparison.OrdinalIgnoreCase);
                        if (!isRaidIssue)
                        {
                            var targetTile = LiveAccounts.FirstOrDefault(t => t.FarmNumber == captured.FarmNumber);
                            if (targetTile is not null)
                            {
                                SelectAccount(targetTile);
                                return;
                            }
                        }

                        _severityFilter = "issues";
                        OnPropertyChanged(nameof(FilterAllActive));
                        OnPropertyChanged(nameof(FilterIssuesActive));
                        OnPropertyChanged(nameof(FilterThreeStarActive));
                        HistorySearchText = captured.AccountName;
                        SetHistoryMode("battles");
                        ActivePage = AppPage.History;
                    }
                    else
                    {
                        ActivePage = AppPage.Live;
                    }
                })
            });
        }
        RefreshVisibleDiagnostics();

        var runningBots = _workerManager.RunningWorkerCount;
        TotalAccountsText = snap.TotalAccounts.ToString("N0", CultureInfo.InvariantCulture);
        OnlineAccountsChipText = string.Create(CultureInfo.InvariantCulture, $"{snap.OnlineVms} ONLINE");
        ActiveBotsHintText = runningBots == 1 ? "1 active worker" : string.Create(CultureInfo.InvariantCulture, $"{runningBots} active workers");
        TodayRaidsBadgeText = string.Create(CultureInfo.InvariantCulture, $"{snap.TotalAttacksToday} today");
        LiveThreeStarRateText = snap.TotalLast20Sample > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{Math.Round(100.0 * snap.TotalThreeStarLast20 / snap.TotalLast20Sample):0}%")
            : "—";
        LiveAvgDamageHint = snap.TotalLast20Sample > 0
            ? string.Create(CultureInfo.InvariantCulture, $"Avg damage: {snap.OverallAvgDamageLast20:0}% ({snap.TotalThreeStarLast20}/{snap.TotalLast20Sample} 3★)")
            : "Avg damage: —";

        var issueCount = snap.Issues.Count(i => i.Severity is "ERROR" or "WARN");
        OpenIssuesCountText = issueCount.ToString("N0", CultureInfo.InvariantCulture);
        DiagnosticsBadgeText = issueCount == 1 ? "1 issue" : string.Create(CultureInfo.InvariantCulture, $"{issueCount} issues");
        OpenIssuesHintText = issueCount > 0
            ? snap.Issues.First(i => i.Severity is "ERROR" or "WARN").AccountName + " needs review"
            : snap.Issues.Count > 0 ? string.Create(CultureInfo.InvariantCulture, $"{snap.Issues.Count} info note(s)") : "All systems healthy";

        HeaderSummaryBadgeText = string.Create(CultureInfo.InvariantCulture, $"{snap.TotalAccounts} accounts · {snap.OnlineVms} online · {snap.TotalAttacksAllTime:N0} raids");
        SidebarFooterSummary = string.Create(CultureInfo.InvariantCulture, $"{snap.TotalAccounts} acc · {snap.OnlineVms} live · {snap.TotalAttacksAllTime:N0} raids");
        var onnxSuffix = string.IsNullOrWhiteSpace(snap.OnnxStatusText) ? string.Empty : $" • {snap.OnnxStatusText}";
        WorkerRuntimeStatusLine = snap.PythonVenvPath is not null
            ? $"Python .venv ready • ADB: {(snap.AdbPath is not null ? "OK" : "missing")}{onnxSuffix}"
            : $"Python .venv missing — read-only mode{onnxSuffix}";

        Volatile.Write(ref _runningTileSnapshot, LiveAccounts.Where(static t => t.VmRunning).ToArray());
        UpdateDashboardExtrasSummary();
        SyncIntelligenceFarms(reloadSelected: ActivePage == AppPage.Intelligence);

        if (_csvBattles.Count != _lastBattleCount)
        {
            _lastBattleCount = _csvBattles.Count;
            ApplyLiveBattleAggregation();
            RefreshLootGaugesFromTelemetry();
            ApplyHistoryFilter();
        }
    }

    private static string ComputeProfilesSignature(string? workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
            return string.Empty;

        var profilesDir = Path.Combine(workspaceRoot, "profiles");
        if (!Directory.Exists(profilesDir))
            return "missing";

        try
        {
            var parts = Directory.EnumerateFiles(profilesDir, "*.toml", SearchOption.TopDirectoryOnly)
                .Select(static p =>
                {
                    var fi = new FileInfo(p);
                    return string.Create(CultureInfo.InvariantCulture, $"{fi.Name}:{fi.Length}:{fi.LastWriteTimeUtc.Ticks}");
                })
                .OrderBy(static s => s, StringComparer.OrdinalIgnoreCase);
            return string.Join('|', parts);
        }
        catch
        {
            return string.Empty;
        }
    }

    private LiveAccountTileViewModel CreateLiveTile(AccountLiveSnapshot acc)
    {
        var farmNum = acc.FarmNumber;
        var ldIdx = acc.LdPlayerIndex;
        var name = acc.AccountName;
        var serial = acc.Serial;

        LiveAccountTileViewModel? tile = null;
        tile = new LiveAccountTileViewModel
        {
            FarmNumber = farmNum,
            LdPlayerIndex = ldIdx,
            AccountName = name,
            Serial = serial,
            SelectCommand = new RelayCommand(() => SelectAccount(tile!)),
            BackToOverviewCommand = BackToOverviewCommand,
            LaunchVmCommand = new RelayCommand(() => _ = LaunchVmForTileAsync(ldIdx, name)),
            QuitVmCommand = new RelayCommand(() => _ = QuitVmForTileAsync(ldIdx, name)),
            StartBotCommand = new RelayCommand(
                () => StartBotForTile(farmNum, name, maxAttacks: null),
                () => !_workerManager.IsFarmWorkerRunning(farmNum)),
            RunOneAttackCommand = new RelayCommand(
                () => StartBotForTile(farmNum, name, maxAttacks: 1),
                () => !_workerManager.IsFarmWorkerRunning(farmNum)),
            StopBotCommand = new RelayCommand(
                () =>
                {
                    _workerManager.StopFarmBot(farmNum, name);
                    RefreshWorkerPhasesOnTiles();
                },
                () => _workerManager.IsFarmWorkerRunning(farmNum)),
            SnapshotCommand = new RelayCommand(() => _ = CaptureSingleFrameAsync(farmNum, serial)),
            ViewLogsCommand = new RelayCommand(() =>
            {
                HistorySearchText = name;
                SetHistoryMode(_allConsoleLogs.Any(l => string.Equals(l.Account, name, StringComparison.OrdinalIgnoreCase))
                    ? "console"
                    : "battles");
                ActivePage = AppPage.History;
            }),
            OpenFolderCommand = new RelayCommand(() => OpenInstanceFolder(farmNum, name))
        };
        return tile;
    }

    private static void RebuildHeroCardsIfNeeded(LiveAccountTileViewModel tile, AccountLiveSnapshot acc)
    {
        var nowUtc = DateTimeOffset.UtcNow;
        var heroDefs = AllHeroRoster.ToList();
        if (FindHeroInfo(acc.Heroes, "Duke", "Dragon Duke") is not null)
            heroDefs.Add((28000007, "Duke", "Dragon Duke"));

        var equipmentEntries = tile.EquipmentTiles
            .Select(static e => new RosterEntry(
                e.DataId, e.Name, e.Category, e.SpriteCategory, e.Level, e.MaxLevel,
                0, e.IsGoblinExtra, e.IsEpic, e.Monogram, e.SubGroup))
            .ToList();

        var needsRebuild = tile.HeroCards.Count != heroDefs.Count;
        if (!needsRebuild)
        {
            for (var i = 0; i < heroDefs.Count; i++)
            {
                var (dataId, shortName, fullName) = heroDefs[i];
                var existing = tile.HeroCards[i];
                var src = FindHeroInfo(acc.Heroes, shortName, fullName);
                var linked = FindMatchingHeroUpgrade(tile, shortName, fullName);
                var expectedPresent = src is not null;
                var expectedLevel = src?.Level ?? 0;
                var expectedMax = CharacterRosterService.GetHeroMaxLevelForTownHall(acc.TownHall, dataId);
                var expectedGear = CharacterRosterService.GetTopEquipmentForHero(dataId, equipmentEntries, limit: 2);
                var expectedLocked = src is null && acc.TownHall > 0 && acc.TownHall < 13 && shortName == "RC";
                var expectedUpgrading = (src?.TimerSeconds ?? 0) > 0 || (linked is not null && !linked.IsDone);
                var gearChanged = existing.TopGear.Count != expectedGear.Count;
                if (!gearChanged)
                {
                    for (var g = 0; g < expectedGear.Count; g++)
                    {
                        if (existing.TopGear[g].DataId != expectedGear[g].DataId ||
                            existing.TopGear[g].Level != expectedGear[g].Level)
                        {
                            gearChanged = true;
                            break;
                        }
                    }
                }
                if (existing.DataId != dataId ||
                    existing.IsPresent != expectedPresent ||
                    existing.Level != expectedLevel ||
                    existing.MaxLevelForTh != expectedMax ||
                    gearChanged ||
                    existing.IsLocked != expectedLocked ||
                    existing.IsUpgrading != expectedUpgrading ||
                    !ReferenceEquals(existing.LinkedUpgrade, linked))
                {
                    needsRebuild = true;
                    break;
                }
            }
        }

        if (!needsRebuild)
            return;

        tile.HeroCards.Clear();
        var fallbackExportUtc = acc.ExportUtc ?? nowUtc;
        foreach (var (dataId, shortName, fullName) in heroDefs)
        {
            var src = FindHeroInfo(acc.Heroes, shortName, fullName);
            var linked = FindMatchingHeroUpgrade(tile, shortName, fullName);
            var isPresent = src is not null;
            var isLocked = !isPresent && acc.TownHall > 0 && acc.TownHall < 13 && shortName == "RC";
            var timerSec = src?.TimerSeconds ?? 0;
            var isUpgrading = timerSec > 0 || linked is not null;
            var topGear = CharacterRosterService.GetTopEquipmentForHero(dataId, equipmentEntries, limit: 2)
                .Select(static eq => new HeroGearChipViewModel
                {
                    DataId = eq.DataId,
                    Name = eq.Name,
                    Level = eq.Level,
                    MaxLevel = eq.MaxLevel,
                    IsEpic = eq.IsEpicEquipment,
                    Monogram = eq.Monogram,
                    PortraitImage = CharacterRosterService.TryGetPortraitBitmap("equipment", eq.DataId)
                })
                .ToList();

            var card = new HeroCardViewModel
            {
                DataId = dataId,
                ShortName = shortName,
                FullName = fullName,
                Level = src?.Level ?? 0,
                MaxLevelForTh = CharacterRosterService.GetHeroMaxLevelForTownHall(acc.TownHall, dataId),
                IsPresent = isPresent,
                IsLocked = isLocked,
                IsUpgrading = isUpgrading,
                PortraitImage = CharacterRosterService.TryGetPortraitBitmap("heroes", dataId),
                Monogram = CharacterRosterService.BuildMonogram(fullName),
                TopGear = topGear,
                LinkedUpgrade = linked,
                FallbackExportUtc = timerSec > 0 ? fallbackExportUtc : null,
                FallbackEndUtc = timerSec > 0 ? fallbackExportUtc.AddSeconds(timerSec) : null,
                FallbackDurationSeconds = timerSec
            };
            card.SyncTick(nowUtc);
            tile.HeroCards.Add(card);
        }
        tile.NotifyRosterChanged();
    }

    private static void RefreshUpgradeOptimizerIfNeeded(
        LiveAccountTileViewModel tile,
        string? workspaceRoot,
        string? instanceDir,
        string accountName)
    {
        var upSig = CharacterRosterService.BuildUpgradableCacheSignature(workspaceRoot, instanceDir, accountName);
        var vilSig = CharacterRosterService.BuildCacheSignature(workspaceRoot, instanceDir, accountName);
        var sig = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{upSig}|{vilSig}|{tile.GoldBefore}|{tile.GoldCap}|{tile.ElixirBefore}|{tile.ElixirCap}|{tile.DarkBefore}|{tile.ActiveUpgradeRows.Count}");

        if (string.Equals(tile.OptimizerCacheSignature, sig, StringComparison.Ordinal))
            return;

        tile.OptimizerCacheSignature = sig;
        var roster = CharacterRosterService.LoadFromInstance(workspaceRoot, instanceDir, accountName);
        var candidates = UpgradeOptimizer.LoadCandidatesFromFiles(
            workspaceRoot, instanceDir, accountName, roster, tile.ActiveUpgradeRows);
        var result = UpgradeOptimizer.Compute(
            candidates,
            tile.GoldBefore,
            tile.GoldCap,
            tile.ElixirBefore,
            tile.ElixirCap,
            tile.DarkBefore,
            limit: 5);

        tile.TopUpgrades.Clear();
        foreach (var item in result.Items)
            tile.TopUpgrades.Add(item);

        tile.ShowWallDumpBadge = result.ShowWallDumpBadge;
        tile.WallDumpBadgeText = result.WallDumpBadgeText;
        tile.OptimizerSummaryText = result.SummaryText;
        tile.NotifyUpgradeOptimizerChanged();
    }

    private static void RebuildRosterIfNeeded(
        LiveAccountTileViewModel tile,
        string? workspaceRoot,
        string? instanceDir,
        string accountName)
    {
        var fileSig = CharacterRosterService.BuildCacheSignature(workspaceRoot, instanceDir, accountName);
        var fullSig = string.Concat(fileSig, "|", tile.ActiveUpgradeRows.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (string.Equals(tile.RosterCacheSignature, fullSig, StringComparison.Ordinal))
            return;

        tile.RosterCacheSignature = fullSig;
        var roster = CharacterRosterService.LoadFromInstance(workspaceRoot, instanceDir, accountName);
        var nowUtc = DateTimeOffset.UtcNow;
        var fallbackExportUtc = roster.ExportUtc ?? nowUtc;

        tile.BuilderHallLevel = roster.BuilderHall;
        PopulateRosterCollection(tile.HomeTroopTiles, roster.HomeTroops, tile.ActiveUpgradeRows, fallbackExportUtc, nowUtc);
        PopulateRosterCollection(tile.SpellTiles, roster.Spells, tile.ActiveUpgradeRows, fallbackExportUtc, nowUtc);
        PopulateRosterCollection(tile.SiegeTiles, roster.SiegeMachines, tile.ActiveUpgradeRows, fallbackExportUtc, nowUtc);
        PopulateRosterCollection(tile.PetTiles, roster.Pets, tile.ActiveUpgradeRows, fallbackExportUtc, nowUtc);
        PopulateRosterCollection(tile.EquipmentTiles, roster.Equipment, tile.ActiveUpgradeRows, fallbackExportUtc, nowUtc);
        PopulateRosterCollection(tile.BuilderHeroTiles, roster.BuilderHeroes, tile.ActiveUpgradeRows, fallbackExportUtc, nowUtc);
        PopulateRosterCollection(tile.BuilderTroopTiles, roster.BuilderTroops, tile.ActiveUpgradeRows, fallbackExportUtc, nowUtc);
        tile.NotifyRosterChanged();
    }

    private static void PopulateRosterCollection(
        ObservableCollection<RosterTileViewModel> target,
        IReadOnlyList<RosterEntry> entries,
        ObservableCollection<ActiveUpgradeRowViewModel> activeRows,
        DateTimeOffset fallbackExportUtc,
        DateTimeOffset nowUtc)
    {
        target.Clear();
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var linked = CharacterRosterService.MatchActiveUpgrade(entry, activeRows);
            var isUpgrading = entry.TimerSeconds > 0 || linked is not null;
            var vm = new RosterTileViewModel
            {
                DataId = entry.DataId,
                Name = entry.Name,
                ShortName = CharacterRosterService.CompactDisplayName(entry.Name),
                Category = entry.Category,
                SpriteCategory = entry.SpriteCategory,
                Level = entry.Level,
                MaxLevel = entry.MaxLevel,
                IsEpic = entry.IsEpicEquipment,
                IsUpgrading = isUpgrading,
                IsGoblinExtra = entry.IsGoblinExtra,
                Monogram = entry.Monogram,
                SubGroup = entry.SubGroup,
                PortraitImage = CharacterRosterService.TryGetPortraitBitmap(entry.SpriteCategory, entry.DataId),
                LinkedUpgrade = linked,
                FallbackExportUtc = entry.TimerSeconds > 0 ? fallbackExportUtc : null,
                FallbackEndUtc = entry.TimerSeconds > 0 ? fallbackExportUtc.AddSeconds(entry.TimerSeconds) : null,
                FallbackDurationSeconds = entry.TimerSeconds
            };
            vm.SyncTick(nowUtc);
            target.Add(vm);
        }
    }

    private static HeroStatusInfo? FindHeroInfo(IReadOnlyList<HeroStatusInfo> heroes, string shortName, string fullName)
    {
        for (var i = 0; i < heroes.Count; i++)
        {
            var h = heroes[i];
            if (string.Equals(h.Name, shortName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(h.Name, fullName, StringComparison.OrdinalIgnoreCase))
            {
                return h;
            }
        }
        return null;
    }

    private static ActiveUpgradeRowViewModel? FindMatchingHeroUpgrade(
        LiveAccountTileViewModel tile,
        string shortName,
        string fullName)
    {
        for (var i = 0; i < tile.ActiveUpgradeRows.Count; i++)
        {
            var row = tile.ActiveUpgradeRows[i];
            if (row.Category == "Hero" && !row.IsHelperCooldown &&
                (string.Equals(row.Name, fullName, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(row.Name, shortName, StringComparison.OrdinalIgnoreCase)))
            {
                return row;
            }
        }
        return null;
    }

    private static void RebuildAccountRecentRaidsIfNeeded(LiveAccountTileViewModel tile, AccountLiveSnapshot acc)
    {
        var latestTs = acc.RecentBattles.Count > 0 ? acc.RecentBattles[0].Timestamp : (DateTimeOffset?)null;
        if (tile.LastSyncedBattleCount == acc.TotalAttacks && tile.LastSyncedBattleTimestamp == latestTs)
            return;

        tile.LastSyncedBattleCount = acc.TotalAttacks;
        tile.LastSyncedBattleTimestamp = latestTs;

        tile.RecentRaidRows.Clear();
        var rowLimit = Math.Min(8, acc.RecentBattles.Count);
        for (var i = 0; i < rowLimit; i++)
        {
            var b = acc.RecentBattles[i];
            var note = b.HasNegativeAnomaly
                ? "⚠ Negative OCR loot read"
                : b.Stars >= 3 ? "Clean 3★" : b.Stars == 0 ? "0★ raid" : "Recorded";

            tile.RecentRaidRows.Add(new BattleRowViewModel
            {
                TimeDisplay = b.Timestamp.LocalDateTime.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture),
                Farm = b.SourceLabel,
                Account = b.Account,
                Gold = b.GoldGained,
                Elixir = b.ElixirGained,
                Dark = b.DarkGained,
                StarsDisplay = string.Create(CultureInfo.InvariantCulture, $"{b.Stars}★"),
                DamageDisplay = string.Create(CultureInfo.InvariantCulture, $"{b.Damage:0}%"),
                DurationDisplay = b.Searches.ToString(CultureInfo.InvariantCulture),
                Result = note,
                Notes = b.HasNegativeAnomaly ? "anomaly" : string.Empty,
                HasAnomaly = b.HasNegativeAnomaly,
                StarsValue = b.Stars
            });
        }

        tile.RecentRaidBars.Clear();
        var barCount = acc.RecentBattles.Count;
        var threeStars = 0;
        var dmgSum = 0.0;
        for (var i = barCount - 1; i >= 0; i--)
        {
            var b = acc.RecentBattles[i];
            var clampedDmg = Math.Clamp(b.Damage, 0.0, 100.0);
            if (b.Stars >= 3) threeStars++;
            dmgSum += clampedDmg;
            var h = Math.Max(4.0, (clampedDmg / 100.0) * 86.0);
            tile.RecentRaidBars.Add(new RaidBarViewModel
            {
                Stars = b.Stars,
                Damage = clampedDmg,
                BarHeight = h,
                TooltipText = string.Create(CultureInfo.InvariantCulture, $"{b.Stars}★ {clampedDmg:0}% · {b.Timestamp.LocalDateTime:MM-dd HH:mm} ({FarmCardViewModel.FormatLootCompact(Math.Max(0, b.GoldGained))}G / {FarmCardViewModel.FormatLootCompact(Math.Max(0, b.DarkGained))}D)")
            });
        }

        tile.RecentRaidsCaption = barCount > 0
            ? string.Create(CultureInfo.InvariantCulture, $"Last {barCount} raids · {threeStars} 3★ · avg {dmgSum / barCount:0}%")
            : "No raids recorded";
        tile.NotifyRecentRaidsChanged();
    }

    private void ApplyLiveBattleAggregation()
    {
        _allBattles.Clear();
        foreach (var b in _csvBattles)
        {
            var note = b.HasNegativeAnomaly
                ? "⚠ Negative OCR loot read (popup/chest likely hid bar)"
                : b.Stars >= 3 ? "Clean 3★ clear" : b.Stars == 0 ? "0★ — inspect deploy/early exit" : "Recorded";

            _allBattles.Add(new BattleRowViewModel
            {
                TimeDisplay = b.Timestamp.LocalDateTime.ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                Farm = b.SourceLabel,
                Account = b.Account,
                Gold = b.GoldGained,
                Elixir = b.ElixirGained,
                Dark = b.DarkGained,
                StarsDisplay = string.Create(CultureInfo.InvariantCulture, $"{b.Stars}★"),
                DamageDisplay = string.Create(CultureInfo.InvariantCulture, $"{b.Damage:0}%"),
                DurationDisplay = b.Searches.ToString(CultureInfo.InvariantCulture),
                Result = note,
                Notes = b.HasNegativeAnomaly ? "anomaly negative ocr" : string.Empty,
                HasAnomaly = b.HasNegativeAnomaly,
                StarsValue = b.Stars
            });
        }

        TotalBattlesText = _allBattles.Count.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
        HistoryTotalBattles = _allBattles.Count.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
        HistoryPageSubtitle = $"{_allBattles.Count.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} raids across attacks.csv and history.db, plus live worker output.";

        RecentRaidBars.Clear();
        var recent = _csvBattles.Take(16).Reverse().ToList();
        foreach (var b in recent)
        {
            var clampedDmg = Math.Clamp(b.Damage, 0.0, 100.0);
            var h = Math.Max(4.0, (clampedDmg / 100.0) * 52.0);
            RecentRaidBars.Add(new RaidBarViewModel
            {
                Stars = b.Stars,
                Damage = clampedDmg,
                BarHeight = h,
                TooltipText = string.Create(CultureInfo.InvariantCulture, $"{b.Account} · {b.Stars}★ {clampedDmg:0}% · {b.Timestamp.LocalDateTime:MM-dd HH:mm} ({FarmCardViewModel.FormatLootCompact(Math.Max(0, b.GoldGained))}G / {FarmCardViewModel.FormatLootCompact(Math.Max(0, b.ElixirGained))}E)")
            });
        }
        RecentRaidsCaption = recent.Count > 0
            ? string.Create(CultureInfo.InvariantCulture, $"Last {recent.Count} raids · {recent.Count(static r => r.Stars >= 3)} 3★ · avg {recent.Average(static r => r.Damage):0}%")
            : "No raids yet";

        OnPropertyChanged(nameof(BattlesTabLabel));
        OnPropertyChanged(nameof(EventsTabLabel));
    }

    private void RefreshLootGaugesFromTelemetry()
    {
        if (_latestTelemetry is null)
            return;

        var snap = _latestTelemetry;
        long g, e, d;
        double gTarget, eTarget, dTarget;
        int raidCount;

        if (_showTodayLoot)
        {
            g = snap.TodayGold;
            e = snap.TodayElixir;
            d = snap.TodayDark;
            gTarget = 12_000_000.0;
            eTarget = 12_000_000.0;
            dTarget = 180_000.0;
            raidCount = snap.TotalAttacksToday;
            LootSourceCaption = $"Today across {snap.TotalAccounts} accounts ({raidCount} raids)";
        }
        else
        {
            g = snap.AllTimeGold;
            e = snap.AllTimeElixir;
            d = snap.AllTimeDark;
            gTarget = Math.Max(100_000_000.0, g * 1.25);
            eTarget = Math.Max(100_000_000.0, e * 1.25);
            dTarget = Math.Max(1_000_000.0, d * 1.25);
            raidCount = snap.TotalAttacksAllTime;
            LootSourceCaption = $"All time across {snap.TotalAccounts} accounts ({raidCount} raids)";
        }

        _sessionGold = g;
        _sessionElixir = e;
        _sessionDark = d;
        _goldFraction = g > 0 ? Math.Clamp(g / gTarget, 0.05, 1.0) : 0.0;
        _elixirFraction = e > 0 ? Math.Clamp(e / eTarget, 0.05, 1.0) : 0.0;
        _darkFraction = d > 0 ? Math.Clamp(d / dTarget, 0.05, 1.0) : 0.0;

        HistoryTotalGold = FarmCardViewModel.FormatLootCompact(snap.AllTimeGold);
        HistoryTotalElixir = FarmCardViewModel.FormatLootCompact(snap.AllTimeElixir);
        HistoryTotalDark = FarmCardViewModel.FormatLootCompact(snap.AllTimeDark);
        TotalStarsHint = $"{snap.Accounts.Sum(static a => a.TotalStars).ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} total stars";
        AvgDarkText = snap.TotalAttacksAllTime > 0
            ? FarmCardViewModel.FormatLootCompact(snap.AllTimeDark / Math.Max(1, snap.TotalAttacksAllTime))
            : "0";

        if (snap.AllBattles.Count > 0)
        {
            var latest = snap.AllBattles[0];
            LastAttackLabel = latest.HasNegativeAnomaly ? "LAST RAID ⚠" : "LAST RAID";
            LastAttackSummary = string.Create(CultureInfo.InvariantCulture, $"{latest.Account} • {latest.Stars}★ {latest.Damage:0}% • {latest.Timestamp.LocalDateTime:MM-dd HH:mm}");
            LastAttackLoot = $"{FarmCardViewModel.FormatLootCompact(Math.Max(0, latest.GoldGained))}G / {FarmCardViewModel.FormatLootCompact(Math.Max(0, latest.ElixirGained))}E";
        }

        OnPropertyChanged(nameof(GoldGaugeText));
        OnPropertyChanged(nameof(ElixirGaugeText));
        OnPropertyChanged(nameof(DarkGaugeText));
        OnPropertyChanged(nameof(GoldGaugeSubtitle));
        OnPropertyChanged(nameof(ElixirGaugeSubtitle));
        OnPropertyChanged(nameof(DarkGaugeSubtitle));
        OnPropertyChanged(nameof(GoldGaugeFraction));
        OnPropertyChanged(nameof(ElixirGaugeFraction));
        OnPropertyChanged(nameof(DarkGaugeFraction));
    }

    private bool MatchesBattleFilters(BattleRowViewModel row, string query)
    {
        if (!string.IsNullOrEmpty(query) && !row.SearchBlob.Contains(query, StringComparison.Ordinal))
            return false;
        return _severityFilter switch
        {
            "issues" => row.HasAnomaly || row.StarsValue == 0,
            "3star" => row.StarsValue >= 3,
            _ => true
        };
    }

    private bool MatchesEventFilters(EventRowViewModel ev, string query)
    {
        if (!string.IsNullOrEmpty(query) && !ev.SearchBlob.Contains(query, StringComparison.Ordinal))
            return false;
        return _severityFilter switch
        {
            "issues" => ev.Kind.Contains("err", StringComparison.OrdinalIgnoreCase) ||
                        ev.Kind.Contains("warn", StringComparison.OrdinalIgnoreCase) ||
                        ev.Kind.Contains("restart", StringComparison.OrdinalIgnoreCase),
            _ => true
        };
    }

    private void FilterConsoleLogsCore(string query)
    {
        FilteredConsoleLogs.Clear();
        for (var i = _allConsoleLogs.Count - 1; i >= 0; i--)
        {
            var row = _allConsoleLogs[i];
            if (!string.IsNullOrEmpty(query) && !row.SearchBlob.Contains(query, StringComparison.Ordinal))
                continue;
            if (_severityFilter == "issues" && row.Level is not ("ERROR" or "WARN"))
                continue;
            if (_severityFilter == "3star" && !row.Message.Contains("3 star", StringComparison.OrdinalIgnoreCase))
                continue;
            FilteredConsoleLogs.Add(row);
        }
    }

    private void ToggleLivePolling()
    {
        if (_livePollTimer is null)
            return;
        if (LivePollingEnabled)
        {
            _livePollTimer.Stop();
            LivePollingEnabled = false;
            HeaderStatusText = "Live auto-refresh paused";
        }
        else
        {
            _livePollTimer.Start();
            LivePollingEnabled = true;
            HeaderStatusText = "Live auto-refresh active";
            _ = RefreshLiveTelemetryAsync(queryLdPlayer: true);
        }
    }

    private void ToggleLiveStream()
    {
        if (IsLiveStreamActive)
        {
            StopLiveVideoLoop();
            HeaderStatusText = "Live video wall paused";
        }
        else
        {
            StartLiveVideoLoop();
            HeaderStatusText = "Streaming live frames from online VMs";
        }
    }

    private void StartLiveVideoLoop()
    {
        StopLiveVideoLoop();
        var cts = new CancellationTokenSource();
        _liveStreamCts = cts;
        IsLiveStreamActive = true;

        _ = Task.Run(async () =>
        {
            var token = cts.Token;
            var connected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var failCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var fpsWindow = new Dictionary<int, (long StartTicks, int Frames, double Fps)>();
            var uiPending = 0;

            while (!token.IsCancellationRequested && !_disposed)
            {
                if (ActivePage is not (AppPage.Live or AppPage.Dashboard))
                {
                    try { await Task.Delay(500, token).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                    continue;
                }

                var runningTiles = Volatile.Read(ref _runningTileSnapshot);
                if (runningTiles.Length == 0)
                {
                    try { await Task.Delay(600, token).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                    continue;
                }

                var frameStartTicks = Stopwatch.GetTimestamp();
                var targetIntervalMs = ActivePage == AppPage.Dashboard
                    ? 100.0
                    : SelectedStreamSpeed switch
                    {
                        "60 FPS" => 16.0,
                        "30 FPS" => 33.0,
                        "15 FPS" => 66.0,
                        _ => 200.0
                    };

                var usedNativeAny = false;
                foreach (var tile in runningTiles)
                {
                    if (token.IsCancellationRequested || _disposed)
                        break;

                    // Primary path: direct Windows PrintWindow(PW_RENDERFULLCONTENT) -> ping-pong WriteableBitmap (~70 FPS, zero ADB, works occluded!).
                    var hwnd = tile.BindHwnd != 0 ? tile.BindHwnd : tile.TopHwnd;
                    if (OperatingSystem.IsWindows() && hwnd != 0)
                    {
                        NativeWindowCapture cap;
                        lock (_nativeCaptures)
                        {
                            if (!_nativeCaptures.TryGetValue(tile.FarmNumber, out cap!))
                            {
                                cap = new NativeWindowCapture();
                                _nativeCaptures[tile.FarmNumber] = cap;
                            }
                        }

                        var sw = Stopwatch.StartNew();
                        if (cap.CaptureIntoNextFrame(hwnd, out var wb, out _, out _) && wb is not null)
                        {
                            sw.Stop();
                            usedNativeAny = true;

                            var nowTicks = Stopwatch.GetTimestamp();
                            if (!fpsWindow.TryGetValue(tile.FarmNumber, out var win))
                                win = (nowTicks, 0, 0.0);
                            win.Frames++;
                            var elapsedSec = Stopwatch.GetElapsedTime(win.StartTicks, nowTicks).TotalSeconds;
                            if (elapsedSec >= 0.5)
                            {
                                win.Fps = win.Frames / elapsedSec;
                                win.StartTicks = nowTicks;
                                win.Frames = 0;
                            }
                            fpsWindow[tile.FarmNumber] = win;

                            var shownFps = win.Fps > 0 ? win.Fps : Math.Min(60.0, 1000.0 / Math.Max(1.0, sw.Elapsed.TotalMilliseconds));
                            var capMs = sw.Elapsed.TotalMilliseconds;
                            var capturedTile = tile;
                            var capturedWb = wb;

                            if (Interlocked.CompareExchange(ref uiPending, 1, 0) == 0)
                            {
                                Dispatcher.UIThread.Post(() =>
                                {
                                    try
                                    {
                                        if (!_disposed)
                                        {
                                            capturedTile.SetPooledLiveFrame(capturedWb);
                                            capturedTile.StreamMeta = string.Create(CultureInfo.InvariantCulture, $"LIVE {shownFps:0} FPS • {capMs:0.0}ms");
                                        }
                                    }
                                    finally
                                    {
                                        Interlocked.Exchange(ref uiPending, 0);
                                    }
                                }, DispatcherPriority.Render);
                            }
                            continue;
                        }
                    }

                    // Fallback path: ADB screencap PNG only when native HWND isn't available yet.
                    var adbPath = _latestTelemetry?.AdbPath ?? LiveTelemetryService.FindBestAdbPath(_latestTelemetry?.ConsolePath);
                    try
                    {
                        if (!connected.Contains(tile.Serial))
                        {
                            var okConn = await LiveTelemetryService.EnsureAdbConnectedAsync(adbPath, tile.Serial, token).ConfigureAwait(false);
                            if (okConn)
                                connected.Add(tile.Serial);
                        }

                        var sw = Stopwatch.StartNew();
                        var png = await LiveTelemetryService.CaptureFramePngAsync(adbPath, tile.Serial, token).ConfigureAwait(false);
                        sw.Stop();
                        if (png is null || token.IsCancellationRequested)
                        {
                            failCounts[tile.Serial] = failCounts.GetValueOrDefault(tile.Serial) + 1;
                            if (failCounts[tile.Serial] >= 2)
                                connected.Remove(tile.Serial);
                            continue;
                        }

                        failCounts[tile.Serial] = 0;
                        var bmp = LiveTelemetryService.DecodeBitmap(png);
                        if (bmp is null)
                            continue;

                        var fps = sw.ElapsedMilliseconds > 0 ? Math.Min(30.0, 1000.0 / sw.ElapsedMilliseconds) : 0.0;
                        PostToUi(() =>
                        {
                            if (_disposed) { bmp.Dispose(); return; }
                            tile.LiveFrame = bmp;
                            tile.StreamMeta = string.Create(CultureInfo.InvariantCulture, $"ADB {fps:0.0} FPS • {sw.ElapsedMilliseconds}ms");
                        });
                    }
                    catch (OperationCanceledException) { break; }
                    catch { }
                }

                var spentMs = Stopwatch.GetElapsedTime(frameStartTicks).TotalMilliseconds;
                var waitMs = usedNativeAny
                    ? (int)Math.Max(1, Math.Round(targetIntervalMs - spentMs))
                    : 600;
                try
                {
                    await Task.Delay(waitMs, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }, cts.Token);
    }

    private void StopLiveVideoLoop()
    {
        var cts = _liveStreamCts;
        _liveStreamCts = null;
        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }
        IsLiveStreamActive = false;
    }

    private async Task SnapshotAllRunningVmsAsync()
    {
        var adbPath = _latestTelemetry?.AdbPath ?? LiveTelemetryService.FindBestAdbPath(_latestTelemetry?.ConsolePath);
        var targets = LiveAccounts.Where(static t => t.VmRunning).ToList();
        if (targets.Count == 0)
        {
            HeaderStatusText = "No VMs online to snapshot";
            return;
        }

        await Task.WhenAll(targets.Select(t => CaptureSingleFrameAsync(t.FarmNumber, t.Serial, adbPath))).ConfigureAwait(false);
    }

    private async Task CaptureSingleFrameAsync(int farmNumber, string serial, string? adbPathOverride = null)
    {
        var adbPath = adbPathOverride ?? _latestTelemetry?.AdbPath ?? LiveTelemetryService.FindBestAdbPath(_latestTelemetry?.ConsolePath);
        await LiveTelemetryService.EnsureAdbConnectedAsync(adbPath, serial).ConfigureAwait(false);
        var sw = Stopwatch.StartNew();
        var png = await LiveTelemetryService.CaptureFramePngAsync(adbPath, serial).ConfigureAwait(false);
        sw.Stop();
        if (png is null)
            return;

        var bmp = LiveTelemetryService.DecodeBitmap(png);
        if (bmp is null)
            return;

        PostToUi(() =>
        {
            var tile = LiveAccounts.FirstOrDefault(t => t.FarmNumber == farmNumber);
            if (tile is null || _disposed)
            {
                bmp.Dispose();
                return;
            }
            tile.LiveFrame = bmp;
            tile.StreamMeta = string.Create(CultureInfo.InvariantCulture, $"SNAP • {sw.ElapsedMilliseconds}ms ({DateTime.Now:HH:mm:ss})");
        });
    }

    private async Task LaunchVmForTileAsync(int ldIdx, string accountName)
    {
        var consolePath = _latestTelemetry?.ConsolePath ?? CocAutoplay.Adb.LdPlayerManager.FindDefaultConsolePath();
        HeaderStatusText = $"Launching LDPlayer #{ldIdx} ({accountName})...";
        var ok = await LiveTelemetryService.RunLdConsoleActionAsync(consolePath, "launch", ldIdx).ConfigureAwait(false);
        RecordEvent(ok ? "ok" : "error", accountName, ok
            ? $"Launched LDPlayer #{ldIdx}."
            : $"Failed to launch LDPlayer #{ldIdx}.");
        await Task.Delay(2000).ConfigureAwait(false);
        await RefreshLiveTelemetryAsync(queryLdPlayer: true).ConfigureAwait(false);
    }

    private async Task QuitVmForTileAsync(int ldIdx, string accountName)
    {
        var consolePath = _latestTelemetry?.ConsolePath ?? CocAutoplay.Adb.LdPlayerManager.FindDefaultConsolePath();
        var ok = await LiveTelemetryService.RunLdConsoleActionAsync(consolePath, "quit", ldIdx).ConfigureAwait(false);
        RecordEvent(ok ? "info" : "error", accountName, ok
            ? $"Stopped LDPlayer #{ldIdx}."
            : $"Failed to stop LDPlayer #{ldIdx}.");
        await Task.Delay(1200).ConfigureAwait(false);
        await RefreshLiveTelemetryAsync(queryLdPlayer: true).ConfigureAwait(false);
    }

    private void StartBotForTile(int farmNumber, string accountName, int? maxAttacks)
    {
        var root = _dataService.WorkspaceRoot;
        var py = _latestTelemetry?.PythonVenvPath ?? LiveTelemetryService.FindPythonVenv(root);
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(py))
        {
            RecordEvent("error", accountName, "Python .venv not found — cannot launch live worker.");
            return;
        }

        var started = _workerManager.StartFarmBot(root, py, farmNumber, accountName, maxAttacks);
        RefreshWorkerPhasesOnTiles();
        if (started)
        {
            HeaderStatusText = maxAttacks is > 0
                ? $"Running {maxAttacks} attack on {accountName}..."
                : $"Started live farm loop on {accountName}";
            RecordEvent("ok", accountName, maxAttacks is > 0
                ? $"Started {maxAttacks} live attack (streaming logs to Live Console)."
                : "Started continuous farm loop (streaming logs to Live Console).");
        }
    }

    private void OpenInstanceFolder(int farmNumber, string accountName)
    {
        var tile = LiveAccounts.FirstOrDefault(t => t.FarmNumber == farmNumber);
        var dir = tile?.InstanceDir;
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            return;

        try
        {
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"\"{dir}\"", UseShellExecute = true });
            RecordEvent("info", accountName, $"Opened folder: {dir}");
        }
        catch (Exception ex)
        {
            RecordEvent("error", accountName, $"Open folder failed: {ex.GetType().Name}");
        }
    }

    private void RefreshWorkerPhasesOnTiles()
    {
        foreach (var tile in LiveAccounts)
        {
            tile.WorkerRunning = _workerManager.IsFarmWorkerRunning(tile.FarmNumber);
            tile.BotPhase = _workerManager.GetFarmPhase(tile.FarmNumber);
        }
        ActiveBotsHintText = $"{_workerManager.RunningWorkerCount} active bot worker(s)";
    }

    private void OnWorkerLogLine(LiveConsoleEntry entry)
    {
        if (_disposed)
            return;

        PostToUi(() =>
        {
            if (_disposed)
                return;

            AppendConsoleRow(new ConsoleLogRowViewModel
            {
                TimeDisplay = entry.Timestamp.LocalDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                Account = entry.AccountName,
                Level = entry.Level,
                Message = entry.Text
            });

            if (entry.Level is "ERROR" or "ATTACK")
                RecordEvent(entry.Level == "ERROR" ? "error" : "attack", entry.AccountName, entry.Text);
        });
    }

    private void AppendConsoleRow(ConsoleLogRowViewModel row)
    {
        _allConsoleLogs.Add(row);
        while (_allConsoleLogs.Count > 400)
            _allConsoleLogs.RemoveAt(0);

        OnPropertyChanged(nameof(ConsoleTabLabel));
        var query = (HistorySearchText ?? string.Empty).Trim().ToLowerInvariant();
        var levelOk = _severityFilter != "issues" || row.Level is "ERROR" or "WARN";
        var starOk = _severityFilter != "3star" || row.Message.Contains("3 star", StringComparison.OrdinalIgnoreCase);
        if ((string.IsNullOrEmpty(query) || row.SearchBlob.Contains(query, StringComparison.Ordinal)) && levelOk && starOk)
        {
            FilteredConsoleLogs.Insert(0, row);
            while (FilteredConsoleLogs.Count > 250)
                FilteredConsoleLogs.RemoveAt(FilteredConsoleLogs.Count - 1);
        }
        OnPropertyChanged(nameof(IsConsoleEmpty));
    }

    private long GetCurrentFarmLogLength()
    {
        var root = _dataService.WorkspaceRoot;
        if (string.IsNullOrWhiteSpace(root))
            return 0;
        var path = Path.Combine(root, "logs", "farmbot.log");
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : 0;
        }
        catch
        {
            return 0;
        }
    }

    private void TailFarmbotLogFile()
    {
        var root = _dataService.WorkspaceRoot;
        if (_disposed || string.IsNullOrWhiteSpace(root))
            return;

        var path = Path.Combine(root, "logs", "farmbot.log");
        if (!File.Exists(path))
            return;

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var len = fs.Length;
            if (_farmLogOffset < 0)
            {
                // Initial load: show the most recent ~32 KB of live bot logs immediately.
                _farmLogOffset = Math.Max(0, len - 32_768);
                fs.Seek(_farmLogOffset, SeekOrigin.Begin);
                using var initReader = new StreamReader(fs, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                if (_farmLogOffset > 0)
                    _ = initReader.ReadLine(); // Discard partial leading line.
                var initText = initReader.ReadToEnd();
                _farmLogOffset = len;
                IngestFarmLogChunk(initText);
                return;
            }

            if (len < _farmLogOffset)
                _farmLogOffset = 0; // Daily midnight log rotation.

            if (len == _farmLogOffset)
                return;

            fs.Seek(_farmLogOffset, SeekOrigin.Begin);
            using var reader = new StreamReader(fs, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var chunk = reader.ReadToEnd();
            _farmLogOffset = len;
            IngestFarmLogChunk(chunk);
        }
        catch
        {
            // Ignore transient IO/rotation races; next telemetry tick retries cleanly.
        }
    }

    private void IngestFarmLogChunk(string chunk)
    {
        if (string.IsNullOrWhiteSpace(chunk))
            return;

        var rawLines = chunk.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var start = Math.Max(0, rawLines.Length - 200);
        for (var i = start; i < rawLines.Length; i++)
        {
            var line = rawLines[i].Trim();
            if (line.Length == 0)
                continue;

            var match = FarmLogLineRegex.Match(line);
            if (!match.Success)
                continue;

            var farmNum = 0;
            if (match.Groups["farm"].Success &&
                int.TryParse(match.Groups["farm"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedFarm))
            {
                farmNum = parsedFarm;
                _lastLogFarmNumber = parsedFarm;
            }
            else if (_lastLogFarmNumber > 0)
            {
                farmNum = _lastLogFarmNumber;
            }

            // Skip lines already streamed directly from an in-app BotWorkerManager child process.
            if (farmNum > 0 && _workerManager.IsFarmWorkerRunning(farmNum))
                continue;

            var account = farmNum > 0
                ? LiveAccounts.FirstOrDefault(t => t.FarmNumber == farmNum)?.AccountName
                  ?? $"Farm {farmNum.ToString(CultureInfo.InvariantCulture)}"
                : "farmbot";

            var rawLevel = match.Groups["level"].Value;
            var msg = match.Groups["msg"].Value;
            var level = rawLevel switch
            {
                "ERROR" or "CRITICAL" => "ERROR",
                "WARNING" or "WARN" => "WARN",
                _ when msg.Contains("→ attack", StringComparison.OrdinalIgnoreCase)
                       || msg.StartsWith("Result:", StringComparison.OrdinalIgnoreCase)
                       || msg.StartsWith("Attack #", StringComparison.OrdinalIgnoreCase) => "ATTACK",
                _ => "INFO"
            };

            AppendConsoleRow(new ConsoleLogRowViewModel
            {
                TimeDisplay = match.Groups["time"].Value,
                Account = account,
                Level = level,
                Message = msg
            });
        }
    }

    private void OnWorkerPhaseChanged(int farmNumber, string phase)
    {
        if (_disposed)
            return;

        PostToUi(() =>
        {
            if (_disposed)
                return;
            var tile = LiveAccounts.FirstOrDefault(t => t.FarmNumber == farmNumber);
            if (tile is not null)
            {
                var wasRunning = tile.WorkerRunning;
                var nowRunning = _workerManager.IsFarmWorkerRunning(farmNumber);
                tile.WorkerRunning = nowRunning;
                tile.BotPhase = phase;
                if (wasRunning && !nowRunning)
                {
                    var ok = !string.Equals(phase, "ERROR", StringComparison.OrdinalIgnoreCase);
                    _scheduler.RecordWorkerOutcome(farmNumber, ok, ok ? null : $"Phase={phase}", DateTimeOffset.UtcNow, CurrentSchedulerConfig());
                }
            }
            ActiveBotsHintText = _workerManager.RunningWorkerCount == 1 ? "1 active worker" : $"{_workerManager.RunningWorkerCount} active workers";
        });
    }

    private void TickAllUpgradeCountdowns()
    {
        var nowUtc = DateTimeOffset.UtcNow;
        var totalActive = 0;
        var heroActive = 0;
        var labPetActive = 0;
        ActiveUpgradeRowViewModel? soonest = null;
        var upcoming = new List<ActiveUpgradeRowViewModel>();

        foreach (var tile in LiveAccounts)
        {
            tile.TickUpgrades(nowUtc);
            foreach (var row in tile.ActiveUpgradeRows)
            {
                if (row.IsHelperCooldown)
                    continue;
                totalActive++;
                if (row.Category == "Hero")
                    heroActive++;
                else if (row.Category is "Lab" or "Pet")
                    labPetActive++;

                if (!row.IsDone)
                {
                    upcoming.Add(row);
                    if (soonest is null || row.EndUtc < soonest.EndUtc)
                        soonest = row;
                }
            }
        }

        // Refresh top 4 upcoming completions list only when order/membership changes (zero GC churn per second).
        var top4 = upcoming.OrderBy(static r => r.EndUtc).Take(4).ToList();
        var listChanged = top4.Count != SoonestUpgrades.Count;
        if (!listChanged)
        {
            for (var i = 0; i < top4.Count; i++)
            {
                if (!ReferenceEquals(top4[i], SoonestUpgrades[i]))
                {
                    listChanged = true;
                    break;
                }
            }
        }
        if (listChanged)
        {
            SoonestUpgrades.Clear();
            foreach (var row in top4)
                SoonestUpgrades.Add(row);
        }

        TotalActiveUpgradesText = totalActive.ToString("N0", CultureInfo.InvariantCulture);
        HeroesUpgradingCountText = heroActive.ToString("N0", CultureInfo.InvariantCulture);
        LabPetsUpgradingCountText = labPetActive.ToString("N0", CultureInfo.InvariantCulture);
        OnPropertyChanged(nameof(UpgradeTimersTabLabel));

        if (soonest is not null)
        {
            SoonestUpgradeTitle = $"{soonest.AccountName} • {soonest.Name} {soonest.CurrentLevel}→{soonest.TargetLevel}";
            SoonestUpgradeCountdown = soonest.RemainingDisplay;
        }
        else if (totalActive > 0)
        {
            SoonestUpgradeTitle = "All tracked timers complete";
            SoonestUpgradeCountdown = "DONE!";
        }
        else
        {
            SoonestUpgradeTitle = "No active upgrades";
            SoonestUpgradeCountdown = "—";
        }
    }

    private SchedulerConfig CurrentSchedulerConfig() => new(
        Enabled: AutoRotateEnabled,
        MaxConcurrentVms: _maxConcurrentVms,
        MinFreeRamMb: _minFreeRamMb,
        AutoQuitVmAfterRun: _autoQuitVmAfterRun);

    private void UpdateMemoryReadout()
    {
        var snap = SystemMemoryProbe.Instance.Capture();
        MemoryReadoutText = snap.IsKnown
            ? string.Create(CultureInfo.InvariantCulture, $"{snap.AvailableGb:0.0} / {snap.TotalGb:0.0} GB free")
            : "RAM n/a";
    }

    private async Task EvaluateAutonomousSchedulerAsync()
    {
        if (_disposed || _schedulerActionInFlight || !AutoRotateEnabled || LiveAccounts.Count == 0)
            return;

        _schedulerActionInFlight = true;
        try
        {
            var mem = SystemMemoryProbe.Instance.Capture();
            MemoryReadoutText = mem.IsKnown
                ? string.Create(CultureInfo.InvariantCulture, $"{mem.AvailableGb:0.0} / {mem.TotalGb:0.0} GB free")
                : "RAM n/a";

            var nowUtc = DateTimeOffset.UtcNow;
            var states = LiveAccounts.Select(tile =>
            {
                var nonHelper = tile.ActiveUpgradeRows.Where(static r => !r.IsHelperCooldown).ToList();
                var hasFinished = nonHelper.Any(static r => r.IsDone);
                var soonestEnd = nonHelper.Where(static r => !r.IsDone).Select(static r => (DateTimeOffset?)r.EndUtc).OrderBy(static d => d).FirstOrDefault();
                var full = tile.GoldBefore >= 16_000_000 && tile.ElixirBefore >= 16_000_000 && tile.DarkBefore >= 280_000;
                return new SchedulerAccountState(
                    tile.FarmNumber,
                    tile.AccountName,
                    tile.LdPlayerIndex,
                    tile.VmRunning,
                    tile.WorkerRunning,
                    nonHelper.Count,
                    hasFinished,
                    soonestEnd,
                    0,
                    full);
            }).ToList();

            var decision = _scheduler.Evaluate(states, mem, CurrentSchedulerConfig(), nowUtc);
            SchedulerStatusText = decision.WaitRemaining is { } wait
                ? $"{decision.Reason} ({ActiveUpgradeRowViewModel.FormatLiveCountdown(wait)})"
                : decision.Reason;

            if (decision.Action == SchedulerActionKind.QuitIdleVm)
            {
                var target = LiveAccounts.FirstOrDefault(t => t.FarmNumber == decision.FarmNumber);
                if (target is not null)
                {
                    RecordEvent("info", target.AccountName, decision.Reason);
                    await QuitVmForTileAsync(target.LdPlayerIndex, target.AccountName).ConfigureAwait(false);
                }
            }
            else if (decision.Action == SchedulerActionKind.LaunchAccount)
            {
                var target = LiveAccounts.FirstOrDefault(t => t.FarmNumber == decision.FarmNumber);
                if (target is not null)
                {
                    RecordEvent("ok", target.AccountName, decision.Reason);
                    if (!target.VmRunning)
                        await LaunchVmForTileAsync(target.LdPlayerIndex, target.AccountName).ConfigureAwait(false);
                    PostToUi(() => StartBotForTile(target.FarmNumber, target.AccountName, maxAttacks: null));
                }
            }
        }
        finally
        {
            _schedulerActionInFlight = false;
        }
    }

    private void UpdateDashboardExtrasSummary()
    {
        var withExtras = 0;
        var alertCount = 0;
        var warnOrErrorCount = 0;
        var rewardCount = 0;
        var bbIdleAccounts = 0;
        var magicFullCount = 0;

        for (var i = 0; i < LiveAccounts.Count; i++)
        {
            var ex = LiveAccounts[i].Extras;
            if (ex is null)
                continue;

            withExtras++;
            if (ex.BuilderBase?.HasIdleBuilder == true)
                bbIdleAccounts++;
            magicFullCount += ex.EffectiveMagicItemsFull.Count;

            foreach (var a in ex.EffectiveAlerts)
            {
                alertCount++;
                var sev = AccountExtrasFormatter.NormalizeAlertSeverity(a.Severity);
                if (sev is "WARN" or "ERROR")
                    warnOrErrorCount++;
                else if (sev == "REWARD")
                    rewardCount++;
            }
        }

        HasAnyAccountExtras = withExtras > 0;
        if (withExtras == 0)
        {
            DashboardAuditSummaryText = string.Empty;
            DashboardAuditAlertsText = string.Empty;
            DashboardHasAuditAlerts = false;
            DashboardBbIdleText = string.Empty;
            DashboardHasBbIdle = false;
            DashboardMagicFullText = string.Empty;
            DashboardHasMagicFull = false;
            return;
        }

        var ic = System.Globalization.CultureInfo.InvariantCulture;
        DashboardAuditSummaryText = $"{withExtras.ToString(ic)}/{LiveAccounts.Count.ToString(ic)} accounts audited";
        DashboardHasAuditAlerts = alertCount > 0;
        DashboardAuditAlertsText = alertCount == 0
            ? string.Empty
            : warnOrErrorCount > 0 && rewardCount > 0
                ? $"{warnOrErrorCount.ToString(ic)} warn · {rewardCount.ToString(ic)} reward"
                : warnOrErrorCount > 0
                    ? $"{warnOrErrorCount.ToString(ic)} warn"
                    : rewardCount > 0
                        ? $"{rewardCount.ToString(ic)} reward"
                        : $"{alertCount.ToString(ic)} alerts";

        DashboardHasBbIdle = bbIdleAccounts > 0;
        DashboardBbIdleText = bbIdleAccounts > 0
            ? $"{bbIdleAccounts.ToString(ic)} BB idle"
            : string.Empty;

        DashboardHasMagicFull = magicFullCount > 0;
        DashboardMagicFullText = magicFullCount > 0
            ? $"{magicFullCount.ToString(ic)} magic full"
            : string.Empty;
    }

    private void DisposeLive()
    {
        _schedulerTimer?.Stop();
        _schedulerTimer = null;
        _countdownTimer?.Stop();
        _countdownTimer = null;
        _livePollTimer?.Stop();
        _livePollTimer = null;
        StopLiveVideoLoop();
        _workerManager.LogLineReceived -= OnWorkerLogLine;
        _workerManager.FarmPhaseChanged -= OnWorkerPhaseChanged;
        _workerManager.Dispose();

        foreach (var tile in LiveAccounts)
            tile.Dispose();

        lock (_nativeCaptures)
        {
            foreach (var cap in _nativeCaptures.Values)
                cap.Dispose();
            _nativeCaptures.Clear();
        }
    }
}
