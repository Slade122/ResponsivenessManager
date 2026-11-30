namespace ResponsivenessManager.Core.ResourceMonitor;

public readonly record struct ActivityTotals(long First, long Second, double TotalMs, int Count, string Tag);

/// <summary>
/// Per-key sums over a sliding window (Resource Monitor averages activity over the last minute).
/// Keys drop out once nothing was recorded for them inside the window.
/// </summary>
public sealed class RollingActivity<TKey>(TimeSpan window) where TKey : notnull
{
    private readonly Queue<(long Ticks, double Seconds, List<(TKey Key, ActivityTotals Value)> Items)> batches = new();
    private readonly Dictionary<TKey, ActivityTotals> sums = [];
    private readonly object gate = new();

    public void Add(long nowTicks, double sampleSeconds, IEnumerable<(TKey Key, ActivityTotals Value)> items)
    {
        if (!double.IsFinite(sampleSeconds) || sampleSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(sampleSeconds));
        var list = items.ToList();
        lock (gate)
        {
            batches.Enqueue((nowTicks, sampleSeconds, list));
            foreach (var (key, value) in list)
            {
                sums[key] = sums.TryGetValue(key, out var sum)
                    ? new(sum.First + value.First, sum.Second + value.Second, sum.TotalMs + value.TotalMs, sum.Count + value.Count,
                        value.Tag.Length > 0 ? value.Tag : sum.Tag)
                    : value;
            }

            Evict(nowTicks);
        }
    }

    private void Evict(long nowTicks)
    {
        while (batches.Count > 0 && nowTicks - batches.Peek().Ticks >= window.Ticks)
        {
            foreach (var (key, value) in batches.Dequeue().Items)
            {
                if (!sums.TryGetValue(key, out var sum))
                {
                    continue;
                }

                var count = sum.Count - value.Count;
                if (count <= 0)
                {
                    sums.Remove(key);
                }
                else
                {
                    sums[key] = new(sum.First - value.First, sum.Second - value.Second, Math.Max(0, sum.TotalMs - value.TotalMs), count, sum.Tag);
                }
            }
        }
    }

    public void Clear()
    {
        lock (gate)
        {
            batches.Clear();
            sums.Clear();
        }
    }

    /// <summary>Actual collection time of retained whole batches, including intervals with no activity.</summary>
    public double Seconds(long nowTicks)
    {
        lock (gate)
        {
            Evict(nowTicks);
            return batches.Sum(batch => batch.Seconds);
        }
    }

    public List<TRow> Rows<TRow>(long nowTicks, Func<TKey, ActivityTotals, double, TRow> create)
    {
        lock (gate)
        {
            Evict(nowTicks);
            var seconds = batches.Sum(batch => batch.Seconds);
            return [.. sums.Select(pair => create(pair.Key, pair.Value, seconds))];
        }
    }
}
