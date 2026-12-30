using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CocAutoplay.App.Services;
using CocAutoplay.Core;

namespace CocAutoplay.App.ViewModels;

public sealed class HeroCardViewModel : ViewModelBase
{
    private static readonly IBrush ReadyBg = new SolidColorBrush(Color.Parse("#193FB968"));
    private static readonly IBrush ReadyBorder = new SolidColorBrush(Color.Parse("#443FB968"));
    private static readonly IBrush ReadyFg = new SolidColorBrush(Color.Parse("#6ED290"));
    private static readonly IBrush UpgBg = new SolidColorBrush(Color.Parse("#1F8E6EE6"));
    private static readonly IBrush UpgBorder = new SolidColorBrush(Color.Parse("#558E6EE6"));
    private static readonly IBrush UpgFg = new SolidColorBrush(Color.Parse("#C5B1F5"));
    private static readonly IBrush MutedBg = new SolidColorBrush(Color.Parse("#171512"));
    private static readonly IBrush MutedBorder = new SolidColorBrush(Color.Parse("#26231F"));
    private static readonly IBrush MutedFg = new SolidColorBrush(Color.Parse("#7D746A"));
    private static readonly IBrush CardIdleBg = new SolidColorBrush(Color.Parse("#12100E"));
    private static readonly IBrush CardActiveBg = new SolidColorBrush(Color.Parse("#18151B"));

    private string _remainingDisplay = string.Empty;
    private double _progressPercent;
    private bool _isDone;

    public int DataId { get; init; }
    public required string ShortName { get; init; }
    public required string FullName { get; init; }
    public required int Level { get; init; }
    public required bool IsPresent { get; init; }
    public required bool IsLocked { get; init; }
    public required bool IsUpgrading { get; init; }
    public Bitmap? PortraitImage { get; init; }
    public string Monogram { get; init; } = string.Empty;
    public ActiveUpgradeRowViewModel? LinkedUpgrade { get; init; }
    public DateTimeOffset? FallbackExportUtc { get; init; }
    public DateTimeOffset? FallbackEndUtc { get; init; }
    public double FallbackDurationSeconds { get; init; }

    public bool HasPortraitImage => PortraitImage is not null;
    public bool ShowMonogramFallback => PortraitImage is null;
    public string DisplayMonogram => !string.IsNullOrWhiteSpace(Monogram) ? Monogram : CharacterRosterService.BuildMonogram(FullName);
    public string SubCaption => IsUpgrading ? RemainingDisplay : IsPresent ? "Ready for battle" : IsLocked ? "Unlocks at TH13" : "Not unlocked";
    public string AccessibilityName => IsPresent
        ? string.Create(CultureInfo.InvariantCulture, $"{FullName}, Level {Level}, {StatusText}")
        : $"{FullName}, {StatusText}";
    public string TooltipText => IsUpgrading
        ? string.Create(CultureInfo.InvariantCulture, $"{FullName} · Lv.{Level} · {RemainingDisplay}")
        : IsPresent
            ? string.Create(CultureInfo.InvariantCulture, $"{FullName} · Lv.{Level} · Ready")
            : IsLocked
                ? $"{FullName} · Unlocks at TH13"
                : $"{FullName} · Not unlocked";

    public string LevelDisplay => IsPresent ? string.Create(CultureInfo.InvariantCulture, $"Lv.{Level}") : IsLocked ? "TH13" : "—";
    public string StatusText => IsUpgrading
        ? (_isDone ? "DONE!" : "UPGRADING ↑")
        : IsPresent
            ? "READY"
            : IsLocked
                ? "LOCKED"
                : "N/A";

    public IBrush StatusBg => IsUpgrading ? (_isDone ? ReadyBg : UpgBg) : IsPresent ? ReadyBg : MutedBg;
    public IBrush StatusBorder => IsUpgrading ? (_isDone ? ReadyBorder : UpgBorder) : IsPresent ? ReadyBorder : MutedBorder;
    public IBrush StatusFg => IsUpgrading ? (_isDone ? ReadyFg : UpgFg) : IsPresent ? ReadyFg : MutedFg;
    public IBrush CardBg => IsUpgrading && !_isDone ? CardActiveBg : CardIdleBg;
    public IBrush CardBorder => IsUpgrading && !_isDone ? UpgBorder : MutedBorder;
    public IBrush ProgressBrush => _isDone ? ReadyFg : UpgFg;
    public bool HasProgress => IsUpgrading;

    public string RemainingDisplay
    {
        get => _remainingDisplay;
        private set => SetProperty(ref _remainingDisplay, value);
    }

    public double ProgressPercent
    {
        get => _progressPercent;
        private set => SetProperty(ref _progressPercent, value);
    }

    public void SyncTick(DateTimeOffset nowUtc)
    {
        if (!IsUpgrading)
            return;

        if (LinkedUpgrade is { } linked)
        {
            RemainingDisplay = linked.RemainingDisplay;
            ProgressPercent = linked.ProgressPercent;
            if (SetProperty(ref _isDone, linked.IsDone, nameof(IsDone)))
                RaiseStatusBrushes();
            return;
        }

        if (FallbackEndUtc is not { } endUtc)
            return;

        var remaining = endUtc - nowUtc;
        if (remaining <= TimeSpan.Zero)
        {
            RemainingDisplay = "DONE!";
            ProgressPercent = 100.0;
            if (SetProperty(ref _isDone, true, nameof(IsDone)))
                RaiseStatusBrushes();
            return;
        }

        if (SetProperty(ref _isDone, false, nameof(IsDone)))
            RaiseStatusBrushes();

        RemainingDisplay = ActiveUpgradeRowViewModel.FormatLiveCountdown(remaining);
        var exportUtc = FallbackExportUtc ?? endUtc;
        var totalSec = Math.Max(1.0, FallbackDurationSeconds);
        var elapsed = Math.Max(0.0, (nowUtc - exportUtc).TotalSeconds);
        ProgressPercent = Math.Clamp((elapsed / totalSec) * 100.0, 2.0, 99.5);
    }

    public bool IsDone => _isDone;

    private void RaiseStatusBrushes()
    {
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(StatusBg));
        OnPropertyChanged(nameof(StatusBorder));
        OnPropertyChanged(nameof(StatusFg));
        OnPropertyChanged(nameof(CardBg));
        OnPropertyChanged(nameof(CardBorder));
        OnPropertyChanged(nameof(ProgressBrush));
        OnPropertyChanged(nameof(SubCaption));
        OnPropertyChanged(nameof(AccessibilityName));
        OnPropertyChanged(nameof(TooltipText));
    }
}

public sealed class RosterTileViewModel : ViewModelBase
{
    private static readonly IBrush TileIdleBg = new SolidColorBrush(Color.Parse("#12100E"));
    private static readonly IBrush TileEpicBg = new SolidColorBrush(Color.Parse("#17131E"));
    private static readonly IBrush TileUpgBg = new SolidColorBrush(Color.Parse("#191522"));
    private static readonly IBrush TileHeroBg = new SolidColorBrush(Color.Parse("#181510"));
    private static readonly IBrush BorderIdle = new SolidColorBrush(Color.Parse("#2B2620"));
    private static readonly IBrush BorderEpic = new SolidColorBrush(Color.Parse("#6B4FA0"));
    private static readonly IBrush BorderMax = new SolidColorBrush(Color.Parse("#B88B2E"));
    private static readonly IBrush BorderUpg = new SolidColorBrush(Color.Parse("#8E6EE6"));
    private static readonly IBrush BorderHero = new SolidColorBrush(Color.Parse("#6D572A"));

