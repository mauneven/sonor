using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Sonor;
using Xunit;

namespace Sonor.Tests;

public class QualityOfLifeTests
{
    [Theory]
    [InlineData("123456789012345678", true)]
    [InlineData("1234567890123456789", true)]
    [InlineData("", false)]
    [InlineData("not-numeric", false)]
    [InlineData("12345", false)]
    public void DiscordClientIdValidationWorks(string id, bool expected)
    {
        Assert.Equal(expected, DiscordRpcHelper.IsValidClientId(id));
    }

    [Fact]
    public void DiscordActivityPayloadIncludesListeningCoverAndTimestamps()
    {
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var json = DiscordRpcHelper.BuildSetActivityJson(
            pid: 4242,
            title: "Moscow Mule",
            artist: "Bad Bunny",
            album: "Un Verano Sin Ti",
            coverUrl: "https://lh3.googleusercontent.com/cover=w544-h544",
            videoId: "p38WgakuYDo",
            isPlaying: true,
            positionSecs: 30,
            durationSecs: 245,
            nowUtc: now,
            nonce: "abc123");

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("SET_ACTIVITY", root.GetProperty("cmd").GetString());
        var activity = root.GetProperty("args").GetProperty("activity");
        Assert.Equal(2, activity.GetProperty("type").GetInt32());
        Assert.Equal("Moscow Mule", activity.GetProperty("details").GetString());
        Assert.Equal("Bad Bunny", activity.GetProperty("state").GetString());
        Assert.Equal("https://lh3.googleusercontent.com/cover=w544-h544", activity.GetProperty("assets").GetProperty("large_image").GetString());
        Assert.Equal("Un Verano Sin Ti", activity.GetProperty("assets").GetProperty("large_text").GetString());
        Assert.Equal(now.ToUnixTimeSeconds() - 30, activity.GetProperty("timestamps").GetProperty("start").GetInt64());
        Assert.Equal(now.ToUnixTimeSeconds() - 30 + 245, activity.GetProperty("timestamps").GetProperty("end").GetInt64());
        Assert.Equal("https://music.youtube.com/watch?v=p38WgakuYDo", activity.GetProperty("buttons")[0].GetProperty("url").GetString());
    }

    [Fact]
    public void DiscordActivityOmitsTimestampsWhenPaused()
    {
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var json = DiscordRpcHelper.BuildSetActivityJson(
            pid: 4242,
            title: "X",
            artist: "Feid",
            album: null,
            coverUrl: "not-a-url",
            videoId: "abc",
            isPlaying: false,
            positionSecs: 10,
            durationSecs: 200,
            nowUtc: now,
            nonce: "n1");

        using var doc = JsonDocument.Parse(json);
        var activity = doc.RootElement.GetProperty("args").GetProperty("activity");
        Assert.False(activity.TryGetProperty("timestamps", out _));
        Assert.Equal("X ", activity.GetProperty("details").GetString()); // Padded to >=2 chars for Discord
        Assert.Contains("Paused", activity.GetProperty("state").GetString());
        Assert.False(activity.GetProperty("assets").TryGetProperty("large_image", out _));
    }

