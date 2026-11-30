using ResponsivenessManager.Core.Hardware;

namespace ResponsivenessManager.Core.ResourceMonitor;

public sealed class NetworkUsageHistory
{
    private readonly Dictionary<string, (MetricHistory History, long Seen)> adapters = [];

    public MetricHistory? Get(string key) => adapters.TryGetValue(key, out var value) ? value.History : null;

    public void Track(long milliseconds, DateTime time, WindowsNetworkSample? sample)
    {
        var current = new HashSet<string>();
        if (sample is not null && milliseconds - sample.MonotonicMilliseconds is >= -3500 and <= 3500)
        {
            foreach (var adapter in sample.Adapters)
            {
                if (!adapters.TryGetValue(adapter.Key, out var item)) item = (new MetricHistory(), milliseconds);
                item.History.Add(milliseconds, time, Values(adapter.Rates));
                adapters[adapter.Key] = (item.History, milliseconds);
                current.Add(adapter.Key);
            }
        }
        foreach (var (key, item) in adapters.ToArray())
        {
            if (milliseconds - item.Seen > MetricHistory.RetentionMilliseconds) adapters.Remove(key);
            else if (!current.Contains(key)) item.History.Add(milliseconds, time, Values(null));
        }
    }

    public static IReadOnlyDictionary<string, double?> Values(NetworkInterfaceRates? rates) => new Dictionary<string, double?>
    {
        ["Receive"] = rates?.ReceiveBytes, ["Send"] = rates?.SendBytes,
        ["ReceivePackets"] = rates?.ReceivePackets, ["SendPackets"] = rates?.SendPackets,
    };

    public static double? LinkUsage(double? bytesPerSecond, ulong? linkBitsPerSecond) =>
        bytesPerSecond is >= 0 and var bytes && double.IsFinite(bytes) && linkBitsPerSecond is > 0 and var bits &&
        bytes * 800 / bits is >= 0 and <= 100 and var percent ? percent : null;
}
