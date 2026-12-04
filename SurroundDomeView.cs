using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace AudioSplitter;

public sealed record DomeSpeakerState(
    bool Visible,
    double AzimuthDeg,   // 0 = Front Center, -45 = Front Left, +45 = Front Right, 180 = Rear
    double DistanceNorm, // 0.25 (near listener) .. 1.0 (dome rim)
    float Level,         // 0..1
    string Label,
    Color AccentColor);

/// <summary>
/// Interactive 3D perspective transparent acoustic dome visualizer showing directional
/// surround energy lobes and dynamic listener position (from Mic Auto-Sync or manual drag).
/// </summary>
public sealed class SurroundDomeView : Canvas
{
    public event EventHandler<(double NormX, double NormY)>? ListenerMoved;

    private double _listenerX = 0.0; // -0.6 .. +0.6 (left..right)
    private double _listenerY = 0.0; // -0.6 .. +0.6 (rear..front)
    private bool _isDragging;
    private bool _imaxMode;

    private Color _borderColor = Color.FromRgb(0x32, 0x32, 0x3A);
    private Color _fgColor = Color.FromRgb(0xE4, 0xE4, 0xE7);
    private Color _subtleColor = Color.FromRgb(0x71, 0x71, 0x7A);
    private Color _bgColor = Color.FromRgb(0x0B, 0x0B, 0x0E);

    private DomeSpeakerState _frontL = new(true, -38, 0.92, 0f, "FL", Color.FromRgb(0x3B, 0x82, 0xF6));
    private DomeSpeakerState _frontR = new(true, 38, 0.92, 0f, "FR", Color.FromRgb(0x3B, 0x82, 0xF6));
    private DomeSpeakerState _center = new(false, 0, 0.68, 0f, "C", Color.FromRgb(0x10, 0xB9, 0x81));
    private DomeSpeakerState _rear = new(true, 180, 0.92, 0f, "REAR", Color.FromRgb(0x06, 0xB6, 0xD4));
    private bool _isSurroundMode = true;

    public double ListenerX => _listenerX;
    public double ListenerY => _listenerY;

    public SurroundDomeView()
    {
        ClipToBounds = true;
        Background = Brushes.Transparent;
        Cursor = Cursors.Cross;
        ToolTip = "Click or drag to position Listener inside the acoustic dome (double-click to center)";

        SizeChanged += (_, _) => Redraw();
        MouseLeftButtonDown += OnMouseDown;
        MouseMove += OnMouseMove;
        MouseLeftButtonUp += OnMouseUp;
    }

    public void SetTheme(bool imax, Color border, Color fg, Color subtle, Color bg)
    {
        _imaxMode = imax;
        _borderColor = border;
        _fgColor = fg;
        _subtleColor = subtle;
        _bgColor = bg;
        Redraw();
    }

    public void SetListenerNormalized(double x, double y, bool notify = false)
    {
        _listenerX = Math.Clamp(x, -0.55, 0.55);
        _listenerY = Math.Clamp(y, -0.55, 0.55);
        Redraw();
        if (notify) ListenerMoved?.Invoke(this, (_listenerX, _listenerY));
    }

