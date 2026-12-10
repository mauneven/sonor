using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace Sonor;

/// Pure, unit-testable payload builder for Discord Rich Presence ("Listening to ... on Sonor").
public static class DiscordRpcHelper
{
    public static string SanitizeField(string? value, string fallback, int maxLen = 128)
    {
        var trimmed = (value ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
            trimmed = fallback;
        // Discord requires details/state strings to be between 2 and 128 characters
        if (trimmed.Length == 1)
            trimmed += " ";
        if (trimmed.Length > maxLen)
            trimmed = trimmed[..(maxLen - 1)] + "…";
        return trimmed;
    }

    public static bool IsValidClientId(string? clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId)) return false;
        var s = clientId.Trim();
        if (s.Length < 17 || s.Length > 22) return false;
        foreach (char c in s)
        {
            if (c < '0' || c > '9') return false;
        }
        return true;
    }

    public static string BuildSetActivityJson(
        int pid,
        string? title,
        string? artist,
        string? album,
        string? coverUrl,
        string? videoId,
        bool isPlaying,
        double positionSecs,
        double durationSecs,
        DateTimeOffset nowUtc,
        string nonce)
    {
        string details = SanitizeField(title, "Sonor");
        string cleanArtist = SanitizeField(artist, "Unknown artist");
        string state = isPlaying ? cleanArtist : SanitizeField($"Paused · {cleanArtist}", "Paused");

        var activity = new Dictionary<string, object?>
        {
            ["type"] = 2, // Listening
            ["status_display_type"] = 2, // Show track title in status line
            ["details"] = details,
            ["state"] = state
        };

        if (isPlaying && durationSecs > 1.0)
        {
            double pos = Math.Clamp(positionSecs, 0, durationSecs);
            long startUnix = nowUtc.ToUnixTimeSeconds() - (long)Math.Floor(pos);
            long endUnix = startUnix + (long)Math.Ceiling(durationSecs);
            activity["timestamps"] = new Dictionary<string, long>
            {
                ["start"] = startUnix,
                ["end"] = endUnix
            };
        }

        var assets = new Dictionary<string, string>();
        if (!string.IsNullOrWhiteSpace(coverUrl)
            && Uri.TryCreate(coverUrl, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
        {
            assets["large_image"] = coverUrl;
        }
        assets["large_text"] = SanitizeField(!string.IsNullOrWhiteSpace(album) ? album : "Sonor", "Sonor");
        activity["assets"] = assets;

        if (!string.IsNullOrWhiteSpace(videoId))
        {
            activity["buttons"] = new[]
            {
                new Dictionary<string, string>
                {
                    ["label"] = "Listen on YouTube Music",
                    ["url"] = $"https://music.youtube.com/watch?v={Uri.EscapeDataString(videoId)}"
                }
            };
        }

        var payload = new Dictionary<string, object?>
        {
            ["cmd"] = "SET_ACTIVITY",
            ["args"] = new Dictionary<string, object?>
            {
                ["pid"] = pid,
                ["activity"] = activity
            },
            ["nonce"] = nonce
        };

        return JsonSerializer.Serialize(payload);
    }

    public static string BuildClearActivityJson(int pid, string nonce)
    {
        var payload = new Dictionary<string, object?>
        {
            ["cmd"] = "SET_ACTIVITY",
            ["args"] = new Dictionary<string, object?>
            {
                ["pid"] = pid,
                ["activity"] = null
            },
            ["nonce"] = nonce
        };
        return JsonSerializer.Serialize(payload);
    }

    public static byte[] EncodeFrame(int opcode, string json)
    {
        var payloadBytes = Encoding.UTF8.GetBytes(json);
        var frame = new byte[8 + payloadBytes.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), opcode);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4, 4), payloadBytes.Length);
        Buffer.BlockCopy(payloadBytes, 0, frame, 8, payloadBytes.Length);
        return frame;
    }
}

