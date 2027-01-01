using Avalonia.Media;

namespace CocAutoplay.App.ViewModels;

public enum AppPage
{
    Dashboard,
    Live,
    Farms,
    History,
    Upgrades,
    Rewards,
    Intelligence,
    Settings,
    AccountDetail
}

public sealed class FarmCardViewModel : ViewModelBase
{
    private static readonly IBrush HeroOnlyBg = new SolidColorBrush(Color.Parse("#29A78BFA"));
    private static readonly IBrush HeroOnlyFg = new SolidColorBrush(Color.Parse("#C4B5FD"));
    private static readonly IBrush HeroOnlyBorder = new SolidColorBrush(Color.Parse("#66A78BFA"));
    private static readonly IBrush MixedBg = new SolidColorBrush(Color.Parse("#2238BDF8"));
    private static readonly IBrush MixedFg = new SolidColorBrush(Color.Parse("#7DD3FC"));
    private static readonly IBrush MixedBorder = new SolidColorBrush(Color.Parse("#5538BDF8"));
    private static readonly IBrush ReadyBg = new SolidColorBrush(Color.Parse("#2434D399"));
    private static readonly IBrush ReadyFg = new SolidColorBrush(Color.Parse("#6EE7B7"));
    private static readonly IBrush RunningBg = new SolidColorBrush(Color.Parse("#2438BDF8"));
    private static readonly IBrush RunningFg = new SolidColorBrush(Color.Parse("#7DD3FC"));
    private static readonly IBrush PausedBg = new SolidColorBrush(Color.Parse("#24FBBF24"));
    private static readonly IBrush PausedFg = new SolidColorBrush(Color.Parse("#FCD34D"));
    private static readonly IBrush StoppedBg = new SolidColorBrush(Color.Parse("#2464748B"));
    private static readonly IBrush StoppedFg = new SolidColorBrush(Color.Parse("#CBD5E1"));
    private static readonly IBrush FaultedBg = new SolidColorBrush(Color.Parse("#24FB7185"));
    private static readonly IBrush FaultedFg = new SolidColorBrush(Color.Parse("#FDA4AF"));

    private bool _isEnabled;
    private string _runnerState = "READY";

    public required string Name { get; init; }
    public required string SourceBadge { get; init; }
    public required string EmulatorLabel { get; init; }
    public required bool HeroOnly { get; init; }
    public required int MinDark { get; init; }
    public required int MinElixir { get; init; }
    public required int MinGold { get; init; }
    public required string ActiveStrategy { get; init; }
    public required string StatusText { get; init; }
    public required bool PauseWhenIdle { get; init; }

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (SetProperty(ref _isEnabled, value))
            {
                OnPropertyChanged(nameof(StateLabel));
                OnPropertyChanged(nameof(StateBackground));
                OnPropertyChanged(nameof(StateForeground));
            }
        }
    }

    public void SetRunnerState(string label)
    {
        var normalized = string.IsNullOrWhiteSpace(label) ? "READY" : label.Trim().ToUpperInvariant();
        if (SetProperty(ref _runnerState, normalized))
        {
            OnPropertyChanged(nameof(StateLabel));
            OnPropertyChanged(nameof(StateBackground));
            OnPropertyChanged(nameof(StateForeground));
        }
    }

    public string StateLabel => IsEnabled ? _runnerState : "DISABLED";
    public string DarkThresholdDisplay => FormatCompact(MinDark);
    public string ElixirThresholdDisplay => FormatCompact(MinElixir);
    public string GoldThresholdDisplay => FormatCompact(MinGold);
    public string HeroBadgeText => HeroOnly ? "HERO-ONLY" : "HERO + BASE";
    public IBrush HeroBadgeBackground => HeroOnly ? HeroOnlyBg : MixedBg;
    public IBrush HeroBadgeForeground => HeroOnly ? HeroOnlyFg : MixedFg;
    public IBrush HeroBadgeBorder => HeroOnly ? HeroOnlyBorder : MixedBorder;

    public IBrush StateBackground => !IsEnabled
        ? StoppedBg
        : _runnerState switch
        {
            "RUNNING" => RunningBg,
            "STARTING" => RunningBg,
            "PAUSED" => PausedBg,
            "STOPPING" or "STOPPED" => StoppedBg,
            "FAULTED" => FaultedBg,
            _ => ReadyBg
        };

    public IBrush StateForeground => !IsEnabled
        ? StoppedFg
        : _runnerState switch
        {
            "RUNNING" => RunningFg,
            "STARTING" => RunningFg,
            "PAUSED" => PausedFg,
            "STOPPING" or "STOPPED" => StoppedFg,
            "FAULTED" => FaultedFg,
            _ => ReadyFg
        };

    public static string FormatCompact(int value)
    {
        if (value <= 0) return "Any";
        if (value >= 1_000_000) return $"{(value / 1_000_000.0).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}M";
        if (value >= 1_000) return $"{(value / 1_000.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)}k";
        return value.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
    }

    public static string FormatLootCompact(long value)
    {
        if (value <= 0) return "0";
        if (value >= 1_000_000_000) return $"{(value / 1_000_000_000.0).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}B";
        if (value >= 1_000_000) return $"{(value / 1_000_000.0).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}M";
        if (value >= 1_000) return $"{(value / 1_000.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)}k";
        return value.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
    }
}

