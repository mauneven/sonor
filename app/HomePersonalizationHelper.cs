using System;
using System.Collections.Generic;
using System.Linq;

namespace Sonor;

/// Pure, unit-testable Home feed personalization engine that builds taste-driven shelves
/// from the user's real listening history, liked songs, owned playlists, and saved albums,
/// and filters out unrelated generic filler shelves from YouTube Music's raw Home response.
public static class HomePersonalizationHelper
{
    public sealed record HomeSeedPlan(
        List<TrackDto> PrimarySeeds,
        List<TrackDto> PlaylistSeeds,
        List<TrackDto> AllUniqueSeeds,
        string? TopArtistName,
        TrackDto? TopArtistSeed);

    private static readonly string[] ExplicitPersonalShelfTokens =
    [
        "mixed for you", "mixes para ti", "mixes pour vous", "mixes für dich", "mix per te",
        "forgotten favorites", "recuerdos", "tus favoritos", "your favorites", "favoris oubliés",
        "similar to", "similares a", "similaire à", "ähnlich wie", "simile a",
        "fans might also like", "a los fans también",
        "recommended music videos", "videos musicales recomendados",
        "archive", "supermix", "my mix", "mi mix"
    ];

    private static readonly string[] DuplicateListenAgainTokens =
    [
        "listen again", "escuchar de nuevo", "volver a escuchar", "réécouter",
        "nochmal anhören", "ascolta di nuovo", "ouvir novamente", "もう一度聴く", "다시 듣기"
    ];

    private static readonly string[] DuplicateLibraryTokens =
    [
        "from your library", "de tu biblioteca", "desde tu biblioteca", "de votre bibliothèque",
        "aus deiner mediathek", "dalla tua raccolta", "da sua biblioteca"
    ];

    private static readonly string[] GenericFillerShelfTokens =
    [
        "pump it up", "happy melodies", "good morning", "trending community",
        "all-time essentials", "featured playlists", "latin urban", "song mixes",
        "mezclas de canciones", "listas de la comunidad", "listas destacadas",
        "imprescindibles", "top 100", "charts", "éxitos", "energize", "workout",
        "feel good", "party", "commute", "focus", "sleep", "romance", "chill",
        "para entrenar", "buenos días", "para animarte", "música para"
    ];

