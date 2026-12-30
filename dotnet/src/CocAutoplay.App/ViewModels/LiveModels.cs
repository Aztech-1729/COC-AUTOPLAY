using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace CocAutoplay.App.ViewModels;

public sealed class LiveAccountTileViewModel : ViewModelBase, IDisposable
{
    private static readonly IBrush OnlineBg = new SolidColorBrush(Color.Parse("#193FB968"));
    private static readonly IBrush OnlineBorder = new SolidColorBrush(Color.Parse("#443FB968"));
    private static readonly IBrush OnlineFg = new SolidColorBrush(Color.Parse("#6ED290"));
    private static readonly IBrush AttackBg = new SolidColorBrush(Color.Parse("#1FE0AC3A"));
    private static readonly IBrush AttackBorder = new SolidColorBrush(Color.Parse("#55E0AC3A"));
    private static readonly IBrush AttackFg = new SolidColorBrush(Color.Parse("#E8BC54"));
    private static readonly IBrush WarnBg = new SolidColorBrush(Color.Parse("#1FDC9A2E"));
    private static readonly IBrush WarnBorder = new SolidColorBrush(Color.Parse("#4DDC9A2E"));
    private static readonly IBrush WarnFg = new SolidColorBrush(Color.Parse("#E4B055"));
    private static readonly IBrush ErrBg = new SolidColorBrush(Color.Parse("#1FDB5B5B"));
    private static readonly IBrush ErrBorder = new SolidColorBrush(Color.Parse("#55DB5B5B"));
    private static readonly IBrush ErrFg = new SolidColorBrush(Color.Parse("#E78585"));
    private static readonly IBrush OfflineBg = new SolidColorBrush(Color.Parse("#1C1915"));
    private static readonly IBrush OfflineBorder = new SolidColorBrush(Color.Parse("#2E2924"));
    private static readonly IBrush OfflineFg = new SolidColorBrush(Color.Parse("#8C8277"));

    private bool _vmRunning;
    private int _vmPid = -1;
    private long _topHwnd;
    private long _bindHwnd;
    private bool _ownsLiveFrame = true;
    private bool _workerRunning;
    private string _botPhase = "IDLE";
    private int _townHall;
    private string _playerTag = string.Empty;
    private int _activeUpgrades;
    private int _totalAttacks;
    private int _attacksToday;
    private int _threeStarLast20;
    private int _last20Count;
    private double _avgDamageLast20;
    private long _goldBefore;
    private long _elixirBefore;
    private long _darkBefore;
    private string _lastRaidSummary = "No raids yet";
    private string _lastRaidTime = "—";
    private string _heroesCompact = "No village snapshot";
    private string _upgradableSummary = "—";
    private string _nextUpgradeLine = "No active timers";
    private string _sidebarNextShort = "Idle";
    private string _exportAgeLine = "—";
    private string _activeBreakdownLabel = "0 active";
    private string _overflowTimersNote = string.Empty;
    private int _issueCount;
    private Bitmap? _liveFrame;
    private string _streamMeta = "Standby";
    private string _instanceDir = string.Empty;

    public ObservableCollection<ActiveUpgradeRowViewModel> ActiveUpgradeRows { get; } = [];

    public required int FarmNumber { get; init; }
    public required int LdPlayerIndex { get; init; }
    public required string AccountName { get; init; }
    public required string Serial { get; init; }

    public RelayCommand? LaunchVmCommand { get; init; }
    public RelayCommand? QuitVmCommand { get; init; }
    public RelayCommand? StartBotCommand { get; init; }
    public RelayCommand? RunOneAttackCommand { get; init; }
    public RelayCommand? StopBotCommand { get; init; }
    public RelayCommand? SnapshotCommand { get; init; }
    public RelayCommand? ViewLogsCommand { get; init; }
    public RelayCommand? OpenFolderCommand { get; init; }

