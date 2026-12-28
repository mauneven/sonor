namespace Sonor;

/// One engine per attempt. Replacing the instance invalidates callbacks from the
/// previous engine, even when the user selects the same track again.
internal sealed class PlaybackAttempt
{
    public bool UseWeb { get; }
    public bool IsFallback { get; }
    public double Position { get; private set; }
    public bool Started { get; private set; }
    private long _lastProgressMs;

    public PlaybackAttempt(bool useWeb, double position, long nowMs, bool isFallback = false)
    {
        UseWeb = useWeb;
        IsFallback = isFallback;
        Seek(position, nowMs);
    }

    public PlaybackAttempt? Fallback(long nowMs) =>
        IsFallback ? null : new PlaybackAttempt(!UseWeb, Position, nowMs, isFallback: true);

    public void Seek(double position, long nowMs)
    {
        Position = double.IsFinite(position) ? Math.Max(0, position) : 0;
        _lastProgressMs = nowMs;
    }

    public void ObservePlaying(double position, long nowMs)
    {
        if (!double.IsFinite(position) || position < 0) return;
        if (!Started || Math.Abs(position - Position) >= 0.05)
            Seek(position, nowMs);
        Started = true;
    }

    public bool TimedOut(string status, long nowMs) =>
        status is "loading" or "playing" &&
        nowMs - _lastProgressMs >= (Started || UseWeb ? 15_000 : 30_000);
}
