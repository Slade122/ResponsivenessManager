using ResponsivenessManager.Core.Collectors;

namespace ResponsivenessManager.Core.Analysis;

/// <summary>Probe-thread interruptions over the last minute and since start.</summary>
public sealed record CpuGapStats(
    int UnexplainedLastMinute,
    int ExplainedLastMinute,
    double WorstUnexplainedUsLastMinute,
    double ObservedMsLastMinute,
    long UnexplainedTotal,
    long GapsTotal,
    double WorstEverUs,
    DateTime? WorstEverTime,
    int WorstEverCpu,
    IReadOnlyDictionary<int, int> UnexplainedByCpuLastMinute)
{
    /// <summary>Probe exposure is ~1% of one core; scale to how often a fully watched core would see one.</summary>
    public double UnexplainedPerWatchedSecond => ObservedMsLastMinute > 0 ? UnexplainedLastMinute / (ObservedMsLastMinute / 1000) : 0;
}

/// <summary>
/// Classifies probe gaps once the kernel's DPC/ISR events for that time have arrived, then keeps
/// rolling and lifetime totals plus recent unexplained gaps for stall snapshots.
/// </summary>
public sealed class CpuGapTracker
{
    private static readonly long LagTicks = TimeSpan.FromSeconds(2).Ticks;
    private static readonly long MinuteTicks = TimeSpan.FromMinutes(1).Ticks;
    private static readonly long KeepTicks = TimeSpan.FromMinutes(10).Ticks;
    private readonly Queue<(long Ticks, int Explained, int Unexplained, double WorstUs, double ObservedMs, Dictionary<int, int> ByCpu)> minute = new();
    private readonly Queue<CpuGap> recentUnexplained = new();
    private long classifiedThroughTicks;
    private long unexplainedTotal;
    private long gapsTotal;
    private CpuGap? worstEver;

    /// <summary>Unexplained gaps classified by the most recent Update (they started ~2-3 s earlier).</summary>
    public IReadOnlyList<CpuGap> LatestUnexplained { get; private set; } = [];

    public CpuGapStats? Update(CpuGapProbe probe, Func<long, long, IReadOnlyList<TimedKernelEvent>> interrupts, long nowTicks)
    {
        LatestUnexplained = [];
        if (!probe.Running)
        {
            return null;
        }

        var end = nowTicks - LagTicks;
        if (classifiedThroughTicks == 0)
        {
            classifiedThroughTicks = end;
            return Stats(nowTicks);
        }

        if (end > classifiedThroughTicks)
        {
            var gaps = probe.GapsBetween(classifiedThroughTicks, end);
            IReadOnlyList<TimedKernelEvent> events = gaps.Count == 0 ? [] : interrupts(classifiedThroughTicks - TimeSpan.TicksPerMillisecond, end + TimeSpan.TicksPerMillisecond);
            var summary = CpuGapProbe.Classify(gaps, events);
            var unexplained = summary.WorstUnexplained;
            LatestUnexplained = unexplained;
            minute.Enqueue((end, summary.ExplainedByInterrupts, summary.Unexplained, summary.WorstUnexplainedUs, summary.ObservedMs,
                new Dictionary<int, int>(summary.UnexplainedByCpu)));
            gapsTotal += summary.Gaps;
            unexplainedTotal += summary.Unexplained;
            foreach (var gap in unexplained)
            {
                recentUnexplained.Enqueue(gap);
                if (worstEver is null || gap.DurationUs > worstEver.Value.DurationUs)
                {
                    worstEver = gap;
                }
            }

            classifiedThroughTicks = end;
        }

        while (minute.Count > 0 && minute.Peek().Ticks < nowTicks - MinuteTicks)
        {
            minute.Dequeue();
        }

        while (recentUnexplained.Count > 0 && recentUnexplained.Peek().StartTicks < nowTicks - KeepTicks)
        {
            recentUnexplained.Dequeue();
        }

        return Stats(nowTicks);
    }

    /// <summary>Unexplained gaps (not covered by same-CPU DPC/ISR) that started in the window, from the last ten minutes.</summary>
    public IReadOnlyList<CpuGap> UnexplainedBetween(long startTicks, long endTicks) =>
        recentUnexplained.Where(gap => gap.StartTicks >= startTicks && gap.StartTicks <= endTicks).ToArray();

    private CpuGapStats Stats(long nowTicks)
    {
        var byCpu = new Dictionary<int, int>();
        foreach (var item in minute)
        {
            foreach (var (cpu, count) in item.ByCpu)
            {
                byCpu[cpu] = byCpu.GetValueOrDefault(cpu) + count;
            }
        }

        return new CpuGapStats(
            minute.Sum(item => item.Unexplained),
            minute.Sum(item => item.Explained),
            minute.Count == 0 ? 0 : minute.Max(item => item.WorstUs),
            minute.Sum(item => item.ObservedMs),
            unexplainedTotal,
            gapsTotal,
            worstEver?.DurationUs ?? 0,
            worstEver is { } worst ? new DateTime(worst.StartTicks, DateTimeKind.Local) : null,
            worstEver?.Cpu ?? -1,
            byCpu);
    }
}
