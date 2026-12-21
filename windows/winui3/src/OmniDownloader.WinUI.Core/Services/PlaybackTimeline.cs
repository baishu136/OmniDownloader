namespace OmniDownloader.WinUI.Core.Services;

/// <summary>UI-side timeline. Pending seeks replace each other until the next decoder update.</summary>
public sealed class PlaybackTimeline
{
    public double Position { get; private set; }
    public double Duration { get; private set; }
    public bool Dragging { get; set; }
    public bool Pending { get; private set; }
    private long? sentAt;

    public void Reset()
    {
        Position = Duration = 0;
        Pending = Dragging = false;
        sentAt = null;
    }

    public void SetDuration(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0) return;
        Duration = seconds;
        Position = Math.Min(Position, seconds);
    }

    public bool Seek(double target)
    {
        if (Duration <= 0 || !double.IsFinite(target)) return false;
        Position = Math.Clamp(target, 0, Duration);
        Pending = true;
        return true;
    }

    public bool TryCommit(long now, out double target)
    {
        target = Position;
        if (!Pending) return false;
        Pending = false;
        sentAt = now;
        return true;
    }

    public bool IsSeeking(long now) => Dragging || Pending || (sentAt is long sent && now - sent < 900);

    public bool Report(double seconds, long now)
    {
        if (Dragging || Pending || !double.IsFinite(seconds) || seconds < 0 || Duration <= 0) return false;
        // Ignore old frames queued before a seek. Bound the wait for imprecise or failed seeks.
        if (IsSeeking(now) && Math.Abs(seconds - Position) > .5) return false;
        sentAt = null;
        Position = Math.Min(seconds, Duration);
        return true;
    }
}
