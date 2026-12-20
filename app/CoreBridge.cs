using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sonor;

public record AppSettingsDto(
    [property: JsonPropertyName("language")] string Language,
    [property: JsonPropertyName("audio_quality")] string AudioQuality,
    [property: JsonPropertyName("sidebar_width")] double SidebarWidth = 392.0,
    [property: JsonPropertyName("close_to_tray")] bool CloseToTray = true,
    [property: JsonPropertyName("discord_rpc")] bool DiscordRpc = false,
    [property: JsonPropertyName("discord_client_id")] string DiscordClientId = "",
    [property: JsonPropertyName("player_layout")] string PlayerLayout = "left",
    [property: JsonPropertyName("account_position")] string AccountPosition = "right"
);

public record ArtistRefDto(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("browse_id")] string? BrowseId = null
);

public record TrackDto(
    [property: JsonPropertyName("video_id")] string VideoId,
    [property: JsonPropertyName("set_video_id")] string? SetVideoId,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("artist")] string Artist,
    [property: JsonPropertyName("album")] string? Album,
    [property: JsonPropertyName("duration_secs")] double DurationSecs,
    [property: JsonPropertyName("duration_text")] string DurationText,
    [property: JsonPropertyName("thumbnail_url")] string ThumbnailUrl,
    [property: JsonPropertyName("high_res_thumbnail_url")] string HighResThumbnailUrl,
    [property: JsonPropertyName("is_explicit")] bool IsExplicit,
    [property: JsonPropertyName("browse_id")] string? BrowseId = null,
    [property: JsonPropertyName("item_kind")] string? ItemKind = null,
    [property: JsonPropertyName("artist_browse_id")] string? ArtistBrowseId = null,
    [property: JsonPropertyName("album_browse_id")] string? AlbumBrowseId = null,
    [property: JsonPropertyName("artists")] List<ArtistRefDto>? Artists = null
)
{
    public bool IsArtist => string.Equals(ItemKind, "artist", StringComparison.OrdinalIgnoreCase)
        || (!string.IsNullOrEmpty(BrowseId) && BrowseId.StartsWith("UC", StringComparison.OrdinalIgnoreCase));
    public bool IsAlbum => string.Equals(ItemKind, "album", StringComparison.OrdinalIgnoreCase)
        || (!string.IsNullOrEmpty(BrowseId) && BrowseId.StartsWith("MPREb", StringComparison.OrdinalIgnoreCase));
    public bool IsPlaylist => string.Equals(ItemKind, "playlist", StringComparison.OrdinalIgnoreCase)
        || (!string.IsNullOrEmpty(BrowseId) && !IsArtist && !IsAlbum);
    public bool IsSong => string.IsNullOrEmpty(BrowseId) && !string.IsNullOrEmpty(VideoId);

    public string KindLabel => IsArtist
        ? L10n.Get("info_artist")
        : IsAlbum
            ? L10n.Get("album_label")
            : IsPlaylist
                ? L10n.Get("playlist_label")
                : L10n.Get("song_label");

    public string SuggestSubtitle
    {
        get
        {
            var kind = KindLabel;
            var detail = Artist?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(detail)
                || string.Equals(detail, kind, StringComparison.OrdinalIgnoreCase)
                || string.Equals(detail, ItemKind, StringComparison.OrdinalIgnoreCase))
                return kind;
            return $"{kind} · {detail}";
        }
    }

    public string Subtitle => string.IsNullOrWhiteSpace(Album) ? Artist : $"{Artist} • {Album}";
    public override string ToString() => $"{Title} — {Artist}";
}

public record MediaItemDto(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("video_id")] string VideoId,
    [property: JsonPropertyName("browse_id")] string BrowseId,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("subtitle")] string Subtitle,
    [property: JsonPropertyName("artist")] string Artist,
    [property: JsonPropertyName("duration_secs")] double DurationSecs,
    [property: JsonPropertyName("duration_text")] string DurationText,
    [property: JsonPropertyName("thumbnail_url")] string ThumbnailUrl,
    [property: JsonPropertyName("high_res_thumbnail_url")] string HighResThumbnailUrl,
    [property: JsonPropertyName("is_explicit")] bool IsExplicit,
    [property: JsonPropertyName("artist_browse_id")] string? ArtistBrowseId = null,
    [property: JsonPropertyName("album_browse_id")] string? AlbumBrowseId = null,
    [property: JsonPropertyName("artists")] List<ArtistRefDto>? Artists = null
)
{
    public TrackDto ToTrack() => new(
        VideoId, null, Title, Artist, null, DurationSecs, DurationText, ThumbnailUrl, HighResThumbnailUrl, IsExplicit,
        null, null, ArtistBrowseId, AlbumBrowseId, Artists);
}

