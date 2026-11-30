using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using ResponsivenessManager.Core.Improvements;
using ResponsivenessManager.Core.Recording;

namespace ResponsivenessManager.Core.Collectors;

/// <summary>Bounded pre-incident scheduler/I/O history. No filenames, payloads, stacks or lock names.</summary>
internal sealed class RollingEventHistory
{
    internal const int MaximumThreads = 64;
    internal const int MaximumEvents = 32_768;
    internal const long RetainTicks = 30 * TimeSpan.TicksPerSecond;
    private sealed class Tracked(EventThreadIdentity identity, long since)
    {
        public EventThreadIdentity Identity { get; } = identity;
        public long Since { get; } = since;
        public long Last { get; set; }
        public SchedulerState State { get; set; } = SchedulerState.Unknown;
        public string? WaitReason { get; set; }
        public int Processor { get; set; } = -1;
    }
    private readonly record struct Interval(EventThreadIdentity Thread, long Start, long End, SchedulerState State,
        string? WaitReason, int Processor, LoggedWake? Wake = null)
    {
        public LoggedThreadInterval ToLogged() => new(Start, End, State, WaitReason, Processor) { Wake = Wake };
    }
    private readonly record struct Io(EventThreadIdentity Thread, long Start, long End, bool HardFault);
    private readonly object gate = new();
    private readonly Dictionary<int, Tracked> threads = [];
    private readonly Queue<Interval> intervals = [];
    private readonly Queue<Io> io = [];
    private HashSet<int> selected = [];
    private long watermark;
    private long droppedThrough;
    public long Dropped { get; private set; }
    internal int RetainedCount { get { lock (gate) return intervals.Count + io.Count; } }
    internal long Watermark => Volatile.Read(ref watermark);

    public void Track(IReadOnlyList<EventThreadIdentity> identities, long now)
    {
        lock (gate)
        {
            var bounded = identities.DistinctBy(identity => identity.ThreadId).Take(MaximumThreads).ToArray();
            foreach (var id in threads.Keys.Where(id => !bounded.Any(identity => identity.ThreadId == id &&
                identity == threads[id].Identity)).ToArray())
                threads.Remove(id);
            foreach (var identity in bounded)
                if (!threads.ContainsKey(identity.ThreadId)) threads.Add(identity.ThreadId, new(identity, now));
            Volatile.Write(ref selected, threads.Keys.ToHashSet());
            Prune(now);
        }
    }

    public void EndThread(int threadId, long time)
    {
        if (!Volatile.Read(ref selected).Contains(threadId)) return;
        lock (gate)
        {
            if (!threads.TryGetValue(threadId, out var existing) || time < existing.Since) return;
            if (threads.Remove(threadId, out var thread) && thread.Last > 0 && time > thread.Last)
                Keep(new(thread.Identity, thread.Last, time, thread.State, thread.WaitReason, thread.Processor));
            Volatile.Write(ref selected, threads.Keys.ToHashSet());
        }
    }

    public void Switch(int oldThread, int newThread, long time, SchedulerState next, int reason, int processor)
    {
        // The kernel consumer is the sole writer; publish coverage even for unselected switches.
        Volatile.Write(ref watermark, time);
        var ids = Volatile.Read(ref selected);
        if (!ids.Contains(oldThread) && !ids.Contains(newThread)) return;
        lock (gate)
        {
            if (threads.TryGetValue(oldThread, out var old))
                Transition(old, time, next, next == SchedulerState.Waiting ? $"Kernel wait reason {reason}" : null,
                    processor, old.State is not (SchedulerState.Running or SchedulerState.Unknown));
            if (threads.TryGetValue(newThread, out var current))
                Transition(current, time, SchedulerState.Running, null, processor,
                    current.State is SchedulerState.Running or SchedulerState.Waiting);
        }
    }

    public bool IsSelected(int threadId) => Volatile.Read(ref selected).Contains(threadId);

    public void Ready(int threadId, long time, int sourceProcessId = -1, int sourceThreadId = 0, long eventFileTime = 0)
    {
        if (!Volatile.Read(ref selected).Contains(threadId)) return;
        lock (gate)
        {
            if (!threads.TryGetValue(threadId, out var thread) || time < thread.Since) return;
            if (thread.State is SchedulerState.Running or SchedulerState.Ready) return;
            var wake = thread.State == SchedulerState.Waiting && sourceThreadId > 0 && eventFileTime > 0
                ? new LoggedWake(time, eventFileTime, sourceProcessId, sourceThreadId, null) : null;
            Transition(thread, time, SchedulerState.Ready, null, -1, false, wake);
        }
    }

