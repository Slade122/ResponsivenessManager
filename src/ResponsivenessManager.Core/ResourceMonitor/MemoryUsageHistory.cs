namespace ResponsivenessManager.Core.ResourceMonitor;

public sealed class MemoryUsageHistory
{
    public const string Physical = "Physical";
    public const string Commit = "Commit";
    public const string Faults = "Faults";
    public const string PageFaults = "PageFaults";
    public const string PhysicalCapacity = "PhysicalCapacity";
    public const string CommitCapacity = "CommitCapacity";
    private readonly MetricHistory history = new();
    public long LatestMilliseconds { get; private set; } = -1;

    public void Add(long milliseconds, DateTime time, MemoryComposition? memory, double? hardFaults, double? pageFaults = null)
    {
        if (milliseconds <= LatestMilliseconds) return;
        history.Add(milliseconds, time, new Dictionary<string, double?>
        {
            [Physical] = memory is { TotalBytes: > 0, InUseBytes: >= 0 } && memory.InUseBytes <= memory.TotalBytes ? memory.InUseBytes : null,
            [PhysicalCapacity] = memory is { TotalBytes: > 0 } ? memory.TotalBytes : null,
            [Commit] = memory is { CommitLimitBytes: > 0, CommitBytes: >= 0 } && memory.CommitBytes <= memory.CommitLimitBytes ? memory.CommitBytes : null,
            [CommitCapacity] = memory is { CommitLimitBytes: > 0 } ? memory.CommitLimitBytes : null,
            [Faults] = hardFaults,
            [PageFaults] = pageFaults,
        });
        LatestMilliseconds = milliseconds;
    }

    public IReadOnlyList<MetricHistoryPoint> Window(long endMilliseconds, int minutes)
    {
        if (minutes is not (1 or 5 or 15)) throw new ArgumentOutOfRangeException(nameof(minutes));
        return history.Window(endMilliseconds, TimeSpan.FromMinutes(minutes));
    }

    public static double? HardFaultRate(long milliseconds, long sourceMilliseconds, IEnumerable<double> processRates)
    {
        if (Math.Abs((double)milliseconds - sourceMilliseconds) > 3000) return null;
        var count = 0;
        var total = 0d;
        foreach (var rate in processRates)
        {
            if (!double.IsFinite(rate) || rate < 0) return null;
            total += rate;
            count++;
        }
        return count > 0 && double.IsFinite(total) ? total : null;
    }
}
