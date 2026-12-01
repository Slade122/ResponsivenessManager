namespace ResponsivenessManager.Core.Collectors;

/// <summary>Outcome of submitting an event to an <see cref="EventTimeBinner{TPayload, TWindow}"/>.</summary>
public enum EventTimeAddResult
{
    Accepted,
    Late,
    CapacityExceeded,
}

/// <summary>A completed, one-second event-time interval. Data keeps the caller's existing window format.</summary>
public sealed record EventTimeSnapshot<TWindow>(long StartTicks, long EndTicks, TWindow Data);

/// <summary>
/// Completed snapshots and delivery-quality diagnostics for one watermark advance. IsPartial means callers
/// must not treat this batch as a fully observed trace interval (late/capacity-rejected events, omitted windows,
/// or a trace-health reset occurred). The binner never revises an already emitted snapshot.
/// </summary>
public sealed record EventTimeAdvance<TWindow>(
    IReadOnlyList<EventTimeSnapshot<TWindow>> Snapshots,
    long LateEvents,
    long CapacityRejectedEvents,
    long OmittedWindows,
    bool TraceHealthReset)
{
    public bool IsPartial => LateEvents != 0 || CapacityRejectedEvents != 0 || OmittedWindows != 0 || TraceHealthReset;
}

/// <summary>Result of discarding uncompleted data at a trace-health boundary.</summary>
public sealed record EventTimeReset(long DroppedPendingWindows, long SkippedWindows);

/// <summary>
/// Deterministically bins monotonic event timestamps into fixed one-second windows. Events may arrive out of
/// order until their window is closed by the caller's event-time watermark. One instance represents one stream:
/// use independent instances/watermarks for kernel and minifilter streams.
///
/// The caller supplies its established window type and accumulation function, so existing KernelWindow formats
/// (RoutineStats, FilterRoutineStats and CoreInterruptMs) need not change. This type is intentionally not
/// internally synchronized; serialize calls for each stream.
/// </summary>
public sealed class EventTimeBinner<TPayload, TWindow>
{
    private readonly long ticksPerSecond;
    private readonly int maxPendingWindows;
    private readonly int maxSnapshotsPerAdvance;
    private readonly Func<TWindow> createWindow;
    private readonly Action<TWindow, long, TPayload> accumulate;
    private readonly Dictionary<long, TWindow> pending = [];
    private long nextWindowIndex;
    private long watermark;
    private long lateEvents;
    private long capacityRejectedEvents;
    private bool traceHealthReset;

    /// <param name="originTicks">Monotonic tick at which this stream's first one-second window begins.</param>
    /// <param name="ticksPerSecond">Monotonic clock frequency, such as Stopwatch.Frequency.</param>
    /// <param name="maxPendingWindows">Maximum distinct uncompleted windows retained in memory.</param>
    /// <param name="maxSnapshotsPerAdvance">Maximum snapshots returned by one watermark advance.</param>
    /// <param name="createWindow">Creates an empty output window, including for intervals with no events.</param>
    /// <param name="accumulate">Adds one payload and its original event timestamp to an output window.</param>
    public EventTimeBinner(
        long originTicks,
        long ticksPerSecond,
        int maxPendingWindows,
        int maxSnapshotsPerAdvance,
        Func<TWindow> createWindow,
        Action<TWindow, long, TPayload> accumulate)
    {
        if (ticksPerSecond <= 0) throw new ArgumentOutOfRangeException(nameof(ticksPerSecond));
        if (maxPendingWindows <= 0) throw new ArgumentOutOfRangeException(nameof(maxPendingWindows));
        if (maxSnapshotsPerAdvance <= 0) throw new ArgumentOutOfRangeException(nameof(maxSnapshotsPerAdvance));
        ArgumentNullException.ThrowIfNull(createWindow);
        ArgumentNullException.ThrowIfNull(accumulate);

        OriginTicks = originTicks;
        this.ticksPerSecond = ticksPerSecond;
        this.maxPendingWindows = maxPendingWindows;
        this.maxSnapshotsPerAdvance = maxSnapshotsPerAdvance;
        this.createWindow = createWindow;
        this.accumulate = accumulate;
        watermark = originTicks;
    }

    public long OriginTicks { get; }
    public long WatermarkTicks => watermark;
    public int PendingWindowCount => pending.Count;

