using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace CocAutoplay.App.Controls;

public partial class RadialLootGauge : UserControl
{
    public static readonly StyledProperty<string> LabelProperty =
        AvaloniaProperty.Register<RadialLootGauge, string>(nameof(Label), "Loot");

    public static readonly StyledProperty<string> ValueDisplayProperty =
        AvaloniaProperty.Register<RadialLootGauge, string>(nameof(ValueDisplay), "0");

    public static readonly StyledProperty<string> SubtitleProperty =
        AvaloniaProperty.Register<RadialLootGauge, string>(nameof(Subtitle), "0 total");

    public static readonly StyledProperty<double> FractionProperty =
        AvaloniaProperty.Register<RadialLootGauge, double>(nameof(Fraction), 0.0);

    public static readonly StyledProperty<IBrush> AccentBrushProperty =
        AvaloniaProperty.Register<RadialLootGauge, IBrush>(
            nameof(AccentBrush), new SolidColorBrush(Color.Parse("#E0AC3A")));

    private double _displayedFraction;
    private double _animFrom;
    private double _animTarget;
    private DateTimeOffset _animStart;
    private DispatcherTimer? _animTimer;
    private static readonly TimeSpan AnimDuration = TimeSpan.FromMilliseconds(260);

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
        _displayedFraction = 0.0;
        RefreshVisuals(0.0);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        StopAnimation();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FractionProperty)
        {
            var next = double.IsFinite(Fraction) ? Math.Clamp(Fraction, 0.0, 1.0) : 0.0;
            // In headless screenshot rendering (no visual tree loaded yet), snap immediately so captures show final state.
            if (!IsLoaded || Math.Abs(next - _displayedFraction) < 0.005)
            {
                StopAnimation();
                _displayedFraction = next;
                RefreshVisuals(next);
                return;
            }

            StartAnimation(next);
            return;
        }

        if (change.Property == LabelProperty ||
            change.Property == ValueDisplayProperty ||
            change.Property == SubtitleProperty ||
            change.Property == AccentBrushProperty)
        {
            RefreshVisuals(_displayedFraction);
        }
    }

    private void StartAnimation(double target)
    {
        _animFrom = _displayedFraction;
        _animTarget = target;
        _animStart = DateTimeOffset.UtcNow;

        if (_animTimer is null)
        {
            _animTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _animTimer.Tick += OnAnimationTick;
        }

        if (!_animTimer.IsEnabled)
            _animTimer.Start();
    }

    private void OnAnimationTick(object? sender, EventArgs e)
    {
        var t = (DateTimeOffset.UtcNow - _animStart).TotalMilliseconds / AnimDuration.TotalMilliseconds;
        if (t >= 1.0)
        {
            StopAnimation();
            _displayedFraction = _animTarget;
            RefreshVisuals(_displayedFraction);
            return;
        }

        // Cubic ease-out
        var eased = 1.0 - Math.Pow(1.0 - Math.Clamp(t, 0.0, 1.0), 3.0);
        _displayedFraction = _animFrom + (_animTarget - _animFrom) * eased;
        RefreshVisuals(_displayedFraction);
    }

    private void StopAnimation()
    {
        if (_animTimer is { IsEnabled: true })
            _animTimer.Stop();
    }

    private void RefreshVisuals(double fraction)
    {
        if (ValueArc is null || ValueText is null || PercentText is null ||
            LabelText is null || SubText is null || DotIndicator is null)
            return;

        var clamped = double.IsFinite(fraction) ? Math.Clamp(fraction, 0.0, 1.0) : 0.0;
        var sweep = clamped <= 0.0 ? 0.0 : Math.Max(4.0, clamped * 260.0);

        ValueArc.IsVisible = sweep > 0.0;
        ValueArc.SweepAngle = sweep;
        ValueArc.Stroke = AccentBrush;
        DotIndicator.Background = AccentBrush;

        ValueText.Text = ValueDisplay;
        PercentText.Text = $"{Math.Round(clamped * 100):0}%";
        LabelText.Text = Label;
        SubText.Text = Subtitle;
    }
}
