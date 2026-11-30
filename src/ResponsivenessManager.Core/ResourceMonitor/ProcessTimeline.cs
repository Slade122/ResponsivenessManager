using ResponsivenessManager.Core.Recording;

namespace ResponsivenessManager.Core.ResourceMonitor;

public sealed record InspectorSample(DateTime Time, long MonotonicMilliseconds, ProcessRow Row);

/// <summary>Samples already collected by the monitor: the minute before the inspector opened plus its lifetime.</summary>
public sealed class ProcessTimeline(ProcessIdentity identity)
{
    private const int Capacity = 600;
    private readonly Queue<InspectorSample> samples = new(Capacity);
    private long? lastTick;

    public bool Add(InspectorSample sample)
    {
        if (sample.Row.ProcessId != identity.ProcessId || sample.Row.CreateTime != identity.CreateTime ||
            sample.MonotonicMilliseconds < 0 || lastTick is { } tick && sample.MonotonicMilliseconds <= tick)
            return false;
        lastTick = sample.MonotonicMilliseconds;
        while (samples.Count > 0 && sample.MonotonicMilliseconds - samples.Peek().MonotonicMilliseconds > 600_000)
            samples.Dequeue();
        if (samples.Count == Capacity) samples.Dequeue();
        samples.Enqueue(sample);
        return true;
    }

    public InspectorSample[] Snapshot() => samples.ToArray();

    public static InspectorResult Describe(IReadOnlyList<InspectorSample> samples)
    {
        if (samples.Count == 0) return new([], "Waiting for a fresh process sample.");
        var rows = new List<InspectorEntry>(samples.Count + 2);
        var first = samples[0].Row;
        var last = samples[^1].Row;
        var span = TimeSpan.FromMilliseconds(samples[^1].MonotonicMilliseconds - samples[0].MonotonicMilliseconds);
        rows.Add(new InspectorEntry("Change", "", "")
        {
            Fields = ["Change", "", SignedSize(last.WorkingSetBytes - first.WorkingSetBytes),
                SignedSize(last.PrivateBytes - first.PrivateBytes), $"{last.HandleCount - first.HandleCount:+#;-#;0}"]
        });
        rows.Add(new InspectorEntry("Peak", "", "")
            { Fields = ["Peak", $"{samples.Max(sample => sample.Row.CpuPercent):F2}%"] });
        foreach (var sample in samples)
        {
            var row = sample.Row;
            var gpu = row.GpuAvailable == true ? $"{row.GpuPercent:F1}%" : "unavailable";
            rows.Add(new InspectorEntry(sample.Time.ToString("HH:mm:ss.fff"), "", "")
            {
                Fields = [sample.Time.ToString("HH:mm:ss.fff"), $"{row.CpuPercent:F2}%", ByteUnits.Size(row.WorkingSetBytes),
                    ByteUnits.Size(row.PrivateBytes), row.HandleCount.ToString(), row.ThreadCount.ToString(), gpu,
                    Rate(row.DiskReadRateMBps, "MB/s"), Rate(row.DiskWriteRateMBps, "MB/s"),
                    Rate(row.NetworkReceiveRateMbps, "Mbps"), Rate(row.NetworkSendRateMbps, "Mbps"),
                    sample.Time.ToString("yyyy-MM-dd")]
            });
        }
        return new(rows, $"{samples.Count} existing monitor samples over {span:g}, starting up to a minute before this window opened and retained while it is open (up to 600). " +
            "Changes are observations, not proof of a leak or cause; missing rates are unavailable.");
    }

    private static string SignedSize(long value) =>
        value < 0 ? $"-{ByteUnits.Size(-value)}" : $"+{ByteUnits.Size(value)}";
    private static string Rate(double? value, string unit) => value is { } number ? $"{number:F2} {unit}" : "unavailable";
}