    /// <summary>
    /// Adds an event using its monotonic event timestamp, not its callback/arrival time. An event in a window
    /// already closed by the watermark is rejected as late. Capacity failures are explicit and counted.
    /// </summary>
    public EventTimeAddResult Add(long eventTicks, TPayload payload)
    {
        if (eventTicks < OriginTicks)
        {
            lateEvents++;
            return EventTimeAddResult.Late;
        }

        var index = checked(eventTicks - OriginTicks) / ticksPerSecond;
        if (index < nextWindowIndex)
        {
            lateEvents++;
            return EventTimeAddResult.Late;
        }

        if (!pending.TryGetValue(index, out var window))
        {
            if (pending.Count >= maxPendingWindows)
            {
                capacityRejectedEvents++;
                return EventTimeAddResult.CapacityExceeded;
            }

            window = createWindow();
            pending.Add(index, window);
        }

        accumulate(window, eventTicks, payload);
        return EventTimeAddResult.Accepted;
    }

    /// <summary>
    /// Advances the event-time watermark and emits every now-complete one-second interval, including empty
    /// intervals. Watermarks cannot move backwards. If a jump spans more than the output bound, oldest completed
    /// intervals are omitted and explicitly counted; only the newest bounded set is returned.
    /// </summary>
    public EventTimeAdvance<TWindow> AdvanceWatermark(long watermarkTicks)
    {
        if (watermarkTicks < watermark)
            throw new ArgumentOutOfRangeException(nameof(watermarkTicks), "An event-time watermark cannot regress.");

        watermark = watermarkTicks;
        var lastCompleteIndex = checked(watermarkTicks - OriginTicks) / ticksPerSecond - 1;
        if (lastCompleteIndex < nextWindowIndex)
            return TakeDiagnostics([]);

        var completeCount = checked(lastCompleteIndex - nextWindowIndex + 1);
        var omitted = Math.Max(0, completeCount - maxSnapshotsPerAdvance);
        var firstReturnedIndex = checked(nextWindowIndex + omitted);
        var snapshots = new List<EventTimeSnapshot<TWindow>>((int)Math.Min(completeCount, maxSnapshotsPerAdvance));

        for (var index = firstReturnedIndex; index <= lastCompleteIndex; index++)
        {
            var start = WindowStart(index);
            var end = checked(start + ticksPerSecond);
            if (!pending.Remove(index, out var window))
                window = createWindow();
            snapshots.Add(new(start, end, window));
        }

        foreach (var index in pending.Keys.Where(index => index <= lastCompleteIndex).ToArray())
            pending.Remove(index);

        nextWindowIndex = checked(lastCompleteIndex + 1);
        var result = TakeDiagnostics(snapshots, omitted);
        return result;
    }

    /// <summary>
    /// Marks a trace-health discontinuity and discards buffered data. The window containing resetAtTicks is
    /// skipped unless the reset is exactly on its boundary; this avoids presenting a partly observed interval
    /// as complete. The next advance reports TraceHealthReset/IsPartial.
    /// </summary>
    public EventTimeReset ResetForTraceHealth(long resetAtTicks)
    {
        if (resetAtTicks < watermark)
            throw new ArgumentOutOfRangeException(nameof(resetAtTicks), "A trace reset cannot precede the watermark.");
        if (resetAtTicks < OriginTicks)
            throw new ArgumentOutOfRangeException(nameof(resetAtTicks));

        var droppedPending = pending.Count;
        pending.Clear();
        var elapsed = checked(resetAtTicks - OriginTicks);
        var targetIndex = elapsed / ticksPerSecond + (elapsed % ticksPerSecond == 0 ? 0 : 1);
        var skipped = Math.Max(0, targetIndex - nextWindowIndex);
        nextWindowIndex = Math.Max(nextWindowIndex, targetIndex);
        watermark = resetAtTicks;
        traceHealthReset = true;
        return new(droppedPending, skipped);
    }

    private long WindowStart(long index) => checked(OriginTicks + checked(index * ticksPerSecond));

    private EventTimeAdvance<TWindow> TakeDiagnostics(
        IReadOnlyList<EventTimeSnapshot<TWindow>> snapshots,
        long omittedWindows = 0)
    {
        var result = new EventTimeAdvance<TWindow>(
            snapshots,
            lateEvents,
            capacityRejectedEvents,
            omittedWindows,
            traceHealthReset);
        lateEvents = 0;
        capacityRejectedEvents = 0;
        traceHealthReset = false;
        return result;
    }
}