    [Fact]
    public void DiscordIpcFrameEncodingMatchesLittleEndianSpec()
    {
        var frame = DiscordRpcHelper.EncodeFrame(1, "{\"ok\":true}");
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(0, 4)));
        Assert.Equal(11, BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(4, 4)));
        Assert.Equal("{\"ok\":true}", Encoding.UTF8.GetString(frame, 8, 11));
    }

    [Fact]
    public void SleepTimerCountdownAndEndOfTrackWork()
    {
        var timer = new SleepTimerState();
        var t0 = new DateTime(2026, 12, 1, 22, 0, 0, DateTimeKind.Utc);
        Assert.False(timer.IsActive);

        timer.StartMinutes(30, t0);
        Assert.True(timer.IsActive);
        Assert.Equal(SleepTimerMode.Countdown, timer.Mode);
        Assert.False(timer.IsExpired(t0.AddMinutes(15)));
        Assert.Equal("15:00", SleepTimerState.FormatBadge(timer.GetRemaining(t0.AddMinutes(15))));
        Assert.True(timer.IsExpired(t0.AddMinutes(30)));

        timer.StartEndOfTrack();
        Assert.Equal(SleepTimerMode.EndOfTrack, timer.Mode);
        Assert.False(timer.IsExpired(t0.AddHours(5)));

        timer.Cancel();
        Assert.False(timer.IsActive);
        Assert.Equal(SleepTimerMode.Off, timer.Mode);
    }

    private static TrackDto MakeTrack(string id, string title, string artist, string? browseId = null) =>
        new(id, null, title, artist, null, 200, "3:20", "", "", false, browseId);

    [Fact]
    public void PlaylistRecommendations_ExcludesExistingByIdAndNormalizedTitleArtist()
    {
        var existing = new List<TrackDto>
        {
            MakeTrack("vid1", "Espresso", "Sabrina Carpenter"),
            MakeTrack("vid2", "Let It Happen", "Tame Impala")
        };

        var seed1 = new List<TrackDto>
        {
            MakeTrack("vid1", "Espresso", "Sabrina Carpenter"),                     // exact videoId duplicate
            MakeTrack("vid1_alt", "Espresso (Official Audio)", "Sabrina Carpenter"), // alternate upload duplicate
            MakeTrack("vid3", "Please Please Please", "Sabrina Carpenter"),
            MakeTrack("vid4", "The Less I Know The Better", "Tame Impala")
        };

        var seed2 = new List<TrackDto>
        {
            MakeTrack("vid2", "Let It Happen", "Tame Impala"),                      // exact videoId duplicate
            MakeTrack("vid4", "The Less I Know The Better", "Tame Impala"),         // multi-seed match -> ranked #1
            MakeTrack("vid5", "Borderline", "Tame Impala"),
            MakeTrack("vid_album", "Currents", "Tame Impala", browseId: "MPREb_123") // non-song -> skipped
        };

        var recs = PlaylistRecommendationHelper.RankAndFilterRecommendations(
            existing,
            new IReadOnlyList<TrackDto>[] { seed1, seed2 },
            maxResults: 8);

        Assert.Equal(3, recs.Count);
        Assert.Equal("vid4", recs[0].VideoId); // multi-seed match ranked first
        Assert.DoesNotContain(recs, t => t.VideoId is "vid1" or "vid1_alt" or "vid2" or "vid_album");
    }

    [Fact]
    public void PlaylistRecommendations_SelectsDistinctArtistSeedsAndRotatesOnRefresh()
    {
        var tracks = new List<TrackDto>
        {
            MakeTrack("a1", "Song A1", "Artist A"),
            MakeTrack("a2", "Song A2", "Artist A"),
            MakeTrack("b1", "Song B1", "Artist B"),
            MakeTrack("c1", "Song C1", "Artist C"),
            MakeTrack("d1", "Song D1", "Artist D")
        };

        var seeds0 = PlaylistRecommendationHelper.SelectRecommendationSeeds(tracks, maxSeeds: 3, rotationOffset: 0);
        Assert.Equal(3, seeds0.Count);
        Assert.Equal(3, seeds0.Distinct().Count());
        // Must pick 3 different artists rather than both a1 and a2
        Assert.False(seeds0.Contains("a1") && seeds0.Contains("a2"));

        var seeds1 = PlaylistRecommendationHelper.SelectRecommendationSeeds(tracks, maxSeeds: 3, rotationOffset: 2);
        Assert.Equal(3, seeds1.Count);
        Assert.NotEqual(seeds0[0], seeds1[0]);

        // Regression: when playlist length is a multiple of maxSeeds (e.g. 12 % 4 == 0),
        // coprime stride must visit tracks outside the same mod-3 residue class!
        var twelveTracks = Enumerable.Range(0, 12)
            .Select(i => MakeTrack($"t{i}", $"Song {i}", $"Artist {i}"))
            .ToList();
        var seedsDiv = PlaylistRecommendationHelper.SelectRecommendationSeeds(twelveTracks, maxSeeds: 4, rotationOffset: 0);
        Assert.Equal(4, seedsDiv.Count);
        Assert.Equal(4, seedsDiv.Distinct().Count());
    }

    [Fact]
    public void DiscordRpcHelper_SanitizeField_PreservesSurrogatePairsAndCapsLength()
    {
        // Emoji ("🎵" = 2 UTF-16 code units) placed right on the maxLen boundary must never leave a dangling high surrogate
        string input = new string('a', 15) + "🎵tail";
        string sanitized = DiscordRpcHelper.SanitizeField(input, "fallback", maxLen: 16);
        Assert.True(sanitized.Length <= 16);
        Assert.False(char.IsHighSurrogate(sanitized[^1]), "Dangling high surrogate found at end of sanitized field!");
    }

    [Fact]
    public void NavigationHistory_ArtistToAlbumToRelatedArtist_StepsBackOneLevelAtATimeWithScrollOffsets()
    {
        var nav = new NavigationHistory();
        Assert.False(nav.CanGoBack);
        Assert.Equal("home", nav.Current.Page);

        // Home (y=620) -> Artist A (y=340) -> Album B (y=150) -> Artist C -> Settings
        nav.NavigateForward(NavHistoryEntry.Artist("UC_feid", "Feid"), currentScrollY: 620);
        nav.NavigateForward(NavHistoryEntry.Collection("MPREb_album1", "FERXXOCALIPSIS"), currentScrollY: 340);
        nav.NavigateForward(NavHistoryEntry.Artist("UC_badbunny", "Bad Bunny"), currentScrollY: 150);
        nav.NavigateForward(NavHistoryEntry.Settings(), currentScrollY: 85);

        Assert.Equal(4, nav.BackCount);

        var b1 = nav.PopBack();
        Assert.NotNull(b1);
        Assert.Equal("artist", b1!.Page);
        Assert.Equal("UC_badbunny", b1.ArtistBrowseId);
        Assert.Equal(85, b1.ScrollY);

        var b2 = nav.PopBack();
        Assert.NotNull(b2);
        Assert.Equal("collection", b2!.Page);
        Assert.Equal("MPREb_album1", b2.BrowseId);
        Assert.Equal(150, b2.ScrollY);

        var b3 = nav.PopBack();
        Assert.NotNull(b3);
        Assert.Equal("artist", b3!.Page);
        Assert.Equal("UC_feid", b3.ArtistBrowseId);
        Assert.Equal(340, b3.ScrollY);

        var b4 = nav.PopBack();
        Assert.NotNull(b4);
        Assert.Equal("home", b4!.Page);
        Assert.Equal(620, b4.ScrollY);
        Assert.False(nav.CanGoBack);
    }

    [Fact]
    public void NavigationHistory_InPlaceSearchFilterAndDeletedPlaylistCleanup_WorkCleanly()
    {
        var nav = new NavigationHistory();
        nav.ResetToRoot(NavHistoryEntry.Explore());
        nav.NavigateForward(NavHistoryEntry.Mood("FEmusic_mood", "p1", "Chill"), currentScrollY: 410);
        nav.NavigateForward(NavHistoryEntry.Collection("VLPL_mine", "My Mix"), currentScrollY: 200);
        nav.NavigateForward(NavHistoryEntry.Search("tame impala", "all"), currentScrollY: 90);
        // Switching filter tabs for the same search query must update in-place without pushing extra back entries
        nav.NavigateForward(NavHistoryEntry.Search("tame impala", "songs"), currentScrollY: 0);
        Assert.Equal(3, nav.BackCount);

        // Deleting a playlist purges it from back history so Back jumps cleanly past the deleted playlist
        nav.RemoveCollection("PL_mine");
        Assert.Equal(2, nav.BackCount);

        var backToMood = nav.PopBack();
        Assert.Equal("mood", backToMood!.Page);
        Assert.Equal(200, backToMood.ScrollY);

        var backToExplore = nav.PopBack();
        Assert.Equal("explore", backToExplore!.Page);
        Assert.Equal(410, backToExplore.ScrollY);
        Assert.False(nav.CanGoBack);
    }

    [Fact]
    public void PlaylistRecommendations_RefreshExcludesPreviouslyDismissedSessionTracks()
    {
        static TrackDto T(string id, string title, string artist) =>
            new(id, null, title, artist, null, 200, "3:20", "", "", false);

        var existing = new List<TrackDto> { T("s1", "Seed One", "Artist A") };
        var pool = new List<TrackDto>
        {
            T("r1", "Shown Before 1", "Artist B"),
            T("r2", "Shown Before 2", "Artist C"),
            T("r3", "Fresh Track 1", "Artist D"),
            T("r4", "Fresh Track 2", "Artist E"),
        };

        var dismissed = new HashSet<string>(StringComparer.Ordinal) { "r1", "r2" };
        var refreshed = PlaylistRecommendationHelper.RankAndFilterRecommendations(
            existing,
            [pool],
            excludedVideoIds: dismissed,
            maxResults: 8);

        Assert.Equal(2, refreshed.Count);
        Assert.DoesNotContain(refreshed, t => t.VideoId is "r1" or "r2");
        Assert.Contains(refreshed, t => t.VideoId == "r3");
        Assert.Contains(refreshed, t => t.VideoId == "r4");
    }

    [Fact]
    public void HomePersonalization_BuildSeedPlan_BalancesRecentLikesAndPlaylists()
    {
        static TrackDto T(string id, string title, string artist) =>
            new(id, null, title, artist, null, 210, "3:30", "", "", false);

        var recent = new List<TrackDto>
        {
            T("rec1", "Track R1", "Daft Punk"),
            T("rec2", "Track R2", "Daft Punk"),
        };
        var liked = new List<TrackDto>
        {
            T("lik1", "Track L1", "Tame Impala"),
            T("lik2", "Track L2", "Radiohead"),
        };
        var pl1 = new List<TrackDto>
        {
            T("p1_1", "Track P1", "Arctic Monkeys"),
            T("p1_2", "Track P2", "The Strokes"),
        };
        var pl2 = new List<TrackDto>
        {
            T("p2_1", "Track P3", "Gorillaz"),
        };

        var plan = HomePersonalizationHelper.BuildSeedPlan(
            recent,
            liked,
            [pl1, pl2],
            maxPrimarySeeds: 4,
            maxPlaylistSeeds: 3,
            rotationOffset: 0);

        Assert.Equal(4, plan.PrimarySeeds.Count);
        // Should draw from all 4 taste sources with distinct artists
        Assert.Contains(plan.PrimarySeeds, t => t.VideoId == "rec1");
        Assert.Contains(plan.PrimarySeeds, t => t.VideoId == "lik1");
        Assert.Contains(plan.PrimarySeeds, t => t.VideoId == "p1_1");
        Assert.Contains(plan.PrimarySeeds, t => t.VideoId == "p2_1");

        // Playlist seeds should prefer songs not already in primary seeds
        Assert.Contains(plan.PlaylistSeeds, t => t.VideoId == "p1_2");
        Assert.Equal("Daft Punk", plan.TopArtistName);
    }

    [Fact]
    public void HomePersonalization_FiltersUnrelatedGenericShelvesAndKeepsTasteOverlappingOnes()
    {
        static MediaItemDto Item(string kind, string id, string title, string subtitle, string artist = "") =>
            new(kind, kind == "track" ? id : "", kind == "track" ? "" : id, title, subtitle, artist, 200, "3:20", "", "", false);

        var personalized = new List<ShelfDto>
        {
            new("Picked for you", [Item("track", "p1", "Let It Happen", "Tame Impala", "Tame Impala")]),
            new("Listen again", [Item("track", "p2", "Instant Crush", "Daft Punk", "Daft Punk")]),
            new("From your library", [Item("playlist", "VLPL1", "My Indie Mix", "Playlist")]),
        };

        var rawYoutube = new List<ShelfDto>
        {
            // Generic filler shelves with zero artist overlap -> must be dropped!
            new("Song mixes", [Item("track", "g1", "Snowman", "Sia", "Sia"), Item("track", "g2", "GTAVI", "Travis Scott", "Travis Scott")]),
            new("Pump it up", [Item("playlist", "PLx1", "Cumbia Pop", "Fer Vazquez, Tiago PZK")]),
            new("Trending community playlists", [Item("playlist", "PLx2", "Salsa que me gustan", "8.2M views")]),
            new("Latin Urban Playlists", [Item("playlist", "PLx3", "Perreo", "Anuel AA, Blessd")]),
            new("Featured playlists for you", [Item("playlist", "PLx4", "Trending 20 Colombia", "YouTube Charts")]),
            // Duplicate of local Listen again -> must be dropped!
            new("Listen again", [Item("track", "dup1", "Instant Crush", "Daft Punk", "Daft Punk")]),
            // Truly matching taste shelf -> must be KEPT!
            new("New releases", [
                Item("album", "MPREb1", "New Daft", "Daft Punk", "Daft Punk"),
                Item("album", "MPREb2", "New Tame", "Tame Impala", "Tame Impala"),
            ]),
            // Explicit personal YouTube mix -> must be KEPT!
            new("Mixed for you", [Item("playlist", "RD1", "My Supermix", "Tame Impala, Daft Punk")]),
        };

        var tasteArtists = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Tame Impala", "Daft Punk" };
        var knownIds = new HashSet<string>(StringComparer.Ordinal) { "p2" };

        var merged = HomePersonalizationHelper.MergeHomeShelves(
            personalized,
            rawYoutube,
            tasteArtists,
            knownIds,
            hasLocalListenAgain: true,
            hasLocalLibraryShelf: true);

        Assert.Equal(5, merged.Count);
        Assert.Equal("Picked for you", merged[0].Title);
        Assert.Equal("Listen again", merged[1].Title);
        Assert.Equal("From your library", merged[2].Title);
        Assert.Contains(merged, s => s.Title == "New releases");
        Assert.Contains(merged, s => s.Title == "Mixed for you");
        Assert.DoesNotContain(merged, s => s.Title is "Song mixes" or "Pump it up" or "Trending community playlists" or "Latin Urban Playlists" or "Featured playlists for you");
    }

    [Fact]
    public void HomePersonalization_LoggedOutZeroTaste_PreservesRawYoutubeHome()
    {
        var raw = new List<ShelfDto>
        {
            new("New releases", [new MediaItemDto("album", "", "MPREb1", "Album A", "Artist A", "Artist A", 0, "", "", "", false)]),
            new("Pump it up", [new MediaItemDto("playlist", "", "PL1", "Workout", "Mix", "", 0, "", "", "", false)]),
        };

        var merged = HomePersonalizationHelper.MergeHomeShelves(
            [],
            raw,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(StringComparer.Ordinal),
            hasLocalListenAgain: false,
            hasLocalLibraryShelf: false);

        Assert.Equal(2, merged.Count);
        Assert.Equal("New releases", merged[0].Title);
        Assert.Equal("Pump it up", merged[1].Title);
    }

    [Fact]
    public void PlaybackStateStore_PersistsAndSanitizesRecentTracks()
    {
        static TrackDto T(string id, string title) => new(id, null, title, "Artist", null, 180, "3:00", "", "", false);

        var recent = Enumerable.Range(1, 50).Select(i => T($"v{i}", $"Song {i}")).ToList();
        recent.Insert(2, T("v1", "Duplicate Song 1"));

        var state = new SavedPlaybackStateDto(
            Queue: [T("v1", "Song 1")],
            QueueIndex: 0,
            CurrentTrack: T("v1", "Song 1"),
            PositionSecs: 42,
            DurationSecs: 180,
            RecentTracks: recent);

        var tempFile = Path.Combine(Path.GetTempPath(), $"sonor_state_test_{Guid.NewGuid():N}.json");
        try
        {
            PlaybackStateStore.Save(state, tempFile);
            var loaded = PlaybackStateStore.Load(tempFile);
            Assert.NotNull(loaded);
            Assert.NotNull(loaded!.RecentTracks);
            Assert.Equal(PlaybackStateStore.MaxPersistedRecentTracks, loaded.RecentTracks!.Count);
            Assert.Equal("v1", loaded.RecentTracks[0].VideoId);
            Assert.Equal(1, loaded.RecentTracks.Count(t => t.VideoId == "v1"));
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void CaptureQueue_BoundsLargeSnapshotsAndLocatesTrackAfterReordering()
    {
        var queue = Enumerable.Range(0, 10_000).Select(i =>
            new TrackDto($"q{i}", null, "Song", "Artist", null, 180, "3:00", "", "", false)).ToList();
        var (tracks, index) = PlaybackStateStore.CaptureQueue(queue, 12, queue[6000]);
        Assert.Equal(PlaybackStateStore.MaxPersistedQueueItems, tracks.Count);
        Assert.Equal(50, index);
        Assert.Same(queue[6000], tracks[index]);
        Assert.Same(queue[6149], tracks[^1]);
    }

    [Fact]
    public void PlaybackStateStore_Sanitize_CentersLargeQueueWindowAndGuardsNonFiniteValues()
    {
        static TrackDto T(string id) => new(id, null, $"Song {id}", "Artist", null, 180, "3:00", "", "", false);
        var bigQueue = Enumerable.Range(0, 300).Select(i => T($"q{i}")).ToList();
        var state = new SavedPlaybackStateDto(
            Queue: bigQueue,
            QueueIndex: 250,
            CurrentTrack: bigQueue[250],
            PositionSecs: double.NaN,
            DurationSecs: double.PositiveInfinity,
            Volume: double.NaN);

        var sanitized = PlaybackStateStore.Sanitize(state);
        Assert.NotNull(sanitized);
        Assert.Equal(200, sanitized!.Queue.Count);
        Assert.InRange(sanitized.QueueIndex, 0, sanitized.Queue.Count - 1);
        Assert.Equal("q250", sanitized.Queue[sanitized.QueueIndex].VideoId);
        // Must still contain upcoming tracks after q250!
        Assert.Contains(sanitized.Queue, t => t.VideoId == "q299");
        Assert.Equal(0, sanitized.PositionSecs);
        Assert.Equal(180, sanitized.DurationSecs);
        Assert.Equal(85, sanitized.Volume);
    }

    [Fact]
    public void CoreBridge_AllDllImportExportsExistInNativeLibrary()
    {
        var dllPath = Path.Combine(AppContext.BaseDirectory, "sonor_core.dll");
        if (!File.Exists(dllPath))
            return;

        nint handle = System.Runtime.InteropServices.NativeLibrary.Load(dllPath);
        try
        {
            var methods = typeof(CoreBridge).GetMethods(
                System.Reflection.BindingFlags.NonPublic
                | System.Reflection.BindingFlags.Public
                | System.Reflection.BindingFlags.Static);

            var missing = new List<string>();
            int checkedCount = 0;
            foreach (var m in methods)
            {
                var attr = System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Runtime.InteropServices.DllImportAttribute>(m);
                if (attr is null || !string.Equals(attr.Value, "sonor_core.dll", StringComparison.OrdinalIgnoreCase))
                    continue;
                var exportName = string.IsNullOrEmpty(attr.EntryPoint) ? m.Name : attr.EntryPoint;
                checkedCount++;
                if (!System.Runtime.InteropServices.NativeLibrary.TryGetExport(handle, exportName, out _))
                    missing.Add(exportName);
            }

            Assert.True(checkedCount >= 20, $"Expected at least 20 P/Invoke exports, found {checkedCount}");
            Assert.Empty(missing);
        }
        finally
        {
            System.Runtime.InteropServices.NativeLibrary.Free(handle);
        }
    }

    [Fact]
    public void BoundedCacheHelper_EvictsOldestTimestampAndCapsCappedDictionaries()
    {
        var t0 = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        var cache = new Dictionary<string, (string Val, DateTime Ts)>(StringComparer.OrdinalIgnoreCase);

        BoundedCacheHelper.SetWithTimestamp(cache, "a", ("A", t0.AddMinutes(1)), 3, v => v.Item2);
        BoundedCacheHelper.SetWithTimestamp(cache, "b", ("B", t0.AddMinutes(2)), 3, v => v.Item2);
        BoundedCacheHelper.SetWithTimestamp(cache, "c", ("C", t0.AddMinutes(3)), 3, v => v.Item2);
        Assert.Equal(3, cache.Count);

        // Updating existing key must not evict another entry
        BoundedCacheHelper.SetWithTimestamp(cache, "a", ("A2", t0.AddMinutes(4)), 3, v => v.Item2);
        Assert.Equal(3, cache.Count);
        Assert.Equal("A2", cache["a"].Val);

        // Inserting 4th key must evict oldest ("b" at t0+2m)
        BoundedCacheHelper.SetWithTimestamp(cache, "d", ("D", t0.AddMinutes(5)), 3, v => v.Item2);
        Assert.Equal(3, cache.Count);
        Assert.False(cache.ContainsKey("b"));
        Assert.True(cache.ContainsKey("a"));
        Assert.True(cache.ContainsKey("c"));
        Assert.True(cache.ContainsKey("d"));

        // Capped map never exceeds maxEntries
        var simple = new Dictionary<string, double>(StringComparer.Ordinal);
        for (int i = 0; i < 100; i++)
            BoundedCacheHelper.SetCapped(simple, $"k{i}", i, 16);
        Assert.Equal(16, simple.Count);
        Assert.True(simple.ContainsKey("k99"));
    }

    [Fact]
    public void BoundedCacheHelper_GetCardThumbnailUrl_UsesCrisp256PxForGoogleCdn()
    {
        var g = BoundedCacheHelper.GetCardThumbnailUrl(
            "https://lh3.googleusercontent.com/abc=w60-h60-l90-rj",
            "https://lh3.googleusercontent.com/abc=w544-h544-l90-rj");
        Assert.Equal("https://lh3.googleusercontent.com/abc=w256-h256-l90-rj", g);

        var yt = BoundedCacheHelper.GetCardThumbnailUrl(
            "https://i.ytimg.com/vi/abc/hqdefault.jpg",
            "https://i.ytimg.com/vi/abc/maxresdefault.jpg");
        Assert.Equal("https://i.ytimg.com/vi/abc/maxresdefault.jpg", yt);

        Assert.Equal(string.Empty, BoundedCacheHelper.GetCardThumbnailUrl("", null));
    }
}
