using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace CocAutoplay.App.Controls;

public partial class RadialLootGauge : UserControl
{
    public static readonly StyledProperty<string> LabelProperty =
        AvaloniaProperty.Register<RadialLootGauge, string>(nameof(Label), "Loot");

    public static readonly StyledProperty<string> ValueDisplayProperty =
        AvaloniaProperty.Register<RadialLootGauge, string>(nameof(ValueDisplay), "0");

    public static readonly StyledProperty<string> SubtitleProperty =
        AvaloniaProperty.Register<RadialLootGauge, string>(nameof(Subtitle), "Today 0");

    public static readonly StyledProperty<double> FractionProperty =
        AvaloniaProperty.Register<RadialLootGauge, double>(nameof(Fraction), 0.0);

    public static readonly StyledProperty<IBrush> AccentBrushProperty =
        AvaloniaProperty.Register<RadialLootGauge, IBrush>(
            nameof(AccentBrush), new SolidColorBrush(Color.Parse("#38BDF8")));

    public string Label
    {
        get => GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    public string ValueDisplay
    {
        get => GetValue(ValueDisplayProperty);
        set => SetValue(ValueDisplayProperty, value);
    }

    public string Subtitle
    {
        get => GetValue(SubtitleProperty);
        set => SetValue(SubtitleProperty, value);
    }

    public double Fraction
    {
        get => GetValue(FractionProperty);
        set => SetValue(FractionProperty, value);
    }

    public IBrush AccentBrush
    {
        get => GetValue(AccentBrushProperty);
        set => SetValue(AccentBrushProperty, value);
    }

    public RadialLootGauge()
    {
        InitializeComponent();
        RefreshVisuals();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == LabelProperty ||
            change.Property == ValueDisplayProperty ||
            change.Property == SubtitleProperty ||
            change.Property == FractionProperty ||
            change.Property == AccentBrushProperty)
        {
            RefreshVisuals();
        }
    }

    private void RefreshVisuals()
    {
        if (ValueArc is null || GlowArc is null || ValueText is null ||
            PercentText is null || LabelText is null || SubText is null || DotIndicator is null)
            return;

        var clamped = double.IsFinite(Fraction) ? Math.Clamp(Fraction, 0.0, 1.0) : 0.0;
        var sweep = clamped <= 0.0 ? 0.0 : Math.Max(6.0, clamped * 270.0);
        var showArc = sweep > 0.0;

        ValueArc.IsVisible = showArc;
        GlowArc.IsVisible = showArc;
        ValueArc.SweepAngle = sweep;
        GlowArc.SweepAngle = sweep;
        ValueArc.Stroke = AccentBrush;
        GlowArc.Stroke = AccentBrush;
        DotIndicator.Fill = AccentBrush;

        ValueText.Text = ValueDisplay;
        PercentText.Text = $"{Math.Round(clamped * 100):0}%";
        LabelText.Text = Label;
        SubText.Text = Subtitle;
    }
}