public sealed class RaidBarViewModel
{
    private static readonly IBrush ThreeStarBrush = new SolidColorBrush(Color.Parse("#3FB968"));
    private static readonly IBrush MidStarBrush = new SolidColorBrush(Color.Parse("#D9A434"));
    private static readonly IBrush ZeroStarBrush = new SolidColorBrush(Color.Parse("#A84747"));

    public required int Stars { get; init; }
    public required double Damage { get; init; }
    public required double BarHeight { get; init; }
    public required string TooltipText { get; init; }

    public IBrush BarBrush => Stars >= 3 ? ThreeStarBrush : Stars == 0 ? ZeroStarBrush : MidStarBrush;
}

public sealed class EventLogItemViewModel
{
    private static readonly IBrush ErrorColor = new SolidColorBrush(Color.Parse("#DB5B5B"));
    private static readonly IBrush HeroColor = new SolidColorBrush(Color.Parse("#8E6EE6"));
    private static readonly IBrush LootColor = new SolidColorBrush(Color.Parse("#E0AC3A"));
    private static readonly IBrush OkColor = new SolidColorBrush(Color.Parse("#3FB968"));
    private static readonly IBrush InfoColor = new SolidColorBrush(Color.Parse("#9B9186"));

    public required string Timestamp { get; init; }
    public required string Kind { get; init; }
    public required string Farm { get; init; }
    public required string Message { get; init; }

    public IBrush KindColor => Kind.ToLowerInvariant() switch
    {
        "error" or "problem" or "warn" => ErrorColor,
        "upgrade" or "hero" => new SolidColorBrush(Color.Parse("#C084FC")),
        "loot" or "battle" or "attack" or "attack_done" => new SolidColorBrush(Color.Parse("#FACC15")),
        "ok" or "ready" or "preset" => new SolidColorBrush(Color.Parse("#4ADE80")),
        _ => new SolidColorBrush(Color.Parse("#F5B935"))
    };
}

public sealed class HistorySourceOptionViewModel
{
    public required string Key { get; init; }
    public required string Label { get; init; }

    public override string ToString() => Label;
}

