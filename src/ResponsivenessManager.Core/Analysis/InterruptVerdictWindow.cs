using ResponsivenessManager.Core.Collectors;

namespace ResponsivenessManager.Core.Analysis;

/// <summary>Time-weighted per-processor PDH interrupt activity for verdicts.</summary>
internal sealed class InterruptVerdictWindow
{
    private const long WindowMilliseconds = 5000;
    private const long MaximumIntervalMilliseconds = 3000;
    private readonly Queue<(long Start, long End, double[] Values)> intervals = new();
    private string[]? processors;
    private long? previousTimestamp;

    public double? Observe(CpuPerformanceSnapshot? sample)
    {
        if (sample is null || sample.Processors.Count == 0)
        {
            Clear();
            return null;
        }

        var readings = sample.Processors.OrderBy(reading => reading.Processor, StringComparer.Ordinal).ToArray();
        if (readings.Any(reading => string.IsNullOrEmpty(reading.Processor) ||
            reading.DpcPercent is not (>= 0 and <= 100) || !double.IsFinite(reading.DpcPercent.Value) ||
            reading.InterruptPercent is not (>= 0 and <= 100) || !double.IsFinite(reading.InterruptPercent.Value)) ||
            readings.Select(reading => reading.Processor).Distinct(StringComparer.Ordinal).Count() != readings.Length)
        {
            Clear();
            return null;
        }

        var names = readings.Select(reading => reading.Processor).ToArray();
        var timestamp = sample.MonotonicMilliseconds;
        if (processors is null || !processors.SequenceEqual(names, StringComparer.Ordinal) ||
            previousTimestamp is null || timestamp < previousTimestamp || timestamp - previousTimestamp > MaximumIntervalMilliseconds)
        {
            intervals.Clear();
            processors = names;
            previousTimestamp = timestamp;
            return null;
        }
        if (timestamp == previousTimestamp) return null;

        intervals.Enqueue((previousTimestamp.Value, timestamp,
            readings.Select(reading => Math.Min(100, reading.DpcPercent!.Value + reading.InterruptPercent!.Value)).ToArray()));
        previousTimestamp = timestamp;
        var windowStart = timestamp - WindowMilliseconds;
        while (intervals.TryPeek(out var oldest) && oldest.End <= windowStart) intervals.Dequeue();
        if (!intervals.TryPeek(out var first) || first.Start > windowStart) return null;

        var totals = new double[names.Length];
        foreach (var interval in intervals)
        {
            var duration = interval.End - Math.Max(interval.Start, windowStart);
            for (var index = 0; index < totals.Length; index++)
                totals[index] += interval.Values[index] * duration;
        }
        return totals.Max() / WindowMilliseconds;
    }

    private void Clear()
    {
        intervals.Clear();
        processors = null;
        previousTimestamp = null;
    }
}
