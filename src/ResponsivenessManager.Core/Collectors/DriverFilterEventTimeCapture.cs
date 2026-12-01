namespace ResponsivenessManager.Core.Collectors;

/// <summary>Interrupt completion payload. WallEndTicks is DateTime ticks, not the monotonic event clock.</summary>
public readonly record struct InterruptCompletion(
    KernelEventKind Kind, ulong Routine, double DurationMs, int Cpu, int ProcessId, long WallEndTicks);

/// <summary>Minifilter completion payload. Post-operation ProcessId should normally be -1.</summary>
public readonly record struct FilterCompletion(ulong Routine, double DurationMs, int ProcessId, bool PostOperation = false);

public readonly record struct DriverFilterAddResult(EventTimeAddResult Delivery, bool RoutineLimitExceeded, bool CoreLimitExceeded)
{
    public bool IsPartial => Delivery != EventTimeAddResult.Accepted || RoutineLimitExceeded || CoreLimitExceeded;
}

/// <summary>The existing KernelWindow format, plus per-window cardinality loss diagnostics.</summary>
public sealed record DriverFilterSecond(
    long StartTicks, long EndTicks, KernelWindow Window, long RoutineLimitEvents, long CoreLimitEvents)
{
    public bool IsPartial => RoutineLimitEvents != 0 || CoreLimitEvents != 0;
}

/// <summary>
/// Batch diagnostics cover the period since the previous advance, not necessarily the returned seconds.
/// A later event can reveal that an already delivered second was incomplete; snapshots are never revised.
/// No diagnostic proves that ETW itself delivered every event.
/// </summary>
public sealed record DriverFilterAdvance(
    IReadOnlyList<DriverFilterSecond> Seconds, long LateEvents, long CapacityRejectedEvents,
    long OmittedWindows, bool TraceHealthReset, bool ProgressObserved)
{
    public bool IsPartial => LateEvents != 0 || CapacityRejectedEvents != 0 || OmittedWindows != 0 ||
                             TraceHealthReset || Seconds.Any(second => second.IsPartial);
}

/// <summary>
/// Independent interrupt and filter event-time captures. All methods require external serialization.
/// Timestamps are monotonic completion times in one clock domain; snapshots are [start,end).
/// Memory is bounded by the window and per-window key limits (apart from snapshots retained by the caller).
/// </summary>
public sealed class DriverFilterEventTimeCapture
{
    private sealed class Aggregate
    {
        public KernelWindow Window { get; } = new();
        public Dictionary<ulong, long> FilterLongestTicks { get; } = [];
        public long RoutineLimitEvents;
        public long CoreLimitEvents;
    }

    private readonly EventTimeBinner<InterruptCompletion, Aggregate> kernel;
    private readonly EventTimeBinner<FilterCompletion, Aggregate> filter;
    private readonly int maxRoutines;
    private readonly int maxCores;
    private bool routineOverflow;
    private bool coreOverflow;
    private long? filterProgress;

    public DriverFilterEventTimeCapture(long originTicks, long ticksPerSecond, int maxPendingWindows,
        int maxSnapshotsPerAdvance, int maxRoutinesPerWindow, int maxCoresPerWindow)
    {
        if (maxRoutinesPerWindow <= 0) throw new ArgumentOutOfRangeException(nameof(maxRoutinesPerWindow));
        if (maxCoresPerWindow <= 0) throw new ArgumentOutOfRangeException(nameof(maxCoresPerWindow));
        maxRoutines = maxRoutinesPerWindow;
        maxCores = maxCoresPerWindow;
        kernel = new(originTicks, ticksPerSecond, maxPendingWindows, maxSnapshotsPerAdvance, () => new(), AddInterrupt);
        filter = new(originTicks, ticksPerSecond, maxPendingWindows, maxSnapshotsPerAdvance, () => new(), AddFilter);
    }

    public long KernelWatermarkTicks => kernel.WatermarkTicks;
    public long FilterWatermarkTicks => filter.WatermarkTicks;
    public long? FilterProgressTicks => filterProgress;

    public DriverFilterAddResult AddInterrupt(long eventTicks, InterruptCompletion completion)
    {
        if (completion.Kind is not (KernelEventKind.Dpc or KernelEventKind.Isr))
            throw new ArgumentOutOfRangeException(nameof(completion));
        ValidateDuration(completion.DurationMs);
        if (completion.Cpu < 0) throw new ArgumentOutOfRangeException(nameof(completion));
        routineOverflow = coreOverflow = false;
        var result = kernel.Add(eventTicks, completion);
        return new(result, routineOverflow, coreOverflow);
    }

    public DriverFilterAddResult AddFilter(long eventTicks, FilterCompletion completion)
    {
        ValidateDuration(completion.DurationMs);
        routineOverflow = coreOverflow = false;
        var result = filter.Add(eventTicks, completion);
        return new(result, routineOverflow, false);
    }

    /// <summary>
    /// Advance only from independent evidence that the kernel stream progressed; a clock reading alone does
    /// not establish ETW delivery. The caller chooses any desired delay and handles trace-loss health.
    /// </summary>
    public DriverFilterAdvance AdvanceKernel(long watermarkTicks) => Convert(kernel.AdvanceWatermark(watermarkTicks), true, false);

