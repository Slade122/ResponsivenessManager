using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Improvements;

namespace ResponsivenessManager.Core.Analysis;

public enum CauseKind
{
    Driver,
    Paging,
    Disk,
    CpuSaturated,
    CpuContention,
    SchedulerDelay,
    AppSide,
    HiddenStall,
    GpuStateChange,
    GpuLimited,
    RenderBusy,
    RenderWaiting,
}

/// <summary>
/// Exact marks event-timed overlap, not a proven causal dependency. Context observations come from the
/// sample interval containing the frame and are weaker evidence.
/// </summary>
public sealed record HitchCause(CauseKind Kind, string Text, double Ms, bool Exact);

public sealed record KernelOverlapEvidence(KernelEventKind Kind, long StartTicks, long EndTicks,
    double OverlapMs, int ProcessId, string? DriverFile);

public sealed record HitchEvent(DateTime Time, int ProcessId, string ProcessName, double FrameMs, double TypicalMs, IReadOnlyList<HitchCause> Causes)
{
    public HitchCause Primary => Causes[0];
    public IReadOnlyList<KernelOverlapEvidence> KernelOverlaps { get; init; } = [];
    public int TotalKernelOverlaps { get; init; }
}

/// <summary>Sampled state the correlator can use for the interval a hitch happened in.</summary>
public sealed record SecondContext(long Ticks, double TargetBusiestThreadPercent, double MachineCpuPercent, string? TopOtherName, double TopOtherCpuPercent, double? WakeLatencyMs, bool GpuBound = false)
{
    public int? GpuAdapterIndex { get; init; }
    /// <summary>NVML clock limiters active at the end of the second (idle/app-clock bits excluded); null when none or unavailable.</summary>
    public IReadOnlyList<string>? GpuLimiters { get; init; }
    /// <summary>Target's longest ready→running wait for a core this second (kernel trace); null when unmeasured.</summary>
    public double? TargetCpuWaitLongestMs { get; init; }
    public int TargetProcessId { get; init; }

    /// <summary>Worst of each reading across the seconds a long frame spans.</summary>
    public static SecondContext? Merge(IReadOnlyList<SecondContext> seconds)
    {
        if (seconds.Count <= 1) return seconds.Count == 0 ? null : seconds[0];
        var topOther = seconds.MaxBy(second => second.TopOtherCpuPercent)!;
        var waits = seconds.Where(second => second.TargetCpuWaitLongestMs is not null).ToArray();
        var wakes = seconds.Where(second => second.WakeLatencyMs is not null).ToArray();
        var limiters = seconds.Where(second => second.GpuLimiters is not null).SelectMany(second => second.GpuLimiters!).Distinct().ToArray();
        return new SecondContext(seconds[^1].Ticks, seconds.Max(second => second.TargetBusiestThreadPercent),
            seconds.Max(second => second.MachineCpuPercent), topOther.TopOtherName, topOther.TopOtherCpuPercent,
            wakes.Length == 0 ? null : wakes.Max(second => second.WakeLatencyMs), seconds.All(second => second.GpuBound))
        {
            GpuAdapterIndex = seconds[^1].GpuAdapterIndex,
            GpuLimiters = limiters.Length == 0 ? null : limiters,
            TargetCpuWaitLongestMs = waits.Length == 0 ? null : waits.Max(second => second.TargetCpuWaitLongestMs),
            TargetProcessId = seconds[^1].TargetProcessId,
        };
    }
}

public static class HitchCorrelator
{
    public const int MaximumRetainedOverlaps = 8;
    public const double SaturatedThreadPercent = 95;
    public const double ContentionPercent = 90;
    public const double SchedulerDelayMs = 2;
    public const double TargetCpuWaitMs = 4;
    /// <summary>A GPU power-state change this long before a frame's start can still disturb it (clock reprogramming).</summary>
    public static readonly long GpuChangeLeadTicks = TimeSpan.FromMilliseconds(100).Ticks;

