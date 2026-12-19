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
        {
            int cut = maxLen - 1;
            // Avoid splitting a UTF-16 surrogate pair (e.g. emojis in song titles)
            if (cut > 0 && char.IsHighSurrogate(trimmed[cut - 1]))
                cut--;
            trimmed = trimmed[..cut] + "…";
        }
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
            && coverUrl.Length <= 256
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

    private sealed record DesiredPresence(
        bool Enabled,
        string ClientId,
        string? VideoId,
        string? Title,
        string? Artist,
        string? Album,
        string? CoverUrl,
        bool IsPlaying,
        double PositionSecs,
        double DurationSecs,
        string Signature,
        bool Force);

    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private readonly object _stateLock = new();
    private NamedPipeClientStream? _pipe;
    private string _clientId = string.Empty;
    private volatile bool _enabled;
    private volatile bool _connected;
    private volatile bool _disposed;
    private DateTime _nextReconnectAttemptUtc = DateTime.MinValue;
    private string _lastSentSignature = string.Empty;
    private DesiredPresence? _pendingDesired;
    private long _desiredVersion;
    private bool _pumpScheduled;

    public bool IsConnected => _connected && _pipe is { IsConnected: true };
    public bool IsEnabled => _enabled;
    public string ClientId => _clientId;

    public void Configure(bool enabled, string? clientId)
    {
        if (_disposed) return;
        var cleanId = (clientId ?? string.Empty).Trim();
        bool shouldPump = false;

        lock (_stateLock)
        {
            bool changed = _enabled != enabled || !string.Equals(_clientId, cleanId, StringComparison.Ordinal);
            _enabled = enabled;
            _clientId = cleanId;
            if (!changed) return;

            _lastSentSignature = string.Empty;
            _nextReconnectAttemptUtc = DateTime.MinValue;
            _desiredVersion++;

            if (!_enabled || !DiscordRpcHelper.IsValidClientId(_clientId))
            {
                _pendingDesired = new DesiredPresence(
                    Enabled: false,
                    ClientId: cleanId,
                    VideoId: null,
                    Title: null,
                    Artist: null,
                    Album: null,
                    CoverUrl: null,
                    IsPlaying: false,
                    PositionSecs: 0,
                    DurationSecs: 0,
                    Signature: "DISCONNECT",
                    Force: true);
                shouldPump = SchedulePumpLocked();
            }
        }

        if (shouldPump)
            _ = PumpDesiredStateAsync();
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
        if (_disposed || !_enabled) return;
        bool shouldPump = false;

        lock (_stateLock)
        {
            if (_disposed || !_enabled || !DiscordRpcHelper.IsValidClientId(_clientId))
                return;

            string sig;
            if (string.IsNullOrWhiteSpace(videoId) || string.IsNullOrWhiteSpace(title))
            {
                sig = "CLEARED";
                if (!force && _lastSentSignature == sig) return;
            }
            else
            {
                // Quantize start timestamp to 3-second buckets so normal playback doesn't spam IPC frames
                long startBucket = isPlaying && durationSecs > 1.0
                    ? (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - (long)Math.Floor(Math.Clamp(positionSecs, 0, durationSecs))) / 3
                    : -1;
                sig = $"{videoId}|{title}|{artist}|{album}|{isPlaying}|{startBucket}";
                if (!force && sig == _lastSentSignature && IsConnected)
                    return;
            }

            _desiredVersion++;
            _pendingDesired = new DesiredPresence(
                Enabled: true,
                ClientId: _clientId,
                VideoId: videoId,
                Title: title,
                Artist: artist,
                Album: album,
                CoverUrl: coverUrl,
                IsPlaying: isPlaying,
                PositionSecs: positionSecs,
                DurationSecs: durationSecs,
                Signature: sig,
                Force: force);
            shouldPump = SchedulePumpLocked();
        }

        if (shouldPump)
            _ = PumpDesiredStateAsync();
    }

    private bool SchedulePumpLocked()
    {
        if (_pumpScheduled || _disposed) return false;
        _pumpScheduled = true;
        return true;
    }

    /// Serialized, coalesced background pump: always sends ONLY the latest desired state in strict order!
    private async Task PumpDesiredStateAsync()
    {
        while (true)
        {
            DesiredPresence? work;
            long version;
            lock (_stateLock)
            {
                if (_disposed || _pendingDesired is null)
                {
                    _pumpScheduled = false;
                    return;
                }
                work = _pendingDesired;
                version = _desiredVersion;
                _pendingDesired = null;
            }

            try { await _ioLock.WaitAsync().ConfigureAwait(false); }
            catch (ObjectDisposedException)
            {
                lock (_stateLock) { _pumpScheduled = false; }
                return;
            }

            try
            {
                if (_disposed) return;

                if (!work.Enabled || !DiscordRpcHelper.IsValidClientId(work.ClientId))
                {
                    if (IsConnected)
                    {
                        try
                        {
                            var clearJson = DiscordRpcHelper.BuildClearActivityJson(Environment.ProcessId, Guid.NewGuid().ToString("N"));
                            await WriteFrameLockedAsync(OpFrame, clearJson).ConfigureAwait(false);
                            await WriteFrameLockedAsync(OpClose, "{}").ConfigureAwait(false);
                        }
                        catch { }
                    }
                    DisconnectLocked();
                    lock (_stateLock)
                    {
                        if (_desiredVersion == version)
                            _lastSentSignature = "DISCONNECT";
                    }
                }
                else if (work.Signature == "CLEARED")
                {
                    if (IsConnected)
                    {
                        var clearJson = DiscordRpcHelper.BuildClearActivityJson(Environment.ProcessId, Guid.NewGuid().ToString("N"));
                        await WriteFrameLockedAsync(OpFrame, clearJson).ConfigureAwait(false);
                        await DrainOneResponseLockedAsync().ConfigureAwait(false);
                    }
                    lock (_stateLock)
                    {
                        if (_desiredVersion == version)
                            _lastSentSignature = "CLEARED";
                    }
                }
                else
                {
                    if (!await EnsureConnectedLockedAsync(work.ClientId).ConfigureAwait(false))
                        continue;

                    var json = DiscordRpcHelper.BuildSetActivityJson(
                        Environment.ProcessId,
                        work.Title,
                        work.Artist,
                        work.Album,
                        work.CoverUrl,
                        work.VideoId,
                        work.IsPlaying,
                        work.PositionSecs,
                        work.DurationSecs,
                        DateTimeOffset.UtcNow,
                        Guid.NewGuid().ToString("N"));

                    await WriteFrameLockedAsync(OpFrame, json).ConfigureAwait(false);
                    await DrainOneResponseLockedAsync().ConfigureAwait(false);
                    lock (_stateLock)
                    {
                        if (_desiredVersion == version)
                            _lastSentSignature = work.Signature;
                    }
                }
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
    }

    public async Task ClearAndDisconnectAsync()
    {
        if (_disposed) return;
        lock (_stateLock)
        {
            _pendingDesired = null;
            _desiredVersion++;
            _lastSentSignature = string.Empty;
        }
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

    private async Task<bool> EnsureConnectedLockedAsync(string clientId)
    {
        if (IsConnected) return true;
        if (!DiscordRpcHelper.IsValidClientId(clientId)) return false;
        if (DateTime.UtcNow < _nextReconnectAttemptUtc) return false;

        DisconnectLocked();

        for (int i = 0; i < 10; i++)
        {
            if (_disposed) return false;
            NamedPipeClientStream? candidate = null;
            try
            {
                candidate = new NamedPipeClientStream(".", $"discord-ipc-{i}", PipeDirection.InOut, PipeOptions.Asynchronous);
                using var cts = new CancellationTokenSource(250);
                await candidate.ConnectAsync(cts.Token).ConfigureAwait(false);

                _pipe = candidate;
                var handshake = JsonSerializer.Serialize(new { v = 1, client_id = clientId });
                await WriteFrameLockedAsync(OpHandshake, handshake).ConfigureAwait(false);
                var (op, respJson) = await ReadFrameLockedAsync(1500).ConfigureAwait(false);

                if (op == OpFrame && respJson.Contains("\"READY\"", StringComparison.Ordinal))
                {
                    _connected = true;
                    return true;
                }

                // Handshake on this pipe slot failed -> close and continue scanning remaining discord-ipc slots!
                DisconnectLocked();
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
        lock (_stateLock)
        {
            _pendingDesired = null;
        }
        bool acquired = false;
        try
        {
            acquired = _ioLock.Wait(250);
            if (acquired && IsConnected && _pipe is not null)
            {
                try
                {
                    var json = DiscordRpcHelper.BuildClearActivityJson(Environment.ProcessId, Guid.NewGuid().ToString("N"));
                    var frame = DiscordRpcHelper.EncodeFrame(OpFrame, json);
                    using var cts = new CancellationTokenSource(200);
                    _pipe.WriteAsync(frame, cts.Token).AsTask().Wait(200);
                }
                catch { }
            }
        }
        catch { }
        finally
        {
            DisconnectLocked();
            if (acquired)
            {
                try { _ioLock.Release(); } catch { }
            }
            try { _ioLock.Dispose(); } catch { }
        }
    }
}