public record ShelfDto(
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("items")] List<MediaItemDto> Items
);

public record MoodChipDto(
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("color_hex")] string ColorHex,
    [property: JsonPropertyName("browse_id")] string BrowseId,
    [property: JsonPropertyName("params")] string Params
);

public record ExploreDataDto(
    [property: JsonPropertyName("moods")] List<MoodChipDto> Moods,
    [property: JsonPropertyName("shelves")] List<ShelfDto> Shelves
);

public record LibraryDataDto(
    [property: JsonPropertyName("playlists")] List<MediaItemDto> Playlists,
    [property: JsonPropertyName("albums")] List<MediaItemDto> Albums,
    [property: JsonPropertyName("liked_tracks")] List<TrackDto> LikedTracks,
    [property: JsonPropertyName("uploaded_tracks")] List<TrackDto>? UploadedTracks = null,
    [property: JsonPropertyName("songs")] List<TrackDto>? Songs = null,
    [property: JsonPropertyName("artists")] List<MediaItemDto>? Artists = null
);

public record CollectionDetailDto(
    [property: JsonPropertyName("playlist_id")] string PlaylistId,
    [property: JsonPropertyName("is_editable")] bool IsEditable,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("subtitle")] string Subtitle,
    [property: JsonPropertyName("thumbnail_url")] string ThumbnailUrl,
    [property: JsonPropertyName("tracks")] List<TrackDto> Tracks,
    [property: JsonPropertyName("is_album")] bool IsAlbum = false,
    [property: JsonPropertyName("audio_playlist_id")] string? AudioPlaylistId = null,
    [property: JsonPropertyName("is_saved_to_library")] bool IsSavedToLibrary = false
);

public record ArtistDetailDto(
    [property: JsonPropertyName("browse_id")] string BrowseId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("subscribers")] string Subscribers,
    [property: JsonPropertyName("thumbnail_url")] string ThumbnailUrl,
    [property: JsonPropertyName("top_songs")] List<TrackDto> TopSongs,
    [property: JsonPropertyName("shelves")] List<ShelfDto> Shelves
);

public record AudioStreamDto(
    [property: JsonPropertyName("bitrate_kbps")] uint BitrateKbps,
    [property: JsonPropertyName("itag")] uint Itag,
    [property: JsonPropertyName("duration_secs")] double DurationSecs
);

public record LyricLineDto(
    [property: JsonPropertyName("time_secs")] double TimeSecs,
    [property: JsonPropertyName("text")] string Text
);

public record LyricsPayloadDto(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("data")] JsonElement? Data
);

public record AccountInfoDto(
    [property: JsonPropertyName("signed_in")] bool SignedIn,
    [property: JsonPropertyName("account_name")] string AccountName,
    [property: JsonPropertyName("account_handle")] string AccountHandle,
    [property: JsonPropertyName("avatar_url")] string? AvatarUrl,
    [property: JsonPropertyName("is_premium")] bool IsPremium
);

public record PlaybackSnapshotDto(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("position_secs")] double PositionSecs,
    [property: JsonPropertyName("duration_secs")] double DurationSecs,
    [property: JsonPropertyName("track_ended")] bool TrackEnded,
    [property: JsonPropertyName("bitrate_kbps")] uint BitrateKbps,
    [property: JsonPropertyName("error")] string? Error
);

public record FfiEnvelope<T>(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("data")] T? Data,
    [property: JsonPropertyName("error")] string? Error
);

