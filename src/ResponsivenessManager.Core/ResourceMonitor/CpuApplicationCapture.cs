using System.Runtime.InteropServices;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Hardware;
using ResponsivenessManager.Core.Recording;

namespace ResponsivenessManager.Core.ResourceMonitor;

public sealed record CpuApplicationFrame(ProcessIdentity Root, long Milliseconds, int ProcessCount,
    IReadOnlyDictionary<CpuLogicalProcessorId, double?> Processors, string? Status)
{
    /// <summary>Selected share of all attributed CPU time in the second; independent of per-CPU gaps.</summary>
    public double? Total { get; init; }
}

/// <summary>One selected app family's scheduler residency, using the existing context-switch stream.</summary>
public sealed class CpuApplicationCapture(ProcessIdentity root, IReadOnlyList<CpuLogicalProcessorId> processors, long started)
{
    private const long Second = TimeSpan.TicksPerSecond;
    // Values average only attributed time; a second with less than half attributed stays unknown.
    private const long MinimumKnown = Second / 2;
    private readonly object gate = new();
    private readonly Dictionary<int, Context> contexts = [];
    private readonly Dictionary<int, List<Member>> members = [];
    private readonly Dictionary<int, List<ThreadLife>> threads = [];
    private sealed class ThreadLife(int process, long birth)
    {
        public int Process { get; } = process;
        public long Birth { get; } = birth;
        public long End { get; set; } = long.MaxValue;
    }
    private readonly SortedDictionary<long, Bin> bins = [];
    private long since = started, watermark, fileWatermark, lastEnd;
    private sealed record Context(int Process, int Thread, long FileTime, long Through);
    private sealed class Member(long birth, long nativeBirth)
    {
        public long Birth { get; } = birth;
        public long NativeBirth { get; set; } = nativeBirth;
        public long End { get; set; } = long.MaxValue;
    }
    private sealed class Bin(int count)
    {
        public long[] Covered { get; } = new long[count];
        public long[] Selected { get; } = new long[count];
        public long[] Unknown { get; } = new long[count];
        public bool[] Invalid { get; } = new bool[count];
    }
    public ProcessIdentity Root { get; } = root;

    public void Observe(IReadOnlyList<ProcessSample> processes)
    {
        lock (gate)
            foreach (var process in CpuProcessUsage.Family(Root, processes))
            {
                if (!members.TryGetValue(process.ProcessId, out var lives)) members[process.ProcessId] = lives = [];
                var live = lives.LastOrDefault(member => member.End == long.MaxValue);
                if (live is null)
                {
                    if (!lives.Any(member => member.NativeBirth == process.CreateTime))
                        lives.Add(new(process.CreateTime, process.CreateTime));
                }
                else if (live.NativeBirth == 0) live.NativeBirth = process.CreateTime;
                else if (live.NativeBirth != process.CreateTime)
                {
                    // A missed lifecycle cannot establish which side of a reuse owns recent intervals.
                    Reset(Math.Max(since, watermark));
                    live.End = process.CreateTime;
                    lives.Add(new(process.CreateTime, process.CreateTime));
                }
            }
    }

    public void ProcessStarted(int process, int parent, long fileTime)
    {
        lock (gate)
        {
            if (members.TryGetValue(process, out var previous))
            {
                // A delayed start for a lifetime already verified by the native snapshot is not PID reuse.
                if (previous.Any(member => member.NativeBirth > 0 && member.NativeBirth <= fileTime &&
                    member.End == long.MaxValue) && process == Root.ProcessId) return;
                foreach (var member in previous.Where(member => member.Birth <= fileTime && member.End == long.MaxValue))
                    member.End = fileTime;
            }
            if (!Belongs(parent, fileTime)) return;
            if (!members.TryGetValue(process, out var lives)) members[process] = lives = [];
            lives.Add(new(fileTime, 0));
        }
    }

    /// <summary>Seeds thread owners from a native snapshot so switches whose ETW owner is unresolved can be attributed.</summary>
    public void ObserveThreads(IReadOnlyList<(int ThreadId, int ProcessId, long CreateTime)> snapshot)
    {
        lock (gate)
            foreach (var (thread, process, createTime) in snapshot)
            {
                if (thread == 0 || process <= 0) continue;
                if (!threads.TryGetValue(thread, out var lives)) threads[thread] = lives = [];
                var live = lives.LastOrDefault(life => life.End == long.MaxValue);
                if (live?.Process == process) continue;
                if (live is not null) live.End = Math.Max(live.Birth, createTime);
                lives.Add(new(process, createTime));
            }
    }

