using System.IO;
using System.Text.RegularExpressions;

namespace Sonor;

public static class AudioQualityHelper
{
    /// All playback (guest and signed-in, all quality tiers) runs 100% natively in the Rust
    /// Symphonia + WASAPI engine (0 WebView2 processes during playback -> ~75 MB total RAM).
    public static bool ShouldUsePremiumMaxAudio(bool signedIn, string audioQuality) => false;

    /// Parses YouTube Music movie_player.getStatsForNerds().afmt or videoplayback itag into a human-readable badge.
    public static string ParseAudioFormatLabel(string? afmtOrItag)
    {
        if (string.IsNullOrWhiteSpace(afmtOrItag)) return string.Empty;

        var m = Regex.Match(afmtOrItag, @"\b(\d{2,3})\b");
        if (!m.Success) return string.Empty;

        return m.Groups[1].Value switch
        {
            "774" => "Opus 256 kbps",
            "141" => "AAC 256 kbps",
            "251" => "Opus 160 kbps",
            "140" => "AAC 128 kbps",
            "250" => "Opus 70 kbps",
            "249" => "Opus 50 kbps",
            "139" => "AAC 48 kbps",
            "18" => "AAC 128 kbps",
            var other => $"HQ ({other})"
        };
    }

    public static int ParseBitrateKbps(string? afmtOrItag)
    {
        if (string.IsNullOrWhiteSpace(afmtOrItag)) return 0;
        var m = Regex.Match(afmtOrItag, @"\b(\d{2,3})\b");
        if (!m.Success) return 0;

        return m.Groups[1].Value switch
        {
            "774" => 256,
            "141" => 256,
            "251" => 160,
            "140" => 128,
            "250" => 70,
            "249" => 50,
            "139" => 48,
            "18" => 128,
            _ => 0
        };
    }

    public static void LogDiagnostic(string message)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Sonor");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "playback.log");

            // Keep playback.log bounded (rotate at 256 KB -> retain newest ~64 KB)
            var fi = new FileInfo(path);
            if (fi.Exists && fi.Length > 262_144)
            {
                var all = File.ReadAllText(path);
                int keep = Math.Min(all.Length, 65_536);
                File.WriteAllText(path, all[^keep..]);
            }

            var line = $"[{DateTime.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}";
            File.AppendAllText(path, line);
        }
        catch { }
    }
}