    /// Selects a balanced, artist-diverse set of seed tracks across the user's recent plays,
    /// liked songs, and owned playlists so Home recommendations reflect their full real taste.
    public static HomeSeedPlan BuildSeedPlan(
        IReadOnlyList<TrackDto> recentTracks,
        IReadOnlyList<TrackDto> likedTracks,
        IReadOnlyList<IReadOnlyList<TrackDto>> playlistTrackLists,
        int maxPrimarySeeds = 4,
        int maxPlaylistSeeds = 3,
        int rotationOffset = 0)
    {
        var sources = new List<List<TrackDto>>();
        if (recentTracks.Count > 0)
            sources.Add(DedupeTracks(recentTracks));
        if (likedTracks.Count > 0)
            sources.Add(DedupeTracks(likedTracks));

        var playlistCombined = new List<TrackDto>();
        foreach (var pl in playlistTrackLists)
        {
            var deduped = DedupeTracks(pl);
            if (deduped.Count > 0)
            {
                sources.Add(deduped);
                playlistCombined.AddRange(deduped);
            }
        }

        // Round-robin across all sources so neither recent plays, likes, nor any single playlist dominates.
        var interleaved = new List<TrackDto>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var seenSigs = new HashSet<string>(StringComparer.Ordinal);
        int maxLen = sources.Count > 0 ? sources.Max(s => s.Count) : 0;
        for (int i = 0; i < maxLen; i++)
        {
            for (int s = 0; s < sources.Count; s++)
            {
                var list = sources[s];
                if (list.Count == 0) continue;
                int idx = (i + Math.Max(0, rotationOffset)) % list.Count;
                if (i >= list.Count) continue;
                var t = list[idx];
                if (string.IsNullOrWhiteSpace(t.VideoId)) continue;
                var sig = PlaylistRecommendationHelper.NormalizeTrackSignature(t.Title, t.Artist);
                if (!seenIds.Add(t.VideoId)) continue;
                if (!string.IsNullOrEmpty(sig) && !seenSigs.Add(sig)) continue;
                interleaved.Add(t);
            }
        }

        var primarySeeds = PickDiverseSeeds(interleaved, maxPrimarySeeds, excludedIds: null);

        var primaryIdSet = new HashSet<string>(primarySeeds.Select(t => t.VideoId), StringComparer.Ordinal);
        // Round-robin interleave across playlists (rotated by rotationOffset) so no single large playlist crowds out others!
        var playlistSources = playlistTrackLists
            .Select(DedupeTracks)
            .Where(l => l.Count > 0)
            .ToList();
        var playlistPool = new List<TrackDto>();
        if (playlistSources.Count > 0)
        {
            var seenPlIds = new HashSet<string>(StringComparer.Ordinal);
            int maxPlLen = playlistSources.Max(l => l.Count);
            int rot = Math.Max(0, rotationOffset);
            for (int i = 0; i < maxPlLen; i++)
            {
                for (int p = 0; p < playlistSources.Count; p++)
                {
                    var list = playlistSources[(p + rot) % playlistSources.Count];
                    if (i >= list.Count) continue;
                    int idx = (i + rot) % list.Count;
                    var t = list[idx];
                    if (seenPlIds.Add(t.VideoId))
                        playlistPool.Add(t);
                }
            }
        }
        List<TrackDto> playlistSeeds;
        if (playlistPool.Count > 0)
        {
            playlistSeeds = PickDiverseSeeds(playlistPool, maxPlaylistSeeds, excludedIds: primaryIdSet);
            if (playlistSeeds.Count == 0)
                playlistSeeds = PickDiverseSeeds(playlistPool, maxPlaylistSeeds, excludedIds: null);
        }
        else
        {
            playlistSeeds = PickDiverseSeeds(interleaved, maxPlaylistSeeds, excludedIds: primaryIdSet);
        }

        // Determine the user's top primary artist across all taste signals (recent plays weighted x2)
        var artistWeights = new Dictionary<string, (int Weight, string DisplayName, TrackDto SampleTrack)>(StringComparer.OrdinalIgnoreCase);
        void CountTracks(IEnumerable<TrackDto> tracks, int weight)
        {
            foreach (var t in tracks)
            {
                if (string.IsNullOrWhiteSpace(t.VideoId)) continue;
                var primary = PlaylistRecommendationHelper.ExtractPrimaryArtist(t.Artist);
                if (string.IsNullOrWhiteSpace(primary) || primary.Length < 2) continue;
                if (artistWeights.TryGetValue(primary, out var cur))
                    artistWeights[primary] = (cur.Weight + weight, cur.DisplayName, cur.SampleTrack);
                else
                    artistWeights[primary] = (weight, primary, t);
            }
        }

        CountTracks(recentTracks.Take(15), 2);
        CountTracks(likedTracks.Take(30), 2);
        CountTracks(playlistPool.Take(40), 1);

        string? topArtistName = null;
        TrackDto? topArtistSeed = null;
        var rankedArtists = artistWeights.Values
            .OrderByDescending(v => v.Weight)
            .ToList();
        if (rankedArtists.Count > 0 && rankedArtists[0].Weight >= 2)
        {
            int pickIdx = rotationOffset > 0 && rankedArtists.Count > 1
                ? rotationOffset % Math.Min(3, rankedArtists.Count)
                : 0;
            topArtistName = rankedArtists[pickIdx].DisplayName;
            topArtistSeed = rankedArtists[pickIdx].SampleTrack;
        }

        var allUnique = new List<TrackDto>();
        var uniqueIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in primarySeeds.Concat(playlistSeeds))
        {
            if (uniqueIds.Add(t.VideoId))
                allUnique.Add(t);
        }
        if (topArtistSeed is not null && uniqueIds.Add(topArtistSeed.VideoId))
            allUnique.Add(topArtistSeed);