/// Zero-dependency native Windows Named Pipe Discord Rich Presence client.
/// Uses zero background CPU/memory when disabled or when Discord desktop is not running.
public sealed class DiscordRpcClient : IDisposable
{
    private const int OpHandshake = 0;
    private const int OpFrame = 1;
    private const int OpClose = 2;

    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private NamedPipeClientStream? _pipe;
    private string _clientId = string.Empty;
    private bool _enabled;
    private bool _connected;
    private bool _disposed;
    private DateTime _nextReconnectAttemptUtc = DateTime.MinValue;
    private string _lastActivitySignature = string.Empty;

    public bool IsConnected => _connected && _pipe is { IsConnected: true };
    public bool IsEnabled => _enabled;
    public string ClientId => _clientId;

    public void Configure(bool enabled, string? clientId)
    {
        var cleanId = (clientId ?? string.Empty).Trim();
        bool changed = _enabled != enabled || !string.Equals(_clientId, cleanId, StringComparison.Ordinal);
        _enabled = enabled;
        _clientId = cleanId;

        if (!changed) return;

        _lastActivitySignature = string.Empty;
        _nextReconnectAttemptUtc = DateTime.MinValue;

        if (!_enabled || !DiscordRpcHelper.IsValidClientId(_clientId))
        {
            _ = ClearAndDisconnectAsync();
        }
    }

    public void UpdatePresence(
        string? videoId,
        string? title,
        string? artist,
        string? album,
        string? coverUrl,
        bool isPlaying,
        double positionSecs,
        double durationSecs,
        bool force = false)
    {
        if (_disposed || !_enabled || !DiscordRpcHelper.IsValidClientId(_clientId)) return;

        if (string.IsNullOrWhiteSpace(videoId) || string.IsNullOrWhiteSpace(title))
        {
            if (_lastActivitySignature != "CLEARED")
            {
                _lastActivitySignature = "CLEARED";
                _ = SendClearAsync();
            }
            return;
        }

        // Quantize start timestamp to 3-second buckets so normal playback doesn't spam IPC frames
        long startBucket = isPlaying && durationSecs > 1.0
            ? (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - (long)Math.Floor(Math.Clamp(positionSecs, 0, durationSecs))) / 3
            : -1;
        string sig = $"{videoId}|{title}|{artist}|{album}|{isPlaying}|{startBucket}";
        if (!force && sig == _lastActivitySignature && IsConnected)
            return;

        _lastActivitySignature = sig;
        _ = SendActivityAsync(videoId, title, artist, album, coverUrl, isPlaying, positionSecs, durationSecs);
    }

