using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI;
using WinRT.Interop;

namespace Sonor;

public sealed partial class MainWindow
{
    private static readonly HttpClient _ambientHttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(8)
    };

    private readonly SupporterStore _supporterStore = new();
    private ResourceDictionary? _customAccentDict;
    private Brush? _activeAccentBrush;
    private Brush? _activeAccentTextBrush;
    private string? _appliedBackdropKey;
    private PersonalizationState _personalizationRaw = PersonalizationState.Default;
    private PersonalizationState _personalization = PersonalizationState.Default;
    private Color _albumDominantColor = Color.FromArgb(255, 220, 76, 98);
    private string? _lastAmbientCoverUrl;
    private long _ambientExtractGen;
    private byte[]? _cachedCoverPixels;
    private int _cachedCoverW;
    private int _cachedCoverH;
    private bool _cachedBloomCircular;
    private WriteableBitmap? _cachedBloomBitmap;
    private WriteableBitmap? _cachedAmbientBitmap;

    private bool _hasAppliedCustomAccent;
    private bool _personalizationPreviewActive;
    private bool _isUpdatingTheme;
    private bool _isWindowClosed;
    private bool _backdropSwapPending;
    private string? _appliedSystemBackdropKind;
    private bool _accentRefreshPending;
    private bool _settingsRebuildPending;
    private bool _lastAppliedIsDark;
    private bool _lastAppliedIsOled;
    private bool _hasInitializedThemeState;
    private readonly Windows.UI.ViewManagement.UISettings _uiSettings = new();

    internal enum ThemeBrushKind
    {
        TextPrimary,
        TextSecondary,
        TextTertiary,
        CardBgDefault,
        CardBgSecondary,
        CardStroke,
        DividerStroke,
        SubtleFillSecondary,
        SubtleFillTertiary,
        LayerFillDefault,
        SkeletonFill,
        SkeletonCard,
        QueueDragFill
    }

    private bool DetectOsDarkTheme()
    {
        try
        {
            var bg = _uiSettings.GetColorValue(Windows.UI.ViewManagement.UIColorType.Background);
            return (bg.R + bg.G + bg.B) < 384;
        }
        catch
        {
            return Application.Current.RequestedTheme == ApplicationTheme.Dark;
        }
    }

    internal bool IsOledTheme => _personalization.ThemeMode == "oled";

    internal bool IsDarkTheme =>
        IsOledTheme
        || RootGrid.RequestedTheme switch
        {
            ElementTheme.Dark => true,
            ElementTheme.Light => false,
            _ => RootGrid.IsLoaded
                ? RootGrid.ActualTheme == ElementTheme.Dark
                : DetectOsDarkTheme()
        };

    internal ElementTheme EffectiveElementTheme =>
        IsDarkTheme ? ElementTheme.Dark : ElementTheme.Light;

    // Cached UI-thread theme brushes (eliminates hundreds of per-card SolidColorBrush WinRT allocations!)
    private static readonly Brush?[,] _themeBrushCache = new Brush?[3, 14];
    private static readonly Dictionary<uint, SolidColorBrush> _cachedBackdropBrushes = new();
    private Brush? _cachedSystemAccentDark;
    private Brush? _cachedSystemAccentDarkText;
    private Brush? _cachedSystemAccentLight;
    private Brush? _cachedSystemAccentLightText;

    private static SolidColorBrush GetCachedColorBrush(byte a, byte r, byte g, byte b)
    {
        uint key = ((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | b;
        if (!_cachedBackdropBrushes.TryGetValue(key, out var brush))
        {
            brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
            _cachedBackdropBrushes[key] = brush;
        }
        return brush;
    }

    internal Brush GetThemeBrush(ThemeBrushKind kind) =>
        GetThemeBrushFor(kind, IsDarkTheme, IsOledTheme);

    internal static Brush GetThemeBrushFor(ThemeBrushKind kind, bool isDark, bool isOled = false)
    {
        int bucket = !isDark ? 0 : (isOled ? 2 : 1);
        int idx = (int)kind;
        if (idx >= 0 && idx < 14 && _themeBrushCache[bucket, idx] is { } cached)
            return cached;

        Brush created = kind switch
        {
            ThemeBrushKind.TextPrimary => new SolidColorBrush(isDark
                ? Color.FromArgb(255, 255, 255, 255)
                : Color.FromArgb(228, 0, 0, 0)),
            ThemeBrushKind.TextSecondary => new SolidColorBrush(isDark
                ? Color.FromArgb(isOled ? (byte)204 : (byte)197, 255, 255, 255)
                : Color.FromArgb(158, 0, 0, 0)),
            ThemeBrushKind.TextTertiary => new SolidColorBrush(isDark
                ? Color.FromArgb(isOled ? (byte)148 : (byte)139, 255, 255, 255)
                : Color.FromArgb(114, 0, 0, 0)),
            ThemeBrushKind.CardBgDefault => new SolidColorBrush(isDark
                ? Color.FromArgb(isOled ? (byte)16 : (byte)13, 255, 255, 255)
                : Color.FromArgb(212, 255, 255, 255)),
            ThemeBrushKind.CardBgSecondary => new SolidColorBrush(isDark
                ? Color.FromArgb(isOled ? (byte)12 : (byte)9, 255, 255, 255)
                : Color.FromArgb(12, 0, 0, 0)),
            ThemeBrushKind.CardStroke => new SolidColorBrush(isDark
                ? Color.FromArgb(isOled ? (byte)30 : (byte)20, 255, 255, 255)
                : Color.FromArgb(20, 0, 0, 0)),
            ThemeBrushKind.DividerStroke => new SolidColorBrush(isDark
                ? Color.FromArgb(isOled ? (byte)32 : (byte)22, 255, 255, 255)
                : Color.FromArgb(20, 0, 0, 0)),
            ThemeBrushKind.SubtleFillSecondary => new SolidColorBrush(isDark
                ? Color.FromArgb(isOled ? (byte)20 : (byte)16, 255, 255, 255)
                : Color.FromArgb(14, 0, 0, 0)),
            ThemeBrushKind.SubtleFillTertiary => new SolidColorBrush(isDark
                ? Color.FromArgb(isOled ? (byte)14 : (byte)11, 255, 255, 255)
                : Color.FromArgb(22, 0, 0, 0)),
            ThemeBrushKind.LayerFillDefault => new SolidColorBrush(isDark
                ? (isOled ? Color.FromArgb(172, 6, 6, 8) : Color.FromArgb(14, 255, 255, 255))
                : Color.FromArgb(156, 255, 255, 255)),
            ThemeBrushKind.SkeletonFill => new SolidColorBrush(isDark
                ? Color.FromArgb(isOled ? (byte)26 : (byte)22, 255, 255, 255)
                : Color.FromArgb(24, 0, 0, 0)),
            ThemeBrushKind.SkeletonCard => new SolidColorBrush(isDark
                ? Color.FromArgb(isOled ? (byte)16 : (byte)13, 255, 255, 255)
                : Color.FromArgb(184, 255, 255, 255)),
            ThemeBrushKind.QueueDragFill => new SolidColorBrush(isDark
                ? (isOled ? Color.FromArgb(232, 22, 22, 26) : Color.FromArgb(224, 42, 42, 48))
                : Color.FromArgb(236, 255, 255, 255)),
            _ => new SolidColorBrush(isDark ? Colors.White : Color.FromArgb(228, 0, 0, 0))
        };

        if (idx >= 0 && idx < 14)
            _themeBrushCache[bucket, idx] = created;
        return created;
    }

    private Brush GetSystemAccentBrush(bool textVariant = false)
    {
        bool isDark = IsDarkTheme;
        Brush? cached = (isDark, textVariant) switch
        {
            (true, true) => _cachedSystemAccentDarkText,
            (true, false) => _cachedSystemAccentDark,
            (false, true) => _cachedSystemAccentLightText,
            (false, false) => _cachedSystemAccentLight
        };
        if (cached is not null) return cached;

        string key = (isDark, textVariant) switch
        {
            (true, true) => "SystemAccentColorLight3",
            (true, false) => "SystemAccentColorLight2",
            (false, true) => "SystemAccentColorDark2",
            (false, false) => "SystemAccentColorDark1"
        };
        Brush created = Application.Current.Resources.TryGetValue(key, out var raw) && raw is Color c
            ? new SolidColorBrush(c)
            : new SolidColorBrush(isDark
                ? Color.FromArgb(255, 96, 205, 255)
                : Color.FromArgb(255, 0, 103, 192));

        switch (isDark, textVariant)
        {
            case (true, true): _cachedSystemAccentDarkText = created; break;
            case (true, false): _cachedSystemAccentDark = created; break;
            case (false, true): _cachedSystemAccentLightText = created; break;
            case (false, false): _cachedSystemAccentLight = created; break;
        }
        return created;
    }

    private Brush GetActiveAccentBrush(bool textVariant = false)
    {
        if (textVariant && _activeAccentTextBrush is not null)
            return _activeAccentTextBrush;
        if (!textVariant && _activeAccentBrush is not null)
            return _activeAccentBrush;
        return GetSystemAccentBrush(textVariant);
    }

    private void SyncTitleBarTheme()
    {
        try
        {
            if (_isWindowClosed || AppWindow is null || !AppWindowTitleBar.IsCustomizationSupported()) return;
            var tb = AppWindow.TitleBar;
            bool isDark = IsDarkTheme;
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

    private void InitPersonalization()
    {
        _personalizationRaw = (_startupPersonalizationTask is { IsCompletedSuccessfully: true }
            ? _startupPersonalizationTask.Result
            : PersonalizationStore.Load());
        _personalization = PersonalizationStore.Effective(_personalizationRaw, _supporterStore.IsSupporter);
        _appliedSystemBackdropKind = "mica";

        _supporterStore.EntitlementChanged += isSupporter =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isWindowClosed) return;
                _personalization = PersonalizationStore.Effective(_personalizationRaw, isSupporter);
                ApplyAllPersonalizationVisuals();
                ScheduleSettingsRebuildIfActive();
            });
        };

        ApplyAllPersonalizationVisuals();

        // Keep Light/Dark surface brushes synced if the user switches Windows theme while Sonor is running.
        // Guarded with _isUpdatingTheme and deferred via DispatcherQueue to prevent re-entrant WinUI 3 crashes!
        RootGrid.ActualThemeChanged += (_, _) =>
        {
            if (_isUpdatingTheme || _isWindowClosed) return;
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
            {
                if (_isUpdatingTheme || _isWindowClosed) return;
                HandleLiveThemeChanged(rebuildActivePage: true);
            });
        };

        // Keep Windows System Accent Color synced live if the user changes it in Windows Personalization!
        _uiSettings.ColorValuesChanged += (_, _) =>
        {
            if (_isWindowClosed) return;
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (_isWindowClosed || _isUpdatingTheme) return;
                _cachedSystemAccentDark = null;
                _cachedSystemAccentDarkText = null;
                _cachedSystemAccentLight = null;
                _cachedSystemAccentLightText = null;
                if (string.Equals(_personalization.AccentPreset, "system", StringComparison.OrdinalIgnoreCase))
                {
                    MainNavBar.RefreshTheme();
                    PlayerModeBar.RefreshTheme();
                    if (_searchFilterBarLoaded && SearchFilterBar is not null) SearchFilterBar.RefreshTheme();
                    if (_librarySubBarLoaded && LibrarySubBar is not null) LibrarySubBar.RefreshTheme();
                    RefreshLyricAccentBars(GetActiveAccentBrush());
                    UpdateLikeButtonState();
                    UpdateSleepTimerUi();
                    UpdateRenderedTrackRowsNowPlaying();
                    UpdateQueueActiveHighlight();
                }
            });
        };

        // Defer Microsoft Store durable add-on entitlement check until after first frame settles.
        // CRITICAL: StoreContext.GetDefault() + InitializeWithWindow MUST run on the STA UI thread!
        _ = Task.Run(async () =>
        {
            await Task.Delay(1500);
            if (_isWindowClosed) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isWindowClosed) return;
                _ = _supporterStore.RefreshEntitlementAsync(_mainHwnd);
            });
        });
    }

    private void ScheduleSettingsRebuildIfActive()
    {
        if (_settingsRebuildPending || _isWindowClosed || _activePage != "settings") return;
        _settingsRebuildPending = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _settingsRebuildPending = false;
            if (_isWindowClosed || _activePage != "settings") return;
            OpenSettingsPage(PageTransitionKind.None);
        });
    }

    private void HandleLiveThemeChanged(bool rebuildActivePage)
    {
        if (_isWindowClosed) return;
        _isUpdatingTheme = true;
        try
        {
            _appliedBackdropKey = null;
            RunPersonalizationStep(nameof(ApplyPersonalizationBackdrop), ApplyPersonalizationBackdrop);
            RunPersonalizationStep(nameof(ApplyPersonalizationAmbientGlow), ApplyPersonalizationAmbientGlow);
            RunPersonalizationStep(nameof(ApplyPersonalizationAccent), ApplyPersonalizationAccent);
            RunPersonalizationStep(nameof(RefreshAllLiveVisualsForTheme), () => RefreshAllLiveVisualsForTheme(rebuildActivePage));
        }
        finally
        {
            _isUpdatingTheme = false;
        }
    }

    private void RefreshAllLiveVisualsForTheme(bool rebuildActivePage)
    {
        bool isDark = IsDarkTheme;
        bool isOled = IsOledTheme;
        bool themeChanged = !_hasInitializedThemeState
            || _lastAppliedIsDark != isDark
            || _lastAppliedIsOled != isOled;
        _hasInitializedThemeState = true;
        _lastAppliedIsDark = isDark;
        _lastAppliedIsOled = isOled;

        _cachedSystemAccentDark = null;
        _cachedSystemAccentDarkText = null;
        _cachedSystemAccentLight = null;
        _cachedSystemAccentLightText = null;
        InvalidateCarouselButtonBrushes();

        SyncTitleBarTheme();

        MainNavBar.SetThemeOverride(isDark);
        PlayerModeBar.SetThemeOverride(isDark);
        if (_searchFilterBarLoaded && SearchFilterBar is not null) SearchFilterBar.SetThemeOverride(isDark);
        if (_librarySubBarLoaded && LibrarySubBar is not null) LibrarySubBar.SetThemeOverride(isDark);

        StyleSearchSuggestionsPopup();
        RefreshArtistHeroVignetteForTheme();
        ApplyMainNavBarPillStyle(overArtistBanner: _artistHeroLoaded && ArtistHeroBackdropLayer is not null && ArtistHeroBackdropLayer.Visibility == Visibility.Visible);
        if (_initialized)
        {
            PopulateTrackArtistsPanel(_currentTrack);
            UpdateLikeButtonState();
            UpdateSleepTimerUi();
            if (_queueStageLoaded) RenderQueuePanel();
            if (_renderedTrackRows.Count > 0) UpdateRenderedTrackRowsNowPlaying();
            ApplyLyricsPersonalizationLive();
            if (_isMiniPlayer)
            {
                RenderMiniQueue();
                RenderMiniLyrics();
            }
        }

        if (!themeChanged) return;

        InvalidateAllPreservedVisualTrees();

        if (!rebuildActivePage) return;

        // Defer rebuilding the active page so we NEVER destroy visual trees inside a Click/Toggled/ThemeChanged walk!
        string pageSnapshot = _activePage;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_isWindowClosed || _activePage != pageSnapshot) return;
            try
            {
                if (_activeSkeletonRoot is not null)
                {
                    ShowPageSkeleton();
                    return;
                }
                double savedScroll = MainContentScroll.VerticalOffset;
                switch (_activePage)
                {
                    case "settings":
                        OpenSettingsPage(PageTransitionKind.None, fromBackStack: true, restoreScrollY: savedScroll);
                        break;
                    case "explore":
                        if (_exploreCache is not null)
                        {
                            ClearMainContent();
                            RenderExplore(_exploreCache);
                            if (savedScroll > 1.0) RestoreMainScrollOffset(savedScroll, _pageNavigationGen);
                        }
                        break;
                    case "home":
                        if (_homeCache is not null)
                        {
                            ClearMainContent();
                            RenderShelves(_homeCache);
                            if (savedScroll > 1.0) RestoreMainScrollOffset(savedScroll, _pageNavigationGen);
                        }
                        break;
                    case "library":
                        if (_libraryCache is not null)
                            RenderLibraryTab(_libraryCache, PageTransitionKind.None, restoreScroll: false, explicitScrollY: savedScroll);
                        break;
                    case "collection":
                        if (_activeCollection is not null)
                        {
                            RenderCollectionDetail(_activeCollection, PageTransitionKind.None);
                            if (savedScroll > 1.0) RestoreMainScrollOffset(savedScroll, _pageNavigationGen);
                        }
                        break;
                    case "artist":
                        {
                            var cur = _navHistory.Current;
                            if (string.Equals(cur.Page, "artist", StringComparison.OrdinalIgnoreCase))
                            {
                                _ = OpenArtistAsync(cur.ArtistBrowseId, cur.ArtistName ?? string.Empty,
                                    PageTransitionKind.None, fromBackStack: true, restoreScrollY: savedScroll);
                            }
                        }
                        break;
                    case "search":
                        if (!string.IsNullOrWhiteSpace(_currentSearchQuery))
                        {
                            _ = ExecuteSearchAsync(_currentSearchQuery, _currentSearchFilter,
                                PageTransitionKind.None, restoreScroll: true, fromBackStack: true, explicitScrollY: savedScroll);
                        }
                        break;
                    case "mood":
                        {
                            var cur = _navHistory.Current;
                            if (string.Equals(cur.Page, "mood", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(cur.MoodTitle))
                            {
                                var moodDto = new MoodChipDto(cur.MoodTitle, "#556688", cur.MoodBrowseId ?? string.Empty, cur.MoodParams ?? string.Empty);
                                _ = OpenMoodAsync(moodDto, PageTransitionKind.None, fromBackStack: true, restoreScrollY: savedScroll);
                            }
                        }
                        break;
                }
            }
            catch (Exception ex)
            {
                AudioQualityHelper.LogDiagnostic($"Deferred theme page refresh error: {ex.Message}");
            }
        });
    }

    private void SavePersonalizationAndApply(PersonalizationState next)
    {
        _personalizationRaw = next.Normalize();
        PersonalizationStore.Save(_personalizationRaw);
        _personalization = PersonalizationStore.Effective(_personalizationRaw, _supporterStore.IsSupporter);
        ApplyAllPersonalizationVisuals();
    }

    /// Applies a personalization change immediately if Supporter; otherwise shows a LIVE PREVIEW
    /// behind the Support Sonor modal and reverts smoothly if the user closes without unlocking!
    private async Task ApplyOrPreviewPersonalizationAsync(PersonalizationState candidate, bool refreshSettingsAfter = false)
    {
        var normalized = candidate.Normalize();
        if (_supporterStore.IsSupporter)
        {
            SavePersonalizationAndApply(normalized);
            if ((normalized.DynamicAlbumAmbient || normalized.AmbientCoverGlow) && _currentTrack is not null)
                EnsureCoverPixelsLoadedForAmbient();
            if (refreshSettingsAfter)
                ScheduleSettingsRebuildIfActive();
            return;
        }

        if (_personalizationPreviewActive || _dialogOpen) return;
        _personalizationPreviewActive = true;

        // Live preview before showing the Supporter modal so the user sees the exact effect on their app!
        var previous = _personalization;
        try
        {
            _personalization = normalized;
            ApplyAllPersonalizationVisuals();
            if ((normalized.DynamicAlbumAmbient || normalized.AmbientCoverGlow) && _currentTrack is not null)
                EnsureCoverPixelsLoadedForAmbient();

            await Task.Delay(240);

            bool unlocked = await ShowSupporterModalAsync();
            if (unlocked && _supporterStore.IsSupporter)
            {
                SavePersonalizationAndApply(normalized);
            }
            else
            {
                // User chose not to unlock -> smoothly undo EVERY previewed visual (accent, OLED, ambient, cover, lyrics)!
                _personalization = previous;
                ApplyAllPersonalizationVisuals();
            }
        }
        finally
        {
            _personalizationPreviewActive = false;
        }

        ScheduleSettingsRebuildIfActive();
    }

    private void EnsureCoverPixelsLoadedForAmbient()
    {
        if (_cachedCoverPixels is not null && _cachedCoverW > 0 && _cachedCoverH > 0)
        {
            RebuildAmbientBitmapsFromCache();
            ApplyPersonalizationAmbientGlow();
            return;
        }
        if (_currentTrack is not null)
        {
            var url = !string.IsNullOrEmpty(_currentTrack.ThumbnailUrl)
                ? _currentTrack.ThumbnailUrl
                : _currentTrack.HighResThumbnailUrl;
            _lastAmbientCoverUrl = null;
            UpdateAmbientColorFromCoverUrl(url, forceExtract: true);
        }
    }

    private void ApplyAllPersonalizationVisuals()
    {
        if (_isWindowClosed) return;
        bool prevGuard = _isUpdatingTheme;
        _isUpdatingTheme = true;
        try
        {
            RunPersonalizationStep(nameof(ApplyPersonalizationBackdrop), ApplyPersonalizationBackdrop);
            RunPersonalizationStep(nameof(ApplyPersonalizationAmbientGlow), ApplyPersonalizationAmbientGlow);
            RunPersonalizationStep(nameof(ApplyPersonalizationAccent), ApplyPersonalizationAccent);
            RunPersonalizationStep(nameof(ApplyCoverStyleVisuals), ApplyCoverStyleVisuals);
            RunPersonalizationStep(nameof(ApplyLyricsPersonalizationLive), ApplyLyricsPersonalizationLive);
            RunPersonalizationStep(nameof(RefreshAllLiveVisualsForTheme), () => RefreshAllLiveVisualsForTheme(rebuildActivePage: _initialized));
        }
        finally
        {
            _isUpdatingTheme = prevGuard;
        }
    }

    private static void RunPersonalizationStep(string name, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"ApplyAllPersonalizationVisuals[{name}] error: {ex}");
        }
    }

    private string ResolveDesiredSystemBackdropKind()
    {
        bool isOled = IsOledTheme;
        return _personalization.BackdropMaterial switch
        {
            "mica_alt" => (_isMiniPlayer && !isOled) ? "acrylic" : "mica_alt",
            "acrylic" => "acrylic",
            "solid" => "solid",
            _ => (_isMiniPlayer && !isOled) ? "acrylic" : "mica"
        };
    }

    private void ScheduleSystemBackdropSync()
    {
        if (_isWindowClosed) return;
        string desired = ResolveDesiredSystemBackdropKind();
        if (_appliedSystemBackdropKind == desired || _backdropSwapPending) return;

        _backdropSwapPending = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _backdropSwapPending = false;
            if (_isWindowClosed) return;

            string latestDesired = ResolveDesiredSystemBackdropKind();
            if (_appliedSystemBackdropKind == latestDesired) return;

            bool prevGuard = _isUpdatingTheme;
            _isUpdatingTheme = true;
            try
            {
                switch (latestDesired)
                {
                    case "mica_alt":
                        SystemBackdrop = MicaController.IsSupported()
                            ? new MicaBackdrop { Kind = MicaKind.BaseAlt }
                            : null;
                        break;
                    case "acrylic":
                        SystemBackdrop = DesktopAcrylicController.IsSupported()
                            ? new AlwaysActiveAcrylicBackdrop(DesktopAcrylicKind.Base)
                            : null;
                        break;
                    case "solid":
                        SystemBackdrop = null;
                        break;
                    default:
                        SystemBackdrop = MicaController.IsSupported()
                            ? new MicaBackdrop { Kind = MicaKind.Base }
                            : null;
                        break;
                }
                // Record applied kind ONLY after SystemBackdrop assignment succeeded
                _appliedSystemBackdropKind = latestDesired;
            }
            catch (Exception ex)
            {
                AudioQualityHelper.LogDiagnostic($"Deferred SystemBackdrop swap error: {ex.Message}");
            }
            finally
            {
                _isUpdatingTheme = prevGuard;
            }
        });
    }

    private void ApplyPersonalizationBackdrop()
    {
        if (_isWindowClosed) return;

        bool isOled = IsOledTheme;
        string mat = _personalization.BackdropMaterial;

        // Guarded theme switch so synchronous RootGrid.ActualThemeChanged cannot re-enter mid-theme-walk!
        bool prevGuard = _isUpdatingTheme;
        _isUpdatingTheme = true;
        try
        {
            if (isOled)
            {
                if (RootGrid.RequestedTheme != ElementTheme.Dark)
                    RootGrid.RequestedTheme = ElementTheme.Dark;
            }
            else if (RootGrid.RequestedTheme != ElementTheme.Default)
            {
                RootGrid.RequestedTheme = ElementTheme.Default;
            }
        }
        finally
        {
            _isUpdatingTheme = prevGuard;
        }

        bool isDark = IsDarkTheme;
        bool isLight = !isDark;
        string matKey = $"{_isMiniPlayer}|{isOled}|{mat}|{isLight}";

        // Sync Fullscreen overlay only if realized via x:Load
        if (_fullScreenLoaded && FullScreenOverlay is not null)
        {
            FullScreenOverlay.Background = isOled
                ? GetCachedColorBrush(255, 0, 0, 0)
                : GetCachedColorBrush(255, 14, 14, 20);
            FsAcrylicVeil.Visibility = isOled ? Visibility.Collapsed : Visibility.Visible;
            // In OLED mode (where FsAcrylicVeil is collapsed), ensure FsBackdropImage uses the Gaussian-blurred
            // ambient canvas instead of a raw sharp cover so there is never an unblurred pixelated background!
            if (FsBackdropImage is not null)
            {
                if (_cachedAmbientBitmap is not null)
                    FsBackdropImage.Source = _cachedAmbientBitmap;
                FsBackdropImage.Opacity = isOled
                    ? (_personalization.DynamicAlbumAmbient ? 0.28 : 0.16)
                    : (_personalization.DynamicAlbumAmbient ? 0.44 : 0.30);
            }
        }

        SyncTitleBarTheme();
        ScheduleSystemBackdropSync();

        if (_appliedBackdropKey == matKey) return;
        _appliedBackdropKey = matKey;

        bool overArtistBanner = _artistHeroLoaded && ArtistHeroBackdropLayer is not null && ArtistHeroBackdropLayer.Visibility == Visibility.Visible;

        if (_isMiniPlayer && _miniPlayerLoaded && MiniGlassVeil is not null)
        {
            // Keep RootGrid opaque in Solid mode to avoid a raw DWM flash during Mini Player fade-in
            RootGrid.Background = mat == "solid"
                ? (isOled
                    ? GetCachedColorBrush(255, 0, 0, 0)
                    : (isLight ? GetCachedColorBrush(255, 243, 244, 248) : GetCachedColorBrush(255, 24, 24, 28)))
                : GetTransparentBrush();
            if (isOled)
            {
                MiniGlassVeil.Background = GetCachedColorBrush(255, 0, 0, 0);
                MiniGlassVeil.Opacity = mat == "solid" ? 1.0 : (mat == "acrylic" ? 0.72 : 0.82);
            }
            else if (mat == "solid")
            {
                MiniGlassVeil.Background = isLight
                    ? GetCachedColorBrush(255, 243, 244, 248)
                    : GetCachedColorBrush(255, 24, 24, 28);
                MiniGlassVeil.Opacity = 1.0;
            }
            else
            {
                MiniGlassVeil.Background = isLight
                    ? GetCachedColorBrush(215, 255, 255, 255)
                    : GetCachedColorBrush(96, 28, 28, 34);
                MiniGlassVeil.Opacity = isLight ? 0.56 : 0.42;
            }
            return;
        }

        if (isOled)
        {
            RootGrid.Background = mat switch
            {
                "solid" => GetCachedColorBrush(255, 0, 0, 0),
                "acrylic" => GetCachedColorBrush(168, 0, 0, 0),
                _ => GetCachedColorBrush(190, 0, 0, 0)
            };
            MainContentBorder.Background = mat switch
            {
                "solid" => GetCachedColorBrush(255, 8, 8, 10),
                "acrylic" => GetCachedColorBrush(148, 5, 5, 7),
                _ => GetCachedColorBrush(172, 6, 6, 8)
            };
            MainContentBorder.BorderBrush = GetCachedColorBrush(30, 255, 255, 255);
            if (_compactPlayerBarLoaded && CompactPlayerBar is not null)
            {
                CompactPlayerBar.Background = GetCachedColorBrush(255, 8, 8, 10);
                CompactPlayerBar.BorderBrush = GetCachedColorBrush(32, 255, 255, 255);
            }
            SyncBottomBarThemeAndCoverStyle();
            ApplyMainNavBarPillStyle(overArtistBanner: overArtistBanner);
            return;
        }

        ApplyMainNavBarPillStyle(overArtistBanner: overArtistBanner);

        RootGrid.Background = mat == "solid"
            ? (isLight
                ? GetCachedColorBrush(255, 243, 244, 248)
                : GetCachedColorBrush(255, 24, 24, 28))
            : GetTransparentBrush();

        MainContentBorder.Background = isLight
            ? (mat == "solid" ? GetCachedColorBrush(238, 255, 255, 255) : GetCachedColorBrush(156, 255, 255, 255))
            : GetCachedColorBrush(14, 255, 255, 255);
        MainContentBorder.BorderBrush = isLight
            ? GetCachedColorBrush(20, 0, 0, 0)
            : GetCachedColorBrush(20, 255, 255, 255);
        if (_compactPlayerBarLoaded && CompactPlayerBar is not null)
        {
            CompactPlayerBar.ClearValue(Border.BackgroundProperty);
            CompactPlayerBar.ClearValue(Border.BorderBrushProperty);
        }
        SyncBottomBarThemeAndCoverStyle();
    }

    private static WriteableBitmap CreateWriteableBitmapFromBgra(byte[] bgra, int width, int height)
    {
        var wb = new WriteableBitmap(width, height);
        using var stream = wb.PixelBuffer.AsStream();
        stream.Write(bgra, 0, bgra.Length);
        wb.Invalidate();
        return wb;
    }

    private void RebuildAmbientBitmapsFromCache()
    {
        if (_cachedCoverPixels is null || _cachedCoverW <= 0 || _cachedCoverH <= 0) return;

        bool circular = _personalization.CoverStyle == "vinyl";
        if (_cachedBloomBitmap is null || _cachedBloomCircular != circular)
        {
            var bloomBgra = AlbumGlowGenerator.BuildCoverBloomBgra(
                _cachedCoverPixels, _cachedCoverW, _cachedCoverH,
                outSize: AlbumGlowGenerator.DefaultBloomOutSize,
                artSize: AlbumGlowGenerator.DefaultBloomArtSize,
                blurRadius: AlbumGlowGenerator.DefaultBloomBlurRadius,
                circular: circular);
            _cachedBloomBitmap = CreateWriteableBitmapFromBgra(
                bloomBgra,
                AlbumGlowGenerator.DefaultBloomOutSize,
                AlbumGlowGenerator.DefaultBloomOutSize);
            _cachedBloomCircular = circular;
        }

        if (_cachedAmbientBitmap is null)
        {
            var ambientBgra = AlbumGlowGenerator.BuildAmbientCanvasBgra(
                _cachedCoverPixels, _cachedCoverW, _cachedCoverH,
                outSize: 96, blurRadius: 15);
            _cachedAmbientBitmap = CreateWriteableBitmapFromBgra(ambientBgra, 96, 96);
        }
    }

    private static void AnimateOpacityAndCollapse(UIElement target, int durationMs)
    {
        if (target.Visibility == Visibility.Collapsed)
        {
            target.Opacity = 0;
            return;
        }
        try
        {
            var anim = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
            {
                To = 0.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(durationMs)),
                EasingFunction = new Microsoft.UI.Xaml.Media.Animation.CubicEase
                {
                    EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut
                }
            };
            var sb = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(anim, target);
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(anim, "Opacity");
            sb.Children.Add(anim);
            sb.Completed += (_, _) =>
            {
                if (target.Opacity <= 0.02)
                    target.Visibility = Visibility.Collapsed;
            };
            sb.Begin();
        }
        catch
        {
            target.Opacity = 0;
            target.Visibility = Visibility.Collapsed;
        }
    }

    private void ClearAllGlowImageSources()
    {
        if (_ambientGlowLoaded && AmbientGlowImage is not null)
            AmbientGlowImage.Source = null;
        if (_ambientGlowLoaded && AmbientGlowBackdrop is not null)
            AmbientGlowBackdrop.Background = null;
        CoverGlowImage.Source = null;
        if (_fullScreenLoaded && FsCoverGlowImage is not null)
            FsCoverGlowImage.Source = null;
        if (_miniPlayerLoaded && MiniCoverGlowImage is not null)
            MiniCoverGlowImage.Source = null;
        if (_miniPlayerLoaded && MiniAmbientGlowImage is not null)
            MiniAmbientGlowImage.Source = null;
    }

    private void ApplyPersonalizationAmbientGlow()
    {
        bool isOled = IsOledTheme;
        bool isLight = !IsDarkTheme;

        if (_personalization.DynamicAlbumAmbient)
        {
            if (!_isMiniPlayer)
                EnsureAmbientGlowLoaded();
            if (_cachedCoverPixels is not null)
                RebuildAmbientBitmapsFromCache();

            // When in Mini Player, hide the full-window AmbientGlowBackdrop so it never blocks
            // live Desktop Acrylic blur behind MiniPlayerOverlay or double-renders underneath MiniAmbientGlowImage!
            if (_isMiniPlayer)
            {
                if (_ambientGlowLoaded && AmbientGlowBackdrop is not null)
                {
                    AmbientGlowBackdrop.Opacity = 0;
                    AmbientGlowBackdrop.Visibility = Visibility.Collapsed;
                }
                if (_miniPlayerLoaded && MiniAmbientGlowImage is not null)
                {
                    if (_cachedAmbientBitmap is not null)
                    {
                        MiniAmbientGlowImage.Source = _cachedAmbientBitmap;
                        MiniAmbientGlowImage.Visibility = Visibility.Visible;
                        AnimateOpacity(MiniAmbientGlowImage, isOled ? 0.34 : (isLight ? 0.22 : 0.38), 320);
                    }
                    else
                    {
                        AnimateOpacityAndCollapse(MiniAmbientGlowImage, 220);
                    }
                }
            }
            else
            {
                if (_miniPlayerLoaded && MiniAmbientGlowImage is not null)
                {
                    MiniAmbientGlowImage.Opacity = 0;
                    MiniAmbientGlowImage.Visibility = Visibility.Collapsed;
                    MiniAmbientGlowImage.Source = null;
                }

                if (_ambientGlowLoaded && AmbientGlowBackdrop is not null)
                {
                    AmbientGlowBackdrop.Visibility = Visibility.Visible;
                    if (_cachedAmbientBitmap is not null && AmbientGlowImage is not null)
                    {
                        // Clear any previous fallback LinearGradientBrush so stale tints never bleed behind the bitmap!
                        AmbientGlowBackdrop.Background = null;
                        AmbientGlowImage.Source = _cachedAmbientBitmap;
                        AmbientGlowImage.Opacity = isOled ? 0.34 : (isLight ? 0.24 : 0.44);
                    }
                    else if (_currentTrack is not null)
                    {
                        var c = _albumDominantColor;
                        AmbientGlowBackdrop.Background = new LinearGradientBrush
                        {
                            StartPoint = new Windows.Foundation.Point(0, 0),
                            EndPoint = new Windows.Foundation.Point(0.85, 1),
                            GradientStops =
                            {
                                new GradientStop { Color = Color.FromArgb(72, c.R, c.G, c.B), Offset = 0.0 },
                                new GradientStop { Color = Color.FromArgb(0, c.R, c.G, c.B), Offset = 1.0 }
                            }
                        };
                    }
                    else
                    {
                        AmbientGlowBackdrop.Background = null;
                    }

                    if (AmbientGlowScrim is not null)
                    {
                        AmbientGlowScrim.Background = new LinearGradientBrush
                        {
                            StartPoint = new Windows.Foundation.Point(0.0, 0.0),
                            EndPoint = new Windows.Foundation.Point(0.85, 1.0),
                            GradientStops = isLight
                                ? new GradientStopCollection
                                {
                                    new GradientStop { Color = Color.FromArgb(64, 245, 245, 248), Offset = 0.0 },
                                    new GradientStop { Color = Color.FromArgb(148, 245, 245, 248), Offset = 0.72 },
                                    new GradientStop { Color = Color.FromArgb(196, 245, 245, 248), Offset = 1.0 }
                                }
                                : isOled
                                    ? new GradientStopCollection
                                    {
                                        new GradientStop { Color = Color.FromArgb(100, 0, 0, 0), Offset = 0.0 },
                                        new GradientStop { Color = Color.FromArgb(172, 0, 0, 0), Offset = 0.65 },
                                        new GradientStop { Color = Color.FromArgb(215, 0, 0, 0), Offset = 1.0 }
                                    }
                                    : new GradientStopCollection
                                    {
                                        new GradientStop { Color = Color.FromArgb(62, 8, 8, 12), Offset = 0.0 },
                                        new GradientStop { Color = Color.FromArgb(145, 10, 10, 14), Offset = 0.64 },
                                        new GradientStop { Color = Color.FromArgb(196, 10, 10, 14), Offset = 1.0 }
                                    }
                        };
                    }
                    AnimateOpacity(AmbientGlowBackdrop, _currentTrack is not null ? 1.0 : 0.0, 380);
                }
            }
        }
        else
        {
            if (_ambientGlowLoaded && AmbientGlowBackdrop is not null)
                AnimateOpacityAndCollapse(AmbientGlowBackdrop, 260);
            if (_miniPlayerLoaded && MiniAmbientGlowImage is not null)
                AnimateOpacityAndCollapse(MiniAmbientGlowImage, 220);
        }

        if (_isFullScreen && _fullScreenLoaded && FsBackdropImage is not null)
        {
            if (_cachedAmbientBitmap is not null)
                FsBackdropImage.Source = _cachedAmbientBitmap;
            FsBackdropImage.Opacity = isOled
                ? (_personalization.DynamicAlbumAmbient ? 0.28 : 0.16)
                : (_personalization.DynamicAlbumAmbient ? 0.44 : 0.30);
        }

        if (_personalization.AmbientCoverGlow && _currentTrack is not null)
        {
            if (_cachedCoverPixels is not null)
            {
                RebuildAmbientBitmapsFromCache();
                CoverGlowImage.Source = _cachedBloomBitmap;
                if (_isFullScreen && _fullScreenLoaded && FsCoverGlowImage is not null)
                    FsCoverGlowImage.Source = _cachedBloomBitmap;
                if (_isMiniPlayer && _miniPlayerLoaded && MiniCoverGlowImage is not null)
                    MiniCoverGlowImage.Source = _cachedBloomBitmap;
            }
            if (CoverGlowImage.Source is not null)
            {
                CoverGlowImage.Visibility = Visibility.Visible;
                double glowOp = isLight ? 0.72 : 0.92;
                AnimateOpacity(CoverGlowImage, glowOp, 360);
            }
            if (_isFullScreen && _fullScreenLoaded && FsCoverGlowImage is not null && FsCoverGlowImage.Source is not null)
            {
                FsCoverGlowImage.Visibility = Visibility.Visible;
                AnimateOpacity(FsCoverGlowImage, 0.92, 360);
            }
            if (_isMiniPlayer && _miniPlayerLoaded && MiniCoverGlowImage is not null && MiniCoverGlowImage.Source is not null)
            {
                MiniCoverGlowImage.Visibility = Visibility.Visible;
                AnimateOpacity(MiniCoverGlowImage, isLight ? 0.65 : 0.85, 320);
            }
        }
        else
        {
            AnimateOpacityAndCollapse(CoverGlowImage, 240);
            if (_fullScreenLoaded && FsCoverGlowImage is not null)
                AnimateOpacityAndCollapse(FsCoverGlowImage, 240);
            if (_miniPlayerLoaded && MiniCoverGlowImage is not null)
                AnimateOpacityAndCollapse(MiniCoverGlowImage, 220);
        }

        // Release pixel arrays & WriteableBitmaps when both Dynamic Ambient and Cover Glow are disabled
        // (and not live-previewing), preventing unused GPU/WIC surfaces from sitting in RAM!
        if (!_personalization.DynamicAlbumAmbient && !_personalization.AmbientCoverGlow && !_personalizationPreviewActive)
        {
            _cachedCoverPixels = null;
            _cachedCoverW = 0;
            _cachedCoverH = 0;
            _cachedBloomBitmap = null;
            if (!_isFullScreen)
                _cachedAmbientBitmap = null;
            ClearAllGlowImageSources();
        }
    }

    private static Color MixColor(Color a, Color b, double t) => Color.FromArgb(
        255,
        (byte)Math.Clamp((int)Math.Round(a.R + (b.R - a.R) * t), 0, 255),
        (byte)Math.Clamp((int)Math.Round(a.G + (b.G - a.G) * t), 0, 255),
        (byte)Math.Clamp((int)Math.Round(a.B + (b.B - a.B) * t), 0, 255));

    private void ApplyPersonalizationAccent()
    {
        bool isLight = !IsDarkTheme;
        var resolvedRgb = AccentPalettes.ResolveAccentRgbForTheme(_personalization, isLight);
        bool useCustom = resolvedRgb.HasValue;

        // Remove any previous window-scoped custom accent dictionary (Application.Current.Resources is NEVER polluted!)
        if (_customAccentDict is not null)
        {
            RootGrid.Resources.MergedDictionaries.Remove(_customAccentDict);
            _customAccentDict = null;
        }

        if (!useCustom)
        {
            _activeAccentBrush = null;
            _activeAccentTextBrush = null;

            // On clean startup with System accent, leave all native WinUI 3 controls untouched!
            if (!_hasAppliedCustomAccent) return;
            _hasAppliedCustomAccent = false;

            PlayerModeBar.SetIndicatorBrush(null);
            MainNavBar.SetIndicatorBrush(null);
            if (_searchFilterBarLoaded && SearchFilterBar is not null) SearchFilterBar.SetIndicatorBrush(null);
            if (_librarySubBarLoaded && LibrarySubBar is not null) LibrarySubBar.SetIndicatorBrush(null);

            RestoreSliderAccent(SeekSlider);
            RestoreSliderAccent(VolumeSlider);
            if (_miniPlayerLoaded) RestoreSliderAccent(MiniSeekSlider);
            if (_fullScreenLoaded)
            {
                RestoreSliderAccent(FsSeekSlider);
                RestoreSliderAccent(FsVolumeSlider);
            }

            RestoreAccentButton(PlayPauseButton, PlayPauseIcon, PlayLoadingRing);
            if (_compactPlayerBarLoaded && CompactPlayPauseButton is not null)
                RestoreAccentButton(CompactPlayPauseButton, CompactPlayPauseIcon, CompactLoadingRing);
            if (_libraryActionsLoaded && LibraryNewPlaylistButton is not null)
            {
                RestoreAccentButton(LibraryNewPlaylistButton, LibraryNewPlaylistIcon, null);
                LibraryNewPlaylistLabel.ClearValue(TextBlock.ForegroundProperty);
            }
            if (_miniPlayerLoaded) RestoreAccentButton(MiniPlayPauseButton, MiniPlayPauseIcon, MiniPlayLoadingRing);
            if (_fullScreenLoaded) RestoreAccentButton(FsPlayPauseButton, FsPlayPauseIcon, FsPlayLoadingRing);

            if (_miniPlayerLoaded)
            {
                RestoreToggleButtonAccent(MiniTabPlayerBtn);
                RestoreToggleButtonAccent(MiniTabLyricsBtn);
                RestoreToggleButtonAccent(MiniTabQueueBtn);
            }
            if (_fullScreenLoaded)
            {
                RestoreToggleButtonAccent(FsLyricsToggleButton);
                RestoreToggleButtonAccent(FsQueueToggleButton);
                RestoreToggleButtonAccent(FsShuffleButton);
                RestoreToggleButtonAccent(FsRepeatButton);
            }
            RestoreToggleButtonAccent(ShuffleButton);
            RestoreToggleButtonAccent(RepeatButton);

            if (_compactPlayerBarLoaded && CompactProgressBar is not null)
                CompactProgressBar.ClearValue(Control.ForegroundProperty);
            SplitterLine.ClearValue(Microsoft.UI.Xaml.Shapes.Shape.FillProperty);

            RefreshAllLiveToggleSwitches(null, null, null, null);
            ScheduleDeferredAccentControlRefresh();
            RefreshLyricAccentBars(GetActiveAccentBrush());
            UpdateLikeButtonState();
            UpdateSleepTimerUi();
            UpdateRenderedTrackRowsNowPlaying();
            UpdateQueueActiveHighlight();
            if (_isMiniPlayer) RenderMiniQueue();
            if (_isFullScreen && _fsSideMode == "queue") RenderFullScreenQueue();
            return;
        }

        _hasAppliedCustomAccent = true;

        var (rr, gg, bb) = resolvedRgb!.Value;
        var baseColor = Color.FromArgb(255, rr, gg, bb);
        var hoverColor = isLight ? MixColor(baseColor, Colors.Black, 0.08) : MixColor(baseColor, Colors.White, 0.14);
        var pressedColor = MixColor(baseColor, Colors.Black, 0.16);
        var textTintColor = isLight ? MixColor(baseColor, Colors.Black, 0.24) : MixColor(baseColor, Colors.White, 0.22);

        double luma = (0.2126 * baseColor.R + 0.7152 * baseColor.G + 0.0722 * baseColor.B) / 255.0;
        var contrastFgColor = luma > 0.58 ? Color.FromArgb(255, 16, 16, 20) : Colors.White;

        var baseBrush = new SolidColorBrush(baseColor);
        var hoverBrush = new SolidColorBrush(hoverColor);
        var pressedBrush = new SolidColorBrush(pressedColor);
        var textBrush = new SolidColorBrush(textTintColor);
        var fgBrush = new SolidColorBrush(contrastFgColor);

        // Compute dark-surface accent tokens specifically for always-Dark FullScreenOverlay
        var fsRgb = AccentPalettes.ResolveAccentRgbForTheme(_personalization, isLight: false) ?? (rr, gg, bb);
        var fsBaseColor = Color.FromArgb(255, fsRgb.R, fsRgb.G, fsRgb.B);
        double fsLuma = (0.2126 * fsBaseColor.R + 0.7152 * fsBaseColor.G + 0.0722 * fsBaseColor.B) / 255.0;
        var fsBaseBrush = new SolidColorBrush(fsBaseColor);
        var fsHoverBrush = new SolidColorBrush(MixColor(fsBaseColor, Colors.White, 0.14));
        var fsPressedBrush = new SolidColorBrush(MixColor(fsBaseColor, Colors.Black, 0.16));
        var fsFgBrush = new SolidColorBrush(fsLuma > 0.58 ? Color.FromArgb(255, 16, 16, 20) : Colors.White);

        _activeAccentBrush = baseBrush;
        _activeAccentTextBrush = textBrush;

        // Attach a clean, removable ResourceDictionary strictly to RootGrid so Application.Current.Resources stays pure!
        var dict = new ResourceDictionary
        {
            ["AccentFillColorDefaultBrush"] = baseBrush,
            ["AccentFillColorSecondaryBrush"] = hoverBrush,
            ["AccentFillColorTertiaryBrush"] = pressedBrush,
            ["AccentTextFillColorPrimaryBrush"] = textBrush,
            ["AccentTextFillColorSecondaryBrush"] = textBrush,
            ["AccentTextFillColorTertiaryBrush"] = baseBrush,
            ["TextOnAccentFillColorPrimaryBrush"] = fgBrush,
            ["SliderTrackValueFill"] = baseBrush,
            ["SliderTrackValueFillPointerOver"] = hoverBrush,
            ["SliderTrackValueFillPressed"] = pressedBrush,
            ["SliderThumbBackground"] = baseBrush,
            ["SliderThumbBackgroundPointerOver"] = hoverBrush,
            ["SliderThumbBackgroundPressed"] = pressedBrush,
            ["ToggleSwitchFillOn"] = baseBrush,
            ["ToggleSwitchFillOnPointerOver"] = hoverBrush,
            ["ToggleSwitchFillOnPressed"] = pressedBrush,
            ["ToggleSwitchKnobFillOn"] = fgBrush,
            ["ToggleSwitchKnobFillOnPointerOver"] = fgBrush,
            ["ToggleSwitchKnobFillOnPressed"] = fgBrush,
            ["ToggleButtonBackgroundChecked"] = baseBrush,
            ["ToggleButtonBackgroundCheckedPointerOver"] = hoverBrush,
            ["ToggleButtonBackgroundCheckedPressed"] = pressedBrush,
            ["ToggleButtonForegroundChecked"] = fgBrush,
            ["ToggleButtonForegroundCheckedPointerOver"] = fgBrush,
            ["ToggleButtonForegroundCheckedPressed"] = fgBrush,
            ["AccentButtonBackground"] = baseBrush,
            ["AccentButtonBackgroundPointerOver"] = hoverBrush,
            ["AccentButtonBackgroundPressed"] = pressedBrush,
            ["AccentButtonForeground"] = fgBrush,
            ["AccentButtonForegroundPointerOver"] = fgBrush,
            ["AccentButtonForegroundPressed"] = fgBrush,
            ["HyperlinkButtonForeground"] = textBrush,
            ["HyperlinkButtonForegroundPointerOver"] = baseBrush,
            ["HyperlinkButtonForegroundPressed"] = pressedBrush,
            ["ProgressBarForegroundThemeBrush"] = baseBrush,
            ["TextControlBorderBrushFocused"] = baseBrush,
            ["SystemControlHighlightAccentBrush"] = baseBrush
        };
        _customAccentDict = dict;
        RootGrid.Resources.MergedDictionaries.Add(dict);

        // Immediately paint every live TabBar, Slider, PlayButton, ToggleButton, ToggleSwitch & Lyrics bar
        PlayerModeBar.SetIndicatorBrush(baseBrush);
        MainNavBar.SetIndicatorBrush(baseBrush);
        if (_searchFilterBarLoaded && SearchFilterBar is not null) SearchFilterBar.SetIndicatorBrush(baseBrush);
        if (_librarySubBarLoaded && LibrarySubBar is not null) LibrarySubBar.SetIndicatorBrush(baseBrush);

        ApplySliderAccent(SeekSlider, baseBrush, hoverBrush, pressedBrush);
        ApplySliderAccent(VolumeSlider, baseBrush, hoverBrush, pressedBrush);
        if (_miniPlayerLoaded) ApplySliderAccent(MiniSeekSlider, baseBrush, hoverBrush, pressedBrush);
        if (_fullScreenLoaded)
        {
            ApplySliderAccent(FsSeekSlider, fsBaseBrush, fsHoverBrush, fsPressedBrush);
            ApplySliderAccent(FsVolumeSlider, fsBaseBrush, fsHoverBrush, fsPressedBrush);
        }

        ApplyAccentButton(PlayPauseButton, PlayPauseIcon, PlayLoadingRing, baseBrush, hoverBrush, pressedBrush, fgBrush);
        if (_compactPlayerBarLoaded && CompactPlayPauseButton is not null)
            ApplyAccentButton(CompactPlayPauseButton, CompactPlayPauseIcon, CompactLoadingRing, baseBrush, hoverBrush, pressedBrush, fgBrush);
        if (_libraryActionsLoaded && LibraryNewPlaylistButton is not null)
        {
            ApplyAccentButton(LibraryNewPlaylistButton, LibraryNewPlaylistIcon, null, baseBrush, hoverBrush, pressedBrush, fgBrush);
            LibraryNewPlaylistLabel.Foreground = fgBrush;
        }
        if (_miniPlayerLoaded) ApplyAccentButton(MiniPlayPauseButton, MiniPlayPauseIcon, MiniPlayLoadingRing, baseBrush, hoverBrush, pressedBrush, fgBrush);
        if (_fullScreenLoaded) ApplyAccentButton(FsPlayPauseButton, FsPlayPauseIcon, FsPlayLoadingRing, fsBaseBrush, fsHoverBrush, fsPressedBrush, fsFgBrush);

        if (_miniPlayerLoaded)
        {
            ApplyToggleButtonAccent(MiniTabPlayerBtn, baseBrush, hoverBrush, pressedBrush, fgBrush);
            ApplyToggleButtonAccent(MiniTabLyricsBtn, baseBrush, hoverBrush, pressedBrush, fgBrush);
            ApplyToggleButtonAccent(MiniTabQueueBtn, baseBrush, hoverBrush, pressedBrush, fgBrush);
        }
        if (_fullScreenLoaded)
        {
            ApplyToggleButtonAccent(FsLyricsToggleButton, fsBaseBrush, fsHoverBrush, fsPressedBrush, fsFgBrush);
            ApplyToggleButtonAccent(FsQueueToggleButton, fsBaseBrush, fsHoverBrush, fsPressedBrush, fsFgBrush);
            ApplyToggleButtonAccent(FsShuffleButton, fsBaseBrush, fsHoverBrush, fsPressedBrush, fsFgBrush);
            ApplyToggleButtonAccent(FsRepeatButton, fsBaseBrush, fsHoverBrush, fsPressedBrush, fsFgBrush);
        }
        ApplyToggleButtonAccent(ShuffleButton, baseBrush, hoverBrush, pressedBrush, fgBrush);
        ApplyToggleButtonAccent(RepeatButton, baseBrush, hoverBrush, pressedBrush, fgBrush);

        if (_compactPlayerBarLoaded && CompactProgressBar is not null)
            CompactProgressBar.Foreground = baseBrush;
        SplitterLine.Fill = baseBrush;
        RefreshAllLiveToggleSwitches(baseBrush, hoverBrush, pressedBrush, fgBrush);
        ScheduleDeferredAccentControlRefresh();
        RefreshLyricAccentBars(baseBrush);
        UpdateLikeButtonState();
        UpdateSleepTimerUi();
        UpdateRenderedTrackRowsNowPlaying();
        UpdateQueueActiveHighlight();
        if (_isMiniPlayer) RenderMiniQueue();
        if (_isFullScreen && _fsSideMode == "queue") RenderFullScreenQueue();
    }

    private void ScheduleDeferredAccentControlRefresh()
    {
        if (_accentRefreshPending || _isWindowClosed) return;
        _accentRefreshPending = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _accentRefreshPending = false;
            if (_isWindowClosed) return;
            try
            {
                // Safely re-evaluate lightweight styling resources on loaded leaf controls
                // strictly outside any Click/Toggled/ActualThemeChanged stack!
                var targetList = new List<FrameworkElement>(28)
                {
                    SeekSlider, VolumeSlider, ShuffleButton, RepeatButton,
                    PlayPauseButton
                };
                if (_compactPlayerBarLoaded && CompactPlayPauseButton is not null)
                    targetList.Add(CompactPlayPauseButton);
                if (_libraryActionsLoaded && LibraryNewPlaylistButton is not null)
                    targetList.Add(LibraryNewPlaylistButton);
                if (_miniPlayerLoaded)
                {
                    targetList.Add(MiniSeekSlider);
                    targetList.Add(MiniPlayPauseButton);
                    targetList.Add(MiniTabPlayerBtn);
                    targetList.Add(MiniTabLyricsBtn);
                    targetList.Add(MiniTabQueueBtn);
                }
                if (_fullScreenLoaded)
                {
                    targetList.Add(FsSeekSlider);
                    targetList.Add(FsVolumeSlider);
                    targetList.Add(FsPlayPauseButton);
                    targetList.Add(FsLyricsToggleButton);
                    targetList.Add(FsQueueToggleButton);
                    targetList.Add(FsShuffleButton);
                    targetList.Add(FsRepeatButton);
                }

                // Also include loaded ToggleSwitch / ToggleButton controls on active page (e.g. Settings)
                // so live accent changes repaint them immediately without a full page rebuild!
                void CollectInteractiveControls(DependencyObject node)
                {
                    int count = VisualTreeHelper.GetChildrenCount(node);
                    for (int i = 0; i < count; i++)
                    {
                        var child = VisualTreeHelper.GetChild(node, i);
                        if (child is ToggleSwitch or ToggleButton)
                            targetList.Add((FrameworkElement)child);
                        else
                            CollectInteractiveControls(child);
                    }
                }
                try { CollectInteractiveControls(MainContentStack); } catch { }

                bool prevGuard = _isUpdatingTheme;
                _isUpdatingTheme = true;
                try
                {
                    foreach (var el in targetList)
                    {
                        if (el is null || !el.IsLoaded || el.XamlRoot is null) continue;
                        var orig = el.RequestedTheme;
                        var cur = el.ActualTheme;
                        el.RequestedTheme = cur == ElementTheme.Light ? ElementTheme.Dark : ElementTheme.Light;
                        el.RequestedTheme = orig;
                    }
                }
                finally
                {
                    _isUpdatingTheme = prevGuard;
                }
            }
            catch (Exception ex)
            {
                AudioQualityHelper.LogDiagnostic($"Deferred accent control refresh error: {ex.Message}");
            }
        });
    }

    private static void ApplyToggleButtonAccent(ToggleButton tb, Brush baseBrush, Brush hoverBrush, Brush pressedBrush, Brush fgBrush)
    {
        tb.Resources["ToggleButtonBackgroundChecked"] = baseBrush;
        tb.Resources["ToggleButtonBackgroundCheckedPointerOver"] = hoverBrush;
        tb.Resources["ToggleButtonBackgroundCheckedPressed"] = pressedBrush;
        tb.Resources["ToggleButtonForegroundChecked"] = fgBrush;
        tb.Resources["ToggleButtonForegroundCheckedPointerOver"] = fgBrush;
        tb.Resources["ToggleButtonForegroundCheckedPressed"] = fgBrush;
    }

    private static void RestoreToggleButtonAccent(ToggleButton tb)
    {
        tb.Resources.Remove("ToggleButtonBackgroundChecked");
        tb.Resources.Remove("ToggleButtonBackgroundCheckedPointerOver");
        tb.Resources.Remove("ToggleButtonBackgroundCheckedPressed");
        tb.Resources.Remove("ToggleButtonForegroundChecked");
        tb.Resources.Remove("ToggleButtonForegroundCheckedPointerOver");
        tb.Resources.Remove("ToggleButtonForegroundCheckedPressed");
    }

    private static void ApplySliderAccent(Slider slider, Brush baseBrush, Brush hoverBrush, Brush pressedBrush)
    {
        // Use WinUI 3 lightweight styling keys ONLY (never mutate or ClearValue internal ControlTemplate parts!)
        slider.Resources["SliderTrackValueFill"] = baseBrush;
        slider.Resources["SliderTrackValueFillPointerOver"] = hoverBrush;
        slider.Resources["SliderTrackValueFillPressed"] = pressedBrush;
        slider.Resources["SliderThumbBackground"] = baseBrush;
        slider.Resources["SliderThumbBackgroundPointerOver"] = hoverBrush;
        slider.Resources["SliderThumbBackgroundPressed"] = pressedBrush;
        slider.Foreground = baseBrush;
    }

    private static void RestoreSliderAccent(Slider slider)
    {
        slider.Resources.Remove("SliderTrackValueFill");
        slider.Resources.Remove("SliderTrackValueFillPointerOver");
        slider.Resources.Remove("SliderTrackValueFillPressed");
        slider.Resources.Remove("SliderThumbBackground");
        slider.Resources.Remove("SliderThumbBackgroundPointerOver");
        slider.Resources.Remove("SliderThumbBackgroundPressed");
        slider.ClearValue(Control.ForegroundProperty);
    }

    private static void ApplyAccentButton(Button btn, FontIcon icon, ProgressRing? ring, Brush baseBrush, Brush hoverBrush, Brush pressedBrush, Brush fgBrush)
    {
        btn.Resources["AccentButtonBackground"] = baseBrush;
        btn.Resources["AccentButtonBackgroundPointerOver"] = hoverBrush;
        btn.Resources["AccentButtonBackgroundPressed"] = pressedBrush;
        btn.Resources["AccentButtonForeground"] = fgBrush;
        btn.Resources["AccentButtonForegroundPointerOver"] = fgBrush;
        btn.Resources["AccentButtonForegroundPressed"] = fgBrush;
        btn.Background = baseBrush;
        btn.Foreground = fgBrush;
        icon.Foreground = fgBrush;
        if (ring is not null) ring.Foreground = fgBrush;
    }

    private static void RestoreAccentButton(Button btn, FontIcon icon, ProgressRing? ring)
    {
        btn.Resources.Remove("AccentButtonBackground");
        btn.Resources.Remove("AccentButtonBackgroundPointerOver");
        btn.Resources.Remove("AccentButtonBackgroundPressed");
        btn.Resources.Remove("AccentButtonForeground");
        btn.Resources.Remove("AccentButtonForegroundPointerOver");
        btn.Resources.Remove("AccentButtonForegroundPressed");
        btn.ClearValue(Control.BackgroundProperty);
        btn.ClearValue(Control.ForegroundProperty);
        icon.ClearValue(IconElement.ForegroundProperty);
        if (ring is not null) ring.Foreground = new SolidColorBrush(Colors.White);
    }

    private void RefreshAllLiveToggleSwitches(Brush? baseBrush, Brush? hoverBrush, Brush? pressedBrush, Brush? fgBrush)
    {
        void Walk(DependencyObject node)
        {
            int count = VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(node, i);
                if (child is ToggleSwitch ts)
                {
                    if (baseBrush is not null && hoverBrush is not null && pressedBrush is not null && fgBrush is not null)
                    {
                        ts.Resources["ToggleSwitchFillOn"] = baseBrush;
                        ts.Resources["ToggleSwitchFillOnPointerOver"] = hoverBrush;
                        ts.Resources["ToggleSwitchFillOnPressed"] = pressedBrush;
                        ts.Resources["ToggleSwitchKnobFillOn"] = fgBrush;
                        ts.Resources["ToggleSwitchKnobFillOnPointerOver"] = fgBrush;
                        ts.Resources["ToggleSwitchKnobFillOnPressed"] = fgBrush;
                    }
                    else
                    {
                        ts.Resources.Remove("ToggleSwitchFillOn");
                        ts.Resources.Remove("ToggleSwitchFillOnPointerOver");
                        ts.Resources.Remove("ToggleSwitchFillOnPressed");
                        ts.Resources.Remove("ToggleSwitchKnobFillOn");
                        ts.Resources.Remove("ToggleSwitchKnobFillOnPointerOver");
                        ts.Resources.Remove("ToggleSwitchKnobFillOnPressed");
                    }
                }
                else if (child is ToggleButton tb)
                {
                    if (baseBrush is not null && hoverBrush is not null && pressedBrush is not null && fgBrush is not null)
                        ApplyToggleButtonAccent(tb, baseBrush, hoverBrush, pressedBrush, fgBrush);
                    else
                        RestoreToggleButtonAccent(tb);
                }
                else
                {
                    Walk(child);
                }
            }
        }
        try { Walk(MainContentStack); } catch { }
    }

    private void RefreshLyricAccentBars(Brush? brush)
    {
        if (brush is null) return;
        var fsBrush = GetFsAccentBrush();
        foreach (var row in _lyricControls) row.AccentBar.Background = brush;
        foreach (var row in _fsLyricControls) row.AccentBar.Background = fsBrush;
        foreach (var row in _miniLyricControls) row.AccentBar.Background = brush;
    }

    private void ApplyCoverStyleVisuals()
    {
        bool isVinyl = _personalization.CoverStyle == "vinyl";
        bool hasTrack = _currentTrack is not null;

        // 1. Main Sidebar Cover
        double size = CoverBorder.Width > 10 ? CoverBorder.Width : 280.0;
        CoverBorder.CornerRadius = isVinyl ? new CornerRadius(size / 2.0) : new CornerRadius(10);
        CoverVinylCenterRing.Visibility = (isVinyl && hasTrack) ? Visibility.Visible : Visibility.Collapsed;
        SyncBottomBarThemeAndCoverStyle();

        // 2. Fullscreen Cover (if realized)
        if (_fullScreenLoaded && FsCoverBorder is not null)
        {
            double fsSize = FsCoverBorder.Width > 10 ? FsCoverBorder.Width : 480.0;
            FsCoverBorder.CornerRadius = isVinyl ? new CornerRadius(fsSize / 2.0) : new CornerRadius(16);
            FsCoverVinylCenterRing.Visibility = (isVinyl && hasTrack) ? Visibility.Visible : Visibility.Collapsed;
        }

        // 3. Mini Player Covers (vertical & compact horizontal, if realized)
        if (_miniPlayerLoaded && MiniCoverBorder is not null)
        {
            double miniSize = MiniCoverBorder.Width > 10 ? MiniCoverBorder.Width : 148.0;
            MiniCoverBorder.CornerRadius = isVinyl ? new CornerRadius(miniSize / 2.0) : new CornerRadius(12);
            MiniCoverVinylCenterRing.Visibility = (isVinyl && hasTrack) ? Visibility.Visible : Visibility.Collapsed;
            MiniCompactCoverBorder.CornerRadius = isVinyl ? new CornerRadius(32) : new CornerRadius(10);
        }

        // If glow is active and cover shape switched between rounded and vinyl, regenerate bloom shape for all 3 covers!
        if (_personalization.AmbientCoverGlow && _cachedCoverPixels is not null && _cachedBloomCircular != isVinyl)
        {
            _cachedBloomBitmap = null;
            RebuildAmbientBitmapsFromCache();
            CoverGlowImage.Source = _cachedBloomBitmap;
            if (_isFullScreen && _fullScreenLoaded && FsCoverGlowImage is not null)
                FsCoverGlowImage.Source = _cachedBloomBitmap;
            if (_isMiniPlayer && _miniPlayerLoaded && MiniCoverGlowImage is not null)
                MiniCoverGlowImage.Source = _cachedBloomBitmap;
        }
    }

    private double GetPersonalizedLyricFontSize(string view = "sidebar") => (view, _personalization.LyricsSize) switch
    {
        ("fullscreen", "compact") => 24.0,
        ("fullscreen", "large") => 38.0,
        ("fullscreen", _) => 30.0,
        ("mini", "compact") => 15.0,
        ("mini", "large") => 22.0,
        ("mini", _) => 18.0,
        (_, "compact") => 20.0,
        (_, "large") => 32.0,
        _ => 25.0
    };

    private double GetPersonalizedLyricLineHeight(string view = "sidebar") => (view, _personalization.LyricsSize) switch
    {
        ("fullscreen", "compact") => 32.0,
        ("fullscreen", "large") => 48.0,
        ("fullscreen", _) => 40.0,
        ("mini", "compact") => 21.0,
        ("mini", "large") => 30.0,
        ("mini", _) => 25.0,
        (_, "compact") => 27.0,
        (_, "large") => 40.0,
        _ => 33.0
    };

    private TextAlignment GetPersonalizedLyricTextAlignment() =>
        _personalization.LyricsAlignment == "center" ? TextAlignment.Center : TextAlignment.Left;

    private Windows.Foundation.Point GetPersonalizedLyricOrigin() =>
        _personalization.LyricsAlignment == "center"
            ? new Windows.Foundation.Point(0.5, 0.5)
            : new Windows.Foundation.Point(0.0, 0.5);

    private void WireLyricHoverPeek(LyricRowVisual row)
    {
        row.Button.PointerEntered += (_, _) =>
        {
            row.IsPointerOver = true;
            if (row.TargetOpacity < 0.90)
                row.Text.Opacity = 0.94;
        };
        row.Button.PointerExited += (_, _) =>
        {
            row.IsPointerOver = false;
            row.Text.Opacity = row.TargetOpacity;
        };
    }

    private void ApplyLyricRowPersonalization(LyricRowVisual row, string view)
    {
        var align = GetPersonalizedLyricTextAlignment();
        bool centered = align == TextAlignment.Center;
        double barW = view == "mini" ? 3.0 : 4.0;
        double colGap = view == "fullscreen" ? 14.0 : (view == "mini" ? 10.0 : 12.0);

        row.RowGrid.ColumnDefinitions[0].Width = centered ? new GridLength(0) : new GridLength(barW);
        row.RowGrid.ColumnSpacing = centered ? 0 : colGap;
        row.AccentBar.Visibility = centered ? Visibility.Collapsed : Visibility.Visible;
        row.AccentBar.Background = view == "fullscreen" ? GetFsAccentBrush() : GetActiveAccentBrush();

        row.Text.FontSize = GetPersonalizedLyricFontSize(view);
        row.Text.LineHeight = GetPersonalizedLyricLineHeight(view);
        row.Text.Foreground = view == "fullscreen" ? FsPrimaryBrush : GetThemeBrush(ThemeBrushKind.TextPrimary);
        row.Text.TextAlignment = align;
        row.Text.HorizontalAlignment = centered ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        row.Text.RenderTransformOrigin = GetPersonalizedLyricOrigin();

        row.Button.Padding = view switch
        {
            "fullscreen" => centered ? new Thickness(16, 8, 16, 8) : new Thickness(12, 8, 22, 8),
            "mini" => centered ? new Thickness(10, 5, 10, 5) : new Thickness(8, 5, 12, 5),
            _ => centered ? new Thickness(12, 8, 12, 8) : new Thickness(8, 8, 14, 8)
        };
    }

    private void ApplyPlainLyricsPersonalization(Panel panel, string view)
    {
        var align = GetPersonalizedLyricTextAlignment();
        double fs = Math.Max(14.0, GetPersonalizedLyricFontSize(view) - 4.0);
        double lh = Math.Max(20.0, GetPersonalizedLyricLineHeight(view) - 4.0);
        var fg = view == "fullscreen" ? FsSecondaryBrush : GetThemeBrush(ThemeBrushKind.TextSecondary);
        foreach (var child in panel.Children)
        {
            if (child is TextBlock tb)
            {
                tb.FontSize = fs;
                tb.LineHeight = lh;
                tb.Foreground = fg;
                tb.TextAlignment = align;
                tb.HorizontalAlignment = align == TextAlignment.Center ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
            }
        }
    }

    private void ApplyLyricsPersonalizationLive()
    {
        bool centered = _personalization.LyricsAlignment == "center";
        if (_lyricsStageLoaded && LyricsLinesPanel is not null)
            LyricsLinesPanel.Padding = centered ? new Thickness(15, 40, 15, 220) : new Thickness(4, 40, 26, 220);
        if (_fullScreenLoaded && FsLyricsLinesPanel is not null)
            FsLyricsLinesPanel.Padding = centered ? new Thickness(22, 80, 22, 280) : new Thickness(8, 80, 36, 280);
        if (_miniPlayerLoaded && MiniLyricsLinesPanel is not null)
            MiniLyricsLinesPanel.Padding = centered ? new Thickness(8, 20, 8, 100) : new Thickness(2, 20, 12, 100);

        foreach (var row in _lyricControls)
            ApplyLyricRowPersonalization(row, "sidebar");

        foreach (var row in _fsLyricControls)
            ApplyLyricRowPersonalization(row, "fullscreen");

        foreach (var row in _miniLyricControls)
            ApplyLyricRowPersonalization(row, "mini");

        if (_syncedLines.Count > 0)
        {
            UpdateActiveLyricLine(GetCurrentLyricPositionSecs(), forceScroll: true);
        }
        else
        {
            if (_lyricsStageLoaded && LyricsLinesPanel is not null)
                ApplyPlainLyricsPersonalization(LyricsLinesPanel, "sidebar");
            if (_fullScreenLoaded && FsLyricsLinesPanel is not null)
                ApplyPlainLyricsPersonalization(FsLyricsLinesPanel, "fullscreen");
            if (_miniPlayerLoaded && MiniLyricsLinesPanel is not null)
                ApplyPlainLyricsPersonalization(MiniLyricsLinesPanel, "mini");
        }
    }

    private void UpdateAmbientColorFromCoverUrl(string? coverUrl, bool forceExtract = false)
    {
        if (string.IsNullOrWhiteSpace(coverUrl))
        {
            _ambientExtractGen++;
            _lastAmbientCoverUrl = null;
            _cachedCoverPixels = null;
            _cachedBloomBitmap = null;
            _cachedAmbientBitmap = null;
            _albumDominantColor = Color.FromArgb(255, 220, 76, 98);
            ClearAllGlowImageSources();
            ApplyPersonalizationAmbientGlow();
            return;
        }

        if (!forceExtract && string.Equals(coverUrl, _lastAmbientCoverUrl, StringComparison.Ordinal))
            return;

        _lastAmbientCoverUrl = coverUrl;
        _cachedCoverPixels = null;
        _cachedBloomBitmap = null;
        _cachedAmbientBitmap = null;

        // Only download/decode cover pixels when Dynamic Ambient or Album Glow is enabled (or previewed!)
        if (!forceExtract && !_personalization.DynamicAlbumAmbient && !_personalization.AmbientCoverGlow)
            return;

        long gen = ++_ambientExtractGen;
        _ = Task.Run(async () =>
        {
            try
            {
                var bytes = await _ambientHttpClient.GetByteArrayAsync(coverUrl);
                if (gen != _ambientExtractGen || bytes.Length < 64) return;

                using var ras = new InMemoryRandomAccessStream();
                await ras.WriteAsync(bytes.AsBuffer());
                ras.Seek(0);

                var decoder = await BitmapDecoder.CreateAsync(ras);
                uint targetW = Math.Min(decoder.PixelWidth, 48u);
                uint targetH = Math.Min(decoder.PixelHeight, 48u);
                var transform = new BitmapTransform
                {
                    ScaledWidth = Math.Max(1u, targetW),
                    ScaledHeight = Math.Max(1u, targetH),
                    InterpolationMode = BitmapInterpolationMode.Linear
                };
                var pixelProvider = await decoder.GetPixelDataAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied,
                    transform,
                    ExifOrientationMode.IgnoreExifOrientation,
                    ColorManagementMode.DoNotColorManage);

                var pixels = pixelProvider.DetachPixelData();
                int w = (int)transform.ScaledWidth;
                int h = (int)transform.ScaledHeight;
                var (r, g, b) = AlbumColorExtractor.ExtractDominantColor(pixels, w, h);

                bool circular = _personalization.CoverStyle == "vinyl";
                var bloomBgra = AlbumGlowGenerator.BuildCoverBloomBgra(
                    pixels, w, h,
                    AlbumGlowGenerator.DefaultBloomOutSize,
                    AlbumGlowGenerator.DefaultBloomArtSize,
                    AlbumGlowGenerator.DefaultBloomBlurRadius,
                    circular);
                var ambientBgra = AlbumGlowGenerator.BuildAmbientCanvasBgra(pixels, w, h, 96, 15);

                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_isWindowClosed || gen != _ambientExtractGen) return;
                    _cachedCoverPixels = pixels;
                    _cachedCoverW = w;
                    _cachedCoverH = h;
                    _cachedBloomCircular = circular;
                    _cachedBloomBitmap = CreateWriteableBitmapFromBgra(
                        bloomBgra,
                        AlbumGlowGenerator.DefaultBloomOutSize,
                        AlbumGlowGenerator.DefaultBloomOutSize);
                    _cachedAmbientBitmap = CreateWriteableBitmapFromBgra(ambientBgra, 96, 96);
                    _albumDominantColor = Color.FromArgb(255, r, g, b);
                    ApplyPersonalizationAmbientGlow();
                });
            }
            catch
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_isWindowClosed || gen != _ambientExtractGen) return;
                    ClearAllGlowImageSources();
                    ApplyPersonalizationAmbientGlow();
                });
            }
        });
    }

    // ==================== SETTINGS: PERSONALIZATION SECTION (2ND IN SETTINGS) ====================
    private void AppendPersonalizationSettingsSection(bool compactSettings)
    {
        bool isSupporter = _supporterStore.IsSupporter;

        var sectionHeader = new Grid { Margin = new Thickness(0, 10, 0, -6) };
        sectionHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        sectionHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var headerTitle = new TextBlock
        {
            Text = L10n.Get("pers_section"),
            Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"],
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(headerTitle, 0);
        sectionHeader.Children.Add(headerTitle);

        if (isSupporter)
        {
            var unlockedBadge = BuildSupporterUnlockedBadge();
            Grid.SetColumn(unlockedBadge, 1);
            sectionHeader.Children.Add(unlockedBadge);
        }
        else
        {
            bool isLightPill = !IsDarkTheme;
            var pillFg = new SolidColorBrush(isLightPill
                ? Color.FromArgb(255, 190, 24, 52)
                : Color.FromArgb(255, 255, 148, 152));
            var unlockPill = new Button
            {
                Padding = new Thickness(12, 5, 12, 5),
                CornerRadius = new CornerRadius(14),
                Background = new SolidColorBrush(Color.FromArgb(isLightPill ? (byte)28 : (byte)34, 255, 90, 95)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(isLightPill ? (byte)110 : (byte)110, 255, 90, 95)),
                BorderThickness = new Thickness(1),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        new FontIcon
                        {
                            Glyph = "\uE735",
                            FontSize = 12,
                            Foreground = pillFg
                        },
                        new TextBlock
                        {
                            Text = $"{L10n.Get("supporter_badge_short")} · {_supporterStore.FormattedPrice}",
                            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                            FontWeight = FontWeights.SemiBold,
                            Foreground = pillFg,
                            VerticalAlignment = VerticalAlignment.Center
                        }
                    }
                }
            };
            unlockPill.Click += (_, _) => _ = ShowSupporterModalAsync();
            Grid.SetColumn(unlockPill, 1);
            sectionHeader.Children.Add(unlockPill);
        }
        MainContentStack.Children.Add(sectionHeader);

        Border BuildPersonalizationCard(string glyph, string title, string desc, FrameworkElement control, bool stacked)
        {
            var card = BuildSettingsCard(glyph, title, desc, control, stacked);
            if (!isSupporter && card.Child is Grid g && g.Children.Count >= 2 && g.Children[1] is StackPanel txtPanel && txtPanel.Children.Count > 0 && txtPanel.Children[0] is TextBlock tb)
            {
                txtPanel.Children.RemoveAt(0);
                var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, VerticalAlignment = VerticalAlignment.Center };
                titleRow.Children.Add(tb);
                titleRow.Children.Add(BuildMiniSupporterLockPill());
                txtPanel.Children.Insert(0, titleRow);
            }
            return card;
        }

        // 1. Dynamic Album Ambient
        var ambientToggle = new ToggleSwitch
        {
            IsOn = _personalization.DynamicAlbumAmbient,
            OnContent = L10n.Get("toggle_on"),
            OffContent = L10n.Get("toggle_off"),
            MinWidth = 0,
            HorizontalAlignment = compactSettings ? HorizontalAlignment.Left : HorizontalAlignment.Right
        };
        ambientToggle.Toggled += (_, _) =>
        {
            var next = _personalizationRaw with { DynamicAlbumAmbient = ambientToggle.IsOn };
            _ = ApplyOrPreviewPersonalizationAsync(next);
        };
        MainContentStack.Children.Add(BuildPersonalizationCard(
            "\uE790",
            L10n.Get("pers_dynamic_ambient"),
            L10n.Get("pers_dynamic_ambient_desc"),
            ambientToggle,
            compactSettings));

        // 2. OLED Pure Black Theme
        var oledToggle = new ToggleSwitch
        {
            IsOn = _personalization.ThemeMode == "oled",
            OnContent = L10n.Get("toggle_on"),
            OffContent = L10n.Get("toggle_off"),
            MinWidth = 0,
            HorizontalAlignment = compactSettings ? HorizontalAlignment.Left : HorizontalAlignment.Right
        };
        oledToggle.Toggled += (_, _) =>
        {
            var next = _personalizationRaw with { ThemeMode = oledToggle.IsOn ? "oled" : "default" };
            _ = ApplyOrPreviewPersonalizationAsync(next);
        };
        MainContentStack.Children.Add(BuildPersonalizationCard(
            "\uE708",
            L10n.Get("pers_oled_black"),
            L10n.Get("pers_oled_black_desc"),
            oledToggle,
            compactSettings));

        // 3. Window Material (Mica / Mica Alt / Desktop Acrylic / Solid)
        var backdropCombo = new ComboBox
        {
            MinWidth = 170,
            MaxWidth = 240,
            HorizontalAlignment = compactSettings ? HorizontalAlignment.Stretch : HorizontalAlignment.Right
        };
        if (!compactSettings) backdropCombo.Width = 200;
        backdropCombo.Items.Add(new ComboBoxItem { Content = L10n.Get("pers_mat_mica"), Tag = "mica" });
        backdropCombo.Items.Add(new ComboBoxItem { Content = L10n.Get("pers_mat_mica_alt"), Tag = "mica_alt" });
        backdropCombo.Items.Add(new ComboBoxItem { Content = L10n.Get("pers_mat_acrylic"), Tag = "acrylic" });
        backdropCombo.Items.Add(new ComboBoxItem { Content = L10n.Get("pers_mat_solid"), Tag = "solid" });
        int matIdx = _personalization.BackdropMaterial switch
        {
            "mica_alt" => 1,
            "acrylic" => 2,
            "solid" => 3,
            _ => 0
        };
        backdropCombo.SelectedIndex = matIdx;
        backdropCombo.SelectionChanged += (_, _) =>
        {
            if (backdropCombo.SelectedItem is ComboBoxItem item && item.Tag is string mat)
            {
                if (mat == _personalization.BackdropMaterial) return;
                // Keep ThemeMode intact so OLED Pure Black + Desktop Acrylic / Mica / Solid compose cleanly!
                var next = _personalizationRaw with { BackdropMaterial = mat };
                _ = ApplyOrPreviewPersonalizationAsync(next);
            }
        };
        MainContentStack.Children.Add(BuildPersonalizationCard(
            "\uE734",
            L10n.Get("pers_window_material"),
            L10n.Get("pers_window_material_desc"),
            backdropCombo,
            compactSettings));

        // 4. Curated Accent Color Swatches (clickable colored circles — selection rings updated in-place!)
        bool isDarkSwatches = IsDarkTheme;
        var swatchPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = compactSettings ? HorizontalAlignment.Left : HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        var swatchButtons = new List<(string Id, Button Btn)>();
        Border? customDotRef = null;
        void UpdateSwatchSelectionRings(string selectedId)
        {
            var ringBrush = GetThemeBrush(ThemeBrushKind.TextPrimary);
            var clearBrush = new SolidColorBrush(Colors.Transparent);
            foreach (var (id, sBtn) in swatchButtons)
            {
                sBtn.BorderBrush = string.Equals(id, selectedId, StringComparison.OrdinalIgnoreCase)
                    ? ringBrush
                    : clearBrush;
            }
        }

        static SolidColorBrush ContrastIconBrush(Color c)
        {
            double luma = (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;
            return new SolidColorBrush(luma > 0.58 ? Color.FromArgb(255, 16, 16, 20) : Colors.White);
        }

        foreach (var preset in AccentPalettes.All)
        {
            var targetPreset = preset;
            bool isSelected = string.Equals(_personalization.AccentPreset, preset.Id, StringComparison.OrdinalIgnoreCase);

            Brush fillBrush = preset.Id == "system"
                ? GetSystemAccentBrush()
                : (preset.Id == "monochrome" && !isDarkSwatches)
                    ? new SolidColorBrush(Color.FromArgb(255, 39, 39, 42))
                    : new SolidColorBrush(Color.FromArgb(255, preset.R, preset.G, preset.B));

            var dot = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(11),
                Background = fillBrush,
                BorderBrush = new SolidColorBrush(isDarkSwatches
                    ? Color.FromArgb(80, 255, 255, 255)
                    : Color.FromArgb(52, 0, 0, 0)),
                BorderThickness = new Thickness(1)
            };
            if (preset.Id == "system")
            {
                var sysColor = (fillBrush as SolidColorBrush)?.Color ?? Color.FromArgb(255, 0, 120, 212);
                dot.Child = new FontIcon
                {
                    Glyph = "\uE770",
                    FontSize = 10,
                    Foreground = ContrastIconBrush(sysColor),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }

            var swatchBtn = new Button
            {
                Width = 30,
                Height = 30,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(15),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderBrush = isSelected
                    ? GetThemeBrush(ThemeBrushKind.TextPrimary)
                    : new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(2),
                Content = dot
            };
            var swatchLabel = L10n.Get(preset.LocalizationKey);
            ToolTipService.SetToolTip(swatchBtn, swatchLabel);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(swatchBtn, swatchLabel);
            swatchButtons.Add((targetPreset.Id, swatchBtn));
            swatchBtn.Click += (_, _) =>
            {
                if (string.Equals(targetPreset.Id, _personalization.AccentPreset, StringComparison.OrdinalIgnoreCase))
                    return;
                var next = _personalizationRaw with { AccentPreset = targetPreset.Id };
                if (_supporterStore.IsSupporter)
                    UpdateSwatchSelectionRings(targetPreset.Id);
                _ = ApplyOrPreviewPersonalizationAsync(next, refreshSettingsAfter: false);
            };
            swatchPanel.Children.Add(swatchBtn);
        }

        // Custom Color Picker Swatch Button (lets user pick ANY RGB color!)
        {
            bool isCustomSelected = string.Equals(_personalization.AccentPreset, "custom", StringComparison.OrdinalIgnoreCase);
            AccentPalettes.TryParseHex(_personalization.CustomAccentHex, out var cr, out var cg, out var cb);
            var initialCustomColor = Color.FromArgb(255, cr, cg, cb);

            var customIcon = new FontIcon
            {
                Glyph = "\uE790",
                FontSize = 10,
                Foreground = isCustomSelected
                    ? ContrastIconBrush(initialCustomColor)
                    : new SolidColorBrush(Colors.White),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var customDot = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(11),
                Background = isCustomSelected
                    ? new SolidColorBrush(initialCustomColor)
                    : new LinearGradientBrush
                    {
                        StartPoint = new Windows.Foundation.Point(0, 0),
                        EndPoint = new Windows.Foundation.Point(1, 1),
                        GradientStops =
                        {
                            new GradientStop { Color = Color.FromArgb(255, 255, 90, 95), Offset = 0.0 },
                            new GradientStop { Color = Color.FromArgb(255, 245, 190, 40), Offset = 0.35 },
                            new GradientStop { Color = Color.FromArgb(255, 52, 211, 153), Offset = 0.68 },
                            new GradientStop { Color = Color.FromArgb(255, 99, 102, 241), Offset = 1.0 }
                        }
                    },
                BorderBrush = new SolidColorBrush(isDarkSwatches
                    ? Color.FromArgb(90, 255, 255, 255)
                    : Color.FromArgb(56, 0, 0, 0)),
                BorderThickness = new Thickness(1),
                Child = customIcon
            };
            customDotRef = customDot;

            var customPickerBtn = new Button
            {
                Width = 30,
                Height = 30,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(15),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderBrush = isCustomSelected
                    ? GetThemeBrush(ThemeBrushKind.TextPrimary)
                    : new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(2),
                Content = customDot
            };
            var customLabel = L10n.Get("pers_accent_custom");
            ToolTipService.SetToolTip(customPickerBtn, customLabel);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(customPickerBtn, customLabel);
            swatchButtons.Add(("custom", customPickerBtn));

            var colorPicker = new ColorPicker
            {
                Color = initialCustomColor,
                ColorSpectrumShape = ColorSpectrumShape.Ring,
                IsAlphaEnabled = false,
                IsColorChannelTextInputVisible = false,
                IsHexInputVisible = true,
                IsMoreButtonVisible = false
            };

            var applyColorBtn = new Button
            {
                Content = L10n.Get("pers_accent_apply"),
                Style = (Style)Application.Current.Resources["AccentButtonStyle"],
                HorizontalAlignment = HorizontalAlignment.Stretch,
                CornerRadius = new CornerRadius(6)
            };

            var flyoutContent = new StackPanel
            {
                Spacing = 10,
                Width = 280,
                RequestedTheme = EffectiveElementTheme
            };
            flyoutContent.Children.Add(colorPicker);
            flyoutContent.Children.Add(applyColorBtn);

            var pickerFlyout = new Flyout { Content = flyoutContent };
            pickerFlyout.Opening += (_, _) =>
            {
                flyoutContent.RequestedTheme = EffectiveElementTheme;
            };
            applyColorBtn.Click += (_, _) =>
            {
                var c = colorPicker.Color;
                string hex = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
                pickerFlyout.Hide();
                var next = _personalizationRaw with { AccentPreset = "custom", CustomAccentHex = hex };
                if (_supporterStore.IsSupporter)
                {
                    var chosen = Color.FromArgb(255, c.R, c.G, c.B);
                    if (customDotRef is not null)
                        customDotRef.Background = new SolidColorBrush(chosen);
                    customIcon.Foreground = ContrastIconBrush(chosen);
                    UpdateSwatchSelectionRings("custom");
                }
                _ = ApplyOrPreviewPersonalizationAsync(next, refreshSettingsAfter: false);
            };
            customPickerBtn.Flyout = pickerFlyout;
            swatchPanel.Children.Add(customPickerBtn);
        }
        MainContentStack.Children.Add(BuildPersonalizationCard(
            "\uE2B1",
            L10n.Get("pers_accent_color"),
            L10n.Get("pers_accent_color_desc"),
            swatchPanel,
            stacked: compactSettings || _windowWidth < 920));

        // 5. Lyrics Typography & Real GPU Blur Depth Focus
        var lyricsControls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = compactSettings ? HorizontalAlignment.Left : HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };

        var alignCombo = new ComboBox { Width = 112 };
        alignCombo.Items.Add(new ComboBoxItem { Content = L10n.Get("pers_align_left"), Tag = "left" });
        alignCombo.Items.Add(new ComboBoxItem { Content = L10n.Get("pers_align_center"), Tag = "center" });
        int alignIdx = _personalization.LyricsAlignment == "center" ? 1 : 0;
        alignCombo.SelectedIndex = alignIdx;
        alignCombo.SelectionChanged += (_, _) =>
        {
            if (alignCombo.SelectedItem is ComboBoxItem ci && ci.Tag is string a && a != _personalization.LyricsAlignment)
            {
                var next = _personalizationRaw with { LyricsAlignment = a };
                _ = ApplyOrPreviewPersonalizationAsync(next);
            }
        };

        var sizeCombo = new ComboBox { Width = 116 };
        sizeCombo.Items.Add(new ComboBoxItem { Content = L10n.Get("pers_size_compact"), Tag = "compact" });
        sizeCombo.Items.Add(new ComboBoxItem { Content = L10n.Get("pers_size_normal"), Tag = "normal" });
        sizeCombo.Items.Add(new ComboBoxItem { Content = L10n.Get("pers_size_large"), Tag = "large" });
        int sizeIdx = _personalization.LyricsSize switch { "compact" => 0, "large" => 2, _ => 1 };
        sizeCombo.SelectedIndex = sizeIdx;
        sizeCombo.SelectionChanged += (_, _) =>
        {
            if (sizeCombo.SelectedItem is ComboBoxItem ci && ci.Tag is string sz && sz != _personalization.LyricsSize)
            {
                var next = _personalizationRaw with { LyricsSize = sz };
                _ = ApplyOrPreviewPersonalizationAsync(next);
            }
        };

        var focusToggle = new ToggleButton
        {
            Content = L10n.Get("pers_lyrics_focus"),
            IsChecked = _personalization.LyricsDepthFocus,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 6, 10, 6)
        };
        focusToggle.Click += (_, _) =>
        {
            var next = _personalizationRaw with { LyricsDepthFocus = focusToggle.IsChecked == true };
            _ = ApplyOrPreviewPersonalizationAsync(next);
        };

        lyricsControls.Children.Add(alignCombo);
        lyricsControls.Children.Add(sizeCombo);
        lyricsControls.Children.Add(focusToggle);

        MainContentStack.Children.Add(BuildPersonalizationCard(
            "\uE8D2",
            L10n.Get("pers_lyrics_style"),
            L10n.Get("pers_lyrics_style_desc"),
            lyricsControls,
            stacked: compactSettings || _windowWidth < 1040));

        // 6. Cover Art Style (Rounded / Vinyl + True Gaussian Album Glow)
        var coverControls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = compactSettings ? HorizontalAlignment.Left : HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };

        var coverStyleCombo = new ComboBox { Width = 128 };
        coverStyleCombo.Items.Add(new ComboBoxItem { Content = L10n.Get("pers_cover_rounded"), Tag = "rounded" });
        coverStyleCombo.Items.Add(new ComboBoxItem { Content = L10n.Get("pers_cover_vinyl"), Tag = "vinyl" });
        int coverIdx = _personalization.CoverStyle == "vinyl" ? 1 : 0;
        coverStyleCombo.SelectedIndex = coverIdx;
        coverStyleCombo.SelectionChanged += (_, _) =>
        {
            if (coverStyleCombo.SelectedItem is ComboBoxItem ci && ci.Tag is string cs && cs != _personalization.CoverStyle)
            {
                var next = _personalizationRaw with { CoverStyle = cs };
                _ = ApplyOrPreviewPersonalizationAsync(next);
            }
        };

        var haloToggle = new ToggleButton
        {
            Content = L10n.Get("pers_cover_glow"),
            IsChecked = _personalization.AmbientCoverGlow,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 6, 10, 6)
        };
        haloToggle.Click += (_, _) =>
        {
            var next = _personalizationRaw with { AmbientCoverGlow = haloToggle.IsChecked == true };
            _ = ApplyOrPreviewPersonalizationAsync(next);
        };

        coverControls.Children.Add(coverStyleCombo);
        coverControls.Children.Add(haloToggle);

        MainContentStack.Children.Add(BuildPersonalizationCard(
            "\uE93C",
            L10n.Get("pers_cover_style"),
            L10n.Get("pers_cover_style_desc"),
            coverControls,
            stacked: compactSettings || _windowWidth < 980));
    }

    private Border BuildMiniSupporterLockPill()
    {
        bool isLight = !IsDarkTheme;
        var fg = new SolidColorBrush(isLight ? Color.FromArgb(255, 190, 24, 52) : Color.FromArgb(255, 255, 148, 152));
        return new Border
        {
            Padding = new Thickness(6, 1, 6, 2),
            CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(Color.FromArgb(isLight ? (byte)28 : (byte)26, 255, 90, 95)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(isLight ? (byte)96 : (byte)72, 255, 90, 95)),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new FontIcon
                    {
                        Glyph = "\uE72E",
                        FontSize = 9,
                        Foreground = fg
                    },
                    new TextBlock
                    {
                        Text = L10n.Get("supporter_badge_short"),
                        FontSize = 10,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = fg
                    }
                }
            }
        };
    }

    private Border BuildSupporterUnlockedBadge()
    {
        bool isLight = !IsDarkTheme;
        var fg = new SolidColorBrush(isLight ? Color.FromArgb(255, 190, 24, 52) : Color.FromArgb(255, 255, 156, 160));
        return new Border
        {
            Padding = new Thickness(10, 4, 10, 4),
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(Color.FromArgb(isLight ? (byte)32 : (byte)36, 255, 90, 95)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(120, 255, 90, 95)),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    new FontIcon
                    {
                        Glyph = "\uE735",
                        FontSize = 12,
                        Foreground = fg
                    },
                    new TextBlock
                    {
                        Text = L10n.Get("supporter_unlocked_badge"),
                        Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                        FontWeight = FontWeights.SemiBold,
                        Foreground = fg
                    }
                }
            }
        };
    }

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtrW(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool EnableWindow(IntPtr hWnd, bool bEnable);

    private const int GWLP_HWNDPARENT = -8;

    // ==================== TWO-COLUMN "SUPPORT SONOR ($2.99 LIFETIME)" INDEPENDENT MODAL WINDOW ====================
    private async Task<bool> ShowSupporterModalAsync()
    {
        if (_dialogOpen) return false;
        _dialogOpen = true;
        bool unlockedInDialog = false;

        try
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var modal = new Window { Title = L10n.Get("supporter_modal_title") };

            IntPtr modalHwnd = WindowNative.GetWindowHandle(modal);
            var modalWindowId = Win32Interop.GetWindowIdFromWindow(modalHwnd);
            var modalAppWin = AppWindow.GetFromWindowId(modalWindowId);

            // Always open at its own comfortable two-column size (700x490 DIPs), independent of Sonor's window size
            var presenter = OverlappedPresenter.CreateForDialog();
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            modalAppWin.SetPresenter(presenter);

            var icoPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Sonor.ico");
            if (File.Exists(icoPath))
                modalAppWin.SetIcon(icoPath);

            uint dpi = _mainHwnd != IntPtr.Zero ? GetDpiForWindow(_mainHwnd) : 96;
            double scale = dpi > 0 ? dpi / 96.0 : 1.0;
            int mw = (int)Math.Round(700 * scale);
            int mh = (int)Math.Round(524 * scale);

            var pPos = AppWindow.Position;
            var pSz = AppWindow.Size;
            int mx = pPos.X + (pSz.Width - mw) / 2;
            int my = pPos.Y + (pSz.Height - mh) / 2;

            var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            if (display is not null)
            {
                var wa = display.WorkArea;
                mx = Math.Clamp(mx, wa.X + 16, Math.Max(wa.X + 16, wa.X + wa.Width - mw - 16));
                my = Math.Clamp(my, wa.Y + 16, Math.Max(wa.Y + 16, wa.Y + wa.Height - mh - 16));
            }
            modalAppWin.MoveAndResize(new RectInt32(mx, my, mw, mh));

            if (MicaController.IsSupported())
                modal.SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };
            else if (DesktopAcrylicController.IsSupported())
                modal.SystemBackdrop = new DesktopAcrylicBackdrop();

            var price = _supporterStore.FormattedPrice;
            bool isDarkModal = IsDarkTheme;
            bool isOledModal = IsOledTheme;
            bool isLightModal = !isDarkModal;
            var modalSecondaryFg = GetThemeBrushFor(ThemeBrushKind.TextSecondary, isDarkModal, isOledModal);
            var modalStrokeBrush = GetThemeBrushFor(ThemeBrushKind.CardStroke, isDarkModal, isOledModal);
            var modalDividerBrush = GetThemeBrushFor(ThemeBrushKind.DividerStroke, isDarkModal, isOledModal);

            var leftPanel = new StackPanel
            {
                Spacing = 12,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };

            var logoHost = new Grid
            {
                Width = 108,
                Height = 108,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            logoHost.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(54),
                Background = new RadialGradientBrush
                {
                    Center = new Windows.Foundation.Point(0.5, 0.5),
                    GradientOrigin = new Windows.Foundation.Point(0.5, 0.5),
                    RadiusX = 0.49,
                    RadiusY = 0.49,
                    GradientStops =
                    {
                        new GradientStop { Color = Color.FromArgb(140, 255, 86, 94), Offset = 0.0 },
                        new GradientStop { Color = Color.FromArgb(65, 196, 48, 96), Offset = 0.58 },
                        new GradientStop { Color = Color.FromArgb(0, 196, 48, 96), Offset = 1.0 }
                    }
                }
            });

            var logoPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Store", "StoreListingIcon300x300.png");
            if (File.Exists(logoPath))
            {
                logoHost.Children.Add(new Border
                {
                    Width = 76,
                    Height = 76,
                    CornerRadius = new CornerRadius(18),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new Image
                    {
                        Source = new BitmapImage(new Uri(logoPath))
                        {
                            DecodePixelType = DecodePixelType.Logical,
                            DecodePixelWidth = 152
                        },
                        Stretch = Stretch.UniformToFill
                    }
                });
            }
            else
            {
                logoHost.Children.Add(new Border
                {
                    Width = 76,
                    Height = 76,
                    CornerRadius = new CornerRadius(18),
                    Background = new SolidColorBrush(Color.FromArgb(255, 255, 90, 95)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new FontIcon
                    {
                        Glyph = "\uE768",
                        FontSize = 30,
                        Foreground = new SolidColorBrush(Colors.White),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                });
            }
            leftPanel.Children.Add(logoHost);

            leftPanel.Children.Add(new TextBlock
            {
                Text = L10n.Get("supporter_modal_title"),
                FontSize = 22,
                FontWeight = FontWeights.Bold,
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            });

            leftPanel.Children.Add(new Border
            {
                Padding = new Thickness(12, 4, 12, 5),
                CornerRadius = new CornerRadius(12),
                HorizontalAlignment = HorizontalAlignment.Center,
                Background = new SolidColorBrush(Color.FromArgb(isLightModal ? (byte)28 : (byte)34, 255, 90, 95)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(100, 255, 90, 95)),
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = $"{price} · {L10n.Get("supporter_lifetime_pill")}",
                    Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(isLightModal
                        ? Color.FromArgb(255, 190, 24, 52)
                        : Color.FromArgb(255, 255, 142, 146))
                }
            });

            leftPanel.Children.Add(new TextBlock
            {
                Text = L10n.Get("supporter_modal_subtitle"),
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = modalSecondaryFg,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 19,
                Margin = new Thickness(4, 2, 4, 4)
            });

            var statusText = new TextBlock
            {
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = modalSecondaryFg,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Visibility = Visibility.Collapsed
            };

            var buyBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(14, 10, 14, 10),
                CornerRadius = new CornerRadius(8),
                Style = (Style)Application.Current.Resources["AccentButtonStyle"],
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Children =
                    {
                        new FontIcon { Glyph = "\uE735", FontSize = 14 },
                        new TextBlock
                        {
                            Text = $"{L10n.Get("supporter_unlock_cta")} · {price}",
                            FontWeight = FontWeights.SemiBold,
                            VerticalAlignment = VerticalAlignment.Center
                        }
                    }
                }
            };

            var restoreBtn = new HyperlinkButton
            {
                Content = L10n.Get("supporter_restore"),
                HorizontalAlignment = HorizontalAlignment.Center,
                FontSize = 12,
                Padding = new Thickness(8, 2, 8, 2)
            };

            leftPanel.Children.Add(buyBtn);
            leftPanel.Children.Add(restoreBtn);
            leftPanel.Children.Add(statusText);

            var rightPanel = new StackPanel
            {
                Spacing = 10,
                VerticalAlignment = VerticalAlignment.Center
            };

            rightPanel.Children.Add(new TextBlock
            {
                Text = L10n.Get("supporter_features_heading"),
                Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
                Foreground = modalSecondaryFg,
                Margin = new Thickness(2, 0, 0, 2)
            });

            (string Glyph, Color Tint, string TitleKey, string DescKey)[] perks =
            [
                ("\uE790", Color.FromArgb(255, 255, 90, 95), "pers_dynamic_ambient", "pers_dynamic_ambient_desc"),
                ("\uE708", Color.FromArgb(255, 167, 139, 250), "pers_oled_black", "pers_oled_black_desc"),
                ("\uE734", Color.FromArgb(255, 56, 189, 248), "pers_window_material", "pers_window_material_desc"),
                ("\uE2B1", Color.FromArgb(255, 245, 158, 11), "pers_accent_color", "pers_accent_color_desc"),
                ("\uE8D2", Color.FromArgb(255, 52, 211, 153), "pers_lyrics_style", "pers_lyrics_style_desc"),
                ("\uE93C", Color.FromArgb(255, 244, 114, 182), "pers_cover_style", "pers_cover_style_desc")
            ];

            foreach (var (glyph, tint, titleKey, descKey) in perks)
            {
                var row = new Grid { ColumnSpacing = 12 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var badge = new Border
                {
                    Width = 34,
                    Height = 34,
                    CornerRadius = new CornerRadius(9),
                    Background = new SolidColorBrush(Color.FromArgb(34, tint.R, tint.G, tint.B)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(72, tint.R, tint.G, tint.B)),
                    BorderThickness = new Thickness(1),
                    VerticalAlignment = VerticalAlignment.Top,
                    Child = new FontIcon
                    {
                        Glyph = glyph,
                        FontSize = 15,
                        Foreground = new SolidColorBrush(tint),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };

                var txtStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
                txtStack.Children.Add(new TextBlock
                {
                    Text = L10n.Get(titleKey),
                    Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
                    FontSize = 13.5
                });
                txtStack.Children.Add(new TextBlock
                {
                    Text = L10n.Get(descKey),
                    Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                    Foreground = modalSecondaryFg,
                    TextWrapping = TextWrapping.Wrap
                });

                Grid.SetColumn(badge, 0);
                Grid.SetColumn(txtStack, 1);
                row.Children.Add(badge);
                row.Children.Add(txtStack);
                rightPanel.Children.Add(row);
            }

            var twoCol = new Grid { ColumnSpacing = 22 };
            twoCol.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(244) });
            twoCol.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
            twoCol.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var divider = new Border
            {
                Width = 1,
                VerticalAlignment = VerticalAlignment.Stretch,
                Margin = new Thickness(0, 6, 0, 6),
                Background = modalStrokeBrush
            };

            Grid.SetColumn(leftPanel, 0);
            Grid.SetColumn(divider, 1);
            Grid.SetColumn(rightPanel, 2);
            twoCol.Children.Add(leftPanel);
            twoCol.Children.Add(divider);
            twoCol.Children.Add(rightPanel);

            var closeBtn = new Button
            {
                Content = L10n.Get("supporter_not_now"),
                MinWidth = 104,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            closeBtn.Click += (_, _) => modal.Close();

            var modalRoot = new Grid
            {
                RequestedTheme = isLightModal ? ElementTheme.Light : ElementTheme.Dark,
                FlowDirection = L10n.IsRtl() ? FlowDirection.RightToLeft : FlowDirection.LeftToRight,
                Background = isOledModal ? new SolidColorBrush(Color.FromArgb(220, 0, 0, 0)) : null
            };
            modalRoot.RowDefinitions.Add(new RowDefinition { Height = new GridLength(32) });
            modalRoot.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            modalRoot.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var dragArea = new Grid { Background = new SolidColorBrush(Colors.Transparent) };
            Grid.SetRow(dragArea, 0);
            modalRoot.Children.Add(dragArea);

            var bodyScroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = new Grid
                {
                    Padding = new Thickness(24, 4, 24, 14),
                    Children = { twoCol }
                }
            };
            Grid.SetRow(bodyScroll, 1);
            modalRoot.Children.Add(bodyScroll);

            var footerBar = new Border
            {
                Padding = new Thickness(24, 10, 24, 14),
                BorderThickness = new Thickness(0, 1, 0, 0),
                BorderBrush = modalDividerBrush,
                Child = closeBtn
            };
            Grid.SetRow(footerBar, 2);
            modalRoot.Children.Add(footerBar);

            modalRoot.KeyDown += (_, ke) =>
            {
                if (ke.Key == VirtualKey.Escape)
                {
                    ke.Handled = true;
                    modal.Close();
                }
            };

            modal.Content = modalRoot;
            if (AppWindowTitleBar.IsCustomizationSupported())
            {
                var tb = modalAppWin.TitleBar;
                tb.ExtendsContentIntoTitleBar = true;
                tb.ButtonBackgroundColor = Colors.Transparent;
                tb.ButtonInactiveBackgroundColor = Colors.Transparent;
                tb.ButtonForegroundColor = isLightModal ? Color.FromArgb(228, 0, 0, 0) : Color.FromArgb(255, 244, 244, 246);
                tb.ButtonHoverForegroundColor = isLightModal ? Colors.Black : Colors.White;
                tb.ButtonHoverBackgroundColor = isLightModal ? Color.FromArgb(16, 0, 0, 0) : Color.FromArgb(24, 255, 255, 255);
                tb.ButtonPressedForegroundColor = isLightModal ? Color.FromArgb(180, 0, 0, 0) : Color.FromArgb(220, 255, 255, 255);
                tb.ButtonPressedBackgroundColor = isLightModal ? Color.FromArgb(26, 0, 0, 0) : Color.FromArgb(16, 255, 255, 255);
                tb.ButtonInactiveForegroundColor = isLightModal ? Color.FromArgb(110, 0, 0, 0) : Color.FromArgb(140, 255, 255, 255);
                modal.SetTitleBar(dragArea);
            }

            buyBtn.Click += async (_, _) =>
            {
                buyBtn.IsEnabled = false;
                restoreBtn.IsEnabled = false;
                statusText.Visibility = Visibility.Collapsed;

                var result = await _supporterStore.PurchaseAsync(modalHwnd);
                switch (result.Outcome)
                {
                    case SupporterPurchaseOutcome.Purchased:
                    case SupporterPurchaseOutcome.AlreadyPurchased:
                        unlockedInDialog = true;
                        modal.Close();
                        ShowToast(L10n.Get("supporter_thank_you"));
                        break;

                    case SupporterPurchaseOutcome.NotPackaged:
                        statusText.Text = L10n.Get("supporter_store_required");
                        statusText.Visibility = Visibility.Visible;
                        OpenExternalUrl(SupporterStore.StoreProductUrl);
                        buyBtn.IsEnabled = true;
                        restoreBtn.IsEnabled = true;
                        break;

                    case SupporterPurchaseOutcome.Cancelled:
                        buyBtn.IsEnabled = true;
                        restoreBtn.IsEnabled = true;
                        break;

                    default:
                        statusText.Text = string.IsNullOrWhiteSpace(result.Message)
                            ? L10n.Get("supporter_purchase_error")
                            : result.Message;
                        statusText.Visibility = Visibility.Visible;
                        buyBtn.IsEnabled = true;
                        restoreBtn.IsEnabled = true;
                        break;
                }
            };

            restoreBtn.Click += async (_, _) =>
            {
                buyBtn.IsEnabled = false;
                restoreBtn.IsEnabled = false;
                bool unlocked = await _supporterStore.RefreshEntitlementAsync(modalHwnd);
                if (unlocked)
                {
                    unlockedInDialog = true;
                    modal.Close();
                    ShowToast(L10n.Get("supporter_thank_you"));
                }
                else
                {
                    statusText.Text = L10n.Get("supporter_restore_not_found");
                    statusText.Visibility = Visibility.Visible;
                    buyBtn.IsEnabled = true;
                    restoreBtn.IsEnabled = true;
                }
            };

            modal.Closed += (_, _) =>
            {
                if (_mainHwnd != IntPtr.Zero)
                {
                    EnableWindow(_mainHwnd, true);
                    SetForegroundWindow(_mainHwnd);
                }
                tcs.TrySetResult(unlockedInDialog);
            };

            if (_mainHwnd != IntPtr.Zero && modalHwnd != IntPtr.Zero)
            {
                SetWindowLongPtrW(modalHwnd, GWLP_HWNDPARENT, _mainHwnd);
                EnableWindow(_mainHwnd, false);
            }

            modal.Activate();
            await tcs.Task;
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"ShowSupporterModal error: {ex.Message}");
            if (_mainHwnd != IntPtr.Zero) EnableWindow(_mainHwnd, true);
        }
        finally
        {
            _dialogOpen = false;
        }

        return unlockedInDialog;
    }
}
