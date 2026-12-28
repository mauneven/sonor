using Xunit;

namespace Sonor.Tests;

public class LocalizationTests
{
    private static readonly string[] RequiredKeys =
    [
        "home", "explore", "library", "settings", "player", "lyrics", "queue",
        "search_placeholder", "sign_in", "sign_out", "not_playing", "select_song",
        "lyrics_empty", "lyrics_not_found", "up_next", "shuffle", "prev", "play_pause",
        "next", "repeat_off", "repeat_all", "repeat_one", "filter_songs", "filter_all",
        "filter_albums", "filter_playlists", "moods_genres", "playlists", "albums",
        "liked_songs", "play_all", "shuffle_play", "settings_language", "settings_quality",
        "q_max", "q_high", "q_normal", "q_low", "ctx_play_now", "ctx_play_next",
        "ctx_add_queue", "ctx_add_playlist", "ctx_remove_playlist", "ctx_remove_queue",
        "new_playlist", "edit_playlist", "delete_playlist", "removed_from_playlist",
        "ctx_start_radio", "ctx_go_to_album", "ctx_go_to_artist", "radio_started", "auto_radio_started",
        "album_not_found", "artist_not_found", "artist_top_songs",
        "track_info_title", "track_info_tooltip", "info_artist", "info_album",
        "info_duration", "info_quality", "info_id", "explicit_label", "close",
        "settings_close_to_tray", "settings_close_to_tray_desc", "toggle_on", "toggle_off",
        "tray_open", "tray_play", "tray_pause", "tray_exit"
    ];

    [Theory]
    [InlineData("es")]
    [InlineData("en")]
    [InlineData("pt")]
    public void AllKeysExistAndAreTranslated(string lang)
    {
        L10n.Lang = lang;
        foreach (var key in RequiredKeys)
        {
            var val = L10n.Get(key);
            Assert.False(string.IsNullOrWhiteSpace(val), $"Missing key '{key}' in '{lang}'");
            Assert.NotEqual(key, val);
        }
    }

    [Fact]
    public void NoSpanglishInNavigationTabs()
    {
        L10n.Lang = "es";
        Assert.Equal("Inicio", L10n.Get("home"));
        Assert.Equal("Explorar", L10n.Get("explore"));
        Assert.Equal("Biblioteca", L10n.Get("library"));
        Assert.Equal("Reproductor", L10n.Get("player"));

        L10n.Lang = "en";
        Assert.Equal("Home", L10n.Get("home"));
        Assert.Equal("Explore", L10n.Get("explore"));
        Assert.Equal("Library", L10n.Get("library"));
        Assert.Equal("Player", L10n.Get("player"));

        L10n.Lang = "pt";
        Assert.Equal("Início", L10n.Get("home"));
        Assert.Equal("Explorar", L10n.Get("explore"));
        Assert.Equal("Biblioteca", L10n.Get("library"));
        Assert.Equal("Reprodutor", L10n.Get("player"));
    }
}

