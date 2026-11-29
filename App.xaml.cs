using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace AudioSplitter;

public partial class App : Application
{
    private const string MutexName = @"Local\AudioSplitter_SingleInstance_Mutex";
    private const string ShowEventName = @"Local\AudioSplitter_ShowWindow_Event";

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
            // Signal the running background tray instance to pop open its window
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
