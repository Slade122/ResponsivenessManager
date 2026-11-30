namespace ResponsivenessManager.Core.Collectors;

/// <summary>Time threads spent ready to run but not yet on a core, for one process or the whole machine.</summary>
public sealed class ReadyWaitStats
{
    /// <summary>Upper bounds in ms of <see cref="Buckets"/>; the last bucket is open-ended.</summary>
    public static readonly double[] BucketLimitsMs = [0.05, 0.1, 0.25, 0.5, 1, 2, 4, 8, 16];
    public long Count { get; set; }
    public double TotalMs { get; set; }
    public double LongestMs { get; set; }
    public long[] Buckets { get; } = new long[BucketLimitsMs.Length + 1];

    public void Add(double waitMs)
    {
        Count++;
        TotalMs += waitMs;
        if (waitMs > LongestMs) LongestMs = waitMs;
        var bucket = 0;
        while (bucket < BucketLimitsMs.Length && waitMs >= BucketLimitsMs[bucket]) bucket++;
        Buckets[bucket]++;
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
