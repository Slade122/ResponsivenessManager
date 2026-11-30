namespace ResponsivenessManager.Core.ResourceMonitor;

public sealed record MetricHistoryPoint(long MonotonicMilliseconds, DateTime Time, IReadOnlyDictionary<string, double?> Values);

public sealed class MetricHistory
{
    private readonly Queue<MetricHistoryPoint> points = new();
    public const long RetentionMilliseconds = 15 * 60 * 1000;

    public IReadOnlyList<MetricHistoryPoint> Points => points.ToArray();

    public void Add(long milliseconds, DateTime time, IReadOnlyDictionary<string, double?> values)
    {
        if (points.TryPeek(out _) && milliseconds <= points.Last().MonotonicMilliseconds)
            return;

        points.Enqueue(new(milliseconds, time, values.ToDictionary(pair => pair.Key,
            pair => pair.Value is { } value && double.IsFinite(value) && value >= 0 ? pair.Value : null)));
        while (points.TryPeek(out var oldest) && milliseconds - oldest.MonotonicMilliseconds > RetentionMilliseconds)
            points.Dequeue();
    }

    public IReadOnlyList<MetricHistoryPoint> Window(long endMilliseconds, TimeSpan duration) =>
        points.Where(point => point.MonotonicMilliseconds >= endMilliseconds - duration.TotalMilliseconds &&
            point.MonotonicMilliseconds <= endMilliseconds).ToArray();

    internal void ClearMetrics(IReadOnlyCollection<string> ids)
    {
        var count = points.Count;
        for (var index = 0; index < count; index++)
        {
            var point = points.Dequeue();
            var values = point.Values.ToDictionary(pair => pair.Key, pair => ids.Contains(pair.Key) ? null : pair.Value);
            points.Enqueue(point with { Values = values });
        }
    }
}
