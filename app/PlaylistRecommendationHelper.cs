using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace Sonor;

/// Pure recommendation seed-selection, deduplication, and ranking logic for user-owned playlists.
public static partial class PlaylistRecommendationHelper
{
    [GeneratedRegex(@"[\(\[][^\)\]]*(official|audio|video|lyric|lyrics|visualizer|hd|4k|hq|mv|explicit|clean|remaster|version)[^\)\]]*[\)\]]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NoiseBracketRegex();

    /// Normalizes a (title, artist) pair so alternate uploads of a track already in the playlist
    /// (e.g. "Song (Official Audio)" vs "Song") are reliably detected as duplicates.
    public static string NormalizeTrackSignature(string? title, string? artist)
    {
        static string Clean(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            var stripped = NoiseBracketRegex().Replace(raw, " ");
            var sb = new StringBuilder(stripped.Length);
            bool lastWasSpace = true;
            foreach (char ch in stripped)
            {
                if (char.IsLetterOrDigit(ch))
                {
                    sb.Append(char.ToLowerInvariant(ch));
                    lastWasSpace = false;
                }
                else if (!lastWasSpace)
                {
                    sb.Append(' ');
                    lastWasSpace = true;
                }
            }
            return sb.ToString().Trim();
        }

        var cleanTitle = Clean(title);
        if (string.IsNullOrEmpty(cleanTitle)) return string.Empty;
        var primaryArtist = ExtractPrimaryArtist(artist);
        var cleanArtist = Clean(primaryArtist);
        return string.IsNullOrEmpty(cleanArtist) ? cleanTitle : $"{cleanTitle}|{cleanArtist}";
    }

    public static string ExtractPrimaryArtist(string? artist)
    {
        if (string.IsNullOrWhiteSpace(artist)) return string.Empty;
        var span = artist.Trim();
        string[] separators = [",", "&", " feat.", " ft.", " featuring ", " x ", " • ", " · "];
        int cut = span.Length;
        foreach (var sep in separators)
        {
            int idx = span.IndexOf(sep, StringComparison.OrdinalIgnoreCase);
            if (idx > 0 && idx < cut) cut = idx;
        }
        return span[..cut].Trim();
    }

    /// Selects up to `maxSeeds` seed video IDs from the playlist, prioritizing distinct primary artists
    /// and spreading across the playlist. `rotationOffset` lets the user refresh to get new seeds.
    public static List<string> SelectRecommendationSeeds(
        IReadOnlyList<TrackDto> playlistTracks,
        int maxSeeds = 3,
        int rotationOffset = 0)
    {
        var result = new List<string>();
        if (playlistTracks.Count == 0 || maxSeeds <= 0) return result;

        var valid = new List<TrackDto>(playlistTracks.Count);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in playlistTracks)
        {
            if (!string.IsNullOrWhiteSpace(t.VideoId) && seenIds.Add(t.VideoId))
                valid.Add(t);
        }
        if (valid.Count == 0) return result;

        int n = valid.Count;
        int start = ((rotationOffset % n) + n) % n;
        int stride = n > maxSeeds ? Math.Max(1, n / maxSeeds) : 1;
        static int Gcd(int a, int b)
        {
            while (b != 0) { int t = a % b; a = b; b = t; }
            return a;
        }
        // Guarantee stride is coprime to n so (start + step * stride) % n visits ALL n tracks!
        while (stride > 1 && Gcd(stride, n) != 1)
            stride++;
        if (stride >= n) stride = 1;

        var chosenIds = new HashSet<string>(StringComparer.Ordinal);
        var chosenArtists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Pass 1: spread across playlist preferring distinct primary artists
        for (int step = 0; step < n && result.Count < maxSeeds; step++)
        {
            int idx = (start + step * stride) % n;
            var track = valid[idx];
            var primaryArtist = ExtractPrimaryArtist(track.Artist);
            if (chosenIds.Contains(track.VideoId)) continue;
            if (!string.IsNullOrEmpty(primaryArtist) && !chosenArtists.Add(primaryArtist)) continue;

            chosenIds.Add(track.VideoId);
            result.Add(track.VideoId);
        }

        // Pass 2: fill any remaining seed slots if playlist has fewer distinct artists than maxSeeds
        for (int step = 0; step < n && result.Count < maxSeeds; step++)
        {
            int idx = (start + step) % n;
            var track = valid[idx];
            if (chosenIds.Add(track.VideoId))
                result.Add(track.VideoId);
        }

        return result;
    }

    /// Combines candidate recommendation lists from multiple playlist seeds, strictly excluding any song
    /// already present in `existingPlaylistTracks` (by both videoId and normalized title+artist) or
    /// `excludedVideoIds`. Multi-seed matches are ranked first, then interleaved by rank with a soft
    /// per-artist diversity cap.
    public static List<TrackDto> RankAndFilterRecommendations(
        IReadOnlyList<TrackDto> existingPlaylistTracks,
        IReadOnlyList<IReadOnlyList<TrackDto>> candidateLists,
        IReadOnlySet<string>? excludedVideoIds = null,
        int maxResults = 8)
    {
        var output = new List<TrackDto>();
        if (maxResults <= 0 || candidateLists.Count == 0) return output;

        var blockedIds = new HashSet<string>(StringComparer.Ordinal);
        var blockedSigs = new HashSet<string>(StringComparer.Ordinal);

        if (excludedVideoIds is not null)
        {
            foreach (var id in excludedVideoIds)
            {
                if (!string.IsNullOrWhiteSpace(id)) blockedIds.Add(id);
            }
        }

        foreach (var t in existingPlaylistTracks)
        {
            if (!string.IsNullOrWhiteSpace(t.VideoId)) blockedIds.Add(t.VideoId);
            var sig = NormalizeTrackSignature(t.Title, t.Artist);
            if (!string.IsNullOrEmpty(sig)) blockedSigs.Add(sig);
        }

        var byId = new Dictionary<string, CandidateEntry>(StringComparer.Ordinal);
        var sigToId = new Dictionary<string, string>(StringComparer.Ordinal);

        for (int listIdx = 0; listIdx < candidateLists.Count; listIdx++)
        {
            var list = candidateLists[listIdx];
            if (list is null) continue;
            var seenInThisSeed = new HashSet<string>(StringComparer.Ordinal);

            for (int pos = 0; pos < list.Count; pos++)
            {
                var track = list[pos];
                if (track is null || string.IsNullOrWhiteSpace(track.VideoId)) continue;
                if (!string.IsNullOrWhiteSpace(track.BrowseId)) continue; // Playable songs only
                if (blockedIds.Contains(track.VideoId)) continue;

                var sig = NormalizeTrackSignature(track.Title, track.Artist);
                if (!string.IsNullOrEmpty(sig) && blockedSigs.Contains(sig)) continue;

                string canonicalId = track.VideoId;
                if (!string.IsNullOrEmpty(sig) && sigToId.TryGetValue(sig, out var existingId))
                {
                    canonicalId = existingId;
                }
                else if (!string.IsNullOrEmpty(sig))
                {
                    sigToId[sig] = canonicalId;
                }

                if (!seenInThisSeed.Add(canonicalId)) continue;

                if (byId.TryGetValue(canonicalId, out var entry))
                {
                    entry.SeedMatches++;
                    entry.BestRank = Math.Min(entry.BestRank, pos);
                    entry.RankSum += pos;
                }
                else
                {
                    byId[canonicalId] = new CandidateEntry
                    {
                        Track = track,
                        SeedMatches = 1,
                        BestRank = pos,
                        RankSum = pos,
                        FirstListIndex = listIdx
                    };
                }
            }
        }

        var ranked = new List<CandidateEntry>(byId.Values);
        ranked.Sort((a, b) =>
        {
            int cmp = b.SeedMatches.CompareTo(a.SeedMatches);
            if (cmp != 0) return cmp;
            cmp = a.BestRank.CompareTo(b.BestRank);
            if (cmp != 0) return cmp;
            cmp = a.RankSum.CompareTo(b.RankSum);
            if (cmp != 0) return cmp;
            return a.FirstListIndex.CompareTo(b.FirstListIndex);
        });

        // Pass 1: apply soft diversity cap (max 2 songs per primary artist)
        var artistCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var deferred = new List<TrackDto>();
        foreach (var entry in ranked)
        {
            if (output.Count >= maxResults) break;
            var primaryArtist = ExtractPrimaryArtist(entry.Track.Artist);
            if (!string.IsNullOrEmpty(primaryArtist)
                && artistCounts.TryGetValue(primaryArtist, out int count)
                && count >= 2)
            {
                deferred.Add(entry.Track);
                continue;
            }

            if (!string.IsNullOrEmpty(primaryArtist))
                artistCounts[primaryArtist] = artistCounts.GetValueOrDefault(primaryArtist) + 1;
            output.Add(entry.Track);
        }

        // Pass 2: if still under maxResults, top up from deferred candidates
        foreach (var extra in deferred)
        {
            if (output.Count >= maxResults) break;
            output.Add(extra);
        }

        return output;
    }

    private sealed class CandidateEntry
    {
        public required TrackDto Track { get; init; }
        public int SeedMatches { get; set; }
        public int BestRank { get; set; }
        public int RankSum { get; set; }
        public int FirstListIndex { get; init; }
    }
}