public sealed class EventRowViewModel
{
    private static readonly IBrush AttackBg = new SolidColorBrush(Color.Parse("#2234D399"));
    private static readonly IBrush AttackBorder = new SolidColorBrush(Color.Parse("#5534D399"));
    private static readonly IBrush AttackFg = new SolidColorBrush(Color.Parse("#6EE7B7"));
    private static readonly IBrush ErrorBg = new SolidColorBrush(Color.Parse("#22FB7185"));
    private static readonly IBrush ErrorBorder = new SolidColorBrush(Color.Parse("#55FB7185"));
    private static readonly IBrush ErrorFg = new SolidColorBrush(Color.Parse("#FDA4AF"));
    private static readonly IBrush HeroBg = new SolidColorBrush(Color.Parse("#22A78BFA"));
    private static readonly IBrush HeroBorder = new SolidColorBrush(Color.Parse("#55A78BFA"));
    private static readonly IBrush HeroFg = new SolidColorBrush(Color.Parse("#C4B5FD"));
    private static readonly IBrush InfoBg = new SolidColorBrush(Color.Parse("#2238BDF8"));
    private static readonly IBrush InfoBorder = new SolidColorBrush(Color.Parse("#5538BDF8"));
    private static readonly IBrush InfoFg = new SolidColorBrush(Color.Parse("#7DD3FC"));

    public required string TimeDisplay { get; init; }
    public required string SourceLabel { get; init; }
    public required string Farm { get; init; }
    public required string Kind { get; init; }
    public required string Screen { get; init; }
    public required string Message { get; init; }

    public string KindDisplay => string.IsNullOrWhiteSpace(Kind) ? "EVENT" : Kind.ToUpperInvariant();
    public string ScreenDisplay => string.IsNullOrWhiteSpace(Screen) ? "—" : Screen;
    public string SearchBlob => $"{SourceLabel} {Farm} {Kind} {Screen} {Message}".ToLowerInvariant();

    private string KindCategory => Kind.ToLowerInvariant() switch
    {
        var k when k.Contains("error") || k.Contains("fail") || k.Contains("problem") || k.Contains("warn") => "error",
        var k when k.Contains("attack") || k.Contains("battle") || k.Contains("loot") || k.Contains("ok") => "attack",
        var k when k.Contains("upgrade") || k.Contains("hero") || k.Contains("pass") => "hero",
        _ => "info"
    };

    public IBrush KindBackground => KindCategory switch
    {
        "error" => ErrorBg,
        "attack" => AttackBg,
        "hero" => HeroBg,
        _ => InfoBg
    };

    public IBrush KindBorder => KindCategory switch
    {
        "error" => ErrorBorder,
        "attack" => AttackBorder,
        "hero" => HeroBorder,
        _ => InfoBorder
    };

    public IBrush KindForeground => KindCategory switch
    {
        "error" => ErrorFg,
        "attack" => AttackFg,
        "hero" => HeroFg,
        _ => InfoFg
    };
}

public sealed class BattleRowViewModel
{
    private static readonly IBrush WarnFg = new SolidColorBrush(Color.Parse("#FDA4AF"));
    private static readonly IBrush OkFg = new SolidColorBrush(Color.Parse("#4ADE80"));
    private static readonly IBrush GoldFg = new SolidColorBrush(Color.Parse("#FDE047"));

    public required string TimeDisplay { get; init; }
    public required string Farm { get; init; }
    public required string Account { get; init; }
    public required long Gold { get; init; }
    public required long Elixir { get; init; }
    public required long Dark { get; init; }
    public required string StarsDisplay { get; init; }
    public required string DamageDisplay { get; init; }
    public required string DurationDisplay { get; init; }
    public required string Result { get; init; }
    public required string Notes { get; init; }
    public bool HasAnomaly { get; init; }
    public int StarsValue { get; init; }

