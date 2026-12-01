namespace ResponsivenessManager.Core.Collectors;

/// <summary>Time threads spent ready to run but not yet on a core, for one process or the whole machine.</summary>
public sealed class ReadyWaitStats
{
    /// <summary>Upper bounds in ms of <see cref="Buckets"/>; the last bucket is open-ended.</summary>
    public static readonly double[] BucketLimitsMs = Enumerable.Range(1, 40)
        .Select(index => index / 20.0).Concat([4d, 8d, 16d]).ToArray();
    public long Count { get; set; }
    public double TotalMs { get; set; }
    public double LongestMs { get; set; }
    public long[] Buckets { get; } = new long[BucketLimitsMs.Length + 1];

    public void Add(double waitMs)
    {
        Count++;
        TotalMs += waitMs;
        if (waitMs > LongestMs) LongestMs = waitMs;
        var bucket = Array.BinarySearch(BucketLimitsMs, waitMs);
        bucket = bucket >= 0 ? bucket + 1 : ~bucket;
        Buckets[bucket]++;
    }

    internal ReadyWaitStats Copy()
    {
        var copy = new ReadyWaitStats { Count = Count, TotalMs = TotalMs, LongestMs = LongestMs };
        Array.Copy(Buckets, copy.Buckets, Buckets.Length);
        return copy;
    }

    public long CountAtLeast(double milliseconds)
    {
        var first = Array.FindIndex(BucketLimitsMs, limit => limit >= milliseconds);
        if (first < 0) return Buckets[^1];
        long total = 0;
        for (var index = first + 1; index < Buckets.Length; index++) total += Buckets[index];
        return total;
    }

    /// <summary>Upper bucket bound containing the given percentile, or <see cref="LongestMs"/> for the open bucket.</summary>
    public double? PercentileMs(double percentile)
    {
        if (Count == 0) return null;
        var rank = (long)Math.Ceiling(Count * percentile / 100);
        long seen = 0;
        for (var index = 0; index < Buckets.Length; index++)
        {
            seen += Buckets[index];
            if (seen >= rank) return index < BucketLimitsMs.Length ? Math.Min(BucketLimitsMs[index], LongestMs) : LongestMs;
        }
        return LongestMs;
    }
}

/// <summary>
/// Pairs a thread becoming ready (woken or preempted) with its next switch onto a core.
/// Owned by the kernel consumer thread; not thread-safe.
/// </summary>
public sealed class ReadyWaitTracker
{
    private const int MaximumPending = 200_000;
    // Longer than this means a lost event, not a real wait.
    private static readonly long StaleTicks = TimeSpan.FromSeconds(5).Ticks;
    private readonly Dictionary<int, long> readySince = new(4096);

    public int Pending => readySince.Count;

    public void Ready(int threadId, long ticks)
    {
        if (threadId <= 0) return;
        if (readySince.Count >= MaximumPending) readySince.Clear();
        readySince.TryAdd(threadId, ticks);
    }

    /// <summary>Returns the ready-to-running wait in ms, or null when the ready transition was not observed.</summary>
    public double? SwitchIn(int threadId, long ticks)
    {
        if (!readySince.Remove(threadId, out var since)) return null;
        var elapsed = ticks - since;
        return elapsed < 0 || elapsed > StaleTicks ? null : elapsed / (double)TimeSpan.TicksPerMillisecond;
    }

    /// <summary>
    /// A thread leaving a core was running, so any pending ready time belongs to a switch-in that was lost.
    /// Discarding it keeps lost events from inflating the next wait.
    /// </summary>
    public void SwitchOut(int threadId, bool stillReady, long ticks)
    {
        if (threadId <= 0) return;
        readySince.Remove(threadId);
        if (stillReady) Ready(threadId, ticks);
    }

    public void Forget(int threadId) => readySince.Remove(threadId);

    internal void Clear() => readySince.Clear();
}

internal sealed record ReadyWaitFrame(ReadyWaitStats Machine, Dictionary<int, ReadyWaitStats> Processes, long EndTicks = 0);

/// <summary>Ready waits grouped by switch-in event time, not ETW delivery time.</summary>
internal sealed class ReadyWaitCapture(long started)
{
    private const long Second = TimeSpan.TicksPerSecond;
    private readonly object gate = new();
    private readonly SortedDictionary<long, ReadyWaitFrame> bins = [];
    private long since = started;
    private long watermark;
    private long generation;

    public long Generation => Interlocked.Read(ref generation);

    // Called by the single ETW consumer after handling the switch.
    public void Observe(long time, long? expectedGeneration = null)
    {
        lock (gate)
        {
            if (expectedGeneration is { } expected && expected != generation) return;
            watermark = Math.Max(watermark, time);
        }
    }

    public void Add(int processId, long time, double waitMs, long? expectedGeneration = null)
    {
        lock (gate)
        {
            if (time < since || (expectedGeneration is { } expected && expected != generation)) return;
            var second = time / Second;
            if (!bins.TryGetValue(second, out var frame))
                bins[second] = frame = new(new ReadyWaitStats(), new Dictionary<int, ReadyWaitStats>());
            if (!frame.Processes.TryGetValue(processId, out var stats))
                frame.Processes[processId] = stats = new ReadyWaitStats();
            stats.Add(waitMs);
            frame.Machine.Add(waitMs);
            while (bins.Count > 10) bins.Remove(bins.First().Key);
        }
    }

    public ReadyWaitFrame? Snapshot(long now)
    {
        lock (gate)
        {
            var end = Math.Min((now - 2 * Second) / Second * Second, watermark / Second * Second);
            if (end - Second < since || now - end > 5 * Second ||
                !bins.TryGetValue(end / Second - 1, out var frame)) return null;
            return new(frame.Machine.Copy(), frame.Processes.ToDictionary(pair => pair.Key, pair => pair.Value.Copy()), end);
        }
    }

    public void Reset(long now)
    {
        lock (gate)
        {
            bins.Clear();
            since = now;
            watermark = 0;
            Interlocked.Increment(ref generation);
        }
    }
}

/// <summary>Machine-wide ready-to-running waits over one sample window.</summary>
public sealed record CpuWaitSummary(double P99Ms, double LongestMs, long Waits, long WaitsOver4Ms,
    int WorstProcessId, string? WorstProcess, double WorstProcessP99Ms)
{
    /// <summary>A process needs this many waits before its p99 means more than one lucky or unlucky wake-up.</summary>
    public const int MinimumWaitsToRank = 10;

    public static CpuWaitSummary? From(ReadyWaitStats machine, IReadOnlyDictionary<int, ReadyWaitStats> byProcess,
        double elapsedSeconds, Func<int, string?> name)
    {
        if (elapsedSeconds <= 0 || !double.IsFinite(elapsedSeconds) || machine.PercentileMs(99) is not { } p99) return null;
        var worst = byProcess.Where(pair => pair.Key > 0 && pair.Value.Count >= MinimumWaitsToRank)
            .Select(pair => (Id: pair.Key, P99: pair.Value.PercentileMs(99) ?? 0))
            .DefaultIfEmpty()
            .MaxBy(item => item.P99);
        return new(p99, machine.LongestMs, machine.Count, machine.CountAtLeast(4),
            worst.Id, worst.Id > 0 ? name(worst.Id) : null, worst.P99);
    }
}
