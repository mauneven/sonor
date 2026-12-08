using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sonor;

/// Pure C# representation of Sonor Supporter personalization preferences.
/// Stored locally in %LOCALAPPDATA%\Sonor\personalization.json (independent of Rust core FFI).
public sealed record PersonalizationState(
    [property: JsonPropertyName("theme_mode")] string ThemeMode = "default",
    [property: JsonPropertyName("backdrop_material")] string BackdropMaterial = "mica",
    [property: JsonPropertyName("dynamic_album_ambient")] bool DynamicAlbumAmbient = false,
    [property: JsonPropertyName("accent_preset")] string AccentPreset = "system",
    [property: JsonPropertyName("lyrics_alignment")] string LyricsAlignment = "left",
    [property: JsonPropertyName("lyrics_size")] string LyricsSize = "normal",
    [property: JsonPropertyName("lyrics_depth_focus")] bool LyricsDepthFocus = false,
    [property: JsonPropertyName("ambient_cover_glow")] bool AmbientCoverGlow = false,
    [property: JsonPropertyName("cover_style")] string CoverStyle = "rounded",
    [property: JsonPropertyName("custom_accent_hex")] string CustomAccentHex = "#FF5A5F"
)
{
    public static PersonalizationState Default { get; } = new();

    public PersonalizationState Normalize() => new(
        ThemeMode: ThemeMode is "oled" ? "oled" : "default",
        BackdropMaterial: BackdropMaterial is "mica_alt" or "acrylic" or "solid" ? BackdropMaterial : "mica",
        DynamicAlbumAmbient: DynamicAlbumAmbient,
        AccentPreset: string.Equals(AccentPreset, "custom", StringComparison.OrdinalIgnoreCase)
            ? "custom"
            : (AccentPalettes.IsValidPreset(AccentPreset) ? AccentPreset.ToLowerInvariant() : "system"),
        LyricsAlignment: LyricsAlignment is "center" ? "center" : "left",
        LyricsSize: LyricsSize is "compact" or "large" ? LyricsSize : "normal",
        LyricsDepthFocus: LyricsDepthFocus,
        AmbientCoverGlow: AmbientCoverGlow,
        CoverStyle: CoverStyle is "vinyl" ? "vinyl" : "rounded",
        CustomAccentHex: AccentPalettes.NormalizeHex(CustomAccentHex)
    );
}

public sealed record AccentPresetInfo(
    string Id,
    string LocalizationKey,
    byte R,
    byte G,
    byte B
);

public static class AccentPalettes
{
    public static IReadOnlyList<AccentPresetInfo> All { get; } = new[]
    {
        new AccentPresetInfo("system", "pers_accent_system", 0, 120, 212),
        new AccentPresetInfo("coral", "pers_accent_coral", 255, 90, 95),
        new AccentPresetInfo("vinotinto", "pers_accent_vinotinto", 200, 62, 107),
        new AccentPresetInfo("violet", "pers_accent_violet", 167, 139, 250),
        new AccentPresetInfo("emerald", "pers_accent_emerald", 52, 211, 153),
        new AccentPresetInfo("amber", "pers_accent_amber", 245, 158, 11),
        new AccentPresetInfo("monochrome", "pers_accent_monochrome", 228, 228, 231),
    };

