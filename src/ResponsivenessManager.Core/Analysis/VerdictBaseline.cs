namespace ResponsivenessManager.Core.Analysis;

/// <summary>Median of per-second observations over the 60 seconds preceding the recent five seconds.</summary>
internal sealed class VerdictBaseline
{
    private const long RecentMilliseconds = 5000;
    private const long BaselineMilliseconds = 60_000;
    private const long MaximumGapMilliseconds = 3000;
    private readonly Queue<(long Time, double Value)> samples = new();
    private long? historyStart;

    public double? Observe(long time, double? value)
    {
        if (time <= 0 || value is not (>= 0) || !double.IsFinite(value.Value))
        {
            Clear();
            return null;
        }

        if (samples.Count > 0)
        {
            var last = samples.Last().Time;
            if (time < last || time - last > MaximumGapMilliseconds) Clear();
            else if (time == last) return Median(time);
        }
        historyStart ??= time;
        samples.Enqueue((time, value.Value));
        while (samples.TryPeek(out var oldest) && oldest.Time < time - BaselineMilliseconds - RecentMilliseconds)
            samples.Dequeue();
        return Median(time);
    }

    public void Clear()
    {
        samples.Clear();
        historyStart = null;
    }

    private double? Median(long time)
    {
        var start = time - RecentMilliseconds - BaselineMilliseconds;
        var end = time - RecentMilliseconds;
        var baseline = samples.Where(sample => sample.Time >= start && sample.Time <= end).ToArray();
        if (historyStart is null || historyStart > start || baseline.Length < 20 || baseline[0].Time > start + MaximumGapMilliseconds ||
            baseline[^1].Time < end - MaximumGapMilliseconds) return null;
        for (var index = 1; index < baseline.Length; index++)
            if (baseline[index].Time - baseline[index - 1].Time > MaximumGapMilliseconds) return null;

        var seconds = baseline.GroupBy(sample => sample.Time / 1000)
            .Select(group => Middle(group.Select(sample => sample.Value).Order().ToArray()))
            .Order().ToArray();
        return Middle(seconds);
    }

    private static double Middle(double[] values) =>
        (values[(values.Length - 1) / 2] + values[values.Length / 2]) / 2;
}
