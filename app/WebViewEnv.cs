using Microsoft.Web.WebView2.Core;
using System.IO;

namespace Sonor;

/// Shared WebView2 environment so SignInWindow and the Premium 256 kbps audio host
/// use the exact same Google session cookies, allow autoplay, and keep playing cleanly when collapsed.
public static class WebViewEnv
{
    private static Task<CoreWebView2Environment>? _sharedEnvTask;

    public static string UserDataFolder =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Sonor",
            "WebView2");

    public static void ResetSharedEnvironment()
    {
        _sharedEnvTask = null;
    }

    public static Task<CoreWebView2Environment> GetSharedEnvironmentAsync()
    {
        var existing = _sharedEnvTask;
        if (existing is { IsFaulted: false, IsCanceled: false })
            return existing;

        Directory.CreateDirectory(UserDataFolder);
        var options = new CoreWebView2EnvironmentOptions
        {
            AdditionalBrowserArguments =
                "--autoplay-policy=no-user-gesture-required " +
                "--disable-background-timer-throttling " +
                "--disable-renderer-backgrounding " +
                "--disable-backgrounding-occluded-windows " +
                "--disable-features=HardwareMediaKeyHandling,MediaSessionService " +
                "--disable-extensions " +
                "--disable-component-extensions-with-background-pages " +
                "--disable-sync " +
                "--disable-translate " +
                "--disable-default-apps " +
                "--renderer-process-limit=1 " +
                "--disk-cache-size=10485760 " +
                "--js-flags=--max-old-space-size=96"
        };
        var task = CoreWebView2Environment.CreateWithOptionsAsync(null, UserDataFolder, options).AsTask();
        _sharedEnvTask = task;
        _ = task.ContinueWith(
            t =>
            {
                if (ReferenceEquals(_sharedEnvTask, t))
                    _sharedEnvTask = null;
            },
            TaskContinuationOptions.NotOnRanToCompletion);
        return task;
    }
}