    public void UpdateState(
        DomeSpeakerState frontL,
        DomeSpeakerState frontR,
        DomeSpeakerState center,
        DomeSpeakerState rear,
        bool isSurroundMode)
    {
        _frontL = frontL;
        _frontR = frontR;
        _center = center;
        _rear = rear;
        _isSurroundMode = isSurroundMode;
        Redraw();
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            SetListenerNormalized(0.0, 0.0, notify: true);
            return;
        }
        _isDragging = true;
        CaptureMouse();
        UpdateListenerFromPoint(e.GetPosition(this));
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_isDragging)
        {
            UpdateListenerFromPoint(e.GetPosition(this));
        }
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDragging)
        {
            _isDragging = false;
            ReleaseMouseCapture();
        }
    }

    private void UpdateListenerFromPoint(Point p)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 20 || h < 20) return;

        double cx = w * 0.5;
        double cy = h * 0.62;
        double rx = w * 0.42;
        double ry = h * 0.27;

        double nx = (p.X - cx) / rx;
        double ny = -(p.Y - cy) / ry; // +Y = Front (upward on tilted floor)
        SetListenerNormalized(nx, ny, notify: true);
    }

    private void Redraw()
    {
        Children.Clear();
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 40 || h < 40) return;

        double cx = w * 0.5;
        double cy = h * 0.63;
        double rx = w * 0.43;
        double ry = h * 0.28;
        double domeHeight = h * 0.52;

        // 1. Floor ellipse (tilted 3D perspective)
        var floorFill = new RadialGradientBrush(
            Color.FromArgb(45, _borderColor.R, _borderColor.G, _borderColor.B),
            Color.FromArgb(10, _bgColor.R, _bgColor.G, _bgColor.B));
        var floor = new Ellipse
        {
            Width = rx * 2,
            Height = ry * 2,
            Fill = floorFill,
            Stroke = new SolidColorBrush(Color.FromArgb(110, _borderColor.R, _borderColor.G, _borderColor.B)),
            StrokeThickness = 1.0
        };
        SetLeft(floor, cx - rx);
        SetTop(floor, cy - ry);
        Children.Add(floor);

        // Inner reference ring (50% distance)
        var innerRing = new Ellipse
        {
            Width = rx,
            Height = ry,
            Stroke = new SolidColorBrush(Color.FromArgb(45, _subtleColor.R, _subtleColor.G, _subtleColor.B)),
            StrokeThickness = 0.8,
            StrokeDashArray = new DoubleCollection { 3, 3 }
        };
        SetLeft(innerRing, cx - rx * 0.5);
        SetTop(innerRing, cy - ry * 0.5);
        Children.Add(innerRing);

        // 2. 3D Transparent Dome Wireframe Ribs (meridian arcs + latitude ring)
        var ribBrush = new SolidColorBrush(Color.FromArgb(58, _borderColor.R, _borderColor.G, _borderColor.B));
        // Main front-to-back arch & left-to-right arch
        AddDomeArch(cx, cy, rx, 0, domeHeight, ribBrush);
        AddDomeArch(cx, cy, 0, ry, domeHeight, ribBrush);
        AddDomeArch(cx, cy, rx * 0.707, ry * 0.707, domeHeight, ribBrush);
        AddDomeArch(cx, cy, -rx * 0.707, ry * 0.707, domeHeight, ribBrush);

        // Mid-elevation latitude ring (at 55% dome height)
        double latScale = 0.78;
        double latY = cy - domeHeight * 0.52;
        var latRing = new Ellipse
        {
            Width = rx * 2 * latScale,
            Height = ry * 2 * latScale,
            Stroke = new SolidColorBrush(Color.FromArgb(40, _borderColor.R, _borderColor.G, _borderColor.B)),
            StrokeThickness = 0.8
        };
        SetLeft(latRing, cx - rx * latScale);
        SetTop(latRing, latY - ry * latScale);
        Children.Add(latRing);

        // 3. Directional Sound Lobes (from speakers toward Listener inside the 3D dome)
        Point listenerPt = ProjectFloor(_listenerX, _listenerY, cx, cy, rx, ry);

        if (_isSurroundMode && (_rear.Level > 0.01f || _frontL.Level > 0.01f))
        {
            // Translucent dome surround shell glow proportional to rear ambient energy
            byte shellAlpha = (byte)Math.Clamp((int)(12 + _rear.Level * 55), 12, 68);
            var domeGlow = new Path
            {
                Data = BuildDomeSilhouette(cx, cy, rx, domeHeight),
                Fill = new LinearGradientBrush(
                    Color.FromArgb(shellAlpha, _rear.AccentColor.R, _rear.AccentColor.G, _rear.AccentColor.B),
                    Color.FromArgb(4, _frontL.AccentColor.R, _frontL.AccentColor.G, _frontL.AccentColor.B),
                    new Point(0.5, 0),
                    new Point(0.5, 1))
            };
            Children.Add(domeGlow);
        }

        DrawSpeakerAndLobe(_rear, listenerPt, cx, cy, rx, ry, domeHeight);
        DrawSpeakerAndLobe(_center, listenerPt, cx, cy, rx, ry, domeHeight);
        DrawSpeakerAndLobe(_frontL, listenerPt, cx, cy, rx, ry, domeHeight);
        DrawSpeakerAndLobe(_frontR, listenerPt, cx, cy, rx, ry, domeHeight);

        // 4. Listener node (crosshair + dot)
        var lRing = new Ellipse
        {
            Width = 14,
            Height = 14,
            Fill = new SolidColorBrush(Color.FromArgb(200, _bgColor.R, _bgColor.G, _bgColor.B)),
            Stroke = new SolidColorBrush(_fgColor),
            StrokeThickness = 1.4
        };
        SetLeft(lRing, listenerPt.X - 7);
        SetTop(lRing, listenerPt.Y - 7);
        Children.Add(lRing);

        var lDot = new Ellipse
        {
            Width = 4,
            Height = 4,
            Fill = new SolidColorBrush(_fgColor)
        };
        SetLeft(lDot, listenerPt.X - 2);
        SetTop(lDot, listenerPt.Y - 2);
        Children.Add(lDot);
    }

    private void DrawSpeakerAndLobe(
        DomeSpeakerState spk,
        Point listenerPt,
        double cx,
        double cy,
        double rx,
        double ry,
        double domeHeight)
    {
        if (!spk.Visible) return;

        double rad = spk.AzimuthDeg * Math.PI / 180.0;
        double nx = Math.Sin(rad) * spk.DistanceNorm;
        double ny = Math.Cos(rad) * spk.DistanceNorm; // +Y = Front (up), -Y = Rear (down)
        Point spkPt = ProjectFloor(nx, ny, cx, cy, rx, ry);

        // Directional acoustic wedge/beam from speaker to listener
        double dx = listenerPt.X - spkPt.X;
        double dy = listenerPt.Y - spkPt.Y;
        double len = Math.Max(1.0, Math.Sqrt(dx * dx + dy * dy));
        double px = -dy / len;
        double py = dx / len;

        double spread = 12.0 + spk.Level * 22.0;
        byte alpha = (byte)Math.Clamp((int)(18 + spk.Level * 135), 18, 155);

        // 3D lobe: speaker -> listener-left -> dome-arc-crest -> listener-right
        double crestY = (spkPt.Y + listenerPt.Y) * 0.5 - domeHeight * (0.16 + spk.Level * 0.18);
        var lobeGeo = new StreamGeometry();
        using (var ctx = lobeGeo.Open())
        {
            ctx.BeginFigure(spkPt, true, true);
            ctx.QuadraticBezierTo(
                new Point((spkPt.X + listenerPt.X) * 0.5 + px * spread * 0.6, crestY),
                new Point(listenerPt.X + px * spread, listenerPt.Y + py * spread),
                true, false);
            ctx.LineTo(new Point(listenerPt.X - px * spread, listenerPt.Y - py * spread), true, false);
            ctx.QuadraticBezierTo(
                new Point((spkPt.X + listenerPt.X) * 0.5 - px * spread * 0.6, crestY),
                spkPt,
                true, false);
        }
        lobeGeo.Freeze();

        var lobePath = new Path
        {
            Data = lobeGeo,
            Fill = new LinearGradientBrush(
                Color.FromArgb(alpha, spk.AccentColor.R, spk.AccentColor.G, spk.AccentColor.B),
                Color.FromArgb(6, spk.AccentColor.R, spk.AccentColor.G, spk.AccentColor.B),
                new Point(0.5, 0),
                new Point(0.5, 1))
        };
        Children.Add(lobePath);

        // Speaker marker
        double sz = _imaxMode ? 8 : 9;
        Shape marker = _imaxMode
            ? new Rectangle { Width = sz, Height = sz, Fill = new SolidColorBrush(spk.AccentColor), Stroke = new SolidColorBrush(_bgColor), StrokeThickness = 1 }
            : new Ellipse { Width = sz, Height = sz, Fill = new SolidColorBrush(spk.AccentColor), Stroke = new SolidColorBrush(_bgColor), StrokeThickness = 1.2 };
        SetLeft(marker, spkPt.X - sz * 0.5);
        SetTop(marker, spkPt.Y - sz * 0.5);
        Children.Add(marker);

        // Crisp micro-label
        var lbl = new TextBlock
        {
            Text = spk.Label,
            FontSize = 8.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(spk.AccentColor)
        };
        SetLeft(lbl, spkPt.X + 7);
        SetTop(lbl, spkPt.Y - 6);
        Children.Add(lbl);
    }

    private static Point ProjectFloor(double nx, double ny, double cx, double cy, double rx, double ry) =>
        new(cx + nx * rx, cy - ny * ry);

    private void AddDomeArch(double cx, double cy, double endDx, double endDy, double domeHeight, Brush brush)
    {
        var p1 = new Point(cx - endDx, cy + endDy);
        var p2 = new Point(cx + endDx, cy - endDy);
        var ctrl = new Point(cx, cy - domeHeight * 1.95);

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(p1, false, false);
            ctx.QuadraticBezierTo(ctrl, p2, true, false);
        }
        geo.Freeze();

        Children.Add(new Path
        {
            Data = geo,
            Stroke = brush,
            StrokeThickness = 0.85,
            StrokeDashArray = _imaxMode ? new DoubleCollection { 2, 2 } : null
        });
    }

    private static Geometry BuildDomeSilhouette(double cx, double cy, double rx, double domeHeight)
    {
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(new Point(cx - rx, cy), true, true);
            ctx.QuadraticBezierTo(new Point(cx, cy - domeHeight * 1.95), new Point(cx + rx, cy), true, false);
            ctx.LineTo(new Point(cx - rx, cy), false, false);
        }
        geo.Freeze();
        return geo;
    }
}
