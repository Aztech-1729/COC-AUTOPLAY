using System.Collections.ObjectModel;
using Avalonia.Media;
using CocAutoplay.App.Services;

namespace CocAutoplay.App.ViewModels;

public sealed class MainWindowViewModel : ViewModelBase, IDisposable
{
    private readonly WorkspaceDataService _dataService;
    private readonly List<BattleRowViewModel> _allBattles = [];

    private AppPage _activePage = AppPage.Dashboard;
    private string _botState = "Ready";
    private string _headerStatusText = "Idle — ready to run";
    private string _heroHeadline = "Ready to farm";
    private string _heroDescription = "Aurora Glass console wired to local profiles and history.db. Start/Pause toggles simulated state only (no live ADB calls).";
    private string _selectedPresetTitle = "Hero-Only Dark Push";
    private string _historySearchText = string.Empty;
    private bool _heroOnlyMode = true;
    private bool _frameWatcherEnabled;
    private string _copyMcpButtonText = "Copy Command";

    private long _sessionGold;
    private long _sessionElixir;
    private long _sessionDark;
    private double _goldFraction = 0.08;
    private double _elixirFraction = 0.08;
    private double _darkFraction = 0.08;
    private string _totalBattlesText = "0";
    private string _totalStarsHint = "0 stars total";
    private string _avgDarkText = "0";
    private string _lastAttackSummary = "No attacks recorded yet";
    private string _lastAttackLoot = "—";

    private string _historyTotalBattles = "0";
    private string _historyTotalGold = "0";
    private string _historyTotalElixir = "0";
    private string _historyTotalDark = "0";
    private string _historySourceCaption = "No history.db found";
    private string _historyEmptyHint = "Start a farm session in Python or drop history.db in the workspace root to inspect live battles.";
    private string _farmsSourcePill = "Demo fallback";
    private string _dbConnectionLine = "history.db: standby";
    private string _lootSourceCaption = "Live summary from history.db";
    private string _visionModelStatusLine = "Checking local assets...";
    private string _directMlBadgeText = "FALLBACK CPU";
    private bool _directMlReady;
    private bool _vlmConfigured;
    private bool _suppressToggleEvents;
    private string _vlmEndpointDisplay = "Not configured (disabled — safe default)";
    private string _vlmModelDisplay = "Model: default (not set)";
    private string _vlmKeyPresenceDisplay = "API key env var: not set";
    private bool _disposed;

    public Func<string, Task>? CopyToClipboardHandler { get; set; }

    public ObservableCollection<FarmCardViewModel> Farms { get; } = [];
    public ObservableCollection<FarmCardViewModel> FarmsPreview { get; } = [];
    public ObservableCollection<StrategyPresetViewModel> StrategyPresets { get; } = [];
    public ObservableCollection<EventLogItemViewModel> EventLog { get; } = [];
    public ObservableCollection<BattleRowViewModel> FilteredBattles { get; } = [];
    public ObservableCollection<UpgradeToggleItemViewModel> UpgradeToggles { get; } = [];
    public ObservableCollection<UpgradePriorityItemViewModel> UpgradePriorities { get; } = [];

    public RelayCommand NavigateCommand { get; }
    public RelayCommand StartCommand { get; }
    public RelayCommand PauseCommand { get; }
    public RelayCommand ApplyPresetCommand { get; }
    public RelayCommand ClearLogCommand { get; }
    public RelayCommand AppendHeartbeatCommand { get; }
    public RelayCommand ReloadFarmsCommand { get; }
    public RelayCommand RefreshHistoryCommand { get; }
    public RelayCommand MovePriorityUpCommand { get; }
    public RelayCommand MovePriorityDownCommand { get; }
    public RelayCommand CopyMcpCommand { get; }

    public MainWindowViewModel() : this(new WorkspaceDataService())
    {
    }