    public void ThreadStarted(int thread, int process, long fileTime)
    {
        if (thread == 0 || process < 0) return;
        lock (gate)
        {
            if (!threads.TryGetValue(thread, out var lives)) threads[thread] = lives = [];
            if (lives.LastOrDefault(life => life.End == long.MaxValue) is { } live)
            {
                // The snapshot may already hold this lifetime with its native creation time.
                if (live.Process == process) return;
                live.End = Math.Max(live.Birth, fileTime);
            }
            lives.Add(new(process, fileTime));
        }
    }

    public void ThreadStopped(int thread, long fileTime)
    {
        lock (gate)
            if (threads.TryGetValue(thread, out var lives))
                foreach (var life in lives.Where(life => life.Birth <= fileTime && life.End == long.MaxValue))
                    life.End = fileTime;
    }

    private int Owner(int thread, long fileTime)
    {
        if (!threads.TryGetValue(thread, out var lives)) return -1;
        var owners = lives.Where(life => life.Birth <= fileTime && fileTime < life.End).Select(life => life.Process).Distinct().ToArray();
        return owners.Length == 1 ? owners[0] : -1;
    }

    public void ProcessStopped(int process, long fileTime)
    {
        lock (gate)
            if (members.TryGetValue(process, out var lives))
                foreach (var member in lives.Where(member => member.Birth <= fileTime && member.End == long.MaxValue))
                    member.End = fileTime;
    }

    public void Switch(int processor, int oldThread, int process, int thread, long time, long fileTime)
    {
        lock (gate)
        {
            if (processor < 0 || processor >= processors.Count || time < since) return;
            watermark = Math.Max(watermark, time);
            fileWatermark = Math.Max(fileWatermark, fileTime);
            if (contexts.TryGetValue(processor, out var previous))
            {
                if (time < previous.Through)
                {
                    Invalidate(processor, time, previous.Through);
                    return;
                }
                Charge(processor, previous, time, previous.Thread != oldThread);
            }
            if (thread != 0 && process < 0) process = Owner(thread, fileTime);
            contexts[processor] = new(thread == 0 ? 0 : process, thread, fileTime, time);
            while (bins.Count > 10) bins.Remove(bins.First().Key);
        }
    }

    public CpuApplicationFrame? Snapshot(long now, string? unavailable = null, long? monotonicMilliseconds = null)
    {
        lock (gate)
        {
            if (unavailable is not null)
            {
                Reset(now);
                return new(Root, monotonicMilliseconds ?? now / TimeSpan.TicksPerMillisecond, 0,
                    processors.ToDictionary(id => id, _ => (double?)null), unavailable);
            }
            var end = (now - 2 * Second) / Second * Second;
            if (end <= lastEnd) return null;
            lastEnd = end;
            var covered = end > since && watermark >= end;
            if (covered)
                foreach (var (processor, context) in contexts.ToArray())
                    if (context.Through < end)
                    {
                        Charge(processor, context, end, false);
                        contexts[processor] = context with { Through = end };
                    }
            bins.TryGetValue(end / Second - 1, out var bin);
            var values = new Dictionary<CpuLogicalProcessorId, double?>();
            long totalSelected = 0, totalKnown = 0;
            for (var index = 0; index < processors.Count; index++)
            {
                double? value = null;
                if (covered && bin is not null && !bin.Invalid[index] && bin.Covered[index] == Second)
                {
                    var known = Second - bin.Unknown[index];
                    totalSelected += bin.Selected[index];
                    totalKnown += known;
                    if (known >= MinimumKnown) value = Math.Clamp(bin.Selected[index] / (double)known * 100, 0, 100);
                }
                values[processors[index]] = value;
            }
            var available = values.Count(pair => pair.Value.HasValue);
            var count = members.Count(pair => pair.Value.Any(member => member.End == long.MaxValue));
            Prune();
            var timestamp = (monotonicMilliseconds ?? now / TimeSpan.TicksPerMillisecond) -
                (now - end) / TimeSpan.TicksPerMillisecond;
            return new(Root, timestamp, count, values,
                available == values.Count ? null : $"App overlay: {available}/{values.Count} CPUs have enough attributed scheduler time.")
            {
                Total = processors.Count > 0 && totalKnown >= MinimumKnown * processors.Count
                    ? Math.Clamp(totalSelected / (double)totalKnown * 100, 0, 100) : null,
            };
        }
    }

