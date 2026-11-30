using ResponsivenessManager.Core.Hardware;

namespace ResponsivenessManager.Core.ResourceMonitor;

/// <summary>Running share of each logical processor over one completed second; Total is the logical-processor mean.</summary>
public sealed record CpuSchedulerFrame(IReadOnlyDictionary<CpuLogicalProcessorId, double?> Processors, double? Total, string? Status);

/// <summary>
/// Machine-wide scheduler running time from the kernel context-switch stream: a processor is running from a switch to any
/// non-idle thread until its next switch to the idle thread. Seconds are reported once ETW delivery has passed them.
/// </summary>
public sealed class CpuSchedulerCapture(IReadOnlyList<CpuLogicalProcessorId> processors, long started)
{
    private const long Second = TimeSpan.TicksPerSecond;
    private readonly object gate = new();
    private readonly (bool Running, long Through)?[] contexts = new (bool, long)?[processors.Count];
    private readonly SortedDictionary<long, Bin> bins = [];
    private long since = started, watermark, lastEnd;

    private sealed class Bin(int count)
    {
        public long[] Covered { get; } = new long[count];
        public long[] Running { get; } = new long[count];
        public bool[] Invalid { get; } = new bool[count];
    }

    /// <summary>One context switch; the idle thread is thread 0 on every processor.</summary>
    public void Switch(int processor, int newThread, long time)
    {
        lock (gate)
        {
            if (processor < 0 || processor >= contexts.Length || time < since) return;
            watermark = Math.Max(watermark, time);
            if (contexts[processor] is { } previous)
            {
                if (time < previous.Through)
                {
                    Invalidate(processor, time, previous.Through);
                    return;
                }
                Charge(processor, previous.Running, previous.Through, time);
            }
            contexts[processor] = (newThread != 0, time);
            while (bins.Count > 10) bins.Remove(bins.First().Key);
        }
    }

    /// <summary>Returns the second ending two seconds before <paramref name="now"/>, or null when it was already reported.</summary>
    public CpuSchedulerFrame? Snapshot(long now, string? unavailable = null)
    {
        lock (gate)
        {
            if (unavailable is not null)
            {
                Array.Clear(contexts);
                bins.Clear();
                since = now;
                return new(processors.ToDictionary(id => id, _ => (double?)null), null, unavailable);
            }
            var end = (now - 2 * Second) / Second * Second;
            if (end <= lastEnd) return null;
            lastEnd = end;
            var covered = end > since && watermark >= end;
            if (covered)
                for (var processor = 0; processor < contexts.Length; processor++)
                    if (contexts[processor] is { } context && context.Through < end)
                    {
                        Charge(processor, context.Running, context.Through, end);
                        contexts[processor] = context with { Through = end };
                    }
            bins.TryGetValue(end / Second - 1, out var bin);
            var values = new Dictionary<CpuLogicalProcessorId, double?>(processors.Count);
            double sum = 0;
            var known = 0;
            for (var index = 0; index < processors.Count; index++)
            {
                double? value = null;
                if (covered && bin is not null && !bin.Invalid[index] && bin.Covered[index] == Second)
                {
                    value = Math.Clamp(bin.Running[index] * 100.0 / Second, 0, 100);
                    sum += value.Value;
                    known++;
                }
                values[processors[index]] = value;
            }
            while (bins.Count > 10) bins.Remove(bins.First().Key);
            return new(values, known == processors.Count && known > 0 ? sum / known : null,
                known == processors.Count ? null : !covered ? "waiting for scheduler events." : $"{known}/{processors.Count} processors covered.");
        }
    }

    private void Charge(int processor, bool running, long start, long end)
    {
        start = Math.Max(start, Math.Max(since, watermark - 8 * Second));
        while (start < end)
        {
            var second = start / Second;
            if (!bins.TryGetValue(second, out var bin)) bins[second] = bin = new(processors.Count);
            var next = Math.Min(end, (second + 1) * Second);
            bin.Covered[processor] += next - start;
            if (running) bin.Running[processor] += next - start;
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
}