    public void AddIo(int threadId, long start, long end, bool hardFault)
    {
        if (!Volatile.Read(ref selected).Contains(threadId)) return;
        lock (gate)
        {
            if (!threads.TryGetValue(threadId, out var thread) || start < thread.Since || end <= start) return;
            io.Enqueue(new(thread.Identity, start, end, hardFault));
            while (io.Count > MaximumEvents / 4)
            {
                droppedThrough = Math.Max(droppedThrough, io.Dequeue().End);
                Dropped++;
            }
        }
    }

    public EventThreadIdentity? Identity(int threadId)
    {
        lock (gate) return threads.GetValueOrDefault(threadId)?.Identity;
    }

    public IReadOnlyList<LoggedWake> RecentWakers(ProcessIdentity subject, long now,
        IReadOnlyList<(int ThreadId, long Start, long End)> windows)
    {
        lock (gate) return intervals.Where(item => item.Thread.Subject == subject &&
                item.End >= now - TimeSpan.TicksPerSecond * 5 && item.Wake is not null)
            .Select(item => (Wake: item.Wake!, Overlap: windows.Where(window =>
                    window.ThreadId == item.Thread.ThreadId && item.Wake!.Timestamp <= window.End &&
                    item.End > window.Start && item.Start < window.End)
                .Select(window => Math.Min(window.End, item.End) - Math.Max(window.Start, item.Start))
                .DefaultIfEmpty(0).Max()))
            .Where(item => item.Overlap > 0).OrderByDescending(item => item.Overlap)
            .Select(item => item.Wake).DistinctBy(wake => (wake.ProcessId, wake.ThreadId))
            .Take(8).ToArray();
    }

    public ResponseEventWindow Capture(EventThreadIdentity identity, ResponseWindowKind kind, long start, long end,
        bool answered, UiProbeIdentity? uiProbe, long lost, int intervalBudget = EventLogEvidence.MaximumIntervals,
        IReadOnlyList<EventThreadIdentity>? verifiedSources = null, int wakeBudget = EventLogEvidence.MaximumWakeContexts,
        int wakeDependencyBudget = EventLogEvidence.MaximumWakeDependencies)
    {
        lock (gate)
        {
            var matching = intervals.Where(item => item.End > start && item.Start < end && item.Thread == identity)
                .Select(item => item.ToLogged()).ToList();
            if (threads.TryGetValue(identity.ThreadId, out var thread) && thread.Identity == identity &&
                thread.Last > 0 && thread.Last < end)
                matching.Add(new(thread.Last, end, thread.State, thread.WaitReason, thread.Processor));
            LoggedWake? Resolve(LoggedWake? wake)
            {
                if (wake is null || wake.Timestamp > end) return null;
                var source = verifiedSources?.FirstOrDefault(source => source.ThreadId == wake.ThreadId &&
                    source.Subject.ProcessId == wake.ProcessId && source.ThreadCreated <= wake.EventFileTime);
                return wake with { Source = source };
            }
            var scheduler = matching.Select(item => item with { Start = Math.Max(start, item.Start), End = Math.Min(end, item.End),
                    Wake = Resolve(item.Wake) })
                .Where(item => item.End > item.Start).OrderBy(item => item.Start).ToArray();
            var requests = io.Where(item => item.End > start && item.Start < end && item.Thread == identity)
                .Select(item => new LoggedIoInterval(Math.Max(start, item.Start), Math.Min(end, item.End), item.HardFault)).ToArray();
            var covered = scheduler.Where(item => item.State != SchedulerState.Unknown).Sum(item => item.End - item.Start);
            var complete = answered && lost == 0 && start > droppedThrough && Volatile.Read(ref watermark) >= end &&
                scheduler.Length <= intervalBudget && requests.Length <= EventLogEvidence.MaximumIo &&
                covered >= (end - start) * 0.95;
            var coverage = !answered ? "The UI check did not answer; this is not an exact response duration." :
                lost > 0 ? "Kernel events were lost." :
                start <= droppedThrough ? "The event ring filled during this response window." :
                Volatile.Read(ref watermark) < end ? "Kernel delivery has not reached this response window." :
                scheduler.Length > intervalBudget || requests.Length > EventLogEvidence.MaximumIo
                    ? "The retained response-window event budget was exceeded." :
                covered < (end - start) * 0.95 ? "Thread tracking or scheduler transitions did not cover at least 95% of this response." :
                "At least 95% of this measured response has scheduler-state coverage; no kernel loss reported.";
            var retained = scheduler.Take(intervalBudget).ToArray();
            var wakes = retained.Where(item => item.Wake is not null)
                .OrderByDescending(item => item.End - item.Start).Take(wakeBudget).ToHashSet();
            var omittedWakes = retained.Count(item => item.Wake is not null) - wakes.Count;
            retained = retained.Select(item => item.Wake is not null && !wakes.Contains(item)
                ? item with { Wake = null } : item).ToArray();
            var dependencyBudget = intervalBudget - retained.Length;
            var dependencies = retained.Where(item => item.Wake?.Source is not null &&
                    item.Wake.Timestamp == item.End && item.Wake.Source != identity)
                .OrderByDescending(item => item.End - item.Start).Take(wakeDependencyBudget)
                .Select(wait =>
                {
                    var source = wait.Wake!.Source!;
                    var sourceIntervals = intervals.Where(item => item.Start < wait.End && item.End > wait.Start &&
                            item.Thread == source)
                        .Select(item => new LoggedThreadInterval(Math.Max(wait.Start, item.Start),
                            Math.Min(wait.End, item.End), item.State, item.WaitReason, item.Processor)).ToList();
                    if (threads.TryGetValue(source.ThreadId, out var current) && current.Identity == source &&
                        current.Last > 0 && current.Last < wait.End)
                        sourceIntervals.Add(new(Math.Max(wait.Start, current.Last), wait.End, current.State, current.WaitReason, current.Processor));
                    var ordered = sourceIntervals.OrderBy(item => item.Start).ToArray();
                    var budget = Math.Min(EventLogEvidence.MaximumDependencyIntervals, dependencyBudget);
                    var sourceCovered = lost == 0 && wait.Start > droppedThrough && ordered.Length <= budget &&
                        ordered.Where(item => item.State != SchedulerState.Unknown).Sum(item => item.End - item.Start) >=
                        (wait.End - wait.Start) * 0.95;
                    var sourceRetained = ordered.Take(budget).ToArray();
                    dependencyBudget -= sourceRetained.Length;
                    return new LoggedWakeDependency(wait.Wake, wait.Start, wait.End, sourceCovered, sourceRetained);
                }).ToArray();
            return new(identity, kind, start, end, answered, uiProbe, complete, coverage,
                retained, requests.Take(EventLogEvidence.MaximumIo).ToArray())
                { WakeDependencies = dependencies, OmittedWakeContexts = omittedWakes };
        }
    }

