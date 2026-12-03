using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace AudioSplitter;

public partial class MainWindow : Window
{
    private sealed record DeviceEntry(MMDevice Device, string DisplayName)
    {
        public override string ToString() => DisplayName;
    }

    private const int WmHotkey = 0x0312;
    private const int WmSizing = 0x0214;
    private const int WmszLeft = 1;
    private const int WmszRight = 2;
    private const int WmszTop = 3;
    private const int WmszTopLeft = 4;
    private const int WmszTopRight = 5;
    private const int WmszBottom = 6;
    private const int WmszBottomLeft = 7;
    private const int WmszBottomRight = 8;

    private double _designAspectRatio = 940.0 / 685.0;

    [StructLayout(LayoutKind.Sequential)]
    private struct WinRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }
    private const int HotkeyVolUpId = 9001;
    private const int HotkeyVolDownId = 9002;
    private const int HotkeyMuteId = 9003;

    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModNoRepeat = 0x4000;

    private const uint VkPageUp = 0x21;
    private const uint VkPageDown = 0x22;
    private const uint VkEnd = 0x23;
    private const uint VkUp = 0x26;
    private const uint VkDown = 0x28;
    private const uint VkM = 0x4D;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaBorderColor = 34;
    private const int DwmwaCaptionColor = 35;
    private const int DwmwaTextColor = 36;

    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly RouterConfig _config;
    private readonly DispatcherTimer _meterTimer;
    private readonly VolumeOsdWindow _osdWindow = new();

    private Forms.NotifyIcon? _trayIcon;
    private Forms.ToolStripMenuItem? _trayToggleRoutingItem;
    private Forms.ToolStripMenuItem? _traySyncClickItem;
    private Forms.ToolStripMenuItem? _trayAutoStartItem;
    private Drawing.Icon? _trayIconHandle;

    private AudioRouterEngine? _engine;
    private HwndSource? _hwndSource;
    private float _smoothFrontLevel;
    private float _smoothCenterLevel;
    private float _smoothRearLevel;
    private bool _suppressEvents;
    private bool _isCalibrating;
    private bool _isExplicitExit;
    private bool _shownTrayHint;
    private string? _renamingPresetName;
    private long _lastVolHotkeyTicks;
    private long _volHotkeyHoldStartTicks;
    private int _lastVolHotkeyDirection;
    private readonly List<System.Windows.Shapes.Rectangle> _pixelPool = new();

    public MainWindow(bool startMinimized = false)
    {
        _suppressEvents = true;
        _config = RouterConfig.Load();
        ThemeManager.Apply(_config.Theme);

        InitializeComponent();
        InitializePixelGlowPool();
        ApplyThemeVisuals(_config.Theme);
        InitializeTrayIcon();

        PopulateDevices();
        SeedVolumeDefaultsFromDevices();
        LoadConfigIntoUi();
        RefreshPresetList();

        _suppressEvents = false;

        _meterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        _meterTimer.Tick += MeterTimer_Tick;
        _meterTimer.Start();

        KeyDown += MainWindow_KeyDown;
        Closing += MainWindow_Closing;
        PreviewMouseMove += MainWindow_MouseMove;
        Loaded += (_, _) => FitToScreenWorkArea();

        if (startMinimized)
        {
            // Ensure HWND + hotkeys initialize even when hidden in tray, and auto-start routing
            var helper = new WindowInteropHelper(this);
            helper.EnsureHandle();
            AutoStartRoutingSilently();
        }
    }

    private void InitializeTrayIcon()
    {
        _trayIconHandle = CreateAppTrayIcon();

        var menu = new Forms.ContextMenuStrip();

        var openItem = new Forms.ToolStripMenuItem("Open AudioSplitter")
        {
            Font = new Drawing.Font("Segoe UI", 9f, Drawing.FontStyle.Bold)
        };
        openItem.Click += (_, _) => RestoreFromTray();

        _trayToggleRoutingItem = new Forms.ToolStripMenuItem("Start Routing");
        _trayToggleRoutingItem.Click += (_, _) => Dispatcher.Invoke(() => StartStopButton_Click(this, new RoutedEventArgs()));

        _traySyncClickItem = new Forms.ToolStripMenuItem("Sync Click (T)") { Enabled = false };
        _traySyncClickItem.Click += (_, _) => Dispatcher.Invoke(() => _engine?.TriggerSyncPulse());

        _trayAutoStartItem = new Forms.ToolStripMenuItem("Run at Windows Startup")
        {
            CheckOnClick = true,
            Checked = StartupHelper.IsAutoStartEnabled()
        };
        _trayAutoStartItem.CheckedChanged += (_, _) =>
        {
            bool desired = _trayAutoStartItem.Checked;
            if (!StartupHelper.SetAutoStartEnabled(desired))
            {
                _trayAutoStartItem.Checked = !desired;
            }
        };

        var exitItem = new Forms.ToolStripMenuItem("Exit");
        exitItem.Click += (_, _) => Dispatcher.Invoke(ExitApplication);

        menu.Items.Add(openItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_trayToggleRoutingItem);
        menu.Items.Add(_traySyncClickItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_trayAutoStartItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(exitItem);

        _trayIcon = new Forms.NotifyIcon
        {
            Icon = _trayIconHandle,
            Text = "AudioSplitter — Stopped",
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();
        _trayIcon.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left)
            {
                RestoreFromTray();
            }
        };
    }

    private static Drawing.Icon CreateAppTrayIcon()
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exePath))
            {
                var exeIcon = Drawing.Icon.ExtractAssociatedIcon(exePath);
                if (exeIcon != null) return exeIcon;
            }
        }
        catch
        {
            // Fall back to programmatic icon
        }

        using var bmp = new Drawing.Bitmap(32, 32);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var bgBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(9, 9, 11));
            g.FillEllipse(bgBrush, 1, 1, 30, 30);

            using var ringPen = new Drawing.Pen(Drawing.Color.FromArgb(39, 39, 42), 1.5f);
            g.DrawEllipse(ringPen, 1.5f, 1.5f, 29, 29);

            using var stemPen = new Drawing.Pen(Drawing.Color.FromArgb(16, 185, 129), 3f);
            using var frontPen = new Drawing.Pen(Drawing.Color.FromArgb(59, 130, 246), 2.5f);
            using var rearPen = new Drawing.Pen(Drawing.Color.FromArgb(6, 182, 212), 2.5f);
            using var nodeBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(250, 250, 250));
            g.DrawLine(stemPen, 5, 16, 13, 16);
            g.DrawLine(frontPen, 13, 16, 25, 9);
            g.DrawLine(rearPen, 13, 16, 25, 23);
            g.FillEllipse(nodeBrush, 11, 13, 6, 6);
        }

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var temp = Drawing.Icon.FromHandle(hIcon);
            return (Drawing.Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    public void RestoreFromTray()
    {
        if (!IsVisible)
        {
            Show();
        }
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    private void AutoStartRoutingSilently()
    {
        if (!string.IsNullOrEmpty(_config.CaptureDeviceId)
            && !string.IsNullOrEmpty(_config.FrontDeviceId)
            && !string.IsNullOrEmpty(_config.RearDeviceId))
        {
            StartEngine(showErrorDialog: false);
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        _hwndSource = HwndSource.FromHwnd(handle);
        _hwndSource?.AddHook(WndProc);
        ApplyTitleBarTheme(_config.Theme);
        RegisterGlobalHotkeys();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmSizing && lParam != IntPtr.Zero)
        {
            var rect = Marshal.PtrToStructure<WinRect>(lParam);
            int edge = wParam.ToInt32();
            int width = rect.Right - rect.Left;
            int height = rect.Bottom - rect.Top;

            if (edge == WmszLeft || edge == WmszRight)
            {
                height = (int)Math.Round(width / _designAspectRatio);
                rect.Bottom = rect.Top + height;
            }
            else if (edge == WmszTop || edge == WmszBottom)
            {
                width = (int)Math.Round(height * _designAspectRatio);
                rect.Right = rect.Left + width;
            }
            else
            {
                height = (int)Math.Round(width / _designAspectRatio);
                if (edge == WmszTopLeft || edge == WmszTopRight)
                {
                    rect.Top = rect.Bottom - height;
                }
                else
                {
                    rect.Bottom = rect.Top + height;
                }
            }

            Marshal.StructureToPtr(rect, lParam, fDeleteOld: false);
            handled = true;
            return new IntPtr(1);
        }

        if (msg == WmHotkey)
        {
            int id = wParam.ToInt32();
            if (id == HotkeyVolUpId)
            {
                int step = ComputeDynamicVolumeStep(+1);
                MasterVolSlider.Value = Math.Clamp(Math.Round(MasterVolSlider.Value) + step, 0, 150);
                _osdWindow.ShowVolume((int)Math.Round(MasterVolSlider.Value), _config.MasterMuted);
                handled = true;
            }
            else if (id == HotkeyVolDownId)
            {
                int step = ComputeDynamicVolumeStep(-1);
                MasterVolSlider.Value = Math.Clamp(Math.Round(MasterVolSlider.Value) - step, 0, 150);
                _osdWindow.ShowVolume((int)Math.Round(MasterVolSlider.Value), _config.MasterMuted);
                handled = true;
            }
            else if (id == HotkeyMuteId)
            {
                ToggleMasterMute();
                _osdWindow.ShowVolume((int)Math.Round(MasterVolSlider.Value), _config.MasterMuted);
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    private int ComputeDynamicVolumeStep(int direction)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        double elapsedSinceLastMs = _lastVolHotkeyTicks == 0
            ? 9999.0
            : System.Diagnostics.Stopwatch.GetElapsedTime(_lastVolHotkeyTicks, now).TotalMilliseconds;

        if (elapsedSinceLastMs > 350.0 || direction != _lastVolHotkeyDirection)
        {
            _volHotkeyHoldStartTicks = now;
            _lastVolHotkeyTicks = now;
            _lastVolHotkeyDirection = direction;
            return 1;
        }

        _lastVolHotkeyTicks = now;
        double holdSec = System.Diagnostics.Stopwatch.GetElapsedTime(_volHotkeyHoldStartTicks, now).TotalSeconds;
        return (int)Math.Clamp(Math.Round(Math.Pow(2.0, holdSec * 2.2)), 1, 15);
    }

    private void RegisterGlobalHotkeys()
    {
        if (_hwndSource == null) return;
        IntPtr handle = _hwndSource.Handle;

        UnregisterHotKey(handle, HotkeyVolUpId);
        UnregisterHotKey(handle, HotkeyVolDownId);
        UnregisterHotKey(handle, HotkeyMuteId);

        if (_config.HotkeyScheme == HotkeyScheme.Disabled)
        {
            HotkeyStatusText.Text = "Off";
            HotkeyStatusText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#94A3B8"));
            return;
        }

        (uint mods, uint upKey, uint downKey, uint muteKey) = _config.HotkeyScheme switch
        {
            HotkeyScheme.AltShiftUpDown => (ModAlt | ModShift, VkUp, VkDown, VkM),
            HotkeyScheme.CtrlShiftUpDown => (ModControl | ModShift, VkUp, VkDown, VkM),
            _ => (ModControl | ModAlt, VkPageUp, VkPageDown, VkEnd)
        };

        bool ok1 = RegisterHotKey(handle, HotkeyVolUpId, mods, upKey);
        bool ok2 = RegisterHotKey(handle, HotkeyVolDownId, mods, downKey);
        bool ok3 = RegisterHotKey(handle, HotkeyMuteId, mods | ModNoRepeat, muteKey);

        if (ok1 && ok2 && ok3)
        {
            HotkeyStatusText.Text = "Active";
            HotkeyStatusText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#86EFAC"));
        }
        else
        {
            HotkeyStatusText.Text = "Conflict (pick another)";
            HotkeyStatusText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FBBF24"));
        }
    }

    private void SeedVolumeDefaultsFromDevices()
    {
        if (!_config.FrontVolumePct.HasValue)
        {
            var front = (FrontCombo.SelectedItem as DeviceEntry)?.Device;
            _config.FrontVolumePct = ReadDeviceVolumePct(front, 100);
        }

        if (!_config.CenterVolumePct.HasValue)
        {
            var center = (CenterCombo.SelectedItem as DeviceEntry)?.Device;
            _config.CenterVolumePct = ReadDeviceVolumePct(center, 100);
        }

        if (!_config.RearVolumePct.HasValue)
        {
            var rear = (RearCombo.SelectedItem as DeviceEntry)?.Device;
            _config.RearVolumePct = ReadDeviceVolumePct(rear, 100);
        }
    }

    private static int ReadDeviceVolumePct(MMDevice? device, int fallback)
    {
        if (device == null) return fallback;
        try
        {
            return (int)Math.Round(device.AudioEndpointVolume.MasterVolumeLevelScalar * 100f);
        }
        catch
        {
            return fallback;
        }
    }

    private void LoadConfigIntoUi()
    {
        bool prev = _suppressEvents;
        _suppressEvents = true;

        SetupModeCombo.SelectedIndex = _config.SetupMode == SetupMode.SurroundTriple ? 1 : 0;
        ApplySetupModeUi();

        FrontDelaySlider.Value = Math.Clamp(_config.FrontDelayMs, 0, 600);
        CenterDelaySlider.Value = Math.Clamp(_config.CenterDelayMs, 0, 600);
        RearDelaySlider.Value = Math.Clamp(_config.RearDelayMs, 0, 600);
        FrontVolSlider.Value = Math.Clamp(_config.FrontVolumePct ?? 100, 0, 200);
        CenterVolSlider.Value = Math.Clamp(_config.CenterVolumePct ?? 100, 0, 200);
        RearVolSlider.Value = Math.Clamp(_config.RearVolumePct ?? 100, 0, 200);
        MasterVolSlider.Value = Math.Clamp(_config.MasterVolumePct, 0, 150);

        FrontDelayValueText.Text = $"{(int)FrontDelaySlider.Value} ms";
        CenterDelayValueText.Text = $"{(int)CenterDelaySlider.Value} ms";
        RearDelayValueText.Text = $"{(int)RearDelaySlider.Value} ms";

        FrontBassDial.Value = Math.Clamp(_config.FrontBassDb, -12, 12);
        FrontTrebleDial.Value = Math.Clamp(_config.FrontTrebleDb, -12, 12);
        FrontWidthDial.Value = Math.Clamp(_config.FrontWidthPct, 0, 200);
        CenterBassDial.Value = Math.Clamp(_config.CenterBassDb, -12, 12);
        CenterTrebleDial.Value = Math.Clamp(_config.CenterTrebleDb, -12, 12);
        CenterWidthDial.Value = Math.Clamp(_config.CenterWidthPct, 0, 200);
        RearBassDial.Value = Math.Clamp(_config.RearBassDb, -12, 12);
        RearTrebleDial.Value = Math.Clamp(_config.RearTrebleDb, -12, 12);
        RearWidthDial.Value = Math.Clamp(_config.RearWidthPct, 0, 200);
        CenterRoleCombo.SelectedIndex = _config.CenterRole == CenterChannelRole.FrontFill ? 1 : 0;
        UpdateDiagramChips();

        UpdateVolumeLabels((int)FrontVolSlider.Value, (int)CenterVolSlider.Value, (int)RearVolSlider.Value);
        UpdateMasterUi();
        UpdatePresetActionButtons();

        RearLoudnessCheck.IsChecked = _config.RearLoudnessBoost;
        CinemaDspCheck.IsChecked = _config.CinemaSurroundDsp;
        RearModeCombo.SelectedIndex = _config.RearMode == RearChannelMode.AmbientSurround ? 0 : 1;
        BufferProfileCombo.SelectedIndex = _config.BufferProfile switch
        {
            BufferProfile.LowLatency => 0,
            BufferProfile.UltraStable => 2,
            _ => 1
        };
        HotkeyCombo.SelectedIndex = _config.HotkeyScheme switch
        {
            HotkeyScheme.AltShiftUpDown => 1,
            HotkeyScheme.CtrlShiftUpDown => 2,
            HotkeyScheme.Disabled => 3,
            _ => 0
        };
        ThemeCombo.SelectedIndex = _config.Theme == AppTheme.ImaxAmber ? 1 : 0;

        UpdateDeviceBadgesAndWarnings();
        _suppressEvents = prev;
    }

    private void PopulateDevices()
    {
        bool prev = _suppressEvents;
        _suppressEvents = true;

        var renderDevices = _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).ToList();
        var captureDevices = _enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).ToList();

        var sourceEntries = renderDevices
            .Concat(captureDevices)
            .Select(d => new DeviceEntry(d, $"{d.FriendlyName} [{d.DataFlow}, {d.AudioClient.MixFormat.SampleRate}Hz/{d.AudioClient.MixFormat.Channels}ch]"))
            .ToList();

        var outputEntries = renderDevices
            .Select(d =>
            {
                var profile = DeviceClassifier.Classify(d);
                return new DeviceEntry(d, $"{d.FriendlyName} [{d.AudioClient.MixFormat.SampleRate}Hz/{d.AudioClient.MixFormat.Channels}ch · {profile.ShortTag}]");
            })
            .ToList();

        var micEntries = captureDevices
            .Select(d => new DeviceEntry(d, $"{d.FriendlyName} [{d.AudioClient.MixFormat.SampleRate}Hz/{d.AudioClient.MixFormat.Channels}ch]"))
            .ToList();

        CaptureCombo.ItemsSource = sourceEntries;
        FrontCombo.ItemsSource = outputEntries;
        CenterCombo.ItemsSource = outputEntries.ToList();
        RearCombo.ItemsSource = outputEntries.ToList();
        MicCombo.ItemsSource = micEntries;

        CaptureCombo.SelectedItem = FindOrDefault(sourceEntries, _config.CaptureDeviceId,
            d => d.FriendlyName.StartsWith("CABLE Input", StringComparison.OrdinalIgnoreCase)
              || d.FriendlyName.Contains("Speakers (VB-Audio", StringComparison.OrdinalIgnoreCase),
            d => d.FriendlyName.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase) || d.FriendlyName.Contains("CABLE", StringComparison.OrdinalIgnoreCase));

        FrontCombo.SelectedItem = FindOrDefault(outputEntries, _config.FrontDeviceId,
            d => d.FriendlyName.Contains("Edifier", StringComparison.OrdinalIgnoreCase),
            d => d.FriendlyName.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase));

        CenterCombo.SelectedItem = FindOrDefault(outputEntries, _config.CenterDeviceId,
            d => DeviceClassifier.Classify(d).Type == SpeakerDeviceType.LaptopInternal,
            d => d.FriendlyName.Contains("Realtek", StringComparison.OrdinalIgnoreCase));

        RearCombo.SelectedItem = FindOrDefault(outputEntries, _config.RearDeviceId,
            d => d.FriendlyName.Contains("Lumio", StringComparison.OrdinalIgnoreCase) || d.FriendlyName.Contains("Arc", StringComparison.OrdinalIgnoreCase),
            d => d.FriendlyName.Contains("JBL", StringComparison.OrdinalIgnoreCase) || d.FriendlyName.Contains("HDMI", StringComparison.OrdinalIgnoreCase) || d.FriendlyName.Contains("Projector", StringComparison.OrdinalIgnoreCase));

        string? defaultMicId = null;
        try
        {
            defaultMicId = _enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications)?.ID;
        }
        catch { /* No default mic available */ }

        MicCombo.SelectedItem = FindOrDefault(micEntries, _config.CalibrationMicDeviceId ?? defaultMicId,
            d => d.ID == defaultMicId,
            d => d.FriendlyName.Contains("Microphone", StringComparison.OrdinalIgnoreCase));

        UpdateDeviceBadgesAndWarnings();
        _suppressEvents = prev;
    }

    private static DeviceEntry? FindOrDefault(
        List<DeviceEntry> entries,
        string? savedId,
        Func<MMDevice, bool> primaryMatch,
        Func<MMDevice, bool> secondaryMatch)
    {
        if (!string.IsNullOrEmpty(savedId))
        {
            var exact = entries.FirstOrDefault(e => e.Device.ID == savedId);
            if (exact != null) return exact;
        }

        return entries.FirstOrDefault(e => primaryMatch(e.Device))
            ?? entries.FirstOrDefault(e => secondaryMatch(e.Device))
            ?? entries.FirstOrDefault();
    }

    private void UpdateDeviceBadgesAndWarnings()
    {
        var capture = (CaptureCombo.SelectedItem as DeviceEntry)?.Device;
        var front = (FrontCombo.SelectedItem as DeviceEntry)?.Device;
        var center = (CenterCombo.SelectedItem as DeviceEntry)?.Device;
        var rear = (RearCombo.SelectedItem as DeviceEntry)?.Device;
        bool isTriple = _config.SetupMode == SetupMode.SurroundTriple;

        if (front != null)
        {
            var profile = DeviceClassifier.Classify(front);
            bool effectiveMono = _config.FrontMonoOverride ?? profile.IsMono;
            FrontLayoutButton.Content = effectiveMono ? "MONO" : "STEREO";
            FrontAutoText.Text = _config.FrontMonoOverride.HasValue
                ? $"Manual override · {profile.BestUseCase}"
                : $"{profile.Reason} · {profile.BestUseCase}";
            FrontDeviceLabel.Text = $"FRONT · {profile.ShortTag}";
            FrontCardTitle.Text = profile.Type switch
            {
                SpeakerDeviceType.LaptopInternal => "FRONT · LAPTOP",
                SpeakerDeviceType.BluetoothStereo or SpeakerDeviceType.BluetoothMono => "FRONT · BT",
                SpeakerDeviceType.ProjectorHdmi => "FRONT · HDMI",
                _ => "FRONT CHANNEL"
            };
            if (FrontSpeakerR != null)
            {
                FrontSpeakerR.Visibility = effectiveMono ? Visibility.Collapsed : Visibility.Visible;
            }
        }

        if (center != null)
        {
            var profile = DeviceClassifier.Classify(center);
            bool effectiveMono = _config.CenterMonoOverride ?? profile.IsMono;
            CenterLayoutButton.Content = effectiveMono ? "MONO" : "STEREO";
            CenterAutoText.Text = _config.CenterMonoOverride.HasValue
                ? $"Manual override · {profile.BestUseCase}"
                : $"{profile.Reason} · {profile.BestUseCase}";
            CenterDeviceLabel.Text = $"CENTER · {profile.ShortTag}";
            CenterCardTitle.Text = profile.Type == SpeakerDeviceType.LaptopInternal
                ? "CENTER · LAPTOP"
                : $"CENTER · {profile.ShortTag}";
        }

        if (rear != null)
        {
            var profile = DeviceClassifier.Classify(rear);
            bool effectiveMono = _config.RearMonoOverride ?? profile.IsMono;
            RearLayoutButton.Content = effectiveMono ? "MONO" : "STEREO";
            RearAutoText.Text = _config.RearMonoOverride.HasValue
                ? $"Manual override · {profile.BestUseCase}"
                : $"{profile.Reason} · {profile.BestUseCase}";
            RearDeviceLabel.Text = $"REAR · {profile.ShortTag}";
            RearCardTitle.Text = profile.Type switch
            {
                SpeakerDeviceType.ProjectorHdmi => "REAR · PROJECTOR",
                SpeakerDeviceType.BluetoothStereo or SpeakerDeviceType.BluetoothMono => "REAR · BT SPEAKER",
                SpeakerDeviceType.LaptopInternal => "REAR · LAPTOP",
                _ => "REAR CHANNEL"
            };

            bool isProjector = profile.Type == SpeakerDeviceType.ProjectorHdmi;
            if (ProjectorBox != null && RearSpeakerBox != null)
            {
                ProjectorBox.Visibility = isProjector ? Visibility.Visible : Visibility.Collapsed;
                ProjectionBeam.Visibility = isProjector ? Visibility.Visible : Visibility.Collapsed;
                ScreenWall.Visibility = isProjector ? Visibility.Visible : Visibility.Collapsed;
                RearSpeakerBox.Visibility = isProjector ? Visibility.Collapsed : Visibility.Visible;
            }
        }

        UpdateDiagramChips();

        RefreshCaptureVolumeBadge(capture);

        var warnings = new List<string>();
        if (capture != null && (capture.ID == front?.ID || capture.ID == rear?.ID || (isTriple && capture.ID == center?.ID)))
        {
            warnings.Add("Capture source matches an output device—this causes echo/feedback. Pick 'CABLE Input (VB-Audio Virtual Cable)' instead.");
        }
        else if (capture != null && capture.FriendlyName.Contains("FxSound", StringComparison.OrdinalIgnoreCase))
        {
            warnings.Add("Tip: Use 'CABLE Input (VB-Audio Virtual Cable)' as Capture Source and route FxSound into it.");
        }

        if (front != null && rear != null && front.ID == rear.ID)
        {
            warnings.Add("Front and Rear are pointing to the same device.");
        }

        if (isTriple && center != null && ((front != null && center.ID == front.ID) || (rear != null && center.ID == rear.ID)))
        {
            warnings.Add("Center shares a device with Front or Rear.");
        }

        if (warnings.Count > 0)
        {
            WarningText.Text = string.Join(" ", warnings);
            WarningBanner.Visibility = Visibility.Visible;
        }
        else
        {
            WarningBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void RefreshCaptureVolumeBadge(MMDevice? capture)
    {
        if (capture == null) return;
        try
        {
            int capPct = (int)Math.Round(capture.AudioEndpointVolume.MasterVolumeLevelScalar * 100f);
            bool muted = capture.AudioEndpointVolume.Mute;
            CaptureWinVolButton.Content = muted ? "Cable: MUTED" : $"Cable Vol: {capPct}%";
            bool low = muted || capPct < 90;
            CaptureWinVolButton.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(low ? "#1AF59E0B" : "#1A06B6D4"));
            CaptureWinVolButton.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(low ? "#33F59E0B" : "#3306B6D4"));
            CaptureWinVolButton.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(low ? "#FBBF24" : "#22D3EE"));
        }
        catch
        {
            CaptureWinVolButton.Content = "Cable Vol: N/A";
        }
    }

    private static (float WindowsScalar, float DigitalBoost) SplitUnifiedVolume(int unifiedPct)
    {
        unifiedPct = Math.Clamp(unifiedPct, 0, 200);
        if (unifiedPct <= 100)
        {
            return (unifiedPct / 100f, 1.0f);
        }
        return (1.0f, unifiedPct / 100f);
    }

    private void ApplyUnifiedChannelVolume(MMDevice? device, int unifiedPct, CalibrationTarget target)
    {
        (float winScalar, float boost) = SplitUnifiedVolume(unifiedPct);
        SetDeviceEndpointVolume(device, winScalar);

        if (_engine != null)
        {
            switch (target)
            {
                case CalibrationTarget.Front: _engine.FrontGain = boost; break;
                case CalibrationTarget.Center: _engine.CenterGain = boost; break;
                case CalibrationTarget.Rear: _engine.RearGain = boost; break;
            }
        }
    }

    private void UpdateVolumeLabels(int frontPct, int centerPct, int rearPct)
    {
        (float fWin, float fBoost) = SplitUnifiedVolume(frontPct);
        FrontVolValueText.Text = $"{frontPct}%";
        FrontVolDetailText.Text = fBoost > 1.001f
            ? $"Win: 100%  |  Digital Boost: {fBoost:0.00}x"
            : $"Win: {(int)Math.Round(fWin * 100)}%";

        (float cWin, float cBoost) = SplitUnifiedVolume(centerPct);
        CenterVolValueText.Text = $"{centerPct}%";
        CenterVolDetailText.Text = cBoost > 1.001f
            ? $"Win: 100%  |  Boost: {cBoost:0.00}x"
            : $"Win: {(int)Math.Round(cWin * 100)}%";

        (float rWin, float rBoost) = SplitUnifiedVolume(rearPct);
        RearVolValueText.Text = $"{rearPct}%";
        RearVolDetailText.Text = rBoost > 1.001f
            ? $"Win: 100%  |  Boost: {rBoost:0.00}x"
            : $"Win: {(int)Math.Round(rWin * 100)}%";
    }

    private void UpdateMasterUi()
    {
        int masterPct = (int)Math.Round(MasterVolSlider.Value);
        MasterVolValueText.Text = _config.MasterMuted ? "MUTED" : $"{masterPct}%";
        MasterVolValueText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(
            _config.MasterMuted ? "#F87171" : "#FAFAFA"));
        MasterMuteButton.Content = _config.MasterMuted ? "Unmute" : "Mute";
        MasterMuteButton.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(
            _config.MasterMuted ? "#1AEF4444" : "#18181B"));
        MasterMuteButton.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(
            _config.MasterMuted ? "#33EF4444" : "#27272A"));
        MasterMuteButton.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(
            _config.MasterMuted ? "#F87171" : "#FAFAFA"));
    }

    private void StartStopButton_Click(object sender, RoutedEventArgs e)
    {
        if (_engine == null) StartEngine(showErrorDialog: true);
        else StopEngine();
    }

    private void StartEngine(bool showErrorDialog)
    {
        var capture = (CaptureCombo.SelectedItem as DeviceEntry)?.Device;
        var front = (FrontCombo.SelectedItem as DeviceEntry)?.Device;
        var center = _config.SetupMode == SetupMode.SurroundTriple ? (CenterCombo.SelectedItem as DeviceEntry)?.Device : null;
        var rear = (RearCombo.SelectedItem as DeviceEntry)?.Device;

        if (capture == null || front == null || rear == null || (_config.SetupMode == SetupMode.SurroundTriple && center == null))
        {
            if (showErrorDialog)
            {
                MessageBox.Show("Please select Capture, Front, Rear (and Center in 3-CH mode) audio devices.", "AudioSplitter", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return;
        }

        (int wasapiLatency, int targetJitter) = _config.BufferProfile switch
        {
            BufferProfile.LowLatency => (60, 45),
            BufferProfile.UltraStable => (130, 95),
            _ => (90, 65)
        };

        int frontPct = (int)Math.Round(FrontVolSlider.Value);
        int centerPct = (int)Math.Round(CenterVolSlider.Value);
        int rearPct = (int)Math.Round(RearVolSlider.Value);
        (float fWin, float fBoost) = SplitUnifiedVolume(frontPct);
        (float cWin, float cBoost) = SplitUnifiedVolume(centerPct);
        (float rWin, float rBoost) = SplitUnifiedVolume(rearPct);

        try
        {
            SetDeviceEndpointVolume(front, fWin);
            if (center != null) SetDeviceEndpointVolume(center, cWin);
            SetDeviceEndpointVolume(rear, rWin);

            _config.CaptureDeviceId = capture.ID;
            _config.FrontDeviceId = front.ID;
            if (center != null) _config.CenterDeviceId = center.ID;
            _config.RearDeviceId = rear.ID;
            _config.FrontVolumePct = frontPct;
            _config.CenterVolumePct = centerPct;
            _config.RearVolumePct = rearPct;
            _config.Save();

            _engine = new AudioRouterEngine(
                capture,
                front,
                rear,
                (int)FrontDelaySlider.Value,
                (int)RearDelaySlider.Value,
                fBoost,
                rBoost,
                (float)(MasterVolSlider.Value / 100.0),
                _config.MasterMuted,
                _config.RearMode,
                RearLoudnessCheck.IsChecked == true,
                CinemaDspCheck.IsChecked == true,
                _config.FrontMonoOverride,
                _config.RearMonoOverride,
                wasapiLatency,
                targetJitter,
                center,
                (int)CenterDelaySlider.Value,
                cBoost,
                _config.CenterMonoOverride,
                _config.CenterRole);

            ApplyEqToEngine();
            _engine.Start();

            StatusBadge.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_config.Theme == AppTheme.ImaxAmber ? "#1F1600" : "#1A10B981"));
            StatusBadge.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_config.Theme == AppTheme.ImaxAmber ? "#FFBF24" : "#3310B981"));
            StatusText.Text = _config.Theme == AppTheme.ImaxAmber ? "** ACTIVE **" : "● RUNNING";
            StatusText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_config.Theme == AppTheme.ImaxAmber ? "#FFD147" : "#34D399"));

            string inRate = $"{_engine.CaptureSampleRate / 1000.0:0.#} kHz";
            string outRates = _engine.HasCenterBranch
                ? $"{_engine.FrontDeviceSampleRate / 1000.0:0.#}k / {_engine.CenterDeviceSampleRate / 1000.0:0.#}k / {_engine.RearDeviceSampleRate / 1000.0:0.#}k"
                : $"{_engine.FrontDeviceSampleRate / 1000.0:0.#}k / {_engine.RearDeviceSampleRate / 1000.0:0.#}k";
            FormatText.Text = $"{inRate} {_engine.CaptureBitsPerSample}-bit • {_engine.CaptureChannels}ch  |  Out: {outRates}";

            StartStopButton.Content = _config.Theme == AppTheme.ImaxAmber ? "STOP" : "Stop Routing";
            StartStopButton.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_config.Theme == AppTheme.ImaxAmber ? "#F5B01C" : "#1AEF4444"));
            StartStopButton.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_config.Theme == AppTheme.ImaxAmber ? "#FFD147" : "#33EF4444"));
            StartStopButton.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_config.Theme == AppTheme.ImaxAmber ? "#040300" : "#F87171"));
            TestPulseButton.IsEnabled = true;
            AutoSyncButton.IsEnabled = true;

            CaptureCombo.IsEnabled = false;
            FrontCombo.IsEnabled = false;
            CenterCombo.IsEnabled = false;
            RearCombo.IsEnabled = false;
            SetupModeCombo.IsEnabled = false;
            BufferProfileCombo.IsEnabled = false;

            if (_trayToggleRoutingItem != null) _trayToggleRoutingItem.Text = "Stop Routing";
            if (_traySyncClickItem != null) _traySyncClickItem.Enabled = true;
            if (_trayIcon != null) _trayIcon.Text = $"AudioSplitter — Running ({inRate})";
        }
        catch (Exception ex)
        {
            _engine?.Dispose();
            _engine = null;
            if (showErrorDialog)
            {
                MessageBox.Show($"Could not start audio routing:\n{ex.Message}", "AudioSplitter Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private void StopEngine()
    {
        _engine?.Dispose();
        _engine = null;

        StatusBadge.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_config.Theme == AppTheme.ImaxAmber ? "#0C0900" : "#18181B"));
        StatusBadge.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_config.Theme == AppTheme.ImaxAmber ? "#D99B16" : "#27272A"));
        StatusText.Text = _config.Theme == AppTheme.ImaxAmber ? "STANDBY" : "STOPPED";
        StatusText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_config.Theme == AppTheme.ImaxAmber ? "#D99B16" : "#A1A1AA"));
        FormatText.Text = _config.Theme == AppTheme.ImaxAmber ? "SHOW LOCAL - STANDBY" : "Stopped";

        StartStopButton.Content = _config.Theme == AppTheme.ImaxAmber ? "RUN" : "Start Routing";
        StartStopButton.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_config.Theme == AppTheme.ImaxAmber ? "#140F00" : "#FAFAFA"));
        StartStopButton.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_config.Theme == AppTheme.ImaxAmber ? "#FFBF24" : "#FAFAFA"));
        StartStopButton.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_config.Theme == AppTheme.ImaxAmber ? "#FFBF24" : "#09090B"));
        TestPulseButton.IsEnabled = false;
        AutoSyncButton.IsEnabled = false;

        FrontLevelBar.Value = 0;
        CenterLevelBar.Value = 0;
        RearLevelBar.Value = 0;
        FrontBufferText.Text = "Buf: -- ms";
        CenterBufferText.Text = "Buf: -- ms";
        RearBufferText.Text = "Buf: -- ms";
        _smoothFrontLevel = 0;
        _smoothCenterLevel = 0;
        _smoothRearLevel = 0;
        UpdateWaveAnimations(0, 0, 0);

        CaptureCombo.IsEnabled = true;
        FrontCombo.IsEnabled = true;
        CenterCombo.IsEnabled = true;
        RearCombo.IsEnabled = true;
        SetupModeCombo.IsEnabled = true;
        BufferProfileCombo.IsEnabled = true;

        if (_trayToggleRoutingItem != null) _trayToggleRoutingItem.Text = "Start Routing";
        if (_traySyncClickItem != null) _traySyncClickItem.Enabled = false;
        if (_trayIcon != null) _trayIcon.Text = "AudioSplitter — Stopped";
    }

    private void RefreshDevicesButton_Click(object sender, RoutedEventArgs e)
    {
        if (_engine != null) StopEngine();
        PopulateDevices();
    }

    private void AutoAssignButton_Click(object sender, RoutedEventArgs e)
    {
        var renderDevices = (FrontCombo.ItemsSource as IEnumerable<DeviceEntry>)?.Select(x => x.Device).ToList();
        if (renderDevices == null || renderDevices.Count == 0) return;

        bool isTriple = _config.SetupMode == SetupMode.SurroundTriple;
        var plan = DeviceClassifier.RecommendAssignments(renderDevices, includeCenter: isTriple, canProbeDualBt: _engine == null);

        bool wasRunning = _engine != null;
        if (wasRunning && (plan.Front?.ID != _config.FrontDeviceId
            || plan.Rear?.ID != _config.RearDeviceId
            || (isTriple && plan.Center?.ID != _config.CenterDeviceId)))
        {
            StopEngine();
        }

        bool prev = _suppressEvents;
        _suppressEvents = true;

        if (plan.Front != null)
        {
            FrontCombo.SelectedItem = (FrontCombo.ItemsSource as IEnumerable<DeviceEntry>)?.FirstOrDefault(x => x.Device.ID == plan.Front.ID);
            var fp = DeviceClassifier.Classify(plan.Front);
            _config.FrontDeviceId = plan.Front.ID;
            _config.FrontMonoOverride = null;
            _config.FrontVolumePct = fp.SuggestedVolumePct;
            _config.FrontBassDb = fp.SuggestedBassDb;
            _config.FrontTrebleDb = fp.SuggestedTrebleDb;
            _config.FrontWidthPct = fp.SuggestedWidthPct;
            FrontVolSlider.Value = fp.SuggestedVolumePct;
            FrontBassDial.Value = fp.SuggestedBassDb;
            FrontTrebleDial.Value = fp.SuggestedTrebleDb;
            FrontWidthDial.Value = fp.SuggestedWidthPct;
            ApplyUnifiedChannelVolume(plan.Front, fp.SuggestedVolumePct, CalibrationTarget.Front);
        }

        if (isTriple && plan.Center != null)
        {
            CenterCombo.SelectedItem = (CenterCombo.ItemsSource as IEnumerable<DeviceEntry>)?.FirstOrDefault(x => x.Device.ID == plan.Center.ID);
            var cp = DeviceClassifier.Classify(plan.Center);
            _config.CenterDeviceId = plan.Center.ID;
            _config.CenterMonoOverride = null;
            _config.CenterRole = CenterChannelRole.DialogueCenter;
            CenterRoleCombo.SelectedIndex = 0;
            _config.CenterVolumePct = cp.SuggestedVolumePct;
            _config.CenterBassDb = cp.SuggestedBassDb;
            _config.CenterTrebleDb = cp.SuggestedTrebleDb;
            _config.CenterWidthPct = cp.SuggestedWidthPct;
            CenterVolSlider.Value = cp.SuggestedVolumePct;
            CenterBassDial.Value = cp.SuggestedBassDb;
            CenterTrebleDial.Value = cp.SuggestedTrebleDb;
            CenterWidthDial.Value = cp.SuggestedWidthPct;
            ApplyUnifiedChannelVolume(plan.Center, cp.SuggestedVolumePct, CalibrationTarget.Center);
        }

        if (plan.Rear != null)
        {
            RearCombo.SelectedItem = (RearCombo.ItemsSource as IEnumerable<DeviceEntry>)?.FirstOrDefault(x => x.Device.ID == plan.Rear.ID);
            var rp = DeviceClassifier.Classify(plan.Rear);
            _config.RearDeviceId = plan.Rear.ID;
            _config.RearMonoOverride = null;
            _config.RearMode = RearChannelMode.AmbientSurround;
            RearModeCombo.SelectedIndex = 0;
            _config.RearLoudnessBoost = true;
            RearLoudnessCheck.IsChecked = true;
            _config.CinemaSurroundDsp = true;
            CinemaDspCheck.IsChecked = true;
            _config.RearVolumePct = rp.SuggestedVolumePct;
            _config.RearBassDb = rp.SuggestedBassDb;
            _config.RearTrebleDb = rp.SuggestedTrebleDb;
            _config.RearWidthPct = rp.SuggestedWidthPct;
            RearVolSlider.Value = rp.SuggestedVolumePct;
            RearBassDial.Value = rp.SuggestedBassDb;
            RearTrebleDial.Value = rp.SuggestedTrebleDb;
            RearWidthDial.Value = rp.SuggestedWidthPct;
            ApplyUnifiedChannelVolume(plan.Rear, rp.SuggestedVolumePct, CalibrationTarget.Rear);
        }

        UpdateVolumeLabels((int)FrontVolSlider.Value, (int)CenterVolSlider.Value, (int)RearVolSlider.Value);
        _suppressEvents = prev;

        UpdateDeviceBadgesAndWarnings();
        ApplyEqToEngine();
        _config.Save();
        UpdatePresetActionButtons();
        FormatText.Text = plan.Summary;

        if (wasRunning && _engine == null)
        {
            StartEngine(showErrorDialog: true);
        }
    }

    private void DeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;

        var capture = (CaptureCombo.SelectedItem as DeviceEntry)?.Device;
        var front = (FrontCombo.SelectedItem as DeviceEntry)?.Device;
        var center = (CenterCombo.SelectedItem as DeviceEntry)?.Device;
        var rear = (RearCombo.SelectedItem as DeviceEntry)?.Device;

        if (front != null && front.ID != _config.FrontDeviceId) _config.FrontMonoOverride = null;
        if (center != null && center.ID != _config.CenterDeviceId) _config.CenterMonoOverride = null;
        if (rear != null && rear.ID != _config.RearDeviceId) _config.RearMonoOverride = null;

        _config.CaptureDeviceId = capture?.ID;
        _config.FrontDeviceId = front?.ID;
        _config.CenterDeviceId = center?.ID;
        _config.RearDeviceId = rear?.ID;
        _config.Save();

        UpdateDeviceBadgesAndWarnings();
    }

    private void MicCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        var mic = (MicCombo.SelectedItem as DeviceEntry)?.Device;
        _config.CalibrationMicDeviceId = mic?.ID;
        _config.Save();
    }

    private void SetupModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        _config.SetupMode = SetupModeCombo.SelectedIndex == 1 ? SetupMode.SurroundTriple : SetupMode.ClassicDual;
        ApplySetupModeUi();
        UpdateDeviceBadgesAndWarnings();
        _config.Save();
        UpdatePresetActionButtons();
    }

    private void ApplySetupModeUi()
    {
        if (CenterCard == null || LayoutRootGrid == null) return;
        bool isTriple = _config.SetupMode == SetupMode.SurroundTriple;
        var vis = isTriple ? Visibility.Visible : Visibility.Collapsed;

        CenterDeviceLabel.Visibility = vis;
        CenterCombo.Visibility = vis;
        CenterSpeakerBox.Visibility = vis;
        CenterWave1.Visibility = vis;
        CenterWave2.Visibility = vis;
        DiagramCenterChip.Visibility = vis;
        CenterCard.Visibility = vis;

        CenterSpacerColumn.Width = isTriple ? new GridLength(10) : new GridLength(0);
        CenterCardColumn.Width = isTriple ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        LayoutRootGrid.Width = isTriple ? 1180 : 940;
        if (IsLoaded)
        {
            FitToScreenWorkArea();
        }
    }

    private void CenterRoleCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        _config.CenterRole = CenterRoleCombo.SelectedIndex == 1
            ? CenterChannelRole.FrontFill
            : CenterChannelRole.DialogueCenter;
        if (_engine != null) _engine.CenterRole = _config.CenterRole;
        _config.Save();
        UpdatePresetActionButtons();
    }

    private void FrontDelaySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressEvents) return;
        int ms = (int)Math.Round(FrontDelaySlider.Value);
        FrontDelayValueText.Text = $"{ms} ms";
        if (_engine != null) _engine.FrontDelayMs = ms;
        _config.FrontDelayMs = ms;
        UpdateDiagramChips();
        _config.Save();
        UpdatePresetActionButtons();
    }

    private void RearDelaySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressEvents) return;
        int ms = (int)Math.Round(RearDelaySlider.Value);
        RearDelayValueText.Text = $"{ms} ms";
        if (_engine != null) _engine.RearDelayMs = ms;
        _config.RearDelayMs = ms;
        UpdateDiagramChips();
        _config.Save();
        UpdatePresetActionButtons();
    }

    private void AdjustFrontDelay_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Primitives.ButtonBase btn && int.TryParse(btn.Tag?.ToString(), out int delta))
        {
            FrontDelaySlider.Value = Math.Clamp(FrontDelaySlider.Value + delta, 0, 600);
        }
    }

    private void AdjustRearDelay_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Primitives.ButtonBase btn && int.TryParse(btn.Tag?.ToString(), out int delta))
        {
            RearDelaySlider.Value = Math.Clamp(RearDelaySlider.Value + delta, 0, 600);
        }
    }

    private void CenterDelaySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressEvents) return;
        int ms = (int)Math.Round(CenterDelaySlider.Value);
        CenterDelayValueText.Text = $"{ms} ms";
        if (_engine != null) _engine.CenterDelayMs = ms;
        _config.CenterDelayMs = ms;
        UpdateDiagramChips();
        _config.Save();
        UpdatePresetActionButtons();
    }

    private void AdjustCenterDelay_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Primitives.ButtonBase btn && int.TryParse(btn.Tag?.ToString(), out int delta))
        {
            CenterDelaySlider.Value = Math.Clamp(CenterDelaySlider.Value + delta, 0, 600);
        }
    }

    private void FrontVolSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressEvents) return;
        int pct = (int)Math.Round(FrontVolSlider.Value);
        var front = (FrontCombo.SelectedItem as DeviceEntry)?.Device;
        ApplyUnifiedChannelVolume(front, pct, CalibrationTarget.Front);
        UpdateVolumeLabels(pct, (int)Math.Round(CenterVolSlider.Value), (int)Math.Round(RearVolSlider.Value));
        _config.FrontVolumePct = pct;
        _config.Save();
        UpdatePresetActionButtons();
    }

    private void CenterVolSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressEvents) return;
        int pct = (int)Math.Round(CenterVolSlider.Value);
        var center = (CenterCombo.SelectedItem as DeviceEntry)?.Device;
        ApplyUnifiedChannelVolume(center, pct, CalibrationTarget.Center);
        UpdateVolumeLabels((int)Math.Round(FrontVolSlider.Value), pct, (int)Math.Round(RearVolSlider.Value));
        _config.CenterVolumePct = pct;
        _config.Save();
        UpdatePresetActionButtons();
    }

    private void RearVolSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressEvents) return;
        int pct = (int)Math.Round(RearVolSlider.Value);
        var rear = (RearCombo.SelectedItem as DeviceEntry)?.Device;
        ApplyUnifiedChannelVolume(rear, pct, CalibrationTarget.Rear);
        UpdateVolumeLabels((int)Math.Round(FrontVolSlider.Value), (int)Math.Round(CenterVolSlider.Value), pct);
        _config.RearVolumePct = pct;
        _config.Save();
        UpdatePresetActionButtons();
    }

    private void MasterVolSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressEvents) return;
        int pct = (int)Math.Round(MasterVolSlider.Value);
        _config.MasterVolumePct = pct;
        if (pct > 0 && _config.MasterMuted)
        {
            _config.MasterMuted = false;
            if (_engine != null) _engine.MasterMuted = false;
        }
        if (_engine != null) _engine.MasterGain = pct / 100f;
        UpdateMasterUi();
        _config.Save();
        UpdatePresetActionButtons();
    }

    private void MasterMuteButton_Click(object sender, RoutedEventArgs e) => ToggleMasterMute();

    private void ToggleMasterMute()
    {
        _config.MasterMuted = !_config.MasterMuted;
        if (_engine != null) _engine.MasterMuted = _config.MasterMuted;
        UpdateMasterUi();
        _config.Save();
    }

    private void HotkeyCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        _config.HotkeyScheme = HotkeyCombo.SelectedIndex switch
        {
            1 => HotkeyScheme.AltShiftUpDown,
            2 => HotkeyScheme.CtrlShiftUpDown,
            3 => HotkeyScheme.Disabled,
            _ => HotkeyScheme.CtrlAltPageUpDown
        };
        _config.Save();
        RegisterGlobalHotkeys();
    }

    private void RefreshPresetList()
    {
        bool prev = _suppressEvents;
        _suppressEvents = true;

        var names = _config.Presets.Keys.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        PresetCombo.ItemsSource = names;

        if (!string.IsNullOrEmpty(_config.ActivePresetName) && _config.Presets.ContainsKey(_config.ActivePresetName))
        {
            PresetCombo.SelectedItem = _config.ActivePresetName;
        }
        else if (names.Count > 0)
        {
            PresetCombo.SelectedIndex = 0;
            _config.ActivePresetName = names[0];
        }
        else
        {
            PresetCombo.SelectedItem = null;
        }

        _suppressEvents = prev;
        UpdatePresetActionButtons();
    }

    private void PresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        if (PresetCombo.SelectedItem is not string name) return;
        if (_config.Presets.TryGetValue(name, out var preset))
        {
            ApplyPreset(name, preset);
        }
    }

    private bool IsActivePresetDirty()
    {
        if (string.IsNullOrEmpty(_config.ActivePresetName)
            || !_config.Presets.TryGetValue(_config.ActivePresetName, out var p))
        {
            return false;
        }

        return p.FrontDelayMs != (int)Math.Round(FrontDelaySlider.Value)
            || (p.CaptureDeviceId != null && p.CaptureDeviceId != _config.CaptureDeviceId)
            || (p.FrontDeviceId != null && p.FrontDeviceId != _config.FrontDeviceId)
            || (_config.SetupMode == SetupMode.SurroundTriple && p.CenterDeviceId != null && p.CenterDeviceId != _config.CenterDeviceId)
            || (p.RearDeviceId != null && p.RearDeviceId != _config.RearDeviceId)
            || (_config.SetupMode == SetupMode.SurroundTriple && p.CenterDelayMs != (int)Math.Round(CenterDelaySlider.Value))
            || p.RearDelayMs != (int)Math.Round(RearDelaySlider.Value)
            || p.FrontVolumePct != (int)Math.Round(FrontVolSlider.Value)
            || (_config.SetupMode == SetupMode.SurroundTriple && p.CenterVolumePct != (int)Math.Round(CenterVolSlider.Value))
            || p.RearVolumePct != (int)Math.Round(RearVolSlider.Value)
            || p.MasterVolumePct != (int)Math.Round(MasterVolSlider.Value)
            || MathF.Abs(p.FrontBassDb - (float)Math.Round(FrontBassDial.Value)) > 0.1f
            || MathF.Abs(p.FrontTrebleDb - (float)Math.Round(FrontTrebleDial.Value)) > 0.1f
            || p.FrontWidthPct != (int)Math.Round(FrontWidthDial.Value)
            || (_config.SetupMode == SetupMode.SurroundTriple && MathF.Abs(p.CenterBassDb - (float)Math.Round(CenterBassDial.Value)) > 0.1f)
            || (_config.SetupMode == SetupMode.SurroundTriple && MathF.Abs(p.CenterTrebleDb - (float)Math.Round(CenterTrebleDial.Value)) > 0.1f)
            || (_config.SetupMode == SetupMode.SurroundTriple && p.CenterWidthPct != (int)Math.Round(CenterWidthDial.Value))
            || MathF.Abs(p.RearBassDb - (float)Math.Round(RearBassDial.Value)) > 0.1f
            || MathF.Abs(p.RearTrebleDb - (float)Math.Round(RearTrebleDial.Value)) > 0.1f
            || p.RearWidthPct != (int)Math.Round(RearWidthDial.Value)
            || p.RearMode != _config.RearMode
            || (_config.SetupMode == SetupMode.SurroundTriple && p.CenterRole != _config.CenterRole)
            || p.RearLoudnessBoost != (RearLoudnessCheck.IsChecked == true)
            || p.CinemaSurroundDsp != (CinemaDspCheck.IsChecked == true)
            || p.FrontMonoOverride != _config.FrontMonoOverride
            || (_config.SetupMode == SetupMode.SurroundTriple && p.CenterMonoOverride != _config.CenterMonoOverride)
            || p.RearMonoOverride != _config.RearMonoOverride
            || p.BufferProfile != _config.BufferProfile;
    }

    private void UpdatePresetActionButtons()
    {
        if (NewPresetBtn == null) return;

        bool dirty = IsActivePresetDirty();
        NewPresetBtn.Visibility = dirty ? Visibility.Collapsed : Visibility.Visible;
        DeletePresetBtn.Visibility = dirty ? Visibility.Collapsed : Visibility.Visible;
        DeletePresetBtn.IsEnabled = PresetCombo.SelectedItem is string;

        SaveDirtyPresetBtn.Visibility = dirty ? Visibility.Visible : Visibility.Collapsed;
        ResetDirtyPresetBtn.Visibility = dirty ? Visibility.Visible : Visibility.Collapsed;

        if (dirty && !string.IsNullOrEmpty(_config.ActivePresetName))
        {
            PresetStatusText.Text = "Modified";
            PresetStatusText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FBBF24"));
        }
        else if (PresetStatusText.Text == "Modified")
        {
            PresetStatusText.Text = "";
        }
    }

    private void NewPresetBtn_Click(object sender, RoutedEventArgs e)
    {
        _renamingPresetName = null;
        PresetNameBox.Text = string.Empty;
        PresetMainBar.Visibility = Visibility.Collapsed;
        PresetNewBar.Visibility = Visibility.Visible;
        PresetNameBox.Focus();
    }

    private void PresetNameClickZone_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (PresetCombo.SelectedItem is not string currentName || string.IsNullOrWhiteSpace(currentName))
        {
            NewPresetBtn_Click(sender, new RoutedEventArgs());
            return;
        }

        _renamingPresetName = currentName;
        PresetNameBox.Text = currentName;
        PresetMainBar.Visibility = Visibility.Collapsed;
        PresetNewBar.Visibility = Visibility.Visible;
        PresetNameBox.Focus();
        PresetNameBox.SelectAll();
        e.Handled = true;
    }

    private void CancelNewPresetBtn_Click(object sender, RoutedEventArgs e)
    {
        _renamingPresetName = null;
        PresetNewBar.Visibility = Visibility.Collapsed;
        PresetMainBar.Visibility = Visibility.Visible;
    }

    private void PresetNameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ConfirmNewPresetBtn_Click(sender, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            CancelNewPresetBtn_Click(sender, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    private void ConfirmNewPresetBtn_Click(object sender, RoutedEventArgs e)
    {
        string name = PresetNameBox.Text.Trim();
        if (string.IsNullOrEmpty(name))
        {
            PresetStatusText.Text = "Name required";
            PresetStatusText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FBBF24"));
            return;
        }

        if (!string.IsNullOrEmpty(_renamingPresetName)
            && !string.Equals(_renamingPresetName, name, StringComparison.OrdinalIgnoreCase))
        {
            _config.Presets.Remove(_renamingPresetName);
        }
        _renamingPresetName = null;

        SavePresetByName(name);
        PresetNewBar.Visibility = Visibility.Collapsed;
        PresetMainBar.Visibility = Visibility.Visible;
    }

    private void SaveDirtyPresetBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_config.ActivePresetName))
        {
            SavePresetByName(_config.ActivePresetName);
        }
    }

    private void ResetDirtyPresetBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_config.ActivePresetName)
            && _config.Presets.TryGetValue(_config.ActivePresetName, out var preset))
        {
            ApplyPreset(_config.ActivePresetName, preset);
        }
    }

    private void ApplyPreset(string name, AudioPreset preset)
    {
        if (!string.IsNullOrEmpty(preset.CaptureDeviceId))
        {
            SelectComboByDeviceId(CaptureCombo, preset.CaptureDeviceId);
            _config.CaptureDeviceId = preset.CaptureDeviceId;
        }
        if (!string.IsNullOrEmpty(preset.FrontDeviceId))
        {
            SelectComboByDeviceId(FrontCombo, preset.FrontDeviceId);
            _config.FrontDeviceId = preset.FrontDeviceId;
        }
        if (!string.IsNullOrEmpty(preset.CenterDeviceId))
        {
            SelectComboByDeviceId(CenterCombo, preset.CenterDeviceId);
            _config.CenterDeviceId = preset.CenterDeviceId;
        }
        if (!string.IsNullOrEmpty(preset.RearDeviceId))
        {
            SelectComboByDeviceId(RearCombo, preset.RearDeviceId);
            _config.RearDeviceId = preset.RearDeviceId;
        }
        if (!string.IsNullOrEmpty(preset.CalibrationMicDeviceId))
        {
            SelectComboByDeviceId(MicCombo, preset.CalibrationMicDeviceId);
            _config.CalibrationMicDeviceId = preset.CalibrationMicDeviceId;
        }

        _config.FrontDelayMs = preset.FrontDelayMs;
        _config.CenterDelayMs = preset.CenterDelayMs;
        _config.RearDelayMs = preset.RearDelayMs;
        _config.FrontVolumePct = preset.FrontVolumePct;
        _config.CenterVolumePct = preset.CenterVolumePct;
        _config.RearVolumePct = preset.RearVolumePct;
        _config.MasterVolumePct = preset.MasterVolumePct;
        _config.FrontBassDb = preset.FrontBassDb;
        _config.FrontTrebleDb = preset.FrontTrebleDb;
        _config.FrontWidthPct = preset.FrontWidthPct;
        _config.CenterBassDb = preset.CenterBassDb;
        _config.CenterTrebleDb = preset.CenterTrebleDb;
        _config.CenterWidthPct = preset.CenterWidthPct;
        _config.RearBassDb = preset.RearBassDb;
        _config.RearTrebleDb = preset.RearTrebleDb;
        _config.RearWidthPct = preset.RearWidthPct;
        _config.RearMode = preset.RearMode;
        _config.CenterRole = preset.CenterRole;
        _config.RearLoudnessBoost = preset.RearLoudnessBoost;
        _config.CinemaSurroundDsp = preset.CinemaSurroundDsp;
        _config.FrontMonoOverride = preset.FrontMonoOverride;
        _config.CenterMonoOverride = preset.CenterMonoOverride;
        _config.RearMonoOverride = preset.RearMonoOverride;
        _config.BufferProfile = preset.BufferProfile;
        _config.ActivePresetName = name;
        _config.Save();

        LoadConfigIntoUi();

        var front = (FrontCombo.SelectedItem as DeviceEntry)?.Device;
        var center = (CenterCombo.SelectedItem as DeviceEntry)?.Device;
        var rear = (RearCombo.SelectedItem as DeviceEntry)?.Device;
        ApplyUnifiedChannelVolume(front, preset.FrontVolumePct, CalibrationTarget.Front);
        if (_config.SetupMode == SetupMode.SurroundTriple)
        {
            ApplyUnifiedChannelVolume(center, preset.CenterVolumePct, CalibrationTarget.Center);
        }
        ApplyUnifiedChannelVolume(rear, preset.RearVolumePct, CalibrationTarget.Rear);

        if (_engine != null)
        {
            _engine.FrontDelayMs = preset.FrontDelayMs;
            _engine.CenterDelayMs = preset.CenterDelayMs;
            _engine.RearDelayMs = preset.RearDelayMs;
            _engine.MasterGain = preset.MasterVolumePct / 100f;
            _engine.RearMode = preset.RearMode;
            _engine.CenterRole = preset.CenterRole;
            _engine.RearLoudnessBoost = preset.RearLoudnessBoost;
            _engine.CinemaSurroundDsp = preset.CinemaSurroundDsp;
            if (preset.FrontMonoOverride.HasValue) _engine.FrontIsMono = preset.FrontMonoOverride.Value;
            if (preset.CenterMonoOverride.HasValue) _engine.CenterIsMono = preset.CenterMonoOverride.Value;
            if (preset.RearMonoOverride.HasValue) _engine.RearIsMono = preset.RearMonoOverride.Value;
            ApplyEqToEngine();
        }

        PresetStatusText.Text = $"Loaded '{name}'";
        PresetStatusText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#34D399"));
        UpdatePresetActionButtons();
    }

    private static void SelectComboByDeviceId(ComboBox combo, string deviceId)
    {
        if (combo.ItemsSource is IEnumerable<DeviceEntry> entries)
        {
            var match = entries.FirstOrDefault(e => e.Device.ID == deviceId);
            if (match != null) combo.SelectedItem = match;
        }
    }

    private void SavePresetByName(string name)
    {
        var preset = new AudioPreset
        {
            SetupMode = _config.SetupMode,
            CaptureDeviceId = (CaptureCombo.SelectedItem as DeviceEntry)?.Device.ID,
            FrontDeviceId = (FrontCombo.SelectedItem as DeviceEntry)?.Device.ID,
            CenterDeviceId = (CenterCombo.SelectedItem as DeviceEntry)?.Device.ID,
            RearDeviceId = (RearCombo.SelectedItem as DeviceEntry)?.Device.ID,
            CalibrationMicDeviceId = (MicCombo.SelectedItem as DeviceEntry)?.Device.ID,
            FrontDelayMs = (int)Math.Round(FrontDelaySlider.Value),
            CenterDelayMs = (int)Math.Round(CenterDelaySlider.Value),
            RearDelayMs = (int)Math.Round(RearDelaySlider.Value),
            FrontVolumePct = (int)Math.Round(FrontVolSlider.Value),
            CenterVolumePct = (int)Math.Round(CenterVolSlider.Value),
            RearVolumePct = (int)Math.Round(RearVolSlider.Value),
            MasterVolumePct = (int)Math.Round(MasterVolSlider.Value),
            FrontBassDb = (float)Math.Round(FrontBassDial.Value),
            FrontTrebleDb = (float)Math.Round(FrontTrebleDial.Value),
            FrontWidthPct = (int)Math.Round(FrontWidthDial.Value),
            CenterBassDb = (float)Math.Round(CenterBassDial.Value),
            CenterTrebleDb = (float)Math.Round(CenterTrebleDial.Value),
            CenterWidthPct = (int)Math.Round(CenterWidthDial.Value),
            RearBassDb = (float)Math.Round(RearBassDial.Value),
            RearTrebleDb = (float)Math.Round(RearTrebleDial.Value),
            RearWidthPct = (int)Math.Round(RearWidthDial.Value),
            RearMode = _config.RearMode,
            CenterRole = _config.CenterRole,
            RearLoudnessBoost = RearLoudnessCheck.IsChecked == true,
            CinemaSurroundDsp = CinemaDspCheck.IsChecked == true,
            FrontMonoOverride = _config.FrontMonoOverride,
            CenterMonoOverride = _config.CenterMonoOverride,
            RearMonoOverride = _config.RearMonoOverride,
            BufferProfile = _config.BufferProfile
        };

        _config.Presets[name] = preset;
        _config.ActivePresetName = name;
        _config.Save();

        RefreshPresetList();
        PresetStatusText.Text = $"Saved '{name}'";
        PresetStatusText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#34D399"));
    }

    private void FrontEqDial_ValueChanged(object? sender, double e)
    {
        if (_suppressEvents) return;
        _config.FrontBassDb = (float)Math.Round(FrontBassDial.Value);
        _config.FrontTrebleDb = (float)Math.Round(FrontTrebleDial.Value);
        _config.FrontWidthPct = (int)Math.Round(FrontWidthDial.Value);
        ApplyEqToEngine();
        _config.Save();
        UpdatePresetActionButtons();
    }

    private void RearEqDial_ValueChanged(object? sender, double e)
    {
        if (_suppressEvents) return;
        _config.RearBassDb = (float)Math.Round(RearBassDial.Value);
        _config.RearTrebleDb = (float)Math.Round(RearTrebleDial.Value);
        _config.RearWidthPct = (int)Math.Round(RearWidthDial.Value);
        ApplyEqToEngine();
        _config.Save();
        UpdatePresetActionButtons();
    }

    private void ResetFrontEq_Click(object sender, RoutedEventArgs e)
    {
        bool prev = _suppressEvents;
        _suppressEvents = true;
        FrontBassDial.Value = 0;
        FrontTrebleDial.Value = 0;
        FrontWidthDial.Value = 100;
        _suppressEvents = prev;

        _config.FrontBassDb = 0;
        _config.FrontTrebleDb = 0;
        _config.FrontWidthPct = 100;
        ApplyEqToEngine();
        _config.Save();
        UpdatePresetActionButtons();
    }

    private void ResetRearEq_Click(object sender, RoutedEventArgs e)
    {
        bool prev = _suppressEvents;
        _suppressEvents = true;
        RearBassDial.Value = 0;
        RearTrebleDial.Value = 0;
        RearWidthDial.Value = 100;
        _suppressEvents = prev;

        _config.RearBassDb = 0;
        _config.RearTrebleDb = 0;
        _config.RearWidthPct = 100;
        ApplyEqToEngine();
        _config.Save();
        UpdatePresetActionButtons();
    }

    private void CenterEqDial_ValueChanged(object? sender, double e)
    {
        if (_suppressEvents) return;
        _config.CenterBassDb = (float)Math.Round(CenterBassDial.Value);
        _config.CenterTrebleDb = (float)Math.Round(CenterTrebleDial.Value);
        _config.CenterWidthPct = (int)Math.Round(CenterWidthDial.Value);
        ApplyEqToEngine();
        _config.Save();
        UpdatePresetActionButtons();
    }

    private void ResetCenterEq_Click(object sender, RoutedEventArgs e)
    {
        bool prev = _suppressEvents;
        _suppressEvents = true;
        CenterBassDial.Value = 0;
        CenterTrebleDial.Value = 0;
        CenterWidthDial.Value = 100;
        _suppressEvents = prev;

        _config.CenterBassDb = 0;
        _config.CenterTrebleDb = 0;
        _config.CenterWidthPct = 100;
        ApplyEqToEngine();
        _config.Save();
        UpdatePresetActionButtons();
    }

    private void UpdateDiagramChips()
    {
        if (DiagramFrontChip == null || DiagramRearChip == null) return;
        int frontMs = (int)Math.Round(FrontDelaySlider.Value);
        int centerMs = (int)Math.Round(CenterDelaySlider.Value);
        int rearMs = (int)Math.Round(RearDelaySlider.Value);

        string frontMode = FrontLayoutButton?.Content?.ToString() ?? "STEREO";
        string centerMode = CenterLayoutButton?.Content?.ToString() ?? "STEREO";
        string rearMode = RearLayoutButton?.Content?.ToString() ?? "MONO";
        DiagramFrontChip.Text = $"FRONT · {frontMode} · {frontMs}ms";
        if (DiagramCenterChip != null)
        {
            DiagramCenterChip.Text = $"  |  CENTER · {centerMode} · {centerMs}ms";
        }
        DiagramRearChip.Text = $"REAR · {rearMode} · {rearMs}ms";

        // Visually reflect delay compensation as proximity to listener (higher delay = closer/faster speaker)
        if (RearShiftTransform != null)
            RearShiftTransform.X = Math.Clamp(rearMs / 300.0 * 32.0, 0.0, 32.0);
        if (FrontShiftTransform != null)
            FrontShiftTransform.X = -Math.Clamp(frontMs / 300.0 * 32.0, 0.0, 32.0);
        if (CenterShiftTransform != null)
            CenterShiftTransform.X = -Math.Clamp(centerMs / 300.0 * 18.0, 0.0, 18.0);
    }

    private void ThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        _config.Theme = ThemeCombo.SelectedIndex == 1 ? AppTheme.ImaxAmber : AppTheme.Slate;
        _config.Save();
        ThemeManager.Apply(_config.Theme);
        ApplyThemeVisuals(_config.Theme);
    }

    private void ApplyThemeVisuals(AppTheme theme)
    {
        bool imax = theme == AppTheme.ImaxAmber;
        var frontColor = (Color)ColorConverter.ConvertFromString(imax ? "#FFBF24" : "#3B82F6");
        var centerColor = (Color)ColorConverter.ConvertFromString(imax ? "#FFD147" : "#10B981");
        var rearColor = (Color)ColorConverter.ConvertFromString(imax ? "#F59E0B" : "#06B6D4");
        var offColor = (Color)ColorConverter.ConvertFromString(imax ? "#171100" : "#1C1C22");

        var frontBrush = new SolidColorBrush(frontColor);
        var centerBrush = new SolidColorBrush(centerColor);
        var rearBrush = new SolidColorBrush(rearColor);

        FrontBassDial.AccentBrush = frontBrush;
        FrontTrebleDial.AccentBrush = frontBrush;
        FrontWidthDial.AccentBrush = frontBrush;
        CenterBassDial.AccentBrush = centerBrush;
        CenterTrebleDial.AccentBrush = centerBrush;
        CenterWidthDial.AccentBrush = centerBrush;
        RearBassDial.AccentBrush = rearBrush;
        RearTrebleDial.AccentBrush = rearBrush;
        RearWidthDial.AccentBrush = rearBrush;

        FrontLevelBar.PrimaryColor = frontColor;
        FrontLevelBar.OffColor = offColor;
        FrontLevelBar.SetSegmentRadius(imax ? 0.0 : 1.5);
        CenterLevelBar.PrimaryColor = centerColor;
        CenterLevelBar.OffColor = offColor;
        CenterLevelBar.SetSegmentRadius(imax ? 0.0 : 1.5);
        RearLevelBar.PrimaryColor = rearColor;
        RearLevelBar.OffColor = offColor;
        RearLevelBar.SetSegmentRadius(imax ? 0.0 : 1.5);

        FrontBassDial.SetImaxMode(imax);
        FrontTrebleDial.SetImaxMode(imax);
        FrontWidthDial.SetImaxMode(imax);
        CenterBassDial.SetImaxMode(imax);
        CenterTrebleDial.SetImaxMode(imax);
        CenterWidthDial.SetImaxMode(imax);
        RearBassDial.SetImaxMode(imax);
        RearTrebleDial.SetImaxMode(imax);
        RearWidthDial.SetImaxMode(imax);

        ImaxScanlineOverlay.Visibility = imax ? Visibility.Visible : Visibility.Collapsed;
        ImaxMousePixelGrid.Visibility = imax ? Visibility.Visible : Visibility.Collapsed;
        ApplyTitleBarTheme(theme);

        // Align diagram geometry & stroke caps to pixel-matrix vs. rounded Slate aesthetic
        RoomFloorRect.RadiusX = imax ? 0 : 6;
        RoomFloorRect.RadiusY = imax ? 0 : 6;
        ScreenWall.CornerRadius = new CornerRadius(imax ? 0 : 2);
        ProjectorBox.CornerRadius = new CornerRadius(imax ? 0 : 6);
        ProjectorLens.CornerRadius = new CornerRadius(imax ? 0 : 5.5);
        RearSpeakerBox.CornerRadius = new CornerRadius(imax ? 0 : 5);
        RearSpeakerDriver.CornerRadius = new CornerRadius(imax ? 0 : 5.5);
        RearSpeakerPort.CornerRadius = new CornerRadius(imax ? 0 : 1.5);
        CenterSpeakerBox.CornerRadius = new CornerRadius(imax ? 0 : 4);
        CenterLaptopScreen.CornerRadius = new CornerRadius(imax ? 0 : 1);
        CenterLaptopBase.CornerRadius = new CornerRadius(imax ? 0 : 1);
        ListenerOuter.CornerRadius = new CornerRadius(imax ? 0 : 8);
        ListenerInner.CornerRadius = new CornerRadius(imax ? 0 : 3);
        FrontSpeakerL.CornerRadius = new CornerRadius(imax ? 0 : 3);
        FrontSpeakerR.CornerRadius = new CornerRadius(imax ? 0 : 3);
        SpeakerDriverL1.CornerRadius = new CornerRadius(imax ? 0 : 4);
        SpeakerDriverL2.CornerRadius = new CornerRadius(imax ? 0 : 2);
        SpeakerDriverR1.CornerRadius = new CornerRadius(imax ? 0 : 4);
        SpeakerDriverR2.CornerRadius = new CornerRadius(imax ? 0 : 2);

        var cap = imax ? PenLineCap.Flat : PenLineCap.Round;
        var dash = imax ? new DoubleCollection { 2.0, 1.5 } : null;
        foreach (var wave in new[] { RearWave1, RearWave2, RearWave3, CenterWave1, CenterWave2, FrontWave1, FrontWave2, FrontWave3 })
        {
            wave.StrokeStartLineCap = cap;
            wave.StrokeEndLineCap = cap;
            wave.StrokeDashArray = dash;
        }

        ProjectionBeam.Fill = new LinearGradientBrush(
            new GradientStopCollection
            {
                new GradientStop((Color)ColorConverter.ConvertFromString(imax ? "#55FFBF24" : "#4438BDF8"), 0),
                new GradientStop((Color)ColorConverter.ConvertFromString(imax ? "#22D99B16" : "#1C67E8F9"), 0.5),
                new GradientStop((Color)ColorConverter.ConvertFromString(imax ? "#08F59E0B" : "#06FAFAFA"), 1)
            },
            new Point(0, 0.5),
            new Point(1, 0.5));

        AppTitleText.Text = imax ? "AUDIOSPLITTER CONSOLE" : "AUDIOSPLITTER";
        if (_engine == null)
        {
            StatusText.Text = imax ? "STANDBY" : "STOPPED";
            FormatText.Text = imax ? "SHOW LOCAL - STANDBY" : "Ready to route audio";
            StartStopButton.Content = imax ? "RUN" : "Start Routing";
            StartStopButton.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(imax ? "#140F00" : "#FAFAFA"));
            StartStopButton.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(imax ? "#FFBF24" : "#FAFAFA"));
            StartStopButton.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(imax ? "#FFBF24" : "#09090B"));
        }
        else
        {
            StatusText.Text = imax ? "** ACTIVE **" : "● RUNNING";
            StartStopButton.Content = imax ? "STOP" : "Stop Routing";
            StartStopButton.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(imax ? "#F5B01C" : "#1AEF4444"));
            StartStopButton.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(imax ? "#FFD147" : "#33EF4444"));
            StartStopButton.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(imax ? "#040300" : "#F87171"));
        }
    }

    private void InitializePixelGlowPool()
    {
        var pixelBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FFBF24"));
        // 13x13 grid of discrete 2.5x2.5px phosphor pixels snapped around cursor
        for (int i = 0; i < 169; i++)
        {
            var r = new System.Windows.Shapes.Rectangle
            {
                Width = 2.5,
                Height = 2.5,
                Fill = pixelBrush,
                Opacity = 0
            };
            _pixelPool.Add(r);
            ImaxMousePixelGrid.Children.Add(r);
        }
    }

    private void MainWindow_MouseMove(object sender, MouseEventArgs e)
    {
        if (_config.Theme != AppTheme.ImaxAmber || _pixelPool.Count == 0)
        {
            return;
        }

        Point pos = e.GetPosition(ImaxMousePixelGrid);
        const double step = 6.0;
        double baseX = Math.Round(pos.X / step) * step;
        double baseY = Math.Round(pos.Y / step) * step;

        int idx = 0;
        for (int dy = -6; dy <= 6; dy++)
        {
            for (int dx = -6; dx <= 6; dx++)
            {
                var rect = _pixelPool[idx++];
                double px = baseX + dx * step;
                double py = baseY + dy * step;
                double dist = Math.Sqrt(dx * dx + dy * dy);

                if (dist > 6.2)
                {
                    rect.Opacity = 0;
                    continue;
                }

                // Deterministic hash per grid cell so fixed background pixels twinkle organically
                int gx = (int)(px / step);
                int gy = (int)(py / step);
                int hash = ((gx * 73856093) ^ (gy * 19349663)) & 0xFF;
                double cellWeight = 0.35 + 0.65 * (hash / 255.0);
                double falloff = Math.Max(0.0, 1.0 - (dist / 6.2));

                Canvas.SetLeft(rect, px);
                Canvas.SetTop(rect, py);
                rect.Opacity = (hash % 3 == 0 ? 0.04 : 0.28) * falloff * falloff * cellWeight;
            }
        }
    }

    private void ApplyTitleBarTheme(AppTheme theme)
    {
        if (_hwndSource == null) return;
        IntPtr hwnd = _hwndSource.Handle;

        int dark = 1;
        DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));

        // COLORREF is 0x00BBGGRR
        int captionColor = theme == AppTheme.ImaxAmber ? 0x00000508 : 0x000B0909;
        int textColor = theme == AppTheme.ImaxAmber ? 0x0024BFFF : 0x00FAFAFA;
        int borderColor = theme == AppTheme.ImaxAmber ? 0x000DA0E5 : 0x002A2727;

        DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref captionColor, sizeof(int));
        DwmSetWindowAttribute(hwnd, DwmwaTextColor, ref textColor, sizeof(int));
        DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref borderColor, sizeof(int));
    }

    private void FitToScreenWorkArea()
    {
        double layoutW = _config.SetupMode == SetupMode.SurroundTriple ? 1180.0 : 940.0;
        RootPanel.Measure(new Size(layoutW, double.PositiveInfinity));
        double contentH = Math.Max(580.0, RootPanel.DesiredSize.Height);
        // Account for non-client window titlebar + border so Viewbox has zero vertical letterboxing gap
        double chromeH = SystemParameters.WindowCaptionHeight + SystemParameters.ResizeFrameHorizontalBorderHeight * 2 + 10;
        double baseWindowH = contentH + chromeH;
        _designAspectRatio = layoutW / baseWindowH;

        var workArea = SystemParameters.WorkArea;
        double maxW = workArea.Width - 20;
        double maxH = workArea.Height - 20;

        // Launch at 1.2x natural size (clamped cleanly to screen work area)
        double targetH = Math.Min(baseWindowH * 1.2, maxH);
        double targetW = targetH * _designAspectRatio;
        if (targetW > maxW)
        {
            targetW = maxW;
            targetH = targetW / _designAspectRatio;
        }

        Width = targetW;
        Height = targetH;
        Left = workArea.Left + (workArea.Width - Width) / 2.0;
        Top = workArea.Top + (workArea.Height - Height) / 2.0;
    }

    private void ApplyEqToEngine()
    {
        if (_engine == null) return;
        _engine.FrontBassDb = _config.FrontBassDb;
        _engine.FrontTrebleDb = _config.FrontTrebleDb;
        _engine.FrontWidth = _config.FrontWidthPct / 100f;
        _engine.CenterBassDb = _config.CenterBassDb;
        _engine.CenterTrebleDb = _config.CenterTrebleDb;
        _engine.CenterWidth = _config.CenterWidthPct / 100f;
        _engine.RearBassDb = _config.RearBassDb;
        _engine.RearTrebleDb = _config.RearTrebleDb;
        _engine.RearWidth = _config.RearWidthPct / 100f;
    }

    private void DeletePresetButton_Click(object sender, RoutedEventArgs e)
    {
        if (PresetCombo.SelectedItem is not string name || !_config.Presets.ContainsKey(name))
        {
            PresetStatusText.Text = "No preset selected";
            return;
        }

        var result = MessageBox.Show(
            $"Delete preset '{name}'?",
            "Delete Preset",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (result != MessageBoxResult.Yes)
        {
            return;
        }

        _config.Presets.Remove(name);
        if (string.Equals(_config.ActivePresetName, name, StringComparison.OrdinalIgnoreCase))
        {
            _config.ActivePresetName = null;
        }

        _config.Save();
        RefreshPresetList();
        PresetStatusText.Text = $"Deleted '{name}'";
        PresetStatusText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#A1A1AA"));
    }

    private void CaptureWinVolButton_Click(object sender, RoutedEventArgs e)
    {
        var capture = (CaptureCombo.SelectedItem as DeviceEntry)?.Device;
        SetDeviceEndpointVolume(capture, 1.0f);
        RefreshCaptureVolumeBadge(capture);
    }

    private static void SetDeviceEndpointVolume(MMDevice? device, float levelScalar)
    {
        if (device == null) return;
        try
        {
            device.AudioEndpointVolume.Mute = false;
            device.AudioEndpointVolume.MasterVolumeLevelScalar = Math.Clamp(levelScalar, 0f, 1f);
        }
        catch
        {
            // Ignore if endpoint does not support volume control
        }
    }

    private void RearLoudnessCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        bool enabled = RearLoudnessCheck.IsChecked == true;
        if (_engine != null) _engine.RearLoudnessBoost = enabled;
        _config.RearLoudnessBoost = enabled;
        _config.Save();
        UpdatePresetActionButtons();
    }

    private void CinemaDspCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        bool enabled = CinemaDspCheck.IsChecked == true;
        if (_engine != null) _engine.CinemaSurroundDsp = enabled;
        _config.CinemaSurroundDsp = enabled;
        _config.Save();
        UpdatePresetActionButtons();
    }

    private void FrontLayoutButton_Click(object sender, RoutedEventArgs e)
    {
        bool currentMono = _engine?.FrontIsMono ?? (FrontLayoutButton.Content?.ToString() == "MONO");
        bool nextMono = !currentMono;
        _config.FrontMonoOverride = nextMono;
        if (_engine != null) _engine.FrontIsMono = nextMono;
        _config.Save();
        UpdateDeviceBadgesAndWarnings();
    }

    private void CenterLayoutButton_Click(object sender, RoutedEventArgs e)
    {
        bool currentMono = _engine?.CenterIsMono ?? (CenterLayoutButton.Content?.ToString() == "MONO");
        bool nextMono = !currentMono;
        _config.CenterMonoOverride = nextMono;
        if (_engine != null) _engine.CenterIsMono = nextMono;
        _config.Save();
        UpdateDeviceBadgesAndWarnings();
    }

    private async void AutoSyncButton_Click(object sender, RoutedEventArgs e)
    {
        if (_engine == null || _isCalibrating) return;

        var mic = (MicCombo.SelectedItem as DeviceEntry)?.Device;
        if (mic == null)
        {
            MessageBox.Show("Please select a microphone in 'SYNC MIC' to run Auto-Sync calibration.", "AudioSplitter", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _isCalibrating = true;
        AutoSyncButton.IsEnabled = false;
        TestPulseButton.IsEnabled = false;
        string prevFormat = FormatText.Text;

        try
        {
            var progress = new Progress<string>(msg => FormatText.Text = msg);
            var result = await MicSyncCalibrator.RunAsync(_engine, mic, progress);

            if (!result.Success)
            {
                FormatText.Text = prevFormat;
                MessageBox.Show(result.Summary, "Auto-Sync Calibration", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            foreach (var m in result.Measurements)
            {
                switch (m.Target)
                {
                    case CalibrationTarget.Front:
                        FrontDelaySlider.Value = m.AssignedDelayMs;
                        break;
                    case CalibrationTarget.Center:
                        CenterDelaySlider.Value = m.AssignedDelayMs;
                        break;
                    case CalibrationTarget.Rear:
                        RearDelaySlider.Value = m.AssignedDelayMs;
                        break;
                }
            }

            FormatText.Text = result.Summary;
        }
        catch (Exception ex)
        {
            FormatText.Text = prevFormat;
            MessageBox.Show($"Auto-Sync failed:\n{ex.Message}", "Auto-Sync Calibration", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _isCalibrating = false;
            AutoSyncButton.IsEnabled = _engine != null;
            TestPulseButton.IsEnabled = _engine != null;
        }
    }

    private void RearLayoutButton_Click(object sender, RoutedEventArgs e)
    {
        bool currentMono = _engine?.RearIsMono ?? (RearLayoutButton.Content?.ToString() == "MONO");
        bool nextMono = !currentMono;
        _config.RearMonoOverride = nextMono;
        if (_engine != null) _engine.RearIsMono = nextMono;
        _config.Save();
        UpdateDeviceBadgesAndWarnings();
    }

    private void RearModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        var mode = RearModeCombo.SelectedIndex == 0 ? RearChannelMode.AmbientSurround : RearChannelMode.StereoMirror;
        _config.RearMode = mode;
        if (_engine != null) _engine.RearMode = mode;
        _config.Save();
        UpdatePresetActionButtons();
    }

    private void BufferProfileCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        _config.BufferProfile = BufferProfileCombo.SelectedIndex switch
        {
            0 => BufferProfile.LowLatency,
            2 => BufferProfile.UltraStable,
            _ => BufferProfile.Balanced
        };
        _config.Save();
        UpdatePresetActionButtons();
    }

    private void TestPulseButton_Click(object sender, RoutedEventArgs e) => _engine?.TriggerSyncPulse();

    private void MeterTimer_Tick(object? sender, EventArgs e)
    {
        if (_engine == null) return;

        FrontLevelBar.Value = _engine.FrontLevel;
        RearLevelBar.Value = _engine.RearLevel;
        FrontBufferText.Text = $"Buf: {_engine.FrontBufferMs:0} ms";
        RearBufferText.Text = $"Buf: {_engine.RearBufferMs:0} ms";

        _smoothFrontLevel = _smoothFrontLevel * 0.50f + _engine.FrontLevel * 0.50f;
        _smoothRearLevel = _smoothRearLevel * 0.50f + _engine.RearLevel * 0.50f;

        if (_engine.HasCenterBranch)
        {
            CenterLevelBar.Value = _engine.CenterLevel;
            CenterBufferText.Text = $"Buf: {_engine.CenterBufferMs:0} ms";
            _smoothCenterLevel = _smoothCenterLevel * 0.50f + _engine.CenterLevel * 0.50f;
        }
        else
        {
            _smoothCenterLevel = 0f;
        }

        UpdateWaveAnimations(_smoothFrontLevel, _smoothCenterLevel, _smoothRearLevel);
    }

    private void UpdateWaveAnimations(float frontLvl, float centerLvl, float rearLvl)
    {
        if (FrontWave1 == null || RearWave1 == null) return;

        if (frontLvl < 0.012f)
        {
            FrontWave1.Opacity = 0.12;
            FrontWave2.Opacity = 0.07;
            FrontWave3.Opacity = 0.04;
        }
        else
        {
            FrontWave1.Opacity = Math.Clamp(frontLvl * 3.8, 0.20, 0.98);
            FrontWave2.Opacity = Math.Clamp((frontLvl - 0.05) * 3.2, 0.07, 0.80);
            FrontWave3.Opacity = Math.Clamp((frontLvl - 0.16) * 2.8, 0.04, 0.60);
        }

        if (CenterWave1 != null && CenterWave2 != null)
        {
            if (centerLvl < 0.012f)
            {
                CenterWave1.Opacity = 0.12;
                CenterWave2.Opacity = 0.07;
            }
            else
            {
                CenterWave1.Opacity = Math.Clamp(centerLvl * 3.8, 0.20, 0.98);
                CenterWave2.Opacity = Math.Clamp((centerLvl - 0.05) * 3.2, 0.07, 0.80);
            }
        }

        if (rearLvl < 0.012f)
        {
            RearWave1.Opacity = 0.12;
            RearWave2.Opacity = 0.07;
            RearWave3.Opacity = 0.04;
        }
        else
        {
            RearWave1.Opacity = Math.Clamp(rearLvl * 3.8, 0.20, 0.98);
            RearWave2.Opacity = Math.Clamp((rearLvl - 0.05) * 3.2, 0.07, 0.80);
            RearWave3.Opacity = Math.Clamp((rearLvl - 0.16) * 2.8, 0.04, 0.60);
        }

        float maxLvl = MathF.Max(frontLvl, MathF.Max(centerLvl, rearLvl));
        ProjectionBeam.Opacity = 0.65 + Math.Clamp(maxLvl * 0.35, 0.0, 0.30);
    }

    private void MainWindow_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.T && _engine != null && Keyboard.FocusedElement is not TextBox)
        {
            _engine.TriggerSyncPulse();
            e.Handled = true;
        }
    }

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (!_isExplicitExit)
        {
            e.Cancel = true;
            Hide();
            if (!_shownTrayHint && _trayIcon != null)
            {
                _shownTrayHint = true;
                _trayIcon.ShowBalloonTip(2000, "AudioSplitter", "Still running in the background. Right-click the tray icon to control or exit.", Forms.ToolTipIcon.Info);
            }
            return;
        }

        CleanupResources();
    }

    private void ExitApplication()
    {
        _isExplicitExit = true;
        CleanupResources();
        Application.Current.Shutdown();
    }

    private void CleanupResources()
    {
        if (_hwndSource != null)
        {
            IntPtr handle = _hwndSource.Handle;
            UnregisterHotKey(handle, HotkeyVolUpId);
            UnregisterHotKey(handle, HotkeyVolDownId);
            UnregisterHotKey(handle, HotkeyMuteId);
            _hwndSource.RemoveHook(WndProc);
            _hwndSource = null;
        }

        _meterTimer.Stop();
        _osdWindow.Close();
        _engine?.Dispose();
        _engine = null;
        _enumerator.Dispose();

        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        _trayIconHandle?.Dispose();
        _trayIconHandle = null;
    }
}