    public MainWindowViewModel(WorkspaceDataService dataService)
    {
        _dataService = dataService;

        NavigateCommand = new RelayCommand(param =>
        {
            if (param is string pageName && Enum.TryParse<AppPage>(pageName, true, out var page))
                ActivePage = page;
        });

        StartCommand = new RelayCommand(ToggleStart);
        PauseCommand = new RelayCommand(TogglePause);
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
        RefreshHistoryCommand = new RelayCommand(LoadHistory);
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

        InitializePresets();
        InitializeUpgrades();
        LoadEnvironmentStatus();
        LoadFarms();
        LoadHistory();

        RecordEvent("ready", "system", "Aurora Glass desktop console initialized (.NET 10 + Avalonia 11).");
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
            OnPropertyChanged(nameof(IsFarmsActive));
            OnPropertyChanged(nameof(IsHistoryActive));
            OnPropertyChanged(nameof(IsUpgradesActive));
            OnPropertyChanged(nameof(IsSettingsActive));
        }
    }

    public bool IsDashboardActive => ActivePage == AppPage.Dashboard;
    public bool IsFarmsActive => ActivePage == AppPage.Farms;
    public bool IsHistoryActive => ActivePage == AppPage.History;
    public bool IsUpgradesActive => ActivePage == AppPage.Upgrades;
    public bool IsSettingsActive => ActivePage == AppPage.Settings;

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
            OnPropertyChanged(nameof(PauseButtonText));
        }
    }

    public string StatusBadgeText => BotState.ToUpperInvariant();

    public IBrush StatusAccentBrush => BotState switch
    {
        "Running" => new SolidColorBrush(Color.Parse("#38BDF8")),
        "Paused" => new SolidColorBrush(Color.Parse("#FBBF24")),
        "Stopped" => new SolidColorBrush(Color.Parse("#FB7185")),
        _ => new SolidColorBrush(Color.Parse("#34D399"))
    };

    public IBrush StatusSoftBrush => BotState switch
    {
        "Running" => new SolidColorBrush(Color.Parse("#2438BDF8")),
        "Paused" => new SolidColorBrush(Color.Parse("#24FBBF24")),
        "Stopped" => new SolidColorBrush(Color.Parse("#24FB7185")),
        _ => new SolidColorBrush(Color.Parse("#2434D399"))
    };

    public IBrush StatusBorderBrush => BotState switch
    {
        "Running" => new SolidColorBrush(Color.Parse("#6638BDF8")),
        "Paused" => new SolidColorBrush(Color.Parse("#66FBBF24")),
        "Stopped" => new SolidColorBrush(Color.Parse("#66FB7185")),
        _ => new SolidColorBrush(Color.Parse("#6634D399"))
    };

    public string StartButtonText => BotState == "Running" ? "Running..." : BotState == "Paused" ? "Resume" : "Start";
    public string PauseButtonText => BotState == "Paused" ? "Stop" : "Pause";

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

    public string WatcherBadgeLine => FrameWatcherEnabled ? "FrameWatcher: armed" : "FrameWatcher: standby";
    public string FarmsSourcePill
    {
        get => _farmsSourcePill;
        private set
        {
            if (SetProperty(ref _farmsSourcePill, value))
                OnPropertyChanged(nameof(ActiveProfileLine));
        }
    }

    public string FarmsSummaryCaption => $"{Farms.Count(f => f.IsEnabled)} of {Farms.Count} enabled • Toggle switches update view posture";

    public string GoldGaugeText => FarmCardViewModel.FormatCompact((int)Math.Min(int.MaxValue, _sessionGold));
    public string ElixirGaugeText => FarmCardViewModel.FormatCompact((int)Math.Min(int.MaxValue, _sessionElixir));
    public string DarkGaugeText => FarmCardViewModel.FormatCompact((int)Math.Min(int.MaxValue, _sessionDark));
    public string GoldGaugeSubtitle => _sessionGold > 0 ? $"{_sessionGold:N0} total" : "Target 12M";
    public string ElixirGaugeSubtitle => _sessionElixir > 0 ? $"{_sessionElixir:N0} total" : "Target 12M";
    public string DarkGaugeSubtitle => _sessionDark > 0 ? $"{_sessionDark:N0} total" : "Target 180k";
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

    public string RollingCountCaption => $"{EventLog.Count} / 16 ring slots active";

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
    public string HistoryTotalBattles { get => _historyTotalBattles; private set => SetProperty(ref _historyTotalBattles, value); }
    public string HistoryTotalGold { get => _historyTotalGold; private set => SetProperty(ref _historyTotalGold, value); }
    public string HistoryTotalElixir { get => _historyTotalElixir; private set => SetProperty(ref _historyTotalElixir, value); }
    public string HistoryTotalDark { get => _historyTotalDark; private set => SetProperty(ref _historyTotalDark, value); }
    public string HistorySourceCaption { get => _historySourceCaption; private set => SetProperty(ref _historySourceCaption, value); }
    public string HistoryEmptyHint { get => _historyEmptyHint; private set => SetProperty(ref _historyEmptyHint, value); }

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
    public IBrush DirectMlBadgeBg => _directMlReady ? new SolidColorBrush(Color.Parse("#2434D399")) : new SolidColorBrush(Color.Parse("#24FBBF24"));
    public IBrush DirectMlBadgeBorder => _directMlReady ? new SolidColorBrush(Color.Parse("#5534D399")) : new SolidColorBrush(Color.Parse("#55FBBF24"));
    public IBrush DirectMlBadgeFg => _directMlReady ? new SolidColorBrush(Color.Parse("#6EE7B7")) : new SolidColorBrush(Color.Parse("#FCD34D"));

    public string VlmBadgeText => _vlmConfigured ? "CONFIGURED" : "DISABLED (SAFE)";
    public IBrush VlmBadgeBg => _vlmConfigured ? new SolidColorBrush(Color.Parse("#2438BDF8")) : new SolidColorBrush(Color.Parse("#2464748B"));
    public IBrush VlmBadgeBorder => _vlmConfigured ? new SolidColorBrush(Color.Parse("#5538BDF8")) : new SolidColorBrush(Color.Parse("#4494A3B8"));
    public IBrush VlmBadgeFg => _vlmConfigured ? new SolidColorBrush(Color.Parse("#7DD3FC")) : new SolidColorBrush(Color.Parse("#CBD5E1"));
    public string VlmEndpointDisplay { get => _vlmEndpointDisplay; private set => SetProperty(ref _vlmEndpointDisplay, value); }
    public string VlmModelDisplay { get => _vlmModelDisplay; private set => SetProperty(ref _vlmModelDisplay, value); }
    public string VlmKeyPresenceDisplay { get => _vlmKeyPresenceDisplay; private set => SetProperty(ref _vlmKeyPresenceDisplay, value); }

    public string McpCommandSnippet => "python -m farmbot mcp";
    public string CopyMcpButtonText { get => _copyMcpButtonText; private set => SetProperty(ref _copyMcpButtonText, value); }

    public bool FrameWatcherEnabled
    {
        get => _frameWatcherEnabled;
        set
        {
            if (!SetProperty(ref _frameWatcherEnabled, value))
                return;
            OnPropertyChanged(nameof(WatcherBadgeLine));
            OnPropertyChanged(nameof(FrameWatcherBadgeText));
            OnPropertyChanged(nameof(FrameWatcherBadgeBg));
            OnPropertyChanged(nameof(FrameWatcherBadgeBorder));
            OnPropertyChanged(nameof(FrameWatcherBadgeFg));
            RecordEvent("info", "watcher", value
                ? "FrameWatcher toggle armed (foreground-only guard; idle until capture session attaches)."
                : "FrameWatcher returned to standby.");
        }
    }

    public string FrameWatcherBadgeText => FrameWatcherEnabled ? "ARMED" : "STANDBY";
    public IBrush FrameWatcherBadgeBg => FrameWatcherEnabled ? new SolidColorBrush(Color.Parse("#2434D399")) : new SolidColorBrush(Color.Parse("#2464748B"));
    public IBrush FrameWatcherBadgeBorder => FrameWatcherEnabled ? new SolidColorBrush(Color.Parse("#5534D399")) : new SolidColorBrush(Color.Parse("#4494A3B8"));
    public IBrush FrameWatcherBadgeFg => FrameWatcherEnabled ? new SolidColorBrush(Color.Parse("#6EE7B7")) : new SolidColorBrush(Color.Parse("#CBD5E1"));

    private void InitializePresets()
    {
        StrategyPresets.Add(new StrategyPresetViewModel
        {
            Id = "hero-dark",
            Title = "Hero-Only Dark Push",
            Subtitle = "Reserve gold • hold builders for heroes",
            IconGlyph = "♛",
            AccentHex = "#A78BFA",
            IsSelected = true
        });
        StrategyPresets.Add(new StrategyPresetViewModel
        {
            Id = "max-farm",
            Title = "Max Farm + Auto Upgrades",
            Subtitle = "Fill storages & keep builders busy",
            IconGlyph = "▶",
            AccentHex = "#34D399"
        });
        StrategyPresets.Add(new StrategyPresetViewModel
        {
            Id = "dead-base",
            Title = "Dead-Base Speed Hunt",
            Subtitle = "Fast next-delay collector raids",
            IconGlyph = "⚡",
            AccentHex = "#FBBF24"
        });
        StrategyPresets.Add(new StrategyPresetViewModel
        {
            Id = "trophy",
            Title = "War / Trophy Push",
            Subtitle = "High-star tactical corner entries",
            IconGlyph = "★",
            AccentHex = "#38BDF8"
        });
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

        UpgradePriorities.Add(new UpgradePriorityItemViewModel { Rank = 1, Key = "hero", Label = "Heroes", ResourceHint = "Dark Elixir / Elixir", AccentHex = "#A78BFA", IsEnabled = true });
        UpgradePriorities.Add(new UpgradePriorityItemViewModel { Rank = 2, Key = "pet", Label = "Pet House", ResourceHint = "Dark Elixir (spare)", AccentHex = "#2DD4BF", IsEnabled = true });
        UpgradePriorities.Add(new UpgradePriorityItemViewModel { Rank = 3, Key = "lab", Label = "Laboratory", ResourceHint = "Elixir / Dark Elixir", AccentHex = "#C084FC", IsEnabled = true });
        UpgradePriorities.Add(new UpgradePriorityItemViewModel { Rank = 4, Key = "town_hall", Label = "Town Hall", ResourceHint = "Gold", AccentHex = "#FBBF24", IsEnabled = false });
        UpgradePriorities.Add(new UpgradePriorityItemViewModel { Rank = 5, Key = "building", Label = "Buildings", ResourceHint = "Gold / Elixir", AccentHex = "#38BDF8", IsEnabled = false });
        UpgradePriorities.Add(new UpgradePriorityItemViewModel { Rank = 6, Key = "wall", Label = "Walls", ResourceHint = "Excess Gold / Elixir", AccentHex = "#34D399", IsEnabled = false });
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
        BotState = "Running";
        HeaderStatusText = $"Active posture: {SelectedPresetTitle} (desktop preview)";
        HeroHeadline = "Telemetry active";
        HeroDescription = "Monitoring RollingContext stream and local history.db. Live emulator/ADB execution remains safely decoupled from this desktop preview.";
        RecordEvent("ok", "controller", $"Switched state to RUNNING ({SelectedPresetTitle}).");
    }

    private void TogglePause()
    {
        if (BotState == "Paused")
        {
            BotState = "Stopped";
            HeaderStatusText = "Stopped cleanly";
            HeroHeadline = "Session stopped";
            HeroDescription = "All desktop telemetry monitors returned to idle state. Press Start to resume preview monitoring.";
            RecordEvent("info", "controller", "Switched state to STOPPED.");
        }
        else
        {
            BotState = "Paused";
            HeaderStatusText = "Paused by user";
            HeroHeadline = "Paused";
            HeroDescription = "Desktop console paused. Farm profile settings and priority order remain preserved.";
            RecordEvent("info", "controller", "Switched state to PAUSED.");
        }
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
        var result = _dataService.LoadFarmProfiles();
        Farms.Clear();
        FarmsPreview.Clear();
        foreach (var card in result.Cards)
        {
            card.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(FarmCardViewModel.IsEnabled))
                {
                    OnPropertyChanged(nameof(FarmsSummaryCaption));
                    RecordEvent("info", card.Name, card.IsEnabled ? "Farm toggled ON." : "Farm toggled OFF.");
                }
            };
            Farms.Add(card);
        }

        foreach (var preview in Farms.Take(4))
            FarmsPreview.Add(preview);

        FarmsSourcePill = result.SourceLabel;
        OnPropertyChanged(nameof(FarmsSummaryCaption));
        OnPropertyChanged(nameof(ActiveProfileLine));
    }

    private void LoadHistory()
    {
        var snapshot = _dataService.LoadHistorySnapshot();
        _allBattles.Clear();
        _allBattles.AddRange(snapshot.Battles);

        HistorySourceCaption = snapshot.SourceLabel;
        HistoryEmptyHint = snapshot.EmptyHint;
        DbConnectionLine = snapshot.DbFound
            ? $"history.db: connected ({snapshot.TotalBattles} battles)"
            : "history.db: not found (demo gauges)";

        _sessionGold = snapshot.TotalGold;
        _sessionElixir = snapshot.TotalElixir;
        _sessionDark = snapshot.TotalDark;
        _goldFraction = snapshot.TotalGold > 0 ? Math.Clamp(snapshot.TotalGold / 12_000_000.0, 0.14, 0.96) : 0.12;
        _elixirFraction = snapshot.TotalElixir > 0 ? Math.Clamp(snapshot.TotalElixir / 12_000_000.0, 0.14, 0.96) : 0.12;
        _darkFraction = snapshot.TotalDark > 0 ? Math.Clamp(snapshot.TotalDark / 180_000.0, 0.14, 0.96) : 0.12;

        LootSourceCaption = snapshot.DbFound
            ? $"Aggregated from {snapshot.TotalBattles} battle(s) in history.db"
            : "Standby — drop history.db in workspace root to show live totals";

        TotalBattlesText = snapshot.TotalBattles.ToString("N0");
        TotalStarsHint = $"{snapshot.TotalStars:N0} total stars";
        AvgDarkText = snapshot.TotalBattles > 0
            ? FarmCardViewModel.FormatCompact((int)(snapshot.TotalDark / Math.Max(1, snapshot.TotalBattles)))
            : "0";

        if (snapshot.Battles.Count > 0)
        {
            var latest = snapshot.Battles[0];
            LastAttackSummary = $"{latest.Farm} ({latest.Account}) • {latest.StarsDisplay} • {latest.DamageDisplay}";
            LastAttackLoot = $"{FarmCardViewModel.FormatCompact((int)Math.Min(int.MaxValue, latest.Gold))} G  /  " +
                             $"{FarmCardViewModel.FormatCompact((int)Math.Min(int.MaxValue, latest.Elixir))} E  /  " +
                             $"{FarmCardViewModel.FormatCompact((int)Math.Min(int.MaxValue, latest.Dark))} D";
        }
        else
        {
            LastAttackSummary = "No attacks recorded yet";
            LastAttackLoot = "—";
        }

        HistoryTotalBattles = snapshot.TotalBattles.ToString("N0");
        HistoryTotalGold = FarmCardViewModel.FormatCompact((int)Math.Min(int.MaxValue, snapshot.TotalGold));
        HistoryTotalElixir = FarmCardViewModel.FormatCompact((int)Math.Min(int.MaxValue, snapshot.TotalElixir));
        HistoryTotalDark = FarmCardViewModel.FormatCompact((int)Math.Min(int.MaxValue, snapshot.TotalDark));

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
        FilteredBattles.Clear();
        var query = (HistorySearchText ?? string.Empty).Trim().ToLowerInvariant();
        foreach (var row in _allBattles)
        {
            if (string.IsNullOrEmpty(query) || row.SearchBlob.Contains(query, StringComparison.Ordinal))
                FilteredBattles.Add(row);
        }
        OnPropertyChanged(nameof(IsHistoryEmpty));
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
        RefreshEventLogView();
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
                CopyMcpButtonText = "Copy Command";
            }
        }
        catch (Exception ex)
        {
            RecordEvent("error", "mcp", $"Clipboard copy failed: {ex.GetType().Name}");
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _dataService.Dispose();
    }
}