public static class CoreBridge
{
    private const string DllName = "sonor_core.dll";
    internal static readonly JsonSerializerOptions JsonOptions = new();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void sonor_init();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void sonor_free_string(IntPtr ptr);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sonor_get_settings();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sonor_set_settings([MarshalAs(UnmanagedType.LPUTF8Str)] string json);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sonor_search([MarshalAs(UnmanagedType.LPUTF8Str)] string query, [MarshalAs(UnmanagedType.LPUTF8Str)] string filter);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sonor_search_suggestions([MarshalAs(UnmanagedType.LPUTF8Str)] string query);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sonor_get_home();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sonor_get_explore();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sonor_browse([MarshalAs(UnmanagedType.LPUTF8Str)] string browseId, [MarshalAs(UnmanagedType.LPUTF8Str)] string @params);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sonor_get_library();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sonor_get_collection([MarshalAs(UnmanagedType.LPUTF8Str)] string browseId);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sonor_get_artist(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string browseId,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string fallbackName);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sonor_resolve_album(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string videoId,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string title,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string artist,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string albumHint);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sonor_create_playlist(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string title,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string description,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string privacy);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sonor_add_to_playlist(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string playlistId,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string videoId);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sonor_remove_from_playlist(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string playlistId,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string videoId,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string setVideoId);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sonor_edit_playlist(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string playlistId,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string title,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string description);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sonor_delete_playlist([MarshalAs(UnmanagedType.LPUTF8Str)] string playlistId);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sonor_rate_song(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string videoId,
        [MarshalAs(UnmanagedType.I1)] bool like);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sonor_rate_playlist(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string playlistId,
        [MarshalAs(UnmanagedType.I1)] bool like);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sonor_set_playlist_thumbnail(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string playlistId,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string imagePath);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sonor_upload_song(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string filePath);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sonor_play([MarshalAs(UnmanagedType.LPUTF8Str)] string videoId, double durationHint);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void sonor_preload([MarshalAs(UnmanagedType.LPUTF8Str)] string videoId);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sonor_get_up_next([MarshalAs(UnmanagedType.LPUTF8Str)] string videoId);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sonor_get_lyrics(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string videoId,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string title,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string artist,
        double durationSecs);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sonor_playback_state();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void sonor_pause();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void sonor_resume();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void sonor_stop();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void sonor_seek(double seconds);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void sonor_set_volume(float volume);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sonor_get_account();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sonor_sign_in_cookies([MarshalAs(UnmanagedType.LPUTF8Str)] string cookieHeader);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void sonor_sign_out();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sonor_get_session_cookies();

    private static string ConsumeString(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return "{}";
        try { return Marshal.PtrToStringUTF8(ptr) ?? "{}"; }
        finally { sonor_free_string(ptr); }
    }