    private bool Belongs(int process, long fileTime) => members.TryGetValue(process, out var lives) &&
        lives.Any(member => member.Birth <= fileTime && fileTime < member.End);

    private void Charge(int processor, Context context, long end, bool invalid)
    {
        var start = Math.Max(context.Through, Math.Max(since, watermark - 8 * Second));
        // A missed transition leaves this span's owner unknown, not the whole second.
        var unknown = invalid || context.Process < 0;
        var selected = !unknown && Belongs(context.Process, context.FileTime);
        while (start < end)
        {
            var second = start / Second;
            if (!bins.TryGetValue(second, out var bin)) bins[second] = bin = new(processors.Count);
            var next = Math.Min(end, (second + 1) * Second);
            bin.Covered[processor] += next - start;
            if (selected) bin.Selected[processor] += next - start;
            if (unknown) bin.Unknown[processor] += next - start;
            start = next;
        }
    }

    private void Invalidate(int processor, long start, long end)
    {
        for (var second = Math.Max(start, watermark - 8 * Second) / Second; second <= end / Second; second++)
        {
            if (!bins.TryGetValue(second, out var bin)) bins[second] = bin = new(processors.Count);
            bin.Invalid[processor] = true;
        }
    }

    private void Reset(long now)
    {
        contexts.Clear();
        bins.Clear();
        since = now;
    }

    private void Prune()
    {
        while (bins.Count > 10) bins.Remove(bins.First().Key);
        // Exited lifetimes stay long enough to classify delayed context switches.
        var oldestFileTime = fileWatermark - 10 * Second;
        foreach (var id in members.Keys.ToArray())
        {
            members[id].RemoveAll(member => member.End < oldestFileTime);
            if (members[id].Count == 0) members.Remove(id);
        }
        foreach (var id in threads.Keys.ToArray())
        {
            threads[id].RemoveAll(life => life.End < oldestFileTime);
            if (threads[id].Count == 0) threads.Remove(id);
        }
    }

    public static IReadOnlyList<CpuLogicalProcessorId> ProcessorMap()
    {
        if (GetActiveProcessorGroupCount() != 1)
            throw new InvalidOperationException("App overlay unavailable: ETW processor-index mapping is not verified across Windows processor groups.");
        var known = CpuTopologyReader.Read().Cores.SelectMany(core => core.Processors).Distinct()
            .OrderBy(id => id.Number).ToArray();
        var expected = Enumerable.Range(0, ProcessSampler.ActiveProcessorCount)
            .Select(index => new CpuLogicalProcessorId(0, checked((byte)index))).ToArray();
        if (!known.SequenceEqual(expected))
            throw new InvalidOperationException("App overlay unavailable: native processor identities do not establish the ETW CPU-index mapping.");
        return known;
    }

    [DllImport("kernel32.dll")]
    private static extern ushort GetActiveProcessorGroupCount();
}

public sealed class CpuApplicationHistory
{
    private readonly Queue<CpuApplicationFrame> frames = [];
    public CpuApplicationFrame? Latest { get; private set; }
    public void Clear() { frames.Clear(); Latest = null; }
    public void Add(CpuApplicationFrame frame)
    {
        if (Latest is { } previous && previous.Root != frame.Root) Clear();
        if (Latest is { } latest && frame.Milliseconds <= latest.Milliseconds) return;
        Latest = frame;
        frames.Enqueue(frame);
        while (frames.Count > 121 || frames.TryPeek(out var oldest) && frame.Milliseconds - oldest.Milliseconds > 60_000)
            frames.Dequeue();
    }
    public double? Current(CpuLogicalProcessorId? processor, long now) =>
        Latest is { } frame && now - frame.Milliseconds <= 5500 ? Value(frame, processor) : null;
    public IReadOnlyList<(long Timestamp, double? Value)> Values(CpuLogicalProcessorId? processor, long end) =>
        frames.Where(frame => frame.Milliseconds >= end - 60_000 && frame.Milliseconds <= end)
            .Select(frame => (frame.Milliseconds, Value(frame, processor))).ToArray();
    private static double? Value(CpuApplicationFrame frame, CpuLogicalProcessorId? processor)
    {
        if (processor is { } id) return frame.Processors.GetValueOrDefault(id);
        return frame.Total;
    }
}
