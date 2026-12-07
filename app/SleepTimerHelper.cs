namespace Sonor;

public enum SleepTimerMode
{
    Off,
    Countdown,
    EndOfTrack
}

/// Pure, unit-testable sleep timer state helper (15/30/45/60 min countdown or end-of-current-track).
public sealed class SleepTimerState
{
    public SleepTimerMode Mode { get; private set; } = SleepTimerMode.Off;
    public DateTime? EndsAtUtc { get; private set; }
    public bool IsActive => Mode != SleepTimerMode.Off;

    public void StartMinutes(int minutes, DateTime nowUtc)
    {
        if (minutes <= 0)
        {
            Cancel();
            return;
        }
        Mode = SleepTimerMode.Countdown;
        EndsAtUtc = nowUtc.AddMinutes(minutes);
    }

    public void StartEndOfTrack()
    {
        Mode = SleepTimerMode.EndOfTrack;
        EndsAtUtc = null;
    }

    public void Cancel()
    {
        Mode = SleepTimerMode.Off;
        EndsAtUtc = null;
    }

    public TimeSpan GetRemaining(DateTime nowUtc)
    {
        if (Mode != SleepTimerMode.Countdown || EndsAtUtc is null)
            return TimeSpan.Zero;
        var rem = EndsAtUtc.Value - nowUtc;
        return rem > TimeSpan.Zero ? rem : TimeSpan.Zero;
    }

    public bool IsExpired(DateTime nowUtc) =>
        Mode == SleepTimerMode.Countdown && EndsAtUtc is not null && nowUtc >= EndsAtUtc.Value;

    public static string FormatBadge(TimeSpan remaining)
    {
        if (remaining.TotalSeconds <= 0) return "0:00";
        int totalSecs = (int)Math.Ceiling(remaining.TotalSeconds);
        int hours = totalSecs / 3600;
        int mins = (totalSecs % 3600) / 60;
        int secs = totalSecs % 60;
        return hours > 0
            ? $"{hours}:{mins:D2}:{secs:D2}"
            : $"{mins}:{secs:D2}";
    }
}
