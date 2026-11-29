using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AudioSplitter;

public partial class RotaryDial : UserControl
{
    public static readonly DependencyProperty LabelProperty =
        DependencyProperty.Register(nameof(Label), typeof(string), typeof(RotaryDial),
            new PropertyMetadata("DIAL", (d, e) => ((RotaryDial)d).LabelText.Text = e.NewValue?.ToString() ?? ""));

    public static readonly DependencyProperty ValueProperty =
        DependencyProperty.Register(nameof(Value), typeof(double), typeof(RotaryDial),
            new PropertyMetadata(0.0, OnVisualPropertyChanged));

    public static readonly DependencyProperty MinimumProperty =
        DependencyProperty.Register(nameof(Minimum), typeof(double), typeof(RotaryDial),
            new PropertyMetadata(-12.0, OnVisualPropertyChanged));

    public static readonly DependencyProperty MaximumProperty =
        DependencyProperty.Register(nameof(Maximum), typeof(double), typeof(RotaryDial),
            new PropertyMetadata(12.0, OnVisualPropertyChanged));

    public static readonly DependencyProperty StepProperty =
        DependencyProperty.Register(nameof(Step), typeof(double), typeof(RotaryDial),
            new PropertyMetadata(1.0));

    public static readonly DependencyProperty DefaultValueProperty =
        DependencyProperty.Register(nameof(DefaultValue), typeof(double), typeof(RotaryDial),
            new PropertyMetadata(0.0));

    public static readonly DependencyProperty IsBipolarProperty =
        DependencyProperty.Register(nameof(IsBipolar), typeof(bool), typeof(RotaryDial),
            new PropertyMetadata(true, OnVisualPropertyChanged));

    public static readonly DependencyProperty UnitSuffixProperty =
        DependencyProperty.Register(nameof(UnitSuffix), typeof(string), typeof(RotaryDial),
            new PropertyMetadata(" dB", OnVisualPropertyChanged));

