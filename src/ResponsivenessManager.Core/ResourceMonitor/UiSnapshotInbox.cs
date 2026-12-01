namespace ResponsivenessManager.Core.ResourceMonitor;

/// <summary>Bounded, ordered handoff. At most one dispatcher callback is outstanding.</summary>
public sealed class UiSnapshotInbox(int capacity)
{
    public sealed record Loss(long Count, long FirstMilliseconds, DateTime FirstTime, long LastMilliseconds, DateTime LastTime);
    public sealed record Batch(IReadOnlyList<MonitorSnapshot> Snapshots, Loss? Overflow, long SchedulingFailures);

    private readonly object gate = new();
    private readonly Queue<MonitorSnapshot> pending = new();
    private readonly int limit = capacity > 0 ? capacity : throw new ArgumentOutOfRangeException(nameof(capacity));
    private bool scheduled, closed;
    private Loss? overflow;
    private long schedulingFailures;

    /// <returns>True only when the caller must schedule the dispatcher drain.</returns>
    public bool Post(MonitorSnapshot snapshot)
    {
        lock (gate)
        {
            if (closed) return false;
            if (pending.Count == limit)
            {
                var dropped = pending.Dequeue();
                overflow = overflow is null
                    ? new Loss(1, dropped.MonotonicMilliseconds, dropped.Time, dropped.MonotonicMilliseconds, dropped.Time)
                    : overflow with { Count = checked(overflow.Count + 1), LastMilliseconds = dropped.MonotonicMilliseconds, LastTime = dropped.Time };
            }
            pending.Enqueue(snapshot);
            if (scheduled) return false;
            scheduled = true;
            return true;
        }
    }

    /// <summary>Attempt scheduling while holding the scheduling token. On failure, a later publish can retry.</summary>
    public bool TrySchedule(Func<bool> enqueue, out Exception? error)
    {
        error = null;
        try { if (enqueue()) return true; }
        catch (Exception exception) { error = exception; }
        lock (gate)
        {
            if (!closed)
            {
                scheduled = false;
                schedulingFailures++;
            }
        }
        return false;
    }

    public Batch Take(int maximum)
    {
        if (maximum <= 0) throw new ArgumentOutOfRangeException(nameof(maximum));
        lock (gate)
        {
            var count = Math.Min(maximum, pending.Count);
            var items = new MonitorSnapshot[count];
            for (var i = 0; i < count; i++) items[i] = pending.Dequeue();
            var loss = overflow;
            overflow = null;
            var failures = schedulingFailures;
            schedulingFailures = 0;
            return new Batch(items, loss, failures);
        }
    }

    /// <summary>After a drain, retain the scheduling token if more work remains.</summary>
    public bool Finish()
    {
        lock (gate)
        {
            if (closed) return false;
            if (pending.Count != 0 || overflow is not null) return true;
            scheduled = false;
            return false;
        }
    }

    public void Close()
    {
        lock (gate)
        {
            closed = true;
            pending.Clear();
            overflow = null;
            schedulingFailures = 0;
            scheduled = false;
        }
    }
}
