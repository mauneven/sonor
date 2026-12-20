using Microsoft.Graphics.Canvas.Effects;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Ellipse = Microsoft.UI.Xaml.Shapes.Ellipse;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Media;
using Windows.Storage.Streams;
using Windows.UI.Text;
using WinRT.Interop;

namespace Sonor;

public sealed partial class MainWindow : Window
{
    private readonly DispatcherTimer _pollTimer;
    private readonly ObservableCollection<TrackDto> _queue = new();
    private readonly List<TrackDto> _recentTracks = new();

    private TrackDto? _currentTrack;
    private int _queueIndex = -1;
    private bool _shuffle;
    private int _repeatMode; // 0=Off, 1=All, 2=One
    private bool _isMuted;
    private double _volume = 85;
    private bool _isDraggingSeek;
    private bool _initialized;
    private string _playbackStatus = "stopped";
    private bool _nativePlayInFlight;
    private double _durationSecs;
    private double _restoredPendingSeekSecs;
    private double _premiumResumeTargetSecs;
    private DateTime _premiumResumeStartedAtUtc = DateTime.MinValue;
    private string? _premiumDesiredStatus;
    private DateTime _premiumTransportLockUntilUtc = DateTime.MinValue;
    private readonly object _sessionSaveLock = new();
    private CancellationTokenSource? _sessionSaveCts;
    private DateTime _lastStateSaveAt = DateTime.MinValue;
    private string _currentSearchQuery = string.Empty;
    private string _currentSearchFilter = "all";
    private string _activePage = "home";
    private readonly NavigationHistory _navHistory = new();
    private bool _suppressNavBarSelection;
    private bool _suppressSearchFilterSelection;
    private bool _suppressLibrarySubBarSelection;
    private readonly Dictionary<string, double> _pageScrollOffsets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _shelfCarouselOffsets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<UIElement>> _preservedPages = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<RenderedTrackRowVisual>> _preservedTrackRows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (CollectionDetailDto Detail, DateTime CachedAt)> _collectionCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (ArtistDetailDto Artist, DateTime CachedAt)> _artistCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (List<ShelfDto>? Shelves, List<TrackDto>? Tracks, DateTime CachedAt)> _moodCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (List<TrackDto> Pool, DateTime CachedAt)> _playlistRecCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _savedAlbumOverrides = new(StringComparer.OrdinalIgnoreCase);
    private StackPanel? _activeCollectionTracksPanel;
    private TextBlock? _activeCollectionSubText;
    private Action<TrackDto>? _activeCollectionOnTrackAdded;
    private long _playlistRecGeneration;
    private int _playlistRecRotation;
    private bool _suppressScrollSave;
    private string _librarySortMode = "recently_played";
    private readonly Dictionary<string, long> _recentlyPlayedMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _likedVideoIds = new(StringComparer.Ordinal);
    private AcrylicBrush? _searchPopupAcrylicBrush;
    private (ElementTheme Theme, bool IsOled) _searchPopupAcrylicKey = (ElementTheme.Default, false);
    private bool _syncingVolumeSlider;
    private bool _userModifiedVolumeDuringSleepFade;
    private long _sleepTimerFadeGen;
    private bool _lyricsLoading;
    private int _lastDisplayedSecond = -1;
    private double _lastDisplayedDuration = -1;
    private long _suppressSuggestSubmitUntilTick;
    private readonly Dictionary<string, List<(int ShelfIndex, Action Hydrate)>> _preservedDeferredHydrators = new(StringComparer.Ordinal);
    private (bool IsDark, bool IsOled)? _cachedToastThemeKey;
    private AcrylicBrush? _cachedToastAcrylicBrush;
    private bool _isFullScreen;
    private string _fsSideMode = "none"; // "none" | "lyrics" | "queue"
    private bool _isDraggingFsSeek;
    private bool _syncingFsSliders;
    private readonly List<LyricRowVisual> _fsLyricControls = new();

    // Always-on-top resizable Windows 11 soft Acrylic Mini Player state
    private bool _isMiniPlayer;
    private string _miniMode = "player"; // "player" | "lyrics" | "queue"
    private bool _hasCurrentTrackLyrics;
    private bool _isDraggingMiniSeek;
    private bool _syncingMiniSlider;
    private bool _isDraggingMiniWindow;
    private POINT _miniDragStartCursor;
    private PointInt32 _miniDragStartWinPos;
    private PointInt32 _preMiniPos;
    private SizeInt32 _preMiniSize;
    private bool _preMiniMaximized;
    private PointInt32? _lastMiniPos;
    private SizeInt32? _lastMiniSize;
    private readonly List<LyricRowVisual> _miniLyricControls = new();

    // Sidebar drag resize + responsive breakpoint state
    private bool _isResizingSidebar;
    private double _resizeStartX;
    private double _resizeStartWidth;
    private bool _isCompactMode;
    private bool _compactShowPlayer;
    private double _windowWidth = 1340.0;
    private double _windowHeight = 840.0;

    // Dedicated off-screen Premium 256 kbps audio window (push model — zero UI-thread IPC polling!)
    private PremiumAudioWindow? _premiumWindow;
    private SignInWindow? _signInWindow;
    private bool _usePremiumWebAudio;
    private bool _premiumEverPlayed;
    private bool _premiumEndedHandled;
    private string? _premiumActiveVideoId;
    private long _webFallbackAttemptedGen = -1;
    private string _lastLoggedAfmt = string.Empty;
    private string _currentQualityLabel = string.Empty;
    private double _premiumLastPos;
    private long _premiumLastTick;
    private long _playGeneration;
    private long _pageNavigationGen;
    private long _toastGen;
    private long _preloadGeneration;
    private string? _preloadedVideoId;
    private LyricsPayloadDto? _preloadedLyrics;
    private BitmapImage? _preloadedCover;
    private string? _preloadedCoverUrl;
    private bool _dialogOpen;

    // Instant live search debounce + multi-entry LRU caches
    private CancellationTokenSource? _suggestCts;
    private readonly Dictionary<string, (List<TrackDto> Tracks, DateTime CachedAt)> _suggestCache = new(StringComparer.OrdinalIgnoreCase);
    private string _activeSearchKey = string.Empty;
    private DateTime _activeSearchAt = DateTime.MinValue;
    private readonly Dictionary<string, (List<TrackDto> Tracks, DateTime CachedAt)> _searchPageCache = new(StringComparer.OrdinalIgnoreCase);

    // Cached feeds & settings
    private AppSettingsDto _settings = new("en", "max", 392.0, true);
    private List<ShelfDto>? _homeCache;
    private int _homeRefreshCycle;
    private bool _homeTasteDirty;
    private ExploreDataDto? _exploreCache;
    private LibraryDataDto? _libraryCache;
    private AccountInfoDto _account = new(false, "", "", null, false);
    private readonly Dictionary<string, (string Title, string? BrowseId)> _resolvedTrackAlbums = new(StringComparer.Ordinal);
    private readonly HashSet<string> _resolvingTrackAlbumIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string LocalPath, string StaleUrl, DateTime ExpiresAt)> _recentPlaylistCoverOverrides = new(StringComparer.Ordinal);

    // Huge smooth GPU-animated synced lyrics state
    private List<LyricLineDto> _syncedLines = new();
    private readonly List<LyricRowVisual> _lyricControls = new();
    private int _activeLyricIndex = -1;
    private int _lyricsScrollGen;

    // Single active track-change & navigation storyboards + duplicate-play guard + in-place queue drag state
    private Storyboard? _trackMetaStoryboard;
    private Storyboard? _coverRevealStoryboard;
    private Storyboard? _pageContentStoryboard;
    private Storyboard? _pageTitleStoryboard;
    private Storyboard? _sidebarStageStoryboard;
    private Storyboard? _subBarStoryboard;
    private Storyboard? _toastStoryboard;
    private PageTransitionKind? _overrideNextNavTransition;

    private enum PageTransitionKind
    {
        None,
        SlideFromRight,
        SlideFromLeft,
        DrillIn
    }

    private readonly FluentTabItem ModeCoverItem;
    private readonly FluentTabItem ModeLyricsItem;
    private readonly FluentTabItem ModeQueueItem;

    private readonly FluentTabItem NavHomeItem;
    private readonly FluentTabItem NavExploreItem;
    private readonly FluentTabItem NavLibraryItem;

    private FluentTabItem? FilterAll;
    private FluentTabItem? FilterSongs;
    private FluentTabItem? FilterArtists;
    private FluentTabItem? FilterAlbums;
    private FluentTabItem? FilterPlaylists;

    private FluentTabItem? LibPlaylistsItem;
    private FluentTabItem? LibSongsItem;
    private FluentTabItem? LibAlbumsItem;
    private FluentTabItem? LibArtistsItem;
    private FluentTabItem? LibLikedItem;
    private FluentTabItem? LibUploadsItem;
    private int _selectedLibraryTabIndex;
    private List<string> _plainLyricsLines = new();
    private string _lyricsEmptyMessage = string.Empty;
    private string? _lastPlayedVideoId;
    private DateTime _lastPlayedAt = DateTime.MinValue;
    private string? _activeCollectionBrowseId;
    private CollectionDetailDto? _activeCollection;
    private readonly Dictionary<string, List<(string Key, DateTime ExpiresAt)>> _recentlyRemovedFromPlaylist = new();
    private bool _queueRenderPending;
    private bool _suppressQueueSync;
    private readonly List<QueueRowVisual> _queueRows = new();
    private readonly List<QueueRowVisual> _fsQueueRows = new();
    private readonly List<RenderedTrackRowVisual> _renderedTrackRows = new();
    private bool _autoRadioLoading;
    private DateTime _lastMetaLinkClickAt = DateTime.MinValue;
    private int _dragIndex = -1;
    private int _dragCurrentSlot = -1;
    private bool _dragMoved;
    private double _dragStartY;
    private double _dragRowStride = 58.0;
    private Border? _dragElement;
    private int _fsDragIndex = -1;
    private int _fsDragCurrentSlot = -1;
    private bool _fsDragMoved;
    private double _fsDragStartY;
    private double _fsDragRowStride = 66.0;
    private Border? _fsDragElement;

    private sealed class RenderedTrackRowVisual
    {
        public string VideoId { get; }
        public TextBlock TitleText { get; }
        public Grid EqualizerHost { get; }
        public Storyboard? EqualizerStoryboard { get; set; }

        public RenderedTrackRowVisual(string videoId, TextBlock titleText, Grid equalizerHost, Storyboard? equalizerStoryboard = null)
        {
            VideoId = videoId;
            TitleText = titleText;
            EqualizerHost = equalizerHost;
            EqualizerStoryboard = equalizerStoryboard;
        }
    }

    private sealed record QueueRowVisual(
        TrackDto Track,
        Border Card,
        Border ActiveBar,
        TextBlock TitleText,
        TranslateTransform Transform);

    private sealed class LyricRowVisual
    {
        public required Button Button { get; init; }
        public required Grid RowGrid { get; init; }
        public required Border AccentBar { get; init; }
        public required TextBlock Text { get; init; }
        public required ScaleTransform Scale { get; init; }
        public double TargetOpacity { get; set; } = 0.5;
        public bool IsPointerOver { get; set; }
        public Storyboard? ActiveStoryboard { get; set; }
        public double LastAppliedOpacity { get; set; } = double.NaN;
        public double LastAppliedScale { get; set; } = double.NaN;
        public double LastAppliedBarOpacity { get; set; } = double.NaN;
        public bool? LastAppliedActive { get; set; }
    }

    // Discord Rich Presence + Sleep Timer
    private readonly DiscordRpcClient _discordRpc = new();
    private readonly SleepTimerState _sleepTimer = new();
    private bool _sleepFadingOut;
    private long _lastSleepBadgeTickSec = -1;

    // Native Windows 11 SMTC + Deterministic Win32 Mouse-Wheel Router + System Tray Icon
    private Windows.Media.Playback.MediaPlayer? _smtcMediaPlayer;
    private SystemMediaTransportControls? _smtc;
    private WheelScrollRouter? _wheelRouter;
    private SystemTrayIcon? _trayIcon;
    private IntPtr _mainHwnd;
    private IntPtr _hIconBig;
    private IntPtr _hIconSmall;
    private bool _isExplicitExit;
    private bool _shuttingDown;
    private bool _isWindowHiddenOrMinimized;
    private bool _postFrameInitStarted;
    private bool _fullScreenLoaded;
    private bool _miniPlayerLoaded;
    private bool _ambientGlowLoaded;
    private bool _lyricsStageLoaded;
    private bool _queueStageLoaded;
    private bool _compactPlayerBarLoaded;
    private bool _toastHostLoaded;
    private bool _artistHeroLoaded;
    private bool _playbackErrorBarLoaded;
    private bool _contentErrorBarLoaded;
    private bool _searchFilterBarLoaded;
    private bool _librarySubBarLoaded;
    private bool _libraryActionsLoaded;
    private long _postRenderTrimGen;
    private long _idleTrimGen;
    private const int MaxPreservedPages = 1;
    private readonly LinkedList<string> _preservedPageOrder = new();
    private readonly List<(int ShelfIndex, Action Hydrate)> _deferredShelfHydrators = new();

    // Shared cached carousel nav button brushes (eliminates 40+ per-shelf AcrylicBrush GPU allocations!)
    private bool? _carouselNavBrushesIsDark;
    private Brush? _carouselNavRestBg;
    private Brush? _carouselNavHoverBg;
    private Brush? _carouselNavPressedBg;
    private Brush? _carouselNavFg;
    private Brush? _carouselNavBorderRest;
    private Brush? _carouselNavBorderHover;

    private void InvalidateCarouselButtonBrushes()
    {
        _carouselNavBrushesIsDark = null;
        _carouselNavRestBg = null;
        _carouselNavHoverBg = null;
        _carouselNavPressedBg = null;
        _carouselNavFg = null;
        _carouselNavBorderRest = null;
        _carouselNavBorderHover = null;
    }

    private void EnsureAmbientGlowLoaded()
    {
        if (_ambientGlowLoaded) return;
        if (AmbientGlowBackdrop is not null)
            _ambientGlowLoaded = true;
    }

    private void EnsureLyricsStageLoaded()
    {
        if (_lyricsStageLoaded) return;
        if (LyricsStage is not null)
        {
            _lyricsStageLoaded = true;
            if (_currentTrack is not null)
            {
                LyricsMiniTitle.Text = _currentTrack.Title ?? "";
                LyricsMiniArtist.Text = _currentTrack.Artist ?? "";
                LyricsMiniCover.Source = CoverImage.Source;
            }
            else
            {
                LyricsMiniTitle.Text = L10n.Get("lyrics");
                LyricsMiniArtist.Text = string.Empty;
                LyricsEmptyText.Text = string.IsNullOrEmpty(_lyricsEmptyMessage)
                    ? L10n.Get("lyrics_empty")
                    : _lyricsEmptyMessage;
            }
            ApplyLyricsPersonalizationLive();
            SyncLoadedLyricsStageUi();
        }
    }

    private void EnsureQueueStageLoaded()
    {
        if (_queueStageLoaded) return;
        if (QueueStage is not null)
        {
            _queueStageLoaded = true;
            QueueHeaderText.Text = _queue.Count > 0
                ? $"{L10n.Get("up_next")} ({_queue.Count})"
                : L10n.Get("up_next");
            RenderQueuePanel();
        }
    }

    private void EnsureCompactPlayerBarLoaded()
    {
        if (_compactPlayerBarLoaded) return;
        if (CompactPlayerBar is not null)
        {
            _compactPlayerBarLoaded = true;
            if (_currentTrack is not null)
            {
                CompactTitleText.Text = _currentTrack.Title ?? "";
                CompactArtistText.Text = _currentTrack.Artist ?? "";
                CompactCoverImage.Source = CoverImage.Source;
                CompactCoverPlaceholder.Visibility = CoverImage.Source is not null
                    ? Visibility.Collapsed
                    : Visibility.Visible;
                CompactProgressBar.Value = _durationSecs > 0
                    ? (Math.Clamp(SeekSlider.Value, 0, _durationSecs) / _durationSecs) * 100.0
                    : 0;
            }
            else
            {
                CompactTitleText.Text = L10n.Get("not_playing");
                CompactArtistText.Text = L10n.Get("select_song");
            }
            UpdateTransportUi(_playbackStatus, _currentQualityLabel, null);
            _appliedBackdropKey = null;
            ApplyPersonalizationBackdrop();
            ApplyPersonalizationAccent();
        }
    }

    private void EnsureToastHostLoaded()
    {
        if (_toastHostLoaded) return;
        if (ToastHost is not null)
            _toastHostLoaded = true;
    }

    private void EnsureArtistHeroLoaded()
    {
        if (_artistHeroLoaded) return;
        if (ArtistHeroBackdropLayer is not null)
            _artistHeroLoaded = true;
    }

    private void EnsurePlaybackErrorBarLoaded()
    {
        if (_playbackErrorBarLoaded) return;
        if (PlaybackErrorBar is not null)
        {
            _playbackErrorBarLoaded = true;
            PlaybackErrorBar.Title = L10n.Get("playback_error");
        }
    }

    private void EnsureContentErrorBarLoaded()
    {
        if (_contentErrorBarLoaded) return;
        if (ContentErrorBar is not null)
            _contentErrorBarLoaded = true;
    }

    private void EnsureSearchFilterBarLoaded()
    {
        if (_searchFilterBarLoaded) return;
        if (SearchFilterBar is not null)
        {
            _searchFilterBarLoaded = true;
            FilterAll = SearchFilterBar.AddTab(L10n.Get("filter_all"), tag: "all", isSelected: true);
            FilterSongs = SearchFilterBar.AddTab(L10n.Get("filter_songs"), tag: "songs");
            FilterArtists = SearchFilterBar.AddTab(L10n.Get("filter_artists"), tag: "artists");
            FilterAlbums = SearchFilterBar.AddTab(L10n.Get("filter_albums"), tag: "albums");
            FilterPlaylists = SearchFilterBar.AddTab(L10n.Get("filter_playlists"), tag: "playlists");
            SearchFilterBar.SelectionChanged += SearchFilterBar_SelectionChanged;
            SearchFilterBar.SetThemeOverride(IsDarkTheme);
            SearchFilterBar.SetIndicatorBrush(_activeAccentBrush);
        }
    }

    private void EnsureLibrarySubBarLoaded()
    {
        if (_librarySubBarLoaded) return;
        if (LibrarySubBar is not null)
        {
            _librarySubBarLoaded = true;
            LibPlaylistsItem = LibrarySubBar.AddTab(L10n.Get("playlists"), isSelected: _selectedLibraryTabIndex == 0);
            LibSongsItem = LibrarySubBar.AddTab(L10n.Get("filter_songs"), isSelected: _selectedLibraryTabIndex == 1);
            LibAlbumsItem = LibrarySubBar.AddTab(L10n.Get("albums"), isSelected: _selectedLibraryTabIndex == 2);
            LibArtistsItem = LibrarySubBar.AddTab(L10n.Get("filter_artists"), isSelected: _selectedLibraryTabIndex == 3);
            LibLikedItem = LibrarySubBar.AddTab(L10n.Get("liked_songs"), isSelected: _selectedLibraryTabIndex == 4);
            LibUploadsItem = LibrarySubBar.AddTab(L10n.Get("uploads"), isSelected: _selectedLibraryTabIndex == 5);
            LibrarySubBar.SelectionChanged += LibrarySubBar_SelectionChanged;
            LibrarySubBar.SetThemeOverride(IsDarkTheme);
            LibrarySubBar.SetIndicatorBrush(_activeAccentBrush);
        }
    }

    private void EnsureLibraryActionsLoaded()
    {
        if (_libraryActionsLoaded) return;
        if (LibraryActionsPanel is not null)
        {
            _libraryActionsLoaded = true;
            LibraryNewPlaylistLabel.Text = L10n.Get("new_playlist");
            RebuildLibrarySortUi();
            ApplyPersonalizationAccent();
        }
    }

    private void HideAllSubBars()
    {
        if (_searchFilterBarLoaded && SearchFilterBar is not null)
            SearchFilterBar.Visibility = Visibility.Collapsed;
        if (_librarySubBarLoaded && LibrarySubBar is not null)
            LibrarySubBar.Visibility = Visibility.Collapsed;
        if (_libraryActionsLoaded && LibraryActionsPanel is not null)
        {
            LibraryActionsPanel.Visibility = Visibility.Collapsed;
            LibraryNewPlaylistButton.Visibility = Visibility.Collapsed;
        }
    }

    private void EnsureMiniPlayerLoaded()
    {
        if (_miniPlayerLoaded) return;
        _miniView = new MiniPlayerOverlayView();
        Grid.SetRowSpan(_miniView, 3);
        Grid.SetColumnSpan(_miniView, 3);
        Canvas.SetZIndex(_miniView, 95);
        RootGrid.Children.Add(_miniView);
        _miniPlayerLoaded = true;

        MiniPlayerOverlay.PointerPressed += MiniPlayerOverlay_PointerPressed;
        MiniPlayerOverlay.PointerMoved += MiniPlayerOverlay_PointerMoved;
        MiniPlayerOverlay.PointerReleased += MiniPlayerOverlay_PointerReleased;
        MiniPlayerOverlay.PointerCaptureLost += MiniPlayerOverlay_PointerCaptureLost;
        MiniTabPlayerBtn.Click += MiniTabPlayerBtn_Click;
        MiniTabLyricsBtn.Click += MiniTabLyricsBtn_Click;
        MiniTabQueueBtn.Click += MiniTabQueueBtn_Click;
        MiniLikeButton.Click += LikeButton_Click;
        MiniExpandButton.Click += MiniExpandButton_Click;
        MiniSeekSlider.ValueChanged += MiniSeekSlider_ValueChanged;
        _miniView.MiniPrevButton.Click += PrevButton_Click;
        MiniPlayPauseButton.Click += PlayPauseButton_Click;
        _miniView.MiniNextButton.Click += NextButton_Click;

        MiniSeekSlider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(MiniSeekSlider_PointerPressed), true);
        MiniSeekSlider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(MiniSeekSlider_PointerReleased), true);
        MiniSeekSlider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(MiniSeekSlider_PointerCaptureLost), true);

        ToolTipService.SetToolTip(MiniExpandButton, L10n.Get("exit_mini_player"));
        MiniTabPlayerLabel.Text = L10n.Get("player");
        MiniTabLyricsLabel.Text = L10n.Get("lyrics");
        MiniTabQueueLabel.Text = L10n.Get("queue");
        if (_currentTrack is null)
        {
            MiniTitleText.Text = L10n.Get("not_playing");
            MiniArtistText.Text = L10n.Get("select_song");
            MiniCompactTitleText.Text = L10n.Get("not_playing");
            MiniCompactArtistText.Text = L10n.Get("select_song");
        }
        UpdateLikeButtonState();
        UpdateTransportUi(_playbackStatus, _currentQualityLabel, null);
        ApplyPersonalizationAccent();
        ApplyCoverStyleVisuals();
    }

    private void EnsureFullScreenLoaded()
    {
        if (_fullScreenLoaded) return;
        _fsView = new FullScreenOverlayView();
        Grid.SetRowSpan(_fsView, 3);
        Grid.SetColumnSpan(_fsView, 3);
        Canvas.SetZIndex(_fsView, 100);
        RootGrid.Children.Add(_fsView);
        _fullScreenLoaded = true;

        FsSleepTimerButton.Click += SleepTimerButton_Click;
        FsLyricsToggleButton.Click += FsLyricsToggleButton_Click;
        FsQueueToggleButton.Click += FsQueueToggleButton_Click;
        FsExitButton.Click += FsExitButton_Click;
        FsLikeButton.Click += LikeButton_Click;
        FsAddPlaylistButton.Click += AddCurrentToPlaylistButton_Click;
        FsStartRadioButton.Click += StartCurrentRadioButton_Click;
        FsShareButton.Click += ShareButton_Click;
        FsSeekSlider.ValueChanged += FsSeekSlider_ValueChanged;
        FsShuffleButton.Click += ShuffleButton_Click;
        _fsView.FsPrevButton.Click += PrevButton_Click;
        FsPlayPauseButton.Click += PlayPauseButton_Click;
        _fsView.FsNextButton.Click += NextButton_Click;
        FsRepeatButton.Click += RepeatButton_Click;
        _fsView.FsMuteButton.Click += MuteButton_Click;
        FsVolumeSlider.ValueChanged += FsVolumeSlider_ValueChanged;

        FsSeekSlider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(FsSeekSlider_PointerPressed), true);
        FsSeekSlider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(FsSeekSlider_PointerReleased), true);
        FsSeekSlider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(FsSeekSlider_PointerCaptureLost), true);

        ToolTipService.SetToolTip(FsSleepTimerButton, L10n.Get("sleep_timer"));
        ToolTipService.SetToolTip(FsAddPlaylistButton, L10n.Get("ctx_add_playlist"));
        ToolTipService.SetToolTip(FsStartRadioButton, L10n.Get("ctx_start_radio"));
        ToolTipService.SetToolTip(FsShareButton, L10n.Get("share"));
        ToolTipService.SetToolTip(FsExitButton, L10n.Get("exit_fullscreen"));
        FsLyricsToggleLabel.Text = L10n.Get("lyrics");
        FsQueueToggleLabel.Text = L10n.Get("queue");

        UpdateLikeButtonState();
        UpdateSleepTimerUi();
        UpdateTransportUi(_playbackStatus, _currentQualityLabel, null);
        ApplyPersonalizationAccent();
        ApplyCoverStyleVisuals();
    }

    private sealed record StartupPrefetchResult(
        AppSettingsDto Settings,
        AccountInfoDto Account,
        SavedPlaybackStateDto? SavedPlayback,
        List<ShelfDto>? CachedHome,
        long CachedHomeSavedAtUtc);

    private static Task<StartupPrefetchResult?>? _startupPrefetchTask;
    private static Task<PersonalizationState>? _startupPersonalizationTask;

    /// Kicks off Rust core initialization, settings/account/personalization load, playback state restore,
    /// and Home disk cache read on background threads BEFORE MainWindow XAML is parsed!
    public static void BeginStartupPrefetch()
    {
        _startupPersonalizationTask ??= Task.Run(() => PersonalizationStore.Load());
        if (_startupPrefetchTask is not null) return;
        _startupPrefetchTask = Task.Run<StartupPrefetchResult?>(() =>
        {
            try
            {
                CoreBridge.Init();

                var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                var settingsFile = Path.Combine(localAppData, "Sonor", "Sonor", "data", "settings.json");
                var legacySettingsFile = Path.Combine(localAppData, "Sonor", "settings.json");
                bool isFirstLaunch = !File.Exists(settingsFile) && !File.Exists(legacySettingsFile);
                var loadedSettings = CoreBridge.GetSettings();
                if (isFirstLaunch)
                {
                    var detected = L10n.DetectSystemLanguage();
                    loadedSettings = CoreBridge.SaveSettings(loadedSettings with { Language = detected });
                }

                var loadedAccount = CoreBridge.GetAccount();
                var savedPlayback = PlaybackStateStore.Load();
                var cachedHome = HomeCacheStore.LoadWithTimestamp(loadedSettings.Language, loadedAccount.SignedIn);

                return new StartupPrefetchResult(
                    loadedSettings,
                    loadedAccount,
                    savedPlayback,
                    cachedHome?.Shelves,
                    cachedHome?.SavedAtUtc ?? 0);
            }
            catch (Exception ex)
            {
                AudioQualityHelper.LogDiagnostic($"Startup prefetch error: {ex}");
                return null;
            }
        });
    }

    private void ScheduleStartupAggressiveTrim(int delayMs = 1800)
    {
        if (_isWindowClosed) return;
        long gen = System.Threading.Interlocked.Increment(ref _postRenderTrimGen);
        _ = Task.Run(async () =>
        {
            await Task.Delay(delayMs);
            if (!_isWindowClosed && System.Threading.Interlocked.Read(ref _postRenderTrimGen) == gen)
                MemoryHelper.TrimMemory(aggressive: _isWindowHiddenOrMinimized, trimWorkingSet: true);
        });
    }

    /// Debounced idle memory hygiene: after browsing settles for 12s, trims cold pages without jank
    /// so long multi-page sessions stay ultra-lean (~5-30 MB Task Manager PrivWS).
    private void ScheduleIdleMemoryTrim(int delayMs = 12000)
    {
        if (_isWindowClosed || !_initialized) return;
        long gen = System.Threading.Interlocked.Increment(ref _idleTrimGen);
        _ = Task.Run(async () =>
        {
            await Task.Delay(delayMs);
            if (!_isWindowClosed && System.Threading.Interlocked.Read(ref _idleTrimGen) == gen)
                MemoryHelper.TrimMemory(aggressive: _isWindowHiddenOrMinimized, trimWorkingSet: true);
        });
    }

    private void SaveSettingsBackground(AppSettingsDto next)
    {
        _settings = next;
        _ = Task.Run(() =>
        {
            try { CoreBridge.SaveSettings(next); } catch { }
        });
    }

    private const int SW_HIDE = 0;
    private const int SW_SHOW = 5;
    private const int SW_RESTORE = 9;

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadImage(IntPtr hInst, string lpszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private void ApplyNativeWindowIcon(IntPtr hwnd, string iconPath)
    {
        const uint IMAGE_ICON = 1;
        const uint LR_LOADFROMFILE = 0x0010;
        const uint WM_SETICON = 0x0080;
        try
        {
            var hBig = LoadImage(IntPtr.Zero, iconPath, IMAGE_ICON, 256, 256, LR_LOADFROMFILE);
            var hSmall = LoadImage(IntPtr.Zero, iconPath, IMAGE_ICON, 32, 32, LR_LOADFROMFILE);
            if (hBig != IntPtr.Zero)
            {
                _hIconBig = hBig;
                SendMessage(hwnd, WM_SETICON, (IntPtr)1, hBig);
            }
            if (hSmall != IntPtr.Zero)
            {
                _hIconSmall = hSmall;
                SendMessage(hwnd, WM_SETICON, IntPtr.Zero, hSmall);
            }
        }
        catch { }
    }

    public MainWindow()
    {
        this.InitializeComponent();

        // 0. Build native full-width sliding FluentTabBars
        ModeCoverItem = PlayerModeBar.AddTab("Player", "\uE93C", isSelected: true);
        ModeLyricsItem = PlayerModeBar.AddTab("Lyrics", "\uE8D2");
        ModeLyricsItem.IsVisible = false;
        ModeQueueItem = PlayerModeBar.AddTab("Queue", "\uE90B");
        PlayerModeBar.SelectionChanged += PlayerModeBar_SelectionChanged;
        PlayerModeBar.ItemReselected += PlayerModeBar_ItemReselected;

        NavHomeItem = MainNavBar.AddTab("Home", "\uE80F", isSelected: true);
        NavExploreItem = MainNavBar.AddTab("Explore", "\uE774");
        NavLibraryItem = MainNavBar.AddTab("Library", "\uE8F1");
        MainNavBar.SelectionChanged += MainNavBar_SelectionChanged;
        MainNavBar.ItemReselected += MainNavBar_ItemReselected;

        // 1. Authentic Windows 11 Mica Base (matches Windows 11 Settings!) + Integrated Tall TitleBar + DPI-Aware Window Size + App Icon
        SystemBackdrop = new MicaBackdrop { Kind = MicaKind.Base };
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarDragRegion);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        var mainHwnd = WindowNative.GetWindowHandle(this);
        _mainHwnd = mainHwnd;
        uint winDpi = GetDpiForWindow(mainHwnd);
        double dpiScale = winDpi > 0 ? winDpi / 96.0 : 1.0;
        var workArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        int initWinW = Math.Min((int)Math.Round(1340 * dpiScale), (int)(workArea.Width * 0.92));
        int initWinH = Math.Min((int)Math.Round(840 * dpiScale), (int)(workArea.Height * 0.92));
        AppWindow.Resize(new SizeInt32(Math.Max(640, initWinW), Math.Max(520, initWinH)));
        try
        {
            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.PreferredMinimumWidth = (int)Math.Round(420 * dpiScale);
                presenter.PreferredMinimumHeight = (int)Math.Round(580 * dpiScale);
            }
        }
        catch { }
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Sonor.ico");
        if (File.Exists(iconPath))
        {
            AppWindow.SetIcon(iconPath);
        }

        // 2. Ultra-fast minimal shell setup so Activate() paints frame 1 immediately (<100ms)!
        //    Rust core init, disk I/O, SMTC, SystemTrayIcon, WheelScrollRouter, Discord RPC & StoreContext all run post-first-frame.
        SidebarColumn.Width = new GridLength(392.0);
        UpdateResponsiveCoverSize(392.0);
        InitPersonalization();
        RootGrid.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(RootGrid_GlobalPointerPressed), handledEventsToo: true);

        _queue.CollectionChanged += (_, _) =>
        {
            if (!_suppressQueueSync)
                SyncQueueIndexAndRender();
        };

        SeekSlider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(SeekSlider_PointerPressed), true);
        SeekSlider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(SeekSlider_PointerReleased), true);
        SeekSlider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(SeekSlider_PointerCaptureLost), true);

        // On-demand playback/lyrics timer: stays STOPPED (0.0% CPU) while idle/paused!
        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _pollTimer.Tick += PollTimer_Tick;

        Activated += (_, _) =>
        {
            if (_isWindowHiddenOrMinimized)
                OnWindowVisibilityChanged(isHiddenOrMinimized: false);
            _wheelRouter?.AttachToWindowTree();
        };
        if (Content is FrameworkElement rootFe)
        {
            rootFe.Loaded += (_, _) =>
            {
                SyncTitleBarTheme();
                _wheelRouter ??= new WheelScrollRouter(mainHwnd, () => Content);
                _wheelRouter.AttachToWindowTree();
                UpdateTitleBarPassthroughRegions();
                MainContentScroll.Focus(FocusState.Programmatic);
                StartDeferredPostFrameInit(mainHwnd, iconPath);
            };
        }

        // Set horizontal resize cursor on splitter
        try
        {
            var prop = typeof(UIElement).GetProperty("ProtectedCursor",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            prop?.SetValue(SidebarSplitter, InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast));
        }
        catch { }

        _initialized = true;

        // Paint Home skeleton on frame 1 ONLY on cold/first launches with no local Home cache on disk
        // (avoids building & immediately discarding 70+ skeleton XAML nodes before Activate() on warm launches!)
        bool hasDiskHomeCache = _startupPrefetchTask is { IsCompletedSuccessfully: true, Result.CachedHome.Count: > 0 }
            || File.Exists(HomeCacheStore.DefaultFilePath);
        if (!hasDiskHomeCache)
            ShowPageSkeleton();

        AppWindow.Closing += MainWindow_Closing;
        AppWindow.Changed += (_, args) =>
        {
            if (args.DidPresenterChange && AppWindow.Presenter is OverlappedPresenter p)
            {
                bool minimized = p.State == OverlappedPresenterState.Minimized;
                OnWindowVisibilityChanged(minimized);
                if (minimized)
                    MemoryHelper.TrimMemory(aggressive: true);
            }
        };
        Closed += (_, _) => ShutdownApplication();
    }

    /// Runs ALL heavy startup work (Rust core FFI, settings/account/session disk I/O, SMTC, Tray icon,
    /// AUMID window property store, Discord RPC) strictly AFTER the first frame is painted on screen!
    private void StartDeferredPostFrameInit(IntPtr mainHwnd, string iconPath)
    {
        if (_postFrameInitStarted || _isWindowClosed) return;
        _postFrameInitStarted = true;

        // 1. Consume the parallel startup prefetch (already running since App.OnLaunched!)
        BeginStartupPrefetch();
        _ = Task.Run(async () =>
        {
            try
            {
                var prefetched = await _startupPrefetchTask!;
                if (prefetched is null || _isWindowClosed) return;

                var loadedSettings = prefetched.Settings;
                var loadedAccount = prefetched.Account;
                var savedPlayback = prefetched.SavedPlayback;
                var cachedHome = prefetched.CachedHome;
                long cachedHomeSavedAt = prefetched.CachedHomeSavedAtUtc;

                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_isWindowClosed) return;
                    try
                    {
                        _settings = loadedSettings;
                        L10n.Lang = _settings.Language;

                        var initW = Math.Clamp(_settings.SidebarWidth > 100 ? _settings.SidebarWidth : 392.0, 320.0, 660.0);
                        if (Math.Abs(SidebarColumn.Width.Value - initW) > 1.0 && !_isCompactMode && !_isMiniPlayer)
                        {
                            SidebarColumn.Width = new GridLength(initW);
                            UpdateResponsiveCoverSize(initW);
                        }

                        ApplyLocalization();
                        _account = loadedAccount;
                        UpdateAccountUi();

                        // Restore queue, active track & listening history BEFORE loading Home so taste signals apply immediately!
                        RestoreSavedPlaybackState(savedPlayback);
                        ApplyResponsiveLayout(_windowWidth > 100 ? _windowWidth : 1280.0);

                        if (cachedHome is { Count: > 0 })
                        {
                            // Instant-Open Stale-While-Revalidate: paint full Home immediately (<100ms), refresh silently in background!
                            _homeCache = cachedHome;
                            _navHistory.ResetToRoot(NavHistoryEntry.Home());
                            _activePage = "home";
                            SetPageHeaderTitle(L10n.Get("home"), PageTransitionKind.None);
                            SyncBackButtonVisibility();
                            ClearMainContent();
                            SetLoadingState(false);
                            RenderShelves(cachedHome);
                            ScheduleStartupAggressiveTrim(1800);
                            bool cacheIsFresh = cachedHomeSavedAt > 0
                                && (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - cachedHomeSavedAt) < 1200; // < 20 min
                            _ = RefreshHomeInBackgroundAsync(_pageNavigationGen, skipLiveRedrawIfFresh: cacheIsFresh);
                        }
                        else
                        {
                            _ = LoadHomeAsync();
                        }

                        // Configure Discord RPC lazily after playback state & UI are ready
                        _discordRpc.Configure(_settings.DiscordRpc, _settings.DiscordClientId);
                    }
                    catch (Exception ex)
                    {
                        AudioQualityHelper.LogDiagnostic($"Post-frame UI hydrate error: {ex.Message}");
                    }
                });
            }
            catch (Exception ex)
            {
                AudioQualityHelper.LogDiagnostic($"Background core startup error: {ex}");
            }
        });

        // 2. Low-priority UI thread: native icon, SMTC, System Tray Icon, and Window AUMID after first paint settles
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_isWindowClosed) return;
            try
            {
                if (File.Exists(iconPath))
                    ApplyNativeWindowIcon(mainHwnd, iconPath);
                AppIdentity.ApplyWindowIdentity(mainHwnd, iconPath);
                InitializeSmtc();
                if (_currentTrack is not null)
                {
                    UpdateSmtcMetadata(_currentTrack);
                    UpdateSmtcStatus(_playbackStatus == "playing" ? "playing" : "paused");
                }

                _trayIcon = new SystemTrayIcon(
                    mainHwnd,
                    iconPath,
                    getMenuState: () => new TrayMenuState(_currentTrack is not null, _playbackStatus == "playing"),
                    onOpen: () => DispatcherQueue.TryEnqueue(RestoreFromTray),
                    onPlayPause: () => DispatcherQueue.TryEnqueue(TogglePlayPauseFromTray),
                    onPrev: () => DispatcherQueue.TryEnqueue(PlayPrevTrack),
                    onNext: () => DispatcherQueue.TryEnqueue(PlayNextTrack),
                    onExit: () => DispatcherQueue.TryEnqueue(ExitApplication),
                    minWidthDip: 420,
                    minHeightDip: 580);

                if (_currentTrack is not null)
                {
                    var artistLinks = GetArtistLinks(_currentTrack);
                    string artistDisplay = artistLinks.Count > 0
                        ? string.Join(", ", artistLinks.Select(a => a.Name))
                        : (_currentTrack.Artist ?? string.Empty);
                    _trayIcon.UpdateTooltip(_currentTrack.Title, artistDisplay);
                }
            }
            catch (Exception ex)
            {
                AudioQualityHelper.LogDiagnostic($"Deferred tray/SMTC init error: {ex.Message}");
            }
        });

        // 3. Fallback working-set trim in case Home is slow or offline
        _ = Task.Run(async () =>
        {
            await Task.Delay(5500);
            if (!_isWindowClosed)
                MemoryHelper.TrimMemory(aggressive: true);
        });
    }

    private void OnWindowVisibilityChanged(bool isHiddenOrMinimized)
    {
        if (_isWindowHiddenOrMinimized == isHiddenOrMinimized) return;
        _isWindowHiddenOrMinimized = isHiddenOrMinimized;

        if (isHiddenOrMinimized)
        {
            // Pause purely cosmetic UI animations and evict preserved off-screen page trees while hidden/minimized!
            foreach (var row in _renderedTrackRows)
            {
                try { row.EqualizerStoryboard?.Stop(); } catch { }
            }
            try { _activeSkeletonStoryboard?.Pause(); } catch { }
            InvalidateAllPreservedVisualTrees();
        }
        else
        {
            try { _activeSkeletonStoryboard?.Resume(); } catch { }
            UpdateRenderedTrackRowsNowPlaying();

            // Immediately sync visual progress/lyrics on restore
            if (_playbackStatus == "playing")
                SyncVisiblePlaybackPositionOnce();
        }

        SyncPollTimerState();
    }

    /// Adaptive timer controller:
    /// - Idle / paused / stopped with no sleep timer -> STOPPED (0.0% CPU, 0 FFI calls!)
    /// - Hidden or minimized while playing (Premium push, no sleep timer) -> STOPPED (push ended event works with 0 timer!)
    /// - Hidden or minimized while playing (Rust WASAPI or sleep timer) -> 1 Hz (only checks track_ended & sleep timer; 0 XAML churn!)
    /// - Visible while playing / loading / sleep timer -> 10 Hz smooth slider & synced lyrics!
    private void SyncPollTimerState()
    {
        if (_pollTimer is null || _isWindowClosed) return;

        bool activePlayback = _playbackStatus is "playing" or "loading";
        bool sleepActive = _sleepTimer.IsActive;

        if (!activePlayback && !sleepActive)
        {
            if (_pollTimer.IsEnabled)
                _pollTimer.Stop();
            return;
        }

        if (_isWindowHiddenOrMinimized)
        {
            if (_usePremiumWebAudio && !sleepActive)
            {
                if (_pollTimer.IsEnabled)
                    _pollTimer.Stop();
                return;
            }
            var slowInterval = TimeSpan.FromMilliseconds(1000);
            if (_pollTimer.Interval != slowInterval)
                _pollTimer.Interval = slowInterval;
            if (!_pollTimer.IsEnabled)
                _pollTimer.Start();
            return;
        }

        var fastInterval = TimeSpan.FromMilliseconds(100);
        if (_pollTimer.Interval != fastInterval)
            _pollTimer.Interval = fastInterval;
        if (!_pollTimer.IsEnabled)
            _pollTimer.Start();
    }

    private void SyncVisiblePlaybackPositionOnce()
    {
        try
        {
            double pos = GetCurrentLyricPositionSecs();
            bool trackEnded = false;
            if (!_usePremiumWebAudio && _currentTrack is not null)
            {
                var snap = CoreBridge.GetPlaybackState();
                pos = snap.PositionSecs;
                trackEnded = snap.TrackEnded;

                if (snap.Status != _playbackStatus && !(_nativePlayInFlight && snap.Status is "stopped" or "paused"))
                {
                    _playbackStatus = snap.Status;
                    var qLabel = snap.BitrateKbps > 0 ? $"AAC {snap.BitrateKbps} kbps" : "";
                    UpdateTransportUi(_playbackStatus, qLabel, snap.Error);
                    UpdateSmtcStatus(_playbackStatus);
                }
                if (snap.DurationSecs > 0.5)
                {
                    _durationSecs = snap.DurationSecs;
                    _lastDisplayedDuration = _durationSecs;
                    var durTxt = FormatTime(_durationSecs);
                    if (!_isDraggingSeek)
                    {
                        SeekSlider.Maximum = _durationSecs;
                        TotalTimeText.Text = durTxt;
                    }
                    if (_isFullScreen && _fullScreenLoaded && !_isDraggingFsSeek)
                    {
                        _syncingFsSliders = true;
                        FsSeekSlider.Maximum = _durationSecs;
                        FsTotalTimeText.Text = durTxt;
                        _syncingFsSliders = false;
                    }
                    if (_isMiniPlayer && _miniPlayerLoaded && !_isDraggingMiniSeek)
                    {
                        _syncingMiniSlider = true;
                        MiniSeekSlider.Maximum = _durationSecs;
                        MiniTotalTimeText.Text = durTxt;
                        _syncingMiniSlider = false;
                    }
                }
            }

            double clamped = Math.Clamp(pos, 0, Math.Max(1, _durationSecs));
            var posTxt = FormatTime(clamped);
            _lastDisplayedSecond = (int)Math.Floor(clamped);

            if (!_isDraggingSeek)
            {
                SeekSlider.Value = clamped;
                CurrentTimeText.Text = posTxt;
                if (_compactPlayerBarLoaded && CompactProgressBar is not null)
                    CompactProgressBar.Value = _durationSecs > 0 ? (clamped / _durationSecs) * 100.0 : 0;
            }
            if (_isFullScreen && _fullScreenLoaded && !_isDraggingFsSeek)
            {
                _syncingFsSliders = true;
                FsSeekSlider.Value = clamped;
                FsCurrentTimeText.Text = posTxt;
                _syncingFsSliders = false;
            }
            if (_isMiniPlayer && _miniPlayerLoaded && !_isDraggingMiniSeek)
            {
                _syncingMiniSlider = true;
                MiniSeekSlider.Value = clamped;
                MiniCurrentTimeText.Text = posTxt;
                _syncingMiniSlider = false;
            }
            if (_syncedLines.Count > 0 && !_isDraggingSeek)
                UpdateActiveLyricLine(clamped, forceScroll: true);

            if (trackEnded)
                HandleTrackEnded();
        }
        catch { }
    }

    // ==================== WINDOWS 11 SYSTEM TRAY & CLOSE LIFECYCLE ====================
    private void MainWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        // Always cancel WinUI's default close first so WinUI NEVER tears down the XAML
        // visual tree while the Win32 HWND is still visible (prevents the white-screen flash!).
        args.Cancel = true;

        if (TrayHelper.ShouldHideToTray(_settings.CloseToTray, _isExplicitExit))
        {
            HideToTray();
            return;
        }

        ShutdownApplication();
    }

    private void HideToTray()
    {
        try
        {
            OnWindowVisibilityChanged(isHiddenOrMinimized: true);
            InvalidateAllPreservedVisualTrees();
            if (_mainHwnd != IntPtr.Zero)
                ShowWindow(_mainHwnd, SW_HIDE);
            AppWindow.Hide();
            MemoryHelper.TrimMemory(aggressive: true);
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"HideToTray error: {ex.Message}");
        }
    }

    private void RestoreFromTray()
    {
        try
        {
            AppWindow.Show();
            if (_mainHwnd != IntPtr.Zero)
            {
                ShowWindow(_mainHwnd, IsIconic(_mainHwnd) ? SW_RESTORE : SW_SHOW);
                SetForegroundWindow(_mainHwnd);
            }
            Activate();
            OnWindowVisibilityChanged(isHiddenOrMinimized: false);
            _wheelRouter?.AttachToWindowTree();
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"RestoreFromTray error: {ex.Message}");
        }
    }

    private void TogglePlayPauseFromTray()
    {
        if (_playbackStatus == "playing") PauseCurrent();
        else if (_playbackStatus == "paused") ResumeCurrent();
        else if (_currentTrack is not null) _ = PlayTrackAsync(_currentTrack, resetQueue: false, startSecs: _restoredPendingSeekSecs, isResume: true);
    }

    private void ExitApplication()
    {
        _isExplicitExit = true;
        ShutdownApplication();
    }

    private void SavePlaybackSession(bool immediate = false)
    {
        try
        {
            double pos = _currentTrack is not null ? Math.Max(0, SeekSlider.Value) : 0;
            if (_playbackStatus == "stopped" && _restoredPendingSeekSecs > 0 && pos <= 0.1)
                pos = _restoredPendingSeekSecs;

            var snapshot = new SavedPlaybackStateDto(
                _queue.ToList(),
                _queueIndex,
                _currentTrack,
                pos,
                _durationSecs,
                _volume,
                _isMuted,
                _shuffle,
                _repeatMode,
                _recentlyPlayedMap.Count > 0 ? new Dictionary<string, long>(_recentlyPlayedMap) : null,
                _librarySortMode,
                _recentTracks.Count > 0 ? _recentTracks.Take(PlaybackStateStore.MaxPersistedRecentTracks).ToList() : null);
            _lastStateSaveAt = DateTime.UtcNow;

            if (immediate)
            {
                var oldCts = _sessionSaveCts;
                _sessionSaveCts = null;
                try { oldCts?.Cancel(); oldCts?.Dispose(); } catch { }
                lock (_sessionSaveLock)
                {
                    PlaybackStateStore.Save(snapshot);
                }
                return;
            }

            // Debounced background write so rapid Pause/Play/Seek clicks NEVER stall the UI thread!
            var prevCts = _sessionSaveCts;
            try { prevCts?.Cancel(); prevCts?.Dispose(); } catch { }
            var cts = new CancellationTokenSource();
            _sessionSaveCts = cts;
            var token = cts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(250, token);
                    if (token.IsCancellationRequested) return;
                    lock (_sessionSaveLock)
                    {
                        PlaybackStateStore.Save(snapshot);
                    }
                }
                catch (TaskCanceledException) { }
                catch (ObjectDisposedException) { }
                catch { }
            });
        }
        catch { }
    }

    private void RecordRecentlyPlayedKey(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        _recentlyPlayedMap[id] = ts;
        if (id.StartsWith("VL", StringComparison.OrdinalIgnoreCase) && id.Length > 2)
            _recentlyPlayedMap[id[2..]] = ts;
    }

    private long GetRecentlyPlayedTimestamp(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return 0;
        if (_recentlyPlayedMap.TryGetValue(id, out long ts)) return ts;
        if (id.StartsWith("VL", StringComparison.OrdinalIgnoreCase) && id.Length > 2 && _recentlyPlayedMap.TryGetValue(id[2..], out long normTs))
            return normTs;
        return 0;
    }

    private void RestoreSavedPlaybackState(SavedPlaybackStateDto? preloaded = null)
    {
        try
        {
            var saved = preloaded ?? PlaybackStateStore.Load();
            if (saved is null) return;

            if (saved.RecentlyPlayed is not null)
            {
                _recentlyPlayedMap.Clear();
                foreach (var kv in saved.RecentlyPlayed)
                    _recentlyPlayedMap[kv.Key] = kv.Value;
            }
            _recentTracks.Clear();
            if (saved.RecentTracks is { Count: > 0 })
            {
                foreach (var t in saved.RecentTracks.Take(PlaybackStateStore.MaxPersistedRecentTracks))
                    _recentTracks.Add(t);
            }
            else
            {
                var seededRecent = new HashSet<string>(StringComparer.Ordinal);
                if (saved.CurrentTrack is not null && !string.IsNullOrWhiteSpace(saved.CurrentTrack.VideoId)
                    && seededRecent.Add(saved.CurrentTrack.VideoId))
                {
                    _recentTracks.Add(saved.CurrentTrack);
                }
                foreach (var qt in saved.Queue.Take(10))
                {
                    if (!string.IsNullOrWhiteSpace(qt.VideoId) && seededRecent.Add(qt.VideoId))
                        _recentTracks.Add(qt);
                }
            }
            if (saved.LibrarySort is "recently_played" or "az" or "za" or "recently_saved")
            {
                _librarySortMode = saved.LibrarySort;
                RebuildLibrarySortUi();
            }

            // 1. Restore volume & mute (guarded so setting VolumeSlider.Value never clobbers restored _isMuted!)
            _volume = Math.Clamp(saved.Volume, 0, 100);
            _isMuted = saved.IsMuted;
            _syncingVolumeSlider = true;
            try
            {
                VolumeSlider.Value = _volume;
            }
            finally
            {
                _syncingVolumeSlider = false;
            }
            VolumePercentText.Text = _isMuted ? "0%" : $"{(int)Math.Round(_volume)}%";
            VolumeIcon.Glyph = _isMuted ? "\uE74F" : "\uE767";
            CoreBridge.SetVolume(_isMuted ? 0f : (float)(_volume / 100.0));

            // 2. Restore shuffle & repeat
            _shuffle = saved.Shuffle;
            ShuffleButton.IsChecked = _shuffle;
            _repeatMode = saved.RepeatMode is >= 0 and <= 2 ? saved.RepeatMode : 0;
            RepeatButton.IsChecked = _repeatMode > 0;
            RepeatIcon.Glyph = _repeatMode == 2 ? "\uE8ED" : "\uE8EE";
            UpdateRepeatTooltip();

            // 3. Restore queue & active track in paused/ready state at the exact saved second
            if (saved.Queue.Count > 0)
            {
                _suppressQueueSync = true;
                try
                {
                    _queue.Clear();
                    foreach (var t in saved.Queue)
                        _queue.Add(t);
                }
                finally
                {
                    _suppressQueueSync = false;
                }
            }

            if (saved.CurrentTrack is not null)
            {
                var track = saved.CurrentTrack;
                _currentTrack = track;
                _queueIndex = saved.QueueIndex;
                _durationSecs = saved.DurationSecs > 0 ? saved.DurationSecs : (track.DurationSecs > 0 ? track.DurationSecs : 1);
                double pos = Math.Clamp(saved.PositionSecs, 0, Math.Max(0, _durationSecs - 1));
                _restoredPendingSeekSecs = pos;
                _playbackStatus = "stopped";

                TrackTitleText.Text = track.Title ?? "";
                PopulateTrackArtistsPanel(track);
                if (_compactPlayerBarLoaded)
                {
                    CompactTitleText.Text = track.Title ?? "";
                    CompactArtistText.Text = track.Artist ?? "";
                }
                if (_lyricsStageLoaded)
                {
                    LyricsMiniTitle.Text = track.Title ?? "";
                    LyricsMiniArtist.Text = track.Artist ?? "";
                }

                SeekSlider.Maximum = Math.Max(1, _durationSecs);
                SeekSlider.Value = pos;
                CurrentTimeText.Text = FormatTime(pos);
                TotalTimeText.Text = !string.IsNullOrEmpty(track.DurationText) ? track.DurationText : FormatTime(_durationSecs);
                if (_compactPlayerBarLoaded)
                    CompactProgressBar.Value = _durationSecs > 0 ? (pos / _durationSecs) * 100.0 : 0;

                var coverUrl = !string.IsNullOrEmpty(track.HighResThumbnailUrl)
                    ? track.HighResThumbnailUrl
                    : track.ThumbnailUrl;
                if (Uri.TryCreate(coverUrl, UriKind.Absolute, out var coverUri))
                {
                    var bmp = MemoryHelper.CreateBoundedBitmap(coverUri, 280);
                    CoverImage.Source = bmp;
                    CoverPlaceholderIcon.Visibility = Visibility.Collapsed;
                    if (_lyricsStageLoaded)
                        LyricsMiniCover.Source = bmp;
                    if (_compactPlayerBarLoaded)
                    {
                        CompactCoverImage.Source = bmp;
                        CompactCoverPlaceholder.Visibility = Visibility.Collapsed;
                    }
                }

                UpdateSmtcMetadata(track);
                UpdateSmtcStatus("paused");
                UpdateSmtcTimeline(pos, _durationSecs, force: true);
                UpdateLikeButtonState();
                ApplyCoverStyleVisuals();
                UpdateAmbientColorFromCoverUrl(coverUrl);
                SyncQueueIndexAndRender();
                SyncBottomBarFullState();
                _ = LoadLyricsForTrackAsync(track, _playGeneration);
            }
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"RestoreSavedPlaybackState error: {ex.Message}");
        }
    }

    private void ShutdownApplication()
    {
        if (_shuttingDown) return;
        _shuttingDown = true;
        _isWindowClosed = true;
        _isExplicitExit = true;
        _sleepTimerFadeGen++;

        // Persist queue, active song, exact second, and volume synchronously before hiding/exiting!
        SavePlaybackSession(immediate: true);

        // Hide the native HWND immediately BEFORE tearing down XAML/Mica or stopping audio
        // so the window vanishes cleanly in a single frame with ZERO white flash.
        try
        {
            if (_mainHwnd != IntPtr.Zero)
                ShowWindow(_mainHwnd, SW_HIDE);
            AppWindow.Hide();
        }
        catch { }

        _pollTimer.Stop();
        try { _trayIcon?.Dispose(); } catch { }
        _trayIcon = null;
        if (_hIconBig != IntPtr.Zero) { try { DestroyIcon(_hIconBig); } catch { } _hIconBig = IntPtr.Zero; }
        if (_hIconSmall != IntPtr.Zero) { try { DestroyIcon(_hIconSmall); } catch { } _hIconSmall = IntPtr.Zero; }
        try { _discordRpc.Dispose(); } catch { }
        try { _smtcMediaPlayer?.Dispose(); } catch { }
        _smtcMediaPlayer = null;
        try { _wheelRouter?.Dispose(); } catch { }
        try { CoreBridge.Stop(); } catch { }
        try { _signInWindow?.Close(); } catch { }
        try { _premiumWindow?.Close(); } catch { }
        Environment.Exit(0);
    }

    // ==================== RESPONSIVE BREAKPOINTS (WIDE / MEDIUM / COMPACT) & SPLITTER ====================
    private void RootGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_initialized || e.NewSize.Width <= 0) return;
        if (_isMiniPlayer)
        {
            UpdateMiniPlayerResponsiveLayout(e.NewSize.Width, e.NewSize.Height);
            _wheelRouter?.AttachToWindowTree();
            return;
        }
        _wheelRouter?.AttachToWindowTree();
        if (_isFullScreen)
        {
            UpdateFullScreenCoverSize();
            return;
        }
        _windowWidth = e.NewSize.Width;
        _windowHeight = e.NewSize.Height;
        ApplyResponsiveLayout(_windowWidth);
    }

    private Thickness GetTitleBarPaddingWithCaptionInsets()
    {
        double scale = RootGrid.XamlRoot?.RasterizationScale is > 0.1 and double s ? s : 1.0;
        double leftInset = 0;
        double rightInset = 136.0;
        try
        {
            if (AppWindow is not null && AppWindowTitleBar.IsCustomizationSupported())
            {
                double li = AppWindow.TitleBar.LeftInset / scale;
                double ri = AppWindow.TitleBar.RightInset / scale;
                if (li > 1.0 || ri > 1.0)
                {
                    leftInset = li;
                    rightInset = ri;
                }
            }
        }
        catch { }

        // In RTL (Arabic), XAML mirrors Thickness.Left and Thickness.Right visually.
        // Swapping left/right insets when RTL ensures physical OS caption buttons on the right
        // NEVER collide with CompactClosePlayerButton or TopRightActionsPanel!
        return L10n.IsRtl()
            ? new Thickness(12 + rightInset, 0, 12 + leftInset, 0)
            : new Thickness(12 + leftInset, 0, 12 + rightInset, 0);
    }

    private void ApplyResponsiveLayout(double width)
    {
        if (_isFullScreen || _isMiniPlayer) return;
        bool wasCompact = _isCompactMode;
        if (width < 760)
        {
            _isCompactMode = true;
            if (_bottomBarLoaded && _bottomBarView is not null)
            {
                _bottomBarView.Visibility = Visibility.Collapsed;
                _bottomBarView.BottomPlayerBarBorder.Visibility = Visibility.Collapsed;
            }
            Grid.SetColumn(LeftSidebarGrid, 0);
            Grid.SetColumn(SidebarSplitter, 1);
            Grid.SetColumn(RightWorkspaceGrid, 2);
            ApplySidebarShellMode(drawerOnly: false, "none");
            SplitterColumn.Width = new GridLength(0);
            SidebarSplitter.Visibility = Visibility.Collapsed;

            if (_compactShowPlayer)
            {
                SidebarColumn.Width = new GridLength(1, GridUnitType.Star);
                MainColumn.Width = new GridLength(0);
                LeftSidebarGrid.Visibility = Visibility.Visible;
                RightWorkspaceGrid.Visibility = Visibility.Collapsed;
                CompactClosePlayerButton.Visibility = Visibility.Visible;
                if (_compactPlayerBarLoaded && CompactPlayerBar is not null)
                    CompactPlayerBar.Visibility = Visibility.Collapsed;
                LeftSidebarGrid.Padding = new Thickness(14, 0, 14, 12);

                TopTitleBarRow0.Height = new GridLength(52);
                TopTitleBarGrid.Padding = GetTitleBarPaddingWithCaptionInsets();
                TopRightActionsPanel.Margin = new Thickness(0);
                CompactTitleBarBrandText.Visibility = Visibility.Collapsed;
                SearchBox.Visibility = Visibility.Collapsed;
                TopRightActionsPanel.Visibility = Visibility.Collapsed;
                SetTitleBar(TitleBarDragRegion);
                UpdateResponsiveCoverSize(Math.Clamp(width, 320, 420));
            }
            else
            {
                SidebarColumn.Width = new GridLength(0);
                MainColumn.Width = new GridLength(1, GridUnitType.Star);
                LeftSidebarGrid.Visibility = Visibility.Collapsed;
                RightWorkspaceGrid.Visibility = Visibility.Visible;
                CompactClosePlayerButton.Visibility = Visibility.Collapsed;
                EnsureCompactPlayerBarLoaded();
                if (_compactPlayerBarLoaded && CompactPlayerBar is not null)
                    CompactPlayerBar.Visibility = Visibility.Visible;
                SearchBox.Visibility = Visibility.Visible;
                TopRightActionsPanel.Visibility = Visibility.Visible;
                SetTitleBar(TitleBarDragRegion);

                // Narrow compact view (< 720px): dedicate Row 0 to draggable titlebar + Account/Settings,
                // and place SearchBox full-width cleanly on Row 1 so typing & dragging are both effortless!
                if (width < 720)
                {
                    TopTitleBarRow0.Height = new GridLength(46);
                    TopTitleBarGrid.Padding = GetTitleBarPaddingWithCaptionInsets();
                    ApplyTopBarAccountPosition(width, isUltraNarrow: true);

                    Grid.SetRow(SearchBox, 1);
                    Grid.SetColumn(SearchBox, 0);
                    Grid.SetColumnSpan(SearchBox, 3);
                    SearchBox.Width = double.NaN;
                    SearchBox.HorizontalAlignment = HorizontalAlignment.Stretch;
                    SearchBox.Margin = new Thickness(0, 2, 0, 8);
                }
                else
                {
                    TopTitleBarRow0.Height = new GridLength(52);
                    TopTitleBarGrid.Padding = GetTitleBarPaddingWithCaptionInsets();
                    ApplyTopBarAccountPosition(width, isUltraNarrow: false);
                }
            }

            MainContentBorder.CornerRadius = new CornerRadius(0);
            MainContentBorder.BorderThickness = new Thickness(0, 1, 0, 0);
            MainWorkspaceInnerGrid.Padding = new Thickness(14, 10, 10, 0);
            AccountLabel.Visibility = Visibility.Collapsed;
            AccountButton.Padding = new Thickness(4);

            Grid.SetRow(MainNavBarPill, 1);
            MainNavBarPill.HorizontalAlignment = HorizontalAlignment.Left;
            MainNavBarPill.Margin = new Thickness(0, 4, 0, 0);
        }
        else
        {
            bool isMedium = width < 1020;
            _isCompactMode = false;
            _compactShowPlayer = false;
            if (_compactPlayerBarLoaded && CompactPlayerBar is not null)
                CompactPlayerBar.Visibility = Visibility.Collapsed;
            CompactClosePlayerButton.Visibility = Visibility.Collapsed;
            RightWorkspaceGrid.Visibility = Visibility.Visible;
            SearchBox.Visibility = Visibility.Visible;
            TopRightActionsPanel.Visibility = Visibility.Visible;
            SetTitleBar(TitleBarDragRegion);

            double maxSide = isMedium ? 356.0 : Math.Min(580.0, width * 0.42);
            double sideW = isMedium
                ? Math.Clamp(width * 0.36, 328.0, 356.0)
                : Math.Clamp(_settings.SidebarWidth > 100 ? _settings.SidebarWidth : 392.0, 328.0, maxSide);
            double splitterW = isMedium ? 6.0 : 8.0;

            if (IsBottomBarLayout)
            {
                EnsureBottomBarLoaded();
                if (_bottomBarView is not null)
                {
                    _bottomBarView.Visibility = Visibility.Visible;
                    _bottomBarView.BottomPlayerBarBorder.Visibility = Visibility.Visible;

                    // Keep the center transport mathematically dead-center while preventing clipping at 760–960 DIPs
                    bool tightBottom = width < 960;
                    _bottomBarView.BottomCenterControlsHost.Width = width >= 1180
                        ? 460
                        : (width >= 960 ? 380 : Math.Clamp(width - 540, 240, 310));
                    _bottomBarView.BottomLeftMetaStack.MaxWidth = width >= 1180
                        ? 260
                        : (tightBottom ? 120 : 180);
                    _bottomBarView.BottomRightActionsPanel.Spacing = tightBottom ? 1 : 4;
                    _bottomBarView.BottomVolumeSlider.Width = width >= 1100
                        ? 88
                        : (tightBottom ? 58 : 74);

                    bool lyricsOpen = _bottomDrawerMode == "lyrics";
                    bool queueOpen = _bottomDrawerMode == "queue";
                    _bottomBarView.BottomLyricsToggleBtn.IsChecked = lyricsOpen;
                    _bottomBarView.BottomQueueToggleBtn.IsChecked = queueOpen;
                    if (lyricsOpen)
                        _bottomBarView.BottomLyricsIcon.ClearValue(FontIcon.ForegroundProperty);
                    else
                        _bottomBarView.BottomLyricsIcon.Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary);
                    if (queueOpen)
                        _bottomBarView.BottomQueueIcon.ClearValue(FontIcon.ForegroundProperty);
                    else
                        _bottomBarView.BottomQueueIcon.Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary);
                }

                bool drawerOpen = _bottomDrawerMode is "lyrics" or "queue";
                Grid.SetColumn(RightWorkspaceGrid, 0);
                Grid.SetColumn(SidebarSplitter, 1);
                Grid.SetColumn(LeftSidebarGrid, 2);

                SidebarColumn.Width = new GridLength(1, GridUnitType.Star);
                if (drawerOpen)
                {
                    SplitterColumn.Width = new GridLength(splitterW);
                    if (!_isResizingSidebar)
                        MainColumn.Width = new GridLength(sideW);
                    SidebarSplitter.Visibility = Visibility.Visible;
                    LeftSidebarGrid.Visibility = Visibility.Visible;
                    LeftSidebarGrid.Padding = new Thickness(8, 0, 14, 10);
                    ApplySidebarShellMode(drawerOnly: true, _bottomDrawerMode);
                    MainContentBorder.CornerRadius = new CornerRadius(0, 8, 0, 0);
                    MainContentBorder.BorderThickness = new Thickness(0, 1, 1, 0);
                }
                else
                {
                    SplitterColumn.Width = new GridLength(0);
                    MainColumn.Width = new GridLength(0);
                    SidebarSplitter.Visibility = Visibility.Collapsed;
                    LeftSidebarGrid.Visibility = Visibility.Collapsed;
                    MainContentBorder.CornerRadius = new CornerRadius(0);
                    MainContentBorder.BorderThickness = new Thickness(0, 1, 0, 0);
                }
            }
            else if (IsReversedSidebarLayout)
            {
                if (_bottomBarLoaded && _bottomBarView is not null)
                {
                    _bottomBarView.Visibility = Visibility.Collapsed;
                    _bottomBarView.BottomPlayerBarBorder.Visibility = Visibility.Collapsed;
                }
                ApplySidebarShellMode(drawerOnly: false, "none");
                LeftSidebarGrid.Visibility = Visibility.Visible;
                LeftSidebarGrid.Padding = isMedium ? new Thickness(6, 0, 12, 14) : new Thickness(8, 0, 14, 14);

                Grid.SetColumn(RightWorkspaceGrid, 0);
                Grid.SetColumn(SidebarSplitter, 1);
                Grid.SetColumn(LeftSidebarGrid, 2);
                SidebarColumn.Width = new GridLength(1, GridUnitType.Star);
                SplitterColumn.Width = new GridLength(splitterW);
                if (!_isResizingSidebar)
                {
                    MainColumn.Width = new GridLength(sideW);
                    UpdateResponsiveCoverSize(sideW);
                }
                SidebarSplitter.Visibility = Visibility.Visible;
                MainContentBorder.CornerRadius = new CornerRadius(0, 8, 0, 0);
                MainContentBorder.BorderThickness = new Thickness(0, 1, 1, 0);
            }
            else
            {
                if (_bottomBarLoaded && _bottomBarView is not null)
                {
                    _bottomBarView.Visibility = Visibility.Collapsed;
                    _bottomBarView.BottomPlayerBarBorder.Visibility = Visibility.Collapsed;
                }
                ApplySidebarShellMode(drawerOnly: false, "none");
                LeftSidebarGrid.Visibility = Visibility.Visible;
                LeftSidebarGrid.Padding = isMedium ? new Thickness(12, 0, 6, 14) : new Thickness(14, 0, 8, 14);

                Grid.SetColumn(LeftSidebarGrid, 0);
                Grid.SetColumn(SidebarSplitter, 1);
                Grid.SetColumn(RightWorkspaceGrid, 2);
                if (!_isResizingSidebar)
                {
                    SidebarColumn.Width = new GridLength(sideW);
                    UpdateResponsiveCoverSize(sideW);
                }
                SplitterColumn.Width = new GridLength(splitterW);
                MainColumn.Width = new GridLength(1, GridUnitType.Star);
                SidebarSplitter.Visibility = Visibility.Visible;
                MainContentBorder.CornerRadius = new CornerRadius(8, 0, 0, 0);
                MainContentBorder.BorderThickness = new Thickness(1, 1, 0, 0);
            }

            MainWorkspaceInnerGrid.Padding = isMedium ? new Thickness(18, 12, 12, 0) : new Thickness(28, 16, 20, 0);
            TopTitleBarRow0.Height = new GridLength(52);
            TopTitleBarGrid.Padding = GetTitleBarPaddingWithCaptionInsets();
            ApplyTopBarAccountPosition(width, isUltraNarrow: false);

            AccountLabel.Visibility = isMedium ? Visibility.Collapsed : Visibility.Visible;
            AccountButton.Padding = isMedium ? new Thickness(4) : new Thickness(6, 4, 12, 4);

            Grid.SetRow(MainNavBarPill, isMedium ? 1 : 0);
            MainNavBarPill.HorizontalAlignment = isMedium ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            MainNavBarPill.Margin = isMedium ? new Thickness(0, 4, 0, 0) : new Thickness(0);
        }

        // Re-layout Settings cards cleanly when crossing Compact <-> Medium/Wide breakpoint
        if (wasCompact != _isCompactMode && _activePage == "settings")
        {
            OpenSettingsPage(PageTransitionKind.None);
        }

        DispatcherQueue.TryEnqueue(UpdateTitleBarPassthroughRegions);
    }

    private void CompactPlayerInfo_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (!_isCompactMode) return;
        _compactShowPlayer = true;
        ApplyResponsiveLayout(_windowWidth);
        PlaySidebarStageTransition(GetActiveSidebarStage(), GetActiveSidebarStageTransform(), 0);
    }

    private void CompactExpandButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_isCompactMode) return;
        _compactShowPlayer = true;
        ApplyResponsiveLayout(_windowWidth);
        PlaySidebarStageTransition(GetActiveSidebarStage(), GetActiveSidebarStageTransform(), 0);
    }

    private void CompactClosePlayerButton_Click(object sender, RoutedEventArgs e)
    {
        _compactShowPlayer = false;
        ApplyResponsiveLayout(_windowWidth);
        PlayPageContentEntrance(PageTransitionKind.SlideFromLeft);
    }

    private void UpdateResponsiveCoverSize(double sidebarWidth)
    {
        double maxByHeight = _windowHeight > 400 ? Math.Max(156.0, _windowHeight - 420.0) : 280.0;
        double size = Math.Clamp(Math.Min(sidebarWidth - 96.0, maxByHeight), 156.0, 320.0);
        CoverAnimatedHost.Width = size;
        CoverAnimatedHost.Height = size;
        CoverBorder.Width = size;
        CoverBorder.Height = size;
        double glowPad = AlbumGlowGenerator.ComputeCoverBloomPad(size);
        CoverGlowImage.Margin = new Thickness(-glowPad);
        SeekBarHost.Width = Math.Max(size, Math.Min(sidebarWidth - 72.0, 280.0));
        VolumeBarHost.Width = Math.Max(168.0, SeekBarHost.Width - 16.0);
        TrackMetaAnimatedHost.MaxWidth = Math.Max(size + 24.0, sidebarWidth - 48.0);
        ApplyCoverStyleVisuals();
    }

    private void SidebarSplitter_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        SplitterLine.Opacity = 0.45;
    }

    private void SidebarSplitter_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!_isResizingSidebar) SplitterLine.Opacity = 0;
    }

    private void SidebarSplitter_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _isResizingSidebar = true;
        _resizeStartX = e.GetCurrentPoint(null).Position.X;
        bool sideOnRight = IsReversedSidebarLayout || IsBottomBarLayout;
        _resizeStartWidth = sideOnRight ? MainColumn.ActualWidth : SidebarColumn.ActualWidth;
        SidebarSplitter.CapturePointer(e.Pointer);
        SplitterLine.Opacity = 0.85;
    }

    private void SidebarSplitter_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isResizingSidebar) return;
        double currentX = e.GetCurrentPoint(null).Position.X;
        bool sideOnRight = IsReversedSidebarLayout || IsBottomBarLayout;
        double delta = sideOnRight ? (_resizeStartX - currentX) : (currentX - _resizeStartX);
        double newWidth = Math.Clamp(_resizeStartWidth + delta, 320.0, 660.0);
        if (sideOnRight)
            MainColumn.Width = new GridLength(newWidth);
        else
            SidebarColumn.Width = new GridLength(newWidth);
        if (!IsBottomBarLayout)
            UpdateResponsiveCoverSize(newWidth);
    }

    private void SidebarSplitter_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isResizingSidebar) return;
        _isResizingSidebar = false;
        SidebarSplitter.ReleasePointerCaptures();
        SplitterLine.Opacity = 0;

        bool sideOnRight = IsReversedSidebarLayout || IsBottomBarLayout;
        double finalW = Math.Round(sideOnRight ? MainColumn.ActualWidth : SidebarColumn.ActualWidth);
        if (Math.Abs(finalW - _settings.SidebarWidth) >= 2)
        {
            SaveSettingsBackground(_settings with { SidebarWidth = finalW });
        }
    }

    // ==================== PREMIUM 256 KBPS AUDIO ENGINE (Dedicated Off-Screen Window) ====================
    private bool ShouldUsePremiumMaxAudio() =>
        AudioQualityHelper.ShouldUsePremiumMaxAudio(_account.SignedIn, _settings.AudioQuality);

    private PremiumAudioWindow GetOrCreatePremiumWindow()
    {
        if (_premiumWindow is null)
        {
            _premiumWindow = new PremiumAudioWindow();
            _premiumWindow.StateReceived += OnPremiumStateReceived;
        }
        return _premiumWindow;
    }

    private Task SyncPremiumAudioVolumeAsync() =>
        _premiumWindow is not null ? _premiumWindow.ApplyVolumeAsync(_volume, _isMuted) : Task.CompletedTask;

    private async Task StopPremiumWebAudioAsync()
    {
        _premiumActiveVideoId = null;
        if (_premiumWindow is not null)
        {
            await _premiumWindow.StopAsync();
        }
    }

    private async Task ClearPremiumWebAudioSessionAsync()
    {
        _premiumActiveVideoId = null;
        if (_premiumWindow is not null)
        {
            await _premiumWindow.ClearYouTubeSessionAsync();
        }
    }

    // ==================== LOCALIZATION (ES / EN / PT) ====================
    private void ApplyLocalization()
    {
        RootGrid.FlowDirection = L10n.IsRtl() ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        ModeCoverItem.Text = L10n.Get("player");
        ModeLyricsItem.Text = L10n.Get("lyrics");
        ModeQueueItem.Text = L10n.Get("queue");
        NavHomeItem.Text = L10n.Get("home");
        NavExploreItem.Text = L10n.Get("explore");
        NavLibraryItem.Text = L10n.Get("library");
        ToolTipService.SetToolTip(SettingsNavButton, L10n.Get("settings"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SettingsNavButton, L10n.Get("settings"));
        ToolTipService.SetToolTip(CoverBorder, L10n.Get("track_info_tooltip"));
        ToolTipService.SetToolTip(MiniPlayerButton, L10n.Get("mini_player"));
        ToolTipService.SetToolTip(SleepTimerButton, L10n.Get("sleep_timer"));
        ToolTipService.SetToolTip(FullScreenEnterButton, L10n.Get("fullscreen"));
        ToolTipService.SetToolTip(AddToPlaylistButton, L10n.Get("ctx_add_playlist"));
        ToolTipService.SetToolTip(StartRadioButton, L10n.Get("ctx_start_radio"));
        ToolTipService.SetToolTip(ShareButton, L10n.Get("share"));
        if (_miniPlayerLoaded)
        {
            ToolTipService.SetToolTip(MiniExpandButton, L10n.Get("exit_mini_player"));
            MiniTabPlayerLabel.Text = L10n.Get("player");
            MiniTabLyricsLabel.Text = L10n.Get("lyrics");
            MiniTabQueueLabel.Text = L10n.Get("queue");
        }
        if (_fullScreenLoaded)
        {
            ToolTipService.SetToolTip(FsSleepTimerButton, L10n.Get("sleep_timer"));
            ToolTipService.SetToolTip(FsAddPlaylistButton, L10n.Get("ctx_add_playlist"));
            ToolTipService.SetToolTip(FsStartRadioButton, L10n.Get("ctx_start_radio"));
            ToolTipService.SetToolTip(FsShareButton, L10n.Get("share"));
            ToolTipService.SetToolTip(FsExitButton, L10n.Get("exit_fullscreen"));
            FsLyricsToggleLabel.Text = L10n.Get("lyrics");
            FsQueueToggleLabel.Text = L10n.Get("queue");
        }
        UpdateLikeButtonState();
        SearchBox.PlaceholderText = L10n.Get("search_placeholder");

        if (_searchFilterBarLoaded && FilterAll is not null)
        {
            FilterAll.Text = L10n.Get("filter_all");
            FilterSongs!.Text = L10n.Get("filter_songs");
            FilterArtists!.Text = L10n.Get("filter_artists");
            FilterAlbums!.Text = L10n.Get("filter_albums");
            FilterPlaylists!.Text = L10n.Get("filter_playlists");
        }

        if (_librarySubBarLoaded && LibPlaylistsItem is not null)
        {
            LibPlaylistsItem.Text = L10n.Get("playlists");
            LibSongsItem!.Text = L10n.Get("filter_songs");
            LibAlbumsItem!.Text = L10n.Get("albums");
            LibArtistsItem!.Text = L10n.Get("filter_artists");
            LibLikedItem!.Text = L10n.Get("liked_songs");
            LibUploadsItem!.Text = L10n.Get("uploads");
        }
        if (_libraryActionsLoaded)
        {
            LibraryNewPlaylistLabel.Text = L10n.Get("new_playlist");
            RebuildLibrarySortUi();
        }

        ToolTipService.SetToolTip(ShuffleButton, L10n.Get("shuffle"));
        ToolTipService.SetToolTip(PrevButton, L10n.Get("prev"));
        ToolTipService.SetToolTip(PlayPauseButton, L10n.Get("play_pause"));
        ToolTipService.SetToolTip(NextButton, L10n.Get("next"));
        ToolTipService.SetToolTip(BackButton, L10n.Get("back"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ShuffleButton, L10n.Get("shuffle"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(PrevButton, L10n.Get("prev"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(PlayPauseButton, L10n.Get("play_pause"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(NextButton, L10n.Get("next"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(BackButton, L10n.Get("back"));
        UpdateRepeatTooltip();
        SyncBottomBarLocalization();

        if (_playbackErrorBarLoaded && PlaybackErrorBar is not null)
            PlaybackErrorBar.Title = L10n.Get("playback_error");
        if (_currentTrack is null)
        {
            TrackTitleText.Text = L10n.Get("not_playing");
            PopulateTrackArtistsPanel(null);
            if (_compactPlayerBarLoaded)
            {
                CompactTitleText.Text = L10n.Get("not_playing");
                CompactArtistText.Text = L10n.Get("select_song");
            }
            if (_miniPlayerLoaded)
            {
                MiniTitleText.Text = L10n.Get("not_playing");
                MiniArtistText.Text = L10n.Get("select_song");
                MiniCompactTitleText.Text = L10n.Get("not_playing");
                MiniCompactArtistText.Text = L10n.Get("select_song");
            }
            _lyricsEmptyMessage = L10n.Get("lyrics_empty");
            if (_lyricsStageLoaded)
            {
                LyricsMiniTitle.Text = L10n.Get("lyrics");
                LyricsEmptyText.Text = _lyricsEmptyMessage;
            }
            if (_queueStageLoaded)
                QueueHeaderText.Text = L10n.Get("up_next");
        }
        else if (_queueStageLoaded)
        {
            QueueHeaderText.Text = $"{L10n.Get("up_next")} ({_queue.Count})";
        }

        UpdateAccountUi();
    }

    private void UpdateRepeatTooltip()
    {
        ToolTipService.SetToolTip(RepeatButton, _repeatMode switch
        {
            1 => L10n.Get("repeat_all"),
            2 => L10n.Get("repeat_one"),
            _ => L10n.Get("repeat_off")
        });
    }

    // ==================== SMOOTH TRACK-CHANGE ANIMATION ====================
    private void PlayMetaTransitionAnimation()
    {
        try
        {
            _trackMetaStoryboard?.Stop();
            _trackMetaStoryboard = null;

            TrackMetaAnimatedHost.Opacity = 0;
            TrackMetaTransform.TranslateY = 10;

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var sb = new Storyboard();

            var op = new DoubleAnimation
            {
                From = 0,
                To = 1,
                Duration = new Duration(TimeSpan.FromMilliseconds(300)),
                EasingFunction = ease
            };
            Storyboard.SetTarget(op, TrackMetaAnimatedHost);
            Storyboard.SetTargetProperty(op, "Opacity");
            sb.Children.Add(op);

            var ty = new DoubleAnimation
            {
                From = 10,
                To = 0,
                Duration = new Duration(TimeSpan.FromMilliseconds(340)),
                EasingFunction = ease
            };
            Storyboard.SetTarget(ty, TrackMetaTransform);
            Storyboard.SetTargetProperty(ty, "TranslateY");
            sb.Children.Add(ty);

            _trackMetaStoryboard = sb;
            sb.Begin();
        }
        catch { }
    }

    private void PlayCoverRevealAnimation()
    {
        try
        {
            _coverRevealStoryboard?.Stop();
            _coverRevealStoryboard = null;

            CoverAnimatedHost.Opacity = 0;
            CoverTransform.ScaleX = 0.94;
            CoverTransform.ScaleY = 0.94;
            CoverTransform.TranslateY = 8;

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var sb = new Storyboard();

            void Add(DependencyObject target, string prop, double from, double to, int ms)
            {
                var anim = new DoubleAnimation
                {
                    From = from,
                    To = to,
                    Duration = new Duration(TimeSpan.FromMilliseconds(ms)),
                    EasingFunction = ease
                };
                Storyboard.SetTarget(anim, target);
                Storyboard.SetTargetProperty(anim, prop);
                sb.Children.Add(anim);
            }

            Add(CoverAnimatedHost, "Opacity", 0, 1, 320);
            Add(CoverTransform, "ScaleX", 0.94, 1.0, 380);
            Add(CoverTransform, "ScaleY", 0.94, 1.0, 380);
            Add(CoverTransform, "TranslateY", 8, 0, 360);

            _coverRevealStoryboard = sb;
            sb.Begin();
        }
        catch { }
    }

    // ==================== WINDOWS 11 SMTC ====================
    private DateTime _lastSmtcTimelineAt = DateTime.MinValue;

    private unsafe SystemMediaTransportControls? GetSmtcForWindowNative(IntPtr hwnd)
    {
        // ISystemMediaTransportControlsInterop = {DDB0472D-C911-4A1F-86D9-DC3D71A95F5A}
        // ISystemMediaTransportControls        = {99FA3FF4-1742-42A6-902E-087D41F965EC}
        Guid iidInterop = new("DDB0472D-C911-4A1F-86D9-DC3D71A95F5A");
        Guid iidSmtc = new("99FA3FF4-1742-42A6-902E-087D41F965EC");

        using var factoryRef = WinRT.ActivationFactory.Get("Windows.Media.SystemMediaTransportControls");
        IntPtr factoryPtr = factoryRef.ThisPtr;
        int hrQi = Marshal.QueryInterface(factoryPtr, ref iidInterop, out IntPtr interopPtr);
        if (hrQi != 0 || interopPtr == IntPtr.Zero)
        {
            AudioQualityHelper.LogDiagnostic($"SMTC QueryInterface(Interop) failed hr=0x{hrQi:X8}");
            return null;
        }

        try
        {
            // IUnknown (0..2) + IInspectable (3..5) + GetForWindow (slot 6)
            IntPtr vtable = *(IntPtr*)interopPtr;
            IntPtr fnPtr = *((IntPtr*)vtable + 6);
            var getForWindow = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, IntPtr*, int>)fnPtr;

            IntPtr smtcPtr = IntPtr.Zero;
            int hr = getForWindow(interopPtr, hwnd, &iidSmtc, &smtcPtr);
            if (hr != 0 || smtcPtr == IntPtr.Zero)
            {
                AudioQualityHelper.LogDiagnostic($"SMTC GetForWindow failed hr=0x{hr:X8}");
                return null;
            }

            try
            {
                return WinRT.MarshalInspectable<SystemMediaTransportControls>.FromAbi(smtcPtr);
            }
            finally
            {
                Marshal.Release(smtcPtr);
            }
        }
        finally
        {
            Marshal.Release(interopPtr);
        }
    }

    private void InitializeSmtc()
    {
        try
        {
            var hwnd = WindowNative.GetWindowHandle(this);
            _smtc = GetSmtcForWindowNative(hwnd);
            if (_smtc is null)
            {
                _smtcMediaPlayer = new Windows.Media.Playback.MediaPlayer();
                _smtcMediaPlayer.CommandManager.IsEnabled = false;
                _smtc = _smtcMediaPlayer.SystemMediaTransportControls;
                AudioQualityHelper.LogDiagnostic("Windows 11 SMTC initialized via MediaPlayer fallback.");
            }
            else
            {
                AudioQualityHelper.LogDiagnostic("Windows 11 SMTC initialized natively via GetForWindow(HWND).");
            }

            _smtc.IsPlayEnabled = true;
            _smtc.IsPauseEnabled = true;
            _smtc.IsStopEnabled = true;
            _smtc.IsNextEnabled = true;
            _smtc.IsPreviousEnabled = true;
            _smtc.IsEnabled = true;
            _smtc.ButtonPressed += Smtc_ButtonPressed;
            _smtc.PlaybackPositionChangeRequested += Smtc_PlaybackPositionChangeRequested;
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"InitializeSmtc error: {ex}");
        }
    }

    private void Smtc_ButtonPressed(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            switch (args.Button)
            {
                case SystemMediaTransportControlsButton.Play: ResumeCurrent(); break;
                case SystemMediaTransportControlsButton.Pause: PauseCurrent(); break;
                case SystemMediaTransportControlsButton.Stop: PauseCurrent(); break;
                case SystemMediaTransportControlsButton.Next: PlayNextTrack(); break;
                case SystemMediaTransportControlsButton.Previous: PlayPrevTrack(); break;
            }
        });
    }

    private void Smtc_PlaybackPositionChangeRequested(SystemMediaTransportControls sender, PlaybackPositionChangeRequestedEventArgs args)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            double targetSecs = Math.Clamp(args.RequestedPlaybackPosition.TotalSeconds, 0, Math.Max(1, _durationSecs));
            SeekCurrent(targetSecs);
            SeekSlider.Value = targetSecs;
            CurrentTimeText.Text = FormatTime(targetSecs);
            if (_compactPlayerBarLoaded && CompactProgressBar is not null)
                CompactProgressBar.Value = _durationSecs > 0 ? (targetSecs / _durationSecs) * 100.0 : 0;
            UpdateSmtcTimeline(targetSecs, _durationSecs, force: true);
        });
    }

    private void UpdateSmtcMetadata(TrackDto track)
    {
        var artistLinks = GetArtistLinks(track);
        string artistDisplay = artistLinks.Count > 0
            ? string.Join(", ", artistLinks.Select(a => a.Name))
            : (track.Artist ?? string.Empty);
        string primaryArtist = artistLinks.Count > 0 ? artistLinks[0].Name : artistDisplay;

        _trayIcon?.UpdateTooltip(track.Title, artistDisplay);
        if (_smtc is null) return;
        try
        {
            var updater = _smtc.DisplayUpdater;
            updater.ClearAll();
            updater.Type = MediaPlaybackType.Music;
            updater.AppMediaId = track.VideoId ?? string.Empty;
            updater.MusicProperties.Title = track.Title ?? string.Empty;
            updater.MusicProperties.Artist = artistDisplay;
            updater.MusicProperties.AlbumArtist = primaryArtist;
            updater.MusicProperties.AlbumTitle = track.Album ?? string.Empty;
            var thumbUrl = !string.IsNullOrEmpty(track.HighResThumbnailUrl)
                ? track.HighResThumbnailUrl
                : track.ThumbnailUrl;
            if (Uri.TryCreate(thumbUrl, UriKind.Absolute, out var uri))
                updater.Thumbnail = RandomAccessStreamReference.CreateFromUri(uri);
            updater.Update();

            if (track.DurationSecs > 0.5)
                UpdateSmtcTimeline(SeekSlider.Value, track.DurationSecs, force: true);
        }
        catch { }
    }

    private void UpdateSmtcTimeline(double positionSecs, double durationSecs, bool force = false)
    {
        if (_smtc is null || durationSecs <= 0.5) return;
        var now = DateTime.UtcNow;
        if (!force && (now - _lastSmtcTimelineAt).TotalSeconds < 2.0) return;
        _lastSmtcTimelineAt = now;
        try
        {
            double clampedPos = Math.Clamp(positionSecs, 0, durationSecs);
            var timeline = new SystemMediaTransportControlsTimelineProperties
            {
                StartTime = TimeSpan.Zero,
                MinSeekTime = TimeSpan.Zero,
                Position = TimeSpan.FromSeconds(clampedPos),
                MaxSeekTime = TimeSpan.FromSeconds(durationSecs),
                EndTime = TimeSpan.FromSeconds(durationSecs)
            };
            _smtc.UpdateTimelineProperties(timeline);
        }
        catch { }
    }

    private void UpdateSmtcStatus(string status)
    {
        if (_smtc is null) return;
        try
        {
            _smtc.PlaybackStatus = status switch
            {
                "playing" => MediaPlaybackStatus.Playing,
                "paused" => MediaPlaybackStatus.Paused,
                "loading" => MediaPlaybackStatus.Changing,
                _ => MediaPlaybackStatus.Stopped
            };
            UpdateSmtcTimeline(SeekSlider.Value, _durationSecs, force: true);
        }
        catch { }
    }

    // ==================== ZERO-FREEZE PUSH UPDATES + 10 HZ LOCAL INTERPOLATION ====================
    private void OnPremiumStateReceived(PremiumAudioStateDto st)
    {
        if (st.Status == "__diag__")
        {
            AudioQualityHelper.LogDiagnostic($"PremiumAudioFormats [{st.VideoId}] {st.Afmt}");
            return;
        }

        if (!_usePremiumWebAudio || _currentTrack is null) return;
        // STRICT TRACK SYNC: Ignore any event that doesn't match the exact song currently on screen!
        if (string.IsNullOrEmpty(st.VideoId) || st.VideoId != _currentTrack.VideoId) return;

        var qualityLabel = AudioQualityHelper.ParseAudioFormatLabel(st.Afmt);
        if (!string.IsNullOrEmpty(st.Afmt) && st.Afmt != _lastLoggedAfmt)
        {
            _lastLoggedAfmt = st.Afmt;
            AudioQualityHelper.LogDiagnostic($"Active Premium stream [{st.VideoId}] afmt='{st.Afmt}' => '{qualityLabel}'");
        }

        var mappedStatus = st.Ended ? "paused" : st.Status;
        if (mappedStatus == "playing") _premiumEverPlayed = true;

        // Ignore stale in-flight WebView2 status pushes briefly after an explicit user Play/Pause click
        // so rapid Pause/Play toggles stay 100% silky smooth with zero icon/state ping-pong!
        bool inTransportGrace = _premiumDesiredStatus is not null && DateTime.UtcNow < _premiumTransportLockUntilUtc;
        if (inTransportGrace)
        {
            if (mappedStatus == _premiumDesiredStatus)
            {
                _premiumDesiredStatus = null;
                inTransportGrace = false;
            }
            else if (!st.Ended)
            {
                mappedStatus = _playbackStatus;
            }
        }

        if (mappedStatus != _playbackStatus)
        {
            _playbackStatus = mappedStatus;
            AudioQualityHelper.LogDiagnostic($"Premium status [{st.VideoId}] => {mappedStatus} (pos={st.Pos:0.0}/{st.Dur:0.0}s, afmt='{st.Afmt}')");
            UpdateTransportUi(mappedStatus, qualityLabel, null);
            UpdateSmtcStatus(_playbackStatus);
        }
        else if (!string.IsNullOrEmpty(qualityLabel))
        {
            _currentQualityLabel = qualityLabel;
        }

        if (st.Dur > 0.5)
        {
            // Reject sudden gapless MediaSource inflation jumps (> +15s once a real duration is known)
            bool acceptDur = _durationSecs <= 1.5
                || st.Dur < _durationSecs
                || (st.Dur - _durationSecs) <= 15.0;
            if (acceptDur)
            {
                _durationSecs = st.Dur;
                if (!_isDraggingSeek)
                {
                    SeekSlider.Maximum = _durationSecs;
                    TotalTimeText.Text = FormatTime(_durationSecs);
                }
                if (_isFullScreen && !_isDraggingFsSeek)
                {
                    _syncingFsSliders = true;
                    FsSeekSlider.Maximum = _durationSecs;
                    FsTotalTimeText.Text = FormatTime(_durationSecs);
                    _syncingFsSliders = false;
                }
                if (_isMiniPlayer && !_isDraggingMiniSeek)
                {
                    _syncingMiniSlider = true;
                    MiniSeekSlider.Maximum = _durationSecs;
                    MiniTotalTimeText.Text = FormatTime(_durationSecs);
                    _syncingMiniSlider = false;
                }
            }
        }

        double effectivePos = st.Pos;
        if (_premiumResumeTargetSecs > 0.5)
        {
            bool landed = Math.Abs(st.Pos - _premiumResumeTargetSecs) <= 3.0;
            bool timedOut = (DateTime.UtcNow - _premiumResumeStartedAtUtc).TotalSeconds > 6.0;
            if (landed || timedOut)
            {
                _premiumResumeTargetSecs = 0;
            }
            else
            {
                // Hold the restored position until the player's seek actually lands (prevents a 0:00 flash!)
                effectivePos = _premiumResumeTargetSecs;
            }
        }

        _premiumLastPos = effectivePos;
        _premiumLastTick = Stopwatch.GetTimestamp();

        if (!_isDraggingSeek && (mappedStatus == "playing" || mappedStatus == "paused"))
        {
            var clamped = Math.Clamp(effectivePos, 0, Math.Max(1, _durationSecs));
            SeekSlider.Value = clamped;
            CurrentTimeText.Text = FormatTime(effectivePos);
            if (_compactPlayerBarLoaded && CompactProgressBar is not null)
                CompactProgressBar.Value = _durationSecs > 0 ? (clamped / _durationSecs) * 100.0 : 0;
            UpdateSmtcTimeline(clamped, _durationSecs);
            if (_isFullScreen && !_isDraggingFsSeek)
            {
                _syncingFsSliders = true;
                FsSeekSlider.Value = clamped;
                FsCurrentTimeText.Text = FormatTime(effectivePos);
                _syncingFsSliders = false;
            }
            if (_isMiniPlayer && !_isDraggingMiniSeek)
            {
                _syncingMiniSlider = true;
                double targetMax = Math.Max(1, _durationSecs);
                if (Math.Abs(MiniSeekSlider.Maximum - targetMax) > 0.25)
                {
                    MiniSeekSlider.Maximum = targetMax;
                    MiniTotalTimeText.Text = FormatTime(_durationSecs);
                }
                MiniSeekSlider.Value = clamped;
                MiniCurrentTimeText.Text = FormatTime(effectivePos);
                _syncingMiniSlider = false;
            }
        }

        if (_syncedLines.Count > 0 && !_isDraggingSeek)
            UpdateActiveLyricLine(effectivePos);

        if (st.Ended && !_premiumEndedHandled)
        {
            _premiumEndedHandled = true;
            HandleTrackEnded();
        }
    }

    private void PollTimer_Tick(object? sender, object e)
    {
        TickSleepTimer();

        // Periodically persist playback position every 5 seconds while playing so even sudden crashes/restarts resume accurately!
        if (_currentTrack is not null && _playbackStatus == "playing" && (DateTime.UtcNow - _lastStateSaveAt).TotalSeconds >= 5.0)
        {
            SavePlaybackSession();
        }

        // 1. Premium push mode: ZERO WebView2 IPC calls! Just interpolate smoothly between 4 Hz push updates.
        if (_usePremiumWebAudio)
        {
            if (_isWindowHiddenOrMinimized) return;
            if (_playbackStatus == "playing" && !_isDraggingSeek && _premiumLastTick > 0)
            {
                double elapsed = (Stopwatch.GetTimestamp() - _premiumLastTick) / (double)Stopwatch.Frequency;
                double interpPos = Math.Clamp(_premiumLastPos + Math.Clamp(elapsed, 0, 1.0), 0, Math.Max(1, _durationSecs));
                SeekSlider.Value = interpPos;
                CurrentTimeText.Text = FormatTime(interpPos);
                if (_compactPlayerBarLoaded && CompactProgressBar is not null)
                    CompactProgressBar.Value = _durationSecs > 0 ? (interpPos / _durationSecs) * 100.0 : 0;
                if (_isFullScreen && !_isDraggingFsSeek)
                {
                    _syncingFsSliders = true;
                    FsSeekSlider.Value = interpPos;
                    FsCurrentTimeText.Text = FormatTime(interpPos);
                    _syncingFsSliders = false;
                }
                if (_isMiniPlayer && !_isDraggingMiniSeek)
                {
                    _syncingMiniSlider = true;
                    double targetMax = Math.Max(1, _durationSecs);
                    if (Math.Abs(MiniSeekSlider.Maximum - targetMax) > 0.25)
                    {
                        MiniSeekSlider.Maximum = targetMax;
                        MiniTotalTimeText.Text = FormatTime(_durationSecs);
                    }
                    MiniSeekSlider.Value = interpPos;
                    MiniCurrentTimeText.Text = FormatTime(interpPos);
                    _syncingMiniSlider = false;
                }
                if (_syncedLines.Count > 0)
                    UpdateActiveLyricLine(interpPos);
            }
            return;
        }

        // 2. Native Rust WASAPI mode: do NOTHING when stopped/paused/idle (0 FFI overhead!)
        if (_playbackStatus is not ("playing" or "loading"))
        {
            SyncPollTimerState();
            return;
        }

        var snap = CoreBridge.GetPlaybackState();

        // While CoreBridge.PlayAsync is starting on the thread pool (before Rust begin_loading runs),
        // ignore stale "stopped"/"paused" snapshots so we never prematurely stop _pollTimer!
        if (_nativePlayInFlight && snap.Status is "stopped" or "paused")
            return;

        if (snap.Status != _playbackStatus)
        {
            AudioQualityHelper.LogDiagnostic($"Native status [{_currentTrack?.VideoId}] {_playbackStatus} => {snap.Status} (pos={snap.PositionSecs:0.0}/{snap.DurationSecs:0.0}s, kbps={snap.BitrateKbps}, err='{snap.Error}')");
            if (snap.Status == "error"
                && !_usePremiumWebAudio
                && _currentTrack is not null
                && _webFallbackAttemptedGen != _playGeneration)
            {
                _webFallbackAttemptedGen = _playGeneration;
                _ = TrySeamlessWebAudioFallbackAsync(_currentTrack.VideoId, snap.PositionSecs, _playGeneration, snap.Error);
                return;
            }
            _playbackStatus = snap.Status;
            var qLabel = snap.BitrateKbps > 0 ? $"AAC {snap.BitrateKbps} kbps" : "";
            UpdateTransportUi(_playbackStatus, qLabel, snap.Error);
            UpdateSmtcStatus(_playbackStatus);
        }

        bool durationChanged = false;
        if (snap.DurationSecs > 0.5)
        {
            if (Math.Abs(snap.DurationSecs - _durationSecs) > 0.25)
                durationChanged = true;
            _durationSecs = snap.DurationSecs;
            if (!_isWindowHiddenOrMinimized && Math.Abs(_durationSecs - _lastDisplayedDuration) > 0.25)
            {
                _lastDisplayedDuration = _durationSecs;
                var durText = FormatTime(_durationSecs);
                if (!_isDraggingSeek)
                {
                    SeekSlider.Maximum = _durationSecs;
                    TotalTimeText.Text = durText;
                }
                if (_isFullScreen && _fullScreenLoaded && !_isDraggingFsSeek)
                {
                    _syncingFsSliders = true;
                    FsSeekSlider.Maximum = _durationSecs;
                    FsTotalTimeText.Text = durText;
                    _syncingFsSliders = false;
                }
                if (_isMiniPlayer && _miniPlayerLoaded && !_isDraggingMiniSeek)
                {
                    _syncingMiniSlider = true;
                    MiniSeekSlider.Maximum = _durationSecs;
                    MiniTotalTimeText.Text = durText;
                    _syncingMiniSlider = false;
                }
            }
        }

        if (_playbackStatus == "playing" || _playbackStatus == "paused")
        {
            var clamped = Math.Clamp(snap.PositionSecs, 0, Math.Max(1, _durationSecs));
            // Keep Windows 11 SMTC media flyout / lock screen timeline synced during native Rust playback!
            UpdateSmtcTimeline(clamped, _durationSecs, force: durationChanged);

            if (!_isWindowHiddenOrMinimized && !_isDraggingSeek)
            {
                SeekSlider.Value = clamped;
                if (_compactPlayerBarLoaded && CompactProgressBar is not null)
                    CompactProgressBar.Value = _durationSecs > 0 ? (clamped / _durationSecs) * 100.0 : 0;

                int wholeSec = (int)Math.Floor(clamped);
                bool secChanged = wholeSec != _lastDisplayedSecond;
                string? posText = secChanged ? FormatTime(clamped) : null;
                if (secChanged)
                {
                    _lastDisplayedSecond = wholeSec;
                    CurrentTimeText.Text = posText!;
                }

                if (_isFullScreen && _fullScreenLoaded && !_isDraggingFsSeek)
                {
                    _syncingFsSliders = true;
                    FsSeekSlider.Value = clamped;
                    if (secChanged) FsCurrentTimeText.Text = posText!;
                    _syncingFsSliders = false;
                }
                if (_isMiniPlayer && _miniPlayerLoaded && !_isDraggingMiniSeek)
                {
                    _syncingMiniSlider = true;
                    MiniSeekSlider.Value = clamped;
                    if (secChanged) MiniCurrentTimeText.Text = posText!;
                    _syncingMiniSlider = false;
                }
                if (_bottomBarLoaded && IsBottomBarLayout)
                    SyncBottomBarTimeline(clamped, _durationSecs, forceDuration: durationChanged);
            }
        }

        if (!_isWindowHiddenOrMinimized && _syncedLines.Count > 0 && !_isDraggingSeek && (_playbackStatus == "playing" || _playbackStatus == "paused"))
        {
            UpdateActiveLyricLine(snap.PositionSecs);
        }

        if (snap.TrackEnded)
        {
            HandleTrackEnded();
        }
    }

    private void HandleTrackEnded()
    {
        if (_sleepTimer.Mode == SleepTimerMode.EndOfTrack)
        {
            _sleepTimer.Cancel();
            UpdateSleepTimerUi();
            PauseCurrent();
            ShowToast(L10n.Get("sleep_finished_toast"));
            return;
        }

        if (_repeatMode == 2)
        {
            _premiumEndedHandled = false;
            SeekCurrent(0);
            ResumeCurrent();
        }
        else
        {
            PlayNextTrack();
        }
    }

    private void UpdateTransportUi(string status, string qualityLabel, string? error)
    {
        bool loading = status == "loading";
        bool playing = status == "playing";

        PlayLoadingRing.IsActive = loading;
        PlayLoadingRing.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        PlayPauseIcon.Visibility = loading ? Visibility.Collapsed : Visibility.Visible;
        PlayPauseIcon.Glyph = playing ? "\uE769" : "\uE768";
        SyncBottomBarTransport(status);

        if (_compactPlayerBarLoaded)
        {
            CompactLoadingRing.IsActive = loading;
            CompactLoadingRing.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
            CompactPlayPauseIcon.Visibility = loading ? Visibility.Collapsed : Visibility.Visible;
            CompactPlayPauseIcon.Glyph = playing ? "\uE769" : "\uE768";
        }

        if (_fullScreenLoaded)
        {
            FsPlayLoadingRing.IsActive = loading;
            FsPlayLoadingRing.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
            FsPlayPauseIcon.Visibility = loading ? Visibility.Collapsed : Visibility.Visible;
            FsPlayPauseIcon.Glyph = playing ? "\uE769" : "\uE768";
        }

        if (_miniPlayerLoaded)
        {
            MiniPlayLoadingRing.IsActive = loading;
            MiniPlayLoadingRing.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
            MiniPlayPauseIcon.Visibility = loading ? Visibility.Collapsed : Visibility.Visible;
            MiniPlayPauseIcon.Glyph = playing ? "\uE769" : "\uE768";
        }

        if (!string.IsNullOrEmpty(qualityLabel))
        {
            _currentQualityLabel = qualityLabel;
        }
        SyncPollTimerState();

        if (status == "error" && !string.IsNullOrEmpty(error))
        {
            EnsurePlaybackErrorBarLoaded();
            if (_playbackErrorBarLoaded)
            {
                PlaybackErrorBar.Message = error;
                PlaybackErrorBar.IsOpen = true;
            }
        }
        else if (playing || loading)
        {
            if (_playbackErrorBarLoaded)
                PlaybackErrorBar.IsOpen = false;
        }

        UpdateRenderedTrackRowsNowPlaying();
        SyncDiscordPresence();
    }

    // ==================== CLEAN ACCOUNT UI & AUTOMATIC GOOGLE SIGN-IN ====================
    private void UpdateAccountUi()
    {
        if (_account.SignedIn)
        {
            AccountLabel.Text = _account.AccountName;
            AccountAvatar.DisplayName = _account.AccountName;
            if (!string.IsNullOrEmpty(_account.AvatarUrl) && Uri.TryCreate(_account.AvatarUrl, UriKind.Absolute, out var uri))
                AccountAvatar.ProfilePicture = MemoryHelper.CreateBoundedBitmap(uri, 32);
            else
                AccountAvatar.ProfilePicture = null;

            var flyout = new MenuFlyout();
            var infoItem = new MenuFlyoutItem
            {
                Text = string.IsNullOrEmpty(_account.AccountHandle)
                    ? _account.AccountName
                    : $"{_account.AccountName} ({_account.AccountHandle})",
                IsEnabled = false
            };
            var refreshItem = new MenuFlyoutItem
            {
                Text = L10n.Get("refresh"),
                Icon = new FontIcon { Glyph = "\uE72C" }
            };
            refreshItem.Click += (_, _) =>
            {
                _homeCache = null;
                _exploreCache = null;
                _libraryCache = null;
                InvalidateAllPageCaches();
                ReloadActivePage();
            };
            var signOutItem = new MenuFlyoutItem
            {
                Text = L10n.Get("sign_out"),
                Icon = new FontIcon { Glyph = "\uF3B1" }
            };
            signOutItem.Click += async (_, _) => await SignOutCurrentAccountAsync(rebuildSettings: false);

            flyout.Items.Add(infoItem);
            flyout.Items.Add(new MenuFlyoutSeparator());
            flyout.Items.Add(refreshItem);
            flyout.Items.Add(signOutItem);
            AccountButton.Flyout = flyout;
        }
        else
        {
            AccountLabel.Text = L10n.Get("sign_in");
            AccountAvatar.ProfilePicture = null;
            AccountAvatar.DisplayName = "";
            AccountAvatar.Initials = "";
            AccountButton.Flyout = null;
        }
    }

    private async Task SignOutCurrentAccountAsync(bool rebuildSettings)
    {
        try
        {
            await ClearPremiumWebAudioSessionAsync();
            ClearVolatilePreload();
            CoreBridge.SignOut();
            _account = new AccountInfoDto(false, "", "", null, false);
            _homeCache = null;
            _exploreCache = null;
            _libraryCache = null;
            _likedVideoIds.Clear();
            _recentlyRemovedFromPlaylist.Clear();
            _recentPlaylistCoverOverrides.Clear();
            _resolvedTrackAlbums.Clear();
            _resolvingTrackAlbumIds.Clear();
            HomeCacheStore.Clear();
            InvalidateAllPageCaches(clearBitmaps: true);
            UpdateAccountUi();
            UpdateLikeButtonState();
            if (rebuildSettings)
                ScheduleSettingsRebuildIfActive();
            else
                ReloadActivePage();
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"SignOut error: {ex.Message}");
        }
    }

    private void AccountButton_Click(object sender, RoutedEventArgs e)
    {
        if (_account.SignedIn) return;
        OpenAutomaticSignIn();
    }

    private void OpenAutomaticSignIn()
    {
        if (_signInWindow is not null)
        {
            try { _signInWindow.Activate(); return; }
            catch { _signInWindow = null; }
        }

        var signInWin = new SignInWindow(EffectiveElementTheme);
        _signInWindow = signInWin;
        signInWin.Closed += (_, _) =>
        {
            if (_signInWindow == signInWin) _signInWindow = null;
        };
        signInWin.CookiesCaptured += async cookieHeader =>
        {
            try
            {
                DispatcherQueue.TryEnqueue(() => AccountLabel.Text = L10n.Get("verifying"));
                var (acct, err) = await CoreBridge.SignInWithCookiesAsync(cookieHeader);
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (acct is not null && acct.SignedIn)
                    {
                        _account = acct;
                        _homeCache = null;
                        _exploreCache = null;
                        _libraryCache = null;
                        InvalidateAllPageCaches();
                        UpdateAccountUi();
                        ReloadActivePage();
                    }
                    else
                    {
                        UpdateAccountUi();
                        EnsureContentErrorBarLoaded();
                        if (_contentErrorBarLoaded)
                        {
                            ContentErrorBar.Title = L10n.Get("connection_error");
                            ContentErrorBar.Message = err ?? L10n.Get("sign_in");
                            ContentErrorBar.IsOpen = true;
                        }
                    }
                });
            }
            catch (Exception ex)
            {
                AudioQualityHelper.LogDiagnostic($"CookiesCaptured error: {ex.Message}");
            }
        };
        signInWin.Activate();
    }

    // ==================== INSTANT LIVE SEARCH ====================
    private sealed class SearchSuggestItem
    {
        public TrackDto Track { get; }
        public string Title => Track.Title;
        public string KindSubtitle => Track.SuggestSubtitle;
        public string DurationText => Track.IsSong ? Track.DurationText : string.Empty;
        public string ThumbnailUrl => Track.ThumbnailUrl;
        public BitmapImage? ThumbnailSource =>
            Uri.TryCreate(Track.ThumbnailUrl, UriKind.Absolute, out var uri)
                ? MemoryHelper.CreateBoundedBitmap(uri, 64)
                : null;
        public CornerRadius ThumbnailCornerRadius => Track.IsArtist ? new CornerRadius(24) : new CornerRadius(6);
        public Visibility PlayOverlayVisibility => Track.IsSong ? Visibility.Visible : Visibility.Collapsed;

        public SearchSuggestItem(TrackDto track) => Track = track;
        public override string ToString() => Track.Title;
    }

    private bool _searchBoxStyled;
    private bool _suggestContextMenuOpen;
    private bool _popupLightDismissSaved;
    private bool _savedPopupLightDismissValue = true;
    private long _contextMenuGen;
    private long _suggestBatchGen;
    private long _suggestRequestGen;
    private MenuFlyout? _activeContextFlyout;
    private FrameworkElement? _activeContextHighlightTarget;
    private Brush? _activeContextSavedBrush;
    private Microsoft.UI.Xaml.Controls.Primitives.Popup? _searchSuggestionsPopup;
    private ListView? _searchSuggestionsList;

    private static T? FindVisualDescendant<T>(DependencyObject root, string? name = null) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match && (name is null || (child is FrameworkElement fe && fe.Name == name)))
                return match;
            var nested = FindVisualDescendant<T>(child, name);
            if (nested is not null)
                return nested;
        }
        return null;
    }

    private static T? FindVisualAncestor<T>(DependencyObject? start) where T : DependencyObject
    {
        var cur = start;
        while (cur is not null)
        {
            if (cur is T match) return match;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return null;
    }

    private static Brush? GetElementBackground(FrameworkElement el) => el switch
    {
        Panel p => p.Background,
        Border b => b.Background,
        Control c => c.Background,
        _ => null
    };

    private static void SetElementBackground(FrameworkElement el, Brush? brush)
    {
        switch (el)
        {
            case Panel p: p.Background = brush; break;
            case Border b: b.Background = brush; break;
            case Control c: c.Background = brush; break;
        }
    }

    private void ClearContextHighlight()
    {
        if (_activeContextHighlightTarget is not null)
        {
            try { SetElementBackground(_activeContextHighlightTarget, _activeContextSavedBrush); } catch { }
            _activeContextHighlightTarget = null;
            _activeContextSavedBrush = null;
        }
    }

    private void ApplyContextHighlight(FrameworkElement? target)
    {
        ClearContextHighlight();
        if (target is null) return;
        try
        {
            _activeContextHighlightTarget = target;
            _activeContextSavedBrush = GetElementBackground(target);
            SetElementBackground(target, GetThemeBrush(ThemeBrushKind.SubtleFillSecondary));
        }
        catch { }
    }

    private void RestoreSearchPopupLightDismiss()
    {
        if (_searchSuggestionsPopup is not null && _popupLightDismissSaved)
        {
            try { _searchSuggestionsPopup.IsLightDismissEnabled = _savedPopupLightDismissValue; } catch { }
            _popupLightDismissSaved = false;
        }
    }

    private void TopTitleBarGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateTitleBarPassthroughRegions();
    }

    /// Marks interactive top-bar controls (SearchBox, Account, Settings, Back) as passthrough regions
    /// so EVERY empty pixel across the entire titlebar (including the gap between SearchBox and Account/Settings)
    /// drags the window natively like Windows 11 Settings!
    private void UpdateTitleBarPassthroughRegions()
    {
        try
        {
            if (Content?.XamlRoot is null || AppWindow is null) return;
            double scale = Content.XamlRoot.RasterizationScale;
            if (scale <= 0) scale = 1.0;

            var nonClient = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
            if (_isFullScreen || _isMiniPlayer)
            {
                nonClient.ClearRegionRects(NonClientRegionKind.Passthrough);
                return;
            }

            var rects = new List<RectInt32>();
            void AddElementRect(FrameworkElement? fe)
            {
                if (fe is null || fe.Visibility != Visibility.Visible || fe.ActualWidth <= 0 || fe.ActualHeight <= 0)
                    return;
                var pt = fe.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, 0));
                int x = (int)Math.Floor(pt.X * scale);
                int y = (int)Math.Floor(pt.Y * scale);
                int w = (int)Math.Ceiling(fe.ActualWidth * scale);
                int h = (int)Math.Ceiling(fe.ActualHeight * scale);
                if (w > 0 && h > 0)
                    rects.Add(new RectInt32(x, y, w, h));
            }

            AddElementRect(CompactClosePlayerButton);
            AddElementRect(SearchBox);
            AddElementRect(TopRightActionsPanel);

            nonClient.SetRegionRects(NonClientRegionKind.Passthrough, rects.ToArray());
        }
        catch { }
    }

    private void StyleSearchSuggestionsPopup()
    {
        try
        {
            bool isDark = IsDarkTheme;
            bool isOled = IsOledTheme;
            bool isLight = !isDark;
            var theme = EffectiveElementTheme;

            // Reuse a single persistent AcrylicBrush instance keyed by (Theme, IsOled) so switching Dark <-> OLED
            // updates the tint cleanly while keeping WinUI DComp's blur shader warm!
            var popupKey = (theme, isOled);
            if (_searchPopupAcrylicBrush is null || _searchPopupAcrylicKey != popupKey)
            {
                _searchPopupAcrylicKey = popupKey;
                _searchPopupAcrylicBrush = new AcrylicBrush
                {
                    TintColor = isLight
                        ? ColorHelper.FromArgb(255, 249, 250, 253)
                        : (isOled ? ColorHelper.FromArgb(255, 18, 18, 22) : ColorHelper.FromArgb(255, 32, 32, 38)),
                    TintOpacity = isLight ? 0.74 : 0.48,
                    TintLuminosityOpacity = isLight ? 0.86 : 0.66,
                    AlwaysUseFallback = false,
                    FallbackColor = isLight
                        ? ColorHelper.FromArgb(242, 249, 250, 253)
                        : (isOled ? ColorHelper.FromArgb(236, 16, 16, 20) : ColorHelper.FromArgb(216, 32, 32, 38))
                };
            }

            if (_searchSuggestionsPopup is not null)
            {
                // Constrain popup inside the root visual tree so WinUI 3 AcrylicBrush performs real
                // live in-app Gaussian blur over the window content (just like Microsoft Store!).
                _searchSuggestionsPopup.ShouldConstrainToRootBounds = true;
                if (_searchSuggestionsPopup.Child is FrameworkElement popupFe)
                    popupFe.RequestedTheme = theme;
            }

            Border? container = null;
            if (_searchSuggestionsPopup?.Child is DependencyObject popupRoot)
            {
                container = FindVisualDescendant<Border>(popupRoot, "SuggestionsContainer")
                    ?? (popupRoot as Border);
            }
            container ??= FindVisualDescendant<Border>(SearchBox, "SuggestionsContainer");
            if (container is null && Content?.XamlRoot is not null)
            {
                foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(Content.XamlRoot))
                {
                    if (popup.Child is DependencyObject pChild)
                    {
                        var found = FindVisualDescendant<Border>(pChild, "SuggestionsContainer");
                        if (found is not null)
                        {
                            container = found;
                            break;
                        }
                    }
                }
            }

            if (container is not null)
            {
                container.RequestedTheme = theme;
                if (!ReferenceEquals(container.Background, _searchPopupAcrylicBrush))
                    container.Background = _searchPopupAcrylicBrush;
                container.CornerRadius = new CornerRadius(12);
                container.BorderBrush = new SolidColorBrush(isLight
                    ? ColorHelper.FromArgb(28, 0, 0, 0)
                    : ColorHelper.FromArgb(46, 255, 255, 255));
                container.BorderThickness = new Thickness(1);
                container.Padding = new Thickness(6);
                container.Translation = new System.Numerics.Vector3(0, 0, 32);
                container.Shadow ??= new ThemeShadow();
            }

            if (_searchSuggestionsList is not null)
            {
                _searchSuggestionsList.Background = new SolidColorBrush(Colors.Transparent);
            }
        }
        catch { }
    }

    private void SearchBox_Loaded(object sender, RoutedEventArgs e)
    {
        if (_searchBoxStyled) return;
        _searchBoxStyled = true;

        try
        {
            // Match the app's rounded-square Fluent style on the inner SearchBox TextBox
            var textBox = FindVisualDescendant<TextBox>(SearchBox);
            if (textBox is not null)
            {
                textBox.CornerRadius = new CornerRadius(8);
                textBox.Padding = new Thickness(12, 6, 8, 6);
                textBox.VerticalContentAlignment = VerticalAlignment.Center;
                textBox.GotFocus += (_, _) => ReopenSearchSuggestionsIfNeeded();
                textBox.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) =>
                {
                    if (!SearchBox.IsSuggestionListOpen)
                        ReopenSearchSuggestionsIfNeeded();
                }), handledEventsToo: true);
            }

            var popup = FindVisualDescendant<Microsoft.UI.Xaml.Controls.Primitives.Popup>(SearchBox, "SuggestionsPopup");
            _searchSuggestionsPopup = popup;
            if (popup is not null)
            {
                popup.ShouldConstrainToRootBounds = true;

                popup.Closed += (_, _) =>
                {
                    // Clean up any lingering context highlight when the search dropdown closes
                    if (!_suggestContextMenuOpen)
                        ClearContextHighlight();
                };

                popup.Opened += (_, _) =>
                {
                    try
                    {
                        if (popup.Child is DependencyObject pChild)
                        {
                            var list = FindVisualDescendant<ListView>(pChild, "SuggestionsList")
                                ?? FindVisualDescendant<ListView>(pChild);
                            _searchSuggestionsList = list;
                            if (list is not null && list.Tag is not string)
                            {
                                list.Tag = "right_click_guarded";
                                list.AllowFocusOnInteraction = false;
                                list.Background = new SolidColorBrush(Colors.Transparent);
                                list.ContainerContentChanging += (_, cArgs) =>
                                {
                                    if (cArgs.ItemContainer is ListViewItem lvi)
                                    {
                                        lvi.AllowFocusOnInteraction = false;
                                        lvi.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                                        lvi.CornerRadius = new CornerRadius(8);
                                        lvi.Margin = new Thickness(0, 1, 0, 1);
                                        lvi.Padding = new Thickness(2, 0, 2, 0);
                                        lvi.MinHeight = 64;

                                        // Smooth top-to-bottom staggered cascade when a new batch of search results arrives
                                        if (!cArgs.InRecycleQueue && cArgs.ItemIndex >= 0 && cArgs.ItemIndex < 10)
                                        {
                                            long curBatch = _suggestBatchGen;
                                            if (lvi.Tag is not long prevBatch || prevBatch != curBatch)
                                            {
                                                lvi.Tag = curBatch;
                                                PlayStaggeredRowEntrance(lvi, cArgs.ItemIndex, fromY: -6.0, stepMs: 14, durationMs: 130);
                                            }
                                        }
                                    }
                                };
                                // Catch right-clicks on ListViewItem padding outside the inner DataTemplate Grid
                                list.RightTapped += (_, rt) =>
                                {
                                    if (rt.Handled) return;
                                    var lvi = FindVisualAncestor<ListViewItem>(rt.OriginalSource as DependencyObject);
                                    TrackDto? foundTrack = (lvi?.Content as SearchSuggestItem)?.Track
                                        ?? lvi?.Content as TrackDto;
                                    if (foundTrack is not null)
                                    {
                                        rt.Handled = true;
                                        var anchor = Content as UIElement ?? (UIElement)SearchBox;
                                        var rowGrid = lvi is not null ? FindVisualDescendant<Grid>(lvi) : null;
                                        ShowSuggestTrackContextMenu(foundTrack, rt.GetPosition(anchor), (FrameworkElement?)rowGrid ?? lvi);
                                    }
                                };
                            }
                        }
                    }
                    catch { }

                    StyleSearchSuggestionsPopup();
                };
            }

            StyleSearchSuggestionsPopup();
        }
        catch { }
    }

    private MenuFlyout BuildSuggestContextFlyout(TrackDto track)
    {
        if (track.IsArtist)
        {
            var flyout = new MenuFlyout();
            var openArtist = new MenuFlyoutItem
            {
                Text = L10n.Get("ctx_go_to_artist"),
                Icon = new FontIcon { Glyph = "\uE77B" }
            };
            openArtist.Click += (_, _) =>
            {
                SearchBox.IsSuggestionListOpen = false;
                _ = OpenArtistAsync(track.BrowseId, track.Title);
            };
            flyout.Items.Add(openArtist);
            return flyout;
        }

        if (!track.IsSong && !string.IsNullOrEmpty(track.BrowseId))
        {
            var flyout = new MenuFlyout();
            var openCol = new MenuFlyoutItem
            {
                Text = track.IsAlbum ? L10n.Get("ctx_go_to_album") : L10n.Get("ctx_open_playlist"),
                Icon = new FontIcon { Glyph = track.IsAlbum ? "\uE93C" : "\uE8F1" }
            };
            openCol.Click += (_, _) =>
            {
                SearchBox.IsSuggestionListOpen = false;
                _ = OpenCollectionAsync(track.BrowseId, track.Title);
            };
            flyout.Items.Add(openCol);
            return flyout;
        }

        return BuildTrackContextFlyout(track, editablePlaylistId: null, isFromSuggestPopup: true);
    }

    private void ShowSuggestTrackContextMenu(TrackDto track, Windows.Foundation.Point posOnAnchor, FrameworkElement? rowElement)
    {
        long gen = ++_contextMenuGen;

        // If a context menu is already open, close it cleanly first and open the new one on the next UI tick.
        // This eliminates WinUI 3 light-dismiss deadlocks/freezes when right-clicking rapidly!
        if (_activeContextFlyout is not null)
        {
            try { _activeContextFlyout.Hide(); } catch { }
            _activeContextFlyout = null;
            ClearContextHighlight();

            DispatcherQueue.TryEnqueue(() =>
            {
                if (gen != _contextMenuGen) return;
                OpenSuggestContextMenuCore(track, posOnAnchor, rowElement, gen);
            });
            return;
        }

        OpenSuggestContextMenuCore(track, posOnAnchor, rowElement, gen);
    }

    private void OpenSuggestContextMenuCore(TrackDto track, Windows.Foundation.Point posOnAnchor, FrameworkElement? rowElement, long gen)
    {
        try
        {
            if (gen != _contextMenuGen) return;
            _suggestContextMenuOpen = true;

            if (_searchSuggestionsPopup is not null && !_popupLightDismissSaved)
            {
                _savedPopupLightDismissValue = _searchSuggestionsPopup.IsLightDismissEnabled;
                _popupLightDismissSaved = true;
                _searchSuggestionsPopup.IsLightDismissEnabled = false;
            }

            // Keep the right-clicked row visually highlighted while the context menu is open!
            ApplyContextHighlight(rowElement);

            var flyout = BuildSuggestContextFlyout(track);
            if (_searchSuggestionsList is not null)
                flyout.OverlayInputPassThroughElement = _searchSuggestionsList;

            _activeContextFlyout = flyout;
            flyout.Closed += (_, _) =>
            {
                if (ReferenceEquals(_activeContextFlyout, flyout))
                    _activeContextFlyout = null;

                // Only clear highlight and restore popup light-dismiss if no newer context menu replaced this one
                if (gen == _contextMenuGen)
                {
                    _suggestContextMenuOpen = false;
                    ClearContextHighlight();
                    RestoreSearchPopupLightDismiss();
                }
            };

            // Transient ShowMode keeps keyboard focus on SearchBox so AutoSuggestBox never collapses
            // its acrylic suggestions popup while the right-click menu is open!
            var anchor = Content as FrameworkElement ?? (FrameworkElement)SearchBox;
            flyout.ShowAt(anchor, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions
            {
                Position = posOnAnchor,
                ShowMode = Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowMode.Transient
            });
        }
        catch
        {
            if (gen == _contextMenuGen)
            {
                _suggestContextMenuOpen = false;
                _activeContextFlyout = null;
                ClearContextHighlight();
                RestoreSearchPopupLightDismiss();
            }
        }
    }

    private void ShowManagedContextMenu(MenuFlyout flyout, FrameworkElement host, Windows.Foundation.Point? position = null)
    {
        long gen = ++_contextMenuGen;

        if (_activeContextFlyout is not null)
        {
            try { _activeContextFlyout.Hide(); } catch { }
            _activeContextFlyout = null;
            ClearContextHighlight();

            DispatcherQueue.TryEnqueue(() =>
            {
                if (gen != _contextMenuGen) return;
                OpenManagedContextMenuCore(flyout, host, position, gen);
            });
            return;
        }

        OpenManagedContextMenuCore(flyout, host, position, gen);
    }

    private void OpenManagedContextMenuCore(MenuFlyout flyout, FrameworkElement host, Windows.Foundation.Point? position, long gen)
    {
        try
        {
            if (gen != _contextMenuGen) return;
            ApplyContextHighlight(host);
            _activeContextFlyout = flyout;
            flyout.Closed += (_, _) =>
            {
                if (ReferenceEquals(_activeContextFlyout, flyout))
                    _activeContextFlyout = null;
                if (gen == _contextMenuGen)
                    ClearContextHighlight();
            };

            if (position.HasValue)
                flyout.ShowAt(host, position.Value);
            else
                flyout.ShowAt(host);
        }
        catch
        {
            if (gen == _contextMenuGen)
            {
                _activeContextFlyout = null;
                ClearContextHighlight();
            }
        }
    }

    private void SuggestItem_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement fe) return;
        var track = (fe.Tag as SearchSuggestItem)?.Track ?? fe.Tag as TrackDto;
        if (track is null) return;
        var anchor = Content as UIElement ?? (UIElement)SearchBox;
        ShowSuggestTrackContextMenu(track, e.GetPosition(anchor), fe);
    }

    private void ClearSearchBoxSelection()
    {
        _suggestCts?.Cancel();
        ++_suggestRequestGen;
        SearchBox.IsSuggestionListOpen = false;
        SearchBox.ItemsSource = null;
        SearchBox.Text = string.Empty;
        MainContentScroll.Focus(FocusState.Programmatic);
    }

    private void ReopenSearchSuggestionsIfNeeded()
    {
        if (_suggestContextMenuOpen) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_suggestContextMenuOpen || SearchBox.FocusState == FocusState.Unfocused) return;
            var q = SearchBox.Text?.Trim() ?? string.Empty;
            if (q.Length < 2) return;

            // 0ms instant reopen from cache when re-focusing a SearchBox that already has text!
            if (_suggestCache.TryGetValue(q, out var cachedSug)
                && (DateTime.UtcNow - cachedSug.CachedAt).TotalMinutes < 5.0
                && cachedSug.Tracks.Count > 0)
            {
                _suggestBatchGen++;
                SearchBox.ItemsSource = cachedSug.Tracks.Take(8).Select(t => new SearchSuggestItem(t)).ToList();
                SearchBox.IsSuggestionListOpen = true;
                return;
            }

            _ = LoadSearchSuggestionsAsync(SearchBox, q, debounceMs: 0, forceOpen: true);
        });
    }

    private async Task LoadSearchSuggestionsAsync(AutoSuggestBox sender, string q, int debounceMs, bool forceOpen)
    {
        var oldSuggestCts = _suggestCts;
        try { oldSuggestCts?.Cancel(); oldSuggestCts?.Dispose(); } catch { }
        long reqGen = ++_suggestRequestGen;
        _suggestCts = new CancellationTokenSource();
        var token = _suggestCts.Token;

        try
        {
            if (debounceMs > 0)
            {
                await Task.Delay(debounceMs, token);
                if (token.IsCancellationRequested || reqGen != _suggestRequestGen) return;
            }

            var (tracks, _) = await CoreBridge.SearchSuggestionsAsync(q);
            if (token.IsCancellationRequested || reqGen != _suggestRequestGen) return;
            if (!string.Equals(sender.Text?.Trim() ?? string.Empty, q, StringComparison.Ordinal)) return;

            if (tracks is not null && tracks.Count > 0)
            {
                BoundedCacheHelper.SetWithTimestamp(_suggestCache, q, (tracks, DateTime.UtcNow), 32, v => v.Item2);
                _suggestBatchGen++;
                sender.ItemsSource = tracks.Take(8).Select(t => new SearchSuggestItem(t)).ToList();
                if (forceOpen && sender.FocusState != FocusState.Unfocused)
                    sender.IsSuggestionListOpen = true;
            }
            else
            {
                sender.ItemsSource = null;
                sender.IsSuggestionListOpen = false;
            }
        }
        catch (TaskCanceledException) { }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"LoadSearchSuggestionsAsync error: {ex.Message}");
        }
    }

    private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        _suppressSuggestSubmitUntilTick = 0;

        var q = sender.Text?.Trim() ?? string.Empty;
        if (q.Length < 2)
        {
            var prev = _suggestCts;
            _suggestCts = null;
            try { prev?.Cancel(); prev?.Dispose(); } catch { }
            ++_suggestRequestGen;
            sender.ItemsSource = null;
            sender.IsSuggestionListOpen = false;
            return;
        }

        // 0ms instant hit from 32-entry LRU cache (makes backspacing & repeat queries instantaneous!)
        if (_suggestCache.TryGetValue(q, out var cachedSug)
            && (DateTime.UtcNow - cachedSug.CachedAt).TotalMinutes < 5.0
            && cachedSug.Tracks.Count > 0)
        {
            var prev = _suggestCts;
            _suggestCts = null;
            try { prev?.Cancel(); prev?.Dispose(); } catch { }
            ++_suggestRequestGen;
            _suggestBatchGen++;
            sender.ItemsSource = cachedSug.Tracks.Take(8).Select(t => new SearchSuggestItem(t)).ToList();
            sender.IsSuggestionListOpen = true;
            return;
        }

        // Fast 75ms debounce + lightweight /music/get_search_suggestions endpoint!
        _ = LoadSearchSuggestionsAsync(sender, q, debounceMs: 75, forceOpen: true);
    }

    private void SuggestCover_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Grid g && g.FindName("SuggestPlayOverlay") is UIElement overlay && overlay.Visibility == Visibility.Visible)
        {
            AnimateOpacity(overlay, 1.0, 120);
        }
    }

    private void SuggestCover_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Grid g && g.FindName("SuggestPlayOverlay") is UIElement overlay && overlay.Visibility == Visibility.Visible)
        {
            AnimateOpacity(overlay, 0.0, 120);
        }
    }

    private void SuggestCover_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        var track = (fe.Tag as SearchSuggestItem)?.Track ?? fe.Tag as TrackDto;
        if (track is null || !track.IsSong) return;

        e.Handled = true;
        // Suppress only an immediate synthetic QuerySubmitted within 250ms (never eat a later unrelated Enter!)
        _suppressSuggestSubmitUntilTick = Environment.TickCount64 + 250;
        ClearSearchBoxSelection();
        _ = PlayTrackAsync(track, resetQueue: true);
    }

    private static void PlayStaggeredRowEntrance(FrameworkElement target, int index, double fromY = -8.0, int stepMs = 30, int durationMs = 230)
    {
        try
        {
            var tt = new TranslateTransform { Y = fromY };
            target.RenderTransform = tt;
            target.Opacity = 0;

            var beginTime = TimeSpan.FromMilliseconds(Math.Clamp(index, 0, 14) * stepMs);
            var dur = new Duration(TimeSpan.FromMilliseconds(durationMs));
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

            var sb = new Storyboard();

            var op = new DoubleAnimation
            {
                From = 0,
                To = 1,
                BeginTime = beginTime,
                Duration = dur,
                EasingFunction = ease
            };
            Storyboard.SetTarget(op, target);
            Storyboard.SetTargetProperty(op, "Opacity");
            sb.Children.Add(op);

            var ty = new DoubleAnimation
            {
                From = fromY,
                To = 0,
                BeginTime = beginTime,
                Duration = dur,
                EasingFunction = ease
            };
            Storyboard.SetTarget(ty, tt);
            Storyboard.SetTargetProperty(ty, "Y");
            sb.Children.Add(ty);

            sb.Begin();
        }
        catch
        {
            target.Opacity = 1;
        }
    }

    private static void AnimateOpacity(UIElement target, double toOpacity, int durationMs)
    {
        try
        {
            var anim = new DoubleAnimation
            {
                To = toOpacity,
                Duration = new Duration(TimeSpan.FromMilliseconds(durationMs)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            var sb = new Storyboard();
            Storyboard.SetTarget(anim, target);
            Storyboard.SetTargetProperty(anim, "Opacity");
            sb.Children.Add(anim);
            sb.Begin();
        }
        catch
        {
            target.Opacity = toOpacity;
        }
    }

    private void SearchBox_SuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        if (_suggestContextMenuOpen) return;
        // UpdateTextOnSelect="False" keeps the typed query untouched during keyboard navigation;
        // selecting an item clears the search box cleanly once in QuerySubmitted.
    }

    private void SearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (_suggestContextMenuOpen) return;
        // Cancel any pending live-suggest debounce immediately so submitting never triggers 2 requests!
        var prev = _suggestCts;
        _suggestCts = null;
        try { prev?.Cancel(); prev?.Dispose(); } catch { }

        if (_suppressSuggestSubmitUntilTick > 0 && Environment.TickCount64 <= _suppressSuggestSubmitUntilTick)
        {
            _suppressSuggestSubmitUntilTick = 0;
            return;
        }
        _suppressSuggestSubmitUntilTick = 0;

        var chosen = (args.ChosenSuggestion as SearchSuggestItem)?.Track ?? args.ChosenSuggestion as TrackDto;
        if (chosen is not null)
        {
            ClearSearchBoxSelection();
            if (chosen.IsArtist)
                _ = OpenArtistAsync(chosen.BrowseId, chosen.Title);
            else if (!string.IsNullOrEmpty(chosen.BrowseId))
                _ = OpenCollectionAsync(chosen.BrowseId, chosen.Title);
            else
                _ = GoToAlbumAsync(chosen, highlightVideoId: chosen.VideoId);
            return;
        }

        var q = args.QueryText?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(q)) return;
        sender.IsSuggestionListOpen = false;
        _currentSearchQuery = q;
        _ = ExecuteSearchAsync(q, _currentSearchFilter);
    }

    // GPU Composition alpha-masked + Win2D Gaussian-blurred Artist Hero backdrop resources (disposed cleanly on page leave)
    private CompositionEffectFactory? _artistHeroBlurFactory;
    private CompositionEffectBrush? _artistHeroBlurBrush;
    private CompositionSurfaceBrush? _artistHeroSurfaceBrush;
    private CompositionLinearGradientBrush? _artistHeroMaskGradient;
    private LoadedImageSurface? _artistHeroLoadedSurface;
    private SpriteVisual? _artistHeroPhotoVisual;
    private SpriteVisual? _artistHeroVignetteVisual;
    private bool _backButtonOverArtistStyle;

    // ==================== NAVIGATION ====================
    private void ApplyMainNavBarPillStyle(bool overArtistBanner = false)
    {
        bool isDark = IsDarkTheme;
        bool isLight = !isDark;
        bool isOled = IsOledTheme;

        // Pure translucent neutral fill (no in-app AcrylicBrush sampling stale backdrop colors):
        // lets the real Windows 11 Mica/Acrylic window shine straight through on Home/Explore/Library,
        // and gently deepens over Artist photos so the tabs + Back button stay crisp and legible!
        Windows.UI.Color bg;
        if (overArtistBanner)
        {
            bg = isOled
                ? ColorHelper.FromArgb(190, 12, 12, 16)
                : isLight
                    ? ColorHelper.FromArgb(228, 252, 252, 255)
                    : ColorHelper.FromArgb(165, 22, 22, 28);
        }
        else
        {
            bg = isOled
                ? ColorHelper.FromArgb(22, 255, 255, 255)
                : isLight
                    ? ColorHelper.FromArgb(196, 255, 255, 255)
                    : ColorHelper.FromArgb(18, 255, 255, 255);
        }

        var pillBrush = new SolidColorBrush(bg);
        MainNavBarPill.Background = pillBrush;
        if (isLight)
        {
            MainNavBarPill.BorderBrush = new SolidColorBrush(overArtistBanner
                ? ColorHelper.FromArgb(24, 0, 0, 0)
                : ColorHelper.FromArgb(18, 0, 0, 0));
            MainNavBarPill.BorderThickness = new Thickness(1);
        }
        else
        {
            MainNavBarPill.BorderBrush = null;
            MainNavBarPill.BorderThickness = new Thickness(0);
        }

        if (overArtistBanner)
        {
            var hoverColor = isOled
                ? ColorHelper.FromArgb(218, 30, 30, 38)
                : isLight
                    ? ColorHelper.FromArgb(245, 255, 255, 255)
                    : ColorHelper.FromArgb(198, 42, 42, 52);
            var pressedColor = isOled
                ? ColorHelper.FromArgb(204, 22, 22, 28)
                : isLight
                    ? ColorHelper.FromArgb(220, 236, 238, 245)
                    : ColorHelper.FromArgb(180, 30, 30, 38);

            var hoverBrush = new SolidColorBrush(hoverColor);
            var pressedBrush = new SolidColorBrush(pressedColor);
            var borderBrush = isLight
                ? new SolidColorBrush(ColorHelper.FromArgb(24, 0, 0, 0))
                : new SolidColorBrush(Colors.Transparent);
            var primaryFg = GetThemeBrush(ThemeBrushKind.TextPrimary);

            BackButton.Background = pillBrush;
            BackButton.BorderBrush = isLight ? borderBrush : null;
            BackButton.BorderThickness = new Thickness(isLight ? 1 : 0);
            BackButton.Foreground = primaryFg;
            BackButton.Resources["ButtonBackground"] = pillBrush;
            BackButton.Resources["ButtonBackgroundPointerOver"] = hoverBrush;
            BackButton.Resources["ButtonBackgroundPressed"] = pressedBrush;
            BackButton.Resources["ButtonBorderBrush"] = borderBrush;
            BackButton.Resources["ButtonBorderBrushPointerOver"] = borderBrush;
            BackButton.Resources["ButtonBorderBrushPressed"] = borderBrush;
            BackButton.Resources["ButtonForeground"] = primaryFg;
            BackButton.Resources["ButtonForegroundPointerOver"] = primaryFg;
            BackButton.Resources["ButtonForegroundPressed"] = primaryFg;
            _backButtonOverArtistStyle = true;
        }
        else if (_backButtonOverArtistStyle)
        {
            _backButtonOverArtistStyle = false;
            BackButton.Resources.Remove("ButtonBackground");
            BackButton.Resources.Remove("ButtonBackgroundPointerOver");
            BackButton.Resources.Remove("ButtonBackgroundPressed");
            BackButton.Resources.Remove("ButtonBorderBrush");
            BackButton.Resources.Remove("ButtonBorderBrushPointerOver");
            BackButton.Resources.Remove("ButtonBorderBrushPressed");
            BackButton.Resources.Remove("ButtonForeground");
            BackButton.Resources.Remove("ButtonForegroundPointerOver");
            BackButton.Resources.Remove("ButtonForegroundPressed");
            BackButton.ClearValue(Control.BackgroundProperty);
            BackButton.ClearValue(Control.BorderBrushProperty);
            BackButton.ClearValue(Control.BorderThicknessProperty);
            BackButton.ClearValue(Control.ForegroundProperty);
        }
    }

    private void ClearArtistHeroBackdrop()
    {
        if (_artistHeroLoaded && ArtistHeroBackdropLayer is not null)
        {
            ArtistHeroBackdropLayer.Visibility = Visibility.Collapsed;
            ArtistHeroBackdropLayer.Opacity = 1.0;
            ArtistHeroBackdropTransform.Y = 0;
            ArtistHeroTextVignette.Opacity = 1.0;

            try { ElementCompositionPreview.SetElementChildVisual(ArtistHeroPhotoSurface, null); } catch { }
            try { ElementCompositionPreview.SetElementChildVisual(ArtistHeroTextVignette, null); } catch { }
        }

        try { _artistHeroPhotoVisual?.Brush?.Dispose(); } catch { }
        try { _artistHeroPhotoVisual?.Dispose(); } catch { }
        _artistHeroPhotoVisual = null;

        try { _artistHeroMaskGradient?.Dispose(); } catch { }
        _artistHeroMaskGradient = null;

        try { _artistHeroBlurBrush?.Dispose(); } catch { }
        _artistHeroBlurBrush = null;

        try { _artistHeroSurfaceBrush?.Dispose(); } catch { }
        _artistHeroSurfaceBrush = null;

        try { _artistHeroVignetteVisual?.Brush?.Dispose(); } catch { }
        try { _artistHeroVignetteVisual?.Dispose(); } catch { }
        _artistHeroVignetteVisual = null;

        try { _artistHeroLoadedSurface?.Dispose(); } catch { }
        _artistHeroLoadedSurface = null;

        PageHeaderTitle.Visibility = Visibility.Visible;
        PageHeaderTitle.Opacity = 1.0;

        ApplyMainNavBarPillStyle(overArtistBanner: false);
    }

    private string? GetCurrentScrollPageKey() => _activePage switch
    {
        "home" => "home",
        "explore" => "explore",
        "library" => GetCurrentLibraryTabIndex() switch
        {
            1 => "library:songs",
            2 => "library:albums",
            3 => "library:artists",
            4 => "library:liked",
            5 => "library:uploads",
            _ => "library:playlists"
        },
        "search" when !string.IsNullOrWhiteSpace(_currentSearchQuery)
            => $"search:{_currentSearchFilter}::{_currentSearchQuery.Trim().ToLowerInvariant()}",
        _ => null
    };

    private void SaveCurrentPageScrollOffset()
    {
        if (_suppressScrollSave) return;
        var key = GetCurrentScrollPageKey();
        if (key is null) return;
        BoundedCacheHelper.SetCapped(_pageScrollOffsets, key, Math.Max(0, MainContentScroll.VerticalOffset), 64);
    }

    private void PreserveCurrentPageIfEligible(string? keyOverride = null)
    {
        if (_activePage is not ("home" or "explore" or "library")) return;
        if (_activePage == "library" && !_account.SignedIn) return;
        if (_isContentLoading || ContentLoadingRing.IsActive || MainContentStack.Children.Count == 0) return;

        var key = keyOverride ?? GetCurrentScrollPageKey();
        if (key is null) return;

        // Release any older preserved snapshot for this key before replacing
        InvalidatePreservedPage(key);

        var elements = new List<UIElement>(MainContentStack.Children.Count);
        for (int i = 0; i < MainContentStack.Children.Count; i++)
            elements.Add(MainContentStack.Children[i]);

        // Detach cleanly WITHOUT clearing Image.Source so decoded GPU textures stay ready on frame 0!
        MainContentStack.Children.Clear();
        _preservedPages[key] = elements;
        _preservedPageOrder.Remove(key);
        _preservedPageOrder.AddFirst(key);

        // Cap preserved visual trees to MaxPreservedPages (3) so GPU/XAML RAM stays strictly bounded!
        while (_preservedPageOrder.Count > MaxPreservedPages && _preservedPageOrder.Last is { } oldest)
        {
            var evictKey = oldest.Value;
            _preservedPageOrder.RemoveLast();
            if (evictKey != key)
                InvalidatePreservedPage(evictKey);
        }

        if (_deferredShelfHydrators.Count > 0)
        {
            _preservedDeferredHydrators[key] = new List<(int ShelfIndex, Action Hydrate)>(_deferredShelfHydrators);
            _deferredShelfHydrators.Clear();
        }

        if (_renderedTrackRows.Count > 0)
        {
            foreach (var row in _renderedTrackRows)
            {
                try { row.EqualizerStoryboard?.Stop(); } catch { }
            }
            _preservedTrackRows[key] = new List<RenderedTrackRowVisual>(_renderedTrackRows);
            _renderedTrackRows.Clear();
        }
    }

    private bool TryRestorePreservedPage(string pageKey)
    {
        if (!_preservedPages.Remove(pageKey, out var elements) || elements.Count == 0)
            return false;

        foreach (var el in elements)
            MainContentStack.Children.Add(el);

        if (_preservedDeferredHydrators.Remove(pageKey, out var hydrators) && hydrators.Count > 0)
        {
            _deferredShelfHydrators.AddRange(hydrators);
        }

        if (_preservedTrackRows.Remove(pageKey, out var rows) && rows.Count > 0)
        {
            _renderedTrackRows.AddRange(rows);
            UpdateRenderedTrackRowsNowPlaying();
        }
        return true;
    }

    private void InvalidatePreservedPage(string pageKey)
    {
        _preservedPageOrder.Remove(pageKey);
        if (_preservedPages.Remove(pageKey, out var elements))
        {
            foreach (var el in elements)
                MemoryHelper.DetachImagesRecursive(el);
        }
        _preservedDeferredHydrators.Remove(pageKey);
        _preservedTrackRows.Remove(pageKey);
    }

    private void InvalidatePreservedPagesByPrefix(string prefix)
    {
        var keys = _preservedPages.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        foreach (var k in keys)
            InvalidatePreservedPage(k);
    }

    private void InvalidateCollectionCache(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        string norm = NormalizePlaylistKey(id);
        var toRemove = _collectionCache.Keys
            .Where(k => string.Equals(k, id, StringComparison.OrdinalIgnoreCase)
                     || string.Equals(NormalizePlaylistKey(k), norm, StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var k in toRemove)
            _collectionCache.Remove(k);
        _homeTasteDirty = true;
    }

    private void InvalidateAllPreservedVisualTrees()
    {
        foreach (var key in _preservedPages.Keys.ToList())
            InvalidatePreservedPage(key);
    }

    private void InvalidateAllPageCaches(bool clearBitmaps = false)
    {
        foreach (var key in _preservedPages.Keys.ToList())
            InvalidatePreservedPage(key);
        _pageScrollOffsets.Clear();
        _shelfCarouselOffsets.Clear();
        _collectionCache.Clear();
        _artistCache.Clear();
        _moodCache.Clear();
        _playlistRecCache.Clear();
        _savedAlbumOverrides.Clear();
        _suggestCache.Clear();
        _searchPageCache.Clear();
        if (clearBitmaps)
            MemoryHelper.ClearBitmapCache();
    }

    private void RestoreMainScrollOffset(double targetY, long navGen)
    {
        if (targetY <= 1.0) return;

        void ApplySnap()
        {
            if (navGen != _pageNavigationGen) return;
            try
            {
                _suppressScrollSave = true;
                MainContentStack.UpdateLayout();
                double maxH = MainContentScroll.ScrollableHeight;
                if (maxH > 0)
                {
                    double clamped = Math.Clamp(targetY, 0, maxH);
                    HydrateVisibleDeferredShelves(clamped, MainContentScroll.ViewportHeight);
                    MainContentScroll.ScrollTo(0, clamped, new ScrollingScrollOptions(ScrollingAnimationMode.Disabled));
                    _wheelRouter?.ResetTarget(MainContentScroll);
                    if (_activePage == "artist")
                        UpdateArtistHeroScrollVisuals(clamped);
                }
            }
            catch { }
            finally
            {
                _suppressScrollSave = false;
            }
        }

        // Immediate synchronous layout + snap so there is zero flash at y=0
        ApplySnap();

        // Deferred passes for virtualized / UniformGridLayout content (e.g. Explore Moods & Genres)
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
        {
            if (navGen != _pageNavigationGen) return;
            double desired = Math.Min(targetY, MainContentScroll.ScrollableHeight);
            if (Math.Abs(MainContentScroll.VerticalOffset - desired) > 2.0 || MainContentScroll.ScrollableHeight < targetY)
                ApplySnap();
        });

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (navGen != _pageNavigationGen) return;
            double desired = Math.Min(targetY, MainContentScroll.ScrollableHeight);
            if (Math.Abs(MainContentScroll.VerticalOffset - desired) > 2.0)
                ApplySnap();
        });
    }

    private void UpdateArtistHeroScrollVisuals(double y)
    {
        // Smoothly reveal sticky Artist name next to Back button ONLY after scrolling past the hero title
        double stickyT = Math.Clamp((y - 125.0) / 100.0, 0.0, 1.0);
        PageHeaderTitle.Opacity = stickyT;

        if (_artistHeroLoaded && ArtistHeroBackdropLayer is not null && ArtistHeroBackdropLayer.Visibility == Visibility.Visible)
        {
            double blurT = Math.Clamp(y / 320.0, 0.0, 1.0);
            double smoothBlur = blurT * blurT * (3.0 - 2.0 * blurT);
            double fadeT = Math.Clamp(y / 380.0, 0.0, 1.0);

            // Real 120 FPS Win2D GPU Gaussian blur (0 -> 26px) + soft fade + gentle parallax!
            try
            {
                _artistHeroBlurBrush?.Properties.InsertScalar("HeroBlur.BlurAmount", (float)(smoothBlur * 26.0));
            }
            catch { }

            ArtistHeroBackdropLayer.Opacity = Math.Pow(1.0 - fadeT, 1.35);
            ArtistHeroTextVignette.Opacity = Math.Max(0.0, 1.0 - Math.Clamp(y / 210.0, 0.0, 1.0));
            ArtistHeroBackdropTransform.Y = -Math.Round(Math.Min(48.0, y * 0.14));
        }
    }

    private void MainContentScroll_ViewChanged(ScrollView sender, object args)
    {
        if (!_suppressScrollSave)
        {
            var key = GetCurrentScrollPageKey();
            if (key is not null)
                BoundedCacheHelper.SetCapped(_pageScrollOffsets, key, Math.Max(0, sender.VerticalOffset), 64);
        }

        if (_activePage == "artist")
        {
            UpdateArtistHeroScrollVisuals(Math.Max(0, sender.VerticalOffset));
        }

        HydrateVisibleDeferredShelves(sender.VerticalOffset, sender.ViewportHeight);
    }

    private void HydrateVisibleDeferredShelves(double verticalOffset, double viewportHeight)
    {
        if (_deferredShelfHydrators.Count == 0) return;
        double bottomY = Math.Max(0, verticalOffset) + Math.Max(640, viewportHeight) + 260;
        int maxShelfIndex = (int)(bottomY / 225.0) + 1;
        for (int i = _deferredShelfHydrators.Count - 1; i >= 0; i--)
        {
            if (_deferredShelfHydrators[i].ShelfIndex <= maxShelfIndex)
            {
                var action = _deferredShelfHydrators[i].Hydrate;
                _deferredShelfHydrators.RemoveAt(i);
                action();
            }
        }
    }

    private static CompositionLinearGradientBrush CreateHeroBottomAlphaMask(Compositor compositor)
    {
        var mask = compositor.CreateLinearGradientBrush();
        mask.MappingMode = CompositionMappingMode.Relative;
        mask.StartPoint = new Vector2(0f, 0f);
        mask.EndPoint = new Vector2(0f, 1f);
        // Smooth cosine-eased 10-stop dissolve reaching true Alpha=0 at 0.92 (8% pure-zero safety buffer -> ZERO cutoff line!)
        mask.ColorStops.Add(compositor.CreateColorGradientStop(0.00f, ColorHelper.FromArgb(255, 255, 255, 255)));
        mask.ColorStops.Add(compositor.CreateColorGradientStop(0.30f, ColorHelper.FromArgb(255, 255, 255, 255)));
        mask.ColorStops.Add(compositor.CreateColorGradientStop(0.44f, ColorHelper.FromArgb(236, 255, 255, 255)));
        mask.ColorStops.Add(compositor.CreateColorGradientStop(0.56f, ColorHelper.FromArgb(192, 255, 255, 255)));
        mask.ColorStops.Add(compositor.CreateColorGradientStop(0.66f, ColorHelper.FromArgb(132, 255, 255, 255)));
        mask.ColorStops.Add(compositor.CreateColorGradientStop(0.75f, ColorHelper.FromArgb(74, 255, 255, 255)));
        mask.ColorStops.Add(compositor.CreateColorGradientStop(0.82f, ColorHelper.FromArgb(32, 255, 255, 255)));
        mask.ColorStops.Add(compositor.CreateColorGradientStop(0.88f, ColorHelper.FromArgb(9, 255, 255, 255)));
        mask.ColorStops.Add(compositor.CreateColorGradientStop(0.92f, ColorHelper.FromArgb(0, 255, 255, 255)));
        mask.ColorStops.Add(compositor.CreateColorGradientStop(1.00f, ColorHelper.FromArgb(0, 255, 255, 255)));
        return mask;
    }

    private void ApplyArtistHeroBackdrop(string? bannerUrl, bool compactHero)
    {
        ClearArtistHeroBackdrop();
        if (string.IsNullOrWhiteSpace(bannerUrl) || !Uri.TryCreate(bannerUrl, UriKind.Absolute, out var uri))
            return;

        EnsureArtistHeroLoaded();
        if (!_artistHeroLoaded || ArtistHeroBackdropLayer is null) return;

        ArtistHeroBackdropLayer.Height = compactHero ? 380.0 : 510.0;
        ArtistHeroBackdropLayer.Opacity = 1.0;
        ArtistHeroBackdropTransform.Y = 0;
        ArtistHeroTextVignette.Opacity = 1.0;

        var compositor = ElementCompositionPreview.GetElementVisual(ArtistHeroPhotoSurface).Compositor;

        // Clip MainContentBorder's inner host visual strictly to its bounds so -48px parallax
        // NEVER bleeds upward behind TopTitleBarGrid / SearchBox / Caption Buttons!
        if (MainContentBorder.Child is UIElement borderContent)
        {
            var hostVisual = ElementCompositionPreview.GetElementVisual(borderContent);
            hostVisual.Clip ??= compositor.CreateInsetClip(0, 0, 0, 0);
        }

        // 1. Crisp full-bleed artist photo routed through a live GPU GaussianBlurEffect (0px at top -> 26px on scroll)
        //    and masked to true Alpha=0 well before the bottom edge so zero horizontal cutoff line can ever appear!
        var loadedSurface = LoadedImageSurface.StartLoadFromUri(uri, new Windows.Foundation.Size(1280, 560));
        _artistHeroLoadedSurface = loadedSurface;

        var surfaceBrush = compositor.CreateSurfaceBrush(loadedSurface);
        surfaceBrush.Stretch = CompositionStretch.UniformToFill;
        surfaceBrush.HorizontalAlignmentRatio = 0.5f;
        surfaceBrush.VerticalAlignmentRatio = 0.0f;
        _artistHeroSurfaceBrush = surfaceBrush;

        CompositionBrush photoSourceBrush = surfaceBrush;
        try
        {
            if (_artistHeroBlurFactory is null)
            {
                var blurEffect = new GaussianBlurEffect
                {
                    Name = "HeroBlur",
                    BlurAmount = 0.0f,
                    BorderMode = EffectBorderMode.Hard,
                    Optimization = EffectOptimization.Balanced,
                    Source = new CompositionEffectSourceParameter("Photo")
                };
                _artistHeroBlurFactory = compositor.CreateEffectFactory(blurEffect, new[] { "HeroBlur.BlurAmount" });
            }
            var blurBrush = _artistHeroBlurFactory.CreateBrush();
            blurBrush.SetSourceParameter("Photo", surfaceBrush);
            blurBrush.Properties.InsertScalar("HeroBlur.BlurAmount", 0.0f);
            _artistHeroBlurBrush = blurBrush;
            photoSourceBrush = blurBrush;
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"ApplyArtistHeroBackdrop blur fallback: {ex.Message}");
        }

        var maskGradient = CreateHeroBottomAlphaMask(compositor);
        _artistHeroMaskGradient = maskGradient;
        var photoMaskBrush = compositor.CreateMaskBrush();
        photoMaskBrush.Source = photoSourceBrush;
        photoMaskBrush.Mask = maskGradient;

        var photoVisual = compositor.CreateSpriteVisual();
        photoVisual.Brush = photoMaskBrush;
        photoVisual.RelativeSizeAdjustment = Vector2.One;
        _artistHeroPhotoVisual = photoVisual;
        ElementCompositionPreview.SetElementChildVisual(ArtistHeroPhotoSurface, photoVisual);

        // 2. Soft radial readability vignette strictly inside y <= 0.86 (reaches Alpha=0 WELL before bottom edge -> zero seam!)
        var vignetteVisual = compositor.CreateSpriteVisual();
        vignetteVisual.RelativeSizeAdjustment = Vector2.One;
        _artistHeroVignetteVisual = vignetteVisual;
        RefreshArtistHeroVignetteForTheme();
        ElementCompositionPreview.SetElementChildVisual(ArtistHeroTextVignette, vignetteVisual);

        // 3. Matching translucent borderless pill on BOTH Home/Explore/Library AND BackButton (including opaque hover!)
        ApplyMainNavBarPillStyle(overArtistBanner: true);

        ArtistHeroBackdropLayer.Visibility = Visibility.Visible;
    }

    private void RefreshArtistHeroVignetteForTheme()
    {
        if (_artistHeroVignetteVisual is null) return;
        try
        {
            bool isLight = !IsDarkTheme;
            var compositor = _artistHeroVignetteVisual.Compositor;
            var oldBrush = _artistHeroVignetteVisual.Brush;
            var radialVignette = compositor.CreateRadialGradientBrush();
            radialVignette.MappingMode = CompositionMappingMode.Relative;
            // Mirror vignette anchor horizontally for RTL (Arabic) since DComp SpriteVisuals don't auto-mirror
            radialVignette.EllipseCenter = new Vector2(L10n.IsRtl() ? 0.84f : 0.16f, 0.42f);
            radialVignette.EllipseRadius = new Vector2(0.54f, 0.44f);
            var scrimRgb = isLight ? (byte)250 : (byte)10;
            radialVignette.ColorStops.Add(compositor.CreateColorGradientStop(0.00f, ColorHelper.FromArgb(isLight ? (byte)220 : (byte)160, scrimRgb, scrimRgb, scrimRgb)));
            radialVignette.ColorStops.Add(compositor.CreateColorGradientStop(0.52f, ColorHelper.FromArgb(isLight ? (byte)115 : (byte)68, scrimRgb, scrimRgb, scrimRgb)));
            radialVignette.ColorStops.Add(compositor.CreateColorGradientStop(1.00f, ColorHelper.FromArgb(0, scrimRgb, scrimRgb, scrimRgb)));
            _artistHeroVignetteVisual.Brush = radialVignette;
            try { oldBrush?.Dispose(); } catch { }
        }
        catch { }
    }

    private void ClearMainContent()
    {
        ClearContentSkeleton();
        _deferredShelfHydrators.Clear();
        _activeCollectionTracksPanel = null;
        _activeCollectionSubText = null;
        _activeCollectionOnTrackAdded = null;
        ClearArtistHeroBackdrop();
        MemoryHelper.ClearPanelAndReleaseImages(MainContentStack);
        MemoryHelper.TrimMemory(aggressive: false);
        ScheduleIdleMemoryTrim();
    }

    private void ResetMainScroll()
    {
        foreach (var row in _renderedTrackRows)
        {
            try { row.EqualizerStoryboard?.Stop(); } catch { }
        }
        _renderedTrackRows.Clear();
        _suppressScrollSave = true;
        try
        {
            _wheelRouter?.ResetTarget(MainContentScroll);
            MainContentScroll.ScrollTo(0, 0, new ScrollingScrollOptions(ScrollingAnimationMode.Disabled));
        }
        finally
        {
            _suppressScrollSave = false;
        }
    }

    // ==================== NATIVE FLUENT NAVIGATION TRANSITIONS ====================
    private static PageTransitionKind ResolveTabTransition(int oldIndex, int newIndex)
    {
        if (oldIndex < 0 || newIndex < 0 || oldIndex == newIndex)
            return PageTransitionKind.DrillIn;
        return newIndex > oldIndex ? PageTransitionKind.SlideFromRight : PageTransitionKind.SlideFromLeft;
    }

    private void SetPageHeaderTitle(string title, PageTransitionKind transition)
    {
        bool changed = !string.Equals(PageHeaderTitle.Text, title, StringComparison.Ordinal);
        PageHeaderTitle.Text = title;
        if (!changed || transition == PageTransitionKind.None) return;

        try
        {
            _pageTitleStoryboard?.Stop();
            _pageTitleStoryboard = null;

            double startX = transition switch
            {
                PageTransitionKind.SlideFromRight => 16.0,
                PageTransitionKind.SlideFromLeft => -16.0,
                _ => 0.0
            };
            double startY = transition == PageTransitionKind.DrillIn ? 10.0 : 0.0;

            PageHeaderTitle.Opacity = 0;
            PageTitleTransform.TranslateX = startX;
            PageTitleTransform.TranslateY = startY;

            var ease = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 5 };
            var sb = new Storyboard();

            var op = new DoubleAnimation
            {
                From = 0,
                To = 1,
                Duration = new Duration(TimeSpan.FromMilliseconds(180)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(op, PageHeaderTitle);
            Storyboard.SetTargetProperty(op, "Opacity");
            sb.Children.Add(op);

            if (Math.Abs(startX) > 0.1)
            {
                var tx = new DoubleAnimation
                {
                    From = startX,
                    To = 0,
                    Duration = new Duration(TimeSpan.FromMilliseconds(240)),
                    EasingFunction = ease
                };
                Storyboard.SetTarget(tx, PageTitleTransform);
                Storyboard.SetTargetProperty(tx, "TranslateX");
                sb.Children.Add(tx);
            }

            if (Math.Abs(startY) > 0.1)
            {
                var ty = new DoubleAnimation
                {
                    From = startY,
                    To = 0,
                    Duration = new Duration(TimeSpan.FromMilliseconds(240)),
                    EasingFunction = ease
                };
                Storyboard.SetTarget(ty, PageTitleTransform);
                Storyboard.SetTargetProperty(ty, "TranslateY");
                sb.Children.Add(ty);
            }

            _pageTitleStoryboard = sb;
            sb.Begin();
        }
        catch { }
    }

    private void PlayPageContentEntrance(PageTransitionKind transition)
    {
        if (transition == PageTransitionKind.None)
        {
            _pageContentStoryboard?.Stop();
            _pageContentStoryboard = null;
            MainContentAnimatedHost.Opacity = 1;
            MainContentTransform.TranslateX = 0;
            MainContentTransform.TranslateY = 0;
            MainContentTransform.ScaleX = 1;
            MainContentTransform.ScaleY = 1;
            return;
        }

        try
        {
            _pageContentStoryboard?.Stop();
            _pageContentStoryboard = null;

            double startX = transition switch
            {
                PageTransitionKind.SlideFromRight => 34.0,
                PageTransitionKind.SlideFromLeft => -34.0,
                _ => 0.0
            };
            double startY = transition == PageTransitionKind.DrillIn ? 18.0 : 0.0;
            double startScale = transition == PageTransitionKind.DrillIn ? 0.985 : 1.0;

            MainContentAnimatedHost.Opacity = 0;
            MainContentTransform.TranslateX = startX;
            MainContentTransform.TranslateY = startY;
            MainContentTransform.ScaleX = startScale;
            MainContentTransform.ScaleY = startScale;

            var ease = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 5 };
            var sb = new Storyboard();

            var op = new DoubleAnimation
            {
                From = 0,
                To = 1,
                Duration = new Duration(TimeSpan.FromMilliseconds(200)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(op, MainContentAnimatedHost);
            Storyboard.SetTargetProperty(op, "Opacity");
            sb.Children.Add(op);

            if (Math.Abs(startX) > 0.1)
            {
                var tx = new DoubleAnimation
                {
                    From = startX,
                    To = 0,
                    Duration = new Duration(TimeSpan.FromMilliseconds(270)),
                    EasingFunction = ease
                };
                Storyboard.SetTarget(tx, MainContentTransform);
                Storyboard.SetTargetProperty(tx, "TranslateX");
                sb.Children.Add(tx);
            }

            if (Math.Abs(startY) > 0.1)
            {
                var ty = new DoubleAnimation
                {
                    From = startY,
                    To = 0,
                    Duration = new Duration(TimeSpan.FromMilliseconds(270)),
                    EasingFunction = ease
                };
                Storyboard.SetTarget(ty, MainContentTransform);
                Storyboard.SetTargetProperty(ty, "TranslateY");
                sb.Children.Add(ty);
            }

            if (startScale < 0.999)
            {
                var sx = new DoubleAnimation
                {
                    From = startScale,
                    To = 1.0,
                    Duration = new Duration(TimeSpan.FromMilliseconds(270)),
                    EasingFunction = ease
                };
                Storyboard.SetTarget(sx, MainContentTransform);
                Storyboard.SetTargetProperty(sx, "ScaleX");
                sb.Children.Add(sx);

                var sy = new DoubleAnimation
                {
                    From = startScale,
                    To = 1.0,
                    Duration = new Duration(TimeSpan.FromMilliseconds(270)),
                    EasingFunction = ease
                };
                Storyboard.SetTarget(sy, MainContentTransform);
                Storyboard.SetTargetProperty(sy, "ScaleY");
                sb.Children.Add(sy);
            }

            _pageContentStoryboard = sb;
            sb.Begin();
        }
        catch { }
    }

    private void ShowSubBarAnimated(FluentTabBar bar, CompositeTransform transform)
    {
        bool wasCollapsed = bar.Visibility != Visibility.Visible;
        bar.Visibility = Visibility.Visible;
        bar.RequestIndicatorSnap();
        if (!wasCollapsed) return;

        try
        {
            _subBarStoryboard?.Stop();
            _subBarStoryboard = null;

            bar.Opacity = 0;
            transform.TranslateY = -6;

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var sb = new Storyboard();

            var op = new DoubleAnimation
            {
                From = 0,
                To = 1,
                Duration = new Duration(TimeSpan.FromMilliseconds(180)),
                EasingFunction = ease
            };
            Storyboard.SetTarget(op, bar);
            Storyboard.SetTargetProperty(op, "Opacity");
            sb.Children.Add(op);

            var ty = new DoubleAnimation
            {
                From = -6,
                To = 0,
                Duration = new Duration(TimeSpan.FromMilliseconds(200)),
                EasingFunction = ease
            };
            Storyboard.SetTarget(ty, transform);
            Storyboard.SetTargetProperty(ty, "TranslateY");
            sb.Children.Add(ty);

            _subBarStoryboard = sb;
            sb.Begin();
        }
        catch { }
    }

    private FrameworkElement GetActiveSidebarStage()
    {
        if (PlayerModeBar.SelectedItem == ModeLyricsItem)
        {
            EnsureLyricsStageLoaded();
            return LyricsStage;
        }
        if (PlayerModeBar.SelectedItem == ModeQueueItem)
        {
            EnsureQueueStageLoaded();
            return QueueStage;
        }
        return CoverStage;
    }

    private CompositeTransform GetActiveSidebarStageTransform()
    {
        if (PlayerModeBar.SelectedItem == ModeLyricsItem)
        {
            EnsureLyricsStageLoaded();
            return LyricsStageTransform;
        }
        if (PlayerModeBar.SelectedItem == ModeQueueItem)
        {
            EnsureQueueStageLoaded();
            return QueueStageTransform;
        }
        return CoverStageTransform;
    }

    private void PlaySidebarStageTransition(FrameworkElement stage, CompositeTransform transform, int direction)
    {
        try
        {
            _sidebarStageStoryboard?.Stop();
            _sidebarStageStoryboard = null;

            double startX = direction == 0 ? 0.0 : (direction > 0 ? 26.0 : -26.0);
            double startY = direction == 0 ? 18.0 : 0.0;

            stage.Opacity = 0;
            transform.TranslateX = startX;
            transform.TranslateY = startY;

            var ease = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 5 };
            var sb = new Storyboard();

            var op = new DoubleAnimation
            {
                From = 0,
                To = 1,
                Duration = new Duration(TimeSpan.FromMilliseconds(180)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(op, stage);
            Storyboard.SetTargetProperty(op, "Opacity");
            sb.Children.Add(op);

            if (Math.Abs(startX) > 0.1)
            {
                var tx = new DoubleAnimation
                {
                    From = startX,
                    To = 0,
                    Duration = new Duration(TimeSpan.FromMilliseconds(250)),
                    EasingFunction = ease
                };
                Storyboard.SetTarget(tx, transform);
                Storyboard.SetTargetProperty(tx, "TranslateX");
                sb.Children.Add(tx);
            }

            if (Math.Abs(startY) > 0.1)
            {
                var ty = new DoubleAnimation
                {
                    From = startY,
                    To = 0,
                    Duration = new Duration(TimeSpan.FromMilliseconds(250)),
                    EasingFunction = ease
                };
                Storyboard.SetTarget(ty, transform);
                Storyboard.SetTargetProperty(ty, "TranslateY");
                sb.Children.Add(ty);
            }

            _sidebarStageStoryboard = sb;
            sb.Completed += (_, _) =>
            {
                if (!ReferenceEquals(_sidebarStageStoryboard, sb)) return;
                stage.Opacity = 1.0;
                transform.TranslateX = 0;
                transform.TranslateY = 0;
            };
            sb.Begin();
        }
        catch { }
    }

    private int GetCurrentLibraryTabIndex()
    {
        if (_librarySubBarLoaded && LibrarySubBar is not null)
        {
            _selectedLibraryTabIndex = LibrarySubBar.SelectedItem == LibSongsItem ? 1
                : LibrarySubBar.SelectedItem == LibAlbumsItem ? 2
                : LibrarySubBar.SelectedItem == LibArtistsItem ? 3
                : LibrarySubBar.SelectedItem == LibLikedItem ? 4
                : LibrarySubBar.SelectedItem == LibUploadsItem ? 5
                : 0;
        }
        return _selectedLibraryTabIndex;
    }

    private void SelectMainNavBarSilently(FluentTabItem? item)
    {
        _suppressNavBarSelection = true;
        try { MainNavBar.SelectItem(item, animate: item is not null); }
        finally { _suppressNavBarSelection = false; }
    }

    private void SyncBackButtonVisibility()
    {
        BackButton.Visibility = _navHistory.CanGoBack ? Visibility.Visible : Visibility.Collapsed;
    }

    private void MainNavBar_SelectionChanged(FluentTabBar sender, FluentTabSelectionChangedEventArgs args)
    {
        if (!_initialized || _suppressNavBarSelection || args.SelectedItem is null) return;
        SaveCurrentPageScrollOffset();
        PreserveCurrentPageIfEligible();
        var transition = _overrideNextNavTransition ?? ResolveTabTransition(args.OldIndex, args.NewIndex);
        _overrideNextNavTransition = null;

        string targetPage = args.SelectedItem == NavExploreItem
            ? "explore"
            : args.SelectedItem == NavLibraryItem ? "library" : "home";
        bool restoreScroll = _activePage != targetPage;

        HideAllSubBars();

        if (args.SelectedItem == NavHomeItem) _ = LoadHomeAsync(transition, restoreScroll);
        else if (args.SelectedItem == NavExploreItem) _ = LoadExploreAsync(transition, restoreScroll);
        else if (args.SelectedItem == NavLibraryItem) _ = LoadLibraryAsync(transition, restoreScroll);
    }

    private void MainNavBar_ItemReselected(FluentTabBar sender, FluentTabItem item)
    {
        if (!_initialized || _suppressNavBarSelection) return;
        if (item == NavHomeItem && _activePage == "home")
        {
            _homeRefreshCycle++;
            _homeCache = null;
            InvalidatePreservedPage("home");
            _ = LoadHomeAsync(PageTransitionKind.None, restoreScroll: false);
        }
    }

    private void SettingsNavButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isCompactMode && _compactShowPlayer)
        {
            _compactShowPlayer = false;
            ApplyResponsiveLayout(_windowWidth);
        }
        OpenSettingsPage(PageTransitionKind.DrillIn);
    }

    private void BackButton_Click(object sender, RoutedEventArgs e) => NavigateBack();

    private void NavigateBack()
    {
        SaveCurrentPageScrollOffset();
        PreserveCurrentPageIfEligible();

        var entry = _navHistory.PopBack();
        if (entry is null)
        {
            SelectMainNavBarSilently(NavHomeItem);
            _ = LoadHomeAsync(PageTransitionKind.SlideFromLeft, restoreScroll: true, fromBackStack: true);
            return;
        }

        switch (entry.Page)
        {
            case "explore":
                SelectMainNavBarSilently(NavExploreItem);
                _ = LoadExploreAsync(PageTransitionKind.SlideFromLeft, restoreScroll: true, explicitScrollY: entry.ScrollY, fromBackStack: true);
                break;

            case "library":
                SelectMainNavBarSilently(NavLibraryItem);
                _selectedLibraryTabIndex = entry.LibraryTabIndex;
                EnsureLibrarySubBarLoaded();
                _suppressLibrarySubBarSelection = true;
                try
                {
                    var libItem = entry.LibraryTabIndex switch
                    {
                        1 => LibSongsItem,
                        2 => LibAlbumsItem,
                        3 => LibArtistsItem,
                        4 => LibLikedItem,
                        5 => LibUploadsItem,
                        _ => LibPlaylistsItem
                    };
                    if (libItem is not null) LibrarySubBar.SelectItem(libItem, animate: false);
                }
                finally { _suppressLibrarySubBarSelection = false; }
                _ = LoadLibraryAsync(PageTransitionKind.SlideFromLeft, restoreScroll: true, explicitScrollY: entry.ScrollY, fromBackStack: true);
                break;

            case "search" when !string.IsNullOrWhiteSpace(entry.Query):
                SelectMainNavBarSilently(null);
                _currentSearchQuery = entry.Query;
                _currentSearchFilter = string.IsNullOrWhiteSpace(entry.SearchFilter) ? "all" : entry.SearchFilter;
                EnsureSearchFilterBarLoaded();
                _suppressSearchFilterSelection = true;
                try
                {
                    var filterItem = SearchFilterBar.Items.FirstOrDefault(
                        it => string.Equals(it.Tag as string, _currentSearchFilter, StringComparison.OrdinalIgnoreCase));
                    if (filterItem is not null) SearchFilterBar.SelectItem(filterItem, animate: false);
                }
                finally { _suppressSearchFilterSelection = false; }
                _ = ExecuteSearchAsync(_currentSearchQuery, _currentSearchFilter, PageTransitionKind.SlideFromLeft, restoreScroll: true, fromBackStack: true, explicitScrollY: entry.ScrollY);
                break;

            case "artist":
                SelectMainNavBarSilently(null);
                _ = OpenArtistAsync(entry.ArtistBrowseId, entry.ArtistName ?? string.Empty, PageTransitionKind.SlideFromLeft, fromBackStack: true, restoreScrollY: entry.ScrollY);
                break;

            case "collection" when !string.IsNullOrWhiteSpace(entry.BrowseId):
                SelectMainNavBarSilently(null);
                _ = OpenCollectionAsync(entry.BrowseId, entry.Title ?? string.Empty, transition: PageTransitionKind.SlideFromLeft, fromBackStack: true, restoreScrollY: entry.ScrollY);
                break;

            case "mood" when !string.IsNullOrWhiteSpace(entry.MoodTitle):
                SelectMainNavBarSilently(null);
                var moodDto = new MoodChipDto(entry.MoodTitle, "#556688", entry.MoodBrowseId ?? string.Empty, entry.MoodParams ?? string.Empty);
                _ = OpenMoodAsync(moodDto, PageTransitionKind.SlideFromLeft, fromBackStack: true, restoreScrollY: entry.ScrollY);
                break;

            case "settings":
                SelectMainNavBarSilently(null);
                OpenSettingsPage(PageTransitionKind.SlideFromLeft, fromBackStack: true, restoreScrollY: entry.ScrollY);
                break;

            default:
                SelectMainNavBarSilently(NavHomeItem);
                _ = LoadHomeAsync(PageTransitionKind.SlideFromLeft, restoreScroll: true, explicitScrollY: entry.ScrollY, fromBackStack: true);
                break;
        }
    }

    private void SearchFilterBar_SelectionChanged(FluentTabBar sender, FluentTabSelectionChangedEventArgs args)
    {
        if (!_initialized || _suppressSearchFilterSelection) return;
        if (args.SelectedItem?.Tag is string tag)
        {
            _currentSearchFilter = tag;
            if (_activePage == "search" && !string.IsNullOrWhiteSpace(_currentSearchQuery))
                _ = ExecuteSearchAsync(_currentSearchQuery, _currentSearchFilter, ResolveTabTransition(args.OldIndex, args.NewIndex));
        }
    }

    private void LibrarySubBar_SelectionChanged(FluentTabBar sender, FluentTabSelectionChangedEventArgs args)
    {
        if (!_initialized || _suppressLibrarySubBarSelection || _activePage != "library" || _libraryCache is null) return;
        string oldKey = args.OldIndex switch
        {
            1 => "library:songs",
            2 => "library:albums",
            3 => "library:artists",
            4 => "library:liked",
            5 => "library:uploads",
            _ => "library:playlists"
        };
        if (!_suppressScrollSave)
            _pageScrollOffsets[oldKey] = Math.Max(0, MainContentScroll.VerticalOffset);
        PreserveCurrentPageIfEligible(oldKey);
        _navHistory.UpdateCurrentLibraryTab(GetCurrentLibraryTabIndex());
        RenderLibraryTab(_libraryCache, ResolveTabTransition(args.OldIndex, args.NewIndex), restoreScroll: true);
    }

    private void ReloadActivePage()
    {
        var cur = _navHistory.Current;
        switch (_activePage)
        {
            case "explore": _ = LoadExploreAsync(PageTransitionKind.DrillIn); break;
            case "library": _ = LoadLibraryAsync(PageTransitionKind.DrillIn); break;
            case "search": _ = ExecuteSearchAsync(_currentSearchQuery, _currentSearchFilter, PageTransitionKind.DrillIn); break;
            case "collection" when !string.IsNullOrWhiteSpace(cur.BrowseId):
                _ = OpenCollectionAsync(cur.BrowseId, cur.Title ?? string.Empty, transition: PageTransitionKind.DrillIn, fromBackStack: true);
                break;
            case "artist":
                _ = OpenArtistAsync(cur.ArtistBrowseId, cur.ArtistName ?? string.Empty, PageTransitionKind.DrillIn, fromBackStack: true);
                break;
            case "mood" when !string.IsNullOrWhiteSpace(cur.MoodTitle):
                _ = OpenMoodAsync(new MoodChipDto(cur.MoodTitle, "#556688", cur.MoodBrowseId ?? string.Empty, cur.MoodParams ?? string.Empty), PageTransitionKind.DrillIn, fromBackStack: true);
                break;
            case "settings": OpenSettingsPage(PageTransitionKind.None, fromBackStack: true); break;
            default: _ = LoadHomeAsync(PageTransitionKind.DrillIn); break;
        }
    }

    private void SetLoadingState(bool loading, string? error = null)
    {
        _isContentLoading = loading;
        ContentLoadingRing.IsActive = false;
        ContentLoadingRing.Visibility = Visibility.Collapsed;
        if (loading)
            ShowPageSkeleton();
        else
            ClearContentSkeleton();

        if (!string.IsNullOrEmpty(error))
        {
            EnsureContentErrorBarLoaded();
            if (_contentErrorBarLoaded)
            {
                ContentErrorBar.Title = L10n.Get("connection_error");
                ContentErrorBar.Message = error;
                ContentErrorBar.IsOpen = true;
            }
        }
        else if (_contentErrorBarLoaded && ContentErrorBar is not null)
        {
            ContentErrorBar.IsOpen = false;
        }
    }

    // ==================== PAGES ====================
    private async Task LoadHomeAsync(PageTransitionKind transition = PageTransitionKind.DrillIn, bool restoreScroll = false, double? explicitScrollY = null, bool fromBackStack = false)
    {
        if (!fromBackStack)
            _navHistory.ResetToRoot(NavHistoryEntry.Home());
        long navGen = ++_pageNavigationGen;
        _activePage = "home";
        SetPageHeaderTitle(L10n.Get("home"), transition);
        SyncBackButtonVisibility();
        HideAllSubBars();
        ClearMainContent();
        ResetMainScroll();

        double? targetY = explicitScrollY ?? (restoreScroll && _pageScrollOffsets.TryGetValue("home", out double sy) ? sy : null);

        if (_homeCache is not null && !_homeTasteDirty)
        {
            SetLoadingState(false);
            if (!TryRestorePreservedPage("home"))
                RenderShelves(_homeCache);
            if (targetY is double y && y > 1.0)
                RestoreMainScrollOffset(y, navGen);
            PlayPageContentEntrance(transition);
            return;
        }

        _homeTasteDirty = false;
        SetLoadingState(true);
        bool startSignedIn = _account.SignedIn;
        string startLang = _settings.Language;

        // Fetch raw Home and (when signed in & not yet cached) Library in parallel.
        var homeTask = CoreBridge.GetHomeAsync();
        Task<(LibraryDataDto? Data, string? Error)>? libTask = startSignedIn && _libraryCache is null
            ? CoreBridge.GetLibraryAsync()
            : null;

        // Progressive first-paint: render raw Home IMMEDIATELY as soon as GetHomeAsync returns (~250ms)
        // instead of blocking the entire UI behind 10+ personalization playlist/UpNext roundtrips!
        var (rawShelves, err) = await homeTask;
        if (navGen != _pageNavigationGen || _account.SignedIn != startSignedIn || _settings.Language != startLang) return;

        bool renderedPreliminary = false;
        if (rawShelves is { Count: > 0 })
        {
            SetLoadingState(false);
            RenderShelves(rawShelves);
            if (targetY is double py && py > 1.0)
                RestoreMainScrollOffset(py, navGen);
            PlayPageContentEntrance(transition);
            renderedPreliminary = true;
            ScheduleStartupAggressiveTrim();
        }

        if (libTask is not null)
        {
            var (lib, _) = await libTask;
            if (_account.SignedIn == startSignedIn && _settings.Language == startLang && lib is not null)
            {
                _libraryCache = lib;
                IngestLikedIdsFromLibrary(lib);
            }
        }
        if (navGen != _pageNavigationGen || _account.SignedIn != startSignedIn || _settings.Language != startLang) return;

        var finalShelves = await BuildPersonalizedHomeShelvesAsync(rawShelves ?? new List<ShelfDto>(), _homeRefreshCycle);
        if (navGen != _pageNavigationGen || _account.SignedIn != startSignedIn || _settings.Language != startLang) return;

        if (finalShelves.Count > 0)
        {
            _homeCache = finalShelves;
            SaveHomeCacheAsync(finalShelves, startLang, startSignedIn);
            InvalidatePreservedPage("home");
            if (!renderedPreliminary || !AreShelvesEquivalent(rawShelves, finalShelves))
            {
                double curY = renderedPreliminary ? MainContentScroll.VerticalOffset : (targetY ?? 0);
                ClearMainContent();
                SetLoadingState(false);
                RenderShelves(finalShelves);
                if (curY > 1.0)
                    RestoreMainScrollOffset(curY, navGen);
                if (!renderedPreliminary)
                    PlayPageContentEntrance(transition);
            }
            ScheduleStartupAggressiveTrim();
        }
        else if (!renderedPreliminary)
        {
            SetLoadingState(false, err);
        }
    }

    private async Task RefreshHomeInBackgroundAsync(long initialNavGen, bool skipLiveRedrawIfFresh = false)
    {
        try
        {
            bool startSignedIn = _account.SignedIn;
            string startLang = _settings.Language;

            var homeTask = CoreBridge.GetHomeAsync();
            Task<(LibraryDataDto? Data, string? Error)>? libTask = startSignedIn && _libraryCache is null
                ? CoreBridge.GetLibraryAsync()
                : null;

            if (libTask is not null)
                await Task.WhenAll(homeTask, libTask);

            var (rawShelves, _) = await homeTask;
            if (_isWindowClosed || _account.SignedIn != startSignedIn || _settings.Language != startLang) return;

            if (libTask is not null)
            {
                var (lib, _) = await libTask;
                if (lib is not null && _account.SignedIn == startSignedIn && _settings.Language == startLang)
                {
                    _libraryCache = lib;
                    IngestLikedIdsFromLibrary(lib);
                }
            }
            if (_isWindowClosed || _account.SignedIn != startSignedIn || _settings.Language != startLang) return;

            var finalShelves = await BuildPersonalizedHomeShelvesAsync(rawShelves ?? new List<ShelfDto>(), _homeRefreshCycle);
            if (_isWindowClosed || finalShelves.Count == 0 || _account.SignedIn != startSignedIn || _settings.Language != startLang) return;

            bool changed = !AreShelvesEquivalent(_homeCache, finalShelves);
            _homeCache = finalShelves;
            SaveHomeCacheAsync(finalShelves, startLang, startSignedIn);

            // If cached Home was already fresh (<20 min), update silently on disk/memory without ripping down the live UI!
            if (changed && !skipLiveRedrawIfFresh && initialNavGen == _pageNavigationGen && _activePage == "home" && MainContentScroll.VerticalOffset < 40.0)
            {
                InvalidatePreservedPage("home");
                ClearMainContent();
                RenderShelves(finalShelves);
                ScheduleStartupAggressiveTrim(2000);
            }
            else
            {
                // Trim temporary JSON/network buffers allocated during background Home refresh!
                MemoryHelper.TrimMemory(aggressive: false);
            }
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"Background Home refresh error: {ex.Message}");
        }
    }

    private void SaveHomeCacheAsync(List<ShelfDto> shelves, string? langOverride = null, bool? signedInOverride = null)
    {
        string lang = langOverride ?? _settings.Language;
        bool signedIn = signedInOverride ?? _account.SignedIn;
        var snapshot = shelves.ToList();
        _ = Task.Run(() => HomeCacheStore.Save(lang, signedIn, snapshot));
    }

    private static bool AreShelvesEquivalent(List<ShelfDto>? a, List<ShelfDto>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i].Title, b[i].Title, StringComparison.Ordinal)) return false;
            if (a[i].Items.Count != b[i].Items.Count) return false;
            if (a[i].Items.Count > 0 && !string.Equals(a[i].Items[0].Title, b[i].Items[0].Title, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private async Task<List<ShelfDto>> BuildPersonalizedHomeShelvesAsync(List<ShelfDto> rawYoutubeShelves, int rotationOffset)
    {
        try
        {
            // 1. Collect local listening context (persisted recent plays + current track + queue)
            var recentPool = new List<TrackDto>();
            var seenRecent = new HashSet<string>(StringComparer.Ordinal);
            if (_currentTrack is not null && !string.IsNullOrWhiteSpace(_currentTrack.VideoId) && seenRecent.Add(_currentTrack.VideoId))
                recentPool.Add(_currentTrack);
            foreach (var t in _recentTracks)
            {
                if (!string.IsNullOrWhiteSpace(t.VideoId) && seenRecent.Add(t.VideoId))
                    recentPool.Add(t);
            }
            foreach (var t in _queue.Take(12))
            {
                if (!string.IsNullOrWhiteSpace(t.VideoId) && seenRecent.Add(t.VideoId))
                    recentPool.Add(t);
            }

            // 2. Collect liked/library songs & user playlists
            var lib = _account.SignedIn ? _libraryCache : null;
            var likedTracks = lib?.LikedTracks ?? new List<TrackDto>();
            var userPlaylists = (lib?.Playlists ?? new List<MediaItemDto>())
                .Where(p => !string.IsNullOrWhiteSpace(p.BrowseId)
                            && !string.Equals(p.BrowseId, "VLLM", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(p.BrowseId, "LM", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(p => GetRecentlyPlayedTimestamp(p.BrowseId))
                .ToList();

            // 3. Load tracks from up to 3 owned/recent playlists in parallel (reuses & warms _collectionCache!)
            var playlistTrackLists = new List<IReadOnlyList<TrackDto>>();
            if (userPlaylists.Count > 0)
            {
                var playlistsToInspect = userPlaylists.Take(3).ToList();
                var colTasks = playlistsToInspect.Select(async p =>
                {
                    if (_collectionCache.TryGetValue(p.BrowseId, out var cached)
                        && (DateTime.UtcNow - cached.CachedAt).TotalMinutes < 5.0)
                    {
                        return cached.Detail.Tracks;
                    }
                    var (detail, _) = await CoreBridge.GetCollectionAsync(p.BrowseId);
                    if (detail is not null)
                    {
                        BoundedCacheHelper.SetWithTimestamp(_collectionCache, p.BrowseId, (detail, DateTime.UtcNow), 16, v => v.Item2);
                        return detail.Tracks;
                    }
                    return new List<TrackDto>();
                }).ToList();

                var fetchedLists = await Task.WhenAll(colTasks);
                foreach (var list in fetchedLists)
                {
                    if (list.Count > 0)
                        playlistTrackLists.Add(list);
                }
            }

            var allPlaylistTracks = playlistTrackLists.SelectMany(l => l).ToList();
            var allKnownTracks = recentPool.Concat(likedTracks).Concat(allPlaylistTracks).ToList();

            // If we have zero user taste signals (e.g. fresh logged-out install), return YouTube Home as-is.
            if (allKnownTracks.Count == 0 && (lib is null || (lib.Playlists.Count == 0 && lib.Albums.Count == 0)))
                return rawYoutubeShelves;

            var seedPlan = HomePersonalizationHelper.BuildSeedPlan(
                recentPool,
                likedTracks,
                playlistTrackLists,
                maxPrimarySeeds: 4,
                maxPlaylistSeeds: 3,
                rotationOffset: rotationOffset);

            // 4. Fetch UpNext recommendations for all unique taste seeds in parallel (~350-500ms total!)
            var upNextBySeed = new Dictionary<string, List<TrackDto>>(StringComparer.Ordinal);
            if (seedPlan.AllUniqueSeeds.Count > 0)
            {
                var recTasks = seedPlan.AllUniqueSeeds.Select(async seed =>
                {
                    var tracks = await CoreBridge.GetUpNextAsync(seed.VideoId);
                    return (seed.VideoId, Tracks: tracks ?? new List<TrackDto>());
                }).ToList();

                var recResults = await Task.WhenAll(recTasks);
                foreach (var (vid, tracks) in recResults)
                {
                    if (tracks.Count > 0)
                        upNextBySeed[vid] = tracks;
                }
            }

            var personalizedShelves = new List<ShelfDto>();
            var usedRecommendedIds = new HashSet<string>(StringComparer.Ordinal);

            // Shelf 1: "Picked for you" (multi-seed consensus tailored to likes + playlists + listening history)
            var primaryCandidates = seedPlan.PrimarySeeds
                .Where(s => upNextBySeed.ContainsKey(s.VideoId))
                .Select(s => (IReadOnlyList<TrackDto>)upNextBySeed[s.VideoId])
                .ToList();
            if (primaryCandidates.Count > 0)
            {
                var picked = PlaylistRecommendationHelper.RankAndFilterRecommendations(
                    allKnownTracks,
                    primaryCandidates,
                    maxResults: 20);
                if (picked.Count < 8)
                {
                    // If the user's library already contains most top matches, relax exclusion to just seed tracks
                    picked = PlaylistRecommendationHelper.RankAndFilterRecommendations(
                        seedPlan.PrimarySeeds,
                        primaryCandidates,
                        maxResults: 20);
                }
                if (picked.Count > 0)
                {
                    foreach (var t in picked) usedRecommendedIds.Add(t.VideoId);
                    personalizedShelves.Add(new ShelfDto(
                        L10n.Get("home_picked_for_you"),
                        picked.Select(HomePersonalizationHelper.TrackToMediaItem).ToList()));
                }
            }

            // Shelf 2: "Listen again" (recently played + liked + playlist favorites)
            var listenAgain = HomePersonalizationHelper.BuildListenAgainShelf(
                L10n.Get("home_listen_again"),
                recentPool,
                likedTracks,
                allPlaylistTracks,
                maxItems: 16);
            if (listenAgain is not null)
                personalizedShelves.Add(listenAgain);

            // Shelf 3: "Based on your playlists" (disjoint fresh tracks derived from user's own playlists)
            if (allPlaylistTracks.Count > 0 && seedPlan.PlaylistSeeds.Count > 0)
            {
                var plCandidates = seedPlan.PlaylistSeeds
                    .Where(s => upNextBySeed.ContainsKey(s.VideoId))
                    .Select(s => (IReadOnlyList<TrackDto>)upNextBySeed[s.VideoId])
                    .ToList();
                if (plCandidates.Count > 0)
                {
                    var plRecs = PlaylistRecommendationHelper.RankAndFilterRecommendations(
                        allKnownTracks,
                        plCandidates,
                        excludedVideoIds: usedRecommendedIds,
                        maxResults: 16);
                    if (plRecs.Count < 6)
                    {
                        plRecs = PlaylistRecommendationHelper.RankAndFilterRecommendations(
                            seedPlan.PlaylistSeeds,
                            plCandidates,
                            excludedVideoIds: usedRecommendedIds,
                            maxResults: 16);
                    }
                    if (plRecs.Count >= 4)
                    {
                        foreach (var t in plRecs) usedRecommendedIds.Add(t.VideoId);
                        personalizedShelves.Add(new ShelfDto(
                            L10n.Get("home_based_on_playlists"),
                            plRecs.Select(HomePersonalizationHelper.TrackToMediaItem).ToList()));
                    }
                }
            }

            // Shelf 4: "More like {TopArtist}" (focused discovery shelf around user's most listened artist)
            if (!string.IsNullOrWhiteSpace(seedPlan.TopArtistName)
                && seedPlan.TopArtistSeed is not null
                && upNextBySeed.TryGetValue(seedPlan.TopArtistSeed.VideoId, out var artistPool)
                && artistPool.Count > 0)
            {
                var artistRecs = PlaylistRecommendationHelper.RankAndFilterRecommendations(
                    allKnownTracks,
                    [artistPool],
                    excludedVideoIds: usedRecommendedIds,
                    maxResults: 14);
                if (artistRecs.Count >= 5)
                {
                    foreach (var t in artistRecs) usedRecommendedIds.Add(t.VideoId);
                    personalizedShelves.Add(new ShelfDto(
                        string.Format(L10n.Get("home_more_like_artist"), seedPlan.TopArtistName),
                        artistRecs.Select(HomePersonalizationHelper.TrackToMediaItem).ToList()));
                }
            }

            // Shelf 5: "From your library" (user's own playlists & saved albums for instant access)
            ShelfDto? libraryShelf = null;
            if (lib is not null)
            {
                var sortedPlaylists = lib.Playlists
                    .OrderByDescending(p => GetRecentlyPlayedTimestamp(p.BrowseId))
                    .ToList();
                var sortedAlbums = lib.Albums
                    .OrderByDescending(a => GetRecentlyPlayedTimestamp(a.BrowseId))
                    .ToList();
                libraryShelf = HomePersonalizationHelper.BuildLibraryShelf(
                    L10n.Get("home_from_your_library"),
                    sortedPlaylists,
                    sortedAlbums,
                    hasLikedTracks: likedTracks.Count > 0,
                    maxItems: 16);
                if (libraryShelf is not null)
                    personalizedShelves.Add(libraryShelf);
            }

            // 5. Merge with raw YouTube Home shelves, filtering out unrelated generic filler shelves
            var tasteArtists = HomePersonalizationHelper.BuildTasteArtistSet(
                allKnownTracks,
                lib?.Albums);
            var knownIds = new HashSet<string>(
                allKnownTracks.Select(t => t.VideoId).Where(id => !string.IsNullOrWhiteSpace(id)),
                StringComparer.Ordinal);

            return HomePersonalizationHelper.MergeHomeShelves(
                personalizedShelves,
                rawYoutubeShelves,
                tasteArtists,
                knownIds,
                hasLocalListenAgain: listenAgain is not null,
                hasLocalLibraryShelf: libraryShelf is not null);
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"BuildPersonalizedHomeShelvesAsync fallback: {ex.Message}");
            return rawYoutubeShelves;
        }
    }

    private async Task LoadExploreAsync(PageTransitionKind transition = PageTransitionKind.DrillIn, bool restoreScroll = false, double? explicitScrollY = null, bool fromBackStack = false)
    {
        if (!fromBackStack)
            _navHistory.ResetToRoot(NavHistoryEntry.Explore());
        long navGen = ++_pageNavigationGen;
        _activePage = "explore";
        SetPageHeaderTitle(L10n.Get("explore"), transition);
        SyncBackButtonVisibility();
        HideAllSubBars();
        ClearMainContent();
        ResetMainScroll();

        double? targetY = explicitScrollY ?? (restoreScroll && _pageScrollOffsets.TryGetValue("explore", out double sy) ? sy : null);

        if (_exploreCache is not null)
        {
            SetLoadingState(false);
            if (!TryRestorePreservedPage("explore"))
                RenderExplore(_exploreCache);
            if (targetY is double y && y > 1.0)
                RestoreMainScrollOffset(y, navGen);
            PlayPageContentEntrance(transition);
            return;
        }

        SetLoadingState(true);
        bool startSignedIn = _account.SignedIn;
        string startLang = _settings.Language;
        var (data, err) = await CoreBridge.GetExploreAsync();
        if (navGen != _pageNavigationGen || _account.SignedIn != startSignedIn || _settings.Language != startLang) return;
        if (data is not null) _exploreCache = data;

        SetLoadingState(false, err);
        if (data is not null)
        {
            RenderExplore(data);
            if (targetY is double y && y > 1.0)
                RestoreMainScrollOffset(y, navGen);
            PlayPageContentEntrance(transition);
        }
    }

    private async Task LoadLibraryAsync(PageTransitionKind transition = PageTransitionKind.DrillIn, bool restoreScroll = false, double? explicitScrollY = null, bool fromBackStack = false)
    {
        if (!fromBackStack)
            _navHistory.ResetToRoot(NavHistoryEntry.Library(GetCurrentLibraryTabIndex()));
        long navGen = ++_pageNavigationGen;
        _activePage = "library";
        SetPageHeaderTitle(L10n.Get("library"), transition);
        SyncBackButtonVisibility();
        if (_searchFilterBarLoaded && SearchFilterBar is not null)
            SearchFilterBar.Visibility = Visibility.Collapsed;
        ClearMainContent();
        ResetMainScroll();

        if (!_account.SignedIn)
        {
            SetLoadingState(false);
            HideAllSubBars();
            var card = new Border
            {
                Background = GetThemeBrush(ThemeBrushKind.CardBgDefault),
                BorderBrush = GetThemeBrush(ThemeBrushKind.CardStroke),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(22)
            };
            var stack = new StackPanel { Spacing = 10 };
            stack.Children.Add(new TextBlock
            {
                Text = L10n.Get("library_signin_title"),
                Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"]
            });
            stack.Children.Add(new TextBlock
            {
                Text = L10n.Get("library_signin_desc"),
                Style = (Style)Application.Current.Resources["BodyTextBlockStyle"],
                Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary)
            });
            var btn = new Button
            {
                Content = L10n.Get("sign_in_google"),
                Style = (Style)Application.Current.Resources["AccentButtonStyle"],
                Margin = new Thickness(0, 4, 0, 0)
            };
            btn.Click += (_, _) => OpenAutomaticSignIn();
            stack.Children.Add(btn);
            card.Child = stack;
            MainContentStack.Children.Add(card);

            if (_recentTracks.Count > 0)
                RenderTrackListSection(L10n.Get("recent_session"), _recentTracks);
            PlayPageContentEntrance(transition);
            return;
        }

        EnsureLibrarySubBarLoaded();
        EnsureLibraryActionsLoaded();
        ShowSubBarAnimated(LibrarySubBar, LibrarySubBarTransform);

        if (_libraryCache is not null)
        {
            SetLoadingState(false);
            RenderLibraryTab(_libraryCache, transition, restoreScroll, navGen, explicitScrollY);
            return;
        }

        SetLoadingState(true);
        bool startSignedIn = _account.SignedIn;
        string startLang = _settings.Language;
        var (lib, err) = await CoreBridge.GetLibraryAsync();
        if (navGen != _pageNavigationGen || _account.SignedIn != startSignedIn || _settings.Language != startLang) return;
        if (lib is not null)
        {
            if (_savedAlbumOverrides.Count > 0)
            {
                lib.Albums.RemoveAll(a =>
                    !string.IsNullOrWhiteSpace(a.BrowseId)
                    && _savedAlbumOverrides.TryGetValue(a.BrowseId, out var kept)
                    && !kept);
            }
            _libraryCache = lib;
            IngestLikedIdsFromLibrary(lib);
        }

        SetLoadingState(false, err);
        if (lib is not null) RenderLibraryTab(lib, transition, restoreScroll, navGen, explicitScrollY);
    }

    private void RebuildLibrarySortUi()
    {
        if (!_libraryActionsLoaded || LibrarySortLabel is null || LibrarySortButton is null) return;
        string GetSortLabel(string mode) => mode switch
        {
            "az" => L10n.Get("sort_az"),
            "za" => L10n.Get("sort_za"),
            "recently_saved" => L10n.Get("sort_recently_saved"),
            _ => L10n.Get("sort_recently_played")
        };

        LibrarySortLabel.Text = GetSortLabel(_librarySortMode);

        var flyout = new MenuFlyout();
        var options = new[]
        {
            ("recently_played", L10n.Get("sort_recently_played")),
            ("az", L10n.Get("sort_az")),
            ("za", L10n.Get("sort_za")),
            ("recently_saved", L10n.Get("sort_recently_saved")),
        };

        foreach (var (key, label) in options)
        {
            var modeKey = key;
            var item = new RadioMenuFlyoutItem
            {
                Text = label,
                GroupName = "LibrarySortGroup",
                IsChecked = _librarySortMode == modeKey
            };
            item.Click += (_, _) =>
            {
                if (_librarySortMode == modeKey) return;
                _librarySortMode = modeKey;
                LibrarySortLabel.Text = GetSortLabel(_librarySortMode);
                SavePlaybackSession();
                InvalidatePreservedPagesByPrefix("library:");
                if (_activePage == "library" && _libraryCache is not null)
                    RenderLibraryTab(_libraryCache, PageTransitionKind.None);
            };
            flyout.Items.Add(item);
        }

        LibrarySortButton.Flyout = flyout;
    }

    private static bool IsLikedMusicItem(MediaItemDto item)
    {
        var bid = item.BrowseId?.Trim() ?? string.Empty;
        if (bid.Equals("VLLM", StringComparison.OrdinalIgnoreCase)
            || bid.Equals("LM", StringComparison.OrdinalIgnoreCase)
            || bid.Equals("FEmusic_liked_videos", StringComparison.OrdinalIgnoreCase))
            return true;

        var title = item.Title?.Trim() ?? string.Empty;
        return title.Equals("Liked Music", StringComparison.OrdinalIgnoreCase)
            || title.Equals("Tus me gusta", StringComparison.OrdinalIgnoreCase)
            || title.Equals("Música que me gusta", StringComparison.OrdinalIgnoreCase)
            || title.Equals("Músicas marcadas com Gostei", StringComparison.OrdinalIgnoreCase);
    }

    private List<MediaItemDto> SortLibraryMediaItems(List<MediaItemDto> source, bool excludeLikedMusic)
    {
        var indexed = (excludeLikedMusic ? source.Where(i => !IsLikedMusicItem(i)) : source)
            .Select((item, idx) => (Item: item, Index: idx))
            .ToList();

        IEnumerable<MediaItemDto> sorted = _librarySortMode switch
        {
            "az" => indexed
                .OrderBy(x => x.Item.Title ?? string.Empty, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(x => x.Index)
                .Select(x => x.Item),
            "za" => indexed
                .OrderByDescending(x => x.Item.Title ?? string.Empty, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(x => x.Index)
                .Select(x => x.Item),
            "recently_saved" => indexed.Select(x => x.Item),
            _ => indexed
                .OrderByDescending(x => GetRecentlyPlayedTimestamp(x.Item.BrowseId))
                .ThenBy(x => x.Index)
                .Select(x => x.Item)
        };

        return sorted.ToList();
    }

    private List<TrackDto> SortLibraryTracks(List<TrackDto> source)
    {
        var indexed = source.Select((track, idx) => (Track: track, Index: idx)).ToList();
        return _librarySortMode switch
        {
            "az" => indexed
                .OrderBy(x => x.Track.Title ?? string.Empty, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(x => x.Index)
                .Select(x => x.Track)
                .ToList(),
            "za" => indexed
                .OrderByDescending(x => x.Track.Title ?? string.Empty, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(x => x.Index)
                .Select(x => x.Track)
                .ToList(),
            "recently_saved" => indexed.Select(x => x.Track).ToList(),
            _ => indexed
                .OrderByDescending(x => GetRecentlyPlayedTimestamp(x.Track.VideoId))
                .ThenBy(x => x.Index)
                .Select(x => x.Track)
                .ToList()
        };
    }

    private void LibraryNewPlaylistButton_Click(object sender, RoutedEventArgs e) =>
        _ = ShowCreatePlaylistDialogAsync(null);

    private async Task UploadSongsToLibraryAsync(Button uploadBtn)
    {
        if (!_account.SignedIn)
        {
            ShowToast(L10n.Get("library_signin_title"));
            return;
        }
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker
            {
                ViewMode = Windows.Storage.Pickers.PickerViewMode.List,
                SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.MusicLibrary
            };
            picker.FileTypeFilter.Add(".mp3");
            picker.FileTypeFilter.Add(".m4a");
            picker.FileTypeFilter.Add(".flac");
            picker.FileTypeFilter.Add(".ogg");
            picker.FileTypeFilter.Add(".wma");
            InitializeWithWindow.Initialize(picker, _mainHwnd);

            var files = await picker.PickMultipleFilesAsync();
            if (files is null || files.Count == 0) return;

            uploadBtn.IsEnabled = false;
            int uploaded = 0;
            int duplicates = 0;
            string? lastError = null;

            for (int i = 0; i < files.Count; i++)
            {
                var file = files[i];
                if (string.IsNullOrWhiteSpace(file.Path)) continue;
                ShowToast(string.Format(L10n.Get("uploading_song"), i + 1, files.Count, file.Name));
                var (status, err) = await CoreBridge.UploadSongAsync(file.Path);
                if (err is not null)
                {
                    lastError = err;
                }
                else if (string.Equals(status, "STATUS_DUPLICATE", StringComparison.OrdinalIgnoreCase))
                {
                    duplicates++;
                }
                else
                {
                    uploaded++;
                }
            }

            if (uploaded > 0)
            {
                ShowToast(L10n.Get("upload_success"));
                _libraryCache = null;
                if (_activePage == "library")
                    await LoadLibraryAsync(PageTransitionKind.None);
            }
            else if (duplicates > 0 && lastError is null)
            {
                ShowToast(L10n.Get("upload_duplicate"));
            }
            else
            {
                ShowToast(lastError ?? L10n.Get("upload_failed"));
            }
        }
        catch (Exception ex)
        {
            ShowToast($"{L10n.Get("upload_failed")}: {ex.Message}");
        }
        finally
        {
            uploadBtn.IsEnabled = true;
        }
    }

    private void RenderLibraryTab(LibraryDataDto lib, PageTransitionKind transition = PageTransitionKind.DrillIn, bool restoreScroll = false, long? navGenOverride = null, double? explicitScrollY = null)
    {
        long navGen = navGenOverride ?? _pageNavigationGen;
        ClearMainContent();
        ResetMainScroll();

        bool inLibrary = _activePage == "library" && _account.SignedIn;
        if (inLibrary)
        {
            EnsureLibrarySubBarLoaded();
            EnsureLibraryActionsLoaded();
        }
        bool showNewPlaylistBtn = inLibrary && _librarySubBarLoaded && LibrarySubBar.SelectedItem == LibPlaylistsItem;
        if (_libraryActionsLoaded && LibraryActionsPanel is not null)
        {
            LibraryActionsPanel.Visibility = inLibrary ? Visibility.Visible : Visibility.Collapsed;
            LibraryNewPlaylistButton.Visibility = showNewPlaylistBtn ? Visibility.Visible : Visibility.Collapsed;
        }

        string? libKey = GetCurrentScrollPageKey();
        void TryRestoreLibScroll()
        {
            double? y = explicitScrollY ?? (restoreScroll && libKey is not null && _pageScrollOffsets.TryGetValue(libKey, out double savedY) ? savedY : null);
            if (y is double targetY && targetY > 1.0)
                RestoreMainScrollOffset(targetY, navGen);
        }

        if (libKey is not null && TryRestorePreservedPage(libKey))
        {
            TryRestoreLibScroll();
            PlayPageContentEntrance(transition);
            return;
        }

        if (LibrarySubBar.SelectedItem == LibSongsItem)
        {
            var allSongs = (lib.Songs is { Count: > 0 } ? lib.Songs : lib.LikedTracks) ?? new List<TrackDto>();
            if (allSongs.Count == 0)
            {
                RenderEmptyMessage(L10n.Get("library_empty"));
                PlayPageContentEntrance(transition);
                return;
            }
            var sortedSongs = SortLibraryTracks(allSongs);
            MainContentStack.Children.Add(BuildPlayShuffleToolbar(sortedSongs));
            RenderTrackListSection(null, sortedSongs, queueContext: sortedSongs);
            TryRestoreLibScroll();
            PlayPageContentEntrance(transition);
            return;
        }

        if (LibrarySubBar.SelectedItem == LibLikedItem)
        {
            if (lib.LikedTracks.Count == 0)
            {
                RenderEmptyMessage(L10n.Get("library_empty"));
                PlayPageContentEntrance(transition);
                return;
            }
            var sortedLiked = SortLibraryTracks(lib.LikedTracks);
            MainContentStack.Children.Add(BuildPlayShuffleToolbar(sortedLiked));
            RenderTrackListSection(null, sortedLiked, queueContext: sortedLiked);
            TryRestoreLibScroll();
            PlayPageContentEntrance(transition);
            return;
        }

        if (LibrarySubBar.SelectedItem == LibUploadsItem)
        {
            var uploads = lib.UploadedTracks ?? new List<TrackDto>();
            var uploadBtn = new Button
            {
                CornerRadius = new CornerRadius(18),
                Padding = new Thickness(16, 8, 16, 8),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children =
                    {
                        new FontIcon { Glyph = "\uE898", FontSize = 14 },
                        new TextBlock { Text = L10n.Get("upload_songs"), VerticalAlignment = VerticalAlignment.Center }
                    }
                }
            };
            uploadBtn.Click += async (_, _) => await UploadSongsToLibraryAsync(uploadBtn);

            if (uploads.Count == 0)
            {
                var emptyBox = new StackPanel
                {
                    Spacing = 14,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Margin = new Thickness(0, 12, 0, 0)
                };
                emptyBox.Children.Add(new TextBlock
                {
                    Text = L10n.Get("uploads_empty"),
                    Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary),
                    TextWrapping = TextWrapping.Wrap
                });
                uploadBtn.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
                emptyBox.Children.Add(uploadBtn);
                MainContentStack.Children.Add(emptyBox);
                PlayPageContentEntrance(transition);
                return;
            }
            var sortedUploads = SortLibraryTracks(uploads);
            var toolbar = BuildPlayShuffleToolbar(sortedUploads);
            toolbar.Children.Add(uploadBtn);
            MainContentStack.Children.Add(toolbar);
            RenderTrackListSection(null, sortedUploads, queueContext: sortedUploads);
            TryRestoreLibScroll();
            PlayPageContentEntrance(transition);
            return;
        }

        bool isAlbumsTab = LibrarySubBar.SelectedItem == LibAlbumsItem;
        bool isArtistsTab = LibrarySubBar.SelectedItem == LibArtistsItem;
        var rawItems = isArtistsTab
            ? (lib.Artists ?? new List<MediaItemDto>())
            : (isAlbumsTab ? lib.Albums : lib.Playlists);

        if (rawItems.Count == 0)
        {
            RenderEmptyMessage(L10n.Get("library_empty"));
            PlayPageContentEntrance(transition);
            return;
        }

        var items = SortLibraryMediaItems(rawItems, excludeLikedMusic: !isAlbumsTab && !isArtistsTab);
        if (items.Count == 0)
        {
            RenderEmptyMessage(L10n.Get("library_empty"));
            PlayPageContentEntrance(transition);
            return;
        }

        // Crisp, evenly aligned card grid matching BuildMediaCard geometry
        var cards = items.Select(i => (UIElement)BuildMediaCard(i, cardWidth: 168)).ToList();
        var repeater = new ItemsRepeater
        {
            ItemsSource = cards,
            Margin = new Thickness(0, 4, 0, 0),
            Layout = new UniformGridLayout
            {
                MinItemWidth = 168,
                MinItemHeight = 236,
                MinRowSpacing = 16,
                MinColumnSpacing = 16,
                ItemsStretch = UniformGridLayoutItemsStretch.None
            }
        };
        MainContentStack.Children.Add(repeater);
        TryRestoreLibScroll();
        PlayPageContentEntrance(transition);
    }

    private static string NormalizePlaylistKey(string playlistId) =>
        playlistId.StartsWith("VL", StringComparison.OrdinalIgnoreCase) ? playlistId[2..] : playlistId;

    private void RecordRemovedPlaylistTrack(string playlistId, TrackDto track)
    {
        string pid = NormalizePlaylistKey(playlistId);
        if (!_recentlyRemovedFromPlaylist.TryGetValue(pid, out var list))
        {
            list = new List<(string, DateTime)>();
            _recentlyRemovedFromPlaylist[pid] = list;
        }
        var exp = DateTime.UtcNow.AddSeconds(30);
        if (!string.IsNullOrEmpty(track.SetVideoId))
            list.Add(($"svid:{track.SetVideoId}", exp));
        else if (!string.IsNullOrEmpty(track.VideoId))
            list.Add(($"vid:{track.VideoId}", exp));
    }

    private void ClearRemovedPlaylistTrack(string playlistId, string videoId)
    {
        string pid = NormalizePlaylistKey(playlistId);
        if (_recentlyRemovedFromPlaylist.TryGetValue(pid, out var list))
        {
            list.RemoveAll(e => e.Key == $"vid:{videoId}");
        }
    }

    private CollectionDetailDto FilterRecentlyRemoved(CollectionDetailDto detail)
    {
        string pid = NormalizePlaylistKey(detail.PlaylistId);
        if (!_recentlyRemovedFromPlaylist.TryGetValue(pid, out var list) || list.Count == 0)
            return detail;

        var now = DateTime.UtcNow;
        list.RemoveAll(e => e.ExpiresAt <= now);
        if (list.Count == 0)
            return detail;

        var removedSetIds = new HashSet<string>(StringComparer.Ordinal);
        var removedVideoIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, _) in list)
        {
            if (key.StartsWith("svid:", StringComparison.Ordinal))
                removedSetIds.Add(key[5..]);
            else if (key.StartsWith("vid:", StringComparison.Ordinal))
                removedVideoIds.Add(key[4..]);
        }

        var filteredTracks = detail.Tracks
            .Where(t =>
                (string.IsNullOrEmpty(t.SetVideoId) || !removedSetIds.Contains(t.SetVideoId))
                && !removedVideoIds.Contains(t.VideoId))
            .ToList();

        return filteredTracks.Count == detail.Tracks.Count
            ? detail
            : detail with { Tracks = filteredTracks };
    }

    private async Task OpenCollectionAsync(
        string browseId,
        string fallbackTitle,
        string? highlightVideoId = null,
        PageTransitionKind transition = PageTransitionKind.DrillIn,
        bool fromBackStack = false,
        double? restoreScrollY = null)
    {
        SaveCurrentPageScrollOffset();
        PreserveCurrentPageIfEligible();
        if (!fromBackStack)
            _navHistory.NavigateForward(NavHistoryEntry.Collection(browseId, fallbackTitle), MainContentScroll.VerticalOffset);
        long navGen = ++_pageNavigationGen;

        _activePage = "collection";
        _activeCollectionBrowseId = browseId;
        _activeCollection = null;
        SelectMainNavBarSilently(null);
        HideAllSubBars();
        SyncBackButtonVisibility();
        SetPageHeaderTitle(fallbackTitle, transition);
        ClearMainContent();
        ResetMainScroll();

        if (_collectionCache.TryGetValue(browseId, out var cached)
            && (DateTime.UtcNow - cached.CachedAt).TotalMinutes < 5.0)
        {
            SetLoadingState(false);
            var cachedFiltered = FilterRecentlyRemoved(cached.Detail);
            _activeCollection = cachedFiltered;
            RenderCollectionDetail(cachedFiltered, transition, highlightVideoId);
            if (restoreScrollY is double ry && ry > 1.0)
                RestoreMainScrollOffset(ry, navGen);
            return;
        }

        SetLoadingState(true);
        var (detail, err) = await CoreBridge.GetCollectionAsync(browseId);
        if (navGen != _pageNavigationGen) return;
        SetLoadingState(false, err);

        if (detail is null) return;
        BoundedCacheHelper.SetWithTimestamp(_collectionCache, browseId, (detail, DateTime.UtcNow), 16, v => v.Item2);
        var filtered = FilterRecentlyRemoved(detail);
        _activeCollection = filtered;
        RenderCollectionDetail(filtered, transition, highlightVideoId);
        if (restoreScrollY is double ry2 && ry2 > 1.0)
            RestoreMainScrollOffset(ry2, navGen);
    }

    private void RenderCollectionDetail(CollectionDetailDto detail, PageTransitionKind transition, string? highlightVideoId = null)
    {
        ClearMainContent();
        PageHeaderTitle.Text = detail.Title;

        bool compactHero = _windowWidth < 1060;
        double coverDim = compactHero ? 104.0 : 160.0;
        var heroGrid = new Grid { ColumnSpacing = compactHero ? 14 : 20 };
        heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(coverDim) });
        heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var cover = new Border
        {
            Width = coverDim,
            Height = coverDim,
            CornerRadius = new CornerRadius(10),
            Background = GetThemeBrush(ThemeBrushKind.CardBgSecondary),
            BorderBrush = GetThemeBrush(ThemeBrushKind.CardStroke),
            BorderThickness = new Thickness(1)
        };
        string coverSource = detail.ThumbnailUrl;
        if (!string.IsNullOrEmpty(detail.PlaylistId)
            && _recentPlaylistCoverOverrides.TryGetValue(detail.PlaylistId, out var coverOv))
        {
            if (DateTime.UtcNow > coverOv.ExpiresAt || (!string.IsNullOrEmpty(coverSource) && !string.Equals(coverSource, coverOv.StaleUrl, StringComparison.Ordinal)))
                _recentPlaylistCoverOverrides.Remove(detail.PlaylistId);
            else if (File.Exists(coverOv.LocalPath))
                coverSource = coverOv.LocalPath;
        }
        if (Uri.TryCreate(coverSource, UriKind.Absolute, out var uri))
            cover.Child = new Image { Source = MemoryHelper.CreateBoundedBitmap(uri, 180), Stretch = Stretch.UniformToFill };

        var infoStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 6 };
        infoStack.Children.Add(new TextBlock
        {
            Text = detail.Title,
            Style = (Style)Application.Current.Resources[compactHero ? "SubtitleTextBlockStyle" : "TitleTextBlockStyle"],
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        var sub = string.IsNullOrWhiteSpace(detail.Subtitle)
            ? $"{detail.Tracks.Count} {L10n.Get("songs_count")}"
            : $"{detail.Subtitle} • {detail.Tracks.Count} {L10n.Get("songs_count")}";
        var subTextBlock = new TextBlock
        {
            Text = sub,
            Style = (Style)Application.Current.Resources["BodyTextBlockStyle"],
            Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary),
            TextWrapping = TextWrapping.Wrap
        };
        infoStack.Children.Add(subTextBlock);

        var actionsBar = BuildPlayShuffleToolbar(detail.Tracks, compact: compactHero);
        if (detail.IsAlbum)
        {
            // Capture browse ID synchronously before any async click/await so navigating away never corrupts another album!
            string? capturedAlbumBrowseId = _activeCollectionBrowseId;
            bool isSaved = _savedAlbumOverrides.TryGetValue(detail.PlaylistId, out var ovSaved)
                ? ovSaved
                : (!string.IsNullOrWhiteSpace(capturedAlbumBrowseId) && _savedAlbumOverrides.TryGetValue(capturedAlbumBrowseId, out var ovBrowse)
                    ? ovBrowse
                    : (detail.IsSavedToLibrary
                       || (_libraryCache?.Albums?.Any(a =>
                           string.Equals(a.BrowseId, detail.PlaylistId, StringComparison.OrdinalIgnoreCase)
                           || (!string.IsNullOrWhiteSpace(capturedAlbumBrowseId) && string.Equals(a.BrowseId, capturedAlbumBrowseId, StringComparison.OrdinalIgnoreCase))) ?? false)));

            var saveAlbumIcon = new FontIcon { FontSize = 14 };
            var saveAlbumText = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
            var saveAlbumBtn = new Button
            {
                Padding = new Thickness(compactHero ? 12 : 14, compactHero ? 7 : 8, compactHero ? 12 : 14, compactHero ? 7 : 8),
                CornerRadius = new CornerRadius(6),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 7,
                    Children = { saveAlbumIcon, saveAlbumText }
                }
            };

            void SyncSaveAlbumVisual(bool saved)
            {
                saveAlbumIcon.Glyph = saved ? "\uE73E" : "\uE8F1";
                saveAlbumText.Text = L10n.Get(saved ? "album_saved" : "save_album");
                saveAlbumIcon.Foreground = saved
                    ? GetActiveAccentBrush(textVariant: true)
                    : GetThemeBrush(ThemeBrushKind.TextPrimary);
                ToolTipService.SetToolTip(saveAlbumBtn, L10n.Get(saved ? "remove_saved_album" : "save_album"));
            }

            SyncSaveAlbumVisual(isSaved);
            saveAlbumBtn.Click += async (_, _) =>
            {
                if (!_account.SignedIn)
                {
                    ShowToast(L10n.Get("sign_in_to_save_album"));
                    return;
                }
                if (string.IsNullOrWhiteSpace(detail.AudioPlaylistId))
                {
                    ShowErrorToast(L10n.Get("album_save_error"));
                    return;
                }

                bool targetSave = !isSaved;
                saveAlbumBtn.IsEnabled = false;
                try
                {
                    var (ok, err) = await CoreBridge.RatePlaylistAsync(detail.AudioPlaylistId, targetSave);
                    if (ok)
                    {
                        isSaved = targetSave;
                        var openedBrowseId = capturedAlbumBrowseId;
                        _savedAlbumOverrides[detail.PlaylistId] = isSaved;
                        if (!string.IsNullOrWhiteSpace(openedBrowseId))
                            _savedAlbumOverrides[openedBrowseId] = isSaved;
                        if (!string.IsNullOrWhiteSpace(detail.AudioPlaylistId))
                            _savedAlbumOverrides[detail.AudioPlaylistId] = isSaved;

                        SyncSaveAlbumVisual(isSaved);
                        InvalidateCollectionCache(detail.PlaylistId);
                        if (!string.IsNullOrWhiteSpace(openedBrowseId))
                            InvalidateCollectionCache(openedBrowseId);
                        InvalidatePreservedPagesByPrefix("library:");

                        if (_libraryCache is not null)
                        {
                            bool MatchesThisAlbum(MediaItemDto a)
                            {
                                if (string.IsNullOrWhiteSpace(a.BrowseId)) return false;
                                if (string.Equals(a.BrowseId, detail.PlaylistId, StringComparison.OrdinalIgnoreCase)) return true;
                                if (!string.IsNullOrWhiteSpace(openedBrowseId) && string.Equals(a.BrowseId, openedBrowseId, StringComparison.OrdinalIgnoreCase)) return true;
                                if (!string.IsNullOrWhiteSpace(detail.AudioPlaylistId) && string.Equals(a.BrowseId, detail.AudioPlaylistId, StringComparison.OrdinalIgnoreCase)) return true;
                                return false;
                            }

                            if (isSaved)
                            {
                                if (!_libraryCache.Albums.Any(MatchesThisAlbum))
                                {
                                    string artistName = detail.Tracks.FirstOrDefault()?.Artist ?? detail.Subtitle;
                                    string targetBrowseId = !string.IsNullOrWhiteSpace(openedBrowseId) ? openedBrowseId : detail.PlaylistId;
                                    _libraryCache.Albums.Insert(0, new MediaItemDto(
                                        Kind: "album",
                                        VideoId: "",
                                        BrowseId: targetBrowseId,
                                        Title: detail.Title,
                                        Subtitle: detail.Subtitle,
                                        Artist: artistName,
                                        DurationSecs: 0,
                                        DurationText: "",
                                        ThumbnailUrl: detail.ThumbnailUrl,
                                        HighResThumbnailUrl: detail.ThumbnailUrl,
                                        IsExplicit: false));
                                }
                            }
                            else
                            {
                                _libraryCache.Albums.RemoveAll(MatchesThisAlbum);
                            }
                        }

                        ShowToast(L10n.Get(isSaved ? "album_saved_toast" : "album_removed_toast"));
                    }
                    else if (!string.IsNullOrEmpty(err))
                    {
                        ShowErrorToast(err);
                    }
                }
                catch (Exception ex)
                {
                    AudioQualityHelper.LogDiagnostic($"SaveAlbum toggle error: {ex.Message}");
                    ShowErrorToast(ex.Message);
                }
                finally
                {
                    saveAlbumBtn.IsEnabled = true;
                }
            };

            actionsBar.Children.Add(saveAlbumBtn);
        }
        infoStack.Children.Add(actionsBar);
        if (detail.IsEditable)
        {
            var editBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var editBtn = new Button
            {
                Padding = new Thickness(12, 7, 12, 7),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    Children =
                    {
                        new FontIcon { Glyph = "\uE70F", FontSize = 13 },
                        new TextBlock { Text = L10n.Get("edit_playlist"), VerticalAlignment = VerticalAlignment.Center }
                    }
                }
            };
            editBtn.Click += (_, _) => _ = ShowEditPlaylistDialogAsync(detail);

            var delBtn = new Button
            {
                Padding = new Thickness(12, 7, 12, 7),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    Children =
                    {
                        new FontIcon { Glyph = "\uE74D", FontSize = 13 },
                        new TextBlock { Text = L10n.Get("delete_playlist"), VerticalAlignment = VerticalAlignment.Center }
                    }
                }
            };
            delBtn.Click += (_, _) => _ = ShowDeletePlaylistDialogAsync(detail);

            editBar.Children.Add(editBtn);
            editBar.Children.Add(delBtn);
            infoStack.Children.Add(editBar);
        }

        Grid.SetColumn(cover, 0);
        Grid.SetColumn(infoStack, 1);
        heroGrid.Children.Add(cover);
        heroGrid.Children.Add(infoStack);

        MainContentStack.Children.Add(heroGrid);

        StackPanel? tracksListPanel = null;
        if (detail.Tracks.Count > 0)
            tracksListPanel = RenderTrackListSection(
                null,
                detail.Tracks,
                queueContext: detail.Tracks,
                editablePlaylistId: detail.IsEditable ? detail.PlaylistId : null,
                highlightVideoId: highlightVideoId);
        else
        {
            tracksListPanel = new StackPanel { Spacing = 4 };
            MainContentStack.Children.Add(tracksListPanel);
            RenderEmptyMessage(L10n.Get("library_empty"));
        }

        if (detail.IsEditable && !string.IsNullOrWhiteSpace(detail.PlaylistId))
        {
            _activeCollectionTracksPanel = tracksListPanel;
            _activeCollectionSubText = subTextBlock;
            if (detail.Tracks.Count > 0)
                AppendPlaylistRecommendationsSection(detail, subTextBlock, tracksListPanel);
        }

        PlayPageContentEntrance(transition);
    }

    private bool TryAppendTrackToActiveCollectionUi(
        string targetPlaylistId,
        TrackDto track,
        bool compensateScrollForBelow = false,
        bool notifyRecommendations = true)
    {
        if (_activePage != "collection"
            || _activeCollection is null
            || !_activeCollection.IsEditable
            || _activeCollectionTracksPanel is null
            || _activeCollectionSubText is null)
            return false;

        if (!string.Equals(NormalizePlaylistKey(_activeCollection.PlaylistId), NormalizePlaylistKey(targetPlaylistId), StringComparison.OrdinalIgnoreCase))
            return false;

        if (_activeCollection.Tracks.Any(t => string.Equals(t.VideoId, track.VideoId, StringComparison.Ordinal)))
            return false;

        double offsetBefore = MainContentScroll.VerticalOffset;
        double tracksHeightBefore = _activeCollectionTracksPanel.ActualHeight;

        // If playlist was previously empty, remove the empty placeholder TextBlock cleanly
        if (_activeCollection.Tracks.Count == 0)
        {
            for (int i = MainContentStack.Children.Count - 1; i >= 0; i--)
            {
                if (MainContentStack.Children[i] is TextBlock tb && tb.Text == L10n.Get("library_empty"))
                    MainContentStack.Children.RemoveAt(i);
            }
        }

        int newIdx = _activeCollection.Tracks.Count;
        var activeDetail = _activeCollection;
        activeDetail.Tracks.Add(track);
        _activeCollectionSubText.Text = string.IsNullOrWhiteSpace(activeDetail.Subtitle)
            ? $"{activeDetail.Tracks.Count} {L10n.Get("songs_count")}"
            : $"{activeDetail.Subtitle} • {activeDetail.Tracks.Count} {L10n.Get("songs_count")}";

        var addedRow = BuildTrackRow(
            track,
            () => PlayListAsQueue(activeDetail.Tracks, newIdx),
            editablePlaylistId: activeDetail.PlaylistId);
        addedRow.Opacity = 0;
        _activeCollectionTracksPanel.Children.Add(addedRow);
        AnimateOpacity(addedRow, 1.0, 200);

        if (compensateScrollForBelow && offsetBefore > 1.0)
        {
            var panelRef = _activeCollectionTracksPanel;
            DispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    panelRef.UpdateLayout();
                    double delta = panelRef.ActualHeight - tracksHeightBefore;
                    if (delta > 1.0)
                    {
                        _wheelRouter?.ResetTarget(MainContentScroll);
                        MainContentScroll.ScrollTo(0, offsetBefore + delta, new ScrollingScrollOptions(ScrollingAnimationMode.Disabled));
                    }
                }
                catch { }
            });
        }

        if (notifyRecommendations)
            _activeCollectionOnTrackAdded?.Invoke(track);

        return true;
    }

    private void AppendPlaylistRecommendationsSection(
        CollectionDetailDto detail,
        TextBlock subTextBlock,
        StackPanel tracksListPanel)
    {
        var section = new StackPanel
        {
            Spacing = 10,
            Margin = new Thickness(0, 20, 0, 8)
        };

        var headerGrid = new Grid { ColumnSpacing = 12 };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(new TextBlock
        {
            Text = L10n.Get("recommended_title"),
            Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"]
        });
        titleStack.Children.Add(new TextBlock
        {
            Text = L10n.Get("recommended_subtitle"),
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary)
        });

        var refreshBtn = new Button
        {
            Padding = new Thickness(10, 6, 12, 6),
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center,
            IsTabStop = false,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    new FontIcon { Glyph = "\uE72C", FontSize = 12 },
                    new TextBlock
                    {
                        Text = L10n.Get("recommended_refresh"),
                        Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                        VerticalAlignment = VerticalAlignment.Center
                    }
                }
            }
        };

        Grid.SetColumn(titleStack, 0);
        Grid.SetColumn(refreshBtn, 1);
        headerGrid.Children.Add(titleStack);
        headerGrid.Children.Add(refreshBtn);
        section.Children.Add(headerGrid);

        var recListPanel = new StackPanel { Spacing = 4 };
        section.Children.Add(recListPanel);
        MainContentStack.Children.Add(section);

        long expectedNavGen = _pageNavigationGen;
        var sessionDismissedIds = new HashSet<string>(StringComparer.Ordinal);
        var currentDisplayedIds = new List<string>();
        var lastShownPool = new List<TrackDto>();

        refreshBtn.Click += (_, _) =>
        {
            // Remember every song the user skipped in this session so Refresh surfaces genuinely new tracks!
            foreach (var id in currentDisplayedIds)
            {
                if (!string.IsNullOrWhiteSpace(id))
                    sessionDismissedIds.Add(id);
            }
            _playlistRecRotation++;
            _playlistRecCache.Remove(detail.PlaylistId);
            _ = LoadPlaylistRecommendationsAsync(
                detail,
                subTextBlock,
                tracksListPanel,
                recListPanel,
                refreshBtn,
                expectedNavGen,
                sessionDismissedIds,
                currentDisplayedIds,
                lastShownPool,
                forceRefresh: true);
        };

        _ = LoadPlaylistRecommendationsAsync(
            detail,
            subTextBlock,
            tracksListPanel,
            recListPanel,
            refreshBtn,
            expectedNavGen,
            sessionDismissedIds,
            currentDisplayedIds,
            lastShownPool,
            forceRefresh: false);
    }

    private async Task LoadPlaylistRecommendationsAsync(
        CollectionDetailDto detail,
        TextBlock subTextBlock,
        StackPanel tracksListPanel,
        StackPanel recListPanel,
        Button refreshBtn,
        long expectedNavGen,
        HashSet<string> sessionDismissedIds,
        List<string> currentDisplayedIds,
        List<TrackDto> lastShownPool,
        bool forceRefresh)
    {
        const int visibleCount = 8;
        long recGen = ++_playlistRecGeneration;
        refreshBtn.IsEnabled = false;

        // Lock panel height and render full track-row skeletons so Refresh NEVER pushes scroll upward!
        double prevScrollY = MainContentScroll.VerticalOffset;
        double lockedMinHeight = Math.Max(recListPanel.ActualHeight, visibleCount * 66.0);
        recListPanel.MinHeight = lockedMinHeight;

        PruneRenderedTrackRowsInside(recListPanel);
        MemoryHelper.ClearPanelAndReleaseImages(recListPanel);
        var skeletonHost = BuildTrackListSkeleton(visibleCount, includeTrailingPill: true);
        recListPanel.Children.Add(skeletonHost);
        var skeletonPulse = StartSkeletonPulse(skeletonHost);

        try
        {
            List<TrackDto> pool;
            if (!forceRefresh
                && sessionDismissedIds.Count == 0
                && _playlistRecCache.TryGetValue(detail.PlaylistId, out var cached)
                && (DateTime.UtcNow - cached.CachedAt).TotalMinutes < 5.0)
            {
                pool = PlaylistRecommendationHelper.RankAndFilterRecommendations(
                    detail.Tracks,
                    new IReadOnlyList<TrackDto>[] { cached.Pool },
                    excludedVideoIds: sessionDismissedIds,
                    maxResults: 16);
            }
            else
            {
                var seeds = PlaylistRecommendationHelper.SelectRecommendationSeeds(
                    detail.Tracks,
                    maxSeeds: 4,
                    rotationOffset: _playlistRecRotation);

                // When refreshing, mix in 1-2 second-hop seeds from previously surfaced vibe-matched tracks
                // so even small 1-2 song playlists always discover fresh recommendations!
                var querySeeds = new List<string>(seeds);
                if (forceRefresh && lastShownPool.Count > 0)
                {
                    int hopIdx = ((_playlistRecRotation - 1) % lastShownPool.Count + lastShownPool.Count) % lastShownPool.Count;
                    var hop1 = lastShownPool[hopIdx].VideoId;
                    if (!string.IsNullOrWhiteSpace(hop1) && !querySeeds.Contains(hop1))
                        querySeeds.Add(hop1);
                    if (lastShownPool.Count > 1)
                    {
                        var hop2 = lastShownPool[(hopIdx + 1) % lastShownPool.Count].VideoId;
                        if (!string.IsNullOrWhiteSpace(hop2) && !querySeeds.Contains(hop2))
                            querySeeds.Add(hop2);
                    }
                }

                if (querySeeds.Count == 0)
                {
                    pool = new List<TrackDto>();
                }
                else
                {
                    var tasks = querySeeds.Select(CoreBridge.GetUpNextAsync).ToArray();
                    var results = await Task.WhenAll(tasks);
                    if (recGen != _playlistRecGeneration || expectedNavGen != _pageNavigationGen) return;

                    var candidateLists = new List<IReadOnlyList<TrackDto>>(results.Length);
                    foreach (var list in results)
                        candidateLists.Add(list);

                    pool = PlaylistRecommendationHelper.RankAndFilterRecommendations(
                        detail.Tracks,
                        candidateLists,
                        excludedVideoIds: sessionDismissedIds,
                        maxResults: 16);

                    // Graceful wrap-around only if user refreshed through every available candidate
                    if (pool.Count == 0 && sessionDismissedIds.Count > 0)
                    {
                        sessionDismissedIds.Clear();
                        pool = PlaylistRecommendationHelper.RankAndFilterRecommendations(
                            detail.Tracks,
                            candidateLists,
                            maxResults: 16);
                    }

                    if (pool.Count > 0)
                    {
                        BoundedCacheHelper.SetWithTimestamp(_playlistRecCache, detail.PlaylistId, (pool, DateTime.UtcNow), 12, v => v.Item2);
                    }
                }
            }

            if (recGen != _playlistRecGeneration || expectedNavGen != _pageNavigationGen) return;

            var displayed = pool.Take(visibleCount).ToList();
            var backupQueue = new Queue<TrackDto>(pool.Skip(visibleCount));
            var displayedIds = new HashSet<string>(displayed.Select(t => t.VideoId), StringComparer.Ordinal);
            var rowByVideoId = new Dictionary<string, FrameworkElement>(StringComparer.Ordinal);

            currentDisplayedIds.Clear();
            currentDisplayedIds.AddRange(displayed.Select(t => t.VideoId));
            if (pool.Count > 0)
            {
                lastShownPool.Clear();
                lastShownPool.AddRange(pool);
            }

            try { skeletonPulse.Stop(); } catch { }
            recListPanel.Children.Clear();
            if (displayed.Count == 0)
            {
                recListPanel.MinHeight = 0;
                recListPanel.Children.Add(new TextBlock
                {
                    Text = L10n.Get("recommended_empty"),
                    Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                    Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary),
                    Margin = new Thickness(4, 8, 4, 8)
                });
                return;
            }

            void ReplaceRecommendedRowInPlace(string removedVideoId, FrameworkElement? removedRow)
            {
                int rowIdx = removedRow is not null ? recListPanel.Children.IndexOf(removedRow) : -1;
                if (rowIdx < 0 && rowByVideoId.TryGetValue(removedVideoId, out var mapped))
                {
                    removedRow = mapped;
                    rowIdx = recListPanel.Children.IndexOf(mapped);
                }

                displayedIds.Remove(removedVideoId);
                currentDisplayedIds.Remove(removedVideoId);
                rowByVideoId.Remove(removedVideoId);
                if (_playlistRecCache.TryGetValue(detail.PlaylistId, out var cEntry))
                    cEntry.Pool.RemoveAll(t => t.VideoId == removedVideoId);

                var existingIds = new HashSet<string>(detail.Tracks.Select(t => t.VideoId), StringComparer.Ordinal);
                var existingSigs = new HashSet<string>(
                    detail.Tracks.Select(t => PlaylistRecommendationHelper.NormalizeTrackSignature(t.Title, t.Artist))
                        .Where(s => !string.IsNullOrEmpty(s)),
                    StringComparer.Ordinal);

                TrackDto? replacement = null;
                while (backupQueue.Count > 0)
                {
                    var next = backupQueue.Dequeue();
                    var nextSig = PlaylistRecommendationHelper.NormalizeTrackSignature(next.Title, next.Artist);
                    if (existingIds.Contains(next.VideoId)
                        || sessionDismissedIds.Contains(next.VideoId)
                        || (!string.IsNullOrEmpty(nextSig) && existingSigs.Contains(nextSig))
                        || !displayedIds.Add(next.VideoId))
                        continue;
                    replacement = next;
                    break;
                }

                if (replacement is not null && rowIdx >= 0)
                {
                    currentDisplayedIds.Add(replacement.VideoId);
                    var nextRow = BuildRecommendedRow(replacement);
                    nextRow.Opacity = 0;
                    recListPanel.Children[rowIdx] = nextRow;
                    AnimateOpacity(nextRow, 1.0, 200);
                }
                else if (removedRow is not null)
                {
                    recListPanel.Children.Remove(removedRow);
                }

                if (recListPanel.Children.Count == 0)
                {
                    recListPanel.Children.Add(new TextBlock
                    {
                        Text = L10n.Get("recommended_empty"),
                        Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                        Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary),
                        Margin = new Thickness(4, 8, 4, 8)
                    });
                }
            }

            // If user adds a song to this active playlist from Search / Add-to-Playlist modal, sync Recommended live too!
            _activeCollectionOnTrackAdded = addedTrack =>
            {
                if (recGen != _playlistRecGeneration || expectedNavGen != _pageNavigationGen) return;
                if (rowByVideoId.TryGetValue(addedTrack.VideoId, out var existingRecRow))
                {
                    ReplaceRecommendedRowInPlace(addedTrack.VideoId, existingRecRow);
                }
            };

            FrameworkElement BuildRecommendedRow(TrackDto recTrack)
            {
                var addBtn = new Button
                {
                    Padding = new Thickness(10, 5, 12, 5),
                    CornerRadius = new CornerRadius(6),
                    VerticalAlignment = VerticalAlignment.Center,
                    IsTabStop = false,
                    Content = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 6,
                        Children =
                        {
                            new FontIcon { Glyph = "\uE8F1", FontSize = 13 },
                            new TextBlock
                            {
                                Text = L10n.Get("recommended_add"),
                                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                                FontWeight = FontWeights.SemiBold,
                                VerticalAlignment = VerticalAlignment.Center
                            }
                        }
                    }
                };
                ToolTipService.SetToolTip(addBtn, L10n.Get("ctx_add_playlist"));
                addBtn.PointerPressed += (_, e) => e.Handled = true;
                addBtn.Tapped += (_, e) => e.Handled = true;

                FrameworkElement? rowRef = null;
                addBtn.Click += async (_, _) =>
                {
                    _lastMetaLinkClickAt = DateTime.UtcNow;
                    addBtn.IsEnabled = false;
                    try
                    {
                        var (ok, err) = await CoreBridge.AddToPlaylistAsync(detail.PlaylistId, recTrack.VideoId);
                        if (ok)
                        {
                            ClearRemovedPlaylistTrack(detail.PlaylistId, recTrack.VideoId);
                            InvalidateCollectionCache(detail.PlaylistId);

                            // Smoothly append into playlist above & preserve viewport position so Recommended stays anchored!
                            if (!TryAppendTrackToActiveCollectionUi(detail.PlaylistId, recTrack, compensateScrollForBelow: true, notifyRecommendations: false))
                            {
                                if (!detail.Tracks.Any(t => t.VideoId == recTrack.VideoId))
                                {
                                    int newIdx = detail.Tracks.Count;
                                    detail.Tracks.Add(recTrack);
                                    subTextBlock.Text = string.IsNullOrWhiteSpace(detail.Subtitle)
                                        ? $"{detail.Tracks.Count} {L10n.Get("songs_count")}"
                                        : $"{detail.Subtitle} • {detail.Tracks.Count} {L10n.Get("songs_count")}";
                                    tracksListPanel.Children.Add(BuildTrackRow(
                                        recTrack,
                                        () => PlayListAsQueue(detail.Tracks, newIdx),
                                        editablePlaylistId: detail.PlaylistId));
                                }
                            }

                            // Smoothly replace the added song IN-PLACE at the exact same slot!
                            ReplaceRecommendedRowInPlace(recTrack.VideoId, rowRef);
                            ShowToast($"{L10n.Get("added_to_playlist")}: {detail.Title}");
                        }
                        else
                        {
                            addBtn.IsEnabled = true;
                            if (!string.IsNullOrEmpty(err))
                                ShowErrorToast(err);
                        }
                    }
                    catch (Exception ex)
                    {
                        addBtn.IsEnabled = true;
                        AudioQualityHelper.LogDiagnostic($"AddRecommendedToPlaylist error: {ex.Message}");
                        ShowErrorToast(ex.Message);
                    }
                };

                rowRef = BuildTrackRow(
                    recTrack,
                    () => _ = PlayTrackAsync(recTrack, resetQueue: true),
                    editablePlaylistId: null,
                    trailingAction: addBtn);
                rowByVideoId[recTrack.VideoId] = rowRef;
                return rowRef;
            }

            foreach (var recTrack in displayed)
            {
                var row = BuildRecommendedRow(recTrack);
                if (forceRefresh)
                {
                    row.Opacity = 0;
                    recListPanel.Children.Add(row);
                    AnimateOpacity(row, 1.0, 200);
                }
                else
                {
                    recListPanel.Children.Add(row);
                }
            }

            recListPanel.MinHeight = 0;
            if (forceRefresh && prevScrollY > 1.0)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    try
                    {
                        double clampedY = Math.Min(prevScrollY, Math.Max(0, MainContentScroll.ScrollableHeight));
                        if (Math.Abs(MainContentScroll.VerticalOffset - clampedY) > 4.0)
                        {
                            _wheelRouter?.ResetTarget(MainContentScroll);
                            MainContentScroll.ScrollTo(0, clampedY, new ScrollingScrollOptions(ScrollingAnimationMode.Disabled));
                        }
                    }
                    catch { }
                });
            }
        }
        catch (Exception ex)
        {
            try { skeletonPulse.Stop(); } catch { }
            AudioQualityHelper.LogDiagnostic($"LoadPlaylistRecommendationsAsync error: {ex.Message}");
            if (recGen == _playlistRecGeneration && expectedNavGen == _pageNavigationGen)
            {
                recListPanel.MinHeight = 0;
                recListPanel.Children.Clear();
                recListPanel.Children.Add(new TextBlock
                {
                    Text = L10n.Get("recommended_empty"),
                    Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                    Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary),
                    Margin = new Thickness(4, 8, 4, 8)
                });
            }
        }
        finally
        {
            try { skeletonPulse.Stop(); } catch { }
            if (recGen == _playlistRecGeneration && expectedNavGen == _pageNavigationGen)
            {
                recListPanel.MinHeight = 0;
                refreshBtn.IsEnabled = true;
            }
        }
    }

    private async Task OpenArtistAsync(
        string? artistBrowseId,
        string artistName,
        PageTransitionKind transition = PageTransitionKind.DrillIn,
        bool fromBackStack = false,
        double? restoreScrollY = null)
    {
        SaveCurrentPageScrollOffset();
        PreserveCurrentPageIfEligible();
        string displayName = string.IsNullOrWhiteSpace(artistName) ? L10n.Get("ctx_go_to_artist") : artistName;
        if (!fromBackStack)
            _navHistory.NavigateForward(NavHistoryEntry.Artist(artistBrowseId, displayName), MainContentScroll.VerticalOffset);
        long navGen = ++_pageNavigationGen;

        _activePage = "artist";
        _activeCollectionBrowseId = null;
        _activeCollection = null;
        SelectMainNavBarSilently(null);
        HideAllSubBars();
        SyncBackButtonVisibility();
        ClearMainContent();
        ResetMainScroll();
        // Keep top header title hidden (Opacity=0) at top of Artist page so it never flashes & disappears during load;
        // it smoothly fades in as a sticky title beside BackButton when scrolling past the hero!
        PageHeaderTitle.Text = displayName;
        PageHeaderTitle.Visibility = Visibility.Visible;
        PageHeaderTitle.Opacity = 0.0;

        string artistCacheKey = !string.IsNullOrWhiteSpace(artistBrowseId)
            ? artistBrowseId
            : $"name:{artistName.Trim().ToLowerInvariant()}";
        ArtistDetailDto? artist = null;
        string? err = null;
        if (_artistCache.TryGetValue(artistCacheKey, out var cachedArtist)
            && (DateTime.UtcNow - cachedArtist.CachedAt).TotalMinutes < 5.0)
        {
            SetLoadingState(false);
            artist = cachedArtist.Artist;
        }
        else
        {
            SetLoadingState(true);
            (artist, err) = await CoreBridge.GetArtistAsync(artistBrowseId, artistName);
            if (navGen != _pageNavigationGen) return;
            SetLoadingState(false, err);
            if (artist is not null)
            {
                BoundedCacheHelper.SetWithTimestamp(_artistCache, artistCacheKey, (artist, DateTime.UtcNow), 16, v => v.Item2);
            }
        }

        if (artist is null)
        {
            PageHeaderTitle.Opacity = 1.0;
            RenderEmptyMessage(err ?? L10n.Get("artist_not_found"));
            PlayPageContentEntrance(PageTransitionKind.DrillIn);
            return;
        }

        bool compactHero = _windowWidth < 1060;
        bool hasBanner = !string.IsNullOrWhiteSpace(artist.ThumbnailUrl)
            && Uri.TryCreate(artist.ThumbnailUrl, UriKind.Absolute, out _);

        if (hasBanner)
        {
            ApplyArtistHeroBackdrop(artist.ThumbnailUrl, compactHero);
        }

        PageHeaderTitle.Text = artist.Name;
        PageHeaderTitle.Visibility = Visibility.Visible;
        PageHeaderTitle.Opacity = 0.0;

        // Frameless open typography floating directly over the diffused full-bleed Windows 11 Acrylic artist backdrop!
        var infoStack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            Spacing = 6,
            MaxWidth = compactHero ? 500 : 620,
            Margin = new Thickness(0, hasBanner ? (compactHero ? 92 : 156) : 4, 0, 4)
        };
        infoStack.Children.Add(new TextBlock
        {
            Text = artist.Name,
            FontSize = compactHero ? 30 : 44,
            FontWeight = FontWeights.Bold,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        if (!string.IsNullOrWhiteSpace(artist.Subscribers))
        {
            infoStack.Children.Add(new TextBlock
            {
                Text = artist.Subscribers,
                Style = (Style)Application.Current.Resources["BodyTextBlockStyle"],
                FontWeight = FontWeights.SemiBold,
                Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary)
            });
        }
        if (!string.IsNullOrWhiteSpace(artist.Description))
        {
            infoStack.Children.Add(new TextBlock
            {
                Text = artist.Description,
                Style = (Style)Application.Current.Resources["BodyTextBlockStyle"],
                Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary),
                MaxLines = 2,
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 2, 0, 0)
            });

            if (artist.Description.Length > 130)
            {
                var capturedArtistName = artist.Name;
                var capturedBio = artist.Description;
                var moreBtn = new HyperlinkButton
                {
                    Content = L10n.Get("read_more"),
                    FontWeight = FontWeights.SemiBold,
                    Foreground = GetThemeBrush(ThemeBrushKind.TextPrimary),
                    Padding = new Thickness(0, 2, 0, 2)
                };
                moreBtn.Click += async (_, _) =>
                {
                    if (_dialogOpen || Content?.XamlRoot is null) return;
                    _dialogOpen = true;
                    try
                    {
                        var bioScroll = new ScrollView
                        {
                            MaxHeight = 360,
                            Content = new TextBlock
                            {
                                Text = capturedBio,
                                Style = (Style)Application.Current.Resources["BodyTextBlockStyle"],
                                TextWrapping = TextWrapping.Wrap
                            }
                        };
                        var dlg = new ContentDialog
                        {
                            Title = capturedArtistName,
                            Content = bioScroll,
                            CloseButtonText = L10n.Get("close"),
                            DefaultButton = ContentDialogButton.Close,
                            RequestedTheme = EffectiveElementTheme,
                            XamlRoot = Content.XamlRoot
                        };
                        await dlg.ShowAsync();
                    }
                    catch { }
                    finally { _dialogOpen = false; }
                };
                infoStack.Children.Add(moreBtn);
            }
        }
        if (artist.TopSongs.Count > 0)
        {
            var toolbar = BuildPlayShuffleToolbar(artist.TopSongs, compact: compactHero);
            toolbar.Margin = new Thickness(0, 10, 0, 0);
            infoStack.Children.Add(toolbar);
        }

        MainContentStack.Children.Add(infoStack);

        if (artist.TopSongs.Count > 0)
        {
            RenderTrackListSection(L10n.Get("artist_top_songs"), artist.TopSongs, queueContext: artist.TopSongs);
        }

        if (artist.Shelves.Count > 0)
        {
            RenderShelves(artist.Shelves);
        }
        else if (artist.TopSongs.Count == 0)
        {
            RenderEmptyMessage(L10n.Get("library_empty"));
        }

        if (restoreScrollY is double ry && ry > 1.0)
            RestoreMainScrollOffset(ry, navGen);
        PlayPageContentEntrance(transition);
    }

    private async Task GoToAlbumAsync(TrackDto track, string? highlightVideoId = null)
    {
        try
        {
            if (!string.IsNullOrEmpty(track.AlbumBrowseId))
            {
                await OpenCollectionAsync(
                    track.AlbumBrowseId,
                    string.IsNullOrWhiteSpace(track.Album) ? track.Title : track.Album,
                    highlightVideoId);
                return;
            }

            long navGen = _pageNavigationGen;
            SetLoadingState(true);
            var (albumId, err) = await CoreBridge.ResolveAlbumBrowseIdAsync(
                track.VideoId, track.Title, track.Artist, track.Album);
            if (navGen != _pageNavigationGen || _isWindowClosed) return;
            SetLoadingState(false);

            if (!string.IsNullOrEmpty(albumId))
            {
                await OpenCollectionAsync(
                    albumId,
                    string.IsNullOrWhiteSpace(track.Album) ? track.Title : track.Album,
                    highlightVideoId);
            }
            else
            {
                ShowErrorToast(err ?? L10n.Get("album_not_found"));
            }
        }
        catch (Exception ex)
        {
            SetLoadingState(false);
            AudioQualityHelper.LogDiagnostic($"GoToAlbum error: {ex.Message}");
            ShowErrorToast(L10n.Get("album_not_found"));
        }
    }

    private async Task StartSongRadioAsync(TrackDto track)
    {
        if (track is null || string.IsNullOrWhiteSpace(track.VideoId)) return;

        bool alreadyActive = _currentTrack is not null
            && _currentTrack.VideoId == track.VideoId
            && (_playbackStatus == "playing" || _playbackStatus == "paused" || _playbackStatus == "loading");

        if (alreadyActive)
        {
            // Keep the active track playing seamlessly without restarting it; replace Up Next with radio tracks!
            ShowToast($"{L10n.Get("radio_started")}: {track.Title}");
            var activeTrack = _currentTrack!;
            var radioTracks = await CoreBridge.GetUpNextAsync(activeTrack.VideoId);
            if (_currentTrack?.VideoId != activeTrack.VideoId) return;

            _suppressQueueSync = true;
            try
            {
                _queue.Clear();
                _queue.Add(activeTrack);
                foreach (var item in radioTracks)
                {
                    if (!string.IsNullOrWhiteSpace(item.VideoId) && !_queue.Any(q => q.VideoId == item.VideoId))
                        _queue.Add(item);
                }
            }
            finally
            {
                _suppressQueueSync = false;
            }
            _queueIndex = 0;
            SyncQueueIndexAndRender();
            SavePlaybackSession();
            return;
        }

        _lastPlayedVideoId = null;
        ShowToast($"{L10n.Get("radio_started")}: {track.Title}");
        await PlayTrackAsync(track, resetQueue: true);
    }

    private StackPanel BuildPlayShuffleToolbar(List<TrackDto> tracks, bool compact = false)
    {
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = compact ? 6 : 10, Margin = new Thickness(0, 4, 0, 0) };
        var pad = compact ? new Thickness(10, 6, 10, 6) : new Thickness(16, 8, 16, 8);

        var shuffleBtn = new Button
        {
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            Padding = pad,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = compact ? 6 : 8,
                Children =
                {
                    new FontIcon { Glyph = "\uE8B1", FontSize = 13 },
                    new TextBlock { Text = compact ? L10n.Get("shuffle") : L10n.Get("shuffle_play"), VerticalAlignment = VerticalAlignment.Center }
                }
            }
        };
        shuffleBtn.Click += (_, _) =>
        {
            if (tracks.Count == 0) return;
            var shuffled = tracks.OrderBy(_ => Random.Shared.Next()).ToList();
            PlayListAsQueue(shuffled, 0);
        };

        var playAllBtn = new Button
        {
            Padding = pad,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = compact ? 6 : 8,
                Children =
                {
                    new FontIcon { Glyph = "\uE768", FontSize = 13 },
                    new TextBlock { Text = L10n.Get("play_all"), VerticalAlignment = VerticalAlignment.Center }
                }
            }
        };
        playAllBtn.Click += (_, _) =>
        {
            if (tracks.Count > 0) PlayListAsQueue(tracks, 0);
        };

        bar.Children.Add(shuffleBtn);
        bar.Children.Add(playAllBtn);
        return bar;
    }

    private async Task ExecuteSearchAsync(
        string query,
        string filter,
        PageTransitionKind transition = PageTransitionKind.DrillIn,
        bool restoreScroll = false,
        bool fromBackStack = false,
        double? explicitScrollY = null)
    {
        SaveCurrentPageScrollOffset();
        PreserveCurrentPageIfEligible();
        string searchKey = $"{filter}::{query.Trim().ToLowerInvariant()}";
        var now = DateTime.UtcNow;
        // Guard against duplicate WinUI QuerySubmitted / filter triggers within 800ms
        if (!fromBackStack && _activePage == "search" && searchKey == _activeSearchKey && (now - _activeSearchAt).TotalMilliseconds < 800)
            return;
        _activeSearchKey = searchKey;
        _activeSearchAt = now;

        if (!fromBackStack)
            _navHistory.NavigateForward(NavHistoryEntry.Search(query, filter), MainContentScroll.VerticalOffset);
        long navGen = ++_pageNavigationGen;

        _activePage = "search";
        SelectMainNavBarSilently(null);
        if (_librarySubBarLoaded && LibrarySubBar is not null)
            LibrarySubBar.Visibility = Visibility.Collapsed;
        if (_libraryActionsLoaded && LibraryActionsPanel is not null)
        {
            LibraryActionsPanel.Visibility = Visibility.Collapsed;
            LibraryNewPlaylistButton.Visibility = Visibility.Collapsed;
        }
        SyncBackButtonVisibility();
        EnsureSearchFilterBarLoaded();
        ShowSubBarAnimated(SearchFilterBar, SearchFilterTransform);
        SetPageHeaderTitle($"{L10n.Get("results_for")} \"{query}\"", transition);
        ClearMainContent();
        ResetMainScroll();

        void TryRestoreSearchScroll()
        {
            double? targetY = explicitScrollY ?? (restoreScroll && _pageScrollOffsets.TryGetValue($"search:{searchKey}", out double savedY) ? savedY : null);
            if (targetY is double y && y > 1.0)
                RestoreMainScrollOffset(y, navGen);
        }

        // 0ms instant hit from 16-entry search page cache (instant filter tab switching & Back navigation!)
        if (_searchPageCache.TryGetValue(searchKey, out var cachedPage)
            && cachedPage.Tracks.Count > 0
            && (restoreScroll || fromBackStack || (now - cachedPage.CachedAt).TotalMinutes < 3.0))
        {
            SetLoadingState(false);
            RenderTrackListSection(null, cachedPage.Tracks, isSearchResults: true);
            TryRestoreSearchScroll();
            PlayPageContentEntrance(transition);
            return;
        }

        SetLoadingState(true);
        var (tracks, err) = await CoreBridge.SearchAsync(query, filter);
        if (navGen != _pageNavigationGen) return;
        SetLoadingState(false, err);

        if (tracks is not null)
        {
            if (tracks.Count > 0)
            {
                BoundedCacheHelper.SetWithTimestamp(_searchPageCache, searchKey, (tracks, DateTime.UtcNow), 16, v => v.Item2);
            }
            if (tracks.Count == 0) RenderEmptyMessage(L10n.Get("no_results"));
            else RenderTrackListSection(null, tracks, isSearchResults: true);
            TryRestoreSearchScroll();
            PlayPageContentEntrance(transition);
        }
    }

    private async Task OpenMoodAsync(
        MoodChipDto mood,
        PageTransitionKind transition = PageTransitionKind.DrillIn,
        bool fromBackStack = false,
        double? restoreScrollY = null)
    {
        SaveCurrentPageScrollOffset();
        PreserveCurrentPageIfEligible();
        if (!fromBackStack)
            _navHistory.NavigateForward(NavHistoryEntry.Mood(mood.BrowseId, mood.Params, mood.Title), MainContentScroll.VerticalOffset);
        long navGen = ++_pageNavigationGen;
        _activePage = "mood";
        SelectMainNavBarSilently(null);
        HideAllSubBars();
        SyncBackButtonVisibility();
        SetPageHeaderTitle(mood.Title, transition);
        ClearMainContent();
        ResetMainScroll();

        string moodKey = $"{mood.BrowseId}|{mood.Params}|{mood.Title}";
        if (_moodCache.TryGetValue(moodKey, out var cachedMood)
            && (DateTime.UtcNow - cachedMood.CachedAt).TotalMinutes < 5.0)
        {
            SetLoadingState(false);
            if (cachedMood.Shelves is { Count: > 0 }) RenderShelves(cachedMood.Shelves);
            else if (cachedMood.Tracks is not null) RenderTrackListSection(mood.Title, cachedMood.Tracks);
            if (restoreScrollY is double ry && ry > 1.0)
                RestoreMainScrollOffset(ry, navGen);
            PlayPageContentEntrance(transition);
            return;
        }

        SetLoadingState(true);
        var (shelves, err) = !string.IsNullOrEmpty(mood.BrowseId)
            ? await CoreBridge.BrowseAsync(mood.BrowseId, mood.Params)
            : (null, null);
        if (navGen != _pageNavigationGen) return;

        if (shelves is not null && shelves.Count > 0)
        {
            SetLoadingState(false);
            BoundedCacheHelper.SetWithTimestamp(_moodCache, moodKey, (shelves, null, DateTime.UtcNow), 12, v => v.Item3);
            RenderShelves(shelves);
            if (restoreScrollY is double ry && ry > 1.0)
                RestoreMainScrollOffset(ry, navGen);
            PlayPageContentEntrance(transition);
            return;
        }

        var (tracks, searchErr) = await CoreBridge.SearchAsync($"{mood.Title} music", "songs");
        if (navGen != _pageNavigationGen) return;
        SetLoadingState(false, searchErr ?? err);
        if (tracks is not null)
        {
            BoundedCacheHelper.SetWithTimestamp(_moodCache, moodKey, (null, tracks, DateTime.UtcNow), 12, v => v.Item3);
            RenderTrackListSection(mood.Title, tracks);
            if (restoreScrollY is double ry && ry > 1.0)
                RestoreMainScrollOffset(ry, navGen);
            PlayPageContentEntrance(transition);
        }
    }

    // ==================== NATIVE WINDOWS 11 SETTINGS PAGE ====================
    private void OpenSettingsPage(PageTransitionKind transition = PageTransitionKind.DrillIn, bool fromBackStack = false, double? restoreScrollY = null)
    {
        SaveCurrentPageScrollOffset();
        PreserveCurrentPageIfEligible();
        double? preserveSettingsScrollY = restoreScrollY
            ?? (_activePage == "settings" && transition == PageTransitionKind.None
                ? MainContentScroll.VerticalOffset
                : null);
        if (!fromBackStack)
            _navHistory.NavigateForward(NavHistoryEntry.Settings(), MainContentScroll.VerticalOffset);
        long navGen = ++_pageNavigationGen;

        _activePage = "settings";
        SelectMainNavBarSilently(null);
        HideAllSubBars();
        SyncBackButtonVisibility();
        SetPageHeaderTitle(L10n.Get("settings"), transition);
        ClearMainContent();
        SetLoadingState(false);
        ResetMainScroll();

        bool compactSettings = _isCompactMode || _windowWidth < 760;

        // 1. Language Card (all 20 top Microsoft Store / YouTube Music languages)
        var langCombo = new ComboBox
        {
            MinWidth = 180,
            MaxWidth = 280,
            HorizontalAlignment = compactSettings ? HorizontalAlignment.Stretch : HorizontalAlignment.Right
        };
        if (!compactSettings) langCombo.Width = 220;
        var currentLang = L10n.NormalizeLanguage(_settings.Language);
        int selectedLangIdx = 0;
        for (int i = 0; i < L10n.SupportedLanguages.Count; i++)
        {
            var opt = L10n.SupportedLanguages[i];
            langCombo.Items.Add(new ComboBoxItem { Content = opt.NativeName, Tag = opt.Code });
            if (opt.Code == currentLang) selectedLangIdx = i;
        }
        langCombo.SelectedIndex = selectedLangIdx;
        langCombo.SelectionChanged += (_, _) =>
        {
            if (langCombo.SelectedItem is ComboBoxItem item && item.Tag is string lang && lang != _settings.Language)
            {
                SaveSettingsBackground(_settings with { Language = lang });
                L10n.Lang = lang;
                _homeCache = null;
                _exploreCache = null;
                _libraryCache = null;
                InvalidateAllPageCaches();
                ApplyLocalization();
                DispatcherQueue.TryEnqueue(() => OpenSettingsPage(PageTransitionKind.None));
            }
        };
        MainContentStack.Children.Add(BuildSettingsCard(
            "\uE774",
            L10n.Get("settings_language"),
            L10n.Get("settings_language_desc"),
            langCombo,
            compactSettings));

        // 2. Audio Quality Card
        var qualityCombo = new ComboBox
        {
            MinWidth = 180,
            MaxWidth = 320,
            HorizontalAlignment = compactSettings ? HorizontalAlignment.Stretch : HorizontalAlignment.Right
        };
        if (!compactSettings) qualityCombo.Width = 260;
        qualityCombo.Items.Add(new ComboBoxItem { Content = L10n.Get("q_max"), Tag = "max" });
        qualityCombo.Items.Add(new ComboBoxItem { Content = L10n.Get("q_high"), Tag = "high" });
        qualityCombo.Items.Add(new ComboBoxItem { Content = L10n.Get("q_normal"), Tag = "normal" });
        qualityCombo.Items.Add(new ComboBoxItem { Content = L10n.Get("q_low"), Tag = "low" });
        qualityCombo.SelectedIndex = _settings.AudioQuality switch
        {
            "high" => 1,
            "normal" => 2,
            "low" => 3,
            _ => 0
        };
        qualityCombo.SelectionChanged += (_, _) =>
        {
            if (qualityCombo.SelectedItem is ComboBoxItem item && item.Tag is string q && q != _settings.AudioQuality)
            {
                SaveSettingsBackground(_settings with { AudioQuality = q });
            }
        };
        MainContentStack.Children.Add(BuildSettingsCard(
            "\uE7F6",
            L10n.Get("settings_quality"),
            L10n.Get("settings_quality_desc"),
            qualityCombo,
            compactSettings));

        // 3. Close to Windows System Tray Card
        var trayToggle = new ToggleSwitch
        {
            IsOn = _settings.CloseToTray,
            OnContent = L10n.Get("toggle_on"),
            OffContent = L10n.Get("toggle_off"),
            MinWidth = 0,
            HorizontalAlignment = compactSettings ? HorizontalAlignment.Left : HorizontalAlignment.Right
        };
        trayToggle.Toggled += (_, _) =>
        {
            if (trayToggle.IsOn != _settings.CloseToTray)
            {
                SaveSettingsBackground(_settings with { CloseToTray = trayToggle.IsOn });
            }
        };
        MainContentStack.Children.Add(BuildSettingsCard(
            "\uE91C",
            L10n.Get("settings_close_to_tray"),
            L10n.Get("settings_close_to_tray_desc"),
            trayToggle,
            compactSettings));

        // 3b. Start with Windows Card (native MSIX StartupTask + unpackaged HKCU Run fallback)
        var startupToggle = new ToggleSwitch
        {
            IsOn = false,
            IsEnabled = false,
            OnContent = L10n.Get("toggle_on"),
            OffContent = L10n.Get("toggle_off"),
            MinWidth = 0,
            HorizontalAlignment = compactSettings ? HorizontalAlignment.Left : HorizontalAlignment.Right
        };
        bool startupSyncing = true;
        var startupCard = BuildSettingsCard(
            "\uE7E8",
            L10n.Get("settings_startup"),
            L10n.Get("settings_startup_desc"),
            startupToggle,
            compactSettings);
        MainContentStack.Children.Add(startupCard);

        _ = Task.Run(async () =>
        {
            var st = await StartupManager.GetStatusAsync();
            DispatcherQueue.TryEnqueue(() =>
            {
                startupSyncing = true;
                startupToggle.IsOn = st.IsEnabled;
                startupToggle.IsEnabled = !st.IsBlockedByPolicyOrUser;
                if (st.IsBlockedByPolicyOrUser)
                    ToolTipService.SetToolTip(startupToggle, L10n.Get("settings_startup_blocked"));
                startupSyncing = false;
            });
        });

        startupToggle.Toggled += async (_, _) =>
        {
            if (startupSyncing) return;
            bool wantOn = startupToggle.IsOn;
            startupToggle.IsEnabled = false;
            try
            {
                var res = await StartupManager.SetEnabledAsync(wantOn);
                startupSyncing = true;
                startupToggle.IsOn = res.IsEnabled;
                startupToggle.IsEnabled = !res.IsBlockedByPolicyOrUser;
                if (res.IsBlockedByPolicyOrUser)
                    ShowErrorToast(L10n.Get("settings_startup_blocked"));
            }
            catch (Exception ex)
            {
                AudioQualityHelper.LogDiagnostic($"Startup toggle error: {ex.Message}");
                startupToggle.IsEnabled = true;
            }
            finally
            {
                startupSyncing = false;
            }
        };

        // 3c. Player Layout Card (100% Free — Left / Right Reversed / Bottom Bar Spotify-style)
        var layoutCombo = new ComboBox
        {
            MinWidth = 180,
            MaxWidth = 320,
            HorizontalAlignment = compactSettings ? HorizontalAlignment.Stretch : HorizontalAlignment.Right
        };
        if (!compactSettings) layoutCombo.Width = 260;
        layoutCombo.Items.Add(new ComboBoxItem { Content = L10n.Get("layout_left"), Tag = LayoutPreferencesHelper.LayoutLeft });
        layoutCombo.Items.Add(new ComboBoxItem { Content = L10n.Get("layout_right"), Tag = LayoutPreferencesHelper.LayoutRight });
        layoutCombo.Items.Add(new ComboBoxItem { Content = L10n.Get("layout_bottom"), Tag = LayoutPreferencesHelper.LayoutBottom });
        layoutCombo.SelectedIndex = ActivePlayerLayout switch
        {
            LayoutPreferencesHelper.LayoutRight => 1,
            LayoutPreferencesHelper.LayoutBottom => 2,
            _ => 0
        };
        layoutCombo.SelectionChanged += (_, _) =>
        {
            if (layoutCombo.SelectedItem is ComboBoxItem item && item.Tag is string mode && mode != ActivePlayerLayout)
            {
                SaveSettingsBackground(_settings with { PlayerLayout = mode });
                ApplyResponsiveLayout(_windowWidth > 100 ? _windowWidth : 1280.0);
            }
        };
        MainContentStack.Children.Add(BuildSettingsCard(
            "\uE8A9",
            L10n.Get("settings_layout"),
            L10n.Get("settings_layout_desc"),
            layoutCombo,
            compactSettings));

        // 3d. Top Bar Account & Settings Position Card (100% Free — Top Right / Top Left)
        var accountPosCombo = new ComboBox
        {
            MinWidth = 180,
            MaxWidth = 320,
            HorizontalAlignment = compactSettings ? HorizontalAlignment.Stretch : HorizontalAlignment.Right
        };
        if (!compactSettings) accountPosCombo.Width = 260;
        accountPosCombo.Items.Add(new ComboBoxItem { Content = L10n.Get("account_pos_right"), Tag = LayoutPreferencesHelper.AccountRight });
        accountPosCombo.Items.Add(new ComboBoxItem { Content = L10n.Get("account_pos_left"), Tag = LayoutPreferencesHelper.AccountLeft });
        accountPosCombo.SelectedIndex = ActiveAccountPosition == LayoutPreferencesHelper.AccountLeft ? 1 : 0;
        accountPosCombo.SelectionChanged += (_, _) =>
        {
            if (accountPosCombo.SelectedItem is ComboBoxItem item && item.Tag is string pos && pos != ActiveAccountPosition)
            {
                SaveSettingsBackground(_settings with { AccountPosition = pos });
                ApplyResponsiveLayout(_windowWidth > 100 ? _windowWidth : 1280.0);
            }
        };
        MainContentStack.Children.Add(BuildSettingsCard(
            "\uE77B",
            L10n.Get("settings_account_pos"),
            L10n.Get("settings_account_pos_desc"),
            accountPosCombo,
            compactSettings));

        // 2nd Section: Personalization (Sonor Supporter $2.99 lifetime visual themes & polish)
        AppendPersonalizationSettingsSection(compactSettings);

        // 3c. Discord Rich Presence Card (optional toggle + Application ID + Developer Portal link)
        var discordToggle = new ToggleSwitch
        {
            IsOn = _settings.DiscordRpc,
            OnContent = L10n.Get("toggle_on"),
            OffContent = L10n.Get("toggle_off"),
            MinWidth = 0,
            HorizontalAlignment = compactSettings ? HorizontalAlignment.Left : HorizontalAlignment.Right
        };
        var discordAppIdBox = new TextBox
        {
            Text = _settings.DiscordClientId ?? string.Empty,
            PlaceholderText = L10n.Get("settings_discord_app_id"),
            Width = compactSettings ? double.NaN : 220,
            HorizontalAlignment = compactSettings ? HorizontalAlignment.Stretch : HorizontalAlignment.Right
        };
        var discordPortalBtn = new HyperlinkButton
        {
            Content = L10n.Get("settings_discord_portal"),
            Padding = new Thickness(0, 2, 0, 2),
            HorizontalAlignment = compactSettings ? HorizontalAlignment.Left : HorizontalAlignment.Right
        };
        discordPortalBtn.Click += (_, _) => OpenExternalUrl("https://discord.com/developers/applications");

        var discordConfigPanel = new StackPanel
        {
            Spacing = 6,
            Margin = new Thickness(0, 4, 0, 0),
            Visibility = _settings.DiscordRpc ? Visibility.Visible : Visibility.Collapsed
        };
        discordConfigPanel.Children.Add(discordAppIdBox);
        discordConfigPanel.Children.Add(discordPortalBtn);

        var discordRightStack = new StackPanel
        {
            Spacing = 4,
            HorizontalAlignment = compactSettings ? HorizontalAlignment.Stretch : HorizontalAlignment.Right
        };
        discordRightStack.Children.Add(discordToggle);
        discordRightStack.Children.Add(discordConfigPanel);

        void ApplyDiscordSettings(bool enabled, string appId)
        {
            var trimmed = (appId ?? string.Empty).Trim();
            SaveSettingsBackground(_settings with
            {
                DiscordRpc = enabled,
                DiscordClientId = trimmed
            });
            _discordRpc.Configure(enabled, trimmed);
            if (enabled) SyncDiscordPresence(force: true);
        }

        discordToggle.Toggled += (_, _) =>
        {
            discordConfigPanel.Visibility = discordToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
            ApplyDiscordSettings(discordToggle.IsOn, discordAppIdBox.Text);
        };
        discordAppIdBox.LostFocus += (_, _) =>
        {
            if (discordAppIdBox.Text.Trim() != (_settings.DiscordClientId ?? string.Empty))
                ApplyDiscordSettings(discordToggle.IsOn, discordAppIdBox.Text);
        };
        discordAppIdBox.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter)
                ApplyDiscordSettings(discordToggle.IsOn, discordAppIdBox.Text);
        };

        MainContentStack.Children.Add(BuildSettingsCard(
            "\uE8BD",
            L10n.Get("settings_discord"),
            $"{L10n.Get("settings_discord_desc")}\n{L10n.Get("settings_discord_hint")}",
            discordRightStack,
            stacked: compactSettings));

        // 3d. Keyboard Shortcuts Quick Reference Card
        MainContentStack.Children.Add(BuildSettingsCard(
            "\uE765",
            L10n.Get("settings_shortcuts"),
            L10n.Get("settings_shortcuts_desc"),
            new FontIcon
            {
                Glyph = "\uE765",
                FontSize = 18,
                Opacity = 0.45,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            },
            compactSettings));

        // 4. Account Card
        FrameworkElement accountControl;
        string accountDesc;
        if (_account.SignedIn)
        {
            accountDesc = string.IsNullOrEmpty(_account.AccountHandle)
                ? _account.AccountName
                : $"{_account.AccountName} ({_account.AccountHandle})";
            var signOutBtn = new Button { Content = L10n.Get("sign_out") };
            signOutBtn.Click += async (_, _) => await SignOutCurrentAccountAsync(rebuildSettings: true);
            accountControl = signOutBtn;
        }
        else
        {
            accountDesc = L10n.Get("settings_account_guest");
            var signInBtn = new Button
            {
                Content = L10n.Get("sign_in"),
                Style = (Style)Application.Current.Resources["AccentButtonStyle"]
            };
            signInBtn.Click += (_, _) => OpenAutomaticSignIn();
            accountControl = signInBtn;
        }
        MainContentStack.Children.Add(BuildSettingsCard(
            "\uE77B",
            L10n.Get("settings_account"),
            accountDesc,
            accountControl,
            compactSettings));

        // ==================== ABOUT, LEGAL & OPEN SOURCE (MICROSOFT STORE READY) ====================
        MainContentStack.Children.Add(new TextBlock
        {
            Text = L10n.Get("about_section"),
            Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"],
            Margin = new Thickness(0, 12, 0, 0)
        });

        // 5. About Sonor + GitHub & Support Card
        var appVersion = typeof(MainWindow).Assembly.GetName().Version;
        var versionText = appVersion is not null ? $"v{appVersion.Major}.{appVersion.Minor}.{appVersion.Build}" : "v0.2.0";

        var githubActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = compactSettings ? HorizontalAlignment.Left : HorizontalAlignment.Right
        };
        var githubBtn = new Button
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    new FontIcon { Glyph = "\uE8A7", FontSize = 13 },
                    new TextBlock { Text = L10n.Get("open_github"), VerticalAlignment = VerticalAlignment.Center }
                }
            }
        };
        githubBtn.Click += (_, _) => OpenExternalUrl("https://github.com/mauneven/sonor");

        var supportBtn = new Button
        {
            Content = L10n.Get("report_issue")
        };
        supportBtn.Click += (_, _) => OpenExternalUrl("https://github.com/mauneven/sonor/issues");

        githubActions.Children.Add(githubBtn);
        githubActions.Children.Add(supportBtn);

        var aboutCard = BuildSettingsCard(
            "\uE946",
            $"Sonor {versionText}",
            $"{L10n.Get("about_tagline")}\n{L10n.Get("about_disclaimer")}",
            githubActions,
            stacked: compactSettings || _windowWidth < 980);
        if (_supporterStore.IsSupporter && aboutCard.Child is Grid ag && ag.Children.Count >= 2 && ag.Children[1] is StackPanel at && at.Children.Count > 0 && at.Children[0] is TextBlock atb)
        {
            at.Children.RemoveAt(0);
            var aboutTitleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            aboutTitleRow.Children.Add(atb);
            aboutTitleRow.Children.Add(BuildSupporterUnlockedBadge());
            at.Children.Insert(0, aboutTitleRow);
        }
        MainContentStack.Children.Add(aboutCard);

        // 6. Terms of Service Card
        var termsBtn = new Button { Content = L10n.Get("view_on_github") };
        termsBtn.Click += (_, _) => _ = ShowLegalDialogAsync(
            L10n.Get("terms_of_service"),
            $"{L10n.Get("about_tagline")}\n\n{L10n.Get("about_disclaimer")}\n\n{L10n.Get("terms_desc")}",
            "https://github.com/mauneven/sonor/blob/main/TERMS.md");
        MainContentStack.Children.Add(BuildSettingsCard(
            "\uE8A5",
            L10n.Get("terms_of_service"),
            L10n.Get("terms_desc"),
            termsBtn,
            compactSettings));

        // 7. Privacy Policy Card
        var privacyBtn = new Button { Content = L10n.Get("view_on_github") };
        privacyBtn.Click += (_, _) => _ = ShowLegalDialogAsync(
            L10n.Get("privacy_policy"),
            $"{L10n.Get("privacy_desc")}\n\n{L10n.Get("about_disclaimer")}",
            "https://github.com/mauneven/sonor/blob/main/PRIVACY.md");
        MainContentStack.Children.Add(BuildSettingsCard(
            "\uE72E",
            L10n.Get("privacy_policy"),
            L10n.Get("privacy_desc"),
            privacyBtn,
            compactSettings));

        // 8. Open-Source Licenses & Third-Party Notices Card
        var noticesBtn = new Button { Content = L10n.Get("view_on_github") };
        noticesBtn.Click += (_, _) => _ = ShowLegalDialogAsync(
            L10n.Get("open_source_notices"),
            $"{L10n.Get("open_source_desc")}\n\n• Microsoft Windows App SDK / WinUI 3 (MIT)\n• Microsoft WebView2 Runtime\n• Rust Core: Symphonia (MPL-2.0), CPAL (Apache-2.0), Tokio, Reqwest, Serde (MIT/Apache-2.0)\n• LRCLIB (Synced Lyrics)",
            "https://github.com/mauneven/sonor/blob/main/THIRD_PARTY_NOTICES.md");
        MainContentStack.Children.Add(BuildSettingsCard(
            "\uE943",
            L10n.Get("open_source_notices"),
            L10n.Get("open_source_desc"),
            noticesBtn,
            compactSettings));

        if (preserveSettingsScrollY is double sy && sy > 1.0)
            RestoreMainScrollOffset(sy, navGen);
        PlayPageContentEntrance(transition);
    }

    private static void OpenExternalUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"OpenExternalUrl error ({url}): {ex.Message}");
        }
    }

    private async Task ShowLegalDialogAsync(string title, string body, string githubUrl)
    {
        if (_dialogOpen || Content?.XamlRoot is null) return;
        _dialogOpen = true;
        try
        {
            var stack = new StackPanel { Spacing = 10, MaxWidth = 420 };
            stack.Children.Add(new TextBlock
            {
                Text = body,
                TextWrapping = TextWrapping.Wrap,
                Style = (Style)Application.Current.Resources["BodyTextBlockStyle"]
            });
            stack.Children.Add(new TextBlock
            {
                Text = githubUrl,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary)
            });

            var dialog = new ContentDialog
            {
                Title = title,
                Content = new ScrollViewer
                {
                    Content = stack,
                    MaxHeight = 320,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                },
                PrimaryButtonText = L10n.Get("view_on_github"),
                CloseButtonText = L10n.Get("close"),
                DefaultButton = ContentDialogButton.Close,
                RequestedTheme = EffectiveElementTheme,
                XamlRoot = Content.XamlRoot
            };

            var res = await dialog.ShowAsync();
            if (res == ContentDialogResult.Primary)
                OpenExternalUrl(githubUrl);
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"ShowLegalDialog error: {ex.Message}");
        }
        finally { _dialogOpen = false; }
    }

    private Border BuildSettingsCard(string glyph, string title, string description, FrameworkElement control, bool stacked = false)
    {
        var icon = new FontIcon { Glyph = glyph, FontSize = 20, VerticalAlignment = VerticalAlignment.Center };
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        texts.Children.Add(new TextBlock
        {
            Text = title,
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"]
        });
        texts.Children.Add(new TextBlock
        {
            Text = description,
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary),
            TextWrapping = TextWrapping.Wrap
        });

        UIElement body;
        if (stacked)
        {
            var headerGrid = new Grid { ColumnSpacing = 12 };
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(icon, 0);
            Grid.SetColumn(texts, 1);
            headerGrid.Children.Add(icon);
            headerGrid.Children.Add(texts);

            control.HorizontalAlignment = HorizontalAlignment.Left;
            var outer = new StackPanel { Spacing = 10 };
            outer.Children.Add(headerGrid);
            outer.Children.Add(control);
            body = outer;
        }
        else
        {
            var grid = new Grid { ColumnSpacing = 16 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            control.VerticalAlignment = VerticalAlignment.Center;

            Grid.SetColumn(icon, 0);
            Grid.SetColumn(texts, 1);
            Grid.SetColumn(control, 2);
            grid.Children.Add(icon);
            grid.Children.Add(texts);
            grid.Children.Add(control);
            body = grid;
        }

        return new Border
        {
            Background = GetThemeBrush(ThemeBrushKind.CardBgDefault),
            BorderBrush = GetThemeBrush(ThemeBrushKind.CardStroke),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16, 14, 16, 14),
            Child = body
        };
    }

    // ==================== GPU-ANIMATED CAROUSELS (ZERO NESTED SCROLLVIEWERS, ZERO STUCK SCROLL!) ====================
    private static Windows.UI.Color HarmonizeMoodAccent(Windows.UI.Color raw, bool isLightTheme)
    {
        // Convert RGB -> HSL and tame harsh/neon YouTube hex values into classy Fluent hues
        double r = raw.R / 255.0, g = raw.G / 255.0, b = raw.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double h = 0, s, l = (max + min) * 0.5;
        double d = max - min;
        if (d < 1e-5)
        {
            return isLightTheme ? ColorHelper.FromArgb(255, 110, 120, 145) : ColorHelper.FromArgb(255, 155, 168, 196);
        }
        s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);
        if (Math.Abs(max - r) < 1e-6) h = ((g - b) / d + (g < b ? 6 : 0)) / 6.0;
        else if (Math.Abs(max - g) < 1e-6) h = ((b - r) / d + 2) / 6.0;
        else h = ((r - g) / d + 4) / 6.0;

        // Soften saturation and normalize luminance for cohesive Fluent glass gradients
        s = Math.Clamp(s, 0.34, 0.68);
        l = isLightTheme ? Math.Clamp(l, 0.38, 0.52) : Math.Clamp(l, 0.52, 0.68);

        static double HueToRgb(double p, double q, double t)
        {
            if (t < 0) t += 1;
            if (t > 1) t -= 1;
            if (t < 1.0 / 6.0) return p + (q - p) * 6.0 * t;
            if (t < 0.5) return q;
            if (t < 2.0 / 3.0) return p + (q - p) * (2.0 / 3.0 - t) * 6.0;
            return p;
        }
        double q = l < 0.5 ? l * (1 + s) : l + s - l * s;
        double p = 2 * l - q;
        byte nr = (byte)Math.Clamp((int)Math.Round(HueToRgb(p, q, h + 1.0 / 3.0) * 255), 0, 255);
        byte ng = (byte)Math.Clamp((int)Math.Round(HueToRgb(p, q, h) * 255), 0, 255);
        byte nb = (byte)Math.Clamp((int)Math.Round(HueToRgb(p, q, h - 1.0 / 3.0) * 255), 0, 255);
        return ColorHelper.FromArgb(255, nr, ng, nb);
    }

    private void RenderExplore(ExploreDataDto data)
    {
        if (data.Moods.Count > 0)
        {
            MainContentStack.Children.Add(new TextBlock
            {
                Text = L10n.Get("moods_genres"),
                Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"],
                Margin = new Thickness(0, 0, 0, 2)
            });

            // Clean translucent Windows 11 pills matching MainNavBarPill (with crisp hairline border in Light Mode!)
            bool isLightTheme = !IsDarkTheme;
            bool isOled = IsOledTheme;
            var restBg = new SolidColorBrush(isOled
                ? ColorHelper.FromArgb(20, 255, 255, 255)
                : isLightTheme
                    ? ColorHelper.FromArgb(220, 255, 255, 255)
                    : ColorHelper.FromArgb(18, 255, 255, 255));
            var hoverBg = new SolidColorBrush(isOled
                ? ColorHelper.FromArgb(34, 255, 255, 255)
                : isLightTheme
                    ? ColorHelper.FromArgb(246, 255, 255, 255)
                    : ColorHelper.FromArgb(30, 255, 255, 255));
            var pressedBg = new SolidColorBrush(isOled
                ? ColorHelper.FromArgb(14, 255, 255, 255)
                : isLightTheme
                    ? ColorHelper.FromArgb(188, 240, 242, 248)
                    : ColorHelper.FromArgb(14, 255, 255, 255));
            var pillBorder = isLightTheme
                ? new SolidColorBrush(ColorHelper.FromArgb(20, 0, 0, 0))
                : new SolidColorBrush(Colors.Transparent);
            var pillPrimaryFg = GetThemeBrush(ThemeBrushKind.TextPrimary);
            var pillSecondaryFg = GetThemeBrush(ThemeBrushKind.TextSecondary);

            var moodButtons = new List<UIElement>(data.Moods.Count);
            foreach (var mood in data.Moods)
            {
                var captured = mood;
                var tone = HarmonizeMoodAccent(ParseHexColor(mood.ColorHex), isLightTheme);

                // Subtle hover-only radial aura emanating gently from the category dot (0% at rest -> crisp & clean!)
                var hoverAura = new Border
                {
                    CornerRadius = new CornerRadius(10),
                    IsHitTestVisible = false,
                    Opacity = 0.0,
                    Background = new RadialGradientBrush
                    {
                        Center = new Windows.Foundation.Point(0.10, 0.50),
                        GradientOrigin = new Windows.Foundation.Point(0.08, 0.50),
                        RadiusX = 0.72,
                        RadiusY = 1.50,
                        GradientStops =
                        {
                            new GradientStop
                            {
                                Color = ColorHelper.FromArgb(isLightTheme ? (byte)36 : (byte)42, tone.R, tone.G, tone.B),
                                Offset = 0.0
                            },
                            new GradientStop
                            {
                                Color = ColorHelper.FromArgb(0, tone.R, tone.G, tone.B),
                                Offset = 1.0
                            }
                        }
                    }
                };

                var categoryDot = new Border
                {
                    Width = 8,
                    Height = 8,
                    CornerRadius = new CornerRadius(4),
                    Background = new SolidColorBrush(tone),
                    VerticalAlignment = VerticalAlignment.Center
                };

                var label = new TextBlock
                {
                    Text = mood.Title,
                    FontSize = 13.5,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = pillPrimaryFg,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxLines = 1
                };

                var chevron = new FontIcon
                {
                    Glyph = "\uE76C",
                    FontSize = 11,
                    Opacity = 0.0,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = pillSecondaryFg
                };

                var contentGrid = new Grid
                {
                    Padding = new Thickness(14, 0, 14, 0),
                    ColumnSpacing = 11
                };
                contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Grid.SetColumn(categoryDot, 0);
                Grid.SetColumn(label, 1);
                Grid.SetColumn(chevron, 2);
                contentGrid.Children.Add(categoryDot);
                contentGrid.Children.Add(label);
                contentGrid.Children.Add(chevron);

                var cardLayers = new Grid { CornerRadius = new CornerRadius(10) };
                cardLayers.Children.Add(hoverAura);
                cardLayers.Children.Add(contentGrid);

                var btn = new Button
                {
                    Content = cardLayers,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch,
                    MinHeight = 46,
                    Height = 46,
                    Padding = new Thickness(0),
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    VerticalContentAlignment = VerticalAlignment.Stretch,
                    CornerRadius = new CornerRadius(10),
                    Background = restBg,
                    BorderBrush = isLightTheme ? pillBorder : null,
                    BorderThickness = new Thickness(isLightTheme ? 1 : 0)
                };
                btn.Resources["ButtonBackgroundPointerOver"] = hoverBg;
                btn.Resources["ButtonBorderBrushPointerOver"] = pillBorder;
                btn.Resources["ButtonBackgroundPressed"] = pressedBg;
                btn.Resources["ButtonBorderBrushPressed"] = pillBorder;

                btn.PointerEntered += (_, _) =>
                {
                    hoverAura.Opacity = 1.0;
                    chevron.Opacity = 0.72;
                };
                btn.PointerExited += (_, _) =>
                {
                    hoverAura.Opacity = 0.0;
                    chevron.Opacity = 0.0;
                };
                btn.PointerPressed += (_, _) => hoverAura.Opacity = 0.65;
                btn.PointerReleased += (_, _) => hoverAura.Opacity = 1.0;

                SetHandCursor(btn);
                btn.Click += (_, _) => _ = OpenMoodAsync(captured);
                moodButtons.Add(btn);
            }

            var moodsRepeater = new ItemsRepeater
            {
                ItemsSource = moodButtons,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Layout = new UniformGridLayout
                {
                    MinItemWidth = 176,
                    MinItemHeight = 46,
                    MinRowSpacing = 8,
                    MinColumnSpacing = 8,
                    ItemsStretch = UniformGridLayoutItemsStretch.Fill,
                    ItemsJustification = UniformGridLayoutItemsJustification.Start
                }
            };
            MainContentStack.Children.Add(moodsRepeater);
        }

        RenderShelves(data.Shelves);
    }

    private void RenderShelves(List<ShelfDto> shelves)
    {
        const double cardW = 156.0;
        const double gap = 12.0;
        int shelfIdx = 0;
        double approxViewportW = MainContentScroll.ViewportWidth > 200 ? MainContentScroll.ViewportWidth : Math.Max(760, _windowWidth - 440);

        foreach (var shelf in shelves)
        {
            if (shelf.Items.Count == 0) continue;
            int thisShelfIdx = shelfIdx++;
            string carouselKey = $"{_activePage}:{thisShelfIdx}:{shelf.Title}";
            double savedOffset = _shelfCarouselOffsets.TryGetValue(carouselKey, out double sx) ? sx : 0;

            var section = new StackPanel { Spacing = 10 };
            var itemsList = shelf.Items.Take(20).ToList();
            double totalContentWidth = itemsList.Count * (cardW + gap) - gap;

            var carouselHost = new Grid();
            bool isInitiallyVisible = thisShelfIdx < 3;

            void BuildCarouselContent()
            {
                carouselHost.Children.Clear();
                carouselHost.MinHeight = 0;

                var translate = new TranslateTransform { X = -savedOffset };
                var rowPanel = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = gap,
                    Padding = new Thickness(0, 2, 0, 4),
                    RenderTransform = translate
                };
                var cardButtons = new List<Button>(itemsList.Count);
                var cardImages = new List<(Image Img, Uri Uri)?>(itemsList.Count);
                foreach (var item in itemsList)
                {
                    var (card, lazyImg) = BuildMediaCardLazy(item, cardWidth: cardW);
                    cardButtons.Add(card);
                    cardImages.Add(lazyImg);
                    rowPanel.Children.Add(card);
                }

                // Clipped carousel with LEFT arrow on the left edge & RIGHT arrow on the right edge!
                var clipViewport = new Grid { Clip = new RectangleGeometry() };
                clipViewport.Children.Add(rowPanel);

                var leftBtn = BuildCarouselNavButton("\uE76B", HorizontalAlignment.Left, new Thickness(4, 0, 0, 0));
                var rightBtn = BuildCarouselNavButton("\uE76C", HorizontalAlignment.Right, new Thickness(0, 0, 4, 0));

                double currentOffset = savedOffset;

                void HydrateVisibleCards(double vw)
                {
                    double effectiveVw = vw > 100 ? vw : approxViewportW;
                    double minX = -200;
                    double maxX = effectiveVw + 340; // visible cards + 2 cards smooth lookahead
                    for (int i = 0; i < cardImages.Count; i++)
                    {
                        if (cardImages[i] is not { } pair) continue;
                        double left = i * (cardW + gap) - currentOffset;
                        double right = left + cardW;
                        if (right >= minX && left <= maxX)
                        {
                            if (pair.Img.Source is null)
                                pair.Img.Source = MemoryHelper.CreateBoundedBitmap(pair.Uri, 144);
                            cardImages[i] = null; // hydrated once; release reference
                        }
                    }
                }

                void SyncCardHitTesting(double vw)
                {
                    for (int i = 0; i < cardButtons.Count; i++)
                    {
                        double left = i * (cardW + gap) - currentOffset;
                        double right = left + cardW;
                        // Disable hit-testing on cards shifted outside the visible viewport so they NEVER overlap the left sidebar!
                        cardButtons[i].IsHitTestVisible = right > 4 && left < vw - 4;
                    }
                    HydrateVisibleCards(vw);
                }

                void UpdateCarouselNav()
                {
                    double vw = clipViewport.ActualWidth;
                    if (vw <= 0) return;
                    clipViewport.Clip = new RectangleGeometry
                    {
                        Rect = new Windows.Foundation.Rect(0, 0, vw, Math.Max(260, clipViewport.ActualHeight + 10))
                    };
                    double maxOffset = Math.Max(0, totalContentWidth - vw);
                    if (currentOffset > maxOffset)
                    {
                        currentOffset = maxOffset;
                        translate.X = -currentOffset;
                        BoundedCacheHelper.SetCapped(_shelfCarouselOffsets, carouselKey, currentOffset, 64);
                    }
                    SyncCardHitTesting(vw);
                    leftBtn.Visibility = (maxOffset > 8 && currentOffset > 1) ? Visibility.Visible : Visibility.Collapsed;
                    rightBtn.Visibility = (maxOffset > 8 && currentOffset < maxOffset - 1) ? Visibility.Visible : Visibility.Collapsed;
                }

                void AnimateCarouselTo(double targetOffset)
                {
                    double vw = clipViewport.ActualWidth;
                    double maxOffset = Math.Max(0, totalContentWidth - vw);
                    currentOffset = Math.Clamp(targetOffset, 0, maxOffset);
                    BoundedCacheHelper.SetCapped(_shelfCarouselOffsets, carouselKey, currentOffset, 64);

                    var anim = new DoubleAnimation
                    {
                        To = -currentOffset,
                        Duration = new Duration(TimeSpan.FromMilliseconds(320)),
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                    };
                    var sb = new Storyboard();
                    Storyboard.SetTarget(anim, translate);
                    Storyboard.SetTargetProperty(anim, "X");
                    sb.Children.Add(anim);
                    sb.Begin();

                    SyncCardHitTesting(vw);
                    leftBtn.Visibility = (maxOffset > 8 && currentOffset > 1) ? Visibility.Visible : Visibility.Collapsed;
                    rightBtn.Visibility = (maxOffset > 8 && currentOffset < maxOffset - 1) ? Visibility.Visible : Visibility.Collapsed;
                }

                HydrateVisibleCards(approxViewportW);
                clipViewport.SizeChanged += (_, _) => UpdateCarouselNav();
                leftBtn.Click += (_, _) => AnimateCarouselTo(currentOffset - Math.Max(340, clipViewport.ActualWidth * 0.78));
                rightBtn.Click += (_, _) => AnimateCarouselTo(currentOffset + Math.Max(340, clipViewport.ActualWidth * 0.78));

                carouselHost.Children.Add(clipViewport);
                carouselHost.Children.Add(leftBtn);
                carouselHost.Children.Add(rightBtn);
            }

            if (isInitiallyVisible)
            {
                BuildCarouselContent();
            }
            else
            {
                // Defer building off-screen shelf cards (saves ~140-180 Button/Border/Image visual trees on startup!)
                carouselHost.MinHeight = 212;
                _deferredShelfHydrators.Add((thisShelfIdx, BuildCarouselContent));
            }

            section.Children.Add(new TextBlock
            {
                Text = shelf.Title,
                Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"]
            });
            section.Children.Add(carouselHost);
            MainContentStack.Children.Add(section);
        }
    }

    private Button BuildMediaCard(MediaItemDto item, double cardWidth)
    {
        var (btn, lazyImg) = BuildMediaCardLazy(item, cardWidth);
        if (lazyImg is { } pair)
            pair.Img.Source = MemoryHelper.CreateBoundedBitmap(pair.Uri, 144);
        return btn;
    }

    private (Button Button, (Image Img, Uri Uri)? LazyImage) BuildMediaCardLazy(MediaItemDto item, double cardWidth)
    {
        var imgUrl = BoundedCacheHelper.GetCardThumbnailUrl(item.ThumbnailUrl, item.HighResThumbnailUrl);

        var imgSize = cardWidth - 18;
        var coverBorder = new Border
        {
            Width = imgSize,
            Height = imgSize,
            CornerRadius = new CornerRadius(6),
            Background = GetThemeBrush(ThemeBrushKind.CardBgSecondary)
        };
        (Image Img, Uri Uri)? lazyImg = null;
        if (Uri.TryCreate(imgUrl, UriKind.Absolute, out var uri))
        {
            var img = new Image { Stretch = Stretch.UniformToFill };
            coverBorder.Child = img;
            lazyImg = (img, uri);
        }

        var content = new StackPanel { Width = imgSize, Spacing = 6 };
        content.Children.Add(coverBorder);
        content.Children.Add(new TextBlock
        {
            Text = item.Title,
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        var sub = !string.IsNullOrWhiteSpace(item.Subtitle)
            ? item.Subtitle
            : (item.Kind == "album" ? L10n.Get("album_label") : L10n.Get("playlist_label"));
        content.Children.Add(new TextBlock
        {
            Text = sub,
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary),
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        var btn = new Button
        {
            Content = content,
            Padding = new Thickness(9),
            CornerRadius = new CornerRadius(8),
            IsTabStop = false,
            Background = GetThemeBrush(ThemeBrushKind.CardBgDefault),
            BorderBrush = GetThemeBrush(ThemeBrushKind.CardStroke),
            BorderThickness = new Thickness(1)
        };
        if (item.Kind == "track" && !string.IsNullOrEmpty(item.VideoId))
        {
            btn.RightTapped += (s, args) =>
            {
                var flyout = BuildTrackContextFlyout(item.ToTrack(), null);
                ShowManagedContextMenu(flyout, btn, args.GetPosition(btn));
                args.Handled = true;
            };
        }
        btn.Click += (_, _) =>
        {
            if (item.Kind == "track" && !string.IsNullOrEmpty(item.VideoId))
                _ = PlayTrackAsync(item.ToTrack(), resetQueue: true);
            else if (!string.IsNullOrEmpty(item.BrowseId)
                && (string.Equals(item.Kind, "artist", StringComparison.OrdinalIgnoreCase)
                    || item.BrowseId.StartsWith("UC", StringComparison.Ordinal)))
                _ = OpenArtistAsync(item.BrowseId, item.Title);
            else if (!string.IsNullOrEmpty(item.BrowseId))
                _ = OpenCollectionAsync(item.BrowseId, item.Title);
        };
        return (btn, lazyImg);
    }

    private Button BuildCarouselNavButton(string glyph, HorizontalAlignment align, Thickness margin)
    {
        bool isDark = IsDarkTheme;
        if (_carouselNavBrushesIsDark != isDark || _carouselNavRestBg is null)
        {
            _carouselNavBrushesIsDark = isDark;
            _carouselNavRestBg = new SolidColorBrush(isDark ? ColorHelper.FromArgb(226, 28, 28, 32) : ColorHelper.FromArgb(238, 255, 255, 255));
            _carouselNavHoverBg = new SolidColorBrush(isDark ? ColorHelper.FromArgb(242, 44, 44, 50) : ColorHelper.FromArgb(250, 245, 246, 250));
            _carouselNavPressedBg = new SolidColorBrush(isDark ? ColorHelper.FromArgb(248, 20, 20, 24) : ColorHelper.FromArgb(248, 232, 234, 240));
            _carouselNavFg = new SolidColorBrush(isDark ? Colors.White : ColorHelper.FromArgb(228, 0, 0, 0));
            _carouselNavBorderRest = new SolidColorBrush(isDark ? ColorHelper.FromArgb(56, 255, 255, 255) : ColorHelper.FromArgb(32, 0, 0, 0));
            _carouselNavBorderHover = new SolidColorBrush(isDark ? ColorHelper.FromArgb(92, 255, 255, 255) : ColorHelper.FromArgb(54, 0, 0, 0));
        }

        var btn = new Button
        {
            Width = 38,
            Height = 38,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(19),
            HorizontalAlignment = align,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = margin,
            Background = _carouselNavRestBg,
            Foreground = _carouselNavFg,
            BorderBrush = _carouselNavBorderRest,
            BorderThickness = new Thickness(1),
            IsTabStop = false,
            Visibility = Visibility.Collapsed,
            Content = new FontIcon { Glyph = glyph, FontSize = 14, Foreground = _carouselNavFg }
        };

        // Keep crisp frosted pill solid across Rest / PointerOver / Pressed (zero per-shelf GPU AcrylicBrush overhead!)
        btn.Resources["ButtonBackground"] = _carouselNavRestBg;
        btn.Resources["ButtonBackgroundPointerOver"] = _carouselNavHoverBg;
        btn.Resources["ButtonBackgroundPressed"] = _carouselNavPressedBg;
        btn.Resources["ButtonForeground"] = _carouselNavFg;
        btn.Resources["ButtonForegroundPointerOver"] = _carouselNavFg;
        btn.Resources["ButtonForegroundPressed"] = _carouselNavFg;
        btn.Resources["ButtonBorderBrush"] = _carouselNavBorderRest;
        btn.Resources["ButtonBorderBrushPointerOver"] = _carouselNavBorderHover;
        btn.Resources["ButtonBorderBrushPressed"] = _carouselNavBorderRest;

        return btn;
    }

    private StackPanel RenderTrackListSection(
        string? heading,
        List<TrackDto> tracks,
        List<TrackDto>? queueContext = null,
        string? editablePlaylistId = null,
        bool isSearchResults = false,
        string? highlightVideoId = null)
    {
        if (!string.IsNullOrEmpty(heading))
        {
            MainContentStack.Children.Add(new TextBlock
            {
                Text = heading,
                Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"]
            });
        }

        var listPanel = new StackPanel { Spacing = 4 };
        FrameworkElement? highlightedElement = null;

        for (int i = 0; i < tracks.Count; i++)
        {
            var idx = i;
            var track = tracks[i];
            bool isPlayableSong = string.IsNullOrEmpty(track.BrowseId);
            bool isHighlighted = !string.IsNullOrEmpty(highlightVideoId) && track.VideoId == highlightVideoId;

            Action? coverPlayAction = (isSearchResults && isPlayableSong)
                ? () => _ = PlayTrackAsync(track, resetQueue: true)
                : null;

            Action rowAction = () =>
            {
                if (track.IsArtist && !string.IsNullOrEmpty(track.BrowseId))
                    _ = OpenArtistAsync(track.BrowseId, track.Title);
                else if (!string.IsNullOrEmpty(track.BrowseId))
                    _ = OpenCollectionAsync(track.BrowseId, track.Title);
                else if (isSearchResults)
                    _ = GoToAlbumAsync(track, highlightVideoId: track.VideoId);
                else if (queueContext is not null)
                    PlayListAsQueue(queueContext, idx);
                else
                    _ = PlayTrackAsync(track, resetQueue: true);
            };

            var row = BuildTrackRow(track, rowAction, editablePlaylistId, coverPlayAction, isHighlighted, showKindLabel: isSearchResults);
            if (isSearchResults && i < 14)
                PlayStaggeredRowEntrance(row, i, fromY: 12.0, stepMs: 26, durationMs: 240);
            if (isHighlighted && highlightedElement is null)
                highlightedElement = row;
            listPanel.Children.Add(row);
        }
        MainContentStack.Children.Add(listPanel);

        if (highlightedElement is not null)
        {
            var target = highlightedElement;
            DispatcherQueue.TryEnqueue(async () =>
            {
                try
                {
                    target.StartBringIntoView(new BringIntoViewOptions
                    {
                        AnimationDesired = true,
                        VerticalAlignmentRatio = 0.35
                    });
                    await Task.Delay(180);
                    if (target.Tag is Action playGlint)
                        playGlint();
                }
                catch { }
            });
        }
        return listPanel;
    }

    private static void SetHandCursor(UIElement element)
    {
        try
        {
            var prop = typeof(UIElement).GetProperty("ProtectedCursor",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            prop?.SetValue(element, InputSystemCursor.Create(InputSystemCursorShape.Hand));
        }
        catch { }
    }

    /// Reusable interactive Artist/Album link: secondary at rest -> primary + underline on hover -> navigates on click!
    private TextBlock BuildInteractiveMetaLink(
        string text,
        Action onClick,
        Style? style = null,
        Brush? restForeground = null,
        Brush? hoverForeground = null)
    {
        var secondaryBrush = restForeground ?? GetThemeBrush(ThemeBrushKind.TextSecondary);
        var primaryBrush = hoverForeground ?? GetThemeBrush(ThemeBrushKind.TextPrimary);

        var tb = new TextBlock
        {
            Text = text,
            Style = style ?? (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = secondaryBrush,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        SetHandCursor(tb);

        tb.PointerEntered += (_, _) =>
        {
            tb.Foreground = primaryBrush;
            tb.TextDecorations = TextDecorations.Underline;
        };
        tb.PointerExited += (_, _) =>
        {
            tb.Foreground = secondaryBrush;
            tb.TextDecorations = TextDecorations.None;
        };
        tb.PointerPressed += (_, e) =>
        {
            _lastMetaLinkClickAt = DateTime.UtcNow;
            e.Handled = true;
        };
        tb.PointerReleased += (_, e) =>
        {
            _lastMetaLinkClickAt = DateTime.UtcNow;
            e.Handled = true;
        };
        tb.Tapped += (_, e) =>
        {
            _lastMetaLinkClickAt = DateTime.UtcNow;
            e.Handled = true;
            onClick();
        };
        return tb;
    }

    private void PruneRenderedTrackRowsInside(DependencyObject container)
    {
        if (_renderedTrackRows.Count == 0) return;
        for (int i = _renderedTrackRows.Count - 1; i >= 0; i--)
        {
            var row = _renderedTrackRows[i];
            if (IsDescendantOfElement(row.EqualizerHost, container))
            {
                try { row.EqualizerStoryboard?.Stop(); } catch { }
                _renderedTrackRows.RemoveAt(i);
            }
        }
    }

    private static bool IsDescendantOfElement(DependencyObject? element, DependencyObject ancestor)
    {
        var cur = element;
        while (cur is not null)
        {
            if (ReferenceEquals(cur, ancestor)) return true;
            DependencyObject? parent = null;
            if (cur is FrameworkElement fe && fe.Parent is DependencyObject logicalParent)
                parent = logicalParent;
            else
                parent = VisualTreeHelper.GetParent(cur);
            if (ReferenceEquals(parent, cur)) break;
            cur = parent;
        }
        return false;
    }

    private static Grid CreateLazyEqualizerHost() => new()
    {
        Width = 15,
        Height = 14,
        VerticalAlignment = VerticalAlignment.Center,
        Visibility = Visibility.Collapsed
    };

    private Storyboard EnsureEqualizerBuilt(RenderedTrackRowVisual row)
    {
        if (row.EqualizerStoryboard is not null)
            return row.EqualizerStoryboard;

        var accent = GetActiveAccentBrush();
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom
        };

        var sb = new Storyboard { RepeatBehavior = RepeatBehavior.Forever };
        (double From, double To, int Ms, int DelayMs)[] specs =
        [
            (0.25, 1.00, 420, 0),
            (0.35, 0.95, 500, 140),
            (0.20, 0.88, 380, 70)
        ];

        foreach (var (from, to, ms, delayMs) in specs)
        {
            var scale = new ScaleTransform { ScaleY = 0.45 };
            var bar = new Border
            {
                Width = 3,
                Height = 13,
                CornerRadius = new CornerRadius(1.5),
                Background = accent,
                RenderTransformOrigin = new Windows.Foundation.Point(0.5, 1.0),
                RenderTransform = scale
            };
            panel.Children.Add(bar);

            var anim = new DoubleAnimation
            {
                From = from,
                To = to,
                Duration = new Duration(TimeSpan.FromMilliseconds(ms)),
                BeginTime = TimeSpan.FromMilliseconds(delayMs),
                AutoReverse = true,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };
            Storyboard.SetTarget(anim, scale);
            Storyboard.SetTargetProperty(anim, "ScaleY");
            sb.Children.Add(anim);
        }

        row.EqualizerHost.Children.Add(panel);
        row.EqualizerStoryboard = sb;
        return sb;
    }

    private void UpdateRenderedTrackRowsNowPlaying()
    {
        if (_renderedTrackRows.Count == 0) return;

        string? activeVid = _currentTrack?.VideoId;
        bool isPlaying = _playbackStatus == "playing";
        var primaryBrush = GetThemeBrush(ThemeBrushKind.TextPrimary);
        var accentTextBrush = GetActiveAccentBrush(textVariant: true);
        var accentFillBrush = GetActiveAccentBrush();

        foreach (var row in _renderedTrackRows)
        {
            bool isCurrent = !string.IsNullOrEmpty(activeVid) && row.VideoId == activeVid;
            row.TitleText.Foreground = isCurrent ? accentTextBrush : primaryBrush;
            row.EqualizerHost.Visibility = isCurrent ? Visibility.Visible : Visibility.Collapsed;
            if (isCurrent)
            {
                var sb = EnsureEqualizerBuilt(row);
                if (row.EqualizerHost.Children.Count > 0 && row.EqualizerHost.Children[0] is StackPanel eqBars)
                {
                    foreach (var child in eqBars.Children)
                        if (child is Border eqBar) eqBar.Background = accentFillBrush;
                }
                try
                {
                    if (isPlaying && !_isWindowHiddenOrMinimized)
                        sb.Begin();
                    else
                        sb.Stop();
                }
                catch { }
            }
            else if (row.EqualizerStoryboard is not null)
            {
                try { row.EqualizerStoryboard.Stop(); } catch { }
            }
        }
    }

    private void PlayTrackGlintAnimation(Border glintOverlay, Border glintBar, TranslateTransform sweepTransform)
    {
        try
        {
            void StartSweep()
            {
                double cardWidth = glintOverlay.ActualWidth;
                double cardHeight = glintOverlay.ActualHeight;
                if (cardWidth < 40)
                    cardWidth = Math.Max(MainContentBorder.ActualWidth - 56, 860);
                if (cardHeight < 20)
                    cardHeight = 72;

                double barWidth = glintBar.Width > 0 ? glintBar.Width : 240;
                glintOverlay.Clip = new RectangleGeometry
                {
                    Rect = new Windows.Foundation.Rect(0, 0, cardWidth, cardHeight)
                };

                double startX = -barWidth;
                double endX = cardWidth + 48;

                glintOverlay.Visibility = Visibility.Visible;
                glintOverlay.Opacity = 0;
                sweepTransform.X = startX;

                var sb = new Storyboard();

                var op = new DoubleAnimationUsingKeyFrames();
                op.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(0), Value = 0.0 });
                op.KeyFrames.Add(new EasingDoubleKeyFrame
                {
                    KeyTime = TimeSpan.FromMilliseconds(180),
                    Value = 1.0,
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });
                op.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(820), Value = 0.92 });
                op.KeyFrames.Add(new EasingDoubleKeyFrame
                {
                    KeyTime = TimeSpan.FromMilliseconds(1180),
                    Value = 0.0,
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
                });
                Storyboard.SetTarget(op, glintOverlay);
                Storyboard.SetTargetProperty(op, "Opacity");
                sb.Children.Add(op);

                var sweep = new DoubleAnimation
                {
                    From = startX,
                    To = endX,
                    Duration = new Duration(TimeSpan.FromMilliseconds(1150)),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
                };
                Storyboard.SetTarget(sweep, sweepTransform);
                Storyboard.SetTargetProperty(sweep, "X");
                sb.Children.Add(sweep);

                sb.Completed += (_, _) =>
                {
                    glintOverlay.Opacity = 0;
                    glintOverlay.Visibility = Visibility.Collapsed;
                };
                sb.Begin();
            }

            // Ensure layout has measured the card's actual full width before starting the sweep
            if (glintOverlay.ActualWidth < 40)
            {
                glintOverlay.Visibility = Visibility.Visible;
                glintOverlay.Opacity = 0;
                glintOverlay.UpdateLayout();
                DispatcherQueue.TryEnqueue(StartSweep);
            }
            else
            {
                StartSweep();
            }
        }
        catch { }
    }

    private FrameworkElement BuildTrackRow(
        TrackDto track,
        Action onClick,
        string? editablePlaylistId = null,
        Action? onCoverPlayClick = null,
        bool isHighlighted = false,
        bool showKindLabel = false,
        UIElement? trailingAction = null)
    {
        var grid = new Grid { ColumnSpacing = 12, HorizontalAlignment = HorizontalAlignment.Stretch };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var thumbContainer = new Grid
        {
            Width = 46,
            Height = 46,
            CornerRadius = new CornerRadius(track.IsArtist ? 23 : 6),
            Background = GetThemeBrush(ThemeBrushKind.CardBgSecondary)
        };
        if (Uri.TryCreate(track.ThumbnailUrl, UriKind.Absolute, out var uri))
        {
            thumbContainer.Children.Add(new Image
            {
                Source = MemoryHelper.CreateBoundedBitmap(uri, 48),
                Stretch = Stretch.UniformToFill
            });
        }

        if (onCoverPlayClick is not null)
        {
            // Clean floating Play icon pill on hover (whisper-light backdrop so cover art stays vivid & unobstructed!)
            var hoverOverlay = new Grid
            {
                Opacity = 0,
                Background = new SolidColorBrush(ColorHelper.FromArgb(26, 0, 0, 0)),
                Children =
                {
                    new Border
                    {
                        Width = 28,
                        Height = 28,
                        CornerRadius = new CornerRadius(14),
                        Background = new SolidColorBrush(ColorHelper.FromArgb(148, 0, 0, 0)),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = new FontIcon
                        {
                            Glyph = "\uE768",
                            FontSize = 12,
                            Margin = new Thickness(1, 0, 0, 0),
                            Foreground = new SolidColorBrush(Colors.White),
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center
                        }
                    }
                }
            };
            thumbContainer.Children.Add(hoverOverlay);
            SetHandCursor(thumbContainer);
            ToolTipService.SetToolTip(thumbContainer, L10n.Get("ctx_play_now"));

            thumbContainer.PointerEntered += (_, _) => AnimateOpacity(hoverOverlay, 1.0, 120);
            thumbContainer.PointerExited += (_, _) => AnimateOpacity(hoverOverlay, 0.0, 120);
            thumbContainer.PointerPressed += (_, e) => e.Handled = true;
            thumbContainer.Tapped += (_, e) =>
            {
                e.Handled = true;
                onCoverPlayClick();
            };
        }

        bool isPlayableSong = string.IsNullOrEmpty(track.BrowseId);
        bool isCurrent = isPlayableSong && _currentTrack is not null && track.VideoId == _currentTrack.VideoId;

        var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var titleBlock = new TextBlock
        {
            Text = track.Title,
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
            Foreground = isCurrent
                ? GetActiveAccentBrush(textVariant: true)
                : GetThemeBrush(ThemeBrushKind.TextPrimary),
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        titleRow.Children.Add(titleBlock);
        if (track.IsExplicit)
        {
            titleRow.Children.Add(new Border
            {
                Background = GetThemeBrush(ThemeBrushKind.SubtleFillSecondary),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(4, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = "E",
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary)
                }
            });
        }
        textStack.Children.Add(titleRow);

        // Interactive multi-artist • album metadata row (every individual artist & album is clickable!)
        var metaPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 0,
            VerticalAlignment = VerticalAlignment.Center
        };
        var artistLinks = GetArtistLinks(track);
        bool hasArtists = artistLinks.Count > 0;
        bool hasAlbum = !string.IsNullOrWhiteSpace(track.Album);

        if (showKindLabel)
        {
            metaPanel.Children.Add(new TextBlock
            {
                Text = track.KindLabel,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary),
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });
            if (hasArtists || (hasAlbum && isPlayableSong))
            {
                metaPanel.Children.Add(new TextBlock
                {
                    Text = "·",
                    Margin = new Thickness(5, 0, 5, 0),
                    Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                    Foreground = GetThemeBrush(ThemeBrushKind.TextTertiary),
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
        }

        for (int a = 0; a < artistLinks.Count; a++)
        {
            if (a > 0)
            {
                metaPanel.Children.Add(new TextBlock
                {
                    Text = ",",
                    Margin = new Thickness(0, 0, 4, 0),
                    Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                    Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary),
                    VerticalAlignment = VerticalAlignment.Center
                });
            }

            var (aName, aBid) = artistLinks[a];
            if (isPlayableSong)
            {
                metaPanel.Children.Add(BuildInteractiveMetaLink(
                    aName,
                    () => _ = OpenArtistAsync(aBid, aName)));
            }
            else
            {
                metaPanel.Children.Add(new TextBlock
                {
                    Text = aName,
                    Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                    Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary),
                    MaxLines = 1,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
            }
        }
        if (hasArtists && hasAlbum && isPlayableSong)
        {
            metaPanel.Children.Add(new TextBlock
            {
                Text = "•",
                Margin = new Thickness(5, 0, 5, 0),
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = GetThemeBrush(ThemeBrushKind.TextTertiary),
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        if (hasAlbum && isPlayableSong)
        {
            metaPanel.Children.Add(BuildInteractiveMetaLink(
                track.Album!,
                () => _ = GoToAlbumAsync(track)));
        }
        textStack.Children.Add(metaPanel);

        FrameworkElement rightElement;
        if (!isPlayableSong)
        {
            rightElement = new FontIcon
            {
                Glyph = "\uE76C",
                FontSize = 12,
                Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary),
                VerticalAlignment = VerticalAlignment.Center
            };
        }
        else
        {
            var eqHost = CreateLazyEqualizerHost();
            var rowVisual = new RenderedTrackRowVisual(track.VideoId, titleBlock, eqHost);
            if (isCurrent)
            {
                eqHost.Visibility = Visibility.Visible;
                var eqSb = EnsureEqualizerBuilt(rowVisual);
                if (_playbackStatus == "playing" && !_isWindowHiddenOrMinimized)
                {
                    try { eqSb.Begin(); } catch { }
                }
            }
            _renderedTrackRows.Add(rowVisual);

            var rightStack = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 10,
                VerticalAlignment = VerticalAlignment.Center
            };
            rightStack.Children.Add(eqHost);
            rightStack.Children.Add(new TextBlock
            {
                Text = track.DurationText,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary),
                VerticalAlignment = VerticalAlignment.Center
            });
            if (trailingAction is not null)
                rightStack.Children.Add(trailingAction);
            rightElement = rightStack;
        }

        Grid.SetColumn(thumbContainer, 0);
        Grid.SetColumn(textStack, 1);
        Grid.SetColumn(rightElement, 2);
        grid.Children.Add(thumbContainer);
        grid.Children.Add(textStack);
        grid.Children.Add(rightElement);

        // Wrap content + optional 1-second smooth glint sheen overlay (ZERO permanent border!)
        var outerGrid = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch };
        outerGrid.Children.Add(grid);

        Action? triggerGlint = null;
        if (isHighlighted)
        {
            var sweepTransform = new TranslateTransform { X = -220 };
            var sheenBrush = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0, 0.2),
                EndPoint = new Windows.Foundation.Point(1, 0.8),
                GradientStops =
                {
                    new GradientStop { Color = ColorHelper.FromArgb(0, 255, 255, 255), Offset = 0.0 },
                    new GradientStop { Color = ColorHelper.FromArgb(62, 232, 162, 240), Offset = 0.45 },
                    new GradientStop { Color = ColorHelper.FromArgb(95, 255, 255, 255), Offset = 0.52 },
                    new GradientStop { Color = ColorHelper.FromArgb(52, 232, 162, 240), Offset = 0.60 },
                    new GradientStop { Color = ColorHelper.FromArgb(0, 255, 255, 255), Offset = 1.0 }
                }
            };
            var glintBar = new Border
            {
                Width = 240,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Stretch,
                Background = sheenBrush,
                RenderTransform = sweepTransform,
                IsHitTestVisible = false
            };
            var glintOverlay = new Border
            {
                CornerRadius = new CornerRadius(6),
                Margin = new Thickness(-10, -8, -14, -8),
                Background = new SolidColorBrush(ColorHelper.FromArgb(26, 232, 162, 240)),
                Opacity = 0,
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false,
                Child = glintBar
            };
            outerGrid.Children.Add(glintOverlay);
            triggerGlint = () => PlayTrackGlintAnimation(glintOverlay, glintBar, sweepTransform);
        }

        // Two-action row (search cover-play or trailing Add button): Border wrapper avoids nesting Button inside Button
        if (onCoverPlayClick is not null || trailingAction is not null)
        {
            var restBg = GetThemeBrush(ThemeBrushKind.CardBgDefault);
            var hoverBg = GetThemeBrush(ThemeBrushKind.SubtleFillSecondary);
            var pressBg = GetThemeBrush(ThemeBrushKind.SubtleFillTertiary);

            var rowCard = new Border
            {
                Child = outerGrid,
                Tag = triggerGlint,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(10, 8, 14, 8),
                CornerRadius = new CornerRadius(6),
                Background = restBg,
                BorderBrush = GetThemeBrush(ThemeBrushKind.CardStroke),
                BorderThickness = new Thickness(1)
            };

            rowCard.PointerEntered += (_, _) => rowCard.Background = hoverBg;
            rowCard.PointerExited += (_, _) => rowCard.Background = restBg;
            rowCard.PointerPressed += (_, _) => rowCard.Background = pressBg;
            rowCard.PointerReleased += (_, _) => rowCard.Background = hoverBg;
            rowCard.Tapped += (_, e) =>
            {
                if (!e.Handled && (DateTime.UtcNow - _lastMetaLinkClickAt).TotalMilliseconds >= 250) onClick();
            };

            if (isPlayableSong)
            {
                rowCard.ContextRequested += (s, args) =>
                {
                    var flyout = BuildTrackContextFlyout(track, editablePlaylistId);
                    Windows.Foundation.Point? pt = args.TryGetPosition(rowCard, out var p) ? p : null;
                    ShowManagedContextMenu(flyout, rowCard, pt);
                    args.Handled = true;
                };
            }
            return rowCard;
        }

        var rowBtnRestBg = GetThemeBrush(ThemeBrushKind.CardBgDefault);
        var rowBtnBorder = GetThemeBrush(ThemeBrushKind.CardStroke);
        var rowBtn = new Button
        {
            Content = outerGrid,
            Tag = triggerGlint,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(10, 8, 14, 8),
            CornerRadius = new CornerRadius(6),
            IsTabStop = false,
            Background = rowBtnRestBg,
            BorderBrush = rowBtnBorder,
            BorderThickness = new Thickness(1)
        };
        rowBtn.Resources["ButtonBackgroundPointerOver"] = GetThemeBrush(ThemeBrushKind.SubtleFillSecondary);
        rowBtn.Resources["ButtonBackgroundPressed"] = GetThemeBrush(ThemeBrushKind.SubtleFillTertiary);
        rowBtn.Resources["ButtonBorderBrushPointerOver"] = rowBtnBorder;
        rowBtn.Resources["ButtonBorderBrushPressed"] = rowBtnBorder;
        if (isPlayableSong)
        {
            rowBtn.ContextRequested += (s, args) =>
            {
                var flyout = BuildTrackContextFlyout(track, editablePlaylistId);
                Windows.Foundation.Point? pt = args.TryGetPosition(rowBtn, out var p) ? p : null;
                ShowManagedContextMenu(flyout, rowBtn, pt);
                args.Handled = true;
            };
        }
        rowBtn.Click += (_, _) =>
        {
            if ((DateTime.UtcNow - _lastMetaLinkClickAt).TotalMilliseconds < 250) return;
            onClick();
        };
        return rowBtn;
    }

    /// Returns all individual collaborating artists for a track (with exact browse IDs when available).
    private static List<(string Name, string? BrowseId)> GetArtistLinks(TrackDto track)
    {
        var result = new List<(string Name, string? BrowseId)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (track.Artists is not null && track.Artists.Count > 0)
        {
            foreach (var a in track.Artists)
            {
                var name = a.Name?.Trim();
                if (string.IsNullOrWhiteSpace(name)
                    || name.Equals("Artist", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Artista", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (seen.Add(name))
                    result.Add((name, a.BrowseId));
            }
            if (result.Count > 0)
                return result;
        }

        var raw = track.Artist?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(raw)
            || raw.Equals("Artist", StringComparison.OrdinalIgnoreCase)
            || raw.Equals("Artista", StringComparison.OrdinalIgnoreCase))
            return result;

        // Smart fallback split for multi-artist strings (e.g. "Artist A, Artist B & Artist C")
        var parts = System.Text.RegularExpressions.Regex.Split(
            raw,
            @"\s*(?:,|&|\bfeat\.?\b|\bft\.?\b|\bcon\b)\s*",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        for (int i = 0; i < parts.Length; i++)
        {
            var part = parts[i].Trim();
            if (string.IsNullOrWhiteSpace(part)) continue;
            if (seen.Add(part))
                result.Add((part, i == 0 ? track.ArtistBrowseId : null));
        }
        return result;
    }

    /// Populates the left player sidebar album + artist rows with individual clickable links.
    private void PopulateTrackArtistsPanel(TrackDto? track)
    {
        PopulateTrackAlbumHost(TrackAlbumHost, track, isFullScreen: false);
        TrackArtistsPanel.Children.Clear();
        if (track is null)
        {
            TrackArtistsPanel.Children.Add(new TextBlock
            {
                Text = L10n.Get("select_song"),
                Style = (Style)Application.Current.Resources["BodyTextBlockStyle"],
                Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary),
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            return;
        }

        var artists = GetArtistLinks(track);
        if (artists.Count == 0)
        {
            TrackArtistsPanel.Children.Add(new TextBlock
            {
                Text = track.Artist ?? "",
                Style = (Style)Application.Current.Resources["BodyTextBlockStyle"],
                Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary),
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            return;
        }

        var bodyStyle = (Style)Application.Current.Resources["BodyTextBlockStyle"];
        var secondaryBrush = GetThemeBrush(ThemeBrushKind.TextSecondary);

        for (int i = 0; i < artists.Count; i++)
        {
            if (i > 0)
            {
                TrackArtistsPanel.Children.Add(new TextBlock
                {
                    Text = ",",
                    Margin = new Thickness(0, 0, 4, 0),
                    Style = bodyStyle,
                    Foreground = secondaryBrush,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            var (name, bid) = artists[i];
            TrackArtistsPanel.Children.Add(BuildInteractiveMetaLink(
                name,
                () =>
                {
                    if (_isCompactMode && _compactShowPlayer)
                    {
                        _compactShowPlayer = false;
                        ApplyResponsiveLayout(_windowWidth);
                    }
                    _ = OpenArtistAsync(bid, name);
                },
                style: bodyStyle));
        }
    }

    private void PopulateTrackAlbumHost(Grid host, TrackDto? track, bool isFullScreen)
    {
        host.Children.Clear();
        if (track is null)
        {
            host.Visibility = Visibility.Collapsed;
            return;
        }

        string? albumTitle = string.IsNullOrWhiteSpace(track.Album) ? null : track.Album.Trim();
        string? albumBrowseId = string.IsNullOrWhiteSpace(track.AlbumBrowseId) ? null : track.AlbumBrowseId.Trim();

        if (!string.IsNullOrEmpty(track.VideoId))
        {
            if (albumTitle is not null)
            {
                if (_resolvedTrackAlbums.TryGetValue(track.VideoId, out var existing)
                    && string.IsNullOrEmpty(albumBrowseId)
                    && !string.IsNullOrEmpty(existing.BrowseId))
                {
                    albumBrowseId = existing.BrowseId;
                }
                CacheResolvedTrackAlbum(track.VideoId, albumTitle, albumBrowseId);
            }
            else if (_resolvedTrackAlbums.TryGetValue(track.VideoId, out var cached))
            {
                if (string.IsNullOrWhiteSpace(cached.Title))
                {
                    host.Visibility = Visibility.Collapsed;
                    return;
                }
                albumTitle = cached.Title;
                albumBrowseId ??= cached.BrowseId;
            }
            else
            {
                host.Visibility = Visibility.Collapsed;
                _ = ResolveTrackAlbumMetadataAsync(track);
                return;
            }
        }

        if (string.IsNullOrWhiteSpace(albumTitle))
        {
            host.Visibility = Visibility.Collapsed;
            return;
        }

        RenderTrackAlbumLink(host, albumTitle, albumBrowseId, track, isFullScreen);
    }

    private readonly SolidColorBrush FsPrimaryBrush = new(ColorHelper.FromArgb(255, 255, 255, 255));
    private readonly SolidColorBrush FsSecondaryBrush = new(ColorHelper.FromArgb(204, 255, 255, 255));
    private readonly SolidColorBrush FsTertiaryBrush = new(ColorHelper.FromArgb(145, 255, 255, 255));
    private readonly SolidColorBrush FsSubtleFillBrush = new(ColorHelper.FromArgb(32, 255, 255, 255));
    private readonly SolidColorBrush FsCardFillBrush = new(ColorHelper.FromArgb(24, 255, 255, 255));

    private Brush GetFsAccentBrush()
    {
        if (_activeAccentBrush is not null)
            return _activeAccentBrush;
        if (Application.Current.Resources.TryGetValue("SystemAccentColorLight2", out var raw) && raw is Windows.UI.Color c)
            return new SolidColorBrush(c);
        return new SolidColorBrush(ColorHelper.FromArgb(255, 124, 196, 255));
    }

    private void RenderTrackAlbumLink(Grid host, string albumTitle, string? albumBrowseId, TrackDto track, bool isFullScreen)
    {
        host.Children.Clear();
        var linkStyle = (Style)Application.Current.Resources[isFullScreen ? "BodyTextBlockStyle" : "CaptionTextBlockStyle"];
        var link = BuildInteractiveMetaLink(
            albumTitle,
            () =>
            {
                if (isFullScreen)
                {
                    ExitFullScreen();
                }
                else if (_isCompactMode && _compactShowPlayer)
                {
                    _compactShowPlayer = false;
                    ApplyResponsiveLayout(_windowWidth);
                }

                if (!string.IsNullOrEmpty(albumBrowseId))
                    _ = OpenCollectionAsync(albumBrowseId, albumTitle);
                else
                    _ = GoToAlbumAsync(track);
            },
            style: linkStyle,
            restForeground: isFullScreen ? FsSecondaryBrush : null,
            hoverForeground: isFullScreen ? FsPrimaryBrush : null);
        link.TextAlignment = TextAlignment.Center;
        link.HorizontalAlignment = HorizontalAlignment.Center;
        link.Opacity = 0.85;
        link.PointerEntered += (_, _) => link.Opacity = 1.0;
        link.PointerExited += (_, _) => link.Opacity = 0.85;
        ToolTipService.SetToolTip(link, albumTitle);

        host.Children.Add(link);
        host.Visibility = Visibility.Visible;
    }

    private void CacheResolvedTrackAlbum(string videoId, string title, string? browseId)
    {
        BoundedCacheHelper.SetCapped(_resolvedTrackAlbums, videoId, (title, browseId), 64);
    }

    private async Task ResolveTrackAlbumMetadataAsync(TrackDto track)
    {
        var videoId = track.VideoId;
        if (string.IsNullOrWhiteSpace(videoId)) return;
        if (!_resolvingTrackAlbumIds.Add(videoId)) return;

        try
        {
            string? albId = string.IsNullOrWhiteSpace(track.AlbumBrowseId) ? null : track.AlbumBrowseId.Trim();
            if (string.IsNullOrEmpty(albId))
            {
                var (resolvedId, _) = await CoreBridge.ResolveAlbumBrowseIdAsync(
                    videoId, track.Title, track.Artist, track.Album);
                albId = string.IsNullOrWhiteSpace(resolvedId) ? null : resolvedId.Trim();
            }

            if (string.IsNullOrEmpty(albId))
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    CacheResolvedTrackAlbum(videoId, string.Empty, null);
                });
                return;
            }

            var (col, _) = await CoreBridge.GetCollectionAsync(albId);
            string albTitle = !string.IsNullOrWhiteSpace(col?.Title) ? col!.Title.Trim() : string.Empty;

            DispatcherQueue.TryEnqueue(() =>
            {
                CacheResolvedTrackAlbum(videoId, albTitle, albId);
                if (_currentTrack?.VideoId != videoId || string.IsNullOrWhiteSpace(albTitle)) return;

                RenderTrackAlbumLink(TrackAlbumHost, albTitle, albId, _currentTrack, isFullScreen: false);
                if (_isFullScreen)
                    RenderTrackAlbumLink(FsAlbumHost, albTitle, albId, _currentTrack, isFullScreen: true);
            });
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"ResolveTrackAlbumMetadata error for {videoId}: {ex.Message}");
        }
        finally
        {
            DispatcherQueue.TryEnqueue(() => _resolvingTrackAlbumIds.Remove(videoId));
        }
    }

    // ==================== LIKE, SHARE & FULL SCREEN PLAYER MODE ====================
    private void IngestLikedIdsFromLibrary(LibraryDataDto lib)
    {
        _likedVideoIds.Clear();
        foreach (var t in lib.LikedTracks)
        {
            if (!string.IsNullOrWhiteSpace(t.VideoId))
                _likedVideoIds.Add(t.VideoId);
        }
        UpdateLikeButtonState();
    }

    private void UpdateLikeButtonState()
    {
        bool hasTrack = _currentTrack is not null && !string.IsNullOrWhiteSpace(_currentTrack.VideoId);
        bool isLiked = hasTrack && _likedVideoIds.Contains(_currentTrack!.VideoId);
        LikeButton.IsEnabled = hasTrack;
        AddToPlaylistButton.IsEnabled = hasTrack;
        StartRadioButton.IsEnabled = hasTrack;
        ShareButton.IsEnabled = hasTrack;

        string glyph = isLiked ? "\uEB52" : "\uEB51";
        Brush brush = isLiked
            ? GetActiveAccentBrush(textVariant: true)
            : GetThemeBrush(ThemeBrushKind.TextSecondary);

        LikeIcon.Glyph = glyph;
        LikeIcon.Foreground = brush;
        SyncBottomBarLike();

        string tip = L10n.Get(isLiked ? "unlike" : "like");
        ToolTipService.SetToolTip(LikeButton, tip);

        if (_fullScreenLoaded)
        {
            FsLikeButton.IsEnabled = hasTrack;
            FsAddPlaylistButton.IsEnabled = hasTrack;
            FsStartRadioButton.IsEnabled = hasTrack;
            FsShareButton.IsEnabled = hasTrack;
            Brush fsBrush = isLiked ? GetFsAccentBrush() : FsPrimaryBrush;
            FsLikeIcon.Glyph = glyph;
            FsLikeIcon.Foreground = fsBrush;
            ToolTipService.SetToolTip(FsLikeButton, tip);
        }

        if (_miniPlayerLoaded)
        {
            MiniLikeButton.IsEnabled = hasTrack;
            MiniLikeIcon.Glyph = glyph;
            MiniLikeIcon.Foreground = brush;
            ToolTipService.SetToolTip(MiniLikeButton, tip);
        }
    }

    private async Task ToggleLikeForTrackAsync(TrackDto track)
    {
        if (string.IsNullOrWhiteSpace(track.VideoId)) return;
        if (!_account.SignedIn)
        {
            ShowToast(L10n.Get("sign_in_to_like"));
            return;
        }

        bool wantLike = !_likedVideoIds.Contains(track.VideoId);
        if (wantLike) _likedVideoIds.Add(track.VideoId);
        else _likedVideoIds.Remove(track.VideoId);
        UpdateLikeButtonState();

        var (ok, err) = await CoreBridge.RateSongAsync(track.VideoId, wantLike);
        if (ok)
        {
            // Keep cached library LikedTracks in sync so Library -> Liked songs reflects it immediately
            if (_libraryCache is not null)
            {
                var updated = _libraryCache.LikedTracks.Where(t => t.VideoId != track.VideoId).ToList();
                if (wantLike) updated.Insert(0, track);
                _libraryCache = _libraryCache with { LikedTracks = updated };
                InvalidatePreservedPage("library:liked");
                InvalidatePreservedPage("library:songs");
                if (_activePage == "library" && (GetCurrentLibraryTabIndex() == 4 || GetCurrentLibraryTabIndex() == 1))
                    RenderLibraryTab(_libraryCache, PageTransitionKind.None);
            }
            _homeTasteDirty = true;
            ShowToast(L10n.Get(wantLike ? "liked_toast" : "unliked_toast"));
        }
        else
        {
            // Revert optimistic state on failure
            if (wantLike) _likedVideoIds.Remove(track.VideoId);
            else _likedVideoIds.Add(track.VideoId);
            UpdateLikeButtonState();
            if (!string.IsNullOrWhiteSpace(err))
                ShowErrorToast(err);
        }
    }

    private void LikeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentTrack is null) return;
        _ = ToggleLikeForTrackAsync(_currentTrack);
    }

    private void ShareTrackToClipboard(TrackDto track)
    {
        if (string.IsNullOrWhiteSpace(track.VideoId)) return;
        try
        {
            var pkg = new DataPackage();
            pkg.SetText($"https://music.youtube.com/watch?v={track.VideoId}");
            Clipboard.SetContent(pkg);
            Clipboard.Flush();
            ShowToast(L10n.Get("link_copied"));
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"ShareTrackToClipboard error: {ex.Message}");
        }
    }

    private void ShareButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentTrack is null) return;
        ShareTrackToClipboard(_currentTrack);
    }

    private void AddCurrentToPlaylistButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentTrack is null) return;
        _ = ShowAddToPlaylistDialogAsync(_currentTrack);
    }

    private void StartCurrentRadioButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentTrack is null) return;
        _ = StartSongRadioAsync(_currentTrack);
    }

    private void MiniPlayerButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isMiniPlayer) ExitMiniPlayer();
        else EnterMiniPlayer();
    }

    private void MiniExpandButton_Click(object sender, RoutedEventArgs e)
    {
        ExitMiniPlayer();
    }

    private void MiniTabPlayerBtn_Click(object sender, RoutedEventArgs e) => ApplyMiniPlayerMode("player");
    private void MiniTabLyricsBtn_Click(object sender, RoutedEventArgs e) => ApplyMiniPlayerMode("lyrics");
    private void MiniTabQueueBtn_Click(object sender, RoutedEventArgs e) => ApplyMiniPlayerMode("queue");

    private static bool IsInteractiveMiniControl(DependencyObject? source, DependencyObject stopAt)
    {
        var cur = source;
        while (cur is not null && cur != stopAt)
        {
            if (cur is Microsoft.UI.Xaml.Controls.Primitives.ButtonBase
                or Slider
                or Microsoft.UI.Xaml.Controls.Primitives.Thumb
                or Microsoft.UI.Xaml.Controls.Primitives.ScrollBar
                or ScrollView
                or ScrollViewer
                or TextBox)
                return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void MiniPlayerOverlay_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_isMiniPlayer || _mainHwnd == IntPtr.Zero) return;
        var pt = e.GetCurrentPoint(MiniPlayerOverlay);
        if (!pt.Properties.IsLeftButtonPressed) return;
        if (IsInteractiveMiniControl(e.OriginalSource as DependencyObject, MiniPlayerOverlay)) return;

        // Direct physical-pixel drag using GetCursorPos + SetWindowPos (100% smooth, zero teleport, zero double-click maximize!)
        if (GetCursorPos(out var cursor))
        {
            _miniDragStartCursor = cursor;
            _miniDragStartWinPos = AppWindow.Position;
            _isDraggingMiniWindow = true;
            MiniPlayerOverlay.CapturePointer(e.Pointer);
            e.Handled = true;
        }
    }

    private void MiniPlayerOverlay_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingMiniWindow || !_isMiniPlayer || _mainHwnd == IntPtr.Zero) return;
        var pt = e.GetCurrentPoint(MiniPlayerOverlay);
        if (!pt.Properties.IsLeftButtonPressed)
        {
            EndMiniWindowDrag();
            return;
        }
        if (GetCursorPos(out var cur))
        {
            int nextX = _miniDragStartWinPos.X + (cur.X - _miniDragStartCursor.X);
            int nextY = _miniDragStartWinPos.Y + (cur.Y - _miniDragStartCursor.Y);
            SetWindowPos(_mainHwnd, IntPtr.Zero, nextX, nextY, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            e.Handled = true;
        }
    }

    private void MiniPlayerOverlay_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingMiniWindow) return;
        EndMiniWindowDrag();
        e.Handled = true;
    }

    private void MiniPlayerOverlay_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingMiniWindow) return;
        EndMiniWindowDrag();
    }

    private void EndMiniWindowDrag()
    {
        _isDraggingMiniWindow = false;
        MiniPlayerOverlay.ReleasePointerCaptures();
        try { _lastMiniPos = AppWindow.Position; } catch { }
    }

    private void UpdateMiniPlayerResponsiveLayout(double widthDip, double heightDip)
    {
        if (!_isMiniPlayer) return;
        bool compactHeight = heightDip < 305.0;
        MiniPlayerVerticalLayout.Visibility = compactHeight ? Visibility.Collapsed : Visibility.Visible;
        MiniPlayerCompactLayout.Visibility = compactHeight ? Visibility.Visible : Visibility.Collapsed;

        if (!compactHeight)
        {
            double maxByH = Math.Max(92.0, heightDip - 220.0);
            double maxByW = Math.Max(92.0, widthDip - 96.0);
            double coverDim = Math.Clamp(Math.Min(maxByH, maxByW), 92.0, 184.0);
            MiniCoverHost.Width = coverDim;
            MiniCoverHost.Height = coverDim;
            MiniCoverGlowCanvas.Width = coverDim;
            MiniCoverGlowCanvas.Height = coverDim;
            double glowPad = AlbumGlowGenerator.ComputeCoverBloomPad(coverDim);
            Canvas.SetLeft(MiniCoverGlowImage, -glowPad);
            Canvas.SetTop(MiniCoverGlowImage, -glowPad);
            MiniCoverGlowImage.Width = coverDim + glowPad * 2.0;
            MiniCoverGlowImage.Height = coverDim + glowPad * 2.0;
            MiniCoverBorder.Width = coverDim;
            MiniCoverBorder.Height = coverDim;
            ApplyCoverStyleVisuals();
        }
    }

    private void SetLyricsAvailability(bool hasLyrics, bool isLoading = false)
    {
        _hasCurrentTrackLyrics = hasLyrics;

        if (hasLyrics)
        {
            ModeLyricsItem.IsVisible = true;
            if (_miniPlayerLoaded) MiniTabLyricsBtn.Visibility = Visibility.Visible;
            if (_fullScreenLoaded) FsLyricsToggleButton.Visibility = Visibility.Visible;
            if (_bottomBarLoaded && _bottomBarView is not null)
                _bottomBarView.BottomLyricsToggleBtn.Visibility = Visibility.Visible;
            return;
        }

        if (isLoading)
        {
            if (PlayerModeBar.SelectedItem != ModeLyricsItem)
                ModeLyricsItem.IsVisible = false;
            if (_miniPlayerLoaded && (!_isMiniPlayer || _miniMode != "lyrics"))
                MiniTabLyricsBtn.Visibility = Visibility.Collapsed;
            if (_fullScreenLoaded && (!_isFullScreen || _fsSideMode != "lyrics"))
                FsLyricsToggleButton.Visibility = Visibility.Collapsed;
            return;
        }

        // Confirmed instrumental or no lyrics available -> hide Lyrics tab across Normal, Mini-Player, and Fullscreen!
        ModeLyricsItem.IsVisible = false;
        if (PlayerModeBar.SelectedItem == ModeLyricsItem)
            PlayerModeBar.SelectedItem = ModeCoverItem;

        if (_miniPlayerLoaded)
        {
            MiniTabLyricsBtn.Visibility = Visibility.Collapsed;
            if (_isMiniPlayer && _miniMode == "lyrics")
                ApplyMiniPlayerMode("player");
        }

        if (_fullScreenLoaded)
        {
            FsLyricsToggleButton.Visibility = Visibility.Collapsed;
            if (_isFullScreen && _fsSideMode == "lyrics")
            {
                _fsSideMode = "none";
                ApplyFullScreenSidePanel();
            }
        }
    }

    private void ApplyMiniPlayerMode(string mode)
    {
        if (mode == "lyrics" && !_hasCurrentTrackLyrics)
            mode = "player";

        _miniMode = mode is "lyrics" or "queue" ? mode : "player";

        MiniTabLyricsBtn.Visibility = _hasCurrentTrackLyrics ? Visibility.Visible : Visibility.Collapsed;
        MiniTabPlayerBtn.IsChecked = _miniMode == "player";
        MiniTabLyricsBtn.IsChecked = _miniMode == "lyrics";
        MiniTabQueueBtn.IsChecked = _miniMode == "queue";

        MiniPlayerStage.Visibility = _miniMode == "player" ? Visibility.Visible : Visibility.Collapsed;
        MiniLyricsStage.Visibility = _miniMode == "lyrics" ? Visibility.Visible : Visibility.Collapsed;
        MiniQueueStage.Visibility = _miniMode == "queue" ? Visibility.Visible : Visibility.Collapsed;

        if (_miniMode == "lyrics")
        {
            RenderMiniLyrics();
            if (_syncedLines.Count > 0)
            {
                UpdateActiveLyricLine(GetCurrentLyricPositionSecs(), forceScroll: true);
            }
        }
        else if (_miniMode == "queue")
        {
            RenderMiniQueue();
        }

        DispatcherQueue.TryEnqueue(() => _wheelRouter?.AttachToWindowTree());
    }

    private void EnterMiniPlayer()
    {
        if (_isMiniPlayer) return;
        if (_isFullScreen) ExitFullScreen();
        EnsureMiniPlayerLoaded();

        try
        {
            if (AppWindow.Presenter is OverlappedPresenter p0)
            {
                _preMiniMaximized = p0.State == OverlappedPresenterState.Maximized;
                if (_preMiniMaximized) p0.Restore();
            }
            _preMiniPos = AppWindow.Position;
            _preMiniSize = AppWindow.Size;
        }
        catch { }

        _isMiniPlayer = true;
        _miniMode = "player";

        try
        {
            uint dpi = GetDpiForWindow(_mainHwnd);
            double scale = dpi > 0 ? dpi / 96.0 : 1.0;

            _appliedBackdropKey = null;
            ApplyPersonalizationBackdrop();
            if ((_personalization.DynamicAlbumAmbient || _personalization.AmbientCoverGlow)
                && _currentTrack is not null
                && _cachedCoverPixels is null)
            {
                EnsureCoverPixelsLoadedForAmbient();
            }
            ApplyPersonalizationAmbientGlow();
            ApplyCoverStyleVisuals();
            // User-resizable Mini Player with strict Min (320x220) and Max (460x560) bounds — never maximizes!
            _trayIcon?.SetTrackSizeLimitsDip(320, 220, 460, 560);
            _trayIcon?.SetPreventMaximize(true);

            // Detach XAML titlebar while in Mini Player so native Win32 drag never fights buttons/sliders or maximizes!
            SetTitleBar(null);
            UpdateTitleBarPassthroughRegions();

            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.PreferredMinimumWidth = (int)Math.Round(320 * scale);
                presenter.PreferredMinimumHeight = (int)Math.Round(220 * scale);
                presenter.PreferredMaximumWidth = (int)Math.Round(460 * scale);
                presenter.PreferredMaximumHeight = (int)Math.Round(560 * scale);
                presenter.IsAlwaysOnTop = true;
                presenter.IsResizable = true;
                presenter.IsMaximizable = false;
                presenter.IsMinimizable = false;
                presenter.SetBorderAndTitleBar(true, false);
            }

            // Collapse fixed sidebar/splitter columns so RootGrid constrains MiniPlayerOverlay to exact viewport width!
            SidebarColumn.Width = new GridLength(0);
            SplitterColumn.Width = new GridLength(0);
            MainColumn.Width = new GridLength(1, GridUnitType.Star);

            TopTitleBarGrid.Visibility = Visibility.Collapsed;
            LeftSidebarGrid.Visibility = Visibility.Collapsed;
            SidebarSplitter.Visibility = Visibility.Collapsed;
            RightWorkspaceGrid.Visibility = Visibility.Collapsed;
            if (_bottomBarLoaded && _bottomBarView is not null)
            {
                _bottomBarView.Visibility = Visibility.Collapsed;
                _bottomBarView.BottomPlayerBarBorder.Visibility = Visibility.Collapsed;
            }
            if (_compactPlayerBarLoaded && CompactPlayerBar is not null)
                CompactPlayerBar.Visibility = Visibility.Collapsed;

            SyncMiniPlayerState();
            ApplyMiniPlayerMode("player");
            MiniPlayerOverlay.Visibility = Visibility.Visible;
            AnimateOpacity(MiniPlayerOverlay, 1.0, 180);

            int minW = (int)Math.Round(320 * scale);
            int maxW = (int)Math.Round(460 * scale);
            int minH = (int)Math.Round(220 * scale);
            int maxH = (int)Math.Round(560 * scale);

            int targetW = _lastMiniSize is SizeInt32 savedSz
                ? Math.Clamp(savedSz.Width, minW, maxW)
                : (int)Math.Round(360 * scale);
            int targetH = _lastMiniSize is SizeInt32 savedSz2
                ? Math.Clamp(savedSz2.Height, minH, maxH)
                : (int)Math.Round(380 * scale);

            var workArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
            int margin = (int)Math.Round(24 * scale);

            int targetX;
            int targetY;
            if (_lastMiniPos is PointInt32 savedPos)
            {
                targetX = Math.Clamp(savedPos.X, workArea.X, Math.Max(workArea.X, workArea.X + workArea.Width - targetW));
                targetY = Math.Clamp(savedPos.Y, workArea.Y, Math.Max(workArea.Y, workArea.Y + workArea.Height - targetH));
            }
            else
            {
                targetX = workArea.X + workArea.Width - targetW - margin;
                targetY = workArea.Y + workArea.Height - targetH - margin;
            }

            AppWindow.MoveAndResize(new RectInt32(targetX, targetY, targetW, targetH));
            UpdateMiniPlayerResponsiveLayout(targetW / scale, targetH / scale);
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"EnterMiniPlayer error: {ex.Message}");
        }

        DispatcherQueue.TryEnqueue(() => _wheelRouter?.AttachToWindowTree());
    }

    private void ExitMiniPlayer()
    {
        if (!_isMiniPlayer) return;
        try
        {
            _lastMiniPos = AppWindow.Position;
            _lastMiniSize = AppWindow.Size;
        }
        catch { }
        _isMiniPlayer = false;
        _isDraggingMiniSeek = false;
        _isDraggingMiniWindow = false;

        MiniPlayerOverlay.Visibility = Visibility.Collapsed;
        MiniPlayerOverlay.Opacity = 0;
        // Release Mini Player textures & queue visuals so idle RAM stays ultra-lean
        MiniCoverImage.Source = null;
        MiniCompactCoverImage.Source = null;
        MiniCoverGlowImage.Source = null;
        MiniAmbientGlowImage.Source = null;
        MemoryHelper.ClearPanelAndReleaseImages(MiniQueueItemsPanel);
        MiniLyricsLinesPanel.Children.Clear();
        _miniLyricControls.Clear();

        try
        {
            uint dpi = GetDpiForWindow(_mainHwnd);
            double scale = dpi > 0 ? dpi / 96.0 : 1.0;

            _appliedBackdropKey = null;
            ApplyPersonalizationBackdrop();
            if ((_personalization.DynamicAlbumAmbient || _personalization.AmbientCoverGlow)
                && _currentTrack is not null
                && _cachedCoverPixels is null)
            {
                EnsureCoverPixelsLoadedForAmbient();
            }
            ApplyPersonalizationAmbientGlow();
            ApplyCoverStyleVisuals();
            _trayIcon?.SetPreventMaximize(false);
            _trayIcon?.SetTrackSizeLimitsDip(420, 580, 0, 0);

            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.IsAlwaysOnTop = false;
                presenter.SetBorderAndTitleBar(true, true);
                presenter.IsResizable = true;
                presenter.IsMaximizable = true;
                presenter.IsMinimizable = true;
                presenter.PreferredMaximumWidth = null;
                presenter.PreferredMaximumHeight = null;
                presenter.PreferredMinimumWidth = (int)Math.Round(420 * scale);
                presenter.PreferredMinimumHeight = (int)Math.Round(580 * scale);
            }

            if (_preMiniSize.Width > 300 && _preMiniSize.Height > 300)
            {
                AppWindow.MoveAndResize(new RectInt32(
                    _preMiniPos.X, _preMiniPos.Y, _preMiniSize.Width, _preMiniSize.Height));
            }
            if (_preMiniMaximized && AppWindow.Presenter is OverlappedPresenter pMax)
            {
                pMax.Maximize();
            }
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"ExitMiniPlayer error: {ex.Message}");
        }

        SetTitleBar(TitleBarDragRegion);
        TopTitleBarGrid.Visibility = Visibility.Visible;
        double restoredDipWidth = _windowWidth;
        try
        {
            uint dpi2 = GetDpiForWindow(_mainHwnd);
            double scale2 = dpi2 > 0 ? dpi2 / 96.0 : 1.0;
            if (_preMiniSize.Width > 300)
                restoredDipWidth = Math.Max(restoredDipWidth, _preMiniSize.Width / scale2);
        }
        catch { }
        ApplyResponsiveLayout(restoredDipWidth);

        DispatcherQueue.TryEnqueue(() =>
        {
            if (Bounds.Width > 200)
            {
                _windowWidth = Bounds.Width;
                ApplyResponsiveLayout(_windowWidth);
            }
            _wheelRouter?.AttachToWindowTree();
            UpdateTitleBarPassthroughRegions();
        });
    }

    private void SyncMiniPlayerState()
    {
        var track = _currentTrack;
        string title = !string.IsNullOrWhiteSpace(track?.Title) ? track!.Title : L10n.Get("not_playing");
        string artist = !string.IsNullOrWhiteSpace(track?.Artist)
            ? track!.Artist
            : (track is null ? L10n.Get("select_song") : "");

        MiniTitleText.Text = title;
        MiniArtistText.Text = artist;
        MiniArtistText.Visibility = string.IsNullOrWhiteSpace(artist) ? Visibility.Collapsed : Visibility.Visible;
        MiniCompactTitleText.Text = title;
        MiniCompactArtistText.Text = artist;
        MiniCompactArtistText.Visibility = string.IsNullOrWhiteSpace(artist) ? Visibility.Collapsed : Visibility.Visible;
        MiniTabLyricsBtn.Visibility = _hasCurrentTrackLyrics ? Visibility.Visible : Visibility.Collapsed;
        if (!_hasCurrentTrackLyrics && _miniMode == "lyrics")
            ApplyMiniPlayerMode("player");

        var coverUrl = track is not null
            ? (!string.IsNullOrEmpty(track.HighResThumbnailUrl) ? track.HighResThumbnailUrl : track.ThumbnailUrl)
            : null;
        if (!string.IsNullOrEmpty(coverUrl) && Uri.TryCreate(coverUrl, UriKind.Absolute, out var uri))
        {
            var bmp = MemoryHelper.CreateBoundedBitmap(uri, 240);
            MiniCoverImage.Source = bmp;
            MiniCompactCoverImage.Source = bmp;
            MiniCoverPlaceholder.Visibility = Visibility.Collapsed;
            MiniCompactCoverPlaceholder.Visibility = Visibility.Collapsed;
        }
        else
        {
            MiniCoverImage.Source = null;
            MiniCompactCoverImage.Source = null;
            MiniCoverPlaceholder.Visibility = Visibility.Visible;
            MiniCompactCoverPlaceholder.Visibility = Visibility.Visible;
        }

        _syncingMiniSlider = true;
        double safeDur = Math.Max(1, _durationSecs);
        MiniSeekSlider.Maximum = safeDur;
        MiniSeekSlider.Value = Math.Clamp(SeekSlider.Value, 0, safeDur);
        MiniCurrentTimeText.Text = CurrentTimeText.Text;
        MiniTotalTimeText.Text = FormatTime(safeDur);
        _syncingMiniSlider = false;

        UpdateLikeButtonState();
        UpdateTransportUi(_playbackStatus, _currentQualityLabel, null);

        if (_isMiniPlayer && _miniMode == "lyrics")
            RenderMiniLyrics();
        else if (_isMiniPlayer && _miniMode == "queue")
            RenderMiniQueue();
    }

    private void RenderMiniLyrics()
    {
        MiniLyricsLinesPanel.Children.Clear();
        _miniLyricControls.Clear();

        if (_syncedLines.Count > 0)
        {
            foreach (var line in _syncedLines)
            {
                var timeTarget = line.TimeSecs;
                var grid = new Grid { ColumnSpacing = 10 };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var accentBar = new Border
                {
                    Width = 3,
                    CornerRadius = new CornerRadius(2),
                    Background = GetActiveAccentBrush(),
                    VerticalAlignment = VerticalAlignment.Stretch,
                    Margin = new Thickness(0, 2, 0, 2),
                    Opacity = 0.0
                };
                var scaleTransform = new ScaleTransform { ScaleX = 0.92, ScaleY = 0.92 };
                var tb = new TextBlock
                {
                    Text = line.Text,
                    FontSize = GetPersonalizedLyricFontSize("mini"),
                    FontWeight = FontWeights.SemiBold,
                    Foreground = GetThemeBrush(ThemeBrushKind.TextPrimary),
                    TextWrapping = TextWrapping.WrapWholeWords,
                    LineHeight = GetPersonalizedLyricLineHeight("mini"),
                    Opacity = 0.45,
                    RenderTransform = scaleTransform,
                    RenderTransformOrigin = GetPersonalizedLyricOrigin()
                };
                Grid.SetColumn(accentBar, 0);
                Grid.SetColumn(tb, 1);
                grid.Children.Add(accentBar);
                grid.Children.Add(tb);

                var btn = new Button
                {
                    Content = grid,
                    Background = GetTransparentBrush(),
                    BorderThickness = new Thickness(0),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(8, 5, 12, 5),
                    CornerRadius = new CornerRadius(8)
                };
                btn.Click += (_, _) =>
                {
                    SeekCurrent(timeTarget);
                    if (_playbackStatus == "paused") ResumeCurrent();
                    UpdateActiveLyricLine(timeTarget, forceScroll: true);
                };

                MiniLyricsLinesPanel.Children.Add(btn);
                var rowVis = new LyricRowVisual
                {
                    Button = btn,
                    RowGrid = grid,
                    AccentBar = accentBar,
                    Text = tb,
                    Scale = scaleTransform
                };
                ApplyLyricRowPersonalization(rowVis, "mini");
                WireLyricHoverPeek(rowVis);
                _miniLyricControls.Add(rowVis);
            }

            MiniLyricsEmptyText.Visibility = Visibility.Collapsed;
            MiniLyricsScrollView.Visibility = Visibility.Visible;
            return;
        }

        // Plain lyrics fallback from cached plain lines (works even when sidebar LyricsStage isn't loaded yet!)
        if (_plainLyricsLines.Count > 0)
        {
            foreach (var lineText in _plainLyricsLines)
            {
                if (!string.IsNullOrWhiteSpace(lineText))
                {
                    MiniLyricsLinesPanel.Children.Add(new TextBlock
                    {
                        Text = lineText,
                        FontSize = Math.Max(14.0, GetPersonalizedLyricFontSize("mini") - 2.0),
                        LineHeight = Math.Max(20.0, GetPersonalizedLyricLineHeight("mini") - 2.0),
                        FontWeight = FontWeights.SemiBold,
                        TextWrapping = TextWrapping.WrapWholeWords,
                        TextAlignment = GetPersonalizedLyricTextAlignment(),
                        HorizontalAlignment = GetPersonalizedLyricTextAlignment() == TextAlignment.Center ? HorizontalAlignment.Stretch : HorizontalAlignment.Left,
                        Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary),
                        Margin = new Thickness(6, 2, 10, 2)
                    });
                }
            }
            if (MiniLyricsLinesPanel.Children.Count > 0)
            {
                MiniLyricsEmptyText.Visibility = Visibility.Collapsed;
                MiniLyricsScrollView.Visibility = Visibility.Visible;
                return;
            }
        }

        if (_lyricsLoading)
        {
            MiniLyricsEmptyText.Text = string.Empty;
            MiniLyricsEmptyText.Visibility = Visibility.Collapsed;
            MiniLyricsScrollView.Visibility = Visibility.Collapsed;
            return;
        }

        MiniLyricsEmptyText.Text = string.IsNullOrWhiteSpace(_lyricsEmptyMessage)
            ? L10n.Get("lyrics_not_found")
            : _lyricsEmptyMessage;
        MiniLyricsEmptyText.Visibility = Visibility.Visible;
        MiniLyricsScrollView.Visibility = Visibility.Collapsed;
    }

    private void RenderMiniQueue()
    {
        MemoryHelper.ClearPanelAndReleaseImages(MiniQueueItemsPanel);

        if (_queue.Count == 0)
        {
            MiniQueueItemsPanel.Children.Add(new TextBlock
            {
                Text = L10n.Get("queue_empty"),
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary),
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(12, 24, 12, 12)
            });
            return;
        }

        var miniRows = new List<(Border Card, TranslateTransform Transform)>(_queue.Count);
        int dragIdx = -1;
        int dragSlot = -1;
        bool dragMoved = false;
        double dragStartY = 0;
        double dragStride = 50.0;
        Border? dragCard = null;

        for (int i = 0; i < _queue.Count; i++)
        {
            int idx = i;
            var track = _queue[i];
            bool isCurrent = i == _queueIndex;

            var rowGrid = new Grid { ColumnSpacing = 8 };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var activeBar = new Border
            {
                Width = 3,
                Height = 20,
                CornerRadius = new CornerRadius(1.5),
                VerticalAlignment = VerticalAlignment.Center,
                Background = GetActiveAccentBrush(),
                Opacity = isCurrent ? 1.0 : 0.0
            };

            var thumbBorder = new Border
            {
                Width = 36,
                Height = 36,
                CornerRadius = new CornerRadius(6),
                Background = GetThemeBrush(ThemeBrushKind.CardBgSecondary)
            };
            if (Uri.TryCreate(track.ThumbnailUrl, UriKind.Absolute, out var uri))
            {
                thumbBorder.Child = new Image
                {
                    Source = MemoryHelper.CreateBoundedBitmap(uri, 44),
                    Stretch = Stretch.UniformToFill
                };
            }

            var meta = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 1 };
            meta.Children.Add(new TextBlock
            {
                Text = track.Title ?? "",
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                FontWeight = FontWeights.SemiBold,
                Foreground = isCurrent
                    ? GetActiveAccentBrush(textVariant: true)
                    : GetThemeBrush(ThemeBrushKind.TextPrimary),
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            meta.Children.Add(new TextBlock
            {
                Text = track.Artist ?? "",
                FontSize = 11,
                Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary),
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            var removeBtn = new Button
            {
                Width = 24,
                Height = 24,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(6),
                Background = GetTransparentBrush(),
                BorderThickness = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = 0.65,
                Content = new FontIcon
                {
                    Glyph = "\uE711",
                    FontSize = 10,
                    Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary)
                }
            };
            ToolTipService.SetToolTip(removeBtn, L10n.Get("ctx_remove_queue"));
            removeBtn.Click += (_, _) =>
            {
                int remIdx = FindLiveQueueIndex(track, idx);
                if (remIdx >= 0) _queue.RemoveAt(remIdx);
            };

            var gripIcon = new FontIcon
            {
                Glyph = "\uE700",
                FontSize = 10,
                Opacity = 0.45,
                VerticalAlignment = VerticalAlignment.Center
            };

            Grid.SetColumn(activeBar, 0);
            Grid.SetColumn(thumbBorder, 1);
            Grid.SetColumn(meta, 2);
            Grid.SetColumn(removeBtn, 3);
            Grid.SetColumn(gripIcon, 4);
            rowGrid.Children.Add(activeBar);
            rowGrid.Children.Add(thumbBorder);
            rowGrid.Children.Add(meta);
            rowGrid.Children.Add(removeBtn);
            rowGrid.Children.Add(gripIcon);

            var translate = new TranslateTransform();
            var cardBorder = new Border
            {
                Background = isCurrent ? GetQueueHoverBrush() : GetTransparentBrush(),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(6, 5, 8, 5),
                RenderTransform = translate,
                Child = rowGrid
            };

            cardBorder.RightTapped += (_, args) =>
            {
                var flyout = BuildTrackContextFlyout(track, null);
                flyout.Items.Add(new MenuFlyoutSeparator());
                var rem = new MenuFlyoutItem
                {
                    Text = L10n.Get("ctx_remove_queue"),
                    Icon = new FontIcon { Glyph = "\uE711" }
                };
                rem.Click += (_, _) =>
                {
                    int remAt = FindLiveQueueIndex(track, idx);
                    if (remAt >= 0) _queue.RemoveAt(remAt);
                };
                flyout.Items.Add(rem);
                ShowManagedContextMenu(flyout, cardBorder, args.GetPosition(cardBorder));
                args.Handled = true;
            };

            cardBorder.PointerEntered += (_, _) =>
            {
                if (dragCard is null && idx != _queueIndex)
                    cardBorder.Background = GetQueueHoverBrush();
            };
            cardBorder.PointerExited += (_, _) =>
            {
                if (dragCard is null && idx != _queueIndex)
                    cardBorder.Background = GetTransparentBrush();
            };

            cardBorder.PointerPressed += (_, args) =>
            {
                var pt = args.GetCurrentPoint(MiniQueueItemsPanel);
                if (!pt.Properties.IsLeftButtonPressed) return;
                if (args.OriginalSource is DependencyObject dep && IsInteractiveMiniControl(dep, cardBorder))
                    return;

                dragIdx = idx;
                dragSlot = idx;
                dragMoved = false;
                dragStartY = pt.Position.Y;
                dragStride = Math.Max(44.0, cardBorder.ActualHeight + MiniQueueItemsPanel.Spacing);
                dragCard = cardBorder;
                cardBorder.CapturePointer(args.Pointer);
                args.Handled = true; // Prevent MiniPlayerOverlay window drag!
            };

            cardBorder.PointerMoved += (_, args) =>
            {
                if (dragCard != cardBorder || dragIdx < 0) return;
                double curY = args.GetCurrentPoint(MiniQueueItemsPanel).Position.Y;
                double rawDelta = curY - dragStartY;
                if (!dragMoved && Math.Abs(rawDelta) < 6.0) return;

                if (!dragMoved)
                {
                    dragMoved = true;
                    Canvas.SetZIndex(cardBorder, 100);
                    cardBorder.Background = GetQueueDragBrush();
                }

                double minDelta = -dragIdx * dragStride;
                double maxDelta = (miniRows.Count - 1 - dragIdx) * dragStride;
                double clampedDelta = Math.Clamp(rawDelta, minDelta, maxDelta);
                translate.Y = clampedDelta;

                int newSlot = Math.Clamp(
                    dragIdx + (int)Math.Round(clampedDelta / dragStride),
                    0,
                    miniRows.Count - 1);

                if (newSlot != dragSlot)
                {
                    dragSlot = newSlot;
                    for (int k = 0; k < miniRows.Count; k++)
                    {
                        if (k == dragIdx) continue;
                        double targetY = 0;
                        if (newSlot > dragIdx && k > dragIdx && k <= newSlot)
                            targetY = -dragStride;
                        else if (newSlot < dragIdx && k >= newSlot && k < dragIdx)
                            targetY = dragStride;
                        AnimateTranslateY(miniRows[k].Transform, targetY, 130);
                    }
                }
                args.Handled = true;
            };

            void FinishMiniDrag(bool isCancel)
            {
                if (dragCard != cardBorder) return;
                int from = dragIdx;
                int to = dragSlot;
                bool moved = dragMoved;

                dragCard = null;
                dragIdx = -1;
                dragSlot = -1;
                dragMoved = false;
                cardBorder.ReleasePointerCaptures();
                Canvas.SetZIndex(cardBorder, 0);

                if (!moved && !isCancel)
                {
                    int playIdx = FindLiveQueueIndex(track, idx);
                    if (playIdx >= 0)
                    {
                        _queueIndex = playIdx;
                        _ = PlayTrackAsync(_queue[playIdx], resetQueue: false);
                    }
                    return;
                }

                if (moved && !isCancel && from >= 0 && to >= 0 && from < _queue.Count && to < _queue.Count && from != to)
                {
                    _queue.Move(from, to);
                }
                else
                {
                    foreach (var r in miniRows)
                        AnimateTranslateY(r.Transform, 0, 120);
                    cardBorder.Background = idx == _queueIndex ? GetQueueHoverBrush() : GetTransparentBrush();
                }
            }

            cardBorder.PointerReleased += (_, args) => { FinishMiniDrag(false); args.Handled = true; };
            cardBorder.PointerCaptureLost += (_, _) => FinishMiniDrag(true);

            MiniQueueItemsPanel.Children.Add(cardBorder);
            miniRows.Add((cardBorder, translate));
        }
    }

    private void MiniSeekSlider_PointerPressed(object sender, PointerRoutedEventArgs e) => _isDraggingMiniSeek = true;

    private void MiniSeekSlider_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        // Cancel drag cleanly without issuing a phantom seek if capture is lost (e.g. window drag or focus change)
        _isDraggingMiniSeek = false;
    }

    private void MiniSeekSlider_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_isDraggingMiniSeek)
        {
            _isDraggingMiniSeek = false;
            double val = Math.Clamp(MiniSeekSlider.Value, 0, Math.Max(1, _durationSecs));
            SeekCurrent(val);
            SeekSlider.Value = val;
            CurrentTimeText.Text = FormatTime(val);
            MiniCurrentTimeText.Text = FormatTime(val);
            if (_syncedLines.Count > 0)
                UpdateActiveLyricLine(val, forceScroll: true);
        }
    }

    private void MiniSeekSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_initialized || _syncingMiniSlider) return;
        if (_isDraggingMiniSeek)
        {
            MiniCurrentTimeText.Text = FormatTime(e.NewValue);
        }
    }

    private void FullScreenEnterButton_Click(object sender, RoutedEventArgs e)
    {
        EnterFullScreen();
    }

    private void FsExitButton_Click(object sender, RoutedEventArgs e)
    {
        ExitFullScreen();
    }

    // ==================== SLEEP TIMER & DISCORD RICH PRESENCE ====================
    private void SleepTimerButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement anchor) return;

        var flyout = new MenuFlyout();

        void AddOption(string label, Action onClick, bool isSelected = false)
        {
            var item = new MenuFlyoutItem
            {
                Text = label,
                Icon = new FontIcon { Glyph = isSelected ? "\uE73E" : "\uE916" }
            };
            item.Click += (_, _) => onClick();
            flyout.Items.Add(item);
        }

        AddOption(L10n.Get("sleep_15"), () => StartSleepTimerMinutes(15));
        AddOption(L10n.Get("sleep_30"), () => StartSleepTimerMinutes(30));
        AddOption(L10n.Get("sleep_45"), () => StartSleepTimerMinutes(45));
        AddOption(L10n.Get("sleep_60"), () => StartSleepTimerMinutes(60));
        AddOption(L10n.Get("sleep_end_of_track"), StartSleepTimerEndOfTrack, isSelected: _sleepTimer.Mode == SleepTimerMode.EndOfTrack);

        if (_sleepTimer.IsActive)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            var cancelItem = new MenuFlyoutItem
            {
                Text = L10n.Get("sleep_cancel"),
                Icon = new FontIcon { Glyph = "\uE711" }
            };
            cancelItem.Click += (_, _) =>
            {
                _sleepTimerFadeGen++;
                _sleepTimer.Cancel();
                _lastSleepBadgeTickSec = -1;
                UpdateSleepTimerUi();
                ShowToast(L10n.Get("sleep_cancelled_toast"));
            };
            flyout.Items.Add(cancelItem);
        }

        flyout.ShowAt(anchor);
    }

    private void StartSleepTimerMinutes(int minutes)
    {
        _sleepTimerFadeGen++;
        _sleepTimer.StartMinutes(minutes, DateTime.UtcNow);
        _lastSleepBadgeTickSec = -1;
        UpdateSleepTimerUi();
        ShowToast($"{L10n.Get("sleep_set_toast")}: {minutes} min");
    }

    private void StartSleepTimerEndOfTrack()
    {
        _sleepTimerFadeGen++;
        _sleepTimer.StartEndOfTrack();
        _lastSleepBadgeTickSec = -1;
        UpdateSleepTimerUi();
        ShowToast(L10n.Get("sleep_end_track_toast"));
    }

    private void TickSleepTimer()
    {
        if (!_sleepTimer.IsActive || _sleepFadingOut) return;

        var now = DateTime.UtcNow;
        if (_sleepTimer.IsExpired(now))
        {
            _ = ExecuteSleepTimerPauseAsync();
            return;
        }

        if (_sleepTimer.Mode == SleepTimerMode.Countdown)
        {
            long remSec = (long)Math.Ceiling(_sleepTimer.GetRemaining(now).TotalSeconds);
            if (remSec != _lastSleepBadgeTickSec)
            {
                _lastSleepBadgeTickSec = remSec;
                UpdateSleepTimerUi();
            }
        }
    }

    private async Task ExecuteSleepTimerPauseAsync()
    {
        if (_sleepFadingOut) return;
        _sleepFadingOut = true;
        long fadeGen = ++_sleepTimerFadeGen;
        _userModifiedVolumeDuringSleepFade = false;
        _sleepTimer.Cancel();
        _lastSleepBadgeTickSec = -1;
        UpdateSleepTimerUi();

        double originalVolume = _volume;
        bool originalMuted = _isMuted;
        try
        {
            // Gentle 1.4-second volume fade-out before pausing so it feels calm at night
            if (_playbackStatus == "playing" && !originalMuted && originalVolume > 4)
            {
                const int steps = 7;
                for (int i = steps - 1; i >= 1; i--)
                {
                    if (fadeGen != _sleepTimerFadeGen || _isWindowClosed || _playbackStatus != "playing")
                        return;
                    double stepVol = originalVolume * (i / (double)steps);
                    if (_usePremiumWebAudio) _ = _premiumWindow?.ApplyVolumeAsync(stepVol, false);
                    else CoreBridge.SetVolume((float)(stepVol / 100.0));
                    await Task.Delay(200);
                }
            }

            if (fadeGen != _sleepTimerFadeGen || _isWindowClosed)
                return;

            PauseCurrent();

            // Restore original volume cleanly after pausing unless the user adjusted volume during fade
            if (!_userModifiedVolumeDuringSleepFade)
            {
                if (_usePremiumWebAudio) _ = _premiumWindow?.ApplyVolumeAsync(originalVolume, originalMuted);
                else CoreBridge.SetVolume(originalMuted ? 0f : (float)(originalVolume / 100.0));
            }

            ShowToast(L10n.Get("sleep_finished_toast"));
        }
        catch { }
        finally
        {
            _sleepFadingOut = false;
        }
    }

    private void UpdateSleepTimerUi()
    {
        bool active = _sleepTimer.IsActive;
        string badge = _sleepTimer.Mode switch
        {
            SleepTimerMode.Countdown => SleepTimerState.FormatBadge(_sleepTimer.GetRemaining(DateTime.UtcNow)),
            SleepTimerMode.EndOfTrack => "1♪",
            _ => string.Empty
        };

        var accentBrush = GetActiveAccentBrush(textVariant: true);
        var secondaryBrush = GetThemeBrush(ThemeBrushKind.TextSecondary);

        SleepTimerIcon.Foreground = active ? accentBrush : secondaryBrush;
        SleepTimerBadgeText.Text = badge;
        SleepTimerBadgeText.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        SyncBottomBarSleepTimer();

        string tip = active
            ? $"{L10n.Get("sleep_timer")} ({(_sleepTimer.Mode == SleepTimerMode.EndOfTrack ? L10n.Get("sleep_end_of_track") : badge)})"
            : L10n.Get("sleep_timer");
        ToolTipService.SetToolTip(SleepTimerButton, tip);

        if (_fullScreenLoaded)
        {
            FsSleepTimerIcon.Foreground = active ? GetFsAccentBrush() : FsPrimaryBrush;
            FsSleepTimerBadgeText.Text = badge;
            FsSleepTimerBadgeText.Foreground = active ? GetFsAccentBrush() : FsPrimaryBrush;
            FsSleepTimerBadgeText.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            ToolTipService.SetToolTip(FsSleepTimerButton, tip);
        }
        SyncPollTimerState();
    }

    private void SyncDiscordPresence(bool force = false)
    {
        if (!_discordRpc.IsEnabled) return;
        var track = _currentTrack;
        if (track is null || _playbackStatus == "stopped")
        {
            _discordRpc.UpdatePresence(null, null, null, null, null, false, 0, 0, force: force);
            return;
        }

        string? album = track.Album;
        if (string.IsNullOrWhiteSpace(album) && _resolvedTrackAlbums.TryGetValue(track.VideoId, out var resolved))
            album = resolved.Title;

        string coverUrl = !string.IsNullOrEmpty(track.HighResThumbnailUrl)
            ? track.HighResThumbnailUrl
            : track.ThumbnailUrl;

        bool isPlaying = _playbackStatus == "playing";
        double pos = Math.Max(0, SeekSlider.Value);
        _discordRpc.UpdatePresence(
            track.VideoId,
            track.Title,
            track.Artist,
            album,
            coverUrl,
            isPlaying,
            pos,
            _durationSecs,
            force: force);
    }

    private bool IsTypingInTextInput()
    {
        if (Content?.XamlRoot is null) return false;
        var focused = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(Content.XamlRoot) as DependencyObject;
        while (focused is not null)
        {
            if (focused is TextBox or PasswordBox or RichEditBox or AutoSuggestBox)
                return true;
            focused = VisualTreeHelper.GetParent(focused);
        }
        return false;
    }

    private static bool IsCtrlPressed()
    {
        var state = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control);
        return (state & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;
    }

    private static bool IsAltPressed()
    {
        var state = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Menu);
        return (state & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;
    }

    private void RootGrid_GlobalPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_dialogOpen || _isFullScreen || _isMiniPlayer) return;
        try
        {
            var props = e.GetCurrentPoint(RootGrid).Properties;
            if (props.IsXButton1Pressed && _navHistory.CanGoBack)
            {
                e.Handled = true;
                NavigateBack();
            }
        }
        catch { }
    }

    private void RootGrid_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape)
        {
            if (_isFullScreen)
            {
                e.Handled = true;
                ExitFullScreen();
                return;
            }
            if (_isMiniPlayer)
            {
                e.Handled = true;
                ExitMiniPlayer();
                return;
            }
        }

        if (e.Key == Windows.System.VirtualKey.F11)
        {
            e.Handled = true;
            if (_isFullScreen) ExitFullScreen();
            else EnterFullScreen();
            return;
        }

        if (_dialogOpen) return;

        // Alt + Left Arrow or Browser Back key navigates back one exact step in history!
        if (!_isFullScreen && !_isMiniPlayer && _navHistory.CanGoBack
            && (e.Key == Windows.System.VirtualKey.GoBack || (IsAltPressed() && e.Key == Windows.System.VirtualKey.Left)))
        {
            e.Handled = true;
            NavigateBack();
            return;
        }

        bool ctrl = IsCtrlPressed();
        if (ctrl)
        {
            if (e.Key == Windows.System.VirtualKey.F)
            {
                e.Handled = true;
                if (_isFullScreen) ExitFullScreen();
                if (_isMiniPlayer) ExitMiniPlayer();
                if (_isCompactMode && _compactShowPlayer)
                {
                    _compactShowPlayer = false;
                    ApplyResponsiveLayout(_windowWidth);
                }
                SearchBox.Focus(FocusState.Programmatic);
                return;
            }
            if (e.Key == Windows.System.VirtualKey.Left)
            {
                e.Handled = true;
                PlayPrevTrack();
                return;
            }
            if (e.Key == Windows.System.VirtualKey.Right)
            {
                e.Handled = true;
                PlayNextTrack();
                return;
            }
        }

        if (IsTypingInTextInput()) return;

        if (e.Key == Windows.System.VirtualKey.Space && !ctrl)
        {
            e.Handled = true;
            PlayPauseButton_Click(PlayPauseButton, new RoutedEventArgs());
        }
        else if (e.Key == Windows.System.VirtualKey.M && !ctrl)
        {
            e.Handled = true;
            MuteButton_Click(MuteButton, new RoutedEventArgs());
        }
    }

    private void EnterFullScreen()
    {
        if (_isFullScreen) return;
        if (_isMiniPlayer) ExitMiniPlayer();
        EnsureFullScreenLoaded();
        _isFullScreen = true;
        try
        {
            AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
        }
        catch { }

        // Hide the underlying app chrome so Full Screen has its own dedicated canvas
        // and mouse-wheel scrolling ONLY scrolls Full Screen Lyrics or Queue!
        TopTitleBarGrid.Visibility = Visibility.Collapsed;
        LeftSidebarGrid.Visibility = Visibility.Collapsed;
        SidebarSplitter.Visibility = Visibility.Collapsed;
        RightWorkspaceGrid.Visibility = Visibility.Collapsed;
        if (_bottomBarLoaded && _bottomBarView is not null)
        {
            _bottomBarView.Visibility = Visibility.Collapsed;
            _bottomBarView.BottomPlayerBarBorder.Visibility = Visibility.Collapsed;
        }
        if (_compactPlayerBarLoaded && CompactPlayerBar is not null)
            CompactPlayerBar.Visibility = Visibility.Collapsed;

        UpdateTitleBarPassthroughRegions();
        SyncFullScreenState();
        ApplyFullScreenSidePanel();
        ApplyPersonalizationBackdrop();
        if ((_personalization.DynamicAlbumAmbient || _personalization.AmbientCoverGlow)
            && _currentTrack is not null
            && _cachedCoverPixels is null)
        {
            EnsureCoverPixelsLoadedForAmbient();
        }
        ApplyPersonalizationAmbientGlow();
        ApplyCoverStyleVisuals();

        FullScreenOverlay.Visibility = Visibility.Visible;
        AnimateOpacity(FullScreenOverlay, 1.0, 220);
        DispatcherQueue.TryEnqueue(() =>
        {
            _wheelRouter?.AttachToWindowTree();
            FsExitButton.Focus(FocusState.Programmatic);
        });
    }

    private void ExitFullScreen()
    {
        if (!_isFullScreen) return;
        _isFullScreen = false;
        try
        {
            AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
        }
        catch { }

        FullScreenOverlay.Visibility = Visibility.Collapsed;
        FullScreenOverlay.Opacity = 0;
        // Release Fullscreen backdrop & queue textures immediately on exit
        FsCoverImage.Source = null;
        FsBackdropImage.Source = null;
        FsCoverGlowImage.Source = null;
        MemoryHelper.ClearPanelAndReleaseImages(FsQueueItemsPanel);
        FsLyricsLinesPanel.Children.Clear();
        _fsLyricControls.Clear();
        MemoryHelper.TrimMemory(aggressive: false);

        TopTitleBarGrid.Visibility = Visibility.Visible;
        ApplyResponsiveLayout(_windowWidth);

        DispatcherQueue.TryEnqueue(() =>
        {
            _wheelRouter?.AttachToWindowTree();
            UpdateTitleBarPassthroughRegions();
        });
    }

    private void FsLyricsToggleButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_hasCurrentTrackLyrics)
        {
            FsLyricsToggleButton.IsChecked = false;
            return;
        }
        _fsSideMode = FsLyricsToggleButton.IsChecked == true ? "lyrics" : "none";
        FsQueueToggleButton.IsChecked = false;
        ApplyFullScreenSidePanel();
    }

    private void FsQueueToggleButton_Click(object sender, RoutedEventArgs e)
    {
        _fsSideMode = FsQueueToggleButton.IsChecked == true ? "queue" : "none";
        FsLyricsToggleButton.IsChecked = false;
        ApplyFullScreenSidePanel();
    }

    private void UpdateFullScreenCoverSize()
    {
        bool hasSide = _fsSideMode == "lyrics" || _fsSideMode == "queue";
        double availW = RootGrid.ActualWidth > 100 ? RootGrid.ActualWidth : 1280.0;
        double availH = RootGrid.ActualHeight > 100 ? RootGrid.ActualHeight : 800.0;

        bool compactFs = availH < 780.0;
        FsContentRoot.Padding = compactFs ? new Thickness(24, 14, 24, 18) : new Thickness(36, 24, 36, 28);
        FsContentRoot.RowSpacing = compactFs ? 10 : 20;
        FsCoverMetaStack.Spacing = compactFs ? 10 : 20;

        double maxByH = Math.Max(180.0, availH - (compactFs ? 330.0 : 390.0));
        double coverDim = hasSide
            ? Math.Clamp(Math.Min(maxByH, availW * 0.36), 180.0, 480.0)
            : Math.Clamp(Math.Min(maxByH, availW * 0.44), 180.0, 560.0);

        FsCoverHost.Width = coverDim;
        FsCoverHost.Height = coverDim;
        FsCoverGlowCanvas.Width = coverDim;
        FsCoverGlowCanvas.Height = coverDim;
        double fsGlowPad = AlbumGlowGenerator.ComputeCoverBloomPad(coverDim);
        Canvas.SetLeft(FsCoverGlowImage, -fsGlowPad);
        Canvas.SetTop(FsCoverGlowImage, -fsGlowPad);
        FsCoverGlowImage.Width = coverDim + fsGlowPad * 2.0;
        FsCoverGlowImage.Height = coverDim + fsGlowPad * 2.0;
        FsCoverBorder.Width = coverDim;
        FsCoverBorder.Height = coverDim;
        ApplyCoverStyleVisuals();
    }

    private void ApplyFullScreenSidePanel()
    {
        if (!_hasCurrentTrackLyrics && _fsSideMode == "lyrics")
            _fsSideMode = "none";

        FsLyricsToggleButton.Visibility = _hasCurrentTrackLyrics ? Visibility.Visible : Visibility.Collapsed;
        bool showLyrics = _fsSideMode == "lyrics" && _hasCurrentTrackLyrics;
        bool showQueue = _fsSideMode == "queue";
        bool hasSide = showLyrics || showQueue;

        FsLyricsToggleButton.IsChecked = showLyrics;
        FsQueueToggleButton.IsChecked = showQueue;

        FsSidePanelColumn.Width = hasSide
            ? new GridLength(1.05, GridUnitType.Star)
            : new GridLength(0);
        FsSidePanelHost.Visibility = hasSide ? Visibility.Visible : Visibility.Collapsed;
        FsLyricsContainer.Visibility = showLyrics ? Visibility.Visible : Visibility.Collapsed;
        FsQueueContainer.Visibility = showQueue ? Visibility.Visible : Visibility.Collapsed;

        UpdateFullScreenCoverSize();

        if (showLyrics)
        {
            RenderFullScreenLyrics();
            if (_syncedLines.Count > 0)
            {
                UpdateActiveLyricLine(GetCurrentLyricPositionSecs(), forceScroll: true);
            }
        }
        else if (showQueue)
        {
            RenderFullScreenQueue();
        }
    }

    private void SyncFullScreenState()
    {
        var track = _currentTrack;
        FsLyricsToggleButton.Visibility = _hasCurrentTrackLyrics ? Visibility.Visible : Visibility.Collapsed;
        FsTitleText.Text = track?.Title ?? L10n.Get("not_playing");
        PopulateTrackAlbumHost(FsAlbumHost, track, isFullScreen: true);

        FsArtistsPanel.Children.Clear();
        if (track is not null)
        {
            var artists = GetArtistLinks(track);
            var bodyStyle = (Style)Application.Current.Resources["SubtitleTextBlockStyle"];
            for (int i = 0; i < artists.Count; i++)
            {
                if (i > 0)
                {
                    FsArtistsPanel.Children.Add(new TextBlock
                    {
                        Text = ",",
                        Margin = new Thickness(0, 0, 4, 0),
                        Style = bodyStyle,
                        Foreground = FsSecondaryBrush,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                }
                var (name, bid) = artists[i];
                FsArtistsPanel.Children.Add(BuildInteractiveMetaLink(
                    name,
                    () =>
                    {
                        ExitFullScreen();
                        _ = OpenArtistAsync(bid, name);
                    },
                    style: bodyStyle,
                    restForeground: FsSecondaryBrush,
                    hoverForeground: FsPrimaryBrush));
            }

            var coverUrl = !string.IsNullOrEmpty(track.HighResThumbnailUrl)
                ? track.HighResThumbnailUrl
                : track.ThumbnailUrl;
            if (Uri.TryCreate(coverUrl, UriKind.Absolute, out var uri))
            {
                var bmp = MemoryHelper.CreateBoundedBitmap(uri, 480);
                FsCoverImage.Source = bmp;
                FsBackdropImage.Source = _cachedAmbientBitmap ?? (ImageSource)bmp;
                FsCoverPlaceholder.Visibility = Visibility.Collapsed;
            }
            else
            {
                FsCoverImage.Source = null;
                FsBackdropImage.Source = null;
                FsCoverPlaceholder.Visibility = Visibility.Visible;
            }
        }
        else
        {
            FsCoverImage.Source = null;
            FsBackdropImage.Source = null;
            FsCoverPlaceholder.Visibility = Visibility.Visible;
        }

        _syncingFsSliders = true;
        FsSeekSlider.Maximum = Math.Max(1, _durationSecs);
        FsSeekSlider.Value = Math.Clamp(SeekSlider.Value, 0, Math.Max(1, _durationSecs));
        FsCurrentTimeText.Text = CurrentTimeText.Text;
        FsTotalTimeText.Text = TotalTimeText.Text;
        FsVolumeSlider.Value = _volume;
        FsVolumeIcon.Glyph = _isMuted ? "\uE74F" : "\uE767";
        FsShuffleButton.IsChecked = _shuffle;
        FsRepeatButton.IsChecked = _repeatMode != 0;
        FsRepeatIcon.Glyph = _repeatMode == 2 ? "\uE8ED" : "\uE8EE";
        _syncingFsSliders = false;

        UpdateLikeButtonState();
        UpdateTransportUi(_playbackStatus, _currentQualityLabel, null);

        if (_isFullScreen && _fsSideMode == "lyrics")
            RenderFullScreenLyrics();
        else if (_isFullScreen && _fsSideMode == "queue")
            RenderFullScreenQueue();
    }

    private void RenderFullScreenLyrics()
    {
        FsLyricsLinesPanel.Children.Clear();
        _fsLyricControls.Clear();

        if (_syncedLines.Count > 0)
        {
            foreach (var line in _syncedLines)
            {
                var timeTarget = line.TimeSecs;
                var grid = new Grid { ColumnSpacing = 14 };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var accentBar = new Border
                {
                    Width = 4,
                    CornerRadius = new CornerRadius(2),
                    Background = GetFsAccentBrush(),
                    VerticalAlignment = VerticalAlignment.Stretch,
                    Margin = new Thickness(0, 4, 0, 4),
                    Opacity = 0.0
                };
                var scaleTransform = new ScaleTransform { ScaleX = 0.88, ScaleY = 0.88 };
                var tb = new TextBlock
                {
                    Text = line.Text,
                    FontSize = GetPersonalizedLyricFontSize("fullscreen"),
                    FontWeight = FontWeights.Bold,
                    Foreground = FsPrimaryBrush,
                    TextWrapping = TextWrapping.WrapWholeWords,
                    LineHeight = GetPersonalizedLyricLineHeight("fullscreen"),
                    Opacity = 0.45,
                    RenderTransform = scaleTransform,
                    RenderTransformOrigin = GetPersonalizedLyricOrigin()
                };
                Grid.SetColumn(accentBar, 0);
                Grid.SetColumn(tb, 1);
                grid.Children.Add(accentBar);
                grid.Children.Add(tb);

                var btn = new Button
                {
                    Content = grid,
                    Background = GetTransparentBrush(),
                    BorderThickness = new Thickness(0),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(12, 8, 22, 8),
                    CornerRadius = new CornerRadius(10)
                };
                btn.Click += (_, _) =>
                {
                    SeekCurrent(timeTarget);
                    if (_playbackStatus == "paused") ResumeCurrent();
                    UpdateActiveLyricLine(timeTarget, forceScroll: true);
                };

                FsLyricsLinesPanel.Children.Add(btn);
                var fsRow = new LyricRowVisual
                {
                    Button = btn,
                    RowGrid = grid,
                    AccentBar = accentBar,
                    Text = tb,
                    Scale = scaleTransform
                };
                ApplyLyricRowPersonalization(fsRow, "fullscreen");
                WireLyricHoverPeek(fsRow);
                _fsLyricControls.Add(fsRow);
            }

            FsLyricsEmptyText.Visibility = Visibility.Collapsed;
            FsLyricsScrollView.Visibility = Visibility.Visible;
            return;
        }

        // Plain lyrics fallback from cached plain lines (works even when sidebar LyricsStage isn't loaded yet!)
        if (_plainLyricsLines.Count > 0)
        {
            foreach (var lineText in _plainLyricsLines)
            {
                if (!string.IsNullOrWhiteSpace(lineText))
                {
                    FsLyricsLinesPanel.Children.Add(new TextBlock
                    {
                        Text = lineText,
                        FontSize = Math.Max(20.0, GetPersonalizedLyricFontSize("fullscreen") - 4.0),
                        LineHeight = Math.Max(28.0, GetPersonalizedLyricLineHeight("fullscreen") - 4.0),
                        FontWeight = FontWeights.SemiBold,
                        TextWrapping = TextWrapping.Wrap,
                        TextAlignment = GetPersonalizedLyricTextAlignment(),
                        HorizontalAlignment = GetPersonalizedLyricTextAlignment() == TextAlignment.Center ? HorizontalAlignment.Stretch : HorizontalAlignment.Left,
                        Foreground = FsSecondaryBrush,
                        Margin = new Thickness(8, 4, 8, 4)
                    });
                }
            }
            if (FsLyricsLinesPanel.Children.Count > 0)
            {
                FsLyricsEmptyText.Visibility = Visibility.Collapsed;
                FsLyricsScrollView.Visibility = Visibility.Visible;
                return;
            }
        }

        if (_lyricsLoading)
        {
            FsLyricsEmptyText.Text = string.Empty;
            FsLyricsEmptyText.Visibility = Visibility.Collapsed;
            FsLyricsScrollView.Visibility = Visibility.Collapsed;
            return;
        }

        FsLyricsEmptyText.Text = string.IsNullOrWhiteSpace(_lyricsEmptyMessage)
            ? L10n.Get("lyrics_not_found")
            : _lyricsEmptyMessage;
        FsLyricsEmptyText.Visibility = Visibility.Visible;
        FsLyricsScrollView.Visibility = Visibility.Collapsed;
    }

    private void RenderFullScreenQueue()
    {
        MemoryHelper.ClearPanelAndReleaseImages(FsQueueItemsPanel);
        _fsQueueRows.Clear();
        _fsDragIndex = -1;
        _fsDragCurrentSlot = -1;
        _fsDragMoved = false;
        _fsDragElement = null;

        FsQueueHeaderText.Text = _queue.Count > 0
            ? $"{L10n.Get("up_next")} ({_queue.Count})"
            : L10n.Get("up_next");

        var fsDragBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(64, 255, 255, 255));

        for (int i = 0; i < _queue.Count; i++)
        {
            int idx = i;
            var track = _queue[i];
            bool isCurrent = i == _queueIndex;

            var rowGrid = new Grid { ColumnSpacing = 12, HorizontalAlignment = HorizontalAlignment.Stretch };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var activeBar = new Border
            {
                Width = 3,
                Height = 26,
                CornerRadius = new CornerRadius(1.5),
                VerticalAlignment = VerticalAlignment.Center,
                Background = GetFsAccentBrush(),
                Opacity = isCurrent ? 1.0 : 0.0
            };

            var thumbBorder = new Border
            {
                Width = 46,
                Height = 46,
                CornerRadius = new CornerRadius(6),
                Background = FsCardFillBrush
            };
            if (Uri.TryCreate(track.ThumbnailUrl, UriKind.Absolute, out var uri))
            {
                thumbBorder.Child = new Image
                {
                    Source = MemoryHelper.CreateBoundedBitmap(uri, 52),
                    Stretch = Stretch.UniformToFill
                };
            }

            var titleTb = new TextBlock
            {
                Text = track.Title ?? "",
                Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
                Foreground = isCurrent ? GetFsAccentBrush() : FsPrimaryBrush,
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis
            };

            var meta = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
            meta.Children.Add(titleTb);
            meta.Children.Add(new TextBlock
            {
                Text = track.Artist ?? "",
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = FsSecondaryBrush,
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            var durTb = new TextBlock
            {
                Text = track.DurationText ?? "",
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = FsTertiaryBrush,
                VerticalAlignment = VerticalAlignment.Center
            };

            var gripIcon = new FontIcon
            {
                Glyph = "\uE700",
                FontSize = 12,
                Foreground = FsSecondaryBrush,
                Opacity = 0.55,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 0, 0)
            };

            Grid.SetColumn(activeBar, 0);
            Grid.SetColumn(thumbBorder, 1);
            Grid.SetColumn(meta, 2);
            Grid.SetColumn(durTb, 3);
            Grid.SetColumn(gripIcon, 4);
            rowGrid.Children.Add(activeBar);
            rowGrid.Children.Add(thumbBorder);
            rowGrid.Children.Add(meta);
            rowGrid.Children.Add(durTb);
            rowGrid.Children.Add(gripIcon);

            var translate = new TranslateTransform();
            var cardBorder = new Border
            {
                Background = isCurrent ? FsSubtleFillBrush : GetTransparentBrush(),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(8, 8, 12, 8),
                RenderTransform = translate,
                Child = rowGrid
            };

            // Lazy right-click menu with Remove from Queue
            cardBorder.RightTapped += (_, args) =>
            {
                var flyout = BuildTrackContextFlyout(track, null);
                flyout.Items.Add(new MenuFlyoutSeparator());
                var rem = new MenuFlyoutItem
                {
                    Text = L10n.Get("ctx_remove_queue"),
                    Icon = new FontIcon { Glyph = "\uE711" }
                };
                rem.Click += (_, _) =>
                {
                    int removeAt = FindLiveQueueIndex(track, idx);
                    if (removeAt >= 0) _queue.RemoveAt(removeAt);
                };
                flyout.Items.Add(rem);
                ShowManagedContextMenu(flyout, cardBorder, args.GetPosition(cardBorder));
                args.Handled = true;
            };

            cardBorder.PointerEntered += (_, _) =>
            {
                if (_fsDragElement is null && idx != _queueIndex)
                    cardBorder.Background = FsSubtleFillBrush;
            };
            cardBorder.PointerExited += (_, _) =>
            {
                if (_fsDragElement is null && idx != _queueIndex)
                    cardBorder.Background = GetTransparentBrush();
            };

            // Smooth in-place vertical drag-and-drop reorder inside Full Screen Queue!
            cardBorder.PointerPressed += (_, args) =>
            {
                var pt = args.GetCurrentPoint(FsQueueItemsPanel);
                if (!pt.Properties.IsLeftButtonPressed) return;

                _fsDragIndex = idx;
                _fsDragCurrentSlot = idx;
                _fsDragMoved = false;
                _fsDragStartY = pt.Position.Y;
                _fsDragRowStride = Math.Max(54.0, cardBorder.ActualHeight + FsQueueItemsPanel.Spacing);
                _fsDragElement = cardBorder;
                cardBorder.CapturePointer(args.Pointer);
            };

            cardBorder.PointerMoved += (_, args) =>
            {
                if (_fsDragElement != cardBorder || _fsDragIndex < 0) return;

                double curY = args.GetCurrentPoint(FsQueueItemsPanel).Position.Y;
                double rawDelta = curY - _fsDragStartY;

                if (!_fsDragMoved && Math.Abs(rawDelta) < 6.0) return;
                if (!_fsDragMoved)
                {
                    _fsDragMoved = true;
                    Canvas.SetZIndex(cardBorder, 100);
                    cardBorder.Background = fsDragBrush;
                }

                double minDelta = -_fsDragIndex * _fsDragRowStride;
                double maxDelta = (_fsQueueRows.Count - 1 - _fsDragIndex) * _fsDragRowStride;
                double clampedDelta = Math.Clamp(rawDelta, minDelta, maxDelta);
                translate.Y = clampedDelta;

                int newSlot = Math.Clamp(
                    _fsDragIndex + (int)Math.Round(clampedDelta / _fsDragRowStride),
                    0,
                    _fsQueueRows.Count - 1);

                if (newSlot != _fsDragCurrentSlot)
                {
                    _fsDragCurrentSlot = newSlot;
                    for (int k = 0; k < _fsQueueRows.Count; k++)
                    {
                        if (k == _fsDragIndex) continue;
                        double targetY = 0;
                        if (newSlot > _fsDragIndex && k > _fsDragIndex && k <= newSlot)
                            targetY = -_fsDragRowStride;
                        else if (newSlot < _fsDragIndex && k >= newSlot && k < _fsDragIndex)
                            targetY = _fsDragRowStride;
                        AnimateTranslateY(_fsQueueRows[k].Transform, targetY, 130);
                    }
                }
            };

            void FinishFsPointerInteraction(bool isCancel)
            {
                if (_fsDragElement != cardBorder) return;
                int from = _fsDragIndex;
                int to = _fsDragCurrentSlot;
                bool moved = _fsDragMoved;

                _fsDragElement = null;
                _fsDragIndex = -1;
                _fsDragCurrentSlot = -1;
                _fsDragMoved = false;
                cardBorder.ReleasePointerCaptures();
                Canvas.SetZIndex(cardBorder, 0);

                if (!moved && !isCancel)
                {
                    var playIdx = FindLiveQueueIndex(track, idx);
                    if (playIdx >= 0)
                    {
                        _currentTrack = _queue[playIdx];
                        _currentQualityLabel = string.Empty;
                        UpdateRenderedTrackRowsNowPlaying();
                        _queueIndex = playIdx;
                        UpdateQueueActiveHighlight();
                        _ = PlayTrackAsync(_queue[playIdx], resetQueue: false);
                    }
                    return;
                }

                if (moved && !isCancel && from >= 0 && to >= 0 && from < _queue.Count && to < _queue.Count && from != to)
                {
                    _queue.Move(from, to);
                }
                else
                {
                    for (int k = 0; k < _fsQueueRows.Count; k++)
                    {
                        AnimateTranslateY(_fsQueueRows[k].Transform, 0, 120);
                        _fsQueueRows[k].Card.Background = k == _queueIndex ? FsSubtleFillBrush : GetTransparentBrush();
                    }
                }
            }

            cardBorder.PointerReleased += (_, _) => FinishFsPointerInteraction(isCancel: false);
            cardBorder.PointerCanceled += (_, _) => FinishFsPointerInteraction(isCancel: true);
            cardBorder.PointerCaptureLost += (_, _) => FinishFsPointerInteraction(isCancel: true);

            _fsQueueRows.Add(new QueueRowVisual(track, cardBorder, activeBar, titleTb, translate));
            FsQueueItemsPanel.Children.Add(cardBorder);
        }
    }

    private void FsSeekSlider_PointerPressed(object sender, PointerRoutedEventArgs e) => _isDraggingFsSeek = true;

    private void FsSeekSlider_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => _isDraggingFsSeek = false;

    private void FsSeekSlider_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_isDraggingFsSeek)
        {
            _isDraggingFsSeek = false;
            double val = Math.Clamp(FsSeekSlider.Value, 0, Math.Max(1, _durationSecs));
            SeekCurrent(val);
            if (_syncedLines.Count > 0)
                UpdateActiveLyricLine(val, forceScroll: true);
        }
    }

    private void FsSeekSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_initialized || _syncingFsSliders) return;
        if (_isDraggingFsSeek)
        {
            FsCurrentTimeText.Text = FormatTime(e.NewValue);
            if (_syncedLines.Count > 0)
                UpdateActiveLyricLine(e.NewValue, forceScroll: true);
        }
    }

    private void FsVolumeSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_initialized || _syncingFsSliders) return;
        VolumeSlider.Value = e.NewValue;
    }

    // ==================== PLAYER COVER CLICK -> 2-COLUMN SONG DETAILS MODAL ====================
    private void CoverBorder_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (_currentTrack is null) return;
        AnimateCoverHoverScale(1.02);
    }

    private void CoverBorder_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        AnimateCoverHoverScale(1.0);
    }

    private void AnimateCoverHoverScale(double toScale)
    {
        try
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var dur = new Duration(TimeSpan.FromMilliseconds(160));
            var sb = new Storyboard();

            var sx = new DoubleAnimation { To = toScale, Duration = dur, EasingFunction = ease };
            Storyboard.SetTarget(sx, CoverTransform);
            Storyboard.SetTargetProperty(sx, "ScaleX");
            sb.Children.Add(sx);

            var sy = new DoubleAnimation { To = toScale, Duration = dur, EasingFunction = ease };
            Storyboard.SetTarget(sy, CoverTransform);
            Storyboard.SetTargetProperty(sy, "ScaleY");
            sb.Children.Add(sy);

            sb.Begin();
        }
        catch { }
    }

    private void CoverBorder_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (_currentTrack is null) return;
        _ = ShowTrackInfoDialogAsync(_currentTrack);
    }

    private async Task ShowTrackInfoDialogAsync(TrackDto track)
    {
        if (_dialogOpen || Content?.XamlRoot is null) return;
        _dialogOpen = true;
        try
        {
            var dialog = new ContentDialog
            {
                Title = L10n.Get("track_info_title"),
                CloseButtonText = L10n.Get("close"),
                DefaultButton = ContentDialogButton.Close,
                RequestedTheme = EffectiveElementTheme,
                XamlRoot = Content.XamlRoot
            };
            dialog.Resources["ContentDialogMaxWidth"] = 660.0;

            bool compactDialog = _windowWidth < 700;
            double artSize = compactDialog ? 168.0 : 220.0;

            var artBorder = new Border
            {
                Width = artSize,
                Height = artSize,
                CornerRadius = new CornerRadius(12),
                VerticalAlignment = VerticalAlignment.Top,
                HorizontalAlignment = HorizontalAlignment.Center,
                Background = GetThemeBrush(ThemeBrushKind.CardBgSecondary),
                BorderBrush = GetThemeBrush(ThemeBrushKind.CardStroke),
                BorderThickness = new Thickness(1)
            };
            var artUrl = !string.IsNullOrEmpty(track.HighResThumbnailUrl)
                ? track.HighResThumbnailUrl
                : track.ThumbnailUrl;
            if (Uri.TryCreate(artUrl, UriKind.Absolute, out var artUri))
            {
                artBorder.Child = new Image { Source = MemoryHelper.CreateBoundedBitmap(artUri, 240), Stretch = Stretch.UniformToFill };
            }
            else
            {
                artBorder.Child = new FontIcon
                {
                    Glyph = "\uEC4F",
                    FontSize = 56,
                    Foreground = GetThemeBrush(ThemeBrushKind.TextTertiary),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }

            var detailsStack = new StackPanel { Spacing = 10, VerticalAlignment = VerticalAlignment.Center };

            // Title + Explicit pill
            var titleStack = new StackPanel { Spacing = 4 };
            titleStack.Children.Add(new TextBlock
            {
                Text = track.Title,
                Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"],
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 3
            });
            if (track.IsExplicit)
            {
                titleStack.Children.Add(new Border
                {
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Background = GetThemeBrush(ThemeBrushKind.SubtleFillSecondary),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6, 2, 6, 2),
                    Child = new TextBlock
                    {
                        Text = L10n.Get("explicit_label"),
                        Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                        Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary)
                    }
                });
            }
            detailsStack.Children.Add(titleStack);

            Grid BuildInfoRowWithContent(string glyph, string label, UIElement valueElement)
            {
                var row = new Grid { ColumnSpacing = 10 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var icon = new FontIcon
                {
                    Glyph = glyph,
                    FontSize = 14,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 2, 0, 0),
                    Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary)
                };
                var textCol = new StackPanel { Spacing = 2 };
                textCol.Children.Add(new TextBlock
                {
                    Text = label,
                    Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                    Foreground = GetThemeBrush(ThemeBrushKind.TextTertiary)
                });
                textCol.Children.Add(valueElement);

                Grid.SetColumn(icon, 0);
                Grid.SetColumn(textCol, 1);
                row.Children.Add(icon);
                row.Children.Add(textCol);
                return row;
            }

            var bodyStyle = (Style)Application.Current.Resources["BodyTextBlockStyle"];
            var secondaryBrush = GetThemeBrush(ThemeBrushKind.TextSecondary);

            // Individual clickable Artist links (supports 1, 2, 3+ collaborating artists with clean line wrapping)
            var modalArtists = GetArtistLinks(track);
            if (modalArtists.Count > 0)
            {
                var artistsWrap = new FlowWrapPanel { CenterLines = false, LineSpacing = 3 };
                for (int i = 0; i < modalArtists.Count; i++)
                {
                    if (i > 0)
                    {
                        artistsWrap.Children.Add(new TextBlock
                        {
                            Text = ",",
                            Margin = new Thickness(0, 0, 4, 0),
                            Style = bodyStyle,
                            Foreground = secondaryBrush,
                            VerticalAlignment = VerticalAlignment.Center
                        });
                    }
                    var (aName, aBid) = modalArtists[i];
                    artistsWrap.Children.Add(BuildInteractiveMetaLink(
                        aName,
                        () =>
                        {
                            dialog.Hide();
                            _ = OpenArtistAsync(aBid, aName);
                        },
                        style: bodyStyle));
                }
                detailsStack.Children.Add(BuildInfoRowWithContent("\uE77B", L10n.Get("info_artist"), artistsWrap));
            }

            // Clickable Album row (resolves album title & ID automatically if not attached to the track yet!)
            var albumValueHost = new Grid();
            if (!string.IsNullOrWhiteSpace(track.Album))
            {
                var albumLink = BuildInteractiveMetaLink(
                    track.Album,
                    () =>
                    {
                        dialog.Hide();
                        _ = GoToAlbumAsync(track);
                    },
                    style: bodyStyle);
                albumLink.TextWrapping = TextWrapping.Wrap;
                albumLink.MaxLines = 2;
                albumValueHost.Children.Add(albumLink);
            }
            else
            {
                var loadingAlbumText = new TextBlock
                {
                    Text = "…",
                    Style = bodyStyle,
                    Foreground = secondaryBrush
                };
                albumValueHost.Children.Add(loadingAlbumText);

                // Resolve album metadata asynchronously while the modal is open
                _ = Task.Run(async () =>
                {
                    try
                    {
                        string? albId = track.AlbumBrowseId;
                        if (string.IsNullOrEmpty(albId))
                        {
                            var (resolvedId, _) = await CoreBridge.ResolveAlbumBrowseIdAsync(
                                track.VideoId, track.Title, track.Artist, track.Album);
                            albId = resolvedId;
                        }
                        if (string.IsNullOrEmpty(albId))
                        {
                            DispatcherQueue.TryEnqueue(() => loadingAlbumText.Text = "—");
                            return;
                        }

                        var (col, _) = await CoreBridge.GetCollectionAsync(albId);
                        string albTitle = !string.IsNullOrWhiteSpace(col?.Title) ? col!.Title : L10n.Get("album_label");
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            albumValueHost.Children.Clear();
                            var link = BuildInteractiveMetaLink(
                                albTitle,
                                () =>
                                {
                                    dialog.Hide();
                                    _ = OpenCollectionAsync(albId, albTitle);
                                },
                                style: bodyStyle);
                            link.TextWrapping = TextWrapping.Wrap;
                            link.MaxLines = 2;
                            albumValueHost.Children.Add(link);
                        });
                    }
                    catch
                    {
                        DispatcherQueue.TryEnqueue(() => loadingAlbumText.Text = "—");
                    }
                });
            }
            detailsStack.Children.Add(BuildInfoRowWithContent("\uE93C", L10n.Get("info_album"), albumValueHost));

            string durText = !string.IsNullOrWhiteSpace(track.DurationText)
                ? track.DurationText
                : (_durationSecs > 1 ? FormatTime(_durationSecs) : "—");
            detailsStack.Children.Add(BuildInfoRowWithContent(
                "\uE823",
                L10n.Get("info_duration"),
                new TextBlock { Text = durText, Style = bodyStyle }));

            if (!string.IsNullOrWhiteSpace(_currentQualityLabel))
            {
                detailsStack.Children.Add(BuildInfoRowWithContent(
                    "\uE7F6",
                    L10n.Get("info_quality"),
                    new TextBlock { Text = _currentQualityLabel, Style = bodyStyle }));
            }

            if (compactDialog)
            {
                var vStack = new StackPanel { Spacing = 16 };
                vStack.Children.Add(artBorder);
                vStack.Children.Add(detailsStack);
                dialog.Content = vStack;
            }
            else
            {
                var hGrid = new Grid { ColumnSpacing = 22, MinWidth = 480 };
                hGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(artSize) });
                hGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                Grid.SetColumn(artBorder, 0);
                Grid.SetColumn(detailsStack, 1);
                hGrid.Children.Add(artBorder);
                hGrid.Children.Add(detailsStack);
                dialog.Content = hGrid;
            }

            // Enable light-dismiss when clicking anywhere outside the dialog card (backdrop smoke layer)
            var attachedPopups = new List<UIElement>();
            FrameworkElement? FindVisualChildByName(DependencyObject root, string targetName)
            {
                int count = VisualTreeHelper.GetChildrenCount(root);
                for (int i = 0; i < count; i++)
                {
                    var child = VisualTreeHelper.GetChild(root, i);
                    if (child is FrameworkElement fe && fe.Name == targetName)
                        return fe;
                    var nested = FindVisualChildByName(child, targetName);
                    if (nested is not null)
                        return nested;
                }
                return null;
            }

            PointerEventHandler outsideClickHandler = (_, pe) =>
            {
                try
                {
                    var card = FindVisualChildByName(dialog, "BackgroundElement")
                        ?? (dialog.Content as FrameworkElement);
                    if (card is null || card.ActualWidth <= 0 || card.ActualHeight <= 0) return;

                    var pt = pe.GetCurrentPoint(card).Position;
                    bool outside = pt.X < 0 || pt.Y < 0 || pt.X > card.ActualWidth || pt.Y > card.ActualHeight;
                    if (outside)
                    {
                        pe.Handled = true;
                        dialog.Hide();
                    }
                }
                catch { }
            };

            dialog.AddHandler(UIElement.PointerPressedEvent, outsideClickHandler, handledEventsToo: true);
            dialog.Opened += (_, _) =>
            {
                try
                {
                    foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(Content.XamlRoot))
                    {
                        if (popup.Child is UIElement child && !ReferenceEquals(child, dialog) && !attachedPopups.Contains(child))
                        {
                            attachedPopups.Add(child);
                            child.AddHandler(UIElement.PointerPressedEvent, outsideClickHandler, handledEventsToo: true);
                        }
                    }
                }
                catch { }
            };
            dialog.Closed += (_, _) =>
            {
                try
                {
                    dialog.RemoveHandler(UIElement.PointerPressedEvent, outsideClickHandler);
                    foreach (var el in attachedPopups)
                        el.RemoveHandler(UIElement.PointerPressedEvent, outsideClickHandler);
                    attachedPopups.Clear();
                }
                catch { }
            };

            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"ShowTrackInfoDialog error: {ex.Message}");
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    // ==================== RIGHT-CLICK CONTEXT MENUS & PLAYLIST CREATOR / EDITOR ====================
    private MenuFlyout BuildTrackContextFlyout(TrackDto track, string? editablePlaylistId, bool isFromSuggestPopup = false)
    {
        var flyout = new MenuFlyout();

        var playNow = new MenuFlyoutItem
        {
            Text = L10n.Get("ctx_play_now"),
            Icon = new FontIcon { Glyph = "\uE768" }
        };
        playNow.Click += (_, _) =>
        {
            if (isFromSuggestPopup) SearchBox.IsSuggestionListOpen = false;
            _ = PlayTrackAsync(track, resetQueue: true);
        };

        var startRadio = new MenuFlyoutItem
        {
            Text = L10n.Get("ctx_start_radio"),
            Icon = new FontIcon { Glyph = "\uE93E" }
        };
        startRadio.Click += (_, _) =>
        {
            if (isFromSuggestPopup) SearchBox.IsSuggestionListOpen = false;
            _ = StartSongRadioAsync(track);
        };

        var playNext = new MenuFlyoutItem
        {
            Text = L10n.Get("ctx_play_next"),
            Icon = new FontIcon { Glyph = "\uE90B" }
        };
        playNext.Click += (_, _) =>
        {
            int insertAt = _queueIndex >= 0 && _queueIndex < _queue.Count ? _queueIndex + 1 : 0;
            _queue.Insert(insertAt, track);
            ShowToast(L10n.Get("added_to_queue"));
        };

        var addQueue = new MenuFlyoutItem
        {
            Text = L10n.Get("ctx_add_queue"),
            Icon = new FontIcon { Glyph = "\uE710" }
        };
        addQueue.Click += (_, _) =>
        {
            _queue.Add(track);
            ShowToast(L10n.Get("added_to_queue"));
        };

        void ExitOverlayForNavigation()
        {
            if (_isMiniPlayer) ExitMiniPlayer();
            if (_isFullScreen) ExitFullScreen();
        }

        var goToAlbum = new MenuFlyoutItem
        {
            Text = L10n.Get("ctx_go_to_album"),
            Icon = new FontIcon { Glyph = "\uE93C" }
        };
        goToAlbum.Click += (_, _) =>
        {
            if (isFromSuggestPopup) SearchBox.IsSuggestionListOpen = false;
            ExitOverlayForNavigation();
            _ = GoToAlbumAsync(track);
        };

        var ctxArtists = GetArtistLinks(track);
        MenuFlyoutItemBase goToArtistEntry;
        if (ctxArtists.Count > 1 && !isFromSuggestPopup)
        {
            var artistSub = new MenuFlyoutSubItem
            {
                Text = L10n.Get("ctx_go_to_artist"),
                Icon = new FontIcon { Glyph = "\uE77B" }
            };
            foreach (var (aName, aBid) in ctxArtists)
            {
                var item = new MenuFlyoutItem
                {
                    Text = aName,
                    Icon = new FontIcon { Glyph = "\uE77B" }
                };
                item.Click += (_, _) =>
                {
                    ExitOverlayForNavigation();
                    _ = OpenArtistAsync(aBid, aName);
                };
                artistSub.Items.Add(item);
            }
            goToArtistEntry = artistSub;
        }
        else
        {
            var single = ctxArtists.Count >= 1 ? ctxArtists[0] : (Name: track.Artist ?? "", BrowseId: track.ArtistBrowseId);
            var goToArtistItem = new MenuFlyoutItem
            {
                Text = L10n.Get("ctx_go_to_artist"),
                Icon = new FontIcon { Glyph = "\uE77B" },
                IsEnabled = !string.IsNullOrWhiteSpace(single.BrowseId) || !string.IsNullOrWhiteSpace(single.Name)
            };
            goToArtistItem.Click += (_, _) =>
            {
                if (isFromSuggestPopup) SearchBox.IsSuggestionListOpen = false;
                ExitOverlayForNavigation();
                _ = OpenArtistAsync(single.BrowseId, single.Name);
            };
            goToArtistEntry = goToArtistItem;
        }

        // Direct native playlist-picker dialog instead of a fragile async cascading submenu
        var addPlaylistItem = new MenuFlyoutItem
        {
            Text = L10n.Get("ctx_add_playlist"),
            Icon = new FontIcon { Glyph = "\uE8F1" }
        };
        addPlaylistItem.Click += (_, _) =>
        {
            if (isFromSuggestPopup) SearchBox.IsSuggestionListOpen = false;
            if (_isMiniPlayer) ExitMiniPlayer();
            _ = ShowAddToPlaylistDialogAsync(track);
        };

        bool trackIsLiked = _likedVideoIds.Contains(track.VideoId);
        var likeItem = new MenuFlyoutItem
        {
            Text = L10n.Get(trackIsLiked ? "unlike" : "like"),
            Icon = new FontIcon { Glyph = trackIsLiked ? "\uEB52" : "\uEB51" }
        };
        likeItem.Click += (_, _) => _ = ToggleLikeForTrackAsync(track);

        var shareItem = new MenuFlyoutItem
        {
            Text = L10n.Get("share"),
            Icon = new FontIcon { Glyph = "\uE72D" }
        };
        shareItem.Click += (_, _) => ShareTrackToClipboard(track);

        flyout.Items.Add(playNow);
        flyout.Items.Add(startRadio);
        flyout.Items.Add(playNext);
        flyout.Items.Add(addQueue);
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(likeItem);
        flyout.Items.Add(addPlaylistItem);
        flyout.Items.Add(shareItem);
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(goToAlbum);
        flyout.Items.Add(goToArtistEntry);

        if (!string.IsNullOrEmpty(editablePlaylistId))
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            var removeItem = new MenuFlyoutItem
            {
                Text = L10n.Get("ctx_remove_playlist"),
                Icon = new FontIcon { Glyph = "\uE74D" }
            };
            removeItem.Click += async (_, _) =>
            {
                try
                {
                    var (ok, err) = await CoreBridge.RemoveFromPlaylistAsync(
                        editablePlaylistId, track.VideoId, track.SetVideoId ?? string.Empty);
                    if (ok)
                    {
                        _libraryCache = null;
                        InvalidatePreservedPagesByPrefix("library:");
                        InvalidateCollectionCache(editablePlaylistId);
                        RecordRemovedPlaylistTrack(editablePlaylistId, track);
                        ShowToast(L10n.Get("removed_from_playlist"));

                        if (_activePage == "collection" && _activeCollection is not null
                            && NormalizePlaylistKey(_activeCollection.PlaylistId) == NormalizePlaylistKey(editablePlaylistId))
                        {
                            var updatedTracks = _activeCollection.Tracks
                                .Where(t => !string.IsNullOrEmpty(track.SetVideoId)
                                    ? t.SetVideoId != track.SetVideoId
                                    : t.VideoId != track.VideoId)
                                .ToList();
                            _activeCollection = _activeCollection with { Tracks = updatedTracks };
                            RenderCollectionDetail(_activeCollection, PageTransitionKind.None);
                        }
                    }
                    else if (!string.IsNullOrEmpty(err))
                    {
                        ShowErrorToast(err);
                    }
                }
                catch (Exception ex)
                {
                    AudioQualityHelper.LogDiagnostic($"RemoveFromPlaylist error: {ex.Message}");
                    ShowErrorToast(ex.Message);
                }
            };
            flyout.Items.Add(removeItem);
        }

        return flyout;
    }

    private async Task ShowAddToPlaylistDialogAsync(TrackDto track)
    {
        if (!_account.SignedIn)
        {
            ShowToast(L10n.Get("sign_in_for_playlists"));
            return;
        }
        if (_dialogOpen || Content?.XamlRoot is null) return;
        _dialogOpen = true;
        bool dialogClosed = false;

        bool openCreateAfterClose = false;
        try
        {
            var root = new StackPanel { Spacing = 12, MinWidth = 360 };

            // Track preview strip
            var trackHeader = new Grid { ColumnSpacing = 12 };
            trackHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
            trackHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var thumbBorder = new Border
            {
                Width = 44,
                Height = 44,
                CornerRadius = new CornerRadius(6),
                Background = GetThemeBrush(ThemeBrushKind.CardBgSecondary)
            };
            if (Uri.TryCreate(track.ThumbnailUrl, UriKind.Absolute, out var tUri))
            {
                thumbBorder.Child = new Image
                {
                    Source = MemoryHelper.CreateBoundedBitmap(tUri, 48),
                    Stretch = Stretch.UniformToFill
                };
            }
            var trackMeta = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
            trackMeta.Children.Add(new TextBlock
            {
                Text = track.Title,
                Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            trackMeta.Children.Add(new TextBlock
            {
                Text = track.Artist,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary),
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            Grid.SetColumn(thumbBorder, 0);
            Grid.SetColumn(trackMeta, 1);
            trackHeader.Children.Add(thumbBorder);
            trackHeader.Children.Add(trackMeta);
            root.Children.Add(trackHeader);

            var selectedPlaylists = new Dictionary<string, MediaItemDto>(StringComparer.OrdinalIgnoreCase);

            var dialog = new ContentDialog
            {
                Title = L10n.Get("ctx_add_playlist"),
                PrimaryButtonText = L10n.Get("recommended_add"),
                CloseButtonText = L10n.Get("cancel"),
                DefaultButton = ContentDialogButton.Primary,
                IsPrimaryButtonEnabled = false,
                RequestedTheme = EffectiveElementTheme,
                XamlRoot = Content.XamlRoot,
                Content = root
            };

            void UpdateAddPrimaryButton()
            {
                int count = selectedPlaylists.Count;
                dialog.IsPrimaryButtonEnabled = count > 0;
                dialog.PrimaryButtonText = count > 1
                    ? $"{L10n.Get("recommended_add")} ({count})"
                    : L10n.Get("recommended_add");
            }

            var newPlaylistBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(12, 10, 12, 10),
                CornerRadius = new CornerRadius(8),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 10,
                    Children =
                    {
                        new FontIcon { Glyph = "\uE710", FontSize = 14 },
                        new TextBlock
                        {
                            Text = L10n.Get("new_playlist"),
                            FontWeight = FontWeights.SemiBold,
                            VerticalAlignment = VerticalAlignment.Center
                        }
                    }
                }
            };
            newPlaylistBtn.Click += (_, _) =>
            {
                openCreateAfterClose = true;
                dialog.Hide();
            };
            root.Children.Add(newPlaylistBtn);

            var listPanel = new StackPanel { Spacing = 4 };
            var scroll = new ScrollViewer
            {
                MaxHeight = 300,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = listPanel
            };
            root.Children.Add(scroll);

            void PopulatePlaylists(LibraryDataDto? lib)
            {
                listPanel.Children.Clear();
                var editable = (lib?.Playlists ?? new List<MediaItemDto>())
                    .Where(pl => !string.IsNullOrEmpty(pl.BrowseId)
                        && pl.BrowseId != "VLLM"
                        && !pl.BrowseId.StartsWith("VLRDCLAK", StringComparison.OrdinalIgnoreCase)
                        && !pl.BrowseId.StartsWith("RDCLAK", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (editable.Count == 0)
                {
                    listPanel.Children.Add(new TextBlock
                    {
                        Text = L10n.Get("library_empty"),
                        Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                        Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary),
                        Margin = new Thickness(4, 8, 4, 4)
                    });
                    return;
                }

                foreach (var pl in editable)
                {
                    var targetPl = pl;
                    var plGrid = new Grid { ColumnSpacing = 10 };
                    plGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    plGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
                    plGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                    var checkBox = new CheckBox
                    {
                        MinWidth = 0,
                        Padding = new Thickness(0),
                        VerticalAlignment = VerticalAlignment.Center,
                        IsChecked = selectedPlaylists.ContainsKey(targetPl.BrowseId),
                        IsTabStop = false
                    };
                    checkBox.Checked += (_, _) =>
                    {
                        selectedPlaylists[targetPl.BrowseId] = targetPl;
                        UpdateAddPrimaryButton();
                    };
                    checkBox.Unchecked += (_, _) =>
                    {
                        selectedPlaylists.Remove(targetPl.BrowseId);
                        UpdateAddPrimaryButton();
                    };

                    var plThumb = new Border
                    {
                        Width = 36,
                        Height = 36,
                        CornerRadius = new CornerRadius(6),
                        Background = GetThemeBrush(ThemeBrushKind.CardBgSecondary)
                    };
                    if (Uri.TryCreate(pl.ThumbnailUrl, UriKind.Absolute, out var pUri))
                    {
                        plThumb.Child = new Image
                        {
                            Source = MemoryHelper.CreateBoundedBitmap(pUri, 48),
                            Stretch = Stretch.UniformToFill
                        };
                    }
                    else
                    {
                        plThumb.Child = new FontIcon
                        {
                            Glyph = "\uE8F1",
                            FontSize = 15,
                            Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary),
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center
                        };
                    }

                    var plTitle = new TextBlock
                    {
                        Text = pl.Title ?? "",
                        Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
                        VerticalAlignment = VerticalAlignment.Center,
                        MaxLines = 1,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    };
                    Grid.SetColumn(checkBox, 0);
                    Grid.SetColumn(plThumb, 1);
                    Grid.SetColumn(plTitle, 2);
                    plGrid.Children.Add(checkBox);
                    plGrid.Children.Add(plThumb);
                    plGrid.Children.Add(plTitle);

                    var restBg = new SolidColorBrush(Colors.Transparent);
                    var hoverBg = GetThemeBrush(ThemeBrushKind.SubtleFillSecondary);
                    var rowBorder = new Border
                    {
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        Padding = new Thickness(8, 6, 10, 6),
                        CornerRadius = new CornerRadius(6),
                        Background = restBg,
                        Child = plGrid
                    };
                    SetHandCursor(rowBorder);
                    rowBorder.PointerEntered += (_, _) => rowBorder.Background = hoverBg;
                    rowBorder.PointerExited += (_, _) => rowBorder.Background = restBg;
                    checkBox.Tapped += (_, e) => e.Handled = true;
                    rowBorder.Tapped += (_, e) =>
                    {
                        if (!e.Handled)
                            checkBox.IsChecked = !(checkBox.IsChecked ?? false);
                    };

                    listPanel.Children.Add(rowBorder);
                }
            }

            if (_libraryCache is not null)
            {
                PopulatePlaylists(_libraryCache);
            }
            else
            {
                var dlgSkel = new StackPanel { Spacing = 4 };
                for (int i = 0; i < 4; i++)
                    dlgSkel.Children.Add(BuildPlaylistDialogRowSkeleton(i));
                listPanel.Children.Add(dlgSkel);
                var dlgPulse = StartSkeletonPulse(dlgSkel);
                _ = Task.Run(async () =>
                {
                    var (lib, _) = await CoreBridge.GetLibraryAsync();
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        try { dlgPulse.Stop(); } catch { }
                        if (_isWindowClosed || !_account.SignedIn) return;
                        if (lib is not null)
                        {
                            _libraryCache = lib;
                            IngestLikedIdsFromLibrary(lib);
                        }
                        if (!dialogClosed)
                            PopulatePlaylists(_libraryCache);
                    });
                });
            }

            var dialogResult = await dialog.ShowAsync();
            dialogClosed = true;
            if (dialogResult == ContentDialogResult.Primary && selectedPlaylists.Count > 0)
            {
                var chosen = selectedPlaylists.Values.ToList();
                var addTasks = chosen.Select(async targetPl =>
                {
                    try
                    {
                        var (ok, err) = await CoreBridge.AddToPlaylistAsync(targetPl.BrowseId, track.VideoId);
                        return (Playlist: targetPl, Ok: ok, Error: err);
                    }
                    catch (Exception ex)
                    {
                        return (Playlist: targetPl, Ok: false, Error: (string?)ex.Message);
                    }
                }).ToArray();

                var results = await Task.WhenAll(addTasks);
                var succeeded = new List<MediaItemDto>();
                string? firstError = null;
                foreach (var res in results)
                {
                    if (res.Ok)
                    {
                        succeeded.Add(res.Playlist);
                        ClearRemovedPlaylistTrack(res.Playlist.BrowseId, track.VideoId);
                        InvalidateCollectionCache(res.Playlist.BrowseId);
                        _playlistRecCache.Remove(NormalizePlaylistKey(res.Playlist.BrowseId));
                        // Live smooth append if the user is currently viewing this playlist!
                        TryAppendTrackToActiveCollectionUi(res.Playlist.BrowseId, track, compensateScrollForBelow: false, notifyRecommendations: true);
                    }
                    else if (firstError is null && !string.IsNullOrEmpty(res.Error))
                    {
                        firstError = res.Error;
                    }
                }

                if (succeeded.Count == 1)
                    ShowToast($"{L10n.Get("added_to_playlist")}: {succeeded[0].Title}");
                else if (succeeded.Count > 1)
                    ShowToast(string.Format(L10n.Get("added_to_playlists_count"), succeeded.Count));
                else if (!string.IsNullOrEmpty(firstError))
                    ShowErrorToast(firstError);
            }
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"ShowAddToPlaylistDialog error: {ex.Message}");
        }
        finally
        {
            _dialogOpen = false;
        }

        if (openCreateAfterClose)
        {
            await ShowCreatePlaylistDialogAsync(track);
        }
    }

    // ==================== IN-PLACE ZERO-OVERLAP QUEUE PANEL & SMOOTH POINTER REORDER ====================
    private int FindLiveQueueIndex(TrackDto track, int hintIdx)
    {
        if (hintIdx >= 0 && hintIdx < _queue.Count && ReferenceEquals(_queue[hintIdx], track))
            return hintIdx;
        for (int i = 0; i < _queue.Count; i++)
        {
            if (ReferenceEquals(_queue[i], track))
                return i;
        }
        if (hintIdx >= 0 && hintIdx < _queue.Count && _queue[hintIdx].VideoId == track.VideoId)
            return hintIdx;
        return _queue.IndexOf(track);
    }

    private void SyncQueueIndexAndRender()
    {
        if (_currentTrack is not null)
        {
            // Keep existing _queueIndex intact when it already points to the active track (preserves duplicate queue items!)
            if (_queueIndex < 0 || _queueIndex >= _queue.Count
                || (!ReferenceEquals(_queue[_queueIndex], _currentTrack) && _queue[_queueIndex].VideoId != _currentTrack.VideoId))
            {
                int idx = -1;
                for (int i = 0; i < _queue.Count; i++)
                {
                    if (ReferenceEquals(_queue[i], _currentTrack))
                    {
                        idx = i;
                        break;
                    }
                }
                if (idx < 0)
                {
                    for (int i = 0; i < _queue.Count; i++)
                    {
                        if (_queue[i].VideoId == _currentTrack.VideoId)
                        {
                            idx = i;
                            break;
                        }
                    }
                }
                _queueIndex = idx;
            }
        }
        else
        {
            _queueIndex = -1;
        }

        if (_queueStageLoaded && QueueHeaderText is not null)
        {
            QueueHeaderText.Text = _queue.Count > 0
                ? $"{L10n.Get("up_next")} ({_queue.Count})"
                : L10n.Get("up_next");
        }

        if (_queueRenderPending) return;
        _queueRenderPending = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            _queueRenderPending = false;
            if (_queueStageLoaded)
                RenderQueuePanel();
            if (_isFullScreen && _fsSideMode == "queue")
                RenderFullScreenQueue();
            if (_isMiniPlayer && _miniMode == "queue")
                RenderMiniQueue();
            if (_currentTrack is not null)
                ScheduleNextTrackPreload(delayMs: 1200);
        });
    }

    private static readonly SolidColorBrush _transparentSolidBrush = new(Colors.Transparent);
    private static Brush GetTransparentBrush() => _transparentSolidBrush;

    private Brush GetQueueHoverBrush() =>
        GetThemeBrush(ThemeBrushKind.SubtleFillSecondary);

    private Brush GetQueueDragBrush() =>
        GetThemeBrush(ThemeBrushKind.QueueDragFill);

    private void UpdateQueueActiveHighlight()
    {
        if (!_queueStageLoaded) return;
        if (_queueRows.Count != _queue.Count)
        {
            SyncQueueIndexAndRender();
            return;
        }
        var activeFill = GetActiveAccentBrush();
        var activeText = GetActiveAccentBrush(textVariant: true);
        var primaryText = GetThemeBrush(ThemeBrushKind.TextPrimary);
        for (int i = 0; i < _queueRows.Count; i++)
        {
            var row = _queueRows[i];
            bool isCurrent = i == _queueIndex;
            row.ActiveBar.Background = activeFill;
            row.ActiveBar.Opacity = isCurrent ? 1.0 : 0.0;
            row.Card.Background = isCurrent ? GetQueueHoverBrush() : GetTransparentBrush();
            row.Card.BorderThickness = new Thickness(0);
            row.Card.BorderBrush = null;
            row.TitleText.Foreground = isCurrent ? activeText : primaryText;
        }
    }

    private static void AnimateTranslateY(TranslateTransform tr, double toY, int ms = 140)
    {
        var anim = new DoubleAnimation
        {
            To = toY,
            Duration = new Duration(TimeSpan.FromMilliseconds(ms)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var sb = new Storyboard();
        Storyboard.SetTarget(anim, tr);
        Storyboard.SetTargetProperty(anim, "Y");
        sb.Children.Add(anim);
        sb.Begin();
    }

    private void RenderQueuePanel()
    {
        if (!_queueStageLoaded || QueueItemsPanel is null) return;
        QueueItemsPanel.Children.Clear();
        _queueRows.Clear();
        _dragIndex = -1;
        _dragCurrentSlot = -1;
        _dragMoved = false;
        _dragElement = null;

        for (int i = 0; i < _queue.Count; i++)
        {
            int idx = i;
            var track = _queue[i];
            bool isCurrent = idx == _queueIndex;

            var rowGrid = new Grid { ColumnSpacing = 10, HorizontalAlignment = HorizontalAlignment.Stretch };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var activeBar = new Border
            {
                Width = 3,
                Height = 24,
                CornerRadius = new CornerRadius(1.5),
                VerticalAlignment = VerticalAlignment.Center,
                Background = GetActiveAccentBrush(),
                Opacity = isCurrent ? 1.0 : 0.0
            };

            var thumb = new Border
            {
                Width = 40,
                Height = 40,
                CornerRadius = new CornerRadius(6),
                Background = GetThemeBrush(ThemeBrushKind.CardBgSecondary)
            };
            if (Uri.TryCreate(track.ThumbnailUrl, UriKind.Absolute, out var uri))
            {
                thumb.Child = new Image
                {
                    Source = MemoryHelper.CreateBoundedBitmap(uri, 48),
                    Stretch = Stretch.UniformToFill
                };
            }

            var titleText = new TextBlock
            {
                Text = track.Title,
                Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
                Foreground = isCurrent
                    ? GetActiveAccentBrush(textVariant: true)
                    : GetThemeBrush(ThemeBrushKind.TextPrimary),
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis
            };

            var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 1 };
            textStack.Children.Add(titleText);
            textStack.Children.Add(new TextBlock
            {
                Text = track.Artist,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary),
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            var durText = new TextBlock
            {
                Text = track.DurationText,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = GetThemeBrush(ThemeBrushKind.TextTertiary),
                VerticalAlignment = VerticalAlignment.Center
            };

            var gripIcon = new FontIcon
            {
                Glyph = "\uE700",
                FontSize = 11,
                Opacity = 0.45,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 0, 0, 0)
            };

            Grid.SetColumn(activeBar, 0);
            Grid.SetColumn(thumb, 1);
            Grid.SetColumn(textStack, 2);
            Grid.SetColumn(durText, 3);
            Grid.SetColumn(gripIcon, 4);
            rowGrid.Children.Add(activeBar);
            rowGrid.Children.Add(thumb);
            rowGrid.Children.Add(textStack);
            rowGrid.Children.Add(durText);
            rowGrid.Children.Add(gripIcon);

            var translate = new TranslateTransform();
            var cardBorder = new Border
            {
                Background = isCurrent ? GetQueueHoverBrush() : GetTransparentBrush(),
                BorderBrush = null,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(6, 7, 10, 7),
                RenderTransform = translate,
                Child = rowGrid
            };

            // Lazy right-click menu (0 ms cost during render!)
            cardBorder.RightTapped += (s, args) =>
            {
                var flyout = BuildTrackContextFlyout(track, null);
                flyout.Items.Add(new MenuFlyoutSeparator());
                var rem = new MenuFlyoutItem
                {
                    Text = L10n.Get("ctx_remove_queue"),
                    Icon = new FontIcon { Glyph = "\uE711" }
                };
                rem.Click += (_, _) =>
                {
                    int removeAt = FindLiveQueueIndex(track, idx);
                    if (removeAt >= 0) _queue.RemoveAt(removeAt);
                };
                flyout.Items.Add(rem);
                ShowManagedContextMenu(flyout, cardBorder, args.GetPosition(cardBorder));
                args.Handled = true;
            };

            cardBorder.PointerEntered += (_, _) =>
            {
                if (_dragElement is null && idx != _queueIndex)
                    cardBorder.Background = GetQueueHoverBrush();
            };
            cardBorder.PointerExited += (_, _) =>
            {
                if (_dragElement is null && idx != _queueIndex)
                    cardBorder.Background = GetTransparentBrush();
            };

            // Pure in-place vertical drag-reorder (NO OS floating ghost, NO overlap, strictly inside queue column!)
            cardBorder.PointerPressed += (s, args) =>
            {
                var pt = args.GetCurrentPoint(QueueItemsPanel);
                if (!pt.Properties.IsLeftButtonPressed) return;

                _dragIndex = idx;
                _dragCurrentSlot = idx;
                _dragMoved = false;
                _dragStartY = pt.Position.Y;
                _dragRowStride = Math.Max(48.0, cardBorder.ActualHeight + QueueItemsPanel.Spacing);
                _dragElement = cardBorder;
                cardBorder.CapturePointer(args.Pointer);
            };

            cardBorder.PointerMoved += (s, args) =>
            {
                if (_dragElement != cardBorder || _dragIndex < 0) return;

                double curY = args.GetCurrentPoint(QueueItemsPanel).Position.Y;
                double rawDelta = curY - _dragStartY;

                if (!_dragMoved && Math.Abs(rawDelta) < 6.0) return;
                if (!_dragMoved)
                {
                    _dragMoved = true;
                    Canvas.SetZIndex(cardBorder, 100);
                    cardBorder.Background = GetQueueDragBrush();
                }

                double minDelta = -_dragIndex * _dragRowStride;
                double maxDelta = (_queueRows.Count - 1 - _dragIndex) * _dragRowStride;
                double clampedDelta = Math.Clamp(rawDelta, minDelta, maxDelta);
                translate.Y = clampedDelta;

                int newSlot = Math.Clamp(
                    _dragIndex + (int)Math.Round(clampedDelta / _dragRowStride),
                    0,
                    _queueRows.Count - 1);

                if (newSlot != _dragCurrentSlot)
                {
                    _dragCurrentSlot = newSlot;
                    for (int k = 0; k < _queueRows.Count; k++)
                    {
                        if (k == _dragIndex) continue;
                        double targetY = 0;
                        if (newSlot > _dragIndex && k > _dragIndex && k <= newSlot)
                            targetY = -_dragRowStride;
                        else if (newSlot < _dragIndex && k >= newSlot && k < _dragIndex)
                            targetY = _dragRowStride;
                        AnimateTranslateY(_queueRows[k].Transform, targetY, 130);
                    }
                }
            };

            void FinishPointerInteraction(bool isCancel)
            {
                if (_dragElement != cardBorder) return;
                int from = _dragIndex;
                int to = _dragCurrentSlot;
                bool moved = _dragMoved;

                _dragElement = null;
                _dragIndex = -1;
                _dragCurrentSlot = -1;
                _dragMoved = false;
                cardBorder.ReleasePointerCaptures();
                Canvas.SetZIndex(cardBorder, 0);

                if (!moved && !isCancel)
                {
                    // Clean click -> play track without rebuilding the entire queue DOM!
                    var playIdx = FindLiveQueueIndex(track, idx);
                    if (playIdx >= 0)
                    {
                        _currentTrack = _queue[playIdx];
                        _currentQualityLabel = string.Empty;
                        UpdateRenderedTrackRowsNowPlaying();
                        _queueIndex = playIdx;
                        UpdateQueueActiveHighlight();
                        _ = PlayTrackAsync(_queue[playIdx], resetQueue: false);
                    }
                    return;
                }

                if (moved && !isCancel && from >= 0 && to >= 0 && from < _queue.Count && to < _queue.Count && from != to)
                {
                    _queue.Move(from, to);
                }
                else
                {
                    // Smooth snap back into original slot
                    foreach (var r in _queueRows)
                        AnimateTranslateY(r.Transform, 0, 120);
                    UpdateQueueActiveHighlight();
                }
            }

            cardBorder.PointerReleased += (_, _) => FinishPointerInteraction(isCancel: false);
            cardBorder.PointerCaptureLost += (_, _) => FinishPointerInteraction(isCancel: true);

            QueueItemsPanel.Children.Add(cardBorder);
            _queueRows.Add(new QueueRowVisual(track, cardBorder, activeBar, titleText, translate));
        }
    }

    private async Task ShowCreatePlaylistDialogAsync(TrackDto? initialTrack)
    {
        if (_dialogOpen || Content?.XamlRoot is null) return;
        _dialogOpen = true;
        try
        {
            var nameBox = new TextBox { PlaceholderText = L10n.Get("playlist_name") };
            var descBox = new TextBox { PlaceholderText = L10n.Get("playlist_desc"), AcceptsReturn = true, Height = 72 };
            var privacyCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
            privacyCombo.Items.Add(new ComboBoxItem { Content = L10n.Get("privacy_private"), Tag = "PRIVATE" });
            privacyCombo.Items.Add(new ComboBoxItem { Content = L10n.Get("privacy_unlisted"), Tag = "UNLISTED" });
            privacyCombo.Items.Add(new ComboBoxItem { Content = L10n.Get("privacy_public"), Tag = "PUBLIC" });
            privacyCombo.SelectedIndex = 0;

            var panel = new StackPanel { Spacing = 12, MinWidth = 260, MaxWidth = 380 };
            panel.Children.Add(nameBox);
            panel.Children.Add(descBox);
            panel.Children.Add(new TextBlock { Text = L10n.Get("playlist_privacy"), Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"] });
            panel.Children.Add(privacyCombo);

            var dialog = new ContentDialog
            {
                Title = L10n.Get("new_playlist"),
                Content = panel,
                PrimaryButtonText = L10n.Get("create"),
                CloseButtonText = L10n.Get("cancel"),
                IsPrimaryButtonEnabled = false,
                DefaultButton = ContentDialogButton.Primary,
                RequestedTheme = EffectiveElementTheme,
                XamlRoot = Content.XamlRoot
            };
            nameBox.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(nameBox.Text);

            var result = await dialog.ShowAsync();
            if (result != ContentDialogResult.Primary) return;

            var title = nameBox.Text.Trim();
            if (string.IsNullOrEmpty(title)) return;
            var privacy = (privacyCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "PRIVATE";

            var (pid, err) = await CoreBridge.CreatePlaylistAsync(title, descBox.Text.Trim(), privacy);
            if (!string.IsNullOrEmpty(pid))
            {
                if (initialTrack is not null && !string.IsNullOrEmpty(initialTrack.VideoId))
                    await CoreBridge.AddToPlaylistAsync(pid, initialTrack.VideoId);
                _libraryCache = null;
                InvalidatePreservedPagesByPrefix("library:");
                ShowToast($"{L10n.Get("playlist_created")}: {title}");
                if (_activePage == "library") _ = LoadLibraryAsync();
            }
            else if (!string.IsNullOrEmpty(err))
            {
                ShowErrorToast(err);
            }
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"ShowCreatePlaylistDialog error: {ex.Message}");
        }
        finally { _dialogOpen = false; }
    }

    private async Task ShowEditPlaylistDialogAsync(CollectionDetailDto detail)
    {
        if (_dialogOpen || Content?.XamlRoot is null) return;
        _dialogOpen = true;
        try
        {
            var initialTitle = detail.Title ?? "";
            string? selectedPhotoPath = null;

            // Live cover preview + native Windows 11 FileOpenPicker button to change playlist photo
            var coverPreviewBorder = new Border
            {
                Width = 104,
                Height = 104,
                CornerRadius = new CornerRadius(10),
                Background = GetThemeBrush(ThemeBrushKind.CardBgSecondary),
                BorderBrush = GetThemeBrush(ThemeBrushKind.CardStroke),
                BorderThickness = new Thickness(1)
            };
            var coverPreviewImg = new Image { Stretch = Stretch.UniformToFill };
            if (Uri.TryCreate(detail.ThumbnailUrl, UriKind.Absolute, out var curThumbUri))
            {
                coverPreviewImg.Source = MemoryHelper.CreateBoundedBitmap(curThumbUri, 140);
                coverPreviewBorder.Child = coverPreviewImg;
            }
            else
            {
                coverPreviewBorder.Child = new FontIcon
                {
                    Glyph = "\uE8F1",
                    FontSize = 32,
                    Foreground = GetThemeBrush(ThemeBrushKind.TextTertiary),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }

            var photoStatusText = new TextBlock
            {
                Text = "",
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary),
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Visibility = Visibility.Collapsed
            };

            var changePhotoBtn = new Button
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 6, 12, 6),
                HorizontalAlignment = HorizontalAlignment.Left,
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 7,
                    Children =
                    {
                        new FontIcon { Glyph = "\uE722", FontSize = 14 },
                        new TextBlock
                        {
                            Text = L10n.Get("change_photo"),
                            Style = (Style)Application.Current.Resources["BodyTextBlockStyle"],
                            VerticalAlignment = VerticalAlignment.Center
                        }
                    }
                }
            };
            changePhotoBtn.Click += async (_, _) =>
            {
                try
                {
                    var picker = new Windows.Storage.Pickers.FileOpenPicker
                    {
                        ViewMode = Windows.Storage.Pickers.PickerViewMode.Thumbnail,
                        SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.PicturesLibrary
                    };
                    picker.FileTypeFilter.Add(".jpg");
                    picker.FileTypeFilter.Add(".jpeg");
                    picker.FileTypeFilter.Add(".png");
                    picker.FileTypeFilter.Add(".webp");
                    InitializeWithWindow.Initialize(picker, _mainHwnd);

                    var file = await picker.PickSingleFileAsync();
                    if (file is null || string.IsNullOrWhiteSpace(file.Path)) return;

                    selectedPhotoPath = file.Path;
                    coverPreviewImg.Source = MemoryHelper.CreateBoundedBitmap(new Uri(file.Path), 140);
                    coverPreviewBorder.Child = coverPreviewImg;
                    photoStatusText.Text = Path.GetFileName(file.Path);
                    photoStatusText.Visibility = Visibility.Visible;
                }
                catch (Exception ex)
                {
                    AudioQualityHelper.LogDiagnostic($"PickPlaylistPhoto error: {ex.Message}");
                }
            };

            var coverRow = new Grid { ColumnSpacing = 16 };
            coverRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            coverRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var photoControlsStack = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                Spacing = 6
            };
            photoControlsStack.Children.Add(changePhotoBtn);
            photoControlsStack.Children.Add(photoStatusText);

            Grid.SetColumn(coverPreviewBorder, 0);
            Grid.SetColumn(photoControlsStack, 1);
            coverRow.Children.Add(coverPreviewBorder);
            coverRow.Children.Add(photoControlsStack);

            var nameBox = new TextBox { Text = initialTitle, PlaceholderText = L10n.Get("playlist_name") };
            var descBox = new TextBox { PlaceholderText = L10n.Get("playlist_desc"), AcceptsReturn = true, Height = 72 };

            var panel = new StackPanel { Spacing = 14, MinWidth = 320, MaxWidth = 420 };
            panel.Children.Add(coverRow);
            panel.Children.Add(nameBox);
            panel.Children.Add(descBox);

            var dialog = new ContentDialog
            {
                Title = L10n.Get("edit_playlist"),
                Content = panel,
                PrimaryButtonText = L10n.Get("save"),
                CloseButtonText = L10n.Get("cancel"),
                IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(initialTitle),
                DefaultButton = ContentDialogButton.Primary,
                RequestedTheme = EffectiveElementTheme,
                XamlRoot = Content.XamlRoot
            };
            nameBox.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(nameBox.Text);

            var result = await dialog.ShowAsync();
            if (result != ContentDialogResult.Primary) return;

            var newTitle = nameBox.Text.Trim();
            var newDesc = descBox.Text.Trim();
            if (string.IsNullOrEmpty(newTitle)) return;

            bool metadataChanged = !string.Equals(newTitle, initialTitle, StringComparison.Ordinal)
                || !string.IsNullOrEmpty(newDesc);
            bool photoChanged = !string.IsNullOrEmpty(selectedPhotoPath);
            if (!metadataChanged && !photoChanged) return;

            SetLoadingState(true);
            try
            {
                if (metadataChanged)
                {
                    var (ok, err) = await CoreBridge.EditPlaylistAsync(detail.PlaylistId, newTitle, newDesc);
                    if (!ok)
                    {
                        AudioQualityHelper.LogDiagnostic($"EditPlaylist failed for {detail.PlaylistId}: {err}");
                        if (!string.IsNullOrEmpty(err))
                            ShowErrorToast(err);
                        return;
                    }
                }

                if (!string.IsNullOrEmpty(selectedPhotoPath))
                {
                    var (photoOk, photoErr) = await CoreBridge.SetPlaylistThumbnailAsync(detail.PlaylistId, selectedPhotoPath);
                    if (!photoOk)
                    {
                        AudioQualityHelper.LogDiagnostic($"SetPlaylistThumbnail failed for {detail.PlaylistId}: {photoErr}");
                        ShowErrorToast(string.IsNullOrEmpty(photoErr) ? "Failed to update playlist cover" : photoErr);
                        return;
                    }

                    // Keep a short-lived local fallback while YouTube Music's browse CDN finishes propagating
                    _recentPlaylistCoverOverrides[detail.PlaylistId] = (
                        selectedPhotoPath,
                        detail.ThumbnailUrl ?? string.Empty,
                        DateTime.UtcNow.AddSeconds(25));
                    await Task.Delay(1400);
                }
            }
            finally
            {
                SetLoadingState(false);
            }

            _libraryCache = null;
            InvalidatePreservedPagesByPrefix("library:");
            InvalidateCollectionCache(_activeCollectionBrowseId ?? detail.PlaylistId);
            ShowToast(L10n.Get("playlist_updated"));
            if (!string.IsNullOrEmpty(_activeCollectionBrowseId))
                _ = OpenCollectionAsync(_activeCollectionBrowseId, newTitle);
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"ShowEditPlaylistDialog error: {ex.Message}");
        }
        finally { _dialogOpen = false; }
    }

    private async Task ShowDeletePlaylistDialogAsync(CollectionDetailDto detail)
    {
        if (_dialogOpen || Content?.XamlRoot is null) return;
        _dialogOpen = true;
        try
        {
            var dialog = new ContentDialog
            {
                Title = $"{L10n.Get("delete_playlist")}: {detail.Title ?? ""}",
                Content = L10n.Get("confirm_delete_playlist"),
                PrimaryButtonText = L10n.Get("delete"),
                CloseButtonText = L10n.Get("cancel"),
                DefaultButton = ContentDialogButton.Close,
                RequestedTheme = EffectiveElementTheme,
                XamlRoot = Content.XamlRoot
            };

            var result = await dialog.ShowAsync();
            if (result != ContentDialogResult.Primary) return;

            var (ok, err) = await CoreBridge.DeletePlaylistAsync(detail.PlaylistId);
            if (ok)
            {
                _libraryCache = null;
                InvalidatePreservedPagesByPrefix("library:");
                InvalidateCollectionCache(detail.PlaylistId);
                _navHistory.RemoveCollection(detail.PlaylistId);
                if (MainNavBar.SelectedItem == NavLibraryItem) _ = LoadLibraryAsync();
                else MainNavBar.SelectedItem = NavLibraryItem;
            }
            else if (!string.IsNullOrEmpty(err))
            {
                ShowErrorToast(err);
            }
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"ShowDeletePlaylistDialog error: {ex.Message}");
        }
        finally { _dialogOpen = false; }
    }

    private void ToastCloseButton_Click(object sender, RoutedEventArgs e)
    {
        _toastGen++;
        HideToastAnimated();
    }

    private void ShowToast(string message) =>
        _ = ShowAnimatedToastAsync(null, message ?? string.Empty, isError: false);

    private void ShowErrorToast(string message) =>
        _ = ShowAnimatedToastAsync(L10n.Get("connection_error"), message ?? string.Empty, isError: true);

    private async Task ShowAnimatedToastAsync(string? title, string message, bool isError)
    {
        try
        {
            EnsureToastHostLoaded();
            if (!_toastHostLoaded || ToastHost is null) return;
            long gen = ++_toastGen;

            bool isDarkToast = IsDarkTheme;
            bool isOledToast = IsOledTheme;
            var toastKey = (isDarkToast, isOledToast);
            if (_cachedToastAcrylicBrush is null || _cachedToastThemeKey != toastKey)
            {
                _cachedToastThemeKey = toastKey;
                _cachedToastAcrylicBrush = new AcrylicBrush
                {
                    TintColor = isDarkToast
                        ? (isOledToast ? ColorHelper.FromArgb(255, 16, 16, 20) : ColorHelper.FromArgb(255, 28, 28, 32))
                        : ColorHelper.FromArgb(255, 252, 252, 255),
                    TintOpacity = isDarkToast ? 0.86 : 0.90,
                    TintLuminosityOpacity = isDarkToast ? 0.88 : 0.94,
                    FallbackColor = isDarkToast
                        ? (isOledToast ? ColorHelper.FromArgb(242, 16, 16, 20) : ColorHelper.FromArgb(238, 28, 28, 32))
                        : ColorHelper.FromArgb(246, 252, 252, 255)
                };
            }
            ToastHost.Background = _cachedToastAcrylicBrush;
            ToastTitleText.Foreground = isDarkToast
                ? new SolidColorBrush(ColorHelper.FromArgb(255, 229, 231, 235))
                : new SolidColorBrush(ColorHelper.FromArgb(180, 0, 0, 0));
            ToastMessageText.Foreground = isDarkToast
                ? new SolidColorBrush(Colors.White)
                : new SolidColorBrush(ColorHelper.FromArgb(228, 0, 0, 0));
            ToastCloseIcon.Foreground = isDarkToast
                ? new SolidColorBrush(ColorHelper.FromArgb(204, 255, 255, 255))
                : new SolidColorBrush(ColorHelper.FromArgb(158, 0, 0, 0));

            if (isError)
            {
                ToastIconBadge.Background = new SolidColorBrush(isDarkToast
                    ? ColorHelper.FromArgb(48, 248, 113, 113)
                    : ColorHelper.FromArgb(30, 220, 38, 38));
                ToastIcon.Glyph = "\uEA39";
                ToastIcon.Foreground = new SolidColorBrush(isDarkToast
                    ? ColorHelper.FromArgb(255, 252, 165, 165)
                    : ColorHelper.FromArgb(255, 185, 28, 28));
                ToastHost.BorderBrush = new SolidColorBrush(isDarkToast
                    ? ColorHelper.FromArgb(90, 248, 113, 113)
                    : ColorHelper.FromArgb(90, 220, 38, 38));
            }
            else
            {
                ToastIconBadge.Background = new SolidColorBrush(isDarkToast
                    ? ColorHelper.FromArgb(44, 52, 211, 153)
                    : ColorHelper.FromArgb(28, 5, 150, 105));
                ToastIcon.Glyph = "\uE73E";
                ToastIcon.Foreground = new SolidColorBrush(isDarkToast
                    ? ColorHelper.FromArgb(255, 110, 231, 183)
                    : ColorHelper.FromArgb(255, 4, 120, 87));
                ToastHost.BorderBrush = new SolidColorBrush(isDarkToast
                    ? ColorHelper.FromArgb(54, 255, 255, 255)
                    : ColorHelper.FromArgb(28, 0, 0, 0));
            }

            if (!string.IsNullOrWhiteSpace(title))
            {
                ToastTitleText.Text = title;
                ToastTitleText.Visibility = Visibility.Visible;
            }
            else
            {
                ToastTitleText.Visibility = Visibility.Collapsed;
            }
            ToastMessageText.Text = message;

            _toastStoryboard?.Stop();
            _toastStoryboard = null;

            ToastHost.Visibility = Visibility.Visible;
            ToastHost.Opacity = 0;
            ToastTransform.TranslateY = 24;
            ToastTransform.ScaleX = 0.94;
            ToastTransform.ScaleY = 0.94;

            var ease = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 5 };
            var sb = new Storyboard();

            var op = new DoubleAnimation { From = 0, To = 1, Duration = new Duration(TimeSpan.FromMilliseconds(200)), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            Storyboard.SetTarget(op, ToastHost);
            Storyboard.SetTargetProperty(op, "Opacity");
            sb.Children.Add(op);

            var ty = new DoubleAnimation { From = 24, To = 0, Duration = new Duration(TimeSpan.FromMilliseconds(280)), EasingFunction = ease };
            Storyboard.SetTarget(ty, ToastTransform);
            Storyboard.SetTargetProperty(ty, "TranslateY");
            sb.Children.Add(ty);

            var sx = new DoubleAnimation { From = 0.94, To = 1.0, Duration = new Duration(TimeSpan.FromMilliseconds(280)), EasingFunction = ease };
            Storyboard.SetTarget(sx, ToastTransform);
            Storyboard.SetTargetProperty(sx, "ScaleX");
            sb.Children.Add(sx);

            var sy = new DoubleAnimation { From = 0.94, To = 1.0, Duration = new Duration(TimeSpan.FromMilliseconds(280)), EasingFunction = ease };
            Storyboard.SetTarget(sy, ToastTransform);
            Storyboard.SetTargetProperty(sy, "ScaleY");
            sb.Children.Add(sy);

            _toastStoryboard = sb;
            sb.Begin();

            await Task.Delay(isError ? 4500 : 2800);
            if (gen == _toastGen)
            {
                HideToastAnimated();
            }
        }
        catch { }
    }

    private void HideToastAnimated()
    {
        if (!_toastHostLoaded || ToastHost is null) return;
        try
        {
            if (ToastHost.Visibility != Visibility.Visible) return;

            _toastStoryboard?.Stop();
            _toastStoryboard = null;

            var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
            var dur = new Duration(TimeSpan.FromMilliseconds(190));
            var sb = new Storyboard();

            var op = new DoubleAnimation { From = ToastHost.Opacity, To = 0, Duration = dur, EasingFunction = ease };
            Storyboard.SetTarget(op, ToastHost);
            Storyboard.SetTargetProperty(op, "Opacity");
            sb.Children.Add(op);

            var ty = new DoubleAnimation { From = ToastTransform.TranslateY, To = 16, Duration = dur, EasingFunction = ease };
            Storyboard.SetTarget(ty, ToastTransform);
            Storyboard.SetTargetProperty(ty, "TranslateY");
            sb.Children.Add(ty);

            var sx = new DoubleAnimation { From = ToastTransform.ScaleX, To = 0.96, Duration = dur, EasingFunction = ease };
            Storyboard.SetTarget(sx, ToastTransform);
            Storyboard.SetTargetProperty(sx, "ScaleX");
            sb.Children.Add(sx);

            var sy = new DoubleAnimation { From = ToastTransform.ScaleY, To = 0.96, Duration = dur, EasingFunction = ease };
            Storyboard.SetTarget(sy, ToastTransform);
            Storyboard.SetTargetProperty(sy, "ScaleY");
            sb.Children.Add(sy);

            long hideGen = _toastGen;
            sb.Completed += (_, _) =>
            {
                if (hideGen == _toastGen)
                    ToastHost.Visibility = Visibility.Collapsed;
            };

            _toastStoryboard = sb;
            sb.Begin();
        }
        catch
        {
            ToastHost.Visibility = Visibility.Collapsed;
        }
    }

    private void RenderEmptyMessage(string msg)
    {
        MainContentStack.Children.Add(new TextBlock
        {
            Text = msg,
            Style = (Style)Application.Current.Resources["BodyTextBlockStyle"],
            Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary),
            Margin = new Thickness(0, 12, 0, 0)
        });
    }

    // ==================== PLAYBACK & HUGE SMOOTH GPU-ANIMATED LYRICS ====================
    private void PlayListAsQueue(List<TrackDto> tracks, int startIndex)
    {
        if (tracks is null || tracks.Count == 0) return;

        var (playable, mappedStart) = QueueHelper.BuildPlayableQueue(tracks, startIndex, t => t.VideoId);
        if (playable.Count == 0 || mappedStart < 0) return;

        var targetTrack = playable[mappedStart];

        // Suppress N+1 redundant CollectionChanged renders when loading large playlists!
        _suppressQueueSync = true;
        try
        {
            _queue.Clear();
            foreach (var t in playable) _queue.Add(t);
        }
        finally
        {
            _suppressQueueSync = false;
        }

        // CRITICAL: Set _currentTrack BEFORE SyncQueueIndexAndRender() so it resolves the NEW track's index
        // instead of searching for the previous song and setting _queueIndex = -1!
        _currentTrack = targetTrack;
        _queueIndex = mappedStart;
        SyncQueueIndexAndRender();
        _ = PlayTrackAsync(targetTrack, resetQueue: false);
    }

    private async Task PlayTrackAsync(TrackDto track, bool resetQueue, double startSecs = 0, bool isResume = false)
    {
        try
        {
            await PlayTrackCoreAsync(track, resetQueue, startSecs, isResume);
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"PlayTrackAsync EXCEPTION for {track?.VideoId}: {ex}");
            EnsurePlaybackErrorBarLoaded();
            if (_playbackErrorBarLoaded)
            {
                PlaybackErrorBar.Message = ex.Message;
                PlaybackErrorBar.IsOpen = true;
            }
        }
    }

    private async Task PlayTrackCoreAsync(TrackDto track, bool resetQueue, double startSecs = 0, bool isResume = false)
    {
        if (track is null || string.IsNullOrWhiteSpace(track.VideoId)) return;

        // Guard against rapid duplicate triggers (e.g. double-click or suggestion events)
        var now = DateTime.UtcNow;
        if (_lastPlayedVideoId == track.VideoId && (now - _lastPlayedAt).TotalMilliseconds < 300)
            return;
        _lastPlayedVideoId = track.VideoId;
        _lastPlayedAt = now;
        long playGen = ++_playGeneration;
        var title = track.Title ?? "";
        var artist = track.Artist ?? "";
        double clampedStart = Math.Max(0, startSecs);
        _restoredPendingSeekSecs = 0;
        AudioQualityHelper.LogDiagnostic($"PlayTrack [{track.VideoId}] '{title}' (signedIn={_account.SignedIn}, quality={_settings.AudioQuality}, premium={ShouldUsePremiumMaxAudio()}, start={clampedStart:0.0}s, resume={isResume})");

        bool sameTrack = _currentTrack?.VideoId == track.VideoId;
        _currentTrack = track;
        _currentQualityLabel = string.Empty;
        UpdateRenderedTrackRowsNowPlaying();
        _durationSecs = track.DurationSecs > 0
            ? track.DurationSecs
            : (isResume && sameTrack && _durationSecs > 1 ? _durationSecs : 1);
        _lastDisplayedSecond = -1;
        _lastDisplayedDuration = -1;
        double clampedPos = Math.Clamp(clampedStart, 0, Math.Max(1, _durationSecs));
        SeekSlider.Maximum = Math.Max(1, _durationSecs);
        SeekSlider.Value = clampedPos;
        CurrentTimeText.Text = FormatTime(clampedPos);
        TotalTimeText.Text = !string.IsNullOrEmpty(track.DurationText) ? track.DurationText : FormatTime(_durationSecs);

        _recentTracks.RemoveAll(t => t.VideoId == track.VideoId);
        _recentTracks.Insert(0, track);
        if (_recentTracks.Count > PlaybackStateStore.MaxPersistedRecentTracks)
            _recentTracks.RemoveRange(PlaybackStateStore.MaxPersistedRecentTracks, _recentTracks.Count - PlaybackStateStore.MaxPersistedRecentTracks);

        RecordRecentlyPlayedKey(track.VideoId);
        RecordRecentlyPlayedKey(track.AlbumBrowseId);
        if (_activePage == "collection")
            RecordRecentlyPlayedKey(_activeCollectionBrowseId);

        if (resetQueue)
        {
            _suppressQueueSync = true;
            try
            {
                _queue.Clear();
                _queue.Add(track);
            }
            finally
            {
                _suppressQueueSync = false;
            }
            _queueIndex = 0;
            SyncQueueIndexAndRender();
        }
        else
        {
            UpdateQueueActiveHighlight();
        }

        TrackTitleText.Text = title;
        PopulateTrackArtistsPanel(track);
        if (_compactPlayerBarLoaded)
        {
            CompactTitleText.Text = title;
            CompactArtistText.Text = artist;
            CompactProgressBar.Value = _durationSecs > 0 ? (clampedPos / _durationSecs) * 100.0 : 0;
        }
        if (_lyricsStageLoaded)
        {
            LyricsMiniTitle.Text = title;
            LyricsMiniArtist.Text = artist;
        }

        Task lyricsTask = Task.CompletedTask;
        if (!isResume)
        {
            // Animate text immediately and smoothly reveal album cover AFTER pixels decode (zero harsh pop!)
            PlayMetaTransitionAnimation();

            // Instant RAM preload hit for high-res album cover (0 ms decode pop!)
            var coverUrl = !string.IsNullOrEmpty(track.HighResThumbnailUrl)
                ? track.HighResThumbnailUrl
                : track.ThumbnailUrl;
            BitmapImage? preloadedBmp = (_preloadedVideoId == track.VideoId && _preloadedCoverUrl == coverUrl)
                ? _preloadedCover
                : null;
            LyricsPayloadDto? preloadedLyrics = (_preloadedVideoId == track.VideoId)
                ? _preloadedLyrics
                : null;
            if (_preloadedVideoId == track.VideoId)
            {
                _preloadedVideoId = null;
                _preloadedCover = null;
                _preloadedCoverUrl = null;
                _preloadedLyrics = null;
            }

            if (preloadedBmp is not null)
            {
                _coverRevealStoryboard?.Stop();
                CoverImage.Source = preloadedBmp;
                if (_compactPlayerBarLoaded)
                {
                    CompactCoverImage.Source = preloadedBmp;
                    CompactCoverPlaceholder.Visibility = Visibility.Collapsed;
                }
                if (_lyricsStageLoaded)
                    LyricsMiniCover.Source = preloadedBmp;
                CoverPlaceholderIcon.Visibility = Visibility.Collapsed;
                PlayCoverRevealAnimation();
            }
            else if (Uri.TryCreate(coverUrl, UriKind.Absolute, out var coverUri))
            {
                var animTrackId = track.VideoId;
                bool revealed = false;

                _coverRevealStoryboard?.Stop();
                CoverAnimatedHost.Opacity = 0;

                var bmp = new BitmapImage
                {
                    DecodePixelType = DecodePixelType.Logical,
                    DecodePixelWidth = 320
                };
                RoutedEventHandler? onOpened = null;
                ExceptionRoutedEventHandler? onFailed = null;
                void TriggerRevealOnce()
                {
                    if (onOpened is not null) { bmp.ImageOpened -= onOpened; onOpened = null; }
                    if (onFailed is not null) { bmp.ImageFailed -= onFailed; onFailed = null; }
                    if (revealed || _isWindowClosed || _currentTrack?.VideoId != animTrackId) return;
                    revealed = true;
                    PlayCoverRevealAnimation();
                }
                onOpened = (_, _) => TriggerRevealOnce();
                onFailed = (_, _) => TriggerRevealOnce();
                bmp.ImageOpened += onOpened;
                bmp.ImageFailed += onFailed;
                bmp.UriSource = coverUri;

                CoverImage.Source = bmp;
                if (_compactPlayerBarLoaded)
                {
                    CompactCoverImage.Source = bmp;
                    CompactCoverPlaceholder.Visibility = Visibility.Collapsed;
                }
                if (_lyricsStageLoaded)
                    LyricsMiniCover.Source = bmp;
                CoverPlaceholderIcon.Visibility = Visibility.Collapsed;

                // Safety fallback in case a cached image skips ImageOpened
                _ = Task.Run(async () =>
                {
                    await Task.Delay(350);
                    if (_isWindowClosed) return;
                    DispatcherQueue.TryEnqueue(TriggerRevealOnce);
                });
            }
            else
            {
                CoverImage.Source = null;
                if (_compactPlayerBarLoaded)
                {
                    CompactCoverImage.Source = null;
                    CompactCoverPlaceholder.Visibility = Visibility.Visible;
                }
                if (_lyricsStageLoaded)
                    LyricsMiniCover.Source = null;
                CoverPlaceholderIcon.Visibility = Visibility.Visible;
                PlayCoverRevealAnimation();
            }

            ApplyCoverStyleVisuals();
            UpdateAmbientColorFromCoverUrl(coverUrl);
            lyricsTask = LoadLyricsForTrackAsync(track, playGen, preloadedLyrics);
        }
        else if (_syncedLines.Count == 0 && _plainLyricsLines.Count == 0)
        {
            lyricsTask = LoadLyricsForTrackAsync(track, playGen);
        }

        if (_playbackErrorBarLoaded && PlaybackErrorBar is not null)
            PlaybackErrorBar.IsOpen = false;
        UpdateSmtcMetadata(track);
        UpdateLikeButtonState();
        SyncBottomBarTrackMeta(title, artist, CoverImage.Source);
        SyncBottomBarTimeline(clampedPos, _durationSecs, forceDuration: true);
        if (_isFullScreen)
            SyncFullScreenState();
        if (_isMiniPlayer)
            SyncMiniPlayerState();

        Task<List<TrackDto>>? upNextTask = resetQueue ? CoreBridge.GetUpNextAsync(track.VideoId) : null;

        // Route playback: Signed-in + Maximum quality -> Dedicated off-screen 480x360 PremiumAudioWindow (movie_player 256 kbps)!
        // Otherwise -> 100% Native Pure Rust WASAPI engine!
        if (ShouldUsePremiumMaxAudio())
        {
            CoreBridge.Stop();
            _usePremiumWebAudio = true;
            _premiumEverPlayed = false;
            _premiumEndedHandled = false;
            _premiumActiveVideoId = track.VideoId;
            _premiumDesiredStatus = null;
            _premiumLastPos = clampedPos;
            _premiumLastTick = 0;
            _premiumResumeTargetSecs = clampedPos > 0.5 ? clampedPos : 0;
            _premiumResumeStartedAtUtc = DateTime.UtcNow;
            _lastLoggedAfmt = string.Empty;
            _playbackStatus = "loading";
            UpdateTransportUi("loading", "256 kbps", null);

            var host = GetOrCreatePremiumWindow();
            bool ready = await host.EnsureReadyAsync();
            if (playGen != _playGeneration) return;

            if (ready)
            {
                await host.PlayVideoAsync(track.VideoId, _volume, _isMuted, clampedStart);
                if (playGen != _playGeneration) return;

                // Watchdog ONLY triggers if track NEVER started playing (status still "loading") — NEVER interrupts user pause!
                var watchVid = track.VideoId;
                var watchDur = track.DurationSecs;
                _ = Task.Run(async () =>
                {
                    await Task.Delay(10000);
                    DispatcherQueue.TryEnqueue(async () =>
                    {
                        try
                        {
                            if (playGen == _playGeneration
                                && _usePremiumWebAudio
                                && !_premiumEverPlayed
                                && _playbackStatus == "loading"
                                && _currentTrack?.VideoId == watchVid)
                            {
                                AudioQualityHelper.LogDiagnostic($"Watchdog triggered after 10s for {watchVid} (stuck loading) -> falling back to Rust WASAPI");
                                _usePremiumWebAudio = false;
                                await StopPremiumWebAudioAsync();
                                if (playGen != _playGeneration) return;
                                await StartNativeRustPlaybackAsync(watchVid, watchDur, 0, playGen, allowWebFallback: false);
                            }
                        }
                        catch (Exception ex)
                        {
                            AudioQualityHelper.LogDiagnostic($"Watchdog fallback error: {ex.Message}");
                        }
                    });
                });
            }
            else
            {
                AudioQualityHelper.LogDiagnostic($"PremiumAudioWindow not ready for {track.VideoId} -> Rust WASAPI");
                _usePremiumWebAudio = false;
                await StartNativeRustPlaybackAsync(track.VideoId, track.DurationSecs, clampedStart, playGen, allowWebFallback: false);
            }
        }
        else
        {
            _usePremiumWebAudio = false;
            await StopPremiumWebAudioAsync();
            if (playGen != _playGeneration) return;
            await StartNativeRustPlaybackAsync(track.VideoId, track.DurationSecs, clampedStart, playGen);
        }

        SavePlaybackSession();

        await lyricsTask;

        if (upNextTask is not null)
        {
            var upNext = await upNextTask;
            if (playGen == _playGeneration && _currentTrack?.VideoId == track.VideoId && upNext.Count > 0)
            {
                _suppressQueueSync = true;
                try
                {
                    foreach (var item in upNext)
                    {
                        if (!string.IsNullOrWhiteSpace(item.VideoId) && !_queue.Any(q => q.VideoId == item.VideoId))
                            _queue.Add(item);
                    }
                }
                finally
                {
                    _suppressQueueSync = false;
                }
                SyncQueueIndexAndRender();
                SavePlaybackSession();
            }
        }

        // Automatically preload the next queued track (RAM only, 0 disk writes!)
        if (playGen == _playGeneration && _currentTrack?.VideoId == track.VideoId)
        {
            ScheduleNextTrackPreload();
        }
    }

    private async Task StartNativeRustPlaybackAsync(
        string videoId,
        double durationSecs,
        double clampedStart,
        long playGen,
        bool allowWebFallback = true)
    {
        _playbackStatus = "loading";
        _nativePlayInFlight = true;
        UpdateTransportUi("loading", "", null);
        UpdateSmtcStatus("loading");
        try
        {
            var (streamInfo, playErr) = await CoreBridge.PlayAsync(videoId, durationSecs);
            if (playGen != _playGeneration) return;

            if (!string.IsNullOrEmpty(playErr))
            {
                AudioQualityHelper.LogDiagnostic($"Native PlayAsync ERROR [{videoId}]: {playErr}");

                // Automatic seamless WebView2 audio fallback when YouTube flags an IP/account with
                // "Sign in to confirm you're not a bot" (LOGIN_REQUIRED) or blocks direct native streams (403/Unplayable).
                // Shares the exact signed-in Chromium session + real BotGuard PO-Token so playback ALWAYS succeeds!
                if (allowWebFallback && _webFallbackAttemptedGen != playGen)
                {
                    _webFallbackAttemptedGen = playGen;
                    if (await TrySeamlessWebAudioFallbackAsync(videoId, clampedStart, playGen, playErr))
                        return;
                }

                _playbackStatus = "error";
                UpdateTransportUi("error", "", playErr);
                UpdateSmtcStatus("stopped");
                return;
            }
            AudioQualityHelper.LogDiagnostic($"Native PlayAsync OK [{videoId}]: itag={streamInfo?.Itag}, kbps={streamInfo?.BitrateKbps}, dur={streamInfo?.DurationSecs:0.0}s");

            if (streamInfo is not null && streamInfo.DurationSecs > 0.5)
                _durationSecs = streamInfo.DurationSecs;

            if (clampedStart > 1.0)
                CoreBridge.Seek(clampedStart);

            if (_playbackStatus is not ("playing" or "loading"))
                _playbackStatus = "loading";
            SyncPollTimerState();
        }
        finally
        {
            if (playGen == _playGeneration)
                _nativePlayInFlight = false;
        }
    }

    private async Task<bool> TrySeamlessWebAudioFallbackAsync(
        string videoId,
        double startSecs,
        long playGen,
        string? originalErr)
    {
        try
        {
            AudioQualityHelper.LogDiagnostic($"Native playback failed for {videoId} ({originalErr}) -> seamless signed-in Web Audio fallback");
            _playbackStatus = "loading";
            UpdateTransportUi("loading", "", null);
            UpdateSmtcStatus("loading");

            var pw = GetOrCreatePremiumWindow();
            if (await pw.EnsureReadyAsync() && playGen == _playGeneration)
            {
                _usePremiumWebAudio = true;
                _premiumActiveVideoId = videoId;
                _premiumEverPlayed = false;
                _premiumEndedHandled = false;
                _premiumDesiredStatus = "playing";
                _premiumLastPos = Math.Max(0, startSecs);
                _premiumLastTick = Stopwatch.GetTimestamp();
                _premiumTransportLockUntilUtc = DateTime.UtcNow.AddMilliseconds(900);
                await pw.PlayVideoAsync(videoId, _volume, _isMuted, Math.Max(0, startSecs));
                SyncPollTimerState();
                return true;
            }
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"Seamless Web Audio fallback failed [{videoId}]: {ex.Message}");
        }

        if (playGen == _playGeneration && !_usePremiumWebAudio)
        {
            _playbackStatus = "error";
            UpdateTransportUi("error", "", originalErr ?? L10n.Get("playback_error"));
            UpdateSmtcStatus("stopped");
        }
        return false;
    }

    private void ClearVolatilePreload()
    {
        _preloadGeneration++;
        _preloadedVideoId = null;
        _preloadedLyrics = null;
        _preloadedCover = null;
        _preloadedCoverUrl = null;
        if (_premiumWindow is not null)
            _ = _premiumWindow.ClearPreloadAsync();
    }

    /// Automatically preloads ONLY the single next queued track into volatile RAM:
    /// - Premium mode: preloads /youtubei/v1/player 256kbps metadata + warms first 256KB stream chunk in WebView2 RAM!
    /// - Rust mode: preloads decoded audio bytes in Rust volatile RAM!
    /// - Both modes: preloads lyrics + high-res cover art in RAM. Zero disk writes!
    private void ScheduleNextTrackPreload(int delayMs = 1200)
    {
        int nextIdx = QueueHelper.PeekNextTrackIndex(_queue.Count, _queueIndex, _shuffle, _repeatMode);
        if (nextIdx < 0 || nextIdx >= _queue.Count) return;

        var nextTrack = _queue[nextIdx];
        if (string.IsNullOrWhiteSpace(nextTrack.VideoId)) return;
        if (_preloadedVideoId == nextTrack.VideoId && _preloadedLyrics is not null) return;

        long preloadGen = ++_preloadGeneration;
        var nextVid = nextTrack.VideoId;
        var nextTitle = nextTrack.Title ?? "";
        var nextArtist = nextTrack.Artist ?? "";
        var nextDur = nextTrack.DurationSecs;
        var nextCoverUrl = !string.IsNullOrEmpty(nextTrack.HighResThumbnailUrl)
            ? nextTrack.HighResThumbnailUrl
            : nextTrack.ThumbnailUrl;
        bool usePremiumPreload = ShouldUsePremiumMaxAudio();

        _ = Task.Run(async () =>
        {
            try
            {
                if (delayMs > 0) await Task.Delay(delayMs);
                if (preloadGen != _preloadGeneration) return;

                // 1. Preload next audio stream into volatile RAM (Premium WebView2 OR Rust WASAPI!)
                if (usePremiumPreload)
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (preloadGen == _preloadGeneration && _premiumWindow is not null)
                            _ = _premiumWindow.PreloadVideoAsync(nextVid);
                    });
                }
                else
                {
                    CoreBridge.PreloadAudio(nextVid);
                }

                // 2. Preload synced/plain lyrics into RAM
                var lyrics = await CoreBridge.GetLyricsAsync(nextVid, nextTitle, nextArtist, nextDur);
                if (preloadGen != _preloadGeneration) return;

                // 3. Pre-decode high-res cover art on UI thread & store single volatile RAM slot
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (preloadGen != _preloadGeneration) return;
                    _preloadedVideoId = nextVid;
                    _preloadedLyrics = lyrics;
                    _preloadedCoverUrl = nextCoverUrl;
                    _preloadedCover = Uri.TryCreate(nextCoverUrl, UriKind.Absolute, out var uri)
                        ? MemoryHelper.CreateBoundedBitmap(uri, 280)
                        : null;
                });
            }
            catch { }
        });
    }

    private void SyncLoadedLyricsStageUi()
    {
        if (!_lyricsStageLoaded) return;

        LyricsLinesPanel.Children.Clear();
        _lyricControls.Clear();
        LyricsProgressRing.IsActive = _lyricsLoading;
        LyricsProgressRing.Visibility = _lyricsLoading ? Visibility.Visible : Visibility.Collapsed;

        if (_lyricsLoading)
        {
            LyricsScrollView.Visibility = Visibility.Collapsed;
            LyricsEmptyText.Visibility = Visibility.Collapsed;
            return;
        }

        if (_syncedLines.Count > 0)
        {
            BuildSyncedLyricsUi(_syncedLines);
            LyricsScrollView.Visibility = Visibility.Visible;
            LyricsEmptyText.Visibility = Visibility.Collapsed;
            ApplyPlainLyricsPersonalization(LyricsLinesPanel, "sidebar");
            _wheelRouter?.ResetTarget(LyricsScrollView);
            LyricsScrollView.ScrollTo(0, 0, new ScrollingScrollOptions(ScrollingAnimationMode.Disabled));
            UpdateActiveLyricLine(GetCurrentLyricPositionSecs(), forceScroll: true);
            return;
        }

        if (_plainLyricsLines.Count > 0)
        {
            foreach (var l in _plainLyricsLines)
            {
                LyricsLinesPanel.Children.Add(new TextBlock
                {
                    Text = l,
                    FontSize = 22,
                    FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = GetThemeBrush(ThemeBrushKind.TextSecondary),
                    Margin = new Thickness(6, 4, 6, 4)
                });
            }
            LyricsScrollView.Visibility = Visibility.Visible;
            LyricsEmptyText.Visibility = Visibility.Collapsed;
            ApplyPlainLyricsPersonalization(LyricsLinesPanel, "sidebar");
            _wheelRouter?.ResetTarget(LyricsScrollView);
            LyricsScrollView.ScrollTo(0, 0, new ScrollingScrollOptions(ScrollingAnimationMode.Disabled));
            return;
        }

        LyricsScrollView.Visibility = Visibility.Collapsed;
        LyricsEmptyText.Text = string.IsNullOrWhiteSpace(_lyricsEmptyMessage)
            ? L10n.Get("lyrics_not_found")
            : _lyricsEmptyMessage;
        LyricsEmptyText.Visibility = Visibility.Visible;
    }

    private async Task LoadLyricsForTrackAsync(TrackDto track, long playGen, LyricsPayloadDto? preloaded = null)
    {
        _lyricsLoading = true;
        _syncedLines.Clear();
        _plainLyricsLines.Clear();
        _lyricsEmptyMessage = string.Empty;
        _lyricControls.Clear();
        _fsLyricControls.Clear();
        _miniLyricControls.Clear();
        _activeLyricIndex = -1;
        if (_lyricsStageLoaded)
        {
            LyricsLinesPanel.Children.Clear();
            LyricsScrollView.Visibility = Visibility.Collapsed;
            LyricsEmptyText.Visibility = Visibility.Collapsed;
        }

        // If lyrics aren't preloaded yet, hide Lyrics tabs across Normal, Mini-Player, and Fullscreen
        // until we confirm this track actually has lyrics.
        if (preloaded is null)
        {
            SetLyricsAvailability(hasLyrics: false, isLoading: true);
        }

        LyricsPayloadDto payload;
        if (preloaded is not null)
        {
            if (_lyricsStageLoaded)
            {
                LyricsProgressRing.IsActive = false;
                LyricsProgressRing.Visibility = Visibility.Collapsed;
            }
            payload = preloaded;
        }
        else
        {
            if (_lyricsStageLoaded)
            {
                LyricsProgressRing.IsActive = true;
                LyricsProgressRing.Visibility = Visibility.Visible;
            }
            payload = await CoreBridge.GetLyricsAsync(track.VideoId, track.Title, track.Artist, track.DurationSecs);
            if (playGen != _playGeneration || _currentTrack?.VideoId != track.VideoId) return;
            if (_lyricsStageLoaded)
            {
                LyricsProgressRing.IsActive = false;
                LyricsProgressRing.Visibility = Visibility.Collapsed;
            }
        }
        _lyricsLoading = false;

        if (payload.Kind == "Synced" && payload.Data is JsonElement elem)
        {
            List<LyricLineDto>? lines = null;
            try { lines = elem.Deserialize<List<LyricLineDto>>(CoreBridge.JsonOptions); } catch { }
            if (lines is not null && lines.Count > 0)
            {
                _syncedLines = lines;
                if (_lyricsStageLoaded)
                    SyncLoadedLyricsStageUi();
                SetLyricsAvailability(hasLyrics: true);
                if (_isFullScreen && _fsSideMode == "lyrics")
                    RenderFullScreenLyrics();
                if (_isMiniPlayer && _miniMode == "lyrics")
                    RenderMiniLyrics();
                UpdateActiveLyricLine(GetCurrentLyricPositionSecs(), forceScroll: true);
                return;
            }
        }
        else if (payload.Kind == "Plain" && payload.Data is JsonElement plainElem)
        {
            List<string>? lines = null;
            try { lines = plainElem.Deserialize<List<string>>(CoreBridge.JsonOptions); } catch { }
            if (lines is not null && lines.Count > 0)
            {
                _plainLyricsLines = lines;
                if (_lyricsStageLoaded)
                    SyncLoadedLyricsStageUi();
                SetLyricsAvailability(hasLyrics: true);
                if (_isFullScreen && _fsSideMode == "lyrics")
                    RenderFullScreenLyrics();
                if (_isMiniPlayer && _miniMode == "lyrics")
                    RenderMiniLyrics();
                UpdateActiveLyricLine(GetCurrentLyricPositionSecs(), forceScroll: true);
                return;
            }
        }
        else if (payload.Kind == "Instrumental")
        {
            _lyricsEmptyMessage = L10n.Get("lyrics_instrumental");
            if (_lyricsStageLoaded)
            {
                LyricsEmptyText.Text = _lyricsEmptyMessage;
                LyricsEmptyText.Visibility = Visibility.Visible;
            }
            SetLyricsAvailability(hasLyrics: false);
            return;
        }

        _lyricsEmptyMessage = L10n.Get("lyrics_not_found");
        if (_lyricsStageLoaded)
        {
            LyricsEmptyText.Text = _lyricsEmptyMessage;
            LyricsEmptyText.Visibility = Visibility.Visible;
        }
        SetLyricsAvailability(hasLyrics: false);
    }

    private void BuildSyncedLyricsUi(List<LyricLineDto> lines)
    {
        LyricsLinesPanel.Children.Clear();
        _lyricControls.Clear();

        var lyricFontSize = GetPersonalizedLyricFontSize();
        var lyricLineHeight = GetPersonalizedLyricLineHeight();
        var lyricAlign = GetPersonalizedLyricTextAlignment();
        var lyricOrigin = GetPersonalizedLyricOrigin();

        foreach (var line in lines)
        {
            var timeTarget = line.TimeSecs;
            var grid = new Grid { ColumnSpacing = 12 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var accentBar = new Border
            {
                Width = 4,
                CornerRadius = new CornerRadius(2),
                Background = GetActiveAccentBrush(),
                Opacity = 0.0,
                Visibility = lyricAlign == TextAlignment.Center ? Visibility.Collapsed : Visibility.Visible
            };

            var scale = new ScaleTransform { ScaleX = 0.86, ScaleY = 0.86 };
            var txt = new TextBlock
            {
                Text = line.Text,
                FontSize = lyricFontSize,
                FontWeight = FontWeights.Bold,
                Foreground = GetThemeBrush(ThemeBrushKind.TextPrimary),
                LineHeight = lyricLineHeight,
                TextAlignment = lyricAlign,
                HorizontalAlignment = lyricAlign == TextAlignment.Center ? HorizontalAlignment.Center : HorizontalAlignment.Left,
                TextWrapping = TextWrapping.WrapWholeWords,
                Opacity = 0.48,
                RenderTransformOrigin = lyricOrigin,
                RenderTransform = scale
            };

            Grid.SetColumn(accentBar, 0);
            Grid.SetColumn(txt, 1);
            grid.Children.Add(accentBar);
            grid.Children.Add(txt);

            var btn = new Button
            {
                Content = grid,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Background = GetTransparentBrush(),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(8, 8, 16, 8),
                IsTabStop = false
            };
            btn.Click += (_, _) =>
            {
                SeekCurrent(timeTarget);
                if (_playbackStatus == "paused") ResumeCurrent();
                UpdateActiveLyricLine(timeTarget, forceScroll: true);
            };

            LyricsLinesPanel.Children.Add(btn);
            var sideRow = new LyricRowVisual
            {
                Button = btn,
                RowGrid = grid,
                AccentBar = accentBar,
                Text = txt,
                Scale = scale
            };
            ApplyLyricRowPersonalization(sideRow, "sidebar");
            WireLyricHoverPeek(sideRow);
            _lyricControls.Add(sideRow);
        }
    }

    private static void AnimateLyricRow(LyricRowVisual row, double targetOpacity, double targetScale, double targetBarOpacity, bool instant = false)
    {
        if (!instant
            && Math.Abs(row.LastAppliedOpacity - targetOpacity) < 0.005
            && Math.Abs(row.LastAppliedScale - targetScale) < 0.005
            && Math.Abs(row.LastAppliedBarOpacity - targetBarOpacity) < 0.005)
        {
            return;
        }

        row.LastAppliedOpacity = targetOpacity;
        row.LastAppliedScale = targetScale;
        row.LastAppliedBarOpacity = targetBarOpacity;

        row.ActiveStoryboard?.Stop();
        row.ActiveStoryboard = null;

        if (instant)
        {
            row.Text.Opacity = targetOpacity;
            row.Scale.ScaleX = targetScale;
            row.Scale.ScaleY = targetScale;
            row.AccentBar.Opacity = targetBarOpacity;
            return;
        }

        // Persist target values as local values once complete so a subsequent Stop() never snaps back to stale defaults
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var sb = new Storyboard { FillBehavior = FillBehavior.HoldEnd };

        void Add(DependencyObject target, string prop, double to)
        {
            var anim = new DoubleAnimation
            {
                To = to,
                Duration = new Duration(TimeSpan.FromMilliseconds(280)),
                EasingFunction = ease
            };
            Storyboard.SetTarget(anim, target);
            Storyboard.SetTargetProperty(anim, prop);
            sb.Children.Add(anim);
        }

        Add(row.Text, "Opacity", targetOpacity);
        Add(row.Scale, "ScaleX", targetScale);
        Add(row.Scale, "ScaleY", targetScale);
        Add(row.AccentBar, "Opacity", targetBarOpacity);
        sb.Completed += (_, _) =>
        {
            if (!ReferenceEquals(row.ActiveStoryboard, sb)) return;
            row.Text.Opacity = targetOpacity;
            row.Scale.ScaleX = targetScale;
            row.Scale.ScaleY = targetScale;
            row.AccentBar.Opacity = targetBarOpacity;
        };
        row.ActiveStoryboard = sb;
        sb.Begin();
    }

    private double GetCurrentLyricPositionSecs()
    {
        if (_playbackStatus == "stopped" && _restoredPendingSeekSecs > 0.1)
            return _restoredPendingSeekSecs;
        if (_usePremiumWebAudio && _playbackStatus == "playing" && _premiumLastTick > 0)
        {
            double elapsed = (Stopwatch.GetTimestamp() - _premiumLastTick) / (double)Stopwatch.Frequency;
            return Math.Clamp(_premiumLastPos + Math.Clamp(elapsed, 0, 1.0), 0, Math.Max(1, _durationSecs));
        }
        return SeekSlider.Value;
    }

    private void UpdateActiveLyricLine(double positionSecs, bool forceScroll = false)
    {
        double pos = positionSecs + 0.18;
        int active = -1;
        for (int i = 0; i < _syncedLines.Count; i++)
        {
            if (_syncedLines[i].TimeSecs <= pos) active = i;
            else break;
        }

        if (active == _activeLyricIndex && !forceScroll) return;
        _activeLyricIndex = active;
        int scrollGen = ++_lyricsScrollGen;

        bool depthFocus = _personalization.LyricsDepthFocus;

        void ApplyListVisuals(List<LyricRowVisual> list, Brush activeBg, double pastOp, double futureOp, double pastScale, double futureScale)
        {
            for (int i = 0; i < list.Count; i++)
            {
                var row = list[i];
                if (i == active)
                {
                    row.TargetOpacity = 1.0;
                    AnimateLyricRow(row, targetOpacity: 1.0, targetScale: 1.00, targetBarOpacity: 1.0, instant: forceScroll);
                    if (row.LastAppliedActive != true || forceScroll)
                    {
                        row.LastAppliedActive = true;
                        row.Button.Background = activeBg;
                    }
                }
                else
                {
                    int dist = active >= 0 ? Math.Abs(i - active) : 1;
                    bool isPast = active >= 0 && i < active;
                    double op = depthFocus
                        ? dist switch
                        {
                            1 => isPast ? 0.30 : 0.44,
                            2 => isPast ? 0.16 : 0.24,
                            _ => 0.10
                        }
                        : (isPast ? pastOp : futureOp);
                    double sc = depthFocus
                        ? dist switch
                        {
                            1 => Math.Min(pastScale, 0.90),
                            2 => 0.85,
                            _ => 0.81
                        }
                        : (isPast ? pastScale : futureScale);

                    row.TargetOpacity = op;
                    AnimateLyricRow(row, targetOpacity: row.IsPointerOver ? 0.94 : op, targetScale: sc, targetBarOpacity: 0.0, instant: forceScroll);
                    if (row.LastAppliedActive != false || forceScroll)
                    {
                        row.LastAppliedActive = false;
                        row.Button.Background = GetTransparentBrush();
                    }
                }
            }
        }

        ApplyListVisuals(
            _lyricControls,
            GetThemeBrush(ThemeBrushKind.SubtleFillSecondary),
            pastOp: 0.26, futureOp: 0.50, pastScale: 0.84, futureScale: 0.86);

        void ScrollRowToCenter(ScrollView sv, Panel hostPanel, Button activeBtn)
        {
            void DoScroll(int remainingRetries)
            {
                if (scrollGen != _lyricsScrollGen) return;
                try
                {
                    sv.UpdateLayout();
                    double vpH = sv.ViewportHeight > 1.0 ? sv.ViewportHeight : sv.ActualHeight;
                    double rowH = activeBtn.ActualHeight;
                    double extentH = Math.Max(sv.ExtentHeight, hostPanel.ActualHeight);
                    double scrollableH = sv.ScrollableHeight;

                    bool notReady = vpH <= 1.0 || rowH <= 1.0 || (extentH > vpH + 4.0 && scrollableH <= 0.5);
                    if (notReady)
                    {
                        if (remainingRetries > 0)
                        {
                            _ = RetryLaterAsync(remainingRetries - 1);
                        }
                        return;
                    }

                    var transform = activeBtn.TransformToVisual(hostPanel);
                    var pt = transform.TransformPoint(new Windows.Foundation.Point(0, 0));
                    double rawTargetY = pt.Y + (rowH * 0.5) - (vpH * 0.5);
                    double maxY = Math.Max(0.0, scrollableH > 0.5 ? scrollableH : Math.Max(0.0, extentH - vpH));
                    double targetY = Math.Clamp(rawTargetY, 0.0, maxY);

                    _wheelRouter?.ResetTarget(sv);
                    var animMode = forceScroll ? ScrollingAnimationMode.Disabled : ScrollingAnimationMode.Enabled;
                    sv.ScrollTo(0, targetY, new ScrollingScrollOptions(animMode));

                    // WinUI 3 ScrollView can drop or clamp a ScrollTo() fired on the exact frame a panel
                    // transitions from Collapsed -> Visible while ScrollPresenter is attaching.
                    if (forceScroll && remainingRetries > 0)
                    {
                        _ = VerifyAndRetryAsync(targetY, remainingRetries - 1);
                    }
                }
                catch { }
            }

            async Task RetryLaterAsync(int nextRetries)
            {
                await Task.Delay(24);
                DispatcherQueue.TryEnqueue(() => DoScroll(nextRetries));
            }

            async Task VerifyAndRetryAsync(double expectedY, int nextRetries)
            {
                await Task.Delay(35);
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (scrollGen != _lyricsScrollGen) return;
                    try
                    {
                        if (Math.Abs(sv.VerticalOffset - expectedY) > 6.0)
                        {
                            DoScroll(nextRetries);
                        }
                    }
                    catch { }
                });
            }

            DoScroll(remainingRetries: forceScroll ? 8 : 2);
        }

        // Smooth native Composition ScrollView scroll centered on the active lyric line
        if (_lyricsStageLoaded && active >= 0 && active < _lyricControls.Count && LyricsStage.Visibility == Visibility.Visible)
        {
            ScrollRowToCenter(LyricsScrollView, LyricsLinesPanel, _lyricControls[active].Button);
        }

        // Mirror active lyric animation & real GPU depth blur in Full Screen Lyrics view
        if (_isFullScreen && _fsSideMode == "lyrics" && _fsLyricControls.Count > 0)
        {
            ApplyListVisuals(
                _fsLyricControls,
                FsSubtleFillBrush,
                pastOp: 0.25, futureOp: 0.50, pastScale: 0.86, futureScale: 0.88);

            if (active >= 0 && active < _fsLyricControls.Count)
            {
                ScrollRowToCenter(FsLyricsScrollView, FsLyricsLinesPanel, _fsLyricControls[active].Button);
            }
        }

        // Mirror active lyric animation & real GPU depth blur in Mini Player Lyrics view
        if (_isMiniPlayer && _miniMode == "lyrics" && _miniLyricControls.Count > 0)
        {
            ApplyListVisuals(
                _miniLyricControls,
                GetThemeBrush(ThemeBrushKind.SubtleFillSecondary),
                pastOp: 0.28, futureOp: 0.52, pastScale: 0.90, futureScale: 0.92);

            if (active >= 0 && active < _miniLyricControls.Count)
            {
                ScrollRowToCenter(MiniLyricsScrollView, MiniLyricsLinesPanel, _miniLyricControls[active].Button);
            }
        }
    }

    // ==================== UNIFIED TRANSPORT CONTROLS ====================
    private void PauseCurrent()
    {
        if (_usePremiumWebAudio && _premiumWindow is not null)
        {
            if (_playbackStatus == "playing" && _premiumLastTick > 0)
            {
                double elapsed = (Stopwatch.GetTimestamp() - _premiumLastTick) / (double)Stopwatch.Frequency;
                _premiumLastPos = Math.Clamp(_premiumLastPos + Math.Clamp(elapsed, 0, 1.0), 0, Math.Max(1, _durationSecs));
            }
            _premiumDesiredStatus = "paused";
            _premiumTransportLockUntilUtc = DateTime.UtcNow.AddMilliseconds(600);
            _playbackStatus = "paused";
            UpdateTransportUi("paused", "", null);
            UpdateSmtcStatus("paused");
            _ = _premiumWindow.PauseAsync();
        }
        else
        {
            CoreBridge.Pause();
            _playbackStatus = "paused";
            UpdateTransportUi("paused", "", null);
            UpdateSmtcStatus("paused");
        }
        SavePlaybackSession();
    }

    private void ResumeCurrent()
    {
        if (_playbackStatus == "stopped" && _currentTrack is not null)
        {
            _ = PlayTrackAsync(_currentTrack, resetQueue: false, startSecs: _restoredPendingSeekSecs, isResume: true);
            return;
        }
        if (_usePremiumWebAudio && _premiumWindow is not null)
        {
            _premiumEndedHandled = false;
            _premiumDesiredStatus = "playing";
            _premiumTransportLockUntilUtc = DateTime.UtcNow.AddMilliseconds(600);
            _premiumLastTick = Stopwatch.GetTimestamp();
            _playbackStatus = "playing";
            UpdateTransportUi("playing", "", null);
            UpdateSmtcStatus("playing");
            _ = _premiumWindow.ResumeAsync();
        }
        else
        {
            CoreBridge.Resume();
            _playbackStatus = "playing";
            UpdateTransportUi("playing", "", null);
            UpdateSmtcStatus("playing");
        }
    }

    private void ApplySeekPositionToUi(double posSecs)
    {
        double maxDur = Math.Max(1, _durationSecs);
        double clamped = Math.Clamp(posSecs, 0, maxDur);
        string formatted = FormatTime(clamped);
        _lastDisplayedSecond = (int)Math.Floor(clamped);

        if (!_isDraggingSeek)
            SeekSlider.Value = clamped;
        CurrentTimeText.Text = formatted;
        if (_compactPlayerBarLoaded && CompactProgressBar is not null)
            CompactProgressBar.Value = maxDur > 0 ? (clamped / maxDur) * 100.0 : 0;

        if (_fullScreenLoaded && !_isDraggingFsSeek)
        {
            _syncingFsSliders = true;
            FsSeekSlider.Value = clamped;
            FsCurrentTimeText.Text = formatted;
            _syncingFsSliders = false;
        }
        if (_miniPlayerLoaded && !_isDraggingMiniSeek)
        {
            _syncingMiniSlider = true;
            MiniSeekSlider.Value = clamped;
            MiniCurrentTimeText.Text = formatted;
            _syncingMiniSlider = false;
        }
    }

    private void SeekCurrent(double secs)
    {
        _premiumResumeTargetSecs = 0;
        _premiumEndedHandled = false;

        if (_playbackStatus == "stopped" && _currentTrack is not null)
        {
            double restoredSafe = _durationSecs > 2.0
                ? Math.Clamp(secs, 0, Math.Max(0, _durationSecs - 1.5))
                : Math.Max(0, secs);
            _restoredPendingSeekSecs = restoredSafe;
            ApplySeekPositionToUi(restoredSafe);
            UpdateSmtcTimeline(restoredSafe, _durationSecs, force: true);
            SavePlaybackSession();
            return;
        }

        // Seeking right to the end of the track -> cleanly finish/advance instead of stalling on YouTube's end edge!
        if (_durationSecs > 2.0 && secs >= _durationSecs - 0.9)
        {
            HandleTrackEnded();
            return;
        }

        double safeSecs = _durationSecs > 2.0
            ? Math.Clamp(secs, 0, Math.Max(0, _durationSecs - 1.2))
            : Math.Max(0, secs);

        ApplySeekPositionToUi(safeSecs);

        if (_usePremiumWebAudio && _premiumWindow is not null)
        {
            bool keepPlaying = _playbackStatus == "playing" || _playbackStatus == "loading";
            _premiumLastPos = safeSecs;
            _premiumLastTick = Stopwatch.GetTimestamp();
            _premiumResumeTargetSecs = safeSecs;
            _premiumResumeStartedAtUtc = DateTime.UtcNow;
            if (keepPlaying)
            {
                _premiumDesiredStatus = "playing";
                _premiumTransportLockUntilUtc = DateTime.UtcNow.AddMilliseconds(600);
            }
            _ = _premiumWindow.SeekAsync(safeSecs, keepPlaying);
        }
        else CoreBridge.Seek(safeSecs);
        UpdateSmtcTimeline(safeSecs, _durationSecs, force: true);
        SyncDiscordPresence(force: true);
        SavePlaybackSession();
    }

    private void PlayerModeBar_SelectionChanged(FluentTabBar sender, FluentTabSelectionChangedEventArgs args)
    {
        if (!_initialized || args.SelectedItem is null) return;
        if (IsBottomBarLayout && !_isCompactMode) return;
        bool wantLyrics = args.SelectedItem == ModeLyricsItem;
        bool wantQueue = args.SelectedItem == ModeQueueItem;
        if (wantLyrics) EnsureLyricsStageLoaded();
        if (wantQueue) EnsureQueueStageLoaded();

        CoverStage.Visibility = args.SelectedItem == ModeCoverItem ? Visibility.Visible : Visibility.Collapsed;
        if (_lyricsStageLoaded && LyricsStage is not null)
            LyricsStage.Visibility = wantLyrics ? Visibility.Visible : Visibility.Collapsed;
        if (_queueStageLoaded && QueueStage is not null)
            QueueStage.Visibility = wantQueue ? Visibility.Visible : Visibility.Collapsed;

        int direction = args.OldIndex >= 0 && args.NewIndex != args.OldIndex
            ? (args.NewIndex > args.OldIndex ? 1 : -1)
            : 0;
        PlaySidebarStageTransition(GetActiveSidebarStage(), GetActiveSidebarStageTransform(), direction);

        if (wantLyrics && _lyricsStageLoaded && _syncedLines.Count > 0)
        {
            UpdateActiveLyricLine(GetCurrentLyricPositionSecs(), forceScroll: true);
        }
    }

    private void PlayerModeBar_ItemReselected(FluentTabBar sender, FluentTabItem item)
    {
        if (!_initialized) return;
        if (item == ModeLyricsItem && _lyricsStageLoaded && LyricsStage.Visibility == Visibility.Visible && _syncedLines.Count > 0)
        {
            UpdateActiveLyricLine(GetCurrentLyricPositionSecs(), forceScroll: true);
        }
    }

    private void PlayPauseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_playbackStatus == "playing") PauseCurrent();
        else if (_playbackStatus == "paused") ResumeCurrent();
        else if (_currentTrack is not null) _ = PlayTrackAsync(_currentTrack, resetQueue: false, startSecs: _restoredPendingSeekSecs, isResume: true);
    }

    private void NextButton_Click(object sender, RoutedEventArgs e) => PlayNextTrack();
    private void PrevButton_Click(object sender, RoutedEventArgs e) => PlayPrevTrack();

    private void PlayNextTrack()
    {
        int next = QueueHelper.ComputeNextIndex(_queue.Count, _queueIndex, _shuffle, _repeatMode, n => Random.Shared.Next(n));
        if (next < 0 || next >= _queue.Count)
        {
            // End of queue: automatically start a radio seeded from previously played songs!
            var seed = _currentTrack
                ?? (_queue.Count > 0 ? _queue[^1] : null)
                ?? _recentTracks.FirstOrDefault();
            if (seed is not null && !string.IsNullOrWhiteSpace(seed.VideoId) && !_autoRadioLoading)
            {
                _ = StartAutoRadioFromHistoryAsync(seed);
                return;
            }
            PauseCurrent();
            return;
        }
        var target = _queue[next];
        _currentTrack = target;
        _queueIndex = next;
        UpdateQueueActiveHighlight();
        _ = PlayTrackAsync(target, resetQueue: false);
    }

    private async Task StartAutoRadioFromHistoryAsync(TrackDto seed)
    {
        if (_autoRadioLoading) return;
        _autoRadioLoading = true;
        long playGen = _playGeneration;
        try
        {
            var radioTracks = await CoreBridge.GetUpNextAsync(seed.VideoId);
            if (playGen != _playGeneration || _isWindowClosed) return;
            if (radioTracks.Count == 0)
            {
                PauseCurrent();
                return;
            }

            // Prefer fresh tracks not already played in the current queue / recent history
            var playedIds = new HashSet<string>(
                _queue.Select(t => t.VideoId).Concat(_recentTracks.Select(t => t.VideoId)),
                StringComparer.Ordinal);
            var fresh = radioTracks
                .Where(t => !string.IsNullOrWhiteSpace(t.VideoId) && !playedIds.Contains(t.VideoId))
                .ToList();
            if (fresh.Count == 0)
                fresh = radioTracks.Where(t => !string.IsNullOrWhiteSpace(t.VideoId) && t.VideoId != seed.VideoId).ToList();
            if (fresh.Count == 0)
            {
                PauseCurrent();
                return;
            }

            int firstNewIndex = _queue.Count;
            _suppressQueueSync = true;
            try
            {
                foreach (var rt in fresh)
                    _queue.Add(rt);
            }
            finally
            {
                _suppressQueueSync = false;
            }

            _queueIndex = firstNewIndex;
            var nextTrack = _queue[firstNewIndex];
            _currentTrack = nextTrack;
            SyncQueueIndexAndRender();
            ShowToast(L10n.Get("auto_radio_started"));
            await PlayTrackAsync(nextTrack, resetQueue: false);
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"StartAutoRadioFromHistory error: {ex.Message}");
            if (playGen == _playGeneration && !_isWindowClosed)
                PauseCurrent();
        }
        finally
        {
            _autoRadioLoading = false;
        }
    }

    private void PlayPrevTrack()
    {
        if (SeekSlider.Value > 3.0)
        {
            SeekCurrent(0);
            SeekSlider.Value = 0;
            UpdateActiveLyricLine(0, forceScroll: true);
            return;
        }
        int prev = QueueHelper.ComputePrevIndex(_queue.Count, _queueIndex, _repeatMode);
        if (prev < 0 || prev >= _queue.Count) return;
        var target = _queue[prev];
        _currentTrack = target;
        _queueIndex = prev;
        UpdateQueueActiveHighlight();
        _ = PlayTrackAsync(target, resetQueue: false);
    }

    private void ShuffleButton_Click(object sender, RoutedEventArgs e)
    {
        if (_fullScreenLoaded && ReferenceEquals(sender, FsShuffleButton))
        {
            _shuffle = FsShuffleButton.IsChecked == true;
            ShuffleButton.IsChecked = _shuffle;
        }
        else if (_bottomBarLoaded && _bottomBarView is not null && ReferenceEquals(sender, _bottomBarView.BottomShuffleButton))
        {
            _shuffle = _bottomBarView.BottomShuffleButton.IsChecked == true;
            ShuffleButton.IsChecked = _shuffle;
            if (_fullScreenLoaded) FsShuffleButton.IsChecked = _shuffle;
        }
        else
        {
            _shuffle = ShuffleButton.IsChecked == true;
            if (_fullScreenLoaded)
                FsShuffleButton.IsChecked = _shuffle;
        }
        SyncBottomBarShuffleRepeat();
        SavePlaybackSession();
        ScheduleNextTrackPreload();
    }

    private void RepeatButton_Click(object sender, RoutedEventArgs e)
    {
        _repeatMode = (_repeatMode + 1) % 3;
        RepeatButton.IsChecked = _repeatMode != 0;
        RepeatIcon.Glyph = _repeatMode == 2 ? "\uE8ED" : "\uE8EE";
        if (_fullScreenLoaded)
        {
            FsRepeatButton.IsChecked = _repeatMode != 0;
            FsRepeatIcon.Glyph = _repeatMode == 2 ? "\uE8ED" : "\uE8EE";
        }
        SyncBottomBarShuffleRepeat();
        UpdateRepeatTooltip();
        SavePlaybackSession();
        ScheduleNextTrackPreload();
    }

    private void SeekSlider_PointerPressed(object sender, PointerRoutedEventArgs e) => _isDraggingSeek = true;

    private void SeekSlider_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => _isDraggingSeek = false;

    private void SeekSlider_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_isDraggingSeek)
        {
            _isDraggingSeek = false;
            double val = Math.Clamp(SeekSlider.Value, 0, Math.Max(1, _durationSecs));
            SeekCurrent(val);
            if (_syncedLines.Count > 0)
                UpdateActiveLyricLine(val, forceScroll: true);
        }
    }

    private void SeekSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_initialized) return;
        if (_isDraggingSeek)
        {
            CurrentTimeText.Text = FormatTime(e.NewValue);
            if (_syncedLines.Count > 0)
                UpdateActiveLyricLine(e.NewValue, forceScroll: true);
        }
    }

    private void VolumeSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_initialized || _syncingVolumeSlider || VolumePercentText is null) return;
        _userModifiedVolumeDuringSleepFade = true;
        _volume = e.NewValue;
        _isMuted = _volume <= 0.5;
        VolumePercentText.Text = $"{(int)Math.Round(_volume)}%";
        VolumeIcon.Glyph = _isMuted ? "\uE74F" : "\uE767";
        if (_fullScreenLoaded)
        {
            _syncingFsSliders = true;
            FsVolumeSlider.Value = _volume;
            FsVolumeIcon.Glyph = VolumeIcon.Glyph;
            _syncingFsSliders = false;
        }
        SyncBottomBarVolume();
        CoreBridge.SetVolume((float)(_volume / 100.0));
        _ = SyncPremiumAudioVolumeAsync();
        SavePlaybackSession();
    }

    private void MuteButton_Click(object sender, RoutedEventArgs e)
    {
        _userModifiedVolumeDuringSleepFade = true;
        _isMuted = !_isMuted;
        if (!_isMuted && _volume <= 0.5)
        {
            _volume = 50;
            _syncingVolumeSlider = true;
            try { VolumeSlider.Value = 50; } finally { _syncingVolumeSlider = false; }
        }
        VolumeIcon.Glyph = _isMuted ? "\uE74F" : "\uE767";
        if (_fullScreenLoaded)
            FsVolumeIcon.Glyph = VolumeIcon.Glyph;
        SyncBottomBarVolume();
        VolumePercentText.Text = _isMuted ? "0%" : $"{(int)Math.Round(_volume)}%";
        CoreBridge.SetVolume(_isMuted ? 0f : (float)(_volume / 100.0));
        _ = SyncPremiumAudioVolumeAsync();
        SavePlaybackSession();
    }

    private static string FormatTime(double secs)
    {
        var total = (int)Math.Max(0, Math.Floor(secs));
        int h = total / 3600;
        int m = (total % 3600) / 60;
        int s = total % 60;
        return h > 0 ? $"{h}:{m:D2}:{s:D2}" : $"{m}:{s:D2}";
    }

    private static Windows.UI.Color ParseHexColor(string hex)
    {
        try
        {
            hex = hex.TrimStart('#');
            if (hex.Length == 6)
            {
                return Windows.UI.Color.FromArgb(
                    255,
                    Convert.ToByte(hex[0..2], 16),
                    Convert.ToByte(hex[2..4], 16),
                    Convert.ToByte(hex[4..6], 16));
            }
        }
        catch { }
        return Windows.UI.Color.FromArgb(255, 96, 205, 255);
    }
}
