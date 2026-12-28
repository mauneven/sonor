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

    // The official player can also use Opus. Keep guests, uploads and the
    // other quality tiers on the smaller native AAC path.
    public static bool ShouldUsePremiumMaxAudio(bool signedIn, bool isPremium, string audioQuality, string videoId) =>
        signedIn && isPremium && string.Equals(audioQuality, "max", StringComparison.OrdinalIgnoreCase)
        && !videoId.StartsWith("t_", StringComparison.Ordinal);

    private static string ExtractItagToken(string? afmtOrItag)
    {
        if (string.IsNullOrWhiteSpace(afmtOrItag)) return string.Empty;
        var known = KnownItagRegex().Match(afmtOrItag);
        return known.Success ? known.Groups[1].Value : string.Empty;
    }

    /// Parses YouTube Music movie_player.getStatsForNerds().afmt or videoplayback itag into a human-readable badge.
    public static string ParseAudioFormatLabel(string? afmtOrItag, int averageKbps = 0)
    {
        var token = ExtractItagToken(afmtOrItag);
        if (string.IsNullOrEmpty(token)) return string.Empty;

        if (averageKbps is > 0 and <= 1000)
        {
            var codec = token is "774" or "251" or "250" or "249" ? "Opus" : "AAC";
            return $"{codec} {averageKbps} kbps";
        }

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
            _ => string.Empty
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
