namespace ResponsivenessManager.Core.ResourceMonitor;

/// <summary>Classifies ordered samples by their sample time, not by delayed UI delivery time.</summary>
public sealed class SnapshotPauseTimeline
{
    private const int MaximumTransitions = 512;
    private readonly Queue<(long Time, bool Paused)> changes = new();
    private bool previous;
    private long watermark = long.MinValue;
    private long unknownThrough = long.MinValue;

    public void Change(long milliseconds, bool paused)
    {
        changes.Enqueue((milliseconds, paused));
        if (changes.Count > MaximumTransitions)
        {
            var dropped = changes.Dequeue();
            previous = dropped.Paused;
            unknownThrough = dropped.Time;
        }
    }

    public bool TryClassify(long milliseconds, out bool paused)
    {
        paused = previous;
        if (milliseconds < watermark || milliseconds <= unknownThrough) return false;
        while (changes.TryPeek(out var change) && change.Time <= milliseconds)
        {
            previous = change.Paused;
            changes.Dequeue();
        }
        watermark = milliseconds;
        paused = previous;
        return true;
    }
}