    public string InstanceDir { get => _instanceDir; set => SetProperty(ref _instanceDir, value); }
    public string TitleLine => $"{AccountName}";
    public string SubMeta => TownHall > 0
        ? $"Farm {FarmNumber} • TH{TownHall}{(string.IsNullOrEmpty(PlayerTag) ? "" : $" • {PlayerTag}")}"
        : $"Farm {FarmNumber} • idx {LdPlayerIndex}";
    public string ThBadge => TownHall > 0 ? $"TH{TownHall}" : "TH?";

    public bool VmRunning
    {
        get => _vmRunning;
        set
        {
            if (SetProperty(ref _vmRunning, value))
            {
                OnPropertyChanged(nameof(VmBadgeText));
                OnPropertyChanged(nameof(VmBadgeBg));
                OnPropertyChanged(nameof(VmBadgeBorder));
                OnPropertyChanged(nameof(VmBadgeFg));
                OnPropertyChanged(nameof(VmActionLabel));
                OnPropertyChanged(nameof(ShowOfflinePlaceholder));
                OnPropertyChanged(nameof(CardBorderBrush));
                LaunchVmCommand?.RaiseCanExecuteChanged();
                QuitVmCommand?.RaiseCanExecuteChanged();
                SnapshotCommand?.RaiseCanExecuteChanged();
            }
        }
    }

    public int VmPid { get => _vmPid; set => SetProperty(ref _vmPid, value); }
    public long TopHwnd { get => _topHwnd; set => SetProperty(ref _topHwnd, value); }
    public long BindHwnd { get => _bindHwnd; set => SetProperty(ref _bindHwnd, value); }