        return new HomeSeedPlan(primarySeeds, playlistSeeds, allUnique, topArtistName, topArtistSeed);
    }

    /// Builds a normalized set of artist names representing the user's real listening taste.
    public static HashSet<string> BuildTasteArtistSet(
        IEnumerable<TrackDto> tracks,
        IEnumerable<MediaItemDto>? libraryItems = null)
    {
        var artists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddArtistRaw(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            var primary = PlaylistRecommendationHelper.ExtractPrimaryArtist(raw);
            if (primary.Length >= 2)
                artists.Add(primary);
            foreach (var part in raw.Split([',', '&', '•', '·'], StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = part.Trim();
                if (trimmed.Length >= 3 && !IsMetadataNoiseToken(trimmed))
                    artists.Add(trimmed);
            }
        }

        foreach (var t in tracks)
        {
            AddArtistRaw(t.Artist);
            if (t.Artists is not null)
            {
                foreach (var a in t.Artists)
                {
                    if (!string.IsNullOrWhiteSpace(a.Name) && a.Name.Length >= 2)
                        artists.Add(a.Name.Trim());
                }
            }
        }

        if (libraryItems is not null)
        {
            foreach (var item in libraryItems)
            {
                if (string.Equals(item.Kind, "album", StringComparison.OrdinalIgnoreCase))
                {
                    AddArtistRaw(item.Artist);
                    AddArtistRaw(item.Subtitle);
                }
            }
        }

        return artists;
    }

    public static MediaItemDto TrackToMediaItem(TrackDto track)
    {
        var subtitle = !string.IsNullOrWhiteSpace(track.Artist)
            ? track.Artist
            : track.Album ?? string.Empty;
        return new MediaItemDto(
            Kind: "track",
            VideoId: track.VideoId,
            BrowseId: string.Empty,
            Title: track.Title,
            Subtitle: subtitle,
            Artist: track.Artist,
            DurationSecs: track.DurationSecs,
            DurationText: track.DurationText,
            ThumbnailUrl: track.ThumbnailUrl,
            HighResThumbnailUrl: string.IsNullOrWhiteSpace(track.HighResThumbnailUrl)
                ? track.ThumbnailUrl
                : track.HighResThumbnailUrl,
            ArtistBrowseId: track.ArtistBrowseId,
            AlbumBrowseId: track.AlbumBrowseId,
            Artists: track.Artists,
            IsExplicit: track.IsExplicit);
    }

    /// Builds a "Listen again" shelf from recent plays first, topped up with liked & playlist favorites.
    public static ShelfDto? BuildListenAgainShelf(
        string title,
        IReadOnlyList<TrackDto> recentTracks,
        IReadOnlyList<TrackDto> likedTracks,
        IReadOnlyList<TrackDto> playlistTracks,
        int maxItems = 16)
    {
        var items = new List<MediaItemDto>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var seenSigs = new HashSet<string>(StringComparer.Ordinal);

        void Ingest(IEnumerable<TrackDto> source)
        {
            foreach (var t in source)
            {
                if (items.Count >= maxItems) return;
                if (t is null || string.IsNullOrWhiteSpace(t.VideoId)) continue;
                var sig = PlaylistRecommendationHelper.NormalizeTrackSignature(t.Title, t.Artist);
                if (!seenIds.Add(t.VideoId)) continue;
                if (!string.IsNullOrEmpty(sig) && !seenSigs.Add(sig)) continue;
                items.Add(TrackToMediaItem(t));
            }
        }

        Ingest(recentTracks);
        Ingest(likedTracks);
        Ingest(playlistTracks);

        return items.Count >= 3 ? new ShelfDto(title, items) : null;
    }

    /// Builds a "From your library" carousel of the user's playlists & saved albums.
    public static ShelfDto? BuildLibraryShelf(
        string title,
        IReadOnlyList<MediaItemDto> playlists,
        IReadOnlyList<MediaItemDto> albums,
        bool hasLikedTracks,
        int maxItems = 16)
    {
        var items = new List<MediaItemDto>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var p in playlists)
        {
            if (items.Count >= maxItems) break;
            if (string.IsNullOrWhiteSpace(p.BrowseId)) continue;
            bool isLikedPlaylist = string.Equals(p.BrowseId, "VLLM", StringComparison.OrdinalIgnoreCase)
                || string.Equals(p.BrowseId, "LM", StringComparison.OrdinalIgnoreCase);
            if (isLikedPlaylist && !hasLikedTracks) continue;
            if (seenIds.Add(p.BrowseId))
                items.Add(p);
        }

        foreach (var a in albums)
        {
            if (items.Count >= maxItems) break;
            if (string.IsNullOrWhiteSpace(a.BrowseId)) continue;
            if (seenIds.Add(a.BrowseId))
                items.Add(a);
        }

        return items.Count > 0 ? new ShelfDto(title, items) : null;
    }

    /// Checks whether a raw YouTube Music Home shelf genuinely overlaps with the user's known taste.
    public static bool ShelfHasTasteOverlap(
        ShelfDto shelf,
        IReadOnlySet<string> tasteArtists,
        IReadOnlySet<string> knownVideoIds)
    {
        if (shelf.Items.Count == 0 || (tasteArtists.Count == 0 && knownVideoIds.Count == 0))
            return false;

        int matches = 0;
        foreach (var item in shelf.Items)
        {
            if (!string.IsNullOrWhiteSpace(item.VideoId) && knownVideoIds.Contains(item.VideoId))
            {
                matches++;
                continue;
            }

            if (ItemMatchesTasteArtist(item, tasteArtists))
                matches++;
        }

        int threshold = shelf.Items.Count <= 4 ? 1 : 2;
        return matches >= threshold;
    }

    public static bool IsExplicitPersonalShelfTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;
        var lower = title.Trim().ToLowerInvariant();
        foreach (var token in ExplicitPersonalShelfTokens)
        {
            if (lower.Contains(token, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public static bool IsGenericFillerShelfTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;
        var lower = title.Trim().ToLowerInvariant();
        foreach (var token in GenericFillerShelfTokens)
        {
            if (lower.Contains(token, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// Merges Sonor's taste-built shelves with raw YouTube Music Home shelves:
    /// - Places personalized shelves at the top.
    /// - Keeps YouTube shelves that genuinely match the user's artists/taste or are explicit personal mixes.
    /// - Drops unrelated generic filler shelves (random regional charts, unrelated mood playlists, etc.)
    ///   whenever personalized shelves already fill Home.
    public static List<ShelfDto> MergeHomeShelves(
        IReadOnlyList<ShelfDto> personalizedShelves,
        IReadOnlyList<ShelfDto> rawYoutubeShelves,
        IReadOnlySet<string> tasteArtists,
        IReadOnlySet<string> knownVideoIds,
        bool hasLocalListenAgain,
        bool hasLocalLibraryShelf)
    {
        var result = new List<ShelfDto>();
        var seenTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var shelf in personalizedShelves)
        {
            if (shelf.Items.Count == 0) continue;
            if (seenTitles.Add(shelf.Title.Trim()))
                result.Add(shelf);
        }

        // Brand-new / logged-out user with zero taste signals yet: show raw YouTube Home unchanged.
        if (result.Count == 0)
        {
            foreach (var s in rawYoutubeShelves)
            {
                if (s.Items.Count > 0 && seenTitles.Add(s.Title.Trim()))
                    result.Add(s);
            }
            return result;
        }

        var relevantYoutube = new List<ShelfDto>();
        var fallbackYoutube = new List<ShelfDto>();

        foreach (var shelf in rawYoutubeShelves)
        {
            if (shelf.Items.Count == 0) continue;
            var trimmedTitle = shelf.Title.Trim();
            if (seenTitles.Contains(trimmedTitle)) continue;

            var lower = trimmedTitle.ToLowerInvariant();
            if (hasLocalListenAgain && DuplicateListenAgainTokens.Any(t => lower.Contains(t, StringComparison.Ordinal)))
                continue;
            if (hasLocalLibraryShelf && DuplicateLibraryTokens.Any(t => lower.Contains(t, StringComparison.Ordinal)))
                continue;

            bool hasOverlap = ShelfHasTasteOverlap(shelf, tasteArtists, knownVideoIds);
            bool isExplicitPersonal = IsExplicitPersonalShelfTitle(trimmedTitle);
            bool isGenericFiller = IsGenericFillerShelfTitle(trimmedTitle);

            if ((hasOverlap && !isGenericFiller) || (isExplicitPersonal && !isGenericFiller))
            {
                relevantYoutube.Add(shelf);
            }
            else if (!isGenericFiller)
            {
                fallbackYoutube.Add(shelf);
            }
        }

        foreach (var s in relevantYoutube)
        {
            if (seenTitles.Add(s.Title.Trim()))
                result.Add(s);
        }

        // Only add non-filler fallback discovery shelves if Home would otherwise have < 3 shelves.
        if (result.Count < 3)
        {
            foreach (var s in fallbackYoutube)
            {
                if (result.Count >= 4) break;
                if (seenTitles.Add(s.Title.Trim()))
                    result.Add(s);
            }
        }

        return result;
    }

    private static bool ItemMatchesTasteArtist(MediaItemDto item, IReadOnlySet<string> tasteArtists)
    {
        if (tasteArtists.Count == 0) return false;

        if (!string.IsNullOrWhiteSpace(item.Artist))
        {
            var primary = PlaylistRecommendationHelper.ExtractPrimaryArtist(item.Artist);
            if (!string.IsNullOrEmpty(primary) && tasteArtists.Contains(primary))
                return true;
        }

        if (item.Artists is not null)
        {
            foreach (var a in item.Artists)
            {
                if (!string.IsNullOrWhiteSpace(a.Name) && tasteArtists.Contains(a.Name.Trim()))
                    return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(item.Subtitle))
        {
            foreach (var segment in item.Subtitle.Split([',', '&', '•', '·'], StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = segment.Trim();
                if (candidate.Length >= 2 && tasteArtists.Contains(candidate))
                    return true;
            }
        }

        return false;
    }

    private static List<TrackDto> DedupeTracks(IReadOnlyList<TrackDto> source)
    {
        var list = new List<TrackDto>(source.Count);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in source)
        {
            if (t is not null && !string.IsNullOrWhiteSpace(t.VideoId) && seenIds.Add(t.VideoId))
                list.Add(t);
        }
        return list;
    }

    private static List<TrackDto> PickDiverseSeeds(
        IReadOnlyList<TrackDto> pool,
        int maxSeeds,
        IReadOnlySet<string>? excludedIds)
    {
        var picked = new List<TrackDto>();
        if (pool.Count == 0 || maxSeeds <= 0) return picked;

        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        if (excludedIds is not null)
        {
            foreach (var id in excludedIds) usedIds.Add(id);
        }
        var usedArtists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Pass 1: prefer distinct primary artists
        foreach (var t in pool)
        {
            if (picked.Count >= maxSeeds) break;
            if (usedIds.Contains(t.VideoId)) continue;
            var primary = PlaylistRecommendationHelper.ExtractPrimaryArtist(t.Artist);
            if (!string.IsNullOrEmpty(primary) && !usedArtists.Add(primary)) continue;
            usedIds.Add(t.VideoId);
            picked.Add(t);
        }

        // Pass 2: top up if pool has fewer distinct artists than maxSeeds
        foreach (var t in pool)
        {
            if (picked.Count >= maxSeeds) break;
            if (usedIds.Add(t.VideoId))
                picked.Add(t);
        }

        return picked;
    }

    private static bool IsMetadataNoiseToken(string token)
    {
        var lower = token.ToLowerInvariant();
        return lower is "album" or "álbum" or "single" or "sencillo" or "ep"
            or "playlist" or "song" or "canción" or "video" or "chart"
            or "youtube music" or "youtube charts";
    }
}
