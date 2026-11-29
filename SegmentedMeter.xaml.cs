using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AudioSplitter;

public partial class SegmentedMeter : UserControl
{
    public static readonly DependencyProperty ValueProperty =
        DependencyProperty.Register(nameof(Value), typeof(double), typeof(SegmentedMeter),
            new PropertyMetadata(0.0, (d, _) => ((SegmentedMeter)d).UpdateBars()));

    public static readonly DependencyProperty PrimaryColorProperty =
        DependencyProperty.Register(nameof(PrimaryColor), typeof(Color), typeof(SegmentedMeter),
            new PropertyMetadata(Color.FromRgb(0x10, 0xB9, 0x81), (d, _) => ((SegmentedMeter)d).RebuildBrushes()));

    public static readonly DependencyProperty OffColorProperty =
        DependencyProperty.Register(nameof(OffColor), typeof(Color), typeof(SegmentedMeter),
            new PropertyMetadata(Color.FromRgb(0x1C, 0x1C, 0x22), (d, _) => ((SegmentedMeter)d).RebuildBrushes()));

    private const int BarCount = 32;
    private readonly Border[] _bars = new Border[BarCount];
    private Brush _offBrush = new SolidColorBrush(Color.FromRgb(0x1C, 0x1C, 0x22));
    private Brush _lowBrush = Brushes.Transparent;
    private Brush _midBrush = Brushes.Transparent;
    private Brush _peakBrush = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, Math.Clamp(value, 0.0, 1.0));
    }

    public Color PrimaryColor
    {
        get => (Color)GetValue(PrimaryColorProperty);
        set => SetValue(PrimaryColorProperty, value);
    }

    public Color OffColor
    {
        get => (Color)GetValue(OffColorProperty);
        set => SetValue(OffColorProperty, value);
    }

    public SegmentedMeter()
    {
        InitializeComponent();

        for (int i = 0; i < BarCount; i++)
        {
            var bar = new Border
            {
                Margin = new Thickness(1, 0, 1, 0),
                CornerRadius = new CornerRadius(1.5),
                Background = _offBrush
            };
            _bars[i] = bar;
            BarsGrid.Children.Add(bar);
        }

        RebuildBrushes();
        UpdateBars();
    }

    public void SetSegmentRadius(double radius)
    {
        var cr = new CornerRadius(radius);
        for (int i = 0; i < BarCount; i++)
        {
            _bars[i].CornerRadius = cr;
        }
    }

    private void RebuildBrushes()
    {
        _offBrush = new SolidColorBrush(OffColor);
        _lowBrush = new SolidColorBrush(PrimaryColor);
        _midBrush = new SolidColorBrush(Color.FromArgb(
            255,
            (byte)Math.Min(255, PrimaryColor.R + 45),
            (byte)Math.Min(255, PrimaryColor.G + 45),
            (byte)Math.Min(255, PrimaryColor.B + 45)));
        UpdateBars();
    }

    private void UpdateBars()
    {
        // Perceptual curve so quiet/medium audio still animates cleanly across bars
        double curved = Math.Pow(Math.Clamp(Value, 0.0, 1.0), 0.62);
        int litCount = (int)Math.Round(curved * BarCount);

        for (int i = 0; i < BarCount; i++)
        {
            if (i < litCount)
            {
                if (i >= (int)(BarCount * 0.86))
                {
                    _bars[i].Background = _peakBrush;
                }
                else if (i >= (int)(BarCount * 0.62))
                {
                    _bars[i].Background = _midBrush;
                }
                else
                {
                    _bars[i].Background = _lowBrush;
                }
            }
            else
            {
                _bars[i].Background = _offBrush;
            }
        }
    }
}