    public bool WorkerRunning
    {
        get => _workerRunning;
        set
        {
            if (SetProperty(ref _workerRunning, value))
            {
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(StatusBg));
                OnPropertyChanged(nameof(StatusBorder));
                OnPropertyChanged(nameof(StatusFg));
                OnPropertyChanged(nameof(CardBorderBrush));
                StartBotCommand?.RaiseCanExecuteChanged();
                RunOneAttackCommand?.RaiseCanExecuteChanged();
                StopBotCommand?.RaiseCanExecuteChanged();
            }
        }
    }

    public string BotPhase
    {
        get => _botPhase;
        set
        {
            if (SetProperty(ref _botPhase, value))
            {
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(StatusBg));
                OnPropertyChanged(nameof(StatusBorder));
                OnPropertyChanged(nameof(StatusFg));
                OnPropertyChanged(nameof(CardBorderBrush));
            }
        }
    }

    public int TownHall
    {
        get => _townHall;
        set
        {
            if (SetProperty(ref _townHall, value))
            {
                OnPropertyChanged(nameof(SubMeta));
                OnPropertyChanged(nameof(ThBadge));
            }
        }
    }

    public string PlayerTag
    {
        get => _playerTag;
        set
        {
            if (SetProperty(ref _playerTag, value))
                OnPropertyChanged(nameof(SubMeta));
        }
    }

    public int ActiveUpgrades
    {
        get => _activeUpgrades;
        set
        {
            if (SetProperty(ref _activeUpgrades, value))
                OnPropertyChanged(nameof(UpgradesCompact));
        }
    }

    public int TotalAttacks
    {
        get => _totalAttacks;
        set
        {
            if (SetProperty(ref _totalAttacks, value))
                OnPropertyChanged(nameof(AttacksCompact));
        }
    }

    public int AttacksToday
    {
        get => _attacksToday;
        set
        {
            if (SetProperty(ref _attacksToday, value))
                OnPropertyChanged(nameof(AttacksCompact));
        }
    }

    public int ThreeStarLast20 { get => _threeStarLast20; set => SetProperty(ref _threeStarLast20, value); }
    public int Last20Count { get => _last20Count; set => SetProperty(ref _last20Count, value); }
    public double AvgDamageLast20 { get => _avgDamageLast20; set => SetProperty(ref _avgDamageLast20, value); }
    public long GoldBefore { get => _goldBefore; set { if (SetProperty(ref _goldBefore, value)) OnPropertyChanged(nameof(StoragesCompact)); } }
    public long ElixirBefore { get => _elixirBefore; set { if (SetProperty(ref _elixirBefore, value)) OnPropertyChanged(nameof(StoragesCompact)); } }
    public long DarkBefore { get => _darkBefore; set { if (SetProperty(ref _darkBefore, value)) OnPropertyChanged(nameof(StoragesCompact)); } }
    public string LastRaidSummary { get => _lastRaidSummary; set => SetProperty(ref _lastRaidSummary, value); }
    public string LastRaidTime { get => _lastRaidTime; set => SetProperty(ref _lastRaidTime, value); }
    public string HeroesCompact { get => _heroesCompact; set => SetProperty(ref _heroesCompact, value); }
    public string UpgradableSummary { get => _upgradableSummary; set => SetProperty(ref _upgradableSummary, value); }
    public string NextUpgradeLine { get => _nextUpgradeLine; set => SetProperty(ref _nextUpgradeLine, value); }
    public string SidebarNextShort { get => _sidebarNextShort; set => SetProperty(ref _sidebarNextShort, value); }
    public string ExportAgeLine { get => _exportAgeLine; set => SetProperty(ref _exportAgeLine, value); }
    public string ActiveBreakdownLabel { get => _activeBreakdownLabel; set => SetProperty(ref _activeBreakdownLabel, value); }
    public string OverflowTimersNote { get => _overflowTimersNote; set => SetProperty(ref _overflowTimersNote, value); }
    public bool HasOverflowTimers => !string.IsNullOrEmpty(_overflowTimersNote);
    public int IssueCount { get => _issueCount; set { if (SetProperty(ref _issueCount, value)) OnPropertyChanged(nameof(HasIssues)); } }
    public bool HasActiveUpgradeRows => ActiveUpgradeRows.Count > 0;
    public bool HasNoActiveUpgradeRows => ActiveUpgradeRows.Count == 0;
    public string TotalTimersBadge => ActiveUpgradeRows.Count == 1 ? "1 timer" : $"{ActiveUpgradeRows.Count} timers";

    public void NotifyUpgradeRowsChanged()
    {
        var nonHelper = ActiveUpgradeRows.Count(static r => !r.IsHelperCooldown);
        var helpers = ActiveUpgradeRows.Count(static r => r.IsHelperCooldown);
        ActiveBreakdownLabel = helpers > 0 ? $"{nonHelper} active · {helpers} helper" : $"{nonHelper} active";
        OverflowTimersNote = ActiveUpgradeRows.Count > 5 ? $"+{ActiveUpgradeRows.Count - 5} more below (scroll)" : string.Empty;
        OnPropertyChanged(nameof(HasActiveUpgradeRows));
        OnPropertyChanged(nameof(HasNoActiveUpgradeRows));
        OnPropertyChanged(nameof(TotalTimersBadge));
        OnPropertyChanged(nameof(UpgradesCompact));
        OnPropertyChanged(nameof(HasOverflowTimers));
    }

    public void TickUpgrades(DateTimeOffset nowUtc)
    {
        ActiveUpgradeRowViewModel? soonest = null;
        foreach (var row in ActiveUpgradeRows)
        {
            row.Tick(nowUtc);
            if (!row.IsHelperCooldown && !row.IsDone && (soonest is null || row.EndUtc < soonest.EndUtc))
                soonest = row;
        }

        if (soonest is not null)
        {
            NextUpgradeLine = $"Next: {LiveTelemetryServiceShort(soonest.Name)} {soonest.CurrentLevel}→{soonest.TargetLevel} · {soonest.RemainingDisplay}";
            SidebarNextShort = $"{LiveTelemetryServiceShort(soonest.Name)} {soonest.RemainingDisplay}";
        }
        else if (ActiveUpgradeRows.Any(static r => r.IsDone && !r.IsHelperCooldown))
        {
            NextUpgradeLine = "Upgrade finished — builder ready";
            SidebarNextShort = "Ready";
        }
        else
        {
            NextUpgradeLine = "No active timers";
            SidebarNextShort = "No timers";
        }
    }

    private static string LiveTelemetryServiceShort(string name) => name switch
    {
        "Barbarian King" => "King",
        "Archer Queen" => "Queen",
        "Grand Warden" => "Warden",
        "Royal Champion" => "RC",
        "Minion Prince" => "MP",
        "Squad Barracks" => "Squad Bks",
        "Builder's Apprentice" => "Apprentice",
        _ => name
    };
    public bool HasIssues => _issueCount > 0;
    public string StreamMeta { get => _streamMeta; set => SetProperty(ref _streamMeta, value); }

    public void SetPooledLiveFrame(Bitmap? nextFrame)
    {
        // Pooled WriteableBitmap is owned & disposed by NativeWindowCapture (zero GC churn at 60 FPS).
        if (ReferenceEquals(_liveFrame, nextFrame))
        {
            OnPropertyChanged(nameof(LiveFrame));
            return;
        }
        var old = _liveFrame;
        var disposeOld = _ownsLiveFrame && old is not null;
        _ownsLiveFrame = false;
        _liveFrame = nextFrame;
        OnPropertyChanged(nameof(LiveFrame));
        OnPropertyChanged(nameof(HasLiveFrame));
        OnPropertyChanged(nameof(ShowOfflinePlaceholder));
        if (disposeOld)
            old!.Dispose();
    }

    public Bitmap? LiveFrame
    {
        get => _liveFrame;
        set
        {
            if (ReferenceEquals(_liveFrame, value))
                return;
            var old = _liveFrame;
            var disposeOld = _ownsLiveFrame && old is not null;
            _ownsLiveFrame = true;
            _liveFrame = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasLiveFrame));
            OnPropertyChanged(nameof(ShowOfflinePlaceholder));
            if (disposeOld)
                old!.Dispose();
        }
    }

    public bool HasLiveFrame => _liveFrame is not null;
    public bool ShowOfflinePlaceholder => _liveFrame is null;

    public string VmBadgeText => VmRunning ? (VmPid > 0 ? $"VM LIVE ({VmPid})" : "VM LIVE") : "VM OFFLINE";
    public IBrush VmBadgeBg => VmRunning ? OnlineBg : OfflineBg;
    public IBrush VmBadgeBorder => VmRunning ? OnlineBorder : OfflineBorder;
    public IBrush VmBadgeFg => VmRunning ? OnlineFg : OfflineFg;
    public string VmActionLabel => VmRunning ? "Quit VM" : "Launch VM";

    public string StatusText => WorkerRunning
        ? BotPhase
        : VmRunning ? "ONLINE" : "OFFLINE";

    public IBrush StatusBg => StatusText switch
    {
        "ATTACKING" or "STARTING" => AttackBg,
        "SCOUTING" or "LOADING" or "UPGRADING" => WarnBg,
        "ERROR" => ErrBg,
        "ONLINE" => OnlineBg,
        _ => OfflineBg
    };

    public IBrush StatusBorder => StatusText switch
    {
        "ATTACKING" or "STARTING" => AttackBorder,
        "SCOUTING" or "LOADING" or "UPGRADING" => WarnBorder,
        "ERROR" => ErrBorder,
        "ONLINE" => OnlineBorder,
        _ => OfflineBorder
    };

    public IBrush StatusFg => StatusText switch
    {
        "ATTACKING" or "STARTING" => AttackFg,
        "SCOUTING" or "LOADING" or "UPGRADING" => WarnFg,
        "ERROR" => ErrFg,
        "ONLINE" => OnlineFg,
        _ => OfflineFg
    };

    public IBrush CardBorderBrush => StatusText switch
    {
        "ATTACKING" => AttackBorder,
        "ERROR" => ErrBorder,
        "ONLINE" or "SCOUTING" or "UPGRADING" => OnlineBorder,
        _ => OfflineBorder
    };

    public string AttacksCompact => $"{TotalAttacks} ({AttacksToday} today)";
    public string StoragesCompact => (GoldBefore > 0 || ElixirBefore > 0 || DarkBefore > 0)
        ? $"{FarmCardViewModel.FormatLootCompact(GoldBefore)} G • {FarmCardViewModel.FormatLootCompact(ElixirBefore)} E • {FarmCardViewModel.FormatLootCompact(DarkBefore)} D"
        : "No storage snapshot";
    public string UpgradesCompact => ActiveUpgradeRows.Count > 0 ? ActiveBreakdownLabel : $"{ActiveUpgrades} active";

    public void Dispose()
    {
        var frame = _liveFrame;
        var owns = _ownsLiveFrame;
        _liveFrame = null;
        if (owns)
            frame?.Dispose();
    }
}