    private static (T? Data, string? Error) Unwrap<T>(IntPtr ptr)
    {
        try
        {
            var json = ConsumeString(ptr);
            var env = JsonSerializer.Deserialize<FfiEnvelope<T>>(json, JsonOptions);
            if (env is null) return (default, "Internal error reading response");
            return env.Ok ? (env.Data, null) : (default, env.Error ?? "Unknown error");
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"CoreBridge.Unwrap<{typeof(T).Name}> EXCEPTION: {ex.Message}");
            return (default, ex.Message);
        }
    }

    public static void Init() => sonor_init();
    public static void PreloadAudio(string videoId) { if (!string.IsNullOrWhiteSpace(videoId)) sonor_preload(videoId); }
    public static void Pause() => sonor_pause();
    public static void Resume() => sonor_resume();
    public static void Stop() => sonor_stop();
    public static void Seek(double seconds) => sonor_seek(seconds);
    public static void SetVolume(float volume) => sonor_set_volume(volume);
    public static void SignOut() => sonor_sign_out();

    public static AppSettingsDto GetSettings()
    {
        var (data, _) = Unwrap<AppSettingsDto>(sonor_get_settings());
        return data ?? new AppSettingsDto("en", "max", 392.0, true);
    }

    public static AppSettingsDto SaveSettings(AppSettingsDto settings)
    {
        var json = JsonSerializer.Serialize(settings, JsonOptions);
        var (data, _) = Unwrap<AppSettingsDto>(sonor_set_settings(json));
        return data ?? settings;
    }

    public static PlaybackSnapshotDto GetPlaybackState()
    {
        var (data, _) = Unwrap<PlaybackSnapshotDto>(sonor_playback_state());
        return data ?? new PlaybackSnapshotDto("stopped", 0, 0, false, 0, null);
    }

    public static AccountInfoDto GetAccount()
    {
        var (data, _) = Unwrap<AccountInfoDto>(sonor_get_account());
        return data ?? new AccountInfoDto(false, "", "", null, false);
    }

    public static string GetSessionCookies()
    {
        var (data, _) = Unwrap<string>(sonor_get_session_cookies());
        return data ?? string.Empty;
    }

    public static Task<(List<TrackDto>? Data, string? Error)> SearchAsync(string query, string filter) =>
        Task.Run(() => Unwrap<List<TrackDto>>(sonor_search(query, filter)));

    public static Task<(List<TrackDto>? Data, string? Error)> SearchSuggestionsAsync(string query) =>
        Task.Run(() => Unwrap<List<TrackDto>>(sonor_search_suggestions(query)));

    public static Task<(List<ShelfDto>? Data, string? Error)> GetHomeAsync() =>
        Task.Run(() => Unwrap<List<ShelfDto>>(sonor_get_home()));

    public static Task<(ExploreDataDto? Data, string? Error)> GetExploreAsync() =>
        Task.Run(() => Unwrap<ExploreDataDto>(sonor_get_explore()));

    public static Task<(List<ShelfDto>? Data, string? Error)> BrowseAsync(string browseId, string @params) =>
        Task.Run(() => Unwrap<List<ShelfDto>>(sonor_browse(browseId, @params)));

    public static Task<(LibraryDataDto? Data, string? Error)> GetLibraryAsync() =>
        Task.Run(() => Unwrap<LibraryDataDto>(sonor_get_library()));

    public static Task<(CollectionDetailDto? Data, string? Error)> GetCollectionAsync(string browseId) =>
        Task.Run(() => Unwrap<CollectionDetailDto>(sonor_get_collection(browseId)));

    public static Task<(ArtistDetailDto? Data, string? Error)> GetArtistAsync(string? browseId, string fallbackName) =>
        Task.Run(() => Unwrap<ArtistDetailDto>(sonor_get_artist(browseId ?? string.Empty, fallbackName ?? string.Empty)));

    public static Task<(string? Data, string? Error)> ResolveAlbumBrowseIdAsync(
        string videoId, string title, string artist, string? albumHint) =>
        Task.Run(() => Unwrap<string>(sonor_resolve_album(
            videoId ?? string.Empty,
            title ?? string.Empty,
            artist ?? string.Empty,
            albumHint ?? string.Empty)));

    public static Task<(string? Data, string? Error)> CreatePlaylistAsync(string title, string description, string privacy) =>
        Task.Run(() => Unwrap<string>(sonor_create_playlist(title, description, privacy)));

    public static Task<(bool Data, string? Error)> AddToPlaylistAsync(string playlistId, string videoId) =>
        Task.Run(() => Unwrap<bool>(sonor_add_to_playlist(playlistId, videoId)));

    public static Task<(bool Data, string? Error)> RemoveFromPlaylistAsync(string playlistId, string videoId, string setVideoId) =>
        Task.Run(() => Unwrap<bool>(sonor_remove_from_playlist(playlistId, videoId, setVideoId)));

    public static Task<(bool Data, string? Error)> EditPlaylistAsync(string playlistId, string title, string description) =>
        Task.Run(() => Unwrap<bool>(sonor_edit_playlist(playlistId, title, description)));

    public static Task<(bool Data, string? Error)> DeletePlaylistAsync(string playlistId) =>
        Task.Run(() => Unwrap<bool>(sonor_delete_playlist(playlistId)));

    public static Task<(bool Data, string? Error)> RateSongAsync(string videoId, bool like) =>
        Task.Run(() => Unwrap<bool>(sonor_rate_song(videoId, like)));

    public static Task<(bool Data, string? Error)> RatePlaylistAsync(string playlistId, bool like) =>
        Task.Run(() => Unwrap<bool>(sonor_rate_playlist(playlistId, like)));

    public static Task<(bool Data, string? Error)> SetPlaylistThumbnailAsync(string playlistId, string imagePath) =>
        Task.Run(() => Unwrap<bool>(sonor_set_playlist_thumbnail(playlistId, imagePath)));

    public static Task<(string? Data, string? Error)> UploadSongAsync(string filePath) =>
        Task.Run(() => Unwrap<string>(sonor_upload_song(filePath)));

    public static Task<(AudioStreamDto? Data, string? Error)> PlayAsync(string videoId, double durationHint) =>
        Task.Run(() => Unwrap<AudioStreamDto>(sonor_play(videoId, durationHint)));

    public static Task<List<TrackDto>> GetUpNextAsync(string videoId) =>
        Task.Run(() => Unwrap<List<TrackDto>>(sonor_get_up_next(videoId)).Data ?? new List<TrackDto>());

    public static Task<LyricsPayloadDto> GetLyricsAsync(string videoId, string title, string artist, double durationSecs) =>
        Task.Run(() => Unwrap<LyricsPayloadDto>(sonor_get_lyrics(videoId, title, artist, durationSecs)).Data
            ?? new LyricsPayloadDto("NotFound", null));

    public static Task<(AccountInfoDto? Data, string? Error)> SignInWithCookiesAsync(string cookieHeader) =>
        Task.Run(() => Unwrap<AccountInfoDto>(sonor_sign_in_cookies(cookieHeader)));
}
