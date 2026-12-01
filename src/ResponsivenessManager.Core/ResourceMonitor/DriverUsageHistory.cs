namespace ResponsivenessManager.Core.ResourceMonitor;

public sealed class DriverUsageHistory
{
    public MetricHistory History { get; } = new();

    public void Track(MonitorSnapshot snapshot)
    {
        var valid = snapshot.Status.KernelSampleComplete && snapshot.KernelDriverWindowEndTicks is not null;
        var cores = snapshot.CoreInterruptPercent;
        History.Add(snapshot.MonotonicMilliseconds, snapshot.Time, new Dictionary<string, double?>
        {
            ["Cpu"] = valid && cores is { Count: > 0 } ? cores.Average() : null,
            ["Dpc"] = valid ? snapshot.Drivers.Sum(row => row.DpcPerSecond) : null,
            ["Isr"] = valid ? snapshot.Drivers.Sum(row => row.IsrPerSecond) : null,
        });
    }
}
