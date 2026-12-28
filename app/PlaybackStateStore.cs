using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sonor;

public sealed record SavedPlaybackStateDto(
    [property: JsonPropertyName("queue")] List<TrackDto> Queue,
    [property: JsonPropertyName("queue_index")] int QueueIndex,
    [property: JsonPropertyName("current_track")] TrackDto? CurrentTrack,
    [property: JsonPropertyName("position_secs")] double PositionSecs,
    [property: JsonPropertyName("duration_secs")] double DurationSecs,
    [property: JsonPropertyName("volume")] double Volume = 85.0,
    [property: JsonPropertyName("is_muted")] bool IsMuted = false,
    [property: JsonPropertyName("shuffle")] bool Shuffle = false,
    [property: JsonPropertyName("repeat_mode")] int RepeatMode = 0,
    [property: JsonPropertyName("recently_played")] Dictionary<string, long>? RecentlyPlayed = null,
    [property: JsonPropertyName("library_sort")] string? LibrarySort = null,
    [property: JsonPropertyName("recent_tracks")] List<TrackDto>? RecentTracks = null
);

/// Persists & restores Sonor's playback session (queue, active song, exact playback second, volume, shuffle/repeat)
/// cleanly across full application restarts using atomic file writes.
public static class PlaybackStateStore
{
    public const int MaxPersistedQueueItems = 200;
    public const int MaxPersistedRecentTracks = 40;

    private static readonly object _ioLock = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false
    };

    public static string DefaultFilePath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "sonor",
            "Sonor",
            "data",
            "playback_state.json");

    public static SavedPlaybackStateDto? Load(string? customPath = null)
    {
        try
        {
            var path = string.IsNullOrWhiteSpace(customPath) ? DefaultFilePath : customPath;
            if (!File.Exists(path)) return null;
            var json = File.ReadAllText(path);
            var state = JsonSerializer.Deserialize<SavedPlaybackStateDto>(json, JsonOptions);
            return Sanitize(state);
        }
        catch
        {
            return null;
        }
    }

    public static void Save(SavedPlaybackStateDto state, string? customPath = null)
    {
        try
        {
            var sanitized = Sanitize(state);
            if (sanitized is null) return;

            var path = string.IsNullOrWhiteSpace(customPath) ? DefaultFilePath : customPath;
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            lock (_ioLock)
            {
                var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
                try
                {
                    var json = JsonSerializer.Serialize(sanitized, JsonOptions);
                    File.WriteAllText(tmp, json);
                    File.Move(tmp, path, overwrite: true);
                }
                catch
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                }
            }
        }
        catch { }
    }

    // Snapshot only the queue window that will be persisted, even for very large libraries.
    internal static (List<TrackDto> Tracks, int Index) CaptureQueue(IList<TrackDto> queue, int index, TrackDto? current)
    {
        if (queue.Count <= MaxPersistedQueueItems)
            return (queue.ToList(), index);

        int anchor = index;
        if (current is not null && (index < 0 || index >= queue.Count || queue[index].VideoId != current.VideoId))
        {
            anchor = -1;
            for (int i = 0; i < queue.Count; i++)
            {
                if (queue[i].VideoId == current.VideoId) { anchor = i; break; }
            }
        }
        int start = Math.Clamp(Math.Max(0, anchor) - 50, 0, queue.Count - MaxPersistedQueueItems);
        var tracks = new List<TrackDto>(MaxPersistedQueueItems);
        for (int i = start; i < start + MaxPersistedQueueItems; i++)
            tracks.Add(queue[i]);
        return (tracks, anchor >= start && anchor < start + tracks.Count ? anchor - start : -1);
    }

    public static SavedPlaybackStateDto? Sanitize(SavedPlaybackStateDto? state)
    {
        if (state is null) return null;

        var validQueue = (state.Queue ?? new List<TrackDto>())
            .Where(t => t is not null && !string.IsNullOrWhiteSpace(t.VideoId))
            .ToList();

        int idx = state.QueueIndex;
        TrackDto? current = state.CurrentTrack is not null && !string.IsNullOrWhiteSpace(state.CurrentTrack.VideoId)
            ? state.CurrentTrack
            : null;

        var cleanQueue = validQueue;
        if (validQueue.Count > MaxPersistedQueueItems)
            (cleanQueue, idx) = CaptureQueue(validQueue, idx, current);

        if (current is not null)
        {
            if (idx < 0 || idx >= cleanQueue.Count || cleanQueue[idx].VideoId != current.VideoId)
            {
                idx = cleanQueue.FindIndex(t => t.VideoId == current.VideoId);
                if (idx < 0)
                {
                    cleanQueue.Insert(0, current);
                    if (cleanQueue.Count > MaxPersistedQueueItems)
                        cleanQueue.RemoveAt(cleanQueue.Count - 1);
                    idx = 0;
                }
            }
        }
        else if (idx >= 0 && idx < cleanQueue.Count)
        {
            current = cleanQueue[idx];
        }
        else
        {
            idx = -1;
        }

        double dur = double.IsFinite(state.DurationSecs) ? Math.Max(0, state.DurationSecs) : 0;
        if (dur <= 0 && current is not null && double.IsFinite(current.DurationSecs) && current.DurationSecs > 0)
            dur = current.DurationSecs;

        double pos = double.IsFinite(state.PositionSecs) ? Math.Max(0, state.PositionSecs) : 0;
        if (dur > 5 && pos >= dur - 3.0)
            pos = 0;
        else if (dur > 1 && pos > dur - 1)
            pos = Math.Max(0, dur - 1);

        double vol = Math.Clamp(double.IsFinite(state.Volume) ? state.Volume : 85.0, 0.0, 100.0);
        int rep = state.RepeatMode is >= 0 and <= 2 ? state.RepeatMode : 0;

        Dictionary<string, long>? recentMap = null;
        if (state.RecentlyPlayed is not null && state.RecentlyPlayed.Count > 0)
        {
            recentMap = state.RecentlyPlayed
                .Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && kv.Value > 0)
                .OrderByDescending(kv => kv.Value)
                .Take(500)
                .ToDictionary(kv => kv.Key, kv => kv.Value);
        }

        string sortMode = state.LibrarySort is "recently_played" or "az" or "za" or "recently_saved"
            ? state.LibrarySort
            : "recently_played";

        List<TrackDto>? cleanRecent = null;
        if (state.RecentTracks is not null && state.RecentTracks.Count > 0)
        {
            var seenRecent = new HashSet<string>(StringComparer.Ordinal);
            cleanRecent = new List<TrackDto>();
            foreach (var t in state.RecentTracks)
            {
                if (t is null || string.IsNullOrWhiteSpace(t.VideoId)) continue;
                if (!seenRecent.Add(t.VideoId)) continue;
                cleanRecent.Add(t);
                if (cleanRecent.Count >= MaxPersistedRecentTracks) break;
            }
            if (cleanRecent.Count == 0) cleanRecent = null;
        }

        return new SavedPlaybackStateDto(
            cleanQueue,
            idx,
            current,
            Math.Round(pos, 2),
            Math.Round(dur, 2),
            Math.Round(vol, 1),
            state.IsMuted,
            state.Shuffle,
            rep,
            recentMap,
            sortMode,
            cleanRecent);
    }
}
