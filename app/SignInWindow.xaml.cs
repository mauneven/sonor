using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using Windows.Graphics;
using Windows.UI;

namespace Sonor;

public sealed partial class SignInWindow : Window
{
    public event Action<string>? CookiesCaptured;
    private bool _captured;

    public SignInWindow(ElementTheme requestedTheme = ElementTheme.Default)
    {
        this.InitializeComponent();

        if (Content is FrameworkElement root)
            root.RequestedTheme = requestedTheme;

        SystemBackdrop = new MicaBackdrop { Kind = MicaKind.Base };
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarArea);
        SyncTitleBarButtons(requestedTheme);
        AppWindow.Resize(new SizeInt32(520, 720));
        var iconPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Sonor.ico");
        if (System.IO.File.Exists(iconPath))
            AppWindow.SetIcon(iconPath);

        Closed += (_, _) =>
        {
            // Release WebView2 immediately on window close so 0 Chromium processes linger in RAM
            try { AuthWebView.Close(); } catch { }
            WebViewEnv.ResetSharedEnvironment();
        };

        _ = InitializeWebViewAsync();
    }

    private void SyncTitleBarButtons(ElementTheme requestedTheme)
    {
        try
        {
            if (AppWindow is null || !AppWindowTitleBar.IsCustomizationSupported()) return;
            bool isDark = requestedTheme == ElementTheme.Dark
                || (requestedTheme == ElementTheme.Default && Application.Current.RequestedTheme == ApplicationTheme.Dark);
            var tb = AppWindow.TitleBar;
            tb.ButtonBackgroundColor = Colors.Transparent;
            tb.ButtonInactiveBackgroundColor = Colors.Transparent;
            if (isDark)
            {
                tb.ButtonForegroundColor = Color.FromArgb(255, 244, 244, 246);
                tb.ButtonHoverForegroundColor = Colors.White;
                tb.ButtonHoverBackgroundColor = Color.FromArgb(24, 255, 255, 255);
                tb.ButtonPressedForegroundColor = Color.FromArgb(220, 255, 255, 255);
                tb.ButtonPressedBackgroundColor = Color.FromArgb(16, 255, 255, 255);
                tb.ButtonInactiveForegroundColor = Color.FromArgb(140, 255, 255, 255);
            }
            else
            {
                tb.ButtonForegroundColor = Color.FromArgb(228, 0, 0, 0);
                tb.ButtonHoverForegroundColor = Colors.Black;
                tb.ButtonHoverBackgroundColor = Color.FromArgb(16, 0, 0, 0);
                tb.ButtonPressedForegroundColor = Color.FromArgb(180, 0, 0, 0);
                tb.ButtonPressedBackgroundColor = Color.FromArgb(26, 0, 0, 0);
                tb.ButtonInactiveForegroundColor = Color.FromArgb(110, 0, 0, 0);
            }
        }
        catch { }
    }

    private async Task InitializeWebViewAsync()
    {
        try
        {
            var env = await WebViewEnv.GetSharedEnvironmentAsync();
            await AuthWebView.EnsureCoreWebView2Async(env);
            var core = AuthWebView.CoreWebView2;

            core.NavigationStarting += (_, _) =>
            {
                DispatcherQueue.TryEnqueue(() => LoadingBar.Visibility = Visibility.Visible);
            };

            core.NavigationCompleted += async (_, _) =>
            {
                try
                {
                    DispatcherQueue.TryEnqueue(() => LoadingBar.Visibility = Visibility.Collapsed);
                    await TryCaptureSessionCookiesAsync();
                }
                catch (Exception ex)
                {
                    AudioQualityHelper.LogDiagnostic($"SignInWindow NavigationCompleted error: {ex.Message}");
                }
            };

            core.SourceChanged += async (_, _) =>
            {
                try
                {
                    await TryCaptureSessionCookiesAsync();
                }
                catch (Exception ex)
                {
                    AudioQualityHelper.LogDiagnostic($"SignInWindow SourceChanged error: {ex.Message}");
                }
            };

            // Clear ONLY YouTube/YouTube Music session cookies while keeping accounts.google.com cookies intact!
            // That way Google's Account Chooser remembers the previous account (1-click sign-in)
            // AND always lets the user pick or switch to another Google account instead of auto-signing in.
            try
            {
                var ytCookies = await core.CookieManager.GetCookiesAsync("https://music.youtube.com");
                foreach (var ck in ytCookies)
                {
                    if (ck.Domain.Contains("youtube.com", StringComparison.OrdinalIgnoreCase))
                        core.CookieManager.DeleteCookie(ck);
                }
            }
            catch { }

            // Official Google Account Chooser (NO passive=true -> always prompts to choose/switch account!)
            var hl = L10n.GetYouTubeHl(L10n.Lang);
            core.Navigate($"https://accounts.google.com/AccountChooser?service=youtube&continue=https%3A%2F%2Fmusic.youtube.com%2F&hl={hl}");
        }
        catch
        {
            LoadingBar.Visibility = Visibility.Collapsed;
        }
    }

    private async Task TryCaptureSessionCookiesAsync()
    {
        if (_captured || AuthWebView.CoreWebView2 is null) return;

        var currentUrl = AuthWebView.CoreWebView2.Source ?? string.Empty;
        if (!currentUrl.StartsWith("https://music.youtube.com", StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            var cookies = await AuthWebView.CoreWebView2.CookieManager.GetCookiesAsync("https://music.youtube.com");
            bool hasSapisid = cookies.Any(c =>
                c.Name == "__Secure-3PAPISID" ||
                c.Name == "SAPISID" ||
                c.Name == "__Secure-1PAPISID");

            if (!hasSapisid) return;

            _captured = true;
            var header = string.Join("; ", cookies.Select(c => $"{c.Name}={c.Value}"));
            CookiesCaptured?.Invoke(header);

            DispatcherQueue.TryEnqueue(() =>
            {
                try { Close(); } catch { }
            });
        }
        catch
        {
            // Retry on next navigation event
        }
    }
}
