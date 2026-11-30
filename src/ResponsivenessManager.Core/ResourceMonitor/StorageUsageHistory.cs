using ResponsivenessManager.Core.Hardware;

namespace ResponsivenessManager.Core.ResourceMonitor;

public sealed class StorageUsageHistory
{
    private readonly Dictionary<string, (MetricHistory History, long Seen)> devices = [];

    public MetricHistory? Get(string key) => devices.TryGetValue(key, out var value) ? value.History : null;

    public void Track(long milliseconds, DateTime time, HardwareCounterSample? sample)
    {
        var current = new HashSet<string>();
        if (sample?.Storage is { } inventory && milliseconds - inventory.MonotonicMilliseconds is >= -3500 and <= 30000)
        {
            foreach (var disk in inventory.Disks)
            {
                if (!devices.TryGetValue(disk.Key, out var device)) device = (new MetricHistory(), milliseconds);
                device.History.Add(milliseconds, time, Values(sample.Disks.GetValueOrDefault(disk.Number)));
                devices[disk.Key] = (device.History, milliseconds);
                current.Add(disk.Key);
            }
        }
        foreach (var (key, device) in devices.ToArray())
        {
            if (milliseconds - device.Seen > MetricHistory.RetentionMilliseconds) devices.Remove(key);
            else if (!current.Contains(key)) device.History.Add(milliseconds, time, Values(null));
        }
    }

    public static IReadOnlyDictionary<string, double?> Values(DiskCounters? sample)
    {
        static double? Valid(double? value) => value is >= 0 and var number && double.IsFinite(number) ? number : null;
        var readOperations = Valid(sample?.ReadOperationsPerSecond);
        var writeOperations = Valid(sample?.WriteOperationsPerSecond);
        return new Dictionary<string, double?>
        {
            ["Active"] = sample?.ActivePercent is >= 0 and <= 100 ? sample.ActivePercent : null,
            ["Read"] = Valid(sample?.ReadBytesPerSecond),
            ["Write"] = Valid(sample?.WriteBytesPerSecond),
            ["ReadMs"] = sample?.MeasuredReadLatencyMs,
            ["WriteMs"] = sample?.MeasuredWriteLatencyMs,
            ["ReadIOPS"] = readOperations,
            ["WriteIOPS"] = writeOperations,
            ["Queue"] = Valid(sample?.QueueLength),
        };
    }
}
