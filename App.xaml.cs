using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace AudioSplitter;

public partial class App : Application
{
    private const string MutexName = @"Local\AudioSplitter_SingleInstance_Mutex";
    private const string ShowEventName = @"Local\AudioSplitter_ShowWindow_Event";
    private const int AsfwAny = -1;

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int dwProcessId);

    private Mutex? _instanceMutex;
    private EventWaitHandle? _showEvent;

    public App()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _instanceMutex = new Mutex(initiallyOwned: true, MutexName, out bool isNewInstance);
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);

        if (!isNewInstance)
        {
            // Grant foreground permission to the running tray instance, then pop open its window
            AllowSetForegroundWindow(AsfwAny);
            _showEvent.Set();
            Shutdown();
            return;
        }

        bool startMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        var mainWindow = new MainWindow(startMinimized);
        MainWindow = mainWindow;

        if (!startMinimized)
        {
            mainWindow.Show();
            mainWindow.Topmost = true;
            mainWindow.Activate();
            mainWindow.Topmost = false;
        }

        // Listen for future launches trying to bring up the window
        Task.Run(() =>
        {
            while (_showEvent != null)
            {
                try
                {
                    _showEvent.WaitOne();
                    Dispatcher.BeginInvoke(() => mainWindow.RestoreFromTray());
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        });
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _showEvent?.Dispose();
        _showEvent = null;
        if (_instanceMutex != null)
        {
            try { _instanceMutex.ReleaseMutex(); } catch { }
            _instanceMutex.Dispose();
        }
        base.OnExit(e);
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(
            $"AudioSplitter encountered an unexpected error:\n{e.Exception.Message}",
            "AudioSplitter Error",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }
}
