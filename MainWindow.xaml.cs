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
    private bool _suppressEvents;
    private bool _isExplicitExit;
    private bool _shownTrayHint;

    public MainWindow(bool startMinimized = false)
    {
        _suppressEvents = true;
        _config = RouterConfig.Load();

        InitializeComponent();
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
        using var bmp = new Drawing.Bitmap(32, 32);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var bgBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(15, 23, 42));
            g.FillEllipse(bgBrush, 1, 1, 30, 30);

            using var ringPen = new Drawing.Pen(Drawing.Color.FromArgb(56, 189, 248), 2f);
            g.DrawEllipse(ringPen, 2, 2, 28, 28);

            // Stylized dual-channel bars (Cyan Front + Purple Rear)
            using var frontBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(56, 189, 248));
            using var rearBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(167, 139, 250));
            g.FillRectangle(frontBrush, 9, 10, 4, 12);
            g.FillRectangle(frontBrush, 14, 7, 4, 18);
            g.FillRectangle(rearBrush, 19, 11, 4, 10);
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
        RegisterGlobalHotkeys();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey)
        {
            int id = wParam.ToInt32();
            if (id == HotkeyVolUpId)
            {
                MasterVolSlider.Value = Math.Clamp(Math.Round(MasterVolSlider.Value) + 5, 0, 150);
                _osdWindow.ShowVolume((int)Math.Round(MasterVolSlider.Value), _config.MasterMuted);
                handled = true;
            }
            else if (id == HotkeyVolDownId)
            {
                MasterVolSlider.Value = Math.Clamp(Math.Round(MasterVolSlider.Value) - 5, 0, 150);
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

        FrontDelaySlider.Value = Math.Clamp(_config.FrontDelayMs, 0, 600);
        RearDelaySlider.Value = Math.Clamp(_config.RearDelayMs, 0, 600);
        FrontVolSlider.Value = Math.Clamp(_config.FrontVolumePct ?? 100, 0, 200);
        RearVolSlider.Value = Math.Clamp(_config.RearVolumePct ?? 100, 0, 200);
        MasterVolSlider.Value = Math.Clamp(_config.MasterVolumePct, 0, 150);

        FrontDelayValueText.Text = $"{(int)FrontDelaySlider.Value} ms";
        RearDelayValueText.Text = $"{(int)RearDelaySlider.Value} ms";

        FrontBassSlider.Value = Math.Clamp(_config.FrontBassDb, -12, 12);
        FrontTrebleSlider.Value = Math.Clamp(_config.FrontTrebleDb, -12, 12);
        FrontWidthSlider.Value = Math.Clamp(_config.FrontWidthPct, 0, 200);
        RearBassSlider.Value = Math.Clamp(_config.RearBassDb, -12, 12);
        RearTrebleSlider.Value = Math.Clamp(_config.RearTrebleDb, -12, 12);
        RearWidthSlider.Value = Math.Clamp(_config.RearWidthPct, 0, 200);
        UpdateEqLabels();

        UpdateVolumeLabels((int)FrontVolSlider.Value, (int)RearVolSlider.Value);
        UpdateMasterUi();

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
                (bool isMono, _) = DelayedOutputBranch.DetectMonoCapability(d);
                return new DeviceEntry(d, $"{d.FriendlyName} [{d.AudioClient.MixFormat.SampleRate}Hz/{d.AudioClient.MixFormat.Channels}ch -> {(isMono ? "MONO" : "STEREO")}]");
            })
            .ToList();

        CaptureCombo.ItemsSource = sourceEntries;
        FrontCombo.ItemsSource = outputEntries;
        RearCombo.ItemsSource = outputEntries.ToList();

        CaptureCombo.SelectedItem = FindOrDefault(sourceEntries, _config.CaptureDeviceId,
            d => d.FriendlyName.StartsWith("CABLE Input", StringComparison.OrdinalIgnoreCase)
              || d.FriendlyName.Contains("Speakers (VB-Audio", StringComparison.OrdinalIgnoreCase),
            d => d.FriendlyName.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase) || d.FriendlyName.Contains("CABLE", StringComparison.OrdinalIgnoreCase));

        FrontCombo.SelectedItem = FindOrDefault(outputEntries, _config.FrontDeviceId,
            d => d.FriendlyName.Contains("Edifier", StringComparison.OrdinalIgnoreCase),
            d => d.FriendlyName.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase));

        RearCombo.SelectedItem = FindOrDefault(outputEntries, _config.RearDeviceId,
            d => d.FriendlyName.Contains("Lumio", StringComparison.OrdinalIgnoreCase) || d.FriendlyName.Contains("Arc", StringComparison.OrdinalIgnoreCase),
            d => d.FriendlyName.Contains("HDMI", StringComparison.OrdinalIgnoreCase) || d.FriendlyName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) || d.FriendlyName.Contains("Projector", StringComparison.OrdinalIgnoreCase));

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
        var rear = (RearCombo.SelectedItem as DeviceEntry)?.Device;

        if (front != null)
        {
            (bool autoMono, string reason) = DelayedOutputBranch.DetectMonoCapability(front);
            bool effectiveMono = _config.FrontMonoOverride ?? autoMono;
            FrontLayoutButton.Content = effectiveMono ? "MONO" : "STEREO";
            FrontAutoText.Text = _config.FrontMonoOverride.HasValue ? $"Manual override ({reason})" : reason;
        }

        if (rear != null)
        {
            (bool autoMono, string reason) = DelayedOutputBranch.DetectMonoCapability(rear);
            bool effectiveMono = _config.RearMonoOverride ?? autoMono;
            RearLayoutButton.Content = effectiveMono ? "MONO" : "STEREO";
            RearAutoText.Text = _config.RearMonoOverride.HasValue ? $"Manual override ({reason})" : reason;
        }

        RefreshCaptureVolumeBadge(capture);

        var warnings = new List<string>();
        if (capture != null && (capture.ID == front?.ID || capture.ID == rear?.ID))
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

        if (warnings.Count > 0)
        {
            WarningText.Text = string.Join(" ", warnings);
            WarningText.Visibility = Visibility.Visible;
        }
        else
        {
            WarningText.Visibility = Visibility.Collapsed;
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
            CaptureWinVolButton.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(
                muted || capPct < 90 ? "#D97706" : "#0369A1"));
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

    private void ApplyUnifiedChannelVolume(MMDevice? device, int unifiedPct, bool isFront)
    {
        (float winScalar, float boost) = SplitUnifiedVolume(unifiedPct);
        SetDeviceEndpointVolume(device, winScalar);

        if (_engine != null)
        {
            if (isFront) _engine.FrontGain = boost;
            else _engine.RearGain = boost;
        }
    }

    private void UpdateVolumeLabels(int frontPct, int rearPct)
    {
        (float fWin, float fBoost) = SplitUnifiedVolume(frontPct);
        FrontVolValueText.Text = $"{frontPct}%";
        FrontVolDetailText.Text = fBoost > 1.001f
            ? $"Win: 100%  |  Digital Boost: {fBoost:0.00}x"
            : $"Win: {(int)Math.Round(fWin * 100)}%";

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
            _config.MasterMuted ? "#F87171" : "#F8FAFC"));
        MasterMuteButton.Content = _config.MasterMuted ? "Unmute" : "Mute";
        MasterMuteButton.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(
            _config.MasterMuted ? "#DC2626" : "#334155"));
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
        var rear = (RearCombo.SelectedItem as DeviceEntry)?.Device;

        if (capture == null || front == null || rear == null)
        {
            if (showErrorDialog)
            {
                MessageBox.Show("Please select Capture, Front, and Rear audio devices.", "AudioSplitter", MessageBoxButton.OK, MessageBoxImage.Warning);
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
        int rearPct = (int)Math.Round(RearVolSlider.Value);
        (float fWin, float fBoost) = SplitUnifiedVolume(frontPct);
        (float rWin, float rBoost) = SplitUnifiedVolume(rearPct);

        try
        {
            SetDeviceEndpointVolume(front, fWin);
            SetDeviceEndpointVolume(rear, rWin);

            _config.CaptureDeviceId = capture.ID;
            _config.FrontDeviceId = front.ID;
            _config.RearDeviceId = rear.ID;
            _config.FrontVolumePct = frontPct;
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
                targetJitter);

            ApplyEqToEngine();
            _engine.Start();

            StatusBadge.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#166534"));
            StatusText.Text = "RUNNING";
            StatusText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#86EFAC"));

            string inRate = $"{_engine.CaptureSampleRate / 1000.0:0.#} kHz";
            string outRates = $"{_engine.FrontDeviceSampleRate / 1000.0:0.#}k / {_engine.RearDeviceSampleRate / 1000.0:0.#}k";
            FormatText.Text = $"{inRate} {_engine.CaptureBitsPerSample}-bit • {_engine.CaptureChannels}ch  |  Out: {outRates}";

            StartStopButton.Content = "Stop Routing";
            StartStopButton.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#DC2626"));
            TestPulseButton.IsEnabled = true;

            CaptureCombo.IsEnabled = false;
            FrontCombo.IsEnabled = false;
            RearCombo.IsEnabled = false;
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

        StatusBadge.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#334155"));
        StatusText.Text = "STOPPED";
        StatusText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#CBD5E1"));
        FormatText.Text = "Stopped";

        StartStopButton.Content = "Start Routing";
        StartStopButton.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#16A34A"));
        TestPulseButton.IsEnabled = false;

        FrontLevelBar.Value = 0;
        RearLevelBar.Value = 0;
        FrontBufferText.Text = "Buf: -- ms";
        RearBufferText.Text = "Buf: -- ms";

        CaptureCombo.IsEnabled = true;
        FrontCombo.IsEnabled = true;
        RearCombo.IsEnabled = true;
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

    private void DeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;

        var capture = (CaptureCombo.SelectedItem as DeviceEntry)?.Device;
        var front = (FrontCombo.SelectedItem as DeviceEntry)?.Device;
        var rear = (RearCombo.SelectedItem as DeviceEntry)?.Device;

        if (front != null && front.ID != _config.FrontDeviceId) _config.FrontMonoOverride = null;
        if (rear != null && rear.ID != _config.RearDeviceId) _config.RearMonoOverride = null;

        _config.CaptureDeviceId = capture?.ID;
        _config.FrontDeviceId = front?.ID;
        _config.RearDeviceId = rear?.ID;
        _config.Save();

        UpdateDeviceBadgesAndWarnings();
    }

    private void FrontDelaySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressEvents) return;
        int ms = (int)Math.Round(FrontDelaySlider.Value);
        FrontDelayValueText.Text = $"{ms} ms";
        if (_engine != null) _engine.FrontDelayMs = ms;
        _config.FrontDelayMs = ms;
        _config.Save();
    }

    private void RearDelaySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressEvents) return;
        int ms = (int)Math.Round(RearDelaySlider.Value);
        RearDelayValueText.Text = $"{ms} ms";
        if (_engine != null) _engine.RearDelayMs = ms;
        _config.RearDelayMs = ms;
        _config.Save();
    }

    private void AdjustFrontDelay_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && int.TryParse(btn.Tag?.ToString(), out int delta))
        {
            FrontDelaySlider.Value = Math.Clamp(FrontDelaySlider.Value + delta, 0, 600);
        }
    }

    private void AdjustRearDelay_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && int.TryParse(btn.Tag?.ToString(), out int delta))
        {
            RearDelaySlider.Value = Math.Clamp(RearDelaySlider.Value + delta, 0, 600);
        }
    }

    private void FrontVolSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressEvents) return;
        int pct = (int)Math.Round(FrontVolSlider.Value);
        var front = (FrontCombo.SelectedItem as DeviceEntry)?.Device;
        ApplyUnifiedChannelVolume(front, pct, isFront: true);
        UpdateVolumeLabels(pct, (int)Math.Round(RearVolSlider.Value));
        _config.FrontVolumePct = pct;
        _config.Save();
    }

    private void RearVolSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressEvents) return;
        int pct = (int)Math.Round(RearVolSlider.Value);
        var rear = (RearCombo.SelectedItem as DeviceEntry)?.Device;
        ApplyUnifiedChannelVolume(rear, pct, isFront: false);
        UpdateVolumeLabels((int)Math.Round(FrontVolSlider.Value), pct);
        _config.RearVolumePct = pct;
        _config.Save();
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
            PresetNameBox.Text = _config.ActivePresetName;
        }
        else if (names.Count > 0)
        {
            PresetCombo.SelectedIndex = 0;
            PresetNameBox.Text = names[0];
        }
        else
        {
            PresetCombo.SelectedItem = null;
            PresetNameBox.Text = string.Empty;
        }

        _suppressEvents = prev;
    }

    private void PresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        if (PresetCombo.SelectedItem is not string name) return;
        PresetNameBox.Text = name;
        if (_config.Presets.TryGetValue(name, out var preset))
        {
            ApplyPreset(name, preset);
        }
    }

    private void LoadPresetButton_Click(object sender, RoutedEventArgs e)
    {
        string? name = PresetCombo.SelectedItem as string;
        if (string.IsNullOrEmpty(name) || !_config.Presets.TryGetValue(name, out var preset))
        {
            PresetStatusText.Text = "Select a preset to load";
            return;
        }

        PresetNameBox.Text = name;
        ApplyPreset(name, preset);
    }

    private void ApplyPreset(string name, AudioPreset preset)
    {
        _config.FrontDelayMs = preset.FrontDelayMs;
        _config.RearDelayMs = preset.RearDelayMs;
        _config.FrontVolumePct = preset.FrontVolumePct;
        _config.RearVolumePct = preset.RearVolumePct;
        _config.MasterVolumePct = preset.MasterVolumePct;
        _config.FrontBassDb = preset.FrontBassDb;
        _config.FrontTrebleDb = preset.FrontTrebleDb;
        _config.FrontWidthPct = preset.FrontWidthPct;
        _config.RearBassDb = preset.RearBassDb;
        _config.RearTrebleDb = preset.RearTrebleDb;
        _config.RearWidthPct = preset.RearWidthPct;
        _config.RearMode = preset.RearMode;
        _config.RearLoudnessBoost = preset.RearLoudnessBoost;
        _config.CinemaSurroundDsp = preset.CinemaSurroundDsp;
        _config.FrontMonoOverride = preset.FrontMonoOverride;
        _config.RearMonoOverride = preset.RearMonoOverride;
        _config.BufferProfile = preset.BufferProfile;
        _config.ActivePresetName = name;
        _config.Save();

        LoadConfigIntoUi();

        var front = (FrontCombo.SelectedItem as DeviceEntry)?.Device;
        var rear = (RearCombo.SelectedItem as DeviceEntry)?.Device;
        ApplyUnifiedChannelVolume(front, preset.FrontVolumePct, isFront: true);
        ApplyUnifiedChannelVolume(rear, preset.RearVolumePct, isFront: false);

        if (_engine != null)
        {
            _engine.FrontDelayMs = preset.FrontDelayMs;
            _engine.RearDelayMs = preset.RearDelayMs;
            _engine.MasterGain = preset.MasterVolumePct / 100f;
            _engine.RearMode = preset.RearMode;
            _engine.RearLoudnessBoost = preset.RearLoudnessBoost;
            _engine.CinemaSurroundDsp = preset.CinemaSurroundDsp;
            if (preset.FrontMonoOverride.HasValue) _engine.FrontIsMono = preset.FrontMonoOverride.Value;
            if (preset.RearMonoOverride.HasValue) _engine.RearIsMono = preset.RearMonoOverride.Value;
            ApplyEqToEngine();
        }

        PresetStatusText.Text = $"Loaded '{name}'";
    }

    private void SavePresetButton_Click(object sender, RoutedEventArgs e)
    {
        string name = PresetNameBox.Text.Trim();
        if (string.IsNullOrEmpty(name))
        {
            PresetStatusText.Text = "Enter a preset name";
            return;
        }

        var preset = new AudioPreset
        {
            FrontDelayMs = (int)Math.Round(FrontDelaySlider.Value),
            RearDelayMs = (int)Math.Round(RearDelaySlider.Value),
            FrontVolumePct = (int)Math.Round(FrontVolSlider.Value),
            RearVolumePct = (int)Math.Round(RearVolSlider.Value),
            MasterVolumePct = (int)Math.Round(MasterVolSlider.Value),
            FrontBassDb = (float)Math.Round(FrontBassSlider.Value),
            FrontTrebleDb = (float)Math.Round(FrontTrebleSlider.Value),
            FrontWidthPct = (int)Math.Round(FrontWidthSlider.Value),
            RearBassDb = (float)Math.Round(RearBassSlider.Value),
            RearTrebleDb = (float)Math.Round(RearTrebleSlider.Value),
            RearWidthPct = (int)Math.Round(RearWidthSlider.Value),
            RearMode = _config.RearMode,
            RearLoudnessBoost = RearLoudnessCheck.IsChecked == true,
            CinemaSurroundDsp = CinemaDspCheck.IsChecked == true,
            FrontMonoOverride = _config.FrontMonoOverride,
            RearMonoOverride = _config.RearMonoOverride,
            BufferProfile = _config.BufferProfile
        };

        _config.Presets[name] = preset;
        _config.ActivePresetName = name;
        _config.Save();

        RefreshPresetList();
        PresetStatusText.Text = $"Saved '{name}'";
    }

    private void FrontEqSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressEvents) return;
        _config.FrontBassDb = (float)Math.Round(FrontBassSlider.Value);
        _config.FrontTrebleDb = (float)Math.Round(FrontTrebleSlider.Value);
        _config.FrontWidthPct = (int)Math.Round(FrontWidthSlider.Value);
        UpdateEqLabels();
        ApplyEqToEngine();
        _config.Save();
    }

    private void RearEqSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressEvents) return;
        _config.RearBassDb = (float)Math.Round(RearBassSlider.Value);
        _config.RearTrebleDb = (float)Math.Round(RearTrebleSlider.Value);
        _config.RearWidthPct = (int)Math.Round(RearWidthSlider.Value);
        UpdateEqLabels();
        ApplyEqToEngine();
        _config.Save();
    }

    private void ResetFrontEq_Click(object sender, RoutedEventArgs e)
    {
        bool prev = _suppressEvents;
        _suppressEvents = true;
        FrontBassSlider.Value = 0;
        FrontTrebleSlider.Value = 0;
        FrontWidthSlider.Value = 100;
        _suppressEvents = prev;

        _config.FrontBassDb = 0;
        _config.FrontTrebleDb = 0;
        _config.FrontWidthPct = 100;
        UpdateEqLabels();
        ApplyEqToEngine();
        _config.Save();
    }

    private void ResetRearEq_Click(object sender, RoutedEventArgs e)
    {
        bool prev = _suppressEvents;
        _suppressEvents = true;
        RearBassSlider.Value = 0;
        RearTrebleSlider.Value = 0;
        RearWidthSlider.Value = 100;
        _suppressEvents = prev;

        _config.RearBassDb = 0;
        _config.RearTrebleDb = 0;
        _config.RearWidthPct = 100;
        UpdateEqLabels();
        ApplyEqToEngine();
        _config.Save();
    }

    private void UpdateEqLabels()
    {
        static string FormatDb(double v) => v > 0 ? $"+{v:0} dB" : $"{v:0} dB";
        FrontBassText.Text = FormatDb(FrontBassSlider.Value);
        FrontTrebleText.Text = FormatDb(FrontTrebleSlider.Value);
        FrontWidthText.Text = $"{FrontWidthSlider.Value:0}%";
        RearBassText.Text = FormatDb(RearBassSlider.Value);
        RearTrebleText.Text = FormatDb(RearTrebleSlider.Value);
        RearWidthText.Text = $"{RearWidthSlider.Value:0}%";
    }

    private void ApplyEqToEngine()
    {
        if (_engine == null) return;
        _engine.FrontBassDb = _config.FrontBassDb;
        _engine.FrontTrebleDb = _config.FrontTrebleDb;
        _engine.FrontWidth = _config.FrontWidthPct / 100f;
        _engine.RearBassDb = _config.RearBassDb;
        _engine.RearTrebleDb = _config.RearTrebleDb;
        _engine.RearWidth = _config.RearWidthPct / 100f;
    }

    private void DeletePresetButton_Click(object sender, RoutedEventArgs e)
    {
        string? name = PresetCombo.SelectedItem as string;
        if (string.IsNullOrEmpty(name))
        {
            name = PresetNameBox.Text.Trim();
        }
        if (string.IsNullOrEmpty(name) || !_config.Presets.Remove(name))
        {
            PresetStatusText.Text = "No preset selected";
            return;
        }

        if (string.Equals(_config.ActivePresetName, name, StringComparison.OrdinalIgnoreCase))
        {
            _config.ActivePresetName = null;
        }

        _config.Save();
        RefreshPresetList();
        PresetStatusText.Text = $"Deleted '{name}'";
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
    }

    private void CinemaDspCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        bool enabled = CinemaDspCheck.IsChecked == true;
        if (_engine != null) _engine.CinemaSurroundDsp = enabled;
        _config.CinemaSurroundDsp = enabled;
        _config.Save();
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
    }

    private void TestPulseButton_Click(object sender, RoutedEventArgs e) => _engine?.TriggerSyncPulse();

    private void MeterTimer_Tick(object? sender, EventArgs e)
    {
        if (_engine == null) return;

        FrontLevelBar.Value = _engine.FrontLevel;
        RearLevelBar.Value = _engine.RearLevel;
        FrontBufferText.Text = $"Buf: {_engine.FrontBufferMs:0} ms";
        RearBufferText.Text = $"Buf: {_engine.RearBufferMs:0} ms";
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
