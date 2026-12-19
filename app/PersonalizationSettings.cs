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

    /// Theme-aware accent resolver: inverts Monochrome to dark charcoal in Light Mode and enforces
    /// minimum luminance contrast so accents stay clearly legible on both Light and Dark/OLED surfaces.
    public static (byte R, byte G, byte B)? ResolveAccentRgbForTheme(PersonalizationState state, bool isLight)
    {
        if (string.Equals(state.AccentPreset, "monochrome", StringComparison.OrdinalIgnoreCase))
            return isLight ? ((byte)39, (byte)39, (byte)42) : ((byte)228, (byte)228, (byte)231);

        var raw = ResolveAccentRgb(state);
        if (!raw.HasValue) return null;

        var (r, g, b) = raw.Value;
        double luma = (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255.0;
        if (isLight && luma > 0.74)
        {
            // Darken very bright accents on light backgrounds so sliders, tabs, and buttons stay visible
            double factor = 0.62 / Math.Max(luma, 0.01);
            r = (byte)Math.Clamp((int)Math.Round(r * factor), 0, 255);
            g = (byte)Math.Clamp((int)Math.Round(g * factor), 0, 255);
            b = (byte)Math.Clamp((int)Math.Round(b * factor), 0, 255);
        }
        else if (!isLight && luma < 0.22)
        {
            // Lift near-black custom colors on Dark/OLED surfaces so controls never vanish
            double lift = 0.26 - luma;
            r = (byte)Math.Clamp((int)Math.Round(r + (255 - r) * lift), 0, 255);
            g = (byte)Math.Clamp((int)Math.Round(g + (255 - g) * lift), 0, 255);
            b = (byte)Math.Clamp((int)Math.Round(b + (255 - b) * lift), 0, 255);
        }
        return (r, g, b);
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
            var parsed = JsonSerializer.Deserialize<PersonalizationState>(json, JsonOpts);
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
    public const int DefaultBloomOutSize = 128;
    public const int DefaultBloomArtSize = 76;
    public const int DefaultBloomBlurRadius = 11;

    /// Computes the exact symmetric padding around a square cover of <paramref name="coverDim"/> DIPs
    /// so the inner artwork footprint of the bloom texture aligns 1:1 with the cover art and the outer
    /// Gaussian halo radiates cleanly beyond the cover border without self-clipping.
    public static double ComputeCoverBloomPad(
        double coverDim,
        int outSize = DefaultBloomOutSize,
        int artSize = DefaultBloomArtSize)
    {
        if (coverDim <= 0 || outSize <= artSize || artSize <= 0) return 0;
        return Math.Round(coverDim * (outSize - artSize) / (2.0 * artSize));
    }

    public static byte[] BuildCoverBloomBgra(
        byte[] srcBgra,
        int srcW,
        int srcH,
        int outSize = DefaultBloomOutSize,
        int artSize = DefaultBloomArtSize,
        int blurRadius = DefaultBloomBlurRadius,
        bool circular = false)
    {
        var buf = new byte[outSize * outSize * 4];
        if (srcBgra is null || srcW <= 0 || srcH <= 0 || srcBgra.Length < srcW * srcH * 4)
            return buf;

        int inset = (outSize - artSize) / 2;
        double halfArt = artSize / 2.0;

        // 1. Blit saturated album artwork into center of transparent padded canvas using STRICT premultiplied BGRA8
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
                byte srcA = srcBgra[si + 3];
                if (srcA == 0) continue;

                // Un-premultiply if source pixel has partial alpha before chroma boost
                byte sr, sg, sb;
                if (srcA < 255)
                {
                    sr = (byte)Math.Min(255, (srcBgra[si + 2] * 255 + srcA / 2) / srcA);
                    sg = (byte)Math.Min(255, (srcBgra[si + 1] * 255 + srcA / 2) / srcA);
                    sb = (byte)Math.Min(255, (srcBgra[si + 0] * 255 + srcA / 2) / srcA);
                }
                else
                {
                    sr = srcBgra[si + 2];
                    sg = srcBgra[si + 1];
                    sb = srcBgra[si + 0];
                }

                var (r, g, b) = BoostChroma(sr, sg, sb, 1.42, 1.08);
                byte outA = (byte)Math.Clamp((srcA * 235 + 127) / 255, 0, 255);

                // Strictly premultiply RGB by outA/255 so Direct2D/DirectComposition never sees illegal C > A
                int di = ((y + inset) * outSize + (x + inset)) * 4;
                buf[di + 0] = (byte)((b * outA + 127) / 255);
                buf[di + 1] = (byte)((g * outA + 127) / 255);
                buf[di + 2] = (byte)((r * outA + 127) / 255);
                buf[di + 3] = outA;
            }
        }

        // 2. 3-pass separable box blur -> mathematically smooth true Gaussian bloom (preserves premultiplied invariant!)
        var tmp = new byte[buf.Length];
        for (int pass = 0; pass < 3; pass++)
        {
            BoxBlurHorizontal(buf, tmp, outSize, outSize, blurRadius);
            BoxBlurVertical(tmp, buf, outSize, outSize, blurRadius);
        }

        // 3. Soft outer-margin feather starting at 78% radius so alpha reaches strictly 0 before texture bounds (ZERO clipping edge!)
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
                int i = (y * outSize + x) * 4;
                if (edgeDist > 0.78)
                {
                    double t = Math.Clamp((1.0 - edgeDist) / 0.22, 0.0, 1.0);
                    double smooth = t * t * (3.0 - 2.0 * t); // smoothstep to 0
                    byte a = (byte)Math.Round(buf[i + 3] * smooth);
                    buf[i + 0] = Math.Min(a, (byte)Math.Round(buf[i + 0] * smooth));
                    buf[i + 1] = Math.Min(a, (byte)Math.Round(buf[i + 1] * smooth));
                    buf[i + 2] = Math.Min(a, (byte)Math.Round(buf[i + 2] * smooth));
                    buf[i + 3] = a;
                }
                else
                {
                    // Guarantee premultiplied invariant C <= A even after rounding
                    byte a = buf[i + 3];
                    if (buf[i + 0] > a) buf[i + 0] = a;
                    if (buf[i + 1] > a) buf[i + 1] = a;
                    if (buf[i + 2] > a) buf[i + 2] = a;
                }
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
                dst[di] = (byte)((sb + radius) / diam);
                dst[di + 1] = (byte)((sg + radius) / diam);
                dst[di + 2] = (byte)((sr + radius) / diam);
                dst[di + 3] = (byte)((sa + radius) / diam);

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
                dst[di] = (byte)((sb + radius) / diam);
                dst[di + 1] = (byte)((sg + radius) / diam);
                dst[di + 2] = (byte)((sr + radius) / diam);
                dst[di + 3] = (byte)((sa + radius) / diam);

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
                dst[di] = (byte)((sb + radius) / diam);
                dst[di + 1] = (byte)((sg + radius) / diam);
                dst[di + 2] = (byte)((sr + radius) / diam);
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
                dst[di] = (byte)((sb + radius) / diam);
                dst[di + 1] = (byte)((sg + radius) / diam);
                dst[di + 2] = (byte)((sr + radius) / diam);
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
