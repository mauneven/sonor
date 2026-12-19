namespace Sonor;

/// Pure queue state & bounds helpers shared between MainWindow and automated unit tests.
public static class QueueHelper
{
    /// Filters out unplayable tracks (null/empty videoId) and remaps the requested startIndex
    /// to the exact matching playable track (or nearest valid index).
    public static (List<T> Playable, int StartIndex) BuildPlayableQueue<T>(
        IReadOnlyList<T> source,
        int requestedStartIndex,
        Func<T, string?> getVideoId)
    {
        var playable = new List<T>(source.Count);
        int mappedStart = -1;

        for (int i = 0; i < source.Count; i++)
        {
            var item = source[i];
            if (string.IsNullOrWhiteSpace(getVideoId(item))) continue;
            if (i >= requestedStartIndex && mappedStart < 0)
                mappedStart = playable.Count;
            playable.Add(item);
        }

        if (playable.Count == 0)
            return (playable, -1);

        if (mappedStart < 0)
            mappedStart = 0;

        return (playable, Math.Clamp(mappedStart, 0, playable.Count - 1));
    }

    public static int FindTrackIndex<T>(
        IReadOnlyList<T> queue,
        string? currentVideoId,
        Func<T, string?> getVideoId)
    {
        if (string.IsNullOrWhiteSpace(currentVideoId)) return -1;
        for (int i = 0; i < queue.Count; i++)
        {
            if (string.Equals(getVideoId(queue[i]), currentVideoId, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

    /// Returns the next valid queue index, or -1 if playback should pause at end of queue.
    public static int ComputeNextIndex(int count, int currentIndex, bool shuffle, int repeatMode, Func<int, int> nextRandom)
    {
        if (count <= 0) return -1;
        if (shuffle && count > 1)
        {
            // Uniformly sample from the (count - 1) non-current tracks (zero 2x bias on currentIndex + 1!)
            int r = Math.Clamp(nextRandom(count - 1), 0, count - 2);
            return (currentIndex >= 0 && r >= currentIndex) ? r + 1 : r;
        }
        if (currentIndex + 1 < count)
            return Math.Max(0, currentIndex + 1);
        if (repeatMode == 1)
            return 0;
        return -1;
    }

    /// Returns the previous valid queue index, or -1 if queue is empty.
    public static int ComputePrevIndex(int count, int currentIndex, int repeatMode)
    {
        if (count <= 0) return -1;
        if (currentIndex > 0 && currentIndex < count)
            return currentIndex - 1;
        return repeatMode == 1 ? count - 1 : 0;
    }

    /// Deterministically peeks the next queued track index for background RAM preloading.
    /// Returns -1 when shuffle is active, repeat-one is active, or at end of queue without repeat-all.
    public static int PeekNextTrackIndex(int count, int currentIndex, bool shuffle, int repeatMode)
    {
        if (count <= 1 || shuffle || repeatMode == 2 || currentIndex < 0 || currentIndex >= count)
            return -1;
        if (currentIndex + 1 < count)
            return currentIndex + 1;
        return repeatMode == 1 ? 0 : -1;
    }
}