public sealed class DiagnosticIssueViewModel
{
    private static readonly IBrush ErrBg = new SolidColorBrush(Color.Parse("#1FDB5B5B"));
    private static readonly IBrush ErrBorder = new SolidColorBrush(Color.Parse("#55DB5B5B"));
    private static readonly IBrush ErrFg = new SolidColorBrush(Color.Parse("#E78585"));
    private static readonly IBrush WarnBg = new SolidColorBrush(Color.Parse("#1FDC9A2E"));
    private static readonly IBrush WarnBorder = new SolidColorBrush(Color.Parse("#4DDC9A2E"));
    private static readonly IBrush WarnFg = new SolidColorBrush(Color.Parse("#E4B055"));
    private static readonly IBrush InfoBg = new SolidColorBrush(Color.Parse("#1E1B17"));
    private static readonly IBrush InfoBorder = new SolidColorBrush(Color.Parse("#36312B"));
    private static readonly IBrush InfoFg = new SolidColorBrush(Color.Parse("#B5ABA0"));

    public required string Severity { get; init; }
    public required string AccountName { get; init; }
    public required int FarmNumber { get; init; }
    public required string Title { get; init; }
    public required string Detail { get; init; }
    public required string ActionHint { get; init; }
    public RelayCommand? InspectCommand { get; init; }