    /// <summary>
    /// Record independent evidence of continuous filter-stream progress through the exclusive tick.
    /// Do not call merely because wall time passed or an unrelated kernel event arrived. A completion alone
    /// need not establish that the stream is caught up. Progress cannot regress within a healthy generation.
    /// </summary>
    public void ObserveFilterProgress(long exclusiveTicks)
    {
        if (exclusiveTicks < filter.WatermarkTicks || (filterProgress is long old && exclusiveTicks < old))
            throw new ArgumentOutOfRangeException(nameof(exclusiveTicks));
        filterProgress = exclusiveTicks;
    }

    /// <summary>
    /// Advances at most to independently observed filter progress. Before any such progress, emits no seconds,
    /// including no synthetic empty seconds. A caller must reset on loss, restart or gaps in progress evidence.
    /// </summary>
    public DriverFilterAdvance AdvanceFilter(long desiredWatermarkTicks)
    {
        if (desiredWatermarkTicks < filter.WatermarkTicks)
            throw new ArgumentOutOfRangeException(nameof(desiredWatermarkTicks));
        var effective = filterProgress is long progress ? Math.Min(desiredWatermarkTicks, progress) : filter.WatermarkTicks;
        return Convert(filter.AdvanceWatermark(effective), filterProgress.HasValue, true);
    }

    public EventTimeReset ResetKernel(long resetAtTicks) => kernel.ResetForTraceHealth(resetAtTicks);

    public EventTimeReset ResetFilter(long resetAtTicks)
    {
        var result = filter.ResetForTraceHealth(resetAtTicks);
        filterProgress = null;
        return result;
    }

    private void AddInterrupt(Aggregate aggregate, long eventTicks, InterruptCompletion completion)
    {
        var window = aggregate.Window;
        window.EventCount++;
        if (!window.Routines.TryGetValue(completion.Routine, out var stats))
        {
            if (window.Routines.Count == maxRoutines)
            {
                aggregate.RoutineLimitEvents++;
                routineOverflow = true;
            }
            else
                window.Routines.Add(completion.Routine, stats = new());
        }

        if (stats is not null)
        {
            if (completion.Kind == KernelEventKind.Dpc) stats.DpcCount++;
            else stats.IsrCount++;
            stats.TotalMs += completion.DurationMs;
            stats.Buckets[DurationBuckets.Of(completion.DurationMs)]++;
            // Equal durations prefer earlier wall time, then CPU and process for stable attribution.
            if (completion.DurationMs > stats.LongestMs ||
                (completion.DurationMs == stats.LongestMs && completion.DurationMs > 0 &&
                 (completion.WallEndTicks, completion.Cpu, completion.ProcessId)
                 .CompareTo((stats.LongestEndTicks, stats.LongestCpu, stats.LongestProcessId)) < 0))
            {
                stats.LongestMs = completion.DurationMs;
                stats.LongestEndTicks = completion.WallEndTicks;
                stats.LongestCpu = completion.Cpu;
                stats.LongestProcessId = completion.ProcessId;
            }
        }

        if (!window.CoreInterruptMs.ContainsKey(completion.Cpu) && window.CoreInterruptMs.Count == maxCores)
        {
            aggregate.CoreLimitEvents++;
            coreOverflow = true;
        }
        else
            window.CoreInterruptMs[completion.Cpu] = window.CoreInterruptMs.GetValueOrDefault(completion.Cpu) + completion.DurationMs;
    }

    private void AddFilter(Aggregate aggregate, long eventTicks, FilterCompletion completion)
    {
        var window = aggregate.Window;
        if (!window.FilterRoutines.TryGetValue(completion.Routine, out var stats))
        {
            if (window.FilterRoutines.Count == maxRoutines)
            {
                aggregate.RoutineLimitEvents++;
                routineOverflow = true;
                return;
            }
            window.FilterRoutines.Add(completion.Routine, stats = new());
        }

        stats.Count++;
        stats.TotalMs += completion.DurationMs;
        if (completion.PostOperation) stats.PostOperationMs += completion.DurationMs;
        if (completion.DurationMs >= 1) stats.SlowCount++;
        if (completion.DurationMs >= 10) stats.VerySlowCount++;
        if (completion.DurationMs > stats.LongestMs ||
            (completion.DurationMs == stats.LongestMs && completion.DurationMs > 0 &&
             (eventTicks, completion.ProcessId).CompareTo(
                 (aggregate.FilterLongestTicks[completion.Routine], stats.LongestProcessId)) < 0))
        {
            stats.LongestMs = completion.DurationMs;
            stats.LongestProcessId = completion.ProcessId;
            aggregate.FilterLongestTicks[completion.Routine] = eventTicks;
        }
    }

    private static DriverFilterAdvance Convert(EventTimeAdvance<Aggregate> batch, bool progressObserved, bool isFilter)
    {
        var seconds = batch.Snapshots.Select(snapshot =>
        {
            if (isFilter) snapshot.Data.Window.FilterElapsedSeconds = 1;
            else snapshot.Data.Window.ElapsedSeconds = 1;
            return new DriverFilterSecond(snapshot.StartTicks, snapshot.EndTicks, snapshot.Data.Window,
                snapshot.Data.RoutineLimitEvents, snapshot.Data.CoreLimitEvents);
        }).ToArray();
        return new(seconds, batch.LateEvents, batch.CapacityRejectedEvents, batch.OmittedWindows,
            batch.TraceHealthReset, progressObserved);
    }

    private static void ValidateDuration(double durationMs)
    {
        if (!double.IsFinite(durationMs) || durationMs < 0)
            throw new ArgumentOutOfRangeException(nameof(durationMs));
    }
}