    private static readonly IBrush LevelBgIdle = new SolidColorBrush(Color.Parse("#E6141210"));
    private static readonly IBrush LevelBgMax = new SolidColorBrush(Color.Parse("#E62A2010"));
    private static readonly IBrush LevelBgUpg = new SolidColorBrush(Color.Parse("#E6241B36"));
    private static readonly IBrush LevelFgIdle = new SolidColorBrush(Color.Parse("#EDE8E0"));
    private static readonly IBrush LevelFgMax = new SolidColorBrush(Color.Parse("#E8BC54"));
    private static readonly IBrush LevelFgUpg = new SolidColorBrush(Color.Parse("#C5B1F5"));

    private static readonly IBrush AccentElixir = new SolidColorBrush(Color.Parse("#DF9FE8"));
    private static readonly IBrush AccentDark = new SolidColorBrush(Color.Parse("#B8A2F0"));
    private static readonly IBrush AccentSquad = new SolidColorBrush(Color.Parse("#E0AC3A"));
    private static readonly IBrush AccentSpell = new SolidColorBrush(Color.Parse("#7BB7DF"));
    private static readonly IBrush AccentSiege = new SolidColorBrush(Color.Parse("#E4B055"));
    private static readonly IBrush AccentPet = new SolidColorBrush(Color.Parse("#6ED290"));
    private static readonly IBrush AccentBuilder = new SolidColorBrush(Color.Parse("#82B8D9"));
    private static readonly IBrush AccentEpic = new SolidColorBrush(Color.Parse("#C5A3F7"));
    private static readonly IBrush AccentCommon = new SolidColorBrush(Color.Parse("#B5ABA0"));

    private static readonly IBrush WellIdle = new SolidColorBrush(Color.Parse("#0D0B09"));
    private static readonly IBrush WellEpic = new SolidColorBrush(Color.Parse("#140F1C"));
    private static readonly IBrush WellBuilder = new SolidColorBrush(Color.Parse("#0D1216"));
    private static readonly IBrush DoneFg = new SolidColorBrush(Color.Parse("#6ED290"));

    private string _remainingDisplay = string.Empty;
    private double _progressPercent;
    private bool _isDone;

    public required int DataId { get; init; }
    public required string Name { get; init; }
    public required string ShortName { get; init; }
    public required RosterCategory Category { get; init; }
    public required string SpriteCategory { get; init; }
    public required int Level { get; init; }
    public required int MaxLevel { get; init; }
    public required bool IsEpic { get; init; }
    public required bool IsUpgrading { get; init; }
    public required bool IsGoblinExtra { get; init; }
    public required string Monogram { get; init; }
    public required string SubGroup { get; init; }
    public required Bitmap? PortraitImage { get; init; }
    public ActiveUpgradeRowViewModel? LinkedUpgrade { get; init; }
    public DateTimeOffset? FallbackExportUtc { get; init; }
    public DateTimeOffset? FallbackEndUtc { get; init; }
    public double FallbackDurationSeconds { get; init; }

    public bool HasPortraitImage => PortraitImage is not null;
    public bool ShowMonogramFallback => PortraitImage is null;
    public bool IsMaxed => MaxLevel > 0 && Level >= MaxLevel;
    public bool IsBuilderHero => Category == RosterCategory.BuilderHero;
    public bool ShowActiveUpgrade => IsUpgrading && !_isDone;
    public bool ShowDoneBadge => IsUpgrading && _isDone;
    public bool ShowRarityPip => IsEpic && !IsUpgrading;
    public bool ShowRoleTag => Category == RosterCategory.BuilderHero && !IsUpgrading;
    public string RoleTagText => "HERO";

    public string LevelBadgeText => IsMaxed
        ? string.Create(CultureInfo.InvariantCulture, $"MAX {Level}")
        : string.Create(CultureInfo.InvariantCulture, $"Lv.{Level}");

    public IBrush TileBg => ShowActiveUpgrade ? TileUpgBg : IsEpic ? TileEpicBg : IsBuilderHero ? TileHeroBg : TileIdleBg;
    public IBrush TileBorderBrush => ShowActiveUpgrade ? BorderUpg : IsMaxed ? BorderMax : IsEpic ? BorderEpic : IsBuilderHero ? BorderHero : BorderIdle;
    public IBrush PortraitWellBg => IsEpic ? WellEpic : Category is RosterCategory.BuilderHero or RosterCategory.BuilderTroop ? WellBuilder : WellIdle;
    public IBrush LevelBadgeBg => ShowActiveUpgrade ? LevelBgUpg : IsMaxed ? LevelBgMax : LevelBgIdle;
    public IBrush LevelBadgeBorder => ShowActiveUpgrade ? BorderUpg : IsMaxed ? BorderMax : BorderIdle;
    public IBrush LevelBadgeFg => ShowActiveUpgrade ? LevelFgUpg : IsMaxed ? LevelFgMax : LevelFgIdle;
    public IBrush ProgressBrush => _isDone ? DoneFg : AccentDark;

    public IBrush AccentFg => Category switch
    {
        RosterCategory.HomeTroop => SubGroup switch
        {
            "Dark" => AccentDark,
            "Squad" => AccentSquad,
            _ => AccentElixir
        },
        RosterCategory.Spell => SubGroup == "Dark" ? AccentDark : AccentSpell,
        RosterCategory.SiegeMachine => AccentSiege,
        RosterCategory.Pet => AccentPet,
        RosterCategory.Equipment => IsEpic ? AccentEpic : AccentCommon,
        RosterCategory.BuilderHero => AccentSquad,
        RosterCategory.BuilderTroop => AccentBuilder,
        _ => AccentSquad
    };

    public string RemainingDisplay
    {
        get => _remainingDisplay;
        private set
        {
            if (SetProperty(ref _remainingDisplay, value))
                OnPropertyChanged(nameof(TooltipText));
        }
    }

    public double ProgressPercent
    {
        get => _progressPercent;
        private set => SetProperty(ref _progressPercent, value);
    }

    public string AccessibilityName
    {
        get
        {
            var levelText = MaxLevel > 0
                ? string.Create(CultureInfo.InvariantCulture, $"Level {Level}/{MaxLevel}")
                : string.Create(CultureInfo.InvariantCulture, $"Level {Level}");
            var state = ShowActiveUpgrade
                ? $", Upgrading {RemainingDisplay}"
                : ShowDoneBadge ? ", Upgrade complete" : IsMaxed ? ", Maxed" : string.Empty;
            var rarity = IsEpic ? ", Epic" : string.Empty;
            return $"{Name}, {levelText}{rarity}{state}";
        }
    }

    public string TooltipText
    {
        get
        {
            var levelText = MaxLevel > 0
                ? string.Create(CultureInfo.InvariantCulture, $"Lv.{Level}/{MaxLevel}")
                : string.Create(CultureInfo.InvariantCulture, $"Lv.{Level}");
            var meta = string.IsNullOrWhiteSpace(SubGroup) ? levelText : $"{SubGroup} · {levelText}";
            if (ShowActiveUpgrade && !string.IsNullOrEmpty(RemainingDisplay))
                return $"{Name} ({meta}) · Upgrading {RemainingDisplay}";
            if (ShowDoneBadge)
                return $"{Name} ({meta}) · DONE!";
            if (IsGoblinExtra)
                return $"{Name} ({meta}) · Goblin Worker";
            return $"{Name} ({meta})";
        }
    }