    public static readonly DependencyProperty AccentBrushProperty =
        DependencyProperty.Register(nameof(AccentBrush), typeof(Brush), typeof(RotaryDial),
            new PropertyMetadata(new SolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xF6)), OnVisualPropertyChanged));

    public event EventHandler<double>? ValueChanged;

    private bool _isDragging;
    private Point _dragStartPoint;
    private double _dragStartValue;

    public string Label
    {
        get => (string)GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, Math.Clamp(value, Minimum, Maximum));
    }

    public double Minimum
    {
        get => (double)GetValue(MinimumProperty);
        set => SetValue(MinimumProperty, value);
    }

    public double Maximum
    {
        get => (double)GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    public double Step
    {
        get => (double)GetValue(StepProperty);
        set => SetValue(StepProperty, value);
    }

    public double DefaultValue
    {
        get => (double)GetValue(DefaultValueProperty);
        set => SetValue(DefaultValueProperty, value);
    }

    public bool IsBipolar
    {
        get => (bool)GetValue(IsBipolarProperty);
        set => SetValue(IsBipolarProperty, value);
    }

    public string UnitSuffix
    {
        get => (string)GetValue(UnitSuffixProperty);
        set => SetValue(UnitSuffixProperty, value);
    }

    public Brush AccentBrush
    {
        get => (Brush)GetValue(AccentBrushProperty);
        set => SetValue(AccentBrushProperty, value);
    }

    public RotaryDial()
    {
        InitializeComponent();
        TrackArc.Data = BuildArcGeometry(23.0, 23.0, 20.0, -135.0, 135.0);
        UpdateVisuals();
    }

    public void SetImaxMode(bool imax)
    {
        if (imax)
        {
            OuterKnob.Fill = new SolidColorBrush(Color.FromRgb(0x06, 0x04, 0x00));
            OuterKnob.Stroke = new SolidColorBrush(Color.FromRgb(0xE5, 0xA0, 0x0D));
            OuterKnob.Effect = null;
            InnerCap.Fill = new SolidColorBrush(Color.FromRgb(0x0C, 0x08, 0x00));
            InnerCap.Stroke = new SolidColorBrush(Color.FromRgb(0x8C, 0x60, 0x08));
            PointerNotch.CornerRadius = new CornerRadius(0);
            PointerNotch.Width = 3.0;
            TrackArc.StrokeStartLineCap = PenLineCap.Flat;
            TrackArc.StrokeEndLineCap = PenLineCap.Flat;
            TrackArc.StrokeDashArray = new DoubleCollection { 2.0, 1.5 };
            ValueArc.StrokeStartLineCap = PenLineCap.Flat;
            ValueArc.StrokeEndLineCap = PenLineCap.Flat;
            ValueArc.StrokeDashArray = new DoubleCollection { 2.0, 1.5 };
            ValueArc.Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = Color.FromRgb(0xFF, 0xA5, 0x00),
                BlurRadius = 6,
                ShadowDepth = 0,
                Opacity = 0.75
            };
        }
        else
        {
            OuterKnob.Fill = new LinearGradientBrush(
                new GradientStopCollection
                {
                    new GradientStop(Color.FromRgb(0x2A, 0x2A, 0x32), 0),
                    new GradientStop(Color.FromRgb(0x14, 0x14, 0x18), 0.55),
                    new GradientStop(Color.FromRgb(0x0B, 0x0B, 0x0E), 1)
                },
                new Point(0, 0),
                new Point(0, 1));
            OuterKnob.Stroke = new LinearGradientBrush(
                Color.FromRgb(0x52, 0x52, 0x5B),
                Color.FromRgb(0x18, 0x18, 0x1B),
                new Point(0, 0),
                new Point(0, 1));
            OuterKnob.Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 6,
                ShadowDepth = 2,
                Opacity = 0.65,
                Color = Colors.Black
            };
            InnerCap.Fill = new RadialGradientBrush(Color.FromRgb(0x27, 0x27, 0x2F), Color.FromRgb(0x13, 0x13, 0x17));
            InnerCap.Stroke = new SolidColorBrush(Color.FromRgb(0x27, 0x27, 0x2A));
            PointerNotch.CornerRadius = new CornerRadius(1.25);
            PointerNotch.Width = 2.5;
            TrackArc.StrokeStartLineCap = PenLineCap.Round;
            TrackArc.StrokeEndLineCap = PenLineCap.Round;
            TrackArc.StrokeDashArray = null;
            ValueArc.StrokeStartLineCap = PenLineCap.Round;
            ValueArc.StrokeEndLineCap = PenLineCap.Round;
            ValueArc.StrokeDashArray = null;
            ValueArc.Effect = null;
        }
    }

    private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var dial = (RotaryDial)d;
        dial.UpdateVisuals();
        if (e.Property == ValueProperty)
        {
            dial.ValueChanged?.Invoke(dial, dial.Value);
        }
    }

    private void UpdateVisuals()
    {
        double range = Math.Max(0.0001, Maximum - Minimum);
        double norm = Math.Clamp((Value - Minimum) / range, 0.0, 1.0);
        double angle = -135.0 + norm * 270.0;

        KnobRotation.Angle = angle;
        ValueArc.Stroke = AccentBrush;
        PointerNotch.Background = AccentBrush;

        if (IsBipolar)
        {
            double centerNorm = Math.Clamp((0.0 - Minimum) / range, 0.0, 1.0);
            double centerAngle = -135.0 + centerNorm * 270.0;
            ValueArc.Data = Math.Abs(angle - centerAngle) < 0.5
                ? Geometry.Empty
                : BuildArcGeometry(23.0, 23.0, 20.0, Math.Min(centerAngle, angle), Math.Max(centerAngle, angle));
        }
        else
        {
            ValueArc.Data = angle <= -134.5
                ? Geometry.Empty
                : BuildArcGeometry(23.0, 23.0, 20.0, -135.0, angle);
        }

        double rounded = Math.Round(Value);
        ValueText.Text = IsBipolar && rounded > 0
            ? $"+{rounded:0}{UnitSuffix}"
            : $"{rounded:0}{UnitSuffix}";
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (e.ClickCount == 2)
        {
            Value = DefaultValue;
            e.Handled = true;
            return;
        }

        _isDragging = true;
        _dragStartPoint = e.GetPosition(this);
        _dragStartValue = Value;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_isDragging) return;

        Point current = e.GetPosition(this);
        double deltaPx = (_dragStartPoint.Y - current.Y) + (current.X - _dragStartPoint.X) * 0.6;
        double range = Maximum - Minimum;
        double raw = _dragStartValue + (deltaPx / 120.0) * range;
        double stepped = Step > 0 ? Math.Round(raw / Step) * Step : raw;
        Value = Math.Clamp(stepped, Minimum, Maximum);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_isDragging)
        {
            _isDragging = false;
            ReleaseMouseCapture();
            e.Handled = true;
        }
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        double delta = e.Delta > 0 ? Step : -Step;
        Value = Math.Clamp(Value + delta, Minimum, Maximum);
        e.Handled = true;
    }

    private static Geometry BuildArcGeometry(double cx, double cy, double radius, double startAngleDeg, double endAngleDeg)
    {
        if (endAngleDeg - startAngleDeg < 0.5) return Geometry.Empty;

        // 0 deg = 12 o'clock (top)
        Point start = PolarToCartesian(cx, cy, radius, startAngleDeg);
        Point end = PolarToCartesian(cx, cy, radius, endAngleDeg);
        bool isLargeArc = (endAngleDeg - startAngleDeg) > 180.0;

        var fig = new PathFigure { StartPoint = start, IsClosed = false };
        fig.Segments.Add(new ArcSegment(end, new Size(radius, radius), 0, isLargeArc, SweepDirection.Clockwise, true));

        var geo = new PathGeometry();
        geo.Figures.Add(fig);
        return geo;
    }

    private static Point PolarToCartesian(double cx, double cy, double r, double angleDeg)
    {
        double rad = (angleDeg - 90.0) * Math.PI / 180.0;
        return new Point(cx + r * Math.Cos(rad), cy + r * Math.Sin(rad));
    }
}