    public string GoldDisplay => Gold.ToString("+#,##0;-#,##0;0");
    public string ElixirDisplay => Elixir.ToString("+#,##0;-#,##0;0");
    public string DarkDisplay => Dark.ToString("+#,##0;-#,##0;0");
    public IBrush GoldBrush => Gold < 0 ? WarnFg : GoldFg;
    public IBrush ResultBrush => HasAnomaly ? WarnFg : StarsValue >= 3 ? OkFg : new SolidColorBrush(Color.Parse("#E7D8C5"));
    public string SearchBlob => $"{Farm} {Account} {Result} {Notes}".ToLowerInvariant();
}

public sealed class UpgradeToggleItemViewModel : ViewModelBase
{
    private bool _isEnabled;

    public required string Key { get; init; }
    public required string Title { get; init; }
    public required string Description { get; init; }
    public required string AccentHex { get; init; }
    public required string Tag { get; init; }
    public Action<UpgradeToggleItemViewModel>? OnChanged { get; init; }

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (SetProperty(ref _isEnabled, value))
                OnChanged?.Invoke(this);
        }
    }

    public IBrush AccentBrush => new SolidColorBrush(Color.Parse(AccentHex));
    public IBrush TagBgBrush => new SolidColorBrush(Color.FromArgb(0x28,
        Color.Parse(AccentHex).R, Color.Parse(AccentHex).G, Color.Parse(AccentHex).B));
}

public sealed class UpgradePriorityItemViewModel : ViewModelBase
{
    private int _rank;
    private bool _isEnabled;

    public required string Key { get; init; }
    public required string Label { get; init; }
    public required string ResourceHint { get; init; }
    public required string AccentHex { get; init; }
    public RelayCommand? MoveUpCommand { get; init; }
    public RelayCommand? MoveDownCommand { get; init; }

    public int Rank
    {
        get => _rank;
        set
        {
            if (SetProperty(ref _rank, value))
            {
                OnPropertyChanged(nameof(CanMoveUp));
                OnPropertyChanged(nameof(CanMoveDown));
            }
        }
    }

    public int TotalCount { get; set; } = 6;
    public bool CanMoveUp => Rank > 1;
    public bool CanMoveDown => Rank < TotalCount;

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (SetProperty(ref _isEnabled, value))
                OnPropertyChanged(nameof(OpacityValue));
        }
    }

    public double OpacityValue => IsEnabled ? 1.0 : 0.45;
    public IBrush AccentBrush => new SolidColorBrush(Color.Parse(AccentHex));
}

public sealed class StrategyPresetViewModel : ViewModelBase
{
    private bool _isSelected;

    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Subtitle { get; init; }
    public required string IconGlyph { get; init; }
    public required string AccentHex { get; init; }
    public RelayCommand? ApplyCommand { get; init; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public IBrush AccentBrush => new SolidColorBrush(Color.Parse(AccentHex));
}

public sealed class DiscoveredInstanceViewModel
{
    private static readonly IBrush RunningBg = new SolidColorBrush(Color.Parse("#2434D399"));
    private static readonly IBrush RunningFg = new SolidColorBrush(Color.Parse("#6EE7B7"));
    private static readonly IBrush StoppedBg = new SolidColorBrush(Color.Parse("#2464748B"));
    private static readonly IBrush StoppedFg = new SolidColorBrush(Color.Parse("#CBD5E1"));

    public required int Index { get; init; }
    public required string Title { get; init; }
    public required string Serial { get; init; }
    public required bool IsRunning { get; init; }
    public required int Pid { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required int Dpi { get; init; }

    public string IndexLabel => $"#{Index}";
    public string StateLabel => IsRunning ? "RUNNING" : "STOPPED";
    public IBrush StateBackground => IsRunning ? RunningBg : StoppedBg;
    public IBrush StateForeground => IsRunning ? RunningFg : StoppedFg;
    public string ResolutionDisplay => Width > 0 && Height > 0
        ? (Dpi > 0 ? $"{Width}×{Height} • {Dpi} DPI" : $"{Width}×{Height}")
        : "—";
    public string PidDisplay => IsRunning && Pid > 0 ? $"PID {Pid}" : "Idle";
}
