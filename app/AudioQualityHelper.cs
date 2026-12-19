using System.IO;
using System.Text.RegularExpressions;

namespace Sonor;

public static partial class AudioQualityHelper
{
    private static readonly object _logLock = new();
    private static readonly Queue<string> _logQueue = new();
    private static bool _logFlushScheduled;

    [GeneratedRegex(@"\b(774|141|251|140|250|249|139|18)\b", RegexOptions.CultureInvariant)]
    private static partial Regex KnownItagRegex();

    [GeneratedRegex(@"^\s*(\d{2,3})\b|\b(\d{2,3})\b", RegexOptions.CultureInvariant)]
    private static partial Regex FallbackItagRegex();

    /// All playback (guest and signed-in, all quality tiers) runs 100% natively in the Rust
    /// Symphonia + WASAPI engine (0 WebView2 processes during playback -> ~75 MB total RAM).
    public static bool ShouldUsePremiumMaxAudio(bool signedIn, string audioQuality) => false;

    private static string ExtractItagToken(string? afmtOrItag)
    {
        if (string.IsNullOrWhiteSpace(afmtOrItag)) return string.Empty;
        var known = KnownItagRegex().Match(afmtOrItag);
        if (known.Success) return known.Groups[1].Value;
        var fallback = FallbackItagRegex().Match(afmtOrItag);
        if (!fallback.Success) return string.Empty;
        return fallback.Groups[1].Success ? fallback.Groups[1].Value : fallback.Groups[2].Value;
    }

    /// Parses YouTube Music movie_player.getStatsForNerds().afmt or videoplayback itag into a human-readable badge.
    public static string ParseAudioFormatLabel(string? afmtOrItag)
    {
        var token = ExtractItagToken(afmtOrItag);
        if (string.IsNullOrEmpty(token)) return string.Empty;

        return token switch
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
        var token = ExtractItagToken(afmtOrItag);
        if (string.IsNullOrEmpty(token)) return 0;

        return token switch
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
        var line = $"[{DateTime.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}";
        bool startWorker = false;
        lock (_logLock)
        {
            if (_logQueue.Count < 256)
                _logQueue.Enqueue(line);
            if (!_logFlushScheduled)
            {
                _logFlushScheduled = true;
                startWorker = true;
            }
        }
        if (startWorker)
            _ = Task.Run(FlushDiagnosticLogs);
    }

    private static void FlushDiagnosticLogs()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Sonor");
        var path = Path.Combine(dir, "playback.log");

        while (true)
        {
            var sb = new System.Text.StringBuilder();
            lock (_logLock)
            {
                if (_logQueue.Count == 0)
                {
                    _logFlushScheduled = false;
                    return;
                }
                while (_logQueue.Count > 0)
                    sb.Append(_logQueue.Dequeue());
            }

            try
            {
                Directory.CreateDirectory(dir);
                var fi = new FileInfo(path);
                if (fi.Exists && fi.Length > 262_144)
                {
                    var all = File.ReadAllText(path);
                    int keep = Math.Min(all.Length, 65_536);
                    File.WriteAllText(path, all[^keep..]);
                }
                File.AppendAllText(path, sb.ToString());
            }
            catch { }
        }
    }
}