    public static HitchEvent Correlate(
        FrameHitch hitch,
        int processId,
        string processName,
        IReadOnlyList<TimedKernelEvent> events,
        Func<ulong, DriverInfo> resolveDriver,
        SecondContext? context,
        IReadOnlyList<CpuGap>? hiddenGaps = null,
        IReadOnlyList<Hardware.GpuStateChange>? gpuChanges = null)
    {
        var excessMs = Math.Max(0.1, hitch.FrameMs - hitch.TypicalMs);
        var significantMs = Math.Max(0.5, excessMs * 0.1);
        var causes = new List<HitchCause>();
        var overlaps = new List<KernelOverlapEvidence>(MaximumRetainedOverlaps);
        var totalOverlaps = 0;

        var drivers = new Dictionary<string, (DriverInfo Info, double Total, double Longest)>();
        double faultMs = 0, longestDiskMs = 0;
        var faultCount = 0;
        foreach (var item in events)
        {
            var overlapMs = (Math.Min(item.EndTicks, hitch.EndTicks) - Math.Max(item.StartTicks, hitch.StartTicks)) / (double)TimeSpan.TicksPerMillisecond;
            if (overlapMs <= 0)
            {
                continue;
            }

            var relevant = item.Kind is KernelEventKind.Dpc or KernelEventKind.Isr || item.ProcessId == processId;
            if (relevant)
            {
                totalOverlaps++;
                if (overlaps.Count < MaximumRetainedOverlaps || overlapMs > overlaps[^1].OverlapMs)
                {
                    overlaps.Add(new(item.Kind, item.StartTicks, item.EndTicks, overlapMs, item.ProcessId,
                        item.Kind is KernelEventKind.Dpc or KernelEventKind.Isr ? resolveDriver(item.Routine).FileName : null));
                    overlaps.Sort((left, right) => right.OverlapMs.CompareTo(left.OverlapMs));
                    if (overlaps.Count > MaximumRetainedOverlaps) overlaps.RemoveAt(overlaps.Count - 1);
                }
            }

            switch (item.Kind)
            {
                case KernelEventKind.Dpc or KernelEventKind.Isr:
                    var info = resolveDriver(item.Routine);
                    var current = drivers.GetValueOrDefault(info.FileName, (info, 0, 0));
                    drivers[info.FileName] = (info, current.Total + overlapMs, Math.Max(current.Longest, overlapMs));
                    break;
                case KernelEventKind.HardFault when item.ProcessId == processId:
                    faultCount++;
                    faultMs += overlapMs;
                    break;
                case KernelEventKind.DiskIo when item.ProcessId == processId:
                    longestDiskMs = Math.Max(longestDiskMs, overlapMs);
                    break;
            }
        }

        foreach (var (_, (info, total, longest)) in drivers)
        {
            if (total >= significantMs)
            {
                causes.Add(new HitchCause(CauseKind.Driver, $"{info.Description} ({info.FileName}) ran {total:0.0} ms of interrupt work, longest {longest:0.00} ms", total, true));
            }
        }

        if (faultCount > 0 && faultMs >= significantMs)
        {
            causes.Add(new HitchCause(CauseKind.Paging, $"{faultCount} hard page fault{(faultCount == 1 ? "" : "s")}, {faultMs:0.0} ms summed service overlap (intervals may overlap; not measured UI blocking)", Math.Min(faultMs, hitch.FrameMs), true));
        }

        if (longestDiskMs >= Math.Max(1, excessMs * 0.25))
        {
            causes.Add(new HitchCause(CauseKind.Disk, $"Disk I/O in flight for {longestDiskMs:0.0} ms", Math.Min(longestDiskMs, hitch.FrameMs) * 0.5, true));
        }

        if (hiddenGaps is { Count: > 0 })
        {
            var worst = hiddenGaps.MaxBy(gap => gap.DurationUs);
            causes.Add(new HitchCause(CauseKind.HiddenStall,
                $"CPU {worst.Cpu} froze for {worst.DurationUs:0} µs with no driver DPC/ISR (firmware SMI, hypervisor or higher-priority work)" +
                (hiddenGaps.Count > 1 ? $"; {hiddenGaps.Count} such freezes in this frame" : ""),
                hiddenGaps.Sum(gap => gap.DurationUs) / 1000, true));
        }

        if (gpuChanges is { Count: > 0 } &&
            gpuChanges.Where(change => change.Time.Ticks >= hitch.StartTicks - GpuChangeLeadTicks &&
                    change.Time.Ticks <= hitch.EndTicks)
                .OrderByDescending(change => change.Time)
                .FirstOrDefault() is { } change)
        {
            var lead = (hitch.StartTicks - change.Time.Ticks) / (double)TimeSpan.TicksPerMillisecond;
            var what = change.FromState != change.ToState
                ? $"GPU switched P{change.FromState?.ToString() ?? "?"} → P{change.ToState?.ToString() ?? "?"}"
                : $"GPU memory clock changed {change.FromMemoryClockMHz:0} → {change.ToMemoryClockMHz:0} MHz";
            causes.Add(new HitchCause(CauseKind.GpuStateChange,
                $"{what} {(lead > 0 ? $"{lead:0} ms before" : "during")} this frame; the driver reprograms clocks at each change", 0, false));
        }

        if (context is not null)
        {
            if (context.GpuLimiters is { Count: > 0 } limiters)
            {
                causes.Add(new HitchCause(CauseKind.GpuLimited, $"GPU clocks held back by {string.Join("/", limiters)} in this sample interval", 0, false));
            }

            if (context.TargetBusiestThreadPercent >= SaturatedThreadPercent && !context.GpuBound)
            {
                causes.Add(new HitchCause(CauseKind.CpuSaturated, $"Busiest thread at {context.TargetBusiestThreadPercent:0}%; concurrent activity, not a proven bottleneck", 0, false));
            }

            if (context.TargetCpuWaitLongestMs >= TargetCpuWaitMs)
            {
                var competitor = context.TopOtherName is null || context.TopOtherCpuPercent < 15 ? "" : $"; {context.TopOtherName} used {context.TopOtherCpuPercent:0}% CPU";
                causes.Add(new HitchCause(CauseKind.CpuContention,
                    $"{processName} waited up to {context.TargetCpuWaitLongestMs:0.0} ms for a free core{competitor}", 0, false));
            }
            else if (context.MachineCpuPercent >= ContentionPercent)
            {
                var other = context.TopOtherName is null ? "" : $"; {context.TopOtherName} using {context.TopOtherCpuPercent:0}%";
                causes.Add(new HitchCause(CauseKind.CpuContention, $"CPU {context.MachineCpuPercent:0}% busy{other}", 0, false));
            }

            if (context.TargetCpuWaitLongestMs is null && context.WakeLatencyMs >= SchedulerDelayMs)
            {
                causes.Add(new HitchCause(CauseKind.SchedulerDelay, $"The overlay timer probe woke {context.WakeLatencyMs:0.0} ms late; target-thread scheduling delay was not measured", 0, false));
            }
        }

        causes.Sort((left, right) => left.Exact != right.Exact ? right.Exact.CompareTo(left.Exact) : right.Ms.CompareTo(left.Ms));
        if (causes.Count == 0)
        {
            causes.Add(new HitchCause(CauseKind.AppSide, "No supported explanation in available evidence; application, GPU, unobserved system work and missing coverage remain possible", excessMs, false));
        }

        return new HitchEvent(new DateTime(hitch.EndTicks, DateTimeKind.Local), processId, processName, hitch.FrameMs, hitch.TypicalMs, causes)
        {
            KernelOverlaps = overlaps,
            TotalKernelOverlaps = totalOverlaps,
        };
    }