    public IBrush BadgeBg => Severity switch { "ERROR" => ErrBg, "WARN" => WarnBg, _ => InfoBg };
    public IBrush BadgeBorder => Severity switch { "ERROR" => ErrBorder, "WARN" => WarnBorder, _ => InfoBorder };
    public IBrush BadgeFg => Severity switch { "ERROR" => ErrFg, "WARN" => WarnFg, _ => InfoFg };
}

public sealed class ConsoleLogRowViewModel
{
    private static readonly IBrush ErrBg = new SolidColorBrush(Color.Parse("#26FB7185"));
    private static readonly IBrush ErrFg = new SolidColorBrush(Color.Parse("#FDA4AF"));
    private static readonly IBrush WarnBg = new SolidColorBrush(Color.Parse("#26FBBF24"));
    private static readonly IBrush WarnFg = new SolidColorBrush(Color.Parse("#FCD34D"));
    private static readonly IBrush AtkBg = new SolidColorBrush(Color.Parse("#2434D399"));
    private static readonly IBrush AtkFg = new SolidColorBrush(Color.Parse("#6EE7B7"));
    private static readonly IBrush InfoBg = new SolidColorBrush(Color.Parse("#2238BDF8"));
    private static readonly IBrush InfoFg = new SolidColorBrush(Color.Parse("#7DD3FC"));

    public required string TimeDisplay { get; init; }
    public required string Account { get; init; }
    public required string Level { get; init; }
    public required string Message { get; init; }
    public string SearchBlob => $"{Account} {Level} {Message}".ToLowerInvariant();

    public IBrush LevelBg => Level switch { "ERROR" => ErrBg, "WARN" => WarnBg, "ATTACK" => AtkBg, _ => InfoBg };
    public IBrush LevelFg => Level switch { "ERROR" => ErrFg, "WARN" => WarnFg, "ATTACK" => AtkFg, _ => InfoFg };
}