public class AudioQualityHelperTests
{
    [Theory]
    [InlineData(true, true, "max", "video", true)]
    [InlineData(true, true, "MAX", "video", true)]
    [InlineData(true, false, "max", "video", false)]
    [InlineData(false, true, "max", "video", false)]
    [InlineData(false, false, "max", "video", false)]
    [InlineData(true, true, "max", "t_upload", false)]
    [InlineData(true, true, "high", "video", false)]
    [InlineData(true, true, "normal", "video", false)]
    [InlineData(true, true, "low", "video", false)]
    public void UsesOfficialPlayerOnlyForPremiumMaximum(bool signedIn, bool premium, string quality, string id, bool expected)
    {
        Assert.Equal(expected, AudioQualityHelper.ShouldUsePremiumMaxAudio(signedIn, premium, quality, id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PlaybackRecovery_PreservesPositionAndOnlySwitchesOnce(bool web)
    {
        var first = new PlaybackAttempt(web, 12.5, 0);
        Assert.False(first.TimedOut("loading", 14_999));
        Assert.True(first.TimedOut("loading", web ? 15_000 : 30_000));
        var second = first.Fallback(30_000);
        Assert.NotNull(second);
        Assert.Equal(!web, second.UseWeb);
        Assert.Equal(12.5, second.Position);
        Assert.False(second.TimedOut("loading", 30_001));
        Assert.Null(second.Fallback(60_000));
    }

    [Fact]
    public void PlaybackRecovery_RepeatedPlayingEventsDoNotHideStallOrOverridePause()
    {
        var attempt = new PlaybackAttempt(true, 0, 0);
        attempt.ObservePlaying(12.5, 1000);
        attempt.ObservePlaying(12.5, 14_000);
        Assert.True(attempt.TimedOut("playing", 16_000));
        Assert.False(attempt.TimedOut("paused", 60_000));
        attempt.Seek(60, 61_000);
        Assert.False(attempt.TimedOut("loading", 61_001));
        attempt.ObservePlaying(61, 62_000);
        Assert.False(attempt.TimedOut("playing", 76_999));
        Assert.Equal(61, attempt.Fallback(77_000)!.Position);
    }

    [Theory]
    [InlineData("251", 119, "Opus 119 kbps")]
    [InlineData("141", 256, "AAC 256 kbps")]
    [InlineData("774", 0, "Opus 256 kbps")]
    [InlineData("", 256, "")]
    [InlineData("unknown", 256, "")]
    public void FormatLabelPrefersReportedAverageOnlyForKnownActiveAudio(string itag, int averageKbps, string expected)
    {
        Assert.Equal(expected, AudioQualityHelper.ParseAudioFormatLabel(itag, averageKbps));
    }

    [Theory]
    [InlineData("774 (opus)", "Opus 256 kbps", 256)]
    [InlineData("141 (mp4a.40.2)", "AAC 256 kbps", 256)]
    [InlineData("251 (opus)", "Opus 160 kbps", 160)]
    [InlineData("140 (mp4a.40.2)", "AAC 128 kbps", 128)]
    [InlineData("mp4a.40.2 (140)", "AAC 128 kbps", 128)]
    [InlineData("250 (opus)", "Opus 70 kbps", 70)]
    [InlineData("139 (mp4a.40.5)", "AAC 48 kbps", 48)]
    [InlineData("18 (mp4)", "AAC 128 kbps", 128)]
    [InlineData("mp4a.40.2", "", 0)]
    [InlineData("unknown 999", "", 0)]
    [InlineData("", "", 0)]
    public void ParsesStatsForNerdsAudioFormat(string afmt, string expectedLabel, int expectedKbps)
    {
        Assert.Equal(expectedLabel, AudioQualityHelper.ParseAudioFormatLabel(afmt));
        Assert.Equal(expectedKbps, AudioQualityHelper.ParseBitrateKbps(afmt));
    }
}

public class CoreBridgeIntegrationTests
{
    [Fact]
    public void RustBridge_InvalidTrackDoesNotLeavePlayerLoading()
    {
        CoreBridge.Init();
        Assert.False(CoreBridge.StartPlayback(" ", 180, 12, "max"));
        Assert.Equal("stopped", CoreBridge.GetPlaybackState().Status);
    }

    [Fact]
    public async Task RustBridge_SearchHomeExploreLyrics_EndToEnd()
    {
        CoreBridge.Init();

        var settings = CoreBridge.GetSettings();
        Assert.False(string.IsNullOrWhiteSpace(settings.Language));
        Assert.False(string.IsNullOrWhiteSpace(settings.AudioQuality));

        var (tracks, searchErr) = await CoreBridge.SearchAsync("Daft Punk Instant Crush", "songs");
        Assert.Null(searchErr);
        Assert.NotNull(tracks);
        Assert.NotEmpty(tracks!);

        var (albums, albumErr) = await CoreBridge.SearchAsync("Daft Punk Random Access Memories", "albums");
        Assert.Null(albumErr);
        Assert.NotNull(albums);
        Assert.Contains(albums!, a => !string.IsNullOrEmpty(a.BrowseId));

        var (playlists, plErr) = await CoreBridge.SearchAsync("chill lofi", "playlists");
        Assert.Null(plErr);
        Assert.NotNull(playlists);
        Assert.Contains(playlists!, p => !string.IsNullOrEmpty(p.BrowseId));

        var (home, homeErr) = await CoreBridge.GetHomeAsync();
        Assert.Null(homeErr);
        Assert.NotNull(home);
        Assert.True(home!.Count >= 4, $"Expected >= 4 Home shelves, got {home.Count}");

        var (explore, expErr) = await CoreBridge.GetExploreAsync();
        Assert.Null(expErr);
        Assert.NotNull(explore);
        Assert.NotEmpty(explore!.Moods);
        Assert.NotEmpty(explore.Shelves);

        var lyrics = await CoreBridge.GetLyricsAsync("khnokW3Mw24", "Instant Crush", "Daft Punk", 337.0);
        Assert.Equal("Synced", lyrics.Kind);
    }

    [Fact]
    public void QueueHelper_PlayDifferentPlaylist_FiltersUnplayableAndMapsStartIndex()
    {
        var salsaPlaylist = new List<TrackDto>
        {
            new("", null, "Unavailable Track", "Unknown", null, 0, "", "", "", false),
            new("salsa_1", null, "Llorarás", "Oscar D'León", null, 230, "3:50", "", "", false),
            new("   ", null, "Region Locked", "Unknown", null, 0, "", "", "", false),
            new("salsa_2", null, "Pedro Navaja", "Rubén Blades", null, 441, "7:21", "", "", false),
        };

        // Clicking Play All (index 0) skips unavailable track and starts at salsa_1
        var (playable0, start0) = QueueHelper.BuildPlayableQueue(salsaPlaylist, 0, t => t.VideoId);
        Assert.Equal(2, playable0.Count);
        Assert.Equal(0, start0);
        Assert.Equal("salsa_1", playable0[start0].VideoId);

        // Clicking track at original index 3 (salsa_2) maps cleanly to playable index 1
        var (playable3, start3) = QueueHelper.BuildPlayableQueue(salsaPlaylist, 3, t => t.VideoId);
        Assert.Equal(1, start3);
        Assert.Equal("salsa_2", playable3[start3].VideoId);

        // Previous playing track from another playlist returns -1 via FindTrackIndex,
        // while the new target track resolves cleanly to its exact index
        Assert.Equal(-1, QueueHelper.FindTrackIndex(playable0, "other_song_id", t => t.VideoId));
        Assert.Equal(0, QueueHelper.FindTrackIndex(playable0, playable0[start0].VideoId, t => t.VideoId));
    }

    [Fact]
    public void QueueHelper_EmptyOrAllUnplayable_ReturnsEmptyAndMinusOne()
    {
        var unplayable = new List<TrackDto>
        {
            new("", null, "Missing", "A", null, 0, "", "", "", false)
        };
        var (playable, start) = QueueHelper.BuildPlayableQueue(unplayable, 0, t => t.VideoId);
        Assert.Empty(playable);
        Assert.Equal(-1, start);
    }

    [Fact]
    public void QueueHelper_NextAndPrevBounds_NeverOutOfRange()
    {
        Assert.Equal(-1, QueueHelper.ComputeNextIndex(0, -1, false, 0, _ => 0));
        Assert.Equal(0, QueueHelper.ComputeNextIndex(5, -1, false, 0, _ => 0));
        Assert.Equal(2, QueueHelper.ComputeNextIndex(5, 1, false, 0, _ => 0));
        Assert.Equal(-1, QueueHelper.ComputeNextIndex(5, 4, false, 0, _ => 0));
        Assert.Equal(0, QueueHelper.ComputeNextIndex(5, 4, false, 1, _ => 0));
        // Shuffle avoids repeating currentIndex when count > 1
        Assert.Equal(2, QueueHelper.ComputeNextIndex(5, 1, true, 0, _ => 1));

        Assert.Equal(-1, QueueHelper.ComputePrevIndex(0, 0, 0));
        Assert.Equal(0, QueueHelper.ComputePrevIndex(5, -1, 0));
        Assert.Equal(4, QueueHelper.ComputePrevIndex(5, 0, 1));
        Assert.Equal(2, QueueHelper.ComputePrevIndex(5, 3, 0));

        // Deterministic next-track RAM preload peek
        Assert.Equal(1, QueueHelper.PeekNextTrackIndex(5, 0, shuffle: false, repeatMode: 0));
        Assert.Equal(-1, QueueHelper.PeekNextTrackIndex(5, 4, shuffle: false, repeatMode: 0));
        Assert.Equal(0, QueueHelper.PeekNextTrackIndex(5, 4, shuffle: false, repeatMode: 1));
        Assert.Equal(-1, QueueHelper.PeekNextTrackIndex(5, 1, shuffle: true, repeatMode: 0));
        Assert.Equal(-1, QueueHelper.PeekNextTrackIndex(5, 1, shuffle: false, repeatMode: 2));
        Assert.Equal(-1, QueueHelper.PeekNextTrackIndex(1, 0, shuffle: false, repeatMode: 1));
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void WheelScrollMath_ClientToDip_IsExactAcrossAllDpiScales(double dpiScale)
    {
        double xamlW = 1340.0;
        double xamlH = 840.0;
        int clientW = (int)Math.Round(xamlW * dpiScale);
        int clientH = (int)Math.Round(xamlH * dpiScale);

        // Right-panel center (900, 420 DIPs) scaled by DPI must map back to exact (900, 420) DIPs
        var (rx, ry) = WheelScrollMath.ClientToDip(
            (int)Math.Round(900.0 * dpiScale),
            (int)Math.Round(420.0 * dpiScale),
            clientW, clientH, xamlW, xamlH);
        Assert.InRange(rx, 899.0, 901.0);
        Assert.InRange(ry, 419.0, 421.0);

        // Left-panel center (200, 420 DIPs) must map back to exact (200, 420) DIPs
        var (lx, ly) = WheelScrollMath.ClientToDip(
            (int)Math.Round(200.0 * dpiScale),
            (int)Math.Round(420.0 * dpiScale),
            clientW, clientH, xamlW, xamlH);
        Assert.InRange(lx, 199.0, 201.0);
        Assert.InRange(ly, 419.0, 421.0);
    }

    [Fact]
    public void WheelScrollMath_AccumulatesAndReversesCleanly()
    {
        // Fast scroll down accumulates smoothly
        double y1 = WheelScrollMath.ComputeNextOffset(0, 0, 500, -120, 1000, 100);
        Assert.Equal(100, y1);
        double y2 = WheelScrollMath.ComputeNextOffset(20, y1, 40, -120, 1000, 100);
        Assert.Equal(200, y2);

        // Immediate direction reversal starts from live offset instead of overshooting
        double yRev = WheelScrollMath.ComputeNextOffset(120, 200, 40, 120, 1000, 100);
        Assert.Equal(20, yRev);

        // Clamps cleanly at 0 and maxScroll
        Assert.Equal(0, WheelScrollMath.ComputeNextOffset(20, 20, 500, 240, 1000, 100));
        Assert.Equal(1000, WheelScrollMath.ComputeNextOffset(950, 950, 500, -240, 1000, 100));
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    public void TrayHelper_ShouldHideToTray_RespectsSettingAndExplicitExit(
        bool closeToTrayEnabled, bool isExplicitExit, bool expectedHide)
    {
        Assert.Equal(expectedHide, TrayHelper.ShouldHideToTray(closeToTrayEnabled, isExplicitExit));
    }

    [Fact]
    public void TrayHelper_FormatTooltip_FormatsAndClampsToWin32Limit()
    {
        Assert.Equal("Sonor", TrayHelper.FormatTooltip(null, null));
        Assert.Equal("Sonor", TrayHelper.FormatTooltip("   ", "Artist"));
        Assert.Equal("Sonor — Instant Crush", TrayHelper.FormatTooltip("Instant Crush", ""));
        Assert.Equal("Sonor — Instant Crush · Daft Punk", TrayHelper.FormatTooltip("Instant Crush", "Daft Punk"));

        string longTitle = new string('A', 200);
        string tooltip = TrayHelper.FormatTooltip(longTitle, "Artist");
        Assert.Equal(TrayHelper.MaxTooltipLength, tooltip.Length);
        Assert.EndsWith("…", tooltip);
    }

    [Fact]
    public void CoreBridge_CloseToTraySetting_PersistsAcrossSaveAndLoad()
    {
        CoreBridge.Init();
        var original = CoreBridge.GetSettings();
        try
        {
            var disabled = CoreBridge.SaveSettings(original with { CloseToTray = false });
            Assert.False(disabled.CloseToTray);
            Assert.False(CoreBridge.GetSettings().CloseToTray);

            var enabled = CoreBridge.SaveSettings(original with { CloseToTray = true });
            Assert.True(enabled.CloseToTray);
            Assert.True(CoreBridge.GetSettings().CloseToTray);
        }
        finally
        {
            CoreBridge.SaveSettings(original);
        }
    }

    [Fact]
    public async Task RustBridge_TrackHasArtistAndAlbumLinks_AndArtistPageLoads()
    {
        CoreBridge.Init();
        var (tracks, searchErr) = await CoreBridge.SearchAsync("Daft Punk Instant Crush", "songs");
        Assert.Null(searchErr);
        Assert.NotNull(tracks);
        var first = tracks!.First();

        // Artist page loads cleanly via browseId (or fallback artist name)
        var (artist, artistErr) = await CoreBridge.GetArtistAsync(first.ArtistBrowseId, first.Artist);
        Assert.Null(artistErr);
        Assert.NotNull(artist);
        Assert.False(string.IsNullOrWhiteSpace(artist!.Name));
        Assert.NotEmpty(artist.TopSongs);

        // Album browse ID resolves cleanly (direct or via fallback)
        var albumId = first.AlbumBrowseId;
        if (string.IsNullOrEmpty(albumId))
        {
            var (resolved, albErr) = await CoreBridge.ResolveAlbumBrowseIdAsync(
                first.VideoId, first.Title, first.Artist, first.Album);
            Assert.Null(albErr);
            albumId = resolved;
        }
        Assert.False(string.IsNullOrEmpty(albumId));
        Assert.StartsWith("MPREb", albumId);
    }

    [Fact]
    public void PlaybackStateStore_SavesAndRestoresQueueTrackAndExactPosition()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"sonor_test_state_{Guid.NewGuid():N}.json");
        try
        {
            var t1 = new TrackDto("vid_1", null, "Song 1", "Artist 1", "Album 1", 210, "3:30", "https://img/1", "https://img/1h", false, null, null, "UC1", "MPREb_1");
            var t2 = new TrackDto("vid_2", null, "Song 2", "Artist 2", "Album 2", 185, "3:05", "https://img/2", "https://img/2h", true, null, null, "UC2", "MPREb_2");
            var state = new SavedPlaybackStateDto(
                Queue: new List<TrackDto> { t1, t2 },
                QueueIndex: 1,
                CurrentTrack: t2,
                PositionSecs: 74.5,
                DurationSecs: 185.0,
                Volume: 62.5,
                IsMuted: false,
                Shuffle: true,
                RepeatMode: 1);

            PlaybackStateStore.Save(state, tempFile);
            var loaded = PlaybackStateStore.Load(tempFile);

            Assert.NotNull(loaded);
            Assert.Equal(2, loaded!.Queue.Count);
            Assert.Equal(1, loaded.QueueIndex);
            Assert.Equal("vid_2", loaded.CurrentTrack?.VideoId);
            Assert.Equal("UC2", loaded.CurrentTrack?.ArtistBrowseId);
            Assert.Equal("MPREb_2", loaded.CurrentTrack?.AlbumBrowseId);
            Assert.Equal(74.5, loaded.PositionSecs);
            Assert.Equal(185.0, loaded.DurationSecs);
            Assert.Equal(62.5, loaded.Volume);
            Assert.False(loaded.IsMuted);
            Assert.True(loaded.Shuffle);
            Assert.Equal(1, loaded.RepeatMode);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void Localization_All20StoreLanguages_CompleteAndNormalized()
    {
        Assert.Equal(20, L10n.SupportedLanguages.Count);
        Assert.True(L10n.AllKeys.Count >= 100, $"Expected >=100 keys, got {L10n.AllKeys.Count}");

        var saved = L10n.Lang;
        try
        {
            foreach (var lang in L10n.SupportedLanguages)
            {
                L10n.Lang = lang.Code;
                Assert.Equal(lang.Code, L10n.Lang);
                Assert.False(string.IsNullOrWhiteSpace(lang.NativeName));
                Assert.False(string.IsNullOrWhiteSpace(L10n.GetYouTubeHl(lang.Code)));
                Assert.Equal(lang.Code == "ar", L10n.IsRtl(lang.Code));

                foreach (var key in L10n.AllKeys)
                {
                    var val = L10n.Get(key);
                    Assert.False(string.IsNullOrWhiteSpace(val), $"Empty translation for ({lang.Code}, {key})");
                    Assert.NotEqual(key, val);
                }
            }

            // Regional Windows culture normalization
            Assert.Equal("zh-CN", L10n.NormalizeLanguage("zh-Hans-CN"));
            Assert.Equal("zh-TW", L10n.NormalizeLanguage("zh-Hant-HK"));
            Assert.Equal("es", L10n.NormalizeLanguage("es-CO"));
            Assert.Equal("pt", L10n.NormalizeLanguage("pt-BR"));
            Assert.Equal("ar", L10n.NormalizeLanguage("ar-SA"));
            Assert.Equal("ja", L10n.NormalizeLanguage("ja-JP"));
            Assert.Equal("en", L10n.NormalizeLanguage("xx-ZZ"));
        }
        finally
        {
            L10n.Lang = saved;
        }
    }

    [Fact]
    public void TrackDto_KindLabelsAndSuggestSubtitles_FormatCleanly()
    {
        var saved = L10n.Lang;
        try
        {
            L10n.Lang = "en";
            var song = new TrackDto("vid1", null, "One More Time", "Daft Punk", "Discovery", 320, "5:20", "", "", false, null, "song");
            var artist = new TrackDto("", null, "Daft Punk", "25M monthly audience", null, 0, "", "", "", false, "UC_kRDKYrUlrbtrSiyu5Tflg", "artist");
            var artistPlain = new TrackDto("", null, "Daft Punk", "Artist", null, 0, "", "", "", false, "UC_kRDKYrUlrbtrSiyu5Tflg", "artist");
            var album = new TrackDto("", null, "Discovery", "Daft Punk • 2001", null, 0, "", "", "", false, "MPREb_12345", "album");
            var playlist = new TrackDto("", null, "Electronic Hits", "YouTube Music", null, 0, "", "", "", false, "VLPL12345", "playlist");

            Assert.True(song.IsSong);
            Assert.Equal("Song", song.KindLabel);
            Assert.Equal("Song · Daft Punk", song.SuggestSubtitle);

            Assert.True(artist.IsArtist);
            Assert.False(artist.IsSong);
            Assert.Equal("Artist", artist.KindLabel);
            Assert.Equal("Artist · 25M monthly audience", artist.SuggestSubtitle);
            Assert.Equal("Artist", artistPlain.SuggestSubtitle);

            Assert.True(album.IsAlbum);
            Assert.Equal("Album", album.KindLabel);
            Assert.Equal("Album · Daft Punk • 2001", album.SuggestSubtitle);

            Assert.True(playlist.IsPlaylist);
            Assert.Equal("Playlist", playlist.KindLabel);
            Assert.Equal("Playlist · YouTube Music", playlist.SuggestSubtitle);

            L10n.Lang = "es";
            Assert.Equal("Canción · Daft Punk", song.SuggestSubtitle);
            Assert.Equal("Artista · 25M monthly audience", artist.SuggestSubtitle);
            Assert.Equal("Álbum · Daft Punk • 2001", album.SuggestSubtitle);
        }
        finally
        {
            L10n.Lang = saved;
        }
    }

    [Fact]
    public void LayoutPreferences_NormalizeAndDefaultCleanly_FreeSettings()
    {
        Assert.Equal("left", LayoutPreferencesHelper.NormalizePlayerLayout(null));
        Assert.Equal("left", LayoutPreferencesHelper.NormalizePlayerLayout(""));
        Assert.Equal("left", LayoutPreferencesHelper.NormalizePlayerLayout("invalid"));
        Assert.Equal("left", LayoutPreferencesHelper.NormalizePlayerLayout("LEFT"));
        Assert.Equal("right", LayoutPreferencesHelper.NormalizePlayerLayout(" right "));
        Assert.Equal("bottom", LayoutPreferencesHelper.NormalizePlayerLayout("BOTTOM"));

        Assert.Equal("right", LayoutPreferencesHelper.NormalizeAccountPosition(null));
        Assert.Equal("right", LayoutPreferencesHelper.NormalizeAccountPosition(""));
        Assert.Equal("right", LayoutPreferencesHelper.NormalizeAccountPosition("center"));
        Assert.Equal("right", LayoutPreferencesHelper.NormalizeAccountPosition("RIGHT"));
        Assert.Equal("left", LayoutPreferencesHelper.NormalizeAccountPosition(" Left "));

        var defaults = new AppSettingsDto("en", "max");
        Assert.Equal("left", defaults.PlayerLayout);
        Assert.Equal("right", defaults.AccountPosition);
    }

    [Fact]
    public void LibraryDataDto_DeserializesUploadedTracksAndLegacyPayload()
    {
        var legacy = System.Text.Json.JsonSerializer.Deserialize<LibraryDataDto>(
            """{"playlists":[],"albums":[],"liked_tracks":[]}""");
        Assert.NotNull(legacy);
        Assert.Null(legacy!.UploadedTracks);

        var withUploads = System.Text.Json.JsonSerializer.Deserialize<LibraryDataDto>(
            """{"playlists":[],"albums":[],"liked_tracks":[],"uploaded_tracks":[{"video_id":"t_demo123456","title":"My Demo","artist":"Me","duration_secs":180,"duration_text":"3:00","thumbnail_url":"","high_res_thumbnail_url":""}],"songs":[{"video_id":"abc12345678","title":"Library Song","artist":"Daft Punk","duration_secs":210,"duration_text":"3:30","thumbnail_url":"","high_res_thumbnail_url":""}],"artists":[{"title":"Daft Punk","subtitle":"24 songs","browse_id":"UC_test123","video_id":"","thumbnail_url":"","kind":"artist"}]}""");
        Assert.NotNull(withUploads);
        Assert.NotNull(withUploads!.UploadedTracks);
        Assert.Single(withUploads.UploadedTracks!);
        Assert.Equal("t_demo123456", withUploads.UploadedTracks![0].VideoId);
        Assert.Equal("My Demo", withUploads.UploadedTracks![0].Title);
        Assert.NotNull(withUploads.Songs);
        Assert.Single(withUploads.Songs!);
        Assert.Equal("Library Song", withUploads.Songs![0].Title);
        Assert.NotNull(withUploads.Artists);
        Assert.Single(withUploads.Artists!);
        Assert.Equal("UC_test123", withUploads.Artists![0].BrowseId);
    }

    [Fact]
    public async Task LiveSearch_AllAndArtists_ReturnsArtistsAndSongs()
    {
        CoreBridge.Init();
        var (allResults, allErr) = await CoreBridge.SearchAsync("Daft Punk", "all");
        Assert.Null(allErr);
        Assert.NotNull(allResults);
        Assert.NotEmpty(allResults!);
        Assert.Contains(allResults!, r => r.IsArtist && !string.IsNullOrEmpty(r.BrowseId));
        Assert.Contains(allResults!, r => r.IsSong && !string.IsNullOrEmpty(r.VideoId));

        var (artistResults, artErr) = await CoreBridge.SearchAsync("Bad Bunny", "artists");
        Assert.Null(artErr);
        Assert.NotNull(artistResults);
        Assert.NotEmpty(artistResults!);
        Assert.All(artistResults!, r => Assert.True(r.IsArtist));
    }

    [Fact]
    public void PersonalizationStore_SavesNormalizesAndEnforcesSupporterEntitlement()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"sonor_pers_{Guid.NewGuid():N}.json");
        try
        {
            var custom = new PersonalizationState(
                ThemeMode: "oled",
                BackdropMaterial: "acrylic",
                DynamicAlbumAmbient: true,
                AccentPreset: "coral",
                LyricsAlignment: "center",
                LyricsSize: "large",
                LyricsDepthFocus: true,
                AmbientCoverGlow: true,
                CoverStyle: "vinyl");

            PersonalizationStore.Save(custom, tempFile);
            var loaded = PersonalizationStore.Load(tempFile);
            Assert.Equal("oled", loaded.ThemeMode);
            Assert.Equal("acrylic", loaded.BackdropMaterial);
            Assert.True(loaded.DynamicAlbumAmbient);
            Assert.Equal("coral", loaded.AccentPreset);
            Assert.Equal("center", loaded.LyricsAlignment);
            Assert.Equal("large", loaded.LyricsSize);
            Assert.True(loaded.LyricsDepthFocus);
            Assert.True(loaded.AmbientCoverGlow);
            Assert.Equal("vinyl", loaded.CoverStyle);

            // Non-supporter always resolves to clean defaults without mutating saved preferences
            var gated = PersonalizationStore.Effective(loaded, isSupporter: false);
            Assert.Equal(PersonalizationState.Default, gated);

            // Supporter unlocks full saved personalization
            var unlocked = PersonalizationStore.Effective(loaded, isSupporter: true);
            Assert.Equal(loaded, unlocked);

            // Invalid inputs normalize safely
            var invalid = new PersonalizationState("neon", "glass", true, "invalid_color", "right", "huge", true, true, "cassette", "not-a-hex").Normalize();
            Assert.Equal("default", invalid.ThemeMode);
            Assert.Equal("mica", invalid.BackdropMaterial);
            Assert.Equal("system", invalid.AccentPreset);
            Assert.Equal("left", invalid.LyricsAlignment);
            Assert.Equal("#FF5A5F", invalid.CustomAccentHex);

            // Custom ColorPicker hex accent normalizes & resolves RGB cleanly
            var customHex = new PersonalizationState(AccentPreset: "custom", CustomAccentHex: "#12ab34").Normalize();
            Assert.Equal("custom", customHex.AccentPreset);
            Assert.Equal("#12AB34", customHex.CustomAccentHex);
            var rgb = AccentPalettes.ResolveAccentRgb(customHex);
            Assert.Equal(((byte)0x12, (byte)0xAB, (byte)0x34), rgb);
            Assert.Equal("normal", invalid.LyricsSize);
            Assert.Equal("rounded", invalid.CoverStyle);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void AlbumColorExtractor_PrefersVibrantAccentOverDarkBackground()
    {
        // 4x4 BGRA buffer: 12 near-black pixels + 4 vibrant coral pixels (R=240, G=70, B=90)
        var pixels = new byte[16 * 4];
        for (int i = 0; i < 12; i++)
        {
            pixels[i * 4 + 0] = 10; // B
            pixels[i * 4 + 1] = 10; // G
            pixels[i * 4 + 2] = 12; // R
            pixels[i * 4 + 3] = 255;
        }
        for (int i = 12; i < 16; i++)
        {
            pixels[i * 4 + 0] = 90;  // B
            pixels[i * 4 + 1] = 70;  // G
            pixels[i * 4 + 2] = 240; // R
            pixels[i * 4 + 3] = 255;
        }

        var (r, g, b) = AlbumColorExtractor.ExtractDominantColor(pixels, 4, 4);
        Assert.True(r > 200, $"Expected vibrant red channel >200, got {r}");
        Assert.True(r > g && r > b);

        // Verify Gaussian multi-color bloom has transparent outer edge (zero hard square clipping!)
        // AND strictly satisfies WinUI/DXGI premultiplied BGRA8 invariant (B <= A, G <= A, R <= A)!
        var bloom = AlbumGlowGenerator.BuildCoverBloomBgra(pixels, 4, 4, outSize: 64, artSize: 32, blurRadius: 6, circular: false);
        Assert.Equal(64 * 64 * 4, bloom.Length);
        Assert.Equal(0, bloom[3]); // top-left corner alpha == 0
        int centerAlpha = bloom[(32 * 64 + 32) * 4 + 3];
        Assert.True(centerAlpha > 100, $"Expected glowing center alpha >100, got {centerAlpha}");
        for (int p = 0; p < bloom.Length; p += 4)
        {
            byte pb = bloom[p], pg = bloom[p + 1], pr = bloom[p + 2], pa = bloom[p + 3];
            Assert.True(pb <= pa && pg <= pa && pr <= pa,
                $"Premultiplied BGRA invariant violated at pixel {p / 4}: B={pb} G={pg} R={pr} A={pa}");
        }

        // Also verify ComputeCoverBloomPad aligns cover-art canvas bounds with bloom ratio
        double pad = AlbumGlowGenerator.ComputeCoverBloomPad(260.0);
        Assert.InRange(pad, 60.0, 120.0);

        // Verify Monochrome accent flips to high-contrast dark zinc in Light Mode
        var monoState = new PersonalizationState(AccentPreset: "monochrome");
        var monoLight = AccentPalettes.ResolveAccentRgbForTheme(monoState, isLight: true);
        var monoDark = AccentPalettes.ResolveAccentRgbForTheme(monoState, isLight: false);
        Assert.NotNull(monoLight);
        Assert.NotNull(monoDark);
        Assert.True(monoLight!.Value.R < 80 && monoLight.Value.G < 80 && monoLight.Value.B < 80);
        Assert.True(monoDark!.Value.R > 200);

        var ambient = AlbumGlowGenerator.BuildAmbientCanvasBgra(pixels, 4, 4, outSize: 48, blurRadius: 8);
        Assert.Equal(48 * 48 * 4, ambient.Length);
        Assert.Equal(255, ambient[3]); // full-bleed opaque ambient canvas
    }

    [Fact]
    public void QueueHelper_ShuffleDistribution_IsUniformAcrossNonCurrentIndices()
    {
        // With count=5 and currentIndex=1, calling ComputeNextIndex with nextInt(4) = 0,1,2,3
        // must hit each non-current index {0,2,3,4} exactly once (no 2x bias on currentIndex+1).
        var seen = new List<int>();
        for (int pick = 0; pick < 4; pick++)
        {
            int captured = pick;
            seen.Add(QueueHelper.ComputeNextIndex(5, 1, shuffle: true, repeatMode: 0, max =>
            {
                Assert.Equal(4, max);
                return captured;
            }));
        }
        Assert.Equal(new[] { 0, 2, 3, 4 }, seen);
    }

    [Fact]
    public void HomeCacheStore_SavesLoadsAndIsolatesByLangAndAuth()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"sonor_home_cache_test_{Guid.NewGuid():N}.json");
        try
        {
            var shelves = new List<ShelfDto>
            {
                new("Picked for you", new List<MediaItemDto>
                {
                    new("track", "vidA", "", "Instant Crush", "Daft Punk", "Daft Punk", 337, "5:37", "https://example.com/a.jpg", "", false)
                })
            };

            HomeCacheStore.Save("es", signedIn: true, shelves, tempFile);

            var hit = HomeCacheStore.LoadWithTimestamp("es", signedIn: true, tempFile);
            Assert.NotNull(hit);
            Assert.Single(hit!.Value.Shelves);
            Assert.Equal("Picked for you", hit.Value.Shelves[0].Title);
            Assert.True(hit.Value.SavedAtUtc > 0);

            // Different language or sign-in state must miss cleanly
            Assert.Null(HomeCacheStore.Load("en", signedIn: true, tempFile));
            Assert.Null(HomeCacheStore.Load("es", signedIn: false, tempFile));

            HomeCacheStore.Clear(tempFile);
            Assert.False(File.Exists(tempFile));
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }
}