    public void SyncTick(DateTimeOffset nowUtc)
    {
        if (!IsUpgrading)
            return;

        if (LinkedUpgrade is { } linked)
        {
            RemainingDisplay = linked.RemainingDisplay;
            ProgressPercent = linked.ProgressPercent;
            if (SetProperty(ref _isDone, linked.IsDone))
                RaiseStateBrushes();
            return;
        }

        if (FallbackEndUtc is not { } endUtc)
            return;

        var remaining = endUtc - nowUtc;
        if (remaining <= TimeSpan.Zero)
        {
            RemainingDisplay = "DONE!";
            ProgressPercent = 100.0;
            if (SetProperty(ref _isDone, true))
                RaiseStateBrushes();
            return;
        }

        if (SetProperty(ref _isDone, false))
            RaiseStateBrushes();

        RemainingDisplay = ActiveUpgradeRowViewModel.FormatLiveCountdown(remaining);
        var exportUtc = FallbackExportUtc ?? endUtc;
        var totalSec = Math.Max(1.0, FallbackDurationSeconds);
        var elapsed = Math.Max(0.0, (nowUtc - exportUtc).TotalSeconds);
        ProgressPercent = Math.Clamp((elapsed / totalSec) * 100.0, 2.0, 99.5);
    }

    private void RaiseStateBrushes()
    {
        OnPropertyChanged(nameof(ShowActiveUpgrade));
        OnPropertyChanged(nameof(ShowDoneBadge));
        OnPropertyChanged(nameof(ShowRarityPip));
        OnPropertyChanged(nameof(ShowRoleTag));
        OnPropertyChanged(nameof(TileBg));
        OnPropertyChanged(nameof(TileBorderBrush));
        OnPropertyChanged(nameof(LevelBadgeBg));
        OnPropertyChanged(nameof(LevelBadgeBorder));
        OnPropertyChanged(nameof(LevelBadgeFg));
        OnPropertyChanged(nameof(ProgressBrush));
        OnPropertyChanged(nameof(AccessibilityName));
        OnPropertyChanged(nameof(TooltipText));
    }
}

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
    private bool _isSelected;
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
    private long _goldCap = 10_000_000;
    private long _elixirCap = 10_000_000;
    private long _darkCap = 200_000;
    private double _goldFillPercent;
    private double _elixirFillPercent;
    private double _darkFillPercent;
    private string _goldRatioText = "0 / 10,000,000";
    private string _elixirRatioText = "0 / 10,000,000";
    private string _darkRatioText = "0 / 200,000";
    private string _goldPercentText = "0%";
    private string _elixirPercentText = "0%";
    private string _darkPercentText = "0%";
    private bool _hasStorageSnapshot;
    private string _lastRaidSummary = "No raids yet";
    private string _lastRaidTime = "—";
    private string _heroesCompact = "No village snapshot";
    private string _upgradableSummary = "—";
    private string _nextUpgradeLine = "No active timers";
    private string _nextUpgradeTitleShort = "No active timers";
    private string _nextUpgradeCountdownShort = "—";
    private string _sidebarNextShort = "Idle";
    private string _exportAgeLine = "—";
    private string _activeBreakdownLabel = "0 active";
    private string _overflowTimersNote = string.Empty;
    private string _recentRaidsCaption = "No raids yet";
    private int _issueCount;
    private int _freeHeroesCount;
    private int _buildersBusyCount;
    private int _totalUpgradableCount;
    private string _upgradableDate = string.Empty;
    private bool _hasConfigSnapshot;
    private bool _upgradeEnabled;
    private bool _heroOnlyConfig;
    private int _searchMinDark;
    private IReadOnlyList<HeroStatusInfo> _heroes = [];
    private IReadOnlyList<CsvBattleEntry> _recentBattles = [];
    private AccountExtras? _extras;
    private Bitmap? _liveFrame;
    private string _streamMeta = "Standby";
    private string _instanceDir = string.Empty;

    private string _selectedRosterTab = "all";
    private int _builderHallLevel;
    private string _rosterCacheSignature = string.Empty;
    private RelayCommand? _selectRosterTabCommand;

    public ObservableCollection<ActiveUpgradeRowViewModel> ActiveUpgradeRows { get; } = [];
    public ObservableCollection<HeroCardViewModel> HeroCards { get; } = [];
    public ObservableCollection<RosterTileViewModel> HomeTroopTiles { get; } = [];
    public ObservableCollection<RosterTileViewModel> SpellTiles { get; } = [];
    public ObservableCollection<RosterTileViewModel> SiegeTiles { get; } = [];
    public ObservableCollection<RosterTileViewModel> PetTiles { get; } = [];
    public ObservableCollection<RosterTileViewModel> EquipmentTiles { get; } = [];
    public ObservableCollection<RosterTileViewModel> BuilderHeroTiles { get; } = [];
    public ObservableCollection<RosterTileViewModel> BuilderTroopTiles { get; } = [];
    public ObservableCollection<BattleRowViewModel> RecentRaidRows { get; } = [];
    public ObservableCollection<RaidBarViewModel> RecentRaidBars { get; } = [];
    public ObservableCollection<HelperBadgeViewModel> HelperBadges { get; } = [];
    public ObservableCollection<AccountAlertRowViewModel> AlertRows { get; } = [];
    public ObservableCollection<string> MagicItemsFull { get; } = [];

    public int HeroCardColumns => Math.Max(5, HeroCards.Count);
    public string HeroesSummaryBadge
    {
        get
        {
            var unlocked = HeroCards.Count(static h => h.IsPresent);
            var upgrading = HeroCards.Count(static h => h.IsUpgrading && !h.IsDone);
            return upgrading > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{unlocked} unlocked · {upgrading} upgrading")
                : string.Create(CultureInfo.InvariantCulture, $"{unlocked} unlocked");
        }
    }

    public string RosterCacheSignature
    {
        get => _rosterCacheSignature;
        set => _rosterCacheSignature = value;
    }

    public int BuilderHallLevel
    {
        get => _builderHallLevel;
        set
        {
            if (SetProperty(ref _builderHallLevel, value))
                OnPropertyChanged(nameof(BuilderRosterHeaderBadge));
        }
    }

    public string SelectedRosterTab
    {
        get => _selectedRosterTab;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? "all" : value.Trim().ToLowerInvariant();
            if (SetProperty(ref _selectedRosterTab, normalized))
                RaiseRosterTabProperties();
        }
    }

    public RelayCommand SelectRosterTabCommand => _selectRosterTabCommand ??= new RelayCommand(param =>
    {
        if (param is string tab)
            SelectedRosterTab = tab;
    });

    public bool IsRosterAllActive => _selectedRosterTab == "all";
    public bool IsRosterTroopsActive => _selectedRosterTab == "troops";
    public bool IsRosterSpellsActive => _selectedRosterTab == "spells";
    public bool IsRosterSiegesActive => _selectedRosterTab == "sieges";
    public bool IsRosterEquipmentActive => _selectedRosterTab == "equipment";
    public bool IsRosterPetsActive => _selectedRosterTab == "pets";
    public bool IsRosterBuilderActive => _selectedRosterTab == "builder";

    public int BuilderBaseRosterCount => BuilderHeroTiles.Count + BuilderTroopTiles.Count;
    public int TotalRosterArmyCount =>
        HomeTroopTiles.Count + SpellTiles.Count + SiegeTiles.Count +
        PetTiles.Count + EquipmentTiles.Count + BuilderBaseRosterCount;

    public string RosterAllTabLabel => string.Create(CultureInfo.InvariantCulture, $"All Army ({TotalRosterArmyCount})");
    public string RosterTroopsTabLabel => string.Create(CultureInfo.InvariantCulture, $"Troops ({HomeTroopTiles.Count})");
    public string RosterSpellsTabLabel => string.Create(CultureInfo.InvariantCulture, $"Spells ({SpellTiles.Count})");
    public string RosterSiegesTabLabel => string.Create(CultureInfo.InvariantCulture, $"Sieges ({SiegeTiles.Count})");
    public string RosterEquipmentTabLabel => string.Create(CultureInfo.InvariantCulture, $"Equipment ({EquipmentTiles.Count})");
    public string RosterPetsTabLabel => string.Create(CultureInfo.InvariantCulture, $"Pets ({PetTiles.Count})");
    public string RosterBuilderTabLabel => string.Create(CultureInfo.InvariantCulture, $"Builder Base ({BuilderBaseRosterCount})");
    public string RosterTotalBadgeText => string.Create(CultureInfo.InvariantCulture, $"{TotalRosterArmyCount} items");
    public string BuilderRosterHeaderBadge => BuilderHallLevel > 0
        ? string.Create(CultureInfo.InvariantCulture, $"BH{BuilderHallLevel} · {BuilderBaseRosterCount}")
        : string.Create(CultureInfo.InvariantCulture, $"{BuilderBaseRosterCount}");

    public bool HasHomeTroops => HomeTroopTiles.Count > 0;
    public bool HasNoHomeTroops => HomeTroopTiles.Count == 0;
    public bool HasSpells => SpellTiles.Count > 0;
    public bool HasNoSpells => SpellTiles.Count == 0;
    public bool HasSieges => SiegeTiles.Count > 0;
    public bool HasNoSieges => SiegeTiles.Count == 0;
    public bool HasPets => PetTiles.Count > 0;
    public bool HasNoPets => PetTiles.Count == 0;
    public bool HasEquipment => EquipmentTiles.Count > 0;
    public bool HasNoEquipment => EquipmentTiles.Count == 0;
    public bool HasBuilderHeroes => BuilderHeroTiles.Count > 0;
    public bool HasBuilderTroops => BuilderTroopTiles.Count > 0;
    public bool HasBuilderBaseRoster => BuilderBaseRosterCount > 0;
    public bool HasNoBuilderBaseRoster => BuilderBaseRosterCount == 0;
    public bool HasAnyRosterData => TotalRosterArmyCount > 0;
    public bool HasNoRosterData => TotalRosterArmyCount == 0;

    public bool ShowTroopsSection => HasHomeTroops ? (IsRosterAllActive || IsRosterTroopsActive) : IsRosterTroopsActive;
    public bool ShowSpellsSection => HasSpells ? (IsRosterAllActive || IsRosterSpellsActive) : IsRosterSpellsActive;
    public bool ShowSiegesSection => HasSieges ? (IsRosterAllActive || IsRosterSiegesActive) : IsRosterSiegesActive;
    public bool ShowPetsSection => HasPets ? (IsRosterAllActive || IsRosterPetsActive) : IsRosterPetsActive;
    public bool ShowEquipmentSection => HasEquipment ? (IsRosterAllActive || IsRosterEquipmentActive) : IsRosterEquipmentActive;
    public bool ShowBuilderSection => HasBuilderBaseRoster ? (IsRosterAllActive || IsRosterBuilderActive) : IsRosterBuilderActive;

    public void NotifyRosterChanged()
    {
        OnPropertyChanged(nameof(HeroCardColumns));
        OnPropertyChanged(nameof(HeroesSummaryBadge));
        OnPropertyChanged(nameof(BuilderBaseRosterCount));
        OnPropertyChanged(nameof(TotalRosterArmyCount));
        OnPropertyChanged(nameof(RosterAllTabLabel));
        OnPropertyChanged(nameof(RosterTroopsTabLabel));
        OnPropertyChanged(nameof(RosterSpellsTabLabel));
        OnPropertyChanged(nameof(RosterSiegesTabLabel));
        OnPropertyChanged(nameof(RosterEquipmentTabLabel));
        OnPropertyChanged(nameof(RosterPetsTabLabel));
        OnPropertyChanged(nameof(RosterBuilderTabLabel));
        OnPropertyChanged(nameof(RosterTotalBadgeText));
        OnPropertyChanged(nameof(BuilderRosterHeaderBadge));
        OnPropertyChanged(nameof(HasHomeTroops));
        OnPropertyChanged(nameof(HasNoHomeTroops));
        OnPropertyChanged(nameof(HasSpells));
        OnPropertyChanged(nameof(HasNoSpells));
        OnPropertyChanged(nameof(HasSieges));
        OnPropertyChanged(nameof(HasNoSieges));
        OnPropertyChanged(nameof(HasPets));
        OnPropertyChanged(nameof(HasNoPets));
        OnPropertyChanged(nameof(HasEquipment));
        OnPropertyChanged(nameof(HasNoEquipment));
        OnPropertyChanged(nameof(HasBuilderHeroes));
        OnPropertyChanged(nameof(HasBuilderTroops));
        OnPropertyChanged(nameof(HasBuilderBaseRoster));
        OnPropertyChanged(nameof(HasNoBuilderBaseRoster));
        OnPropertyChanged(nameof(HasAnyRosterData));
        OnPropertyChanged(nameof(HasNoRosterData));
        RaiseRosterTabProperties();
    }

    private void RaiseRosterTabProperties()
    {
        OnPropertyChanged(nameof(IsRosterAllActive));
        OnPropertyChanged(nameof(IsRosterTroopsActive));
        OnPropertyChanged(nameof(IsRosterSpellsActive));
        OnPropertyChanged(nameof(IsRosterSiegesActive));
        OnPropertyChanged(nameof(IsRosterEquipmentActive));
        OnPropertyChanged(nameof(IsRosterPetsActive));
        OnPropertyChanged(nameof(IsRosterBuilderActive));
        OnPropertyChanged(nameof(ShowTroopsSection));
        OnPropertyChanged(nameof(ShowSpellsSection));
        OnPropertyChanged(nameof(ShowSiegesSection));
        OnPropertyChanged(nameof(ShowPetsSection));
        OnPropertyChanged(nameof(ShowEquipmentSection));
        OnPropertyChanged(nameof(ShowBuilderSection));
    }

    public int LastSyncedBattleCount { get; set; } = -1;
    public DateTimeOffset? LastSyncedBattleTimestamp { get; set; }

    public required int FarmNumber { get; init; }
    public required int LdPlayerIndex { get; init; }
    public required string AccountName { get; init; }
    public required string Serial { get; init; }

    public RelayCommand? SelectCommand { get; init; }
    public RelayCommand? BackToOverviewCommand { get; init; }
    public RelayCommand? LaunchVmCommand { get; init; }
    public RelayCommand? QuitVmCommand { get; init; }
    public RelayCommand? StartBotCommand { get; init; }
    public RelayCommand? RunOneAttackCommand { get; init; }
    public RelayCommand? StopBotCommand { get; init; }
    public RelayCommand? SnapshotCommand { get; init; }
    public RelayCommand? ViewLogsCommand { get; init; }
    public RelayCommand? OpenFolderCommand { get; init; }

    public bool IsSelected { get => _isSelected; set => SetProperty(ref _isSelected, value); }
    public IReadOnlyList<HeroStatusInfo> Heroes { get => _heroes; set => SetProperty(ref _heroes, value); }
    public IReadOnlyList<CsvBattleEntry> RecentBattles { get => _recentBattles; set => SetProperty(ref _recentBattles, value); }
    public Bitmap? TownHallImage => TownHallAssetHelper.GetTownHallBitmap(TownHall);
    public bool HasTownHallImage => TownHallImage is not null;
    public bool ShowTownHallEmblemFallback => TownHallImage is null;

    public string InstanceDir { get => _instanceDir; set => SetProperty(ref _instanceDir, value); }
    public string TitleLine => $"{AccountName}";
    public string SubMeta => TownHall > 0
        ? $"Farm {FarmNumber} • TH{TownHall}{(string.IsNullOrEmpty(PlayerTag) ? "" : $" • {PlayerTag}")}"
        : $"Farm {FarmNumber} • idx {LdPlayerIndex}";
    public string DetailMeta => $"Farm {FarmNumber} • LDPlayer #{LdPlayerIndex} • {Serial}";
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
                OnPropertyChanged(nameof(RunOneAttackTooltip));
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
                OnPropertyChanged(nameof(RunOneAttackTooltip));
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
                OnPropertyChanged(nameof(TownHallImage));
                OnPropertyChanged(nameof(HasTownHallImage));
                OnPropertyChanged(nameof(ShowTownHallEmblemFallback));
                RecalculateStorageBars();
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
            {
                OnPropertyChanged(nameof(AttacksCompact));
                OnPropertyChanged(nameof(AttacksTotalText));
            }
        }
    }

    public int AttacksToday
    {
        get => _attacksToday;
        set
        {
            if (SetProperty(ref _attacksToday, value))
            {
                OnPropertyChanged(nameof(AttacksCompact));
                OnPropertyChanged(nameof(AttacksTodayDetailText));
            }
        }
    }

    public int ThreeStarLast20
    {
        get => _threeStarLast20;
        set
        {
            if (SetProperty(ref _threeStarLast20, value))
            {
                OnPropertyChanged(nameof(ThreeStarRateText));
                OnPropertyChanged(nameof(ThreeStarDetailText));
            }
        }
    }

    public int Last20Count
    {
        get => _last20Count;
        set
        {
            if (SetProperty(ref _last20Count, value))
            {
                OnPropertyChanged(nameof(ThreeStarRateText));
                OnPropertyChanged(nameof(ThreeStarDetailText));
            }
        }
    }

    public double AvgDamageLast20
    {
        get => _avgDamageLast20;
        set
        {
            if (SetProperty(ref _avgDamageLast20, value))
                OnPropertyChanged(nameof(AvgDamageText));
        }
    }

    public long GoldBefore
    {
        get => _goldBefore;
        set
        {
            if (SetProperty(ref _goldBefore, value))
            {
                OnPropertyChanged(nameof(StoragesCompact));
                RecalculateStorageBars();
            }
        }
    }

    public long ElixirBefore
    {
        get => _elixirBefore;
        set
        {
            if (SetProperty(ref _elixirBefore, value))
            {
                OnPropertyChanged(nameof(StoragesCompact));
                RecalculateStorageBars();
            }
        }
    }

    public long DarkBefore
    {
        get => _darkBefore;
        set
        {
            if (SetProperty(ref _darkBefore, value))
            {
                OnPropertyChanged(nameof(StoragesCompact));
                RecalculateStorageBars();
            }
        }
    }

    public long GoldCap { get => _goldCap; private set => SetProperty(ref _goldCap, value); }
    public long ElixirCap { get => _elixirCap; private set => SetProperty(ref _elixirCap, value); }
    public long DarkCap { get => _darkCap; private set => SetProperty(ref _darkCap, value); }
    public double GoldFillPercent { get => _goldFillPercent; private set => SetProperty(ref _goldFillPercent, value); }
    public double ElixirFillPercent { get => _elixirFillPercent; private set => SetProperty(ref _elixirFillPercent, value); }
    public double DarkFillPercent { get => _darkFillPercent; private set => SetProperty(ref _darkFillPercent, value); }
    public string GoldRatioText { get => _goldRatioText; private set => SetProperty(ref _goldRatioText, value); }
    public string ElixirRatioText { get => _elixirRatioText; private set => SetProperty(ref _elixirRatioText, value); }
    public string DarkRatioText { get => _darkRatioText; private set => SetProperty(ref _darkRatioText, value); }
    public string GoldPercentText { get => _goldPercentText; private set => SetProperty(ref _goldPercentText, value); }
    public string ElixirPercentText { get => _elixirPercentText; private set => SetProperty(ref _elixirPercentText, value); }
    public string DarkPercentText { get => _darkPercentText; private set => SetProperty(ref _darkPercentText, value); }
    public bool HasStorageSnapshot { get => _hasStorageSnapshot; private set => SetProperty(ref _hasStorageSnapshot, value); }

    public string ThreeStarRateText => Last20Count > 0
        ? $"{Math.Round(100.0 * ThreeStarLast20 / Last20Count).ToString("0", CultureInfo.InvariantCulture)}%"
        : "—";
    public string ThreeStarDetailText => Last20Count > 0
        ? $"{ThreeStarLast20}/{Last20Count} recent raids"
        : "No raid sample";
    public string AvgDamageText => Last20Count > 0
        ? $"{AvgDamageLast20.ToString("0", CultureInfo.InvariantCulture)}%"
        : "—";
    public string AttacksTotalText => TotalAttacks.ToString("N0", CultureInfo.InvariantCulture);
    public string AttacksTodayDetailText => $"{AttacksToday.ToString("N0", CultureInfo.InvariantCulture)} today";

    public int FreeHeroesCount { get => _freeHeroesCount; set { if (SetProperty(ref _freeHeroesCount, value)) OnPropertyChanged(nameof(FreeHeroesCountText)); } }
    public string FreeHeroesCountText => FreeHeroesCount.ToString(CultureInfo.InvariantCulture);
    public int BuildersBusyCount { get => _buildersBusyCount; set { if (SetProperty(ref _buildersBusyCount, value)) OnPropertyChanged(nameof(BuildersBusyText)); } }
    public string BuildersBusyText => $"{BuildersBusyCount} busy";
    public int TotalUpgradableCount { get => _totalUpgradableCount; set { if (SetProperty(ref _totalUpgradableCount, value)) OnPropertyChanged(nameof(UpgradableMetaText)); } }
    public string UpgradableDate { get => _upgradableDate; set { if (SetProperty(ref _upgradableDate, value)) OnPropertyChanged(nameof(UpgradableMetaText)); } }
    public string UpgradableMetaText => TotalUpgradableCount > 0
        ? (string.IsNullOrEmpty(UpgradableDate) ? $"{TotalUpgradableCount} upgradable" : $"{TotalUpgradableCount} upgradable ({UpgradableDate})")
        : "No upgradable.json";

    public bool HasConfigSnapshot
    {
        get => _hasConfigSnapshot;
        set
        {
            if (SetProperty(ref _hasConfigSnapshot, value))
                RaiseConfigProperties();
        }
    }

    public bool UpgradeEnabled
    {
        get => _upgradeEnabled;
        set
        {
            if (SetProperty(ref _upgradeEnabled, value))
                RaiseConfigProperties();
        }
    }

    public bool HeroOnlyConfig
    {
        get => _heroOnlyConfig;
        set
        {
            if (SetProperty(ref _heroOnlyConfig, value))
                RaiseConfigProperties();
        }
    }

    public int SearchMinDark
    {
        get => _searchMinDark;
        set
        {
            if (SetProperty(ref _searchMinDark, value))
                RaiseConfigProperties();
        }
    }

    public string UpgradePolicyText => !HasConfigSnapshot
        ? "NO TOML"
        : !UpgradeEnabled
            ? "UPGRADES OFF"
            : HeroOnlyConfig ? "HERO-ONLY" : "UPGRADES ON";

    public IBrush UpgradePolicyBg => !HasConfigSnapshot ? OfflineBg : !UpgradeEnabled ? WarnBg : OnlineBg;
    public IBrush UpgradePolicyBorder => !HasConfigSnapshot ? OfflineBorder : !UpgradeEnabled ? WarnBorder : OnlineBorder;
    public IBrush UpgradePolicyFg => !HasConfigSnapshot ? OfflineFg : !UpgradeEnabled ? WarnFg : OnlineFg;
    public string MinDarkText => HasConfigSnapshot
        ? (SearchMinDark > 0 ? $"min_dark {FarmCardViewModel.FormatLootCompact(SearchMinDark)}" : "min_dark 0")
        : "min_dark —";

    public string ConfigWarningText
    {
        get
        {
            if (!HasConfigSnapshot)
                return string.Empty;
            if (!UpgradeEnabled && SearchMinDark <= 0)
                return "upgrade.enabled = false · search.min_dark = 0";
            if (!UpgradeEnabled)
                return "upgrade.enabled = false in profile TOML";
            if (SearchMinDark <= 0)
                return "search.min_dark = 0 (no Dark Elixir filter)";
            return string.Empty;
        }
    }

    public bool HasConfigWarning => !string.IsNullOrEmpty(ConfigWarningText);

    public string NextUpgradeTitleShort { get => _nextUpgradeTitleShort; private set => SetProperty(ref _nextUpgradeTitleShort, value); }
    public string NextUpgradeCountdownShort { get => _nextUpgradeCountdownShort; private set => SetProperty(ref _nextUpgradeCountdownShort, value); }
    public string RecentRaidsCaption { get => _recentRaidsCaption; set => SetProperty(ref _recentRaidsCaption, value); }
    public bool HasRecentRaids => RecentRaidRows.Count > 0;
    public bool HasNoRecentRaids => RecentRaidRows.Count == 0;

    public void NotifyRecentRaidsChanged()
    {
        OnPropertyChanged(nameof(HasRecentRaids));
        OnPropertyChanged(nameof(HasNoRecentRaids));
    }

    private void RaiseConfigProperties()
    {
        OnPropertyChanged(nameof(UpgradePolicyText));
        OnPropertyChanged(nameof(UpgradePolicyBg));
        OnPropertyChanged(nameof(UpgradePolicyBorder));
        OnPropertyChanged(nameof(UpgradePolicyFg));
        OnPropertyChanged(nameof(MinDarkText));
        OnPropertyChanged(nameof(ConfigWarningText));
        OnPropertyChanged(nameof(HasConfigWarning));
    }

    private void RecalculateStorageBars()
    {
        var (gCap, eCap, dCap) = TownHallAssetHelper.GetStorageCaps(TownHall, GoldBefore, ElixirBefore, DarkBefore);
        GoldCap = gCap;
        ElixirCap = eCap;
        DarkCap = dCap;

        var gPct = TownHallAssetHelper.ComputeFillPercent(GoldBefore, gCap);
        var ePct = TownHallAssetHelper.ComputeFillPercent(ElixirBefore, eCap);
        var dPct = TownHallAssetHelper.ComputeFillPercent(DarkBefore, dCap);

        GoldFillPercent = gPct;
        ElixirFillPercent = ePct;
        DarkFillPercent = dPct;
        GoldRatioText = TownHallAssetHelper.FormatExactRatio(GoldBefore, gCap);
        ElixirRatioText = TownHallAssetHelper.FormatExactRatio(ElixirBefore, eCap);
        DarkRatioText = TownHallAssetHelper.FormatExactRatio(DarkBefore, dCap);
        GoldPercentText = TownHallAssetHelper.FormatPercent(gPct);
        ElixirPercentText = TownHallAssetHelper.FormatPercent(ePct);
        DarkPercentText = TownHallAssetHelper.FormatPercent(dPct);
        HasStorageSnapshot = GoldBefore > 0 || ElixirBefore > 0 || DarkBefore > 0;
    }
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
        var hasFinishedBuilder = false;

        for (var i = 0; i < ActiveUpgradeRows.Count; i++)
        {
            var row = ActiveUpgradeRows[i];
            row.Tick(nowUtc);
            if (!row.IsHelperCooldown)
            {
                if (row.IsDone)
                    hasFinishedBuilder = true;
                else if (soonest is null || row.EndUtc < soonest.EndUtc)
                    soonest = row;
            }
        }

        for (var i = 0; i < HeroCards.Count; i++)
            HeroCards[i].SyncTick(nowUtc);

        TickRosterCollection(HomeTroopTiles, nowUtc);
        TickRosterCollection(SpellTiles, nowUtc);
        TickRosterCollection(SiegeTiles, nowUtc);
        TickRosterCollection(PetTiles, nowUtc);
        TickRosterCollection(EquipmentTiles, nowUtc);
        TickRosterCollection(BuilderHeroTiles, nowUtc);
        TickRosterCollection(BuilderTroopTiles, nowUtc);
        OnPropertyChanged(nameof(HeroesSummaryBadge));

        if (soonest is not null)
        {
            var shortName = LiveTelemetryServiceShort(soonest.Name);
            NextUpgradeLine = $"Next: {shortName} {soonest.CurrentLevel}→{soonest.TargetLevel} · {soonest.RemainingDisplay}";
            NextUpgradeTitleShort = $"{shortName} {soonest.CurrentLevel}→{soonest.TargetLevel}";
            NextUpgradeCountdownShort = soonest.RemainingDisplay;
            SidebarNextShort = $"{shortName} {soonest.RemainingDisplay}";
        }
        else if (hasFinishedBuilder)
        {
            NextUpgradeLine = "Upgrade finished — builder ready";
            NextUpgradeTitleShort = "Builder ready";
            NextUpgradeCountdownShort = "DONE!";
            SidebarNextShort = "Ready";
        }
        else
        {
            NextUpgradeLine = "No active timers";
            NextUpgradeTitleShort = "No active timers";
            NextUpgradeCountdownShort = "—";
            SidebarNextShort = "No timers";
        }
    }

    private static void TickRosterCollection(ObservableCollection<RosterTileViewModel> tiles, DateTimeOffset nowUtc)
    {
        for (var i = 0; i < tiles.Count; i++)
        {
            if (tiles[i].IsUpgrading)
                tiles[i].SyncTick(nowUtc);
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
    public string RunOneAttackTooltip => WorkerRunning
        ? "A bot worker is already running for this account"
        : VmRunning
            ? "Run 1 live attack and stream logs to Live Console"
            : "Launches this account's LDPlayer VM automatically and runs 1 attack";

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

    public AccountExtras? Extras
    {
        get => _extras;
        set
        {
            if (ReferenceEquals(_extras, value))
                return;
            _extras = value;
            RebuildExtrasCollections(value);
            RaiseExtrasProperties();
        }
    }

    public bool HasExtras => _extras is not null;
    public bool HasNoExtras => _extras is null;

    public string ExtrasSourceAgeLine
    {
        get
        {
            if (_extras is null)
                return string.Empty;
            var age = AccountExtrasFormatter.FormatSnapshotAge(_extras.UpdatedAt, DateTimeOffset.UtcNow);
            return string.IsNullOrWhiteSpace(_extras.Source) ? age : $"{age} · {_extras.Source.Trim()}";
        }
    }

    public bool HasXpLevel => _extras?.XpLevel is > 0;
    public string XpLevelBadgeText => _extras?.XpLevel is > 0
        ? $"XP {_extras.XpLevel.Value.ToString(CultureInfo.InvariantCulture)}"
        : string.Empty;

    public bool HasWarStars => _extras?.WarStars.HasValue == true;
    public string WarStarsBadgeText => _extras?.WarStars is { } ws
        ? $"★ {ws.ToString("N0", CultureInfo.InvariantCulture)}"
        : string.Empty;

    public bool HasLeague => !string.IsNullOrWhiteSpace(_extras?.League);
    public string LeagueBadgeText => _extras?.League?.Trim() ?? string.Empty;

    public bool HasClanChip => _extras?.ClanName is not null;
    public bool IsNoClan => _extras?.ClanName is not null && string.IsNullOrWhiteSpace(_extras.ClanName);
    public string ClanBadgeText => _extras?.ClanName is null
        ? string.Empty
        : string.IsNullOrWhiteSpace(_extras.ClanName) ? "No Clan" : _extras.ClanName.Trim();
    public IBrush ClanBadgeBg => IsNoClan ? WarnBg : OfflineBg;
    public IBrush ClanBadgeBorder => IsNoClan ? WarnBorder : OfflineBorder;
    public IBrush ClanBadgeFg => IsNoClan ? WarnFg : OfflineFg;

    public bool HasCurrenciesOrOres => _extras?.HasAnyCurrenciesOrOres == true;
    public string ShinyOreText => AccountExtrasFormatter.FormatCount(_extras?.ShinyOre);
    public string GlowyOreText => AccountExtrasFormatter.FormatCount(_extras?.GlowyOre);
    public string StarryOreText => AccountExtrasFormatter.FormatCount(_extras?.StarryOre);
    public string GemsText => AccountExtrasFormatter.FormatCount(_extras?.Gems);
    public string RaidMedalsText => AccountExtrasFormatter.FormatCount(_extras?.RaidMedals);
    public string LeagueMedalsText => AccountExtrasFormatter.FormatCount(_extras?.LeagueMedals);
    public string RankedMedalsText => AccountExtrasFormatter.FormatRatio(_extras?.RankedMedals, _extras?.RankedMedalsCap);
    public string FancyCurrencyText => AccountExtrasFormatter.FormatRatio(_extras?.FancyCurrency, _extras?.FancyCurrencyCap);

    public bool HasBuilderBase => _extras?.BuilderBase?.HasAnyData == true;
    public bool HasNoBuilderBase => !HasBuilderBase;
    public string BbLevelBadgeText => _extras?.BuilderBase?.BhLevel is { } bh && bh > 0
        ? $"BH{bh.ToString(CultureInfo.InvariantCulture)}"
        : "BH?";
    public string BbBuildersRatioText => AccountExtrasFormatter.FormatPair(_extras?.BuilderBase?.BuildersFree, _extras?.BuilderBase?.BuildersTotal);
    public bool BbBuildersIdle => _extras?.BuilderBase?.HasIdleBuilder == true;
    public bool HasBbBuildersStatus => _extras?.BuilderBase?.BuildersFree.HasValue == true;
    public string BbBuildersStatusText => _extras?.BuilderBase?.BuildersFree switch
    {
        > 0 => "IDLE",
        0 => "BUSY",
        _ => string.Empty
    };
    public IBrush BbBuildersBadgeBg => BbBuildersIdle ? WarnBg : OnlineBg;
    public IBrush BbBuildersBadgeBorder => BbBuildersIdle ? WarnBorder : OnlineBorder;
    public IBrush BbBuildersBadgeFg => BbBuildersIdle ? WarnFg : OnlineFg;
    public IBrush BbBuildersValueFg => BbBuildersIdle ? AttackFg : OnlineFg;
    public string BbLabRatioText => AccountExtrasFormatter.FormatPair(_extras?.BuilderBase?.LabFree, _extras?.BuilderBase?.LabTotal);
    public bool BbLabIdle => _extras?.BuilderBase?.LabFree is > 0;
    public IBrush BbLabValueFg => BbLabIdle ? AttackFg : OnlineFg;
    public string BbGoldText => AccountExtrasFormatter.FormatCount(_extras?.BuilderBase?.Gold);
    public string BbElixirText => AccountExtrasFormatter.FormatCount(_extras?.BuilderBase?.Elixir);
    public string BbTrophiesText => AccountExtrasFormatter.FormatCount(_extras?.BuilderBase?.Trophies);
    public string BbLeagueText => !string.IsNullOrWhiteSpace(_extras?.BuilderBase?.League)
        ? _extras.BuilderBase.League!.Trim()
        : (_extras?.BuilderBase?.Trophies.HasValue == true ? "Unranked" : "—");
    public string BbStarBonusText => AccountExtrasFormatter.FormatPair(_extras?.BuilderBase?.StarBonusEarned, _extras?.BuilderBase?.StarBonusTotal);
    public bool HasBbClockTowerStatus => _extras?.BuilderBase?.ClockTowerFree.HasValue == true;
    public bool BbClockTowerFree => _extras?.BuilderBase?.ClockTowerFree == true;
    public string BbClockTowerBadgeText => _extras?.BuilderBase?.ClockTowerFree switch
    {
        true => "CLOCK TOWER FREE",
        false => "CLOCK TOWER COOLDOWN",
        _ => string.Empty
    };
    public IBrush BbClockTowerBg => BbClockTowerFree ? OnlineBg : OfflineBg;
    public IBrush BbClockTowerBorder => BbClockTowerFree ? OnlineBorder : OfflineBorder;
    public IBrush BbClockTowerFg => BbClockTowerFree ? OnlineFg : OfflineFg;

    public bool HasHelpers => HelperBadges.Count > 0;
    public bool HasNoHelpers => HelperBadges.Count == 0;
    public bool HasAlerts => AlertRows.Count > 0;
    public bool HasNoAlerts => AlertRows.Count == 0;
    public bool HasMagicItemsFull => MagicItemsFull.Count > 0;
    public string AlertsCountBadge => AlertRows.Count == 1 ? "1 alert" : $"{AlertRows.Count.ToString(CultureInfo.InvariantCulture)} alerts";

    private void RebuildExtrasCollections(AccountExtras? extras)
    {
        HelperBadges.Clear();
        AlertRows.Clear();
        MagicItemsFull.Clear();

        if (extras is null)
            return;

        foreach (var h in extras.EffectiveHelpers)
            HelperBadges.Add(new HelperBadgeViewModel(h));

        foreach (var a in extras.EffectiveAlerts)
            AlertRows.Add(new AccountAlertRowViewModel(a));

        foreach (var item in extras.EffectiveMagicItemsFull)
            MagicItemsFull.Add(item);
    }

    private void RaiseExtrasProperties()
    {
        OnPropertyChanged(nameof(HasExtras));
        OnPropertyChanged(nameof(HasNoExtras));
        OnPropertyChanged(nameof(ExtrasSourceAgeLine));
        OnPropertyChanged(nameof(HasXpLevel));
        OnPropertyChanged(nameof(XpLevelBadgeText));
        OnPropertyChanged(nameof(HasWarStars));
        OnPropertyChanged(nameof(WarStarsBadgeText));
        OnPropertyChanged(nameof(HasLeague));
        OnPropertyChanged(nameof(LeagueBadgeText));
        OnPropertyChanged(nameof(HasClanChip));
        OnPropertyChanged(nameof(IsNoClan));
        OnPropertyChanged(nameof(ClanBadgeText));
        OnPropertyChanged(nameof(ClanBadgeBg));
        OnPropertyChanged(nameof(ClanBadgeBorder));
        OnPropertyChanged(nameof(ClanBadgeFg));
        OnPropertyChanged(nameof(HasCurrenciesOrOres));
        OnPropertyChanged(nameof(ShinyOreText));
        OnPropertyChanged(nameof(GlowyOreText));
        OnPropertyChanged(nameof(StarryOreText));
        OnPropertyChanged(nameof(GemsText));
        OnPropertyChanged(nameof(RaidMedalsText));
        OnPropertyChanged(nameof(LeagueMedalsText));
        OnPropertyChanged(nameof(RankedMedalsText));
        OnPropertyChanged(nameof(FancyCurrencyText));
        OnPropertyChanged(nameof(HasBuilderBase));
        OnPropertyChanged(nameof(HasNoBuilderBase));
        OnPropertyChanged(nameof(BbLevelBadgeText));
        OnPropertyChanged(nameof(BbBuildersRatioText));
        OnPropertyChanged(nameof(BbBuildersIdle));
        OnPropertyChanged(nameof(HasBbBuildersStatus));
        OnPropertyChanged(nameof(BbBuildersStatusText));
        OnPropertyChanged(nameof(BbBuildersBadgeBg));
        OnPropertyChanged(nameof(BbBuildersBadgeBorder));
        OnPropertyChanged(nameof(BbBuildersBadgeFg));
        OnPropertyChanged(nameof(BbBuildersValueFg));
        OnPropertyChanged(nameof(BbLabRatioText));
        OnPropertyChanged(nameof(BbLabIdle));
        OnPropertyChanged(nameof(BbLabValueFg));
        OnPropertyChanged(nameof(BbGoldText));
        OnPropertyChanged(nameof(BbElixirText));
        OnPropertyChanged(nameof(BbTrophiesText));
        OnPropertyChanged(nameof(BbLeagueText));
        OnPropertyChanged(nameof(BbStarBonusText));
        OnPropertyChanged(nameof(HasBbClockTowerStatus));
        OnPropertyChanged(nameof(BbClockTowerFree));
        OnPropertyChanged(nameof(BbClockTowerBadgeText));
        OnPropertyChanged(nameof(BbClockTowerBg));
        OnPropertyChanged(nameof(BbClockTowerBorder));
        OnPropertyChanged(nameof(BbClockTowerFg));
        OnPropertyChanged(nameof(HasHelpers));
        OnPropertyChanged(nameof(HasNoHelpers));
        OnPropertyChanged(nameof(HasAlerts));
        OnPropertyChanged(nameof(HasNoAlerts));
        OnPropertyChanged(nameof(HasMagicItemsFull));
        OnPropertyChanged(nameof(AlertsCountBadge));
    }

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
    private static readonly IBrush RewardBg = new SolidColorBrush(Color.Parse("#193FB968"));
    private static readonly IBrush RewardBorder = new SolidColorBrush(Color.Parse("#443FB968"));
    private static readonly IBrush RewardFg = new SolidColorBrush(Color.Parse("#6ED290"));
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

    public IBrush BadgeBg => Severity switch { "ERROR" => ErrBg, "WARN" => WarnBg, "REWARD" => RewardBg, _ => InfoBg };
    public IBrush BadgeBorder => Severity switch { "ERROR" => ErrBorder, "WARN" => WarnBorder, "REWARD" => RewardBorder, _ => InfoBorder };
    public IBrush BadgeFg => Severity switch { "ERROR" => ErrFg, "WARN" => WarnFg, "REWARD" => RewardFg, _ => InfoFg };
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

public sealed class HelperBadgeViewModel
{
    private static readonly IBrush ReadyBg = new SolidColorBrush(Color.Parse("#193FB968"));
    private static readonly IBrush ReadyBorder = new SolidColorBrush(Color.Parse("#443FB968"));
    private static readonly IBrush ReadyFg = new SolidColorBrush(Color.Parse("#6ED290"));
    private static readonly IBrush BusyBg = new SolidColorBrush(Color.Parse("#1F8E6EE6"));
    private static readonly IBrush BusyBorder = new SolidColorBrush(Color.Parse("#558E6EE6"));
    private static readonly IBrush BusyFg = new SolidColorBrush(Color.Parse("#C5B1F5"));
    private static readonly IBrush MutedBg = new SolidColorBrush(Color.Parse("#1C1915"));
    private static readonly IBrush MutedBorder = new SolidColorBrush(Color.Parse("#2E2924"));
    private static readonly IBrush MutedFg = new SolidColorBrush(Color.Parse("#9B9186"));

    public string Name { get; }
    public string StatusText { get; }
    public string Detail { get; }
    public bool HasDetail { get; }
    public IBrush BadgeBg { get; }
    public IBrush BadgeBorder { get; }
    public IBrush BadgeFg { get; }

    public HelperBadgeViewModel(HelperSnapshot helper)
    {
        Name = helper.Name;
        StatusText = string.IsNullOrWhiteSpace(helper.Status) ? "UNKNOWN" : helper.Status.Trim().ToUpperInvariant();
        Detail = helper.Detail?.Trim() ?? string.Empty;
        HasDetail = !string.IsNullOrEmpty(Detail);

        switch (AccountExtrasFormatter.NormalizeHelperTone(helper.Status))
        {
            case "READY":
                BadgeBg = ReadyBg;
                BadgeBorder = ReadyBorder;
                BadgeFg = ReadyFg;
                break;
            case "BUSY":
                BadgeBg = BusyBg;
                BadgeBorder = BusyBorder;
                BadgeFg = BusyFg;
                break;
            default:
                BadgeBg = MutedBg;
                BadgeBorder = MutedBorder;
                BadgeFg = MutedFg;
                break;
        }
    }
}

public sealed class AccountAlertRowViewModel
{
    private static readonly IBrush ErrBg = new SolidColorBrush(Color.Parse("#1FDB5B5B"));
    private static readonly IBrush ErrBorder = new SolidColorBrush(Color.Parse("#55DB5B5B"));
    private static readonly IBrush ErrFg = new SolidColorBrush(Color.Parse("#E78585"));
    private static readonly IBrush WarnBg = new SolidColorBrush(Color.Parse("#1FDC9A2E"));
    private static readonly IBrush WarnBorder = new SolidColorBrush(Color.Parse("#4DDC9A2E"));
    private static readonly IBrush WarnFg = new SolidColorBrush(Color.Parse("#E4B055"));
    private static readonly IBrush RewardBg = new SolidColorBrush(Color.Parse("#193FB968"));
    private static readonly IBrush RewardBorder = new SolidColorBrush(Color.Parse("#443FB968"));
    private static readonly IBrush RewardFg = new SolidColorBrush(Color.Parse("#6ED290"));
    private static readonly IBrush InfoBg = new SolidColorBrush(Color.Parse("#1E1B17"));
    private static readonly IBrush InfoBorder = new SolidColorBrush(Color.Parse("#36312B"));
    private static readonly IBrush InfoFg = new SolidColorBrush(Color.Parse("#B5ABA0"));

    public string SeverityText { get; }
    public string Title { get; }
    public string Detail { get; }
    public bool HasDetail { get; }
    public IBrush BadgeBg { get; }
    public IBrush BadgeBorder { get; }
    public IBrush BadgeFg { get; }

    public AccountAlertRowViewModel(AccountAlert alert)
    {
        SeverityText = AccountExtrasFormatter.NormalizeAlertSeverity(alert.Severity);
        Title = alert.Title;
        Detail = alert.Detail?.Trim() ?? string.Empty;
        HasDetail = !string.IsNullOrEmpty(Detail);

        switch (SeverityText)
        {
            case "ERROR":
                BadgeBg = ErrBg;
                BadgeBorder = ErrBorder;
                BadgeFg = ErrFg;
                break;
            case "WARN":
                BadgeBg = WarnBg;
                BadgeBorder = WarnBorder;
                BadgeFg = WarnFg;
                break;
            case "REWARD":
                BadgeBg = RewardBg;
                BadgeBorder = RewardBorder;
                BadgeFg = RewardFg;
                break;
            default:
                BadgeBg = InfoBg;
                BadgeBorder = InfoBorder;
                BadgeFg = InfoFg;
                break;
        }
    }
}
