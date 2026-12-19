namespace Sonor;

/// Pure-C# bounded cache eviction and optimal card thumbnail sizing helpers
/// to prevent unbounded RAM growth across multi-hour browsing sessions.
public static class BoundedCacheHelper
{
    public static void SetWithTimestamp<TKey, TValue>(
        Dictionary<TKey, TValue> cache,
        TKey key,
        TValue value,
        int maxEntries,
        Func<TValue, DateTime> getTimestamp) where TKey : notnull
    {
        if (maxEntries <= 0)
        {
            cache.Clear();
            return;
        }

        if (!cache.ContainsKey(key) && cache.Count >= maxEntries)
        {
            TKey? oldestKey = default;
            DateTime oldestTime = DateTime.MaxValue;
            bool found = false;
            foreach (var kv in cache)
            {
                var ts = getTimestamp(kv.Value);
                if (!found || ts < oldestTime)
                {
                    oldestTime = ts;
                    oldestKey = kv.Key;
                    found = true;
                }
            }
            if (found && oldestKey is not null)
                cache.Remove(oldestKey);
        }

        cache[key] = value;
    }

    public static void SetCapped<TKey, TValue>(
        Dictionary<TKey, TValue> cache,
        TKey key,
        TValue value,
        int maxEntries) where TKey : notnull
    {
        if (maxEntries <= 0)
        {
            cache.Clear();
            return;
        }

        if (!cache.ContainsKey(key) && cache.Count >= maxEntries)
        {
            using var enumerator = cache.Keys.GetEnumerator();
            if (enumerator.MoveNext())
                cache.Remove(enumerator.Current);
        }

        cache[key] = value;
    }

    /// Selects a crisp ~256px thumbnail URL for 138-160 DIP shelf/library cards (~4.5x fewer pixels than 544px),
    /// reducing network transfer and WIC decode memory with zero visible quality loss.
    public static string GetCardThumbnailUrl(string? thumbnailUrl, string? highResThumbnailUrl)
    {
        var raw = !string.IsNullOrEmpty(thumbnailUrl) ? thumbnailUrl : highResThumbnailUrl;
        if (string.IsNullOrEmpty(raw)) return string.Empty;

        int eqW = raw.IndexOf("=w", StringComparison.Ordinal);
        if (eqW > 0 && raw.Contains("googleusercontent.com", StringComparison.OrdinalIgnoreCase))
        {
            return string.Concat(raw.AsSpan(0, eqW), "=w256-h256-l90-rj");
        }

        return !string.IsNullOrEmpty(highResThumbnailUrl) ? highResThumbnailUrl : raw;
    }
}
