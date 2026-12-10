using Microsoft.UI.Xaml;
using System.Threading;

namespace Sonor;

public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\Sonor_Windows_SingleInstance_Mutex";

    private Window? _window;
    private Mutex? _instanceMutex;

    public App()
    {
        this.InitializeComponent();

        // Global crash-logging safety net so Sonor never dies silently without diagnostic trace
        this.UnhandledException += (_, e) =>
        {
            AudioQualityHelper.LogDiagnostic($"UI UNHANDLED EXCEPTION: {e.Exception}");
            // Keep app alive for recoverable WinUI/C# UI exceptions instead of hard-crashing
            e.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            AudioQualityHelper.LogDiagnostic($"APPDOMAIN UNHANDLED EXCEPTION (terminating={e.IsTerminating}): {e.ExceptionObject}");
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            AudioQualityHelper.LogDiagnostic($"UNOBSERVED TASK EXCEPTION: {e.Exception}");
            e.SetObserved();
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        AppIdentity.RegisterProcessIdentity();

        bool createdNew;
        try
        {
            _instanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out createdNew);
        }
        catch
        {
            createdNew = true;
        }

        if (!createdNew)
        {
            // Another Sonor instance is already running (possibly hidden in the system tray) -> restore it!
            SystemTrayIcon.NotifyExistingInstance();
            try { _instanceMutex?.Dispose(); } catch { }
            _instanceMutex = null;
            Environment.Exit(0);
            return;
        }

        // Overlap Rust core init + settings + account + playback state + cached Home disk I/O
        // in parallel with MainWindow XAML construction so Frame 1 hydrates instantaneously!
        MainWindow.BeginStartupPrefetch();

        _window = new MainWindow();
        _window.Activate();
    }
}