    private async Task SendActivityAsync(
        string videoId,
        string title,
        string? artist,
        string? album,
        string? coverUrl,
        bool isPlaying,
        double positionSecs,
        double durationSecs)
    {
        if (_disposed || !_enabled) return;
        try { await _ioLock.WaitAsync().ConfigureAwait(false); }
        catch (ObjectDisposedException) { return; }
        try
        {
            if (_disposed || !_enabled) return;
            if (!await EnsureConnectedLockedAsync().ConfigureAwait(false))
                return;

            var json = DiscordRpcHelper.BuildSetActivityJson(
                Environment.ProcessId,
                title,
                artist,
                album,
                coverUrl,
                videoId,
                isPlaying,
                positionSecs,
                durationSecs,
                DateTimeOffset.UtcNow,
                Guid.NewGuid().ToString("N"));

            await WriteFrameLockedAsync(OpFrame, json).ConfigureAwait(false);
            await DrainOneResponseLockedAsync().ConfigureAwait(false);
        }
        catch
        {
            DisconnectLocked();
            _nextReconnectAttemptUtc = DateTime.UtcNow.AddSeconds(15);
        }
        finally
        {
            try { _ioLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task SendClearAsync()
    {
        if (_disposed) return;
        try { await _ioLock.WaitAsync().ConfigureAwait(false); }
        catch (ObjectDisposedException) { return; }
        try
        {
            if (_disposed || !IsConnected) return;
            var json = DiscordRpcHelper.BuildClearActivityJson(Environment.ProcessId, Guid.NewGuid().ToString("N"));
            await WriteFrameLockedAsync(OpFrame, json).ConfigureAwait(false);
            await DrainOneResponseLockedAsync().ConfigureAwait(false);
        }
        catch
        {
            DisconnectLocked();
        }
        finally
        {
            try { _ioLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    public async Task ClearAndDisconnectAsync()
    {
        if (_disposed) return;
        try { await _ioLock.WaitAsync().ConfigureAwait(false); }
        catch (ObjectDisposedException) { return; }
        try
        {
            if (!_disposed && IsConnected)
            {
                try
                {
                    var json = DiscordRpcHelper.BuildClearActivityJson(Environment.ProcessId, Guid.NewGuid().ToString("N"));
                    await WriteFrameLockedAsync(OpFrame, json).ConfigureAwait(false);
                    await WriteFrameLockedAsync(OpClose, "{}").ConfigureAwait(false);
                }
                catch { }
            }
            DisconnectLocked();
        }
        finally
        {
            try { _ioLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task<bool> EnsureConnectedLockedAsync()
    {
        if (IsConnected) return true;
        if (!DiscordRpcHelper.IsValidClientId(_clientId)) return false;
        if (DateTime.UtcNow < _nextReconnectAttemptUtc) return false;

        DisconnectLocked();

        for (int i = 0; i < 10; i++)
        {
            NamedPipeClientStream? candidate = null;
            try
            {
                candidate = new NamedPipeClientStream(".", $"discord-ipc-{i}", PipeDirection.InOut, PipeOptions.Asynchronous);
                using var cts = new CancellationTokenSource(250);
                await candidate.ConnectAsync(cts.Token).ConfigureAwait(false);

                _pipe = candidate;
                var handshake = JsonSerializer.Serialize(new { v = 1, client_id = _clientId });
                await WriteFrameLockedAsync(OpHandshake, handshake).ConfigureAwait(false);
                var (op, respJson) = await ReadFrameLockedAsync(1500).ConfigureAwait(false);

                if (op == OpFrame && respJson.Contains("\"READY\"", StringComparison.Ordinal))
                {
                    _connected = true;
                    return true;
                }

                DisconnectLocked();
                _nextReconnectAttemptUtc = DateTime.UtcNow.AddSeconds(20);
                return false;
            }
            catch
            {
                try { candidate?.Dispose(); } catch { }
                _pipe = null;
            }
        }

        _nextReconnectAttemptUtc = DateTime.UtcNow.AddSeconds(15);
        return false;
    }

    private async Task WriteFrameLockedAsync(int opcode, string json)
    {
        if (_pipe is null || !_pipe.IsConnected) throw new IOException("Discord IPC pipe is not connected.");
        var frame = DiscordRpcHelper.EncodeFrame(opcode, json);
        using var cts = new CancellationTokenSource(1500);
        await _pipe.WriteAsync(frame, cts.Token).ConfigureAwait(false);
        await _pipe.FlushAsync(cts.Token).ConfigureAwait(false);
    }

    private async Task DrainOneResponseLockedAsync()
    {
        try { await ReadFrameLockedAsync(500).ConfigureAwait(false); } catch { }
    }

    private async Task<(int Opcode, string Body)> ReadFrameLockedAsync(int timeoutMs)
    {
        if (_pipe is null || !_pipe.IsConnected) return (-1, string.Empty);
        using var cts = new CancellationTokenSource(timeoutMs);
        var header = new byte[8];
        await ReadExactAsync(_pipe, header, cts.Token).ConfigureAwait(false);
        int opcode = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0, 4));
        int len = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
        if (len <= 0 || len > 1024 * 256) return (opcode, string.Empty);

        var body = new byte[len];
        await ReadExactAsync(_pipe, body, cts.Token).ConfigureAwait(false);
        return (opcode, Encoding.UTF8.GetString(body));
    }

    private static async Task ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (n <= 0) throw new EndOfStreamException();
            offset += n;
        }
    }

    private void DisconnectLocked()
    {
        _connected = false;
        try { _pipe?.Dispose(); } catch { }
        _pipe = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (IsConnected)
            {
                var json = DiscordRpcHelper.BuildClearActivityJson(Environment.ProcessId, Guid.NewGuid().ToString("N"));
                var frame = DiscordRpcHelper.EncodeFrame(OpFrame, json);
                _pipe?.Write(frame, 0, frame.Length);
            }
        }
        catch { }
        DisconnectLocked();
        _ioLock.Dispose();
    }
}
