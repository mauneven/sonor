using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Sonor;

public sealed partial class MainWindow
{
    private BottomPlayerBarView? _bottomBarView;
    private bool _bottomBarLoaded;
    private string _bottomDrawerMode = "none"; // "none" | "lyrics" | "queue"
    private bool _isDraggingBottomSeek;
    private bool _syncingBottomSliders;

    private string ActivePlayerLayout =>
        LayoutPreferencesHelper.NormalizePlayerLayout(_settings.PlayerLayout);

    private string ActiveAccountPosition =>
        LayoutPreferencesHelper.NormalizeAccountPosition(_settings.AccountPosition);

    private bool IsReversedSidebarLayout =>
        ActivePlayerLayout == LayoutPreferencesHelper.LayoutRight;

    private bool IsBottomBarLayout =>
        ActivePlayerLayout == LayoutPreferencesHelper.LayoutBottom;

    private void EnsureBottomBarLoaded()
    {
        if (_bottomBarLoaded) return;
        _bottomBarView = new BottomPlayerBarView();
        Grid.SetRow(_bottomBarView, 2);
        Grid.SetColumn(_bottomBarView, 0);
        Grid.SetColumnSpan(_bottomBarView, 3);
        Canvas.SetZIndex(_bottomBarView, 15);
        RootGrid.Children.Add(_bottomBarView);
        _bottomBarLoaded = true;

        _bottomBarView.BottomLikeButton.Click += LikeButton_Click;
        _bottomBarView.BottomShuffleButton.Click += ShuffleButton_Click;
        _bottomBarView.BottomPrevButton.Click += PrevButton_Click;
        _bottomBarView.BottomPlayPauseButton.Click += PlayPauseButton_Click;
        _bottomBarView.BottomNextButton.Click += NextButton_Click;
        _bottomBarView.BottomRepeatButton.Click += RepeatButton_Click;
        _bottomBarView.BottomLyricsToggleBtn.Click += BottomLyricsToggleBtn_Click;
        _bottomBarView.BottomQueueToggleBtn.Click += BottomQueueToggleBtn_Click;
        _bottomBarView.BottomSleepTimerBtn.Click += SleepTimerButton_Click;
        _bottomBarView.BottomMiniPlayerBtn.Click += MiniPlayerButton_Click;
        _bottomBarView.BottomFullScreenBtn.Click += FullScreenEnterButton_Click;
        _bottomBarView.BottomMuteBtn.Click += MuteButton_Click;

        _bottomBarView.BottomSeekSlider.ValueChanged += BottomSeekSlider_ValueChanged;
        _bottomBarView.BottomSeekSlider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(BottomSeekSlider_PointerPressed), true);
        _bottomBarView.BottomSeekSlider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(BottomSeekSlider_PointerReleased), true);
        _bottomBarView.BottomSeekSlider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(BottomSeekSlider_PointerCaptureLost), true);
        _bottomBarView.BottomVolumeSlider.ValueChanged += BottomVolumeSlider_ValueChanged;

        SyncBottomBarLocalization();
        SyncBottomBarFullState();
    }

    private void SyncBottomBarLocalization()
    {
        if (!_bottomBarLoaded || _bottomBarView is null) return;
        ToolTipService.SetToolTip(_bottomBarView.BottomPlayPauseButton, L10n.Get("play_pause"));
        ToolTipService.SetToolTip(_bottomBarView.BottomPrevButton, L10n.Get("prev"));
        ToolTipService.SetToolTip(_bottomBarView.BottomNextButton, L10n.Get("next"));
        ToolTipService.SetToolTip(_bottomBarView.BottomShuffleButton, L10n.Get("shuffle"));
        ToolTipService.SetToolTip(_bottomBarView.BottomLyricsToggleBtn, L10n.Get("lyrics"));
        ToolTipService.SetToolTip(_bottomBarView.BottomQueueToggleBtn, L10n.Get("queue"));
        ToolTipService.SetToolTip(_bottomBarView.BottomMiniPlayerBtn, L10n.Get("mini_player"));
        ToolTipService.SetToolTip(_bottomBarView.BottomFullScreenBtn, L10n.Get("fullscreen"));
        ToolTipService.SetToolTip(_bottomBarView.BottomSleepTimerBtn, L10n.Get("sleep_timer"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_bottomBarView.BottomPlayPauseButton, L10n.Get("play_pause"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_bottomBarView.BottomPrevButton, L10n.Get("prev"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_bottomBarView.BottomNextButton, L10n.Get("next"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_bottomBarView.BottomLyricsToggleBtn, L10n.Get("lyrics"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_bottomBarView.BottomQueueToggleBtn, L10n.Get("queue"));
        if (_currentTrack is null)
        {
            _bottomBarView.BottomTitleText.Text = L10n.Get("not_playing");
            _bottomBarView.BottomArtistText.Text = L10n.Get("select_song");
        }
    }

    private void SyncBottomBarFullState()
    {
        if (!_bottomBarLoaded || _bottomBarView is null) return;

        if (_currentTrack is not null)
        {
            _bottomBarView.BottomTitleText.Text = _currentTrack.Title ?? "";
            _bottomBarView.BottomArtistText.Text = _currentTrack.Artist ?? "";
            _bottomBarView.BottomCoverImage.Source = CoverImage.Source;
            _bottomBarView.BottomCoverPlaceholder.Visibility = CoverImage.Source is not null
                ? Visibility.Collapsed
                : Visibility.Visible;
        }
        else
        {
            _bottomBarView.BottomTitleText.Text = L10n.Get("not_playing");
            _bottomBarView.BottomArtistText.Text = L10n.Get("select_song");
            _bottomBarView.BottomCoverImage.Source = null;
            _bottomBarView.BottomCoverPlaceholder.Visibility = Visibility.Visible;
        }

        _bottomBarView.BottomLyricsToggleBtn.Visibility = Visibility.Visible;
        _bottomBarView.BottomLyricsToggleBtn.IsChecked = _bottomDrawerMode == "lyrics";
        _bottomBarView.BottomQueueToggleBtn.IsChecked = _bottomDrawerMode == "queue";

        SyncBottomBarTransport(_playbackStatus);
        SyncBottomBarTimeline(SeekSlider.Value, _durationSecs, forceDuration: true);
        SyncBottomBarVolume();
        SyncBottomBarShuffleRepeat();
        SyncBottomBarLike();
        SyncBottomBarSleepTimer();
        SyncBottomBarThemeAndCoverStyle();
    }

    private void SyncBottomBarTransport(string status)
    {
        if (!_bottomBarLoaded || _bottomBarView is null) return;
        bool loading = status == "loading";
        bool playing = status == "playing";
        _bottomBarView.BottomPlayLoadingRing.IsActive = loading;
        _bottomBarView.BottomPlayLoadingRing.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        _bottomBarView.BottomPlayPauseIcon.Visibility = loading ? Visibility.Collapsed : Visibility.Visible;
        _bottomBarView.BottomPlayPauseIcon.Glyph = playing ? "\uE769" : "\uE768";
    }

    private void SyncBottomBarTrackMeta(string title, string artist, ImageSource? coverSource)
    {
        if (!_bottomBarLoaded || _bottomBarView is null) return;
        _bottomBarView.BottomTitleText.Text = title;
        _bottomBarView.BottomArtistText.Text = artist;
        _bottomBarView.BottomCoverImage.Source = coverSource;
        _bottomBarView.BottomCoverPlaceholder.Visibility = coverSource is not null
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void SyncBottomBarTimeline(double pos, double dur, bool forceDuration = false)
    {
        if (!_bottomBarLoaded || _bottomBarView is null || _isDraggingBottomSeek) return;
        _syncingBottomSliders = true;
        try
        {
            double maxDur = Math.Max(1.0, dur);
            if (forceDuration || Math.Abs(_bottomBarView.BottomSeekSlider.Maximum - maxDur) > 0.25)
            {
                _bottomBarView.BottomSeekSlider.Maximum = maxDur;
                _bottomBarView.BottomTotalTimeText.Text = FormatTime(dur);
            }
            double clamped = Math.Clamp(pos, 0, maxDur);
            _bottomBarView.BottomSeekSlider.Value = clamped;
            _bottomBarView.BottomCurrentTimeText.Text = FormatTime(clamped);
        }
        finally
        {
            _syncingBottomSliders = false;
        }
    }

    private void SyncBottomBarVolume()
    {
        if (!_bottomBarLoaded || _bottomBarView is null) return;
        _syncingBottomSliders = true;
        try
        {
            _bottomBarView.BottomVolumeSlider.Value = _volume;
            _bottomBarView.BottomVolumeIcon.Glyph = _isMuted || _volume <= 0.1 ? "\uE74F" : "\uE767";
        }
        finally
        {
            _syncingBottomSliders = false;
        }
    }

    private void SyncBottomBarShuffleRepeat()
    {
        if (!_bottomBarLoaded || _bottomBarView is null) return;
        _bottomBarView.BottomShuffleButton.IsChecked = _shuffle;
        _bottomBarView.BottomRepeatButton.IsChecked = _repeatMode > 0;
        _bottomBarView.BottomRepeatIcon.Glyph = _repeatMode == 2 ? "\uE8ED" : "\uE8EE";
    }

    private void SyncBottomBarLike()
    {
        if (!_bottomBarLoaded || _bottomBarView is null) return;
        bool hasTrack = _currentTrack is not null;
        bool isLiked = hasTrack && _likedVideoIds.Contains(_currentTrack!.VideoId);
        _bottomBarView.BottomLikeButton.IsEnabled = hasTrack;
        _bottomBarView.BottomLikeIcon.Glyph = isLiked ? "\uEB52" : "\uEB51";
        _bottomBarView.BottomLikeIcon.Foreground = isLiked
            ? GetActiveAccentBrush(textVariant: true)
            : GetThemeBrush(ThemeBrushKind.TextSecondary);
        ToolTipService.SetToolTip(_bottomBarView.BottomLikeButton, L10n.Get(isLiked ? "unlike" : "like"));
    }

    private void SyncBottomBarSleepTimer()
    {
        if (!_bottomBarLoaded || _bottomBarView is null) return;
        bool active = _sleepTimer.IsActive;
        string badge = _sleepTimer.Mode switch
        {
            SleepTimerMode.Countdown => SleepTimerState.FormatBadge(_sleepTimer.GetRemaining(DateTime.UtcNow)),
            SleepTimerMode.EndOfTrack => "1\u266A",
            _ => string.Empty
        };
        _bottomBarView.BottomSleepTimerBadgeText.Text = badge;
        _bottomBarView.BottomSleepTimerBadgeText.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        _bottomBarView.BottomSleepTimerIcon.Foreground = active
            ? GetActiveAccentBrush(textVariant: true)
            : GetThemeBrush(ThemeBrushKind.TextSecondary);
    }

    private void SyncBottomBarThemeAndCoverStyle()
    {
        if (!_bottomBarLoaded || _bottomBarView is null) return;
        bool isVinyl = _personalization.CoverStyle == "vinyl";
        _bottomBarView.BottomCoverBorder.CornerRadius = isVinyl ? new CornerRadius(28) : new CornerRadius(8);
        if (IsOledTheme)
        {
            _bottomBarView.BottomPlayerBarBorder.Background = GetCachedColorBrush(255, 6, 6, 9);
            _bottomBarView.BottomPlayerBarBorder.BorderBrush = GetCachedColorBrush(32, 255, 255, 255);
        }
        else
        {
            _bottomBarView.BottomPlayerBarBorder.Background = GetThemeBrush(ThemeBrushKind.LayerFillDefault);
            _bottomBarView.BottomPlayerBarBorder.BorderBrush = GetThemeBrush(ThemeBrushKind.DividerStroke);
        }
    }

    private void BottomLyricsToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        _bottomDrawerMode = _bottomDrawerMode == "lyrics" ? "none" : "lyrics";
        ApplyResponsiveLayout(_windowWidth);
        DispatcherQueue.TryEnqueue(() => _wheelRouter?.AttachToWindowTree());
    }

    private void BottomQueueToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        _bottomDrawerMode = _bottomDrawerMode == "queue" ? "none" : "queue";
        ApplyResponsiveLayout(_windowWidth);
        DispatcherQueue.TryEnqueue(() => _wheelRouter?.AttachToWindowTree());
    }

    private void BottomSeekSlider_PointerPressed(object sender, PointerRoutedEventArgs e) => _isDraggingBottomSeek = true;

    private void BottomSeekSlider_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => _isDraggingBottomSeek = false;

    private void BottomSeekSlider_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_isDraggingBottomSeek && _bottomBarView is not null)
        {
            _isDraggingBottomSeek = false;
            double val = Math.Clamp(_bottomBarView.BottomSeekSlider.Value, 0, Math.Max(1, _durationSecs));
            SeekCurrent(val);
            if (_syncedLines.Count > 0)
                UpdateActiveLyricLine(val, forceScroll: true);
        }
    }

    private void BottomSeekSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncingBottomSliders || !_bottomBarLoaded || _bottomBarView is null) return;
        if (_isDraggingBottomSeek)
        {
            _bottomBarView.BottomCurrentTimeText.Text = FormatTime(e.NewValue);
        }
        else if (Math.Abs(e.NewValue - e.OldValue) > 1.5 && _currentTrack is not null)
        {
            SeekCurrent(e.NewValue);
        }
    }

    private void BottomVolumeSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncingBottomSliders || _syncingVolumeSlider) return;
        VolumeSlider.Value = e.NewValue;
    }

    /// Applies the user's free top-bar Account/Settings position ("right" or "left") while keeping
    /// SearchBox cleanly centered in the free space between the left and right clusters!
    private void ApplyTopBarAccountPosition(double width, bool isUltraNarrow)
    {
        bool backVisible = CompactClosePlayerButton.Visibility == Visibility.Visible;
        if (isUltraNarrow)
        {
            // < 720px: Row 0 has Brand + Account/Settings; Row 1 has full-width SearchBox
            bool accLeft = ActiveAccountPosition == LayoutPreferencesHelper.AccountLeft;
            Grid.SetColumn(TopRightActionsPanel, 0);
            Grid.SetColumnSpan(TopRightActionsPanel, 3);
            TopRightActionsPanel.HorizontalAlignment = accLeft ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            TopRightActionsPanel.Margin = accLeft && backVisible ? new Thickness(42, 0, 0, 0) : new Thickness(0);
            CompactTitleBarBrandText.Visibility = accLeft ? Visibility.Collapsed : Visibility.Visible;
            DispatcherQueue.TryEnqueue(UpdateTitleBarPassthroughRegions);
            return;
        }

        bool accountOnLeft = ActiveAccountPosition == LayoutPreferencesHelper.AccountLeft;
        Grid.SetColumn(TopRightActionsPanel, accountOnLeft ? 0 : 2);
        Grid.SetColumnSpan(TopRightActionsPanel, 1);
        TopRightActionsPanel.HorizontalAlignment = accountOnLeft ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        TopRightActionsPanel.Margin = accountOnLeft && backVisible ? new Thickness(42, 0, 0, 0) : new Thickness(0);
        CompactTitleBarBrandText.Visibility = Visibility.Collapsed;

        // Keep SearchBox strictly centered in the free space between the left & right sides
        Grid.SetRow(SearchBox, 0);
        Grid.SetColumn(SearchBox, 1);
        Grid.SetColumnSpan(SearchBox, 1);
        SearchBox.HorizontalAlignment = HorizontalAlignment.Center;
        SearchBox.Margin = new Thickness(0);
        SearchBox.Width = width >= 1020
            ? Math.Clamp(width - 660, 340, 460)
            : (width >= 760 ? Math.Clamp(width - 460, 240, 420) : Math.Clamp(width - 456, 220, 320));
        DispatcherQueue.TryEnqueue(UpdateTitleBarPassthroughRegions);
    }

    /// Configures LeftSidebarGrid child visibility for either normal sidebar mode (all player controls)
    /// or Bottom Bar collapsible drawer mode (ONLY Lyrics or Queue filling the right drawer).
    private void ApplySidebarShellMode(bool drawerOnly, string drawerKind)
    {
        _sidebarStageStoryboard?.Stop();
        _sidebarStageStoryboard = null;
        CoverStage.Opacity = 1.0;
        CoverStageTransform.TranslateX = 0;
        CoverStageTransform.TranslateY = 0;
        if (LyricsStage is not null)
        {
            LyricsStage.Opacity = 1.0;
            LyricsStageTransform.TranslateX = 0;
            LyricsStageTransform.TranslateY = 0;
        }
        if (QueueStage is not null)
        {
            QueueStage.Opacity = 1.0;
            QueueStageTransform.TranslateX = 0;
            QueueStageTransform.TranslateY = 0;
        }

        if (drawerOnly)
        {
            CoverStage.Visibility = Visibility.Collapsed;
            PlayerModeBar.Visibility = Visibility.Collapsed;
            SeekBarHost.Visibility = Visibility.Collapsed;
            SidebarTransportRow.Visibility = Visibility.Collapsed;
            VolumeBarHost.Visibility = Visibility.Collapsed;

            bool showLyrics = drawerKind == "lyrics";
            bool showQueue = drawerKind == "queue";
            if (showLyrics)
            {
                EnsureLyricsStageLoaded();
                if (_currentTrack is not null)
                {
                    LyricsMiniTitle.Text = _currentTrack.Title ?? "";
                    LyricsMiniArtist.Text = _currentTrack.Artist ?? "";
                    LyricsMiniCover.Source = CoverImage.Source;
                }
                if (_lyricControls.Count == 0 && (_syncedLines.Count > 0 || _plainLyricsLines.Count > 0 || !string.IsNullOrEmpty(_lyricsEmptyMessage) || _lyricsLoading))
                {
                    SyncLoadedLyricsStageUi();
                }
            }
            if (showQueue)
            {
                EnsureQueueStageLoaded();
                if (_queue.Count > 0 && QueueItemsPanel.Children.Count == 0)
                {
                    RenderQueuePanel();
                }
            }

            if (LyricsStage is not null)
                LyricsStage.Visibility = showLyrics ? Visibility.Visible : Visibility.Collapsed;
            if (QueueStage is not null)
                QueueStage.Visibility = showQueue ? Visibility.Visible : Visibility.Collapsed;
            if (showLyrics && _syncedLines.Count > 0)
                UpdateActiveLyricLine(GetCurrentLyricPositionSecs(), forceScroll: true);
        }
        else
        {
            PlayerModeBar.Visibility = Visibility.Visible;
            SeekBarHost.Visibility = Visibility.Visible;
            SidebarTransportRow.Visibility = Visibility.Visible;
            VolumeBarHost.Visibility = Visibility.Visible;

            bool wantLyrics = PlayerModeBar.SelectedItem == ModeLyricsItem;
            bool wantQueue = PlayerModeBar.SelectedItem == ModeQueueItem;
            if (wantLyrics) EnsureLyricsStageLoaded();
            if (wantQueue) EnsureQueueStageLoaded();
            CoverStage.Visibility = (!wantLyrics && !wantQueue) ? Visibility.Visible : Visibility.Collapsed;
            if (LyricsStage is not null)
                LyricsStage.Visibility = wantLyrics ? Visibility.Visible : Visibility.Collapsed;
            if (QueueStage is not null)
                QueueStage.Visibility = wantQueue ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
