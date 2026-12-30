using Avalonia.Media;

namespace CocAutoplay.App.ViewModels;

public sealed class ActiveUpgradeRowViewModel : ViewModelBase
{
    private static readonly IBrush HeroBg = new SolidColorBrush(Color.Parse("#1F8E6EE6"));
    private static readonly IBrush HeroBorder = new SolidColorBrush(Color.Parse("#4D8E6EE6"));
    private static readonly IBrush HeroFg = new SolidColorBrush(Color.Parse("#B8A2F0"));
    private static readonly IBrush LabBg = new SolidColorBrush(Color.Parse("#1FC86AD4"));
    private static readonly IBrush LabBorder = new SolidColorBrush(Color.Parse("#4DC86AD4"));
    private static readonly IBrush LabFg = new SolidColorBrush(Color.Parse("#DF9FE8"));
    private static readonly IBrush BuildingBg = new SolidColorBrush(Color.Parse("#1CE0AC3A"));
    private static readonly IBrush BuildingBorder = new SolidColorBrush(Color.Parse("#48E0AC3A"));
    private static readonly IBrush BuildingFg = new SolidColorBrush(Color.Parse("#E4BA5E"));
    private static readonly IBrush HelperBg = new SolidColorBrush(Color.Parse("#193FB968"));
    private static readonly IBrush HelperBorder = new SolidColorBrush(Color.Parse("#443FB968"));
    private static readonly IBrush HelperFg = new SolidColorBrush(Color.Parse("#78D497"));
    private static readonly IBrush DoneFg = new SolidColorBrush(Color.Parse("#3FB968"));
    private static readonly IBrush ActiveTimeFg = new SolidColorBrush(Color.Parse("#EDE8E0"));

    private string _remainingDisplay = "—";
    private double _progressPercent;
    private bool _isDone;

    public required string AccountName { get; init; }
    public required string Name { get; init; }
    public required string Category { get; init; }
    public required int CurrentLevel { get; init; }
    public required int TargetLevel { get; init; }
    public required bool IsHelperCooldown { get; init; }
    public required bool IsGoblinExtra { get; init; }
    public required DateTimeOffset ExportUtc { get; init; }
    public required DateTimeOffset EndUtc { get; init; }
    public required double InitialDurationSeconds { get; init; }

    public string LevelTransition => IsHelperCooldown
        ? $"Lv.{CurrentLevel} cooldown"
        : $"Lv.{CurrentLevel} → {TargetLevel}";

    public string ShortCategory => Category switch
    {
        "Hero" => "HERO",
        "Lab" => "LAB",
        "Pet" => "PET",
        "Helper" => "HLP",
        "Builder Base" => "BB",
        _ => "BLD"
    };

    public string DisplayName => IsGoblinExtra ? $"{Name} (Goblin)" : Name;
    public string FinishAtLocal => IsDone ? "Ready now" : EndUtc.ToLocalTime().ToString("MMM dd, HH:mm");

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

    public bool IsDone
    {
        get => _isDone;
        private set
        {
            if (SetProperty(ref _isDone, value))
            {
                OnPropertyChanged(nameof(TimeForeground));
                OnPropertyChanged(nameof(FinishAtLocal));
            }
        }
    }

    public IBrush TimeForeground => IsDone ? DoneFg : ActiveTimeFg;

    public IBrush CategoryBg => Category switch
    {
        "Hero" => HeroBg,
        "Lab" or "Pet" => LabBg,
        "Helper" or "Builder Base" => HelperBg,
        _ => BuildingBg
    };

    public IBrush CategoryBorder => Category switch
    {
        "Hero" => HeroBorder,
        "Lab" or "Pet" => LabBorder,
        "Helper" or "Builder Base" => HelperBorder,
        _ => BuildingBorder
    };

    public IBrush CategoryFg => Category switch
    {
        "Hero" => HeroFg,
        "Lab" or "Pet" => LabFg,
        "Helper" or "Builder Base" => HelperFg,
        _ => BuildingFg
    };

    public IBrush ProgressBrush => IsDone ? DoneFg : CategoryFg;

    public void Tick(DateTimeOffset nowUtc)
    {
        var remaining = EndUtc - nowUtc;
        if (remaining <= TimeSpan.Zero)
        {
            IsDone = true;
            RemainingDisplay = IsHelperCooldown ? "READY!" : "DONE!";
            ProgressPercent = 100.0;
            return;
        }

        IsDone = false;
        RemainingDisplay = FormatLiveCountdown(remaining);

        // Compute elapsed progress relative to the snapshot duration (or 1s minimum guard).
        var totalSec = Math.Max(1.0, InitialDurationSeconds);
        var elapsedSinceExport = Math.Max(0.0, (nowUtc - ExportUtc).TotalSeconds);
        ProgressPercent = Math.Clamp((elapsedSinceExport / totalSec) * 100.0, 2.0, 99.5);
    }

    public static string FormatLiveCountdown(TimeSpan ts)
    {
        if (ts <= TimeSpan.Zero)
            return "DONE!";

        var days = (int)ts.TotalDays;
        if (days > 0)
            return $"{days}d {ts.Hours:00}h {ts.Minutes:00}m {ts.Seconds:00}s";
        if (ts.Hours > 0)
            return $"{ts.Hours}h {ts.Minutes:00}m {ts.Seconds:00}s";
        return $"{ts.Minutes:00}m {ts.Seconds:00}s";
    }
}