    public static bool IsValidPreset(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        for (int i = 0; i < All.Count; i++)
        {
            if (string.Equals(All[i].Id, id, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static AccentPresetInfo? GetPreset(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        for (int i = 0; i < All.Count; i++)
        {
            if (string.Equals(All[i].Id, id, StringComparison.OrdinalIgnoreCase))
                return All[i];
        }
        return null;
    }

    public static bool TryParseHex(string? hex, out byte r, out byte g, out byte b)
    {
        r = 255; g = 90; b = 95;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        var s = hex.Trim();
        if (s.StartsWith('#')) s = s[1..];
        if (s.Length == 8) s = s[2..]; // strip alpha if #AARRGGBB
        if (s.Length != 6) return false;
        if (!byte.TryParse(s[0..2], System.Globalization.NumberStyles.HexNumber, null, out r)) return false;
        if (!byte.TryParse(s[2..4], System.Globalization.NumberStyles.HexNumber, null, out g)) return false;
        if (!byte.TryParse(s[4..6], System.Globalization.NumberStyles.HexNumber, null, out b)) return false;
        return true;
    }

    public static string NormalizeHex(string? hex) =>
        TryParseHex(hex, out var r, out var g, out var b)
            ? $"#{r:X2}{g:X2}{b:X2}"
            : "#FF5A5F";

    public static (byte R, byte G, byte B)? ResolveAccentRgb(PersonalizationState state)
    {
        if (string.Equals(state.AccentPreset, "custom", StringComparison.OrdinalIgnoreCase))
        {
            TryParseHex(state.CustomAccentHex, out var r, out var g, out var b);
            return (r, g, b);
        }
        var preset = GetPreset(state.AccentPreset);
        if (preset is null || preset.Id == "system") return null;
        return (preset.R, preset.G, preset.B);
    }
}

public static class PersonalizationStore
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Sonor",
        "personalization.json");

    public static PersonalizationState Load(string? path = null)
    {
        try
        {
            var file = path ?? DefaultPath;
            if (!File.Exists(file)) return PersonalizationState.Default;
            var json = File.ReadAllText(file);
            var parsed = JsonSerializer.Deserialize<PersonalizationState>(json);
            return parsed?.Normalize() ?? PersonalizationState.Default;
        }
        catch
        {
            return PersonalizationState.Default;
        }
    }

    public static void Save(PersonalizationState state, string? path = null)
    {
        try
        {
            var file = path ?? DefaultPath;
            var dir = Path.GetDirectoryName(file);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(state.Normalize(), JsonOpts);
            File.WriteAllText(file, json);
        }
        catch { }
    }

    /// Returns the effective personalization state given the user's Supporter entitlement.
    /// Non-supporters always receive clean defaults while preserving their saved state if re-verified.
    public static PersonalizationState Effective(PersonalizationState raw, bool isSupporter) =>
        isSupporter ? raw.Normalize() : PersonalizationState.Default;
}

/// Fast, allocation-free dominant accent color extractor from decoded BGRA8 pixel buffers
/// for Dynamic Album Ambient glow and Album Cover halo effects.
public static class AlbumColorExtractor
{
    public static (byte R, byte G, byte B) ExtractDominantColor(byte[] bgraPixels, int width, int height)
    {
        if (bgraPixels is null || bgraPixels.Length < 4 || width <= 0 || height <= 0)
            return (220, 76, 98); // Sonor warm coral-wine fallback

        int totalPixels = Math.Min(width * height, bgraPixels.Length / 4);
        int stride = Math.Max(1, totalPixels / 512); // Sample up to ~512 evenly spaced pixels

        double sumR = 0, sumG = 0, sumB = 0, totalWeight = 0;
        double fallbackR = 0, fallbackG = 0, fallbackB = 0, fallbackCount = 0;

        for (int idx = 0; idx < totalPixels; idx += stride)
        {
            int o = idx * 4;
            byte b = bgraPixels[o];
            byte g = bgraPixels[o + 1];
            byte r = bgraPixels[o + 2];
            byte a = bgraPixels[o + 3];
            if (a < 128) continue;

            fallbackR += r;
            fallbackG += g;
            fallbackB += b;
            fallbackCount += 1;

            int max = Math.Max(r, Math.Max(g, b));
            int min = Math.Min(r, Math.Min(g, b));
            int delta = max - min;
            double brightness = max / 255.0;
            double saturation = max == 0 ? 0.0 : delta / (double)max;

            // Skip near-black, blown-out white, and dull gray pixels so ambient glow stays vibrant & tasteful
            if (brightness < 0.14 || brightness > 0.96 || saturation < 0.18)
                continue;

            double weight = (0.35 + saturation * 2.2) * (1.0 - Math.Abs(brightness - 0.56));
            sumR += r * weight;
            sumG += g * weight;
            sumB += b * weight;
            totalWeight += weight;
        }

        double outR, outG, outB;
        if (totalWeight > 0.01)
        {
            outR = sumR / totalWeight;
            outG = sumG / totalWeight;
            outB = sumB / totalWeight;
        }
        else if (fallbackCount > 0)
        {
            outR = fallbackR / fallbackCount;
            outG = fallbackG / fallbackCount;
            outB = fallbackB / fallbackCount;
        }
        else
        {
            return (220, 76, 98);
        }

        // Gently lift very dark tones so ambient glow remains legible on dark Mica/OLED surfaces
        double luma = 0.2126 * outR + 0.7152 * outG + 0.0722 * outB;
        if (luma < 68.0 && luma > 1.0)
        {
            double boost = Math.Min(2.0, 74.0 / luma);
            outR = Math.Min(240.0, outR * boost);
            outG = Math.Min(240.0, outG * boost);
            outB = Math.Min(240.0, outB * boost);
        }

        return (
            (byte)Math.Clamp((int)Math.Round(outR), 0, 255),
            (byte)Math.Clamp((int)Math.Round(outG), 0, 255),
            (byte)Math.Clamp((int)Math.Round(outB), 0, 255)
        );
    }
}

/// Generates true multi-color Gaussian-blurred BGRA8 textures from album cover pixels:
/// 1) Soft feathered bloom halo radiating outward from the cover art (zero hard square edges!)
/// 2) Full-bleed dreamy ambient color clouds for the Dynamic Album Ambient window backdrop.
public static class AlbumGlowGenerator
{
    public static byte[] BuildCoverBloomBgra(byte[] srcBgra, int srcW, int srcH, int outSize = 128, int artSize = 68, int blurRadius = 11, bool circular = false)
    {
        var buf = new byte[outSize * outSize * 4];
        if (srcBgra is null || srcW <= 0 || srcH <= 0 || srcBgra.Length < srcW * srcH * 4)
            return buf;

        int inset = (outSize - artSize) / 2;
        double halfArt = artSize / 2.0;

        // 1. Blit saturated album artwork into center of transparent padded canvas
        for (int y = 0; y < artSize; y++)
        {
            int sy = Math.Clamp((int)((y + 0.5) * srcH / artSize), 0, srcH - 1);
            for (int x = 0; x < artSize; x++)
            {
                if (circular)
                {
                    double dx = (x + 0.5) - halfArt;
                    double dy = (y + 0.5) - halfArt;
                    if (dx * dx + dy * dy > halfArt * halfArt) continue;
                }

                int sx = Math.Clamp((int)((x + 0.5) * srcW / artSize), 0, srcW - 1);
                int si = (sy * srcW + sx) * 4;
                var (r, g, b) = BoostChroma(srcBgra[si + 2], srcBgra[si + 1], srcBgra[si], 1.42, 1.08);

                int di = ((y + inset) * outSize + (x + inset)) * 4;
                buf[di + 0] = b;
                buf[di + 1] = g;
                buf[di + 2] = r;
                buf[di + 3] = 225;
            }
        }

        // 2. 3-pass separable box blur -> mathematically smooth true Gaussian bloom
        var tmp = new byte[buf.Length];
        for (int pass = 0; pass < 3; pass++)
        {
            BoxBlurHorizontal(buf, tmp, outSize, outSize, blurRadius);
            BoxBlurVertical(tmp, buf, outSize, outSize, blurRadius);
        }

        // 3. Soft outer-margin feather so alpha reaches strictly 0 before texture bounds (ZERO clipping edge!)
        double halfOut = outSize / 2.0;
        for (int y = 0; y < outSize; y++)
        {
            double ny = Math.Abs((y + 0.5 - halfOut) / halfOut);
            for (int x = 0; x < outSize; x++)
            {
                double nx = Math.Abs((x + 0.5 - halfOut) / halfOut);
                double edgeDist = circular
                    ? Math.Sqrt(nx * nx + ny * ny)
                    : Math.Max(nx, ny);
                if (edgeDist <= 0.72) continue;

                double t = Math.Clamp((1.0 - edgeDist) / 0.28, 0.0, 1.0);
                double smooth = t * t * (3.0 - 2.0 * t); // smoothstep to 0
                int i = (y * outSize + x) * 4;
                buf[i + 0] = (byte)Math.Round(buf[i + 0] * smooth);
                buf[i + 1] = (byte)Math.Round(buf[i + 1] * smooth);
                buf[i + 2] = (byte)Math.Round(buf[i + 2] * smooth);
                buf[i + 3] = (byte)Math.Round(buf[i + 3] * smooth);
            }
        }

        return buf;
    }

    public static byte[] BuildAmbientCanvasBgra(byte[] srcBgra, int srcW, int srcH, int outSize = 96, int blurRadius = 15)
    {
        var buf = new byte[outSize * outSize * 4];
        if (srcBgra is null || srcW <= 0 || srcH <= 0 || srcBgra.Length < srcW * srcH * 4)
            return buf;

        for (int y = 0; y < outSize; y++)
        {
            int sy = Math.Clamp((int)((y + 0.5) * srcH / outSize), 0, srcH - 1);
            for (int x = 0; x < outSize; x++)
            {
                int sx = Math.Clamp((int)((x + 0.5) * srcW / outSize), 0, srcW - 1);
                int si = (sy * srcW + sx) * 4;
                var (r, g, b) = BoostChroma(srcBgra[si + 2], srcBgra[si + 1], srcBgra[si], 1.35, 0.92);
                int di = (y * outSize + x) * 4;
                buf[di + 0] = b;
                buf[di + 1] = g;
                buf[di + 2] = r;
                buf[di + 3] = 255;
            }
        }

        var tmp = new byte[buf.Length];
        for (int pass = 0; pass < 3; pass++)
        {
            BoxBlurHorizontalClamp(buf, tmp, outSize, outSize, blurRadius);
            BoxBlurVerticalClamp(tmp, buf, outSize, outSize, blurRadius);
        }

        return buf;
    }

    private static (byte R, byte G, byte B) BoostChroma(byte r, byte g, byte b, double satFactor, double valFactor)
    {
        double rf = r, gf = g, bf = b;
        double gray = 0.299 * rf + 0.587 * gf + 0.114 * bf;
        rf = (gray + (rf - gray) * satFactor) * valFactor;
        gf = (gray + (gf - gray) * satFactor) * valFactor;
        bf = (gray + (bf - gray) * satFactor) * valFactor;
        return (
            (byte)Math.Clamp((int)Math.Round(rf), 0, 255),
            (byte)Math.Clamp((int)Math.Round(gf), 0, 255),
            (byte)Math.Clamp((int)Math.Round(bf), 0, 255)
        );
    }

    private static void BoxBlurHorizontal(byte[] src, byte[] dst, int w, int h, int radius)
    {
        int diam = radius * 2 + 1;
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            int sb = 0, sg = 0, sr = 0, sa = 0;
            for (int k = -radius; k <= radius; k++)
            {
                if (k >= 0 && k < w)
                {
                    int i = (row + k) * 4;
                    sb += src[i]; sg += src[i + 1]; sr += src[i + 2]; sa += src[i + 3];
                }
            }
            for (int x = 0; x < w; x++)
            {
                int di = (row + x) * 4;
                dst[di] = (byte)(sb / diam);
                dst[di + 1] = (byte)(sg / diam);
                dst[di + 2] = (byte)(sr / diam);
                dst[di + 3] = (byte)(sa / diam);

                int prev = x - radius;
                if (prev >= 0 && prev < w)
                {
                    int pi = (row + prev) * 4;
                    sb -= src[pi]; sg -= src[pi + 1]; sr -= src[pi + 2]; sa -= src[pi + 3];
                }
                int next = x + radius + 1;
                if (next >= 0 && next < w)
                {
                    int ni = (row + next) * 4;
                    sb += src[ni]; sg += src[ni + 1]; sr += src[ni + 2]; sa += src[ni + 3];
                }
            }
        }
    }

    private static void BoxBlurVertical(byte[] src, byte[] dst, int w, int h, int radius)
    {
        int diam = radius * 2 + 1;
        for (int x = 0; x < w; x++)
        {
            int sb = 0, sg = 0, sr = 0, sa = 0;
            for (int k = -radius; k <= radius; k++)
            {
                if (k >= 0 && k < h)
                {
                    int i = (k * w + x) * 4;
                    sb += src[i]; sg += src[i + 1]; sr += src[i + 2]; sa += src[i + 3];
                }
            }
            for (int y = 0; y < h; y++)
            {
                int di = (y * w + x) * 4;
                dst[di] = (byte)(sb / diam);
                dst[di + 1] = (byte)(sg / diam);
                dst[di + 2] = (byte)(sr / diam);
                dst[di + 3] = (byte)(sa / diam);

                int prev = y - radius;
                if (prev >= 0 && prev < h)
                {
                    int pi = (prev * w + x) * 4;
                    sb -= src[pi]; sg -= src[pi + 1]; sr -= src[pi + 2]; sa -= src[pi + 3];
                }
                int next = y + radius + 1;
                if (next >= 0 && next < h)
                {
                    int ni = (next * w + x) * 4;
                    sb += src[ni]; sg += src[ni + 1]; sr += src[ni + 2]; sa += src[ni + 3];
                }
            }
        }
    }

    private static void BoxBlurHorizontalClamp(byte[] src, byte[] dst, int w, int h, int radius)
    {
        int diam = radius * 2 + 1;
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            int sb = 0, sg = 0, sr = 0;
            for (int k = -radius; k <= radius; k++)
            {
                int cx = Math.Clamp(k, 0, w - 1);
                int i = (row + cx) * 4;
                sb += src[i]; sg += src[i + 1]; sr += src[i + 2];
            }
            for (int x = 0; x < w; x++)
            {
                int di = (row + x) * 4;
                dst[di] = (byte)(sb / diam);
                dst[di + 1] = (byte)(sg / diam);
                dst[di + 2] = (byte)(sr / diam);
                dst[di + 3] = 255;

                int prev = Math.Clamp(x - radius, 0, w - 1);
                int next = Math.Clamp(x + radius + 1, 0, w - 1);
                int pi = (row + prev) * 4;
                int ni = (row + next) * 4;
                sb += src[ni] - src[pi];
                sg += src[ni + 1] - src[pi + 1];
                sr += src[ni + 2] - src[pi + 2];
            }
        }
    }

    private static void BoxBlurVerticalClamp(byte[] src, byte[] dst, int w, int h, int radius)
    {
        int diam = radius * 2 + 1;
        for (int x = 0; x < w; x++)
        {
            int sb = 0, sg = 0, sr = 0;
            for (int k = -radius; k <= radius; k++)
            {
                int cy = Math.Clamp(k, 0, h - 1);
                int i = (cy * w + x) * 4;
                sb += src[i]; sg += src[i + 1]; sr += src[i + 2];
            }
            for (int y = 0; y < h; y++)
            {
                int di = (y * w + x) * 4;
                dst[di] = (byte)(sb / diam);
                dst[di + 1] = (byte)(sg / diam);
                dst[di + 2] = (byte)(sr / diam);
                dst[di + 3] = 255;

                int prev = Math.Clamp(y - radius, 0, h - 1);
                int next = Math.Clamp(y + radius + 1, 0, h - 1);
                int pi = (prev * w + x) * 4;
                int ni = (next * w + x) * 4;
                sb += src[ni] - src[pi];
                sg += src[ni + 1] - src[pi + 1];
                sr += src[ni + 2] - src[pi + 2];
            }
        }
    }
}
