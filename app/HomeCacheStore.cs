using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sonor;

public sealed record CachedHomePayloadDto(
    [property: JsonPropertyName("language")] string Language,
    [property: JsonPropertyName("signed_in")] bool SignedIn,
    [property: JsonPropertyName("saved_at_utc")] long SavedAtUtc,
    [property: JsonPropertyName("shelves")] List<ShelfDto> Shelves
);

/// Atomic, zero-overhead disk cache for Sonor's Home shelves (Stale-While-Revalidate).
/// Lets warm launches paint full Home shelves in <100ms instead of waiting on 10+ YouTube network roundtrips.
public static class HomeCacheStore
{
    public const int MaxCachedShelves = 12;
    public const int MaxItemsPerShelf = 20;
    private const long MaxCacheAgeSeconds = 60L * 60L * 24L * 7L; // 7 days max stale display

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
            "home_cache.json");

    public static List<ShelfDto>? Load(string language, bool signedIn, string? customPath = null) =>
        LoadWithTimestamp(language, signedIn, customPath)?.Shelves;

    public static (List<ShelfDto> Shelves, long SavedAtUtc)? LoadWithTimestamp(string language, bool signedIn, string? customPath = null)
    {
        try
        {
            var path = string.IsNullOrWhiteSpace(customPath) ? DefaultFilePath : customPath;
            if (!File.Exists(path)) return null;
            var json = File.ReadAllText(path);
            var payload = JsonSerializer.Deserialize<CachedHomePayloadDto>(json, JsonOptions);
            if (payload is null || payload.Shelves is null || payload.Shelves.Count == 0)
                return null;
            if (payload.SignedIn != signedIn)
                return null;
            if (!string.Equals(payload.Language, language, StringComparison.OrdinalIgnoreCase))
                return null;
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (payload.SavedAtUtc <= 0 || (now - payload.SavedAtUtc) > MaxCacheAgeSeconds)
                return null;

            var clean = SanitizeShelves(payload.Shelves);
            return clean.Count > 0 ? (clean, payload.SavedAtUtc) : null;
        }
        catch
        {
            return null;
        }
    }

    public static void Save(string language, bool signedIn, List<ShelfDto> shelves, string? customPath = null)
    {
        try
        {
            var clean = SanitizeShelves(shelves);
            if (clean.Count == 0) return;

            var path = string.IsNullOrWhiteSpace(customPath) ? DefaultFilePath : customPath;
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var payload = new CachedHomePayloadDto(
                language,
                signedIn,
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                clean);

            lock (_ioLock)
            {
                var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
                try
                {
                    File.WriteAllText(tmp, JsonSerializer.Serialize(payload, JsonOptions));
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

    public static void Clear(string? customPath = null)
    {
        try
        {
            var path = string.IsNullOrWhiteSpace(customPath) ? DefaultFilePath : customPath;
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }
    }

    private static List<ShelfDto> SanitizeShelves(List<ShelfDto> shelves)
    {
        var result = new List<ShelfDto>(Math.Min(shelves.Count, MaxCachedShelves));
        foreach (var s in shelves)
        {
            if (s is null || string.IsNullOrWhiteSpace(s.Title) || s.Items is null || s.Items.Count == 0)
                continue;
            var items = s.Items.Count > MaxItemsPerShelf
                ? s.Items.Take(MaxItemsPerShelf).ToList()
                : s.Items;
            result.Add(new ShelfDto(s.Title, items));
            if (result.Count >= MaxCachedShelves) break;
        }
        return result;
    }
}
