using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace AudioSplitter;

public partial class VolumeOsdWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExToolWindow = 0x00000080;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);

    private readonly DispatcherTimer _hideTimer;

    public VolumeOsdWindow()
    {
        InitializeComponent();

        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1400) };
        _hideTimer.Tick += (_, _) => FadeOut();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        int exStyle = GetWindowLong(hwnd, GwlExStyle);
        SetWindowLong(hwnd, GwlExStyle, exStyle | WsExTransparent | WsExNoActivate | WsExToolWindow);
    }

    public void ShowVolume(int masterPct, bool isMuted)
    {
        LevelBar.Value = isMuted ? 0 : Math.Clamp(masterPct, 0, 150);

        if (isMuted)
        {
            PercentText.Text = "MUTED";
            PercentText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F87171"));
            SpeakerIcon.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#EF4444"));
            LevelBar.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#EF4444"));
        }
        else
        {
            var successBrush = Application.Current.Resources["ThemeSuccessBrush"] as Brush ?? Brushes.LimeGreen;
            var rearBrush = Application.Current.Resources["ThemeRearAccentBrush"] as Brush ?? Brushes.Cyan;
            var fgBrush = Application.Current.Resources["ThemeFgBrush"] as Brush ?? Brushes.White;

            PercentText.Text = $"{masterPct}%";
            PercentText.Foreground = fgBrush;
            SpeakerIcon.Fill = masterPct > 100 ? rearBrush : successBrush;
            LevelBar.Foreground = masterPct > 100 ? rearBrush : successBrush;
        }

        PositionBottomCenter();

        if (!IsVisible)
        {
            Show();
        }

        RootCard.BeginAnimation(OpacityProperty, null);
        RootCard.Opacity = 1.0;

        _hideTimer.Stop();
        _hideTimer.Start();
    }

    private void PositionBottomCenter()
    {
        var workArea = SystemParameters.WorkArea;
        UpdateLayout();
        double w = ActualWidth > 0 ? ActualWidth : 300;
        double h = ActualHeight > 0 ? ActualHeight : 68;
        Left = workArea.Left + (workArea.Width - w) / 2.0;
        Top = workArea.Bottom - h - 36.0;
    }

    private void FadeOut()
    {
        _hideTimer.Stop();
        var anim = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(220));
        anim.Completed += (_, _) =>
        {
            if (!_hideTimer.IsEnabled)
            {
                Hide();
            }
        };
        RootCard.BeginAnimation(OpacityProperty, anim);
    }
}