    private void Transition(Tracked thread, long time, SchedulerState state, string? reason, int processor, bool discontinuity,
        LoggedWake? wake = null)
    {
        if (time < thread.Since) return;
        if (time < thread.Last)
        {
            // Overlapping/out-of-order intervals must not become an exact delay breakdown.
            droppedThrough = Math.Max(droppedThrough, thread.Last);
            Dropped++;
            return;
        }
        if (thread.Last > 0 && time > thread.Last)
            Keep(new(thread.Identity, thread.Last, time, discontinuity ? SchedulerState.Unknown : thread.State,
                discontinuity ? null : thread.WaitReason, thread.Processor,
                !discontinuity && thread.State == SchedulerState.Waiting ? wake : null));
        thread.Last = time;
        thread.State = state;
        thread.WaitReason = state == SchedulerState.Waiting ? reason : null;
        thread.Processor = processor;
    }

    private void Keep(Interval interval)
    {
        intervals.Enqueue(interval);
        while (intervals.Count > MaximumEvents * 3 / 4)
        {
            droppedThrough = Math.Max(droppedThrough, intervals.Dequeue().End);
            Dropped++;
        }
    }

    private void Prune(long now)
    {
        while (intervals.Count > 0 && intervals.Peek().End < now - RetainTicks) intervals.Dequeue();
        while (io.Count > 0 && io.Peek().End < now - RetainTicks) io.Dequeue();
    }

    public static EventThreadIdentity? Verify(ProcessIdentity subject, int threadId)
    {
        if (subject.CreateTime <= 0 || threadId <= 0) return null;
        using var thread = OpenThread(0x0800, false, (uint)threadId);
        if (thread.IsInvalid || GetProcessIdOfThread(thread) != subject.ProcessId ||
            !GetThreadTimes(thread, out var created, out var exited, out _, out _) || exited != 0 || created < subject.CreateTime)
            return null;
        try
        {
            using var process = Process.GetProcessById(subject.ProcessId);
            return !process.HasExited && process.StartTime.ToFileTime() == subject.CreateTime
                ? new(subject, threadId, created) : null;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Trace.WriteLine($"Event history thread verification unavailable for PID {subject.ProcessId}, thread {threadId}: {exception.Message}");
            return null;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeWaitHandle OpenThread(uint access, bool inherit, uint threadId);
    [DllImport("kernel32.dll")]
    private static extern int GetProcessIdOfThread(SafeWaitHandle thread);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetThreadTimes(SafeWaitHandle thread, out long created, out long exited, out long kernel, out long user);
}