    public static string Describe(CauseKind kind) => kind switch
    {
        CauseKind.Driver => "driver interrupts",
        CauseKind.Paging => "page faults",
        CauseKind.Disk => "disk I/O",
        CauseKind.CpuSaturated => "a saturated CPU thread",
        CauseKind.CpuContention => "CPU contention",
        CauseKind.SchedulerDelay => "scheduling delay",
        CauseKind.HiddenStall => "hidden CPU freezes (no DPC/ISR)",
        CauseKind.GpuStateChange => "GPU power-state changes",
        CauseKind.GpuLimited => "GPU clock limits",
        CauseKind.RenderBusy => "app work on the render thread",
        CauseKind.RenderWaiting => "the render thread blocking",
        _ => "an unresolved slowdown",
    };

    /// <summary>
    /// Adds where the presenting thread's time went between the two Presents, from exact context-switch events.
    /// Incomplete or lossy windows add nothing.
    /// </summary>
    public static HitchEvent WithRenderThread(HitchEvent hitch, Recording.ResponseEventWindow window, bool eventsLost)
    {
        var durationTicks = window.End - window.Start;
        if (eventsLost || !window.Complete || durationTicks <= 0 || window.Scheduler.Where(interval => interval.State != SchedulerState.Unknown)
                .Sum(interval => Math.Min(interval.End, window.End) - Math.Max(interval.Start, window.Start)) < durationTicks * 0.95)
        {
            return hitch;
        }

        double State(SchedulerState state) => window.Scheduler.Where(interval => interval.State == state)
            .Sum(interval => Math.Max(0, Math.Min(interval.End, window.End) - Math.Max(interval.Start, window.Start))) / (double)TimeSpan.TicksPerMillisecond;
        var running = State(SchedulerState.Running);
        var ready = State(SchedulerState.Ready);
        var waiting = State(SchedulerState.Waiting);
        var excessMs = Math.Max(1, hitch.FrameMs - hitch.TypicalMs);
        var thread = window.Thread.ThreadId;
        HitchCause? cause = null;
        if (ready >= Math.Max(1, excessMs * 0.5))
        {
            cause = new HitchCause(CauseKind.CpuContention, $"Render thread {thread} was ready but not scheduled for {ready:0.0} ms", ready, true);
        }
        else if (running >= excessMs * 0.5)
        {
            cause = new HitchCause(CauseKind.RenderBusy, $"Render thread {thread} ran {running:0.0} ms of {hitch.FrameMs:0.0} ms; app work between frames", running, true);
        }
        else if (waiting >= excessMs * 0.5)
        {
            var reason = window.Scheduler.Where(interval => interval.State == SchedulerState.Waiting && interval.WaitReason is not null)
                .GroupBy(interval => interval.WaitReason!).MaxBy(group => group.Sum(interval => interval.End - interval.Start))?.Key;
            var io = window.Io.Count(request => request.End > window.Start && request.Start < window.End);
            var wake = window.WakeDependencies?.Where(dependency => dependency.Wake.Source is not null)
                .MaxBy(dependency => dependency.WaitEnd - dependency.WaitStart)?.Wake.Source;
            var text = $"Render thread {thread} blocked {waiting:0.0} ms" +
                (reason is null ? "" : $" ({WaitText(reason)})") +
                (io > 0 ? $"; {io} disk/page-fault request{(io == 1 ? "" : "s")} in flight" : "") +
                (wake is null ? "" : wake.Subject.ProcessId == window.Thread.Subject.ProcessId
                    ? $"; released by its own thread {wake.ThreadId}"
                    : $"; released by {wake.Subject.Name} thread {wake.ThreadId}");
            cause = new HitchCause(CauseKind.RenderWaiting, text, waiting, true);
        }

        if (cause is null)
        {
            return hitch;
        }

        var causes = hitch.Causes.Where(item => item.Kind != CauseKind.AppSide).Append(cause).ToList();
        causes.Sort((left, right) => left.Exact != right.Exact ? right.Exact.CompareTo(left.Exact) : right.Ms.CompareTo(left.Ms));
        return hitch with { Causes = causes };
    }

    /// <summary>KWAIT_REASON in plain words; RollingEventHistory records it as "Kernel wait reason N".</summary>
    internal static string WaitText(string reason)
    {
        var digits = reason.AsSpan(reason.LastIndexOf(' ') + 1);
        if (!int.TryParse(digits, out var code)) return reason;
        return code switch
        {
            0 or 7 or 26 => "kernel wait",
            2 or 9 or 18 or 19 => "paging",
            4 or 11 => "sleep/timer",
            5 or 12 => "suspended",
            6 or 13 => "event/handle wait",
            15 => "work queue",
            16 or 17 => "RPC/LPC",
            21 or 27 or 28 or 29 or 34 or 35 or 37 => "lock",
            _ => $"wait reason {code}",
        };
    }
}
