namespace ResponsivenessManager.Core.ResourceMonitor;

public sealed record GraphMetric(string Id, string Name, string Group, string Unit,
    Func<MonitorSnapshot, double?> Read, double? FixedMaximum = null);

public sealed class LiveGraphHistory
{
    private static readonly string[] GpuMetrics = ["gpu", "gpu-temperature", "vram"];
    private readonly MetricHistory history = new();
    private ulong? gpuLuid;
    private long? lastTimestamp;

    public void AddGap(long milliseconds, DateTime time)
    {
        if (lastTimestamp is { } last && milliseconds <= last) return;
        lastTimestamp = milliseconds;
        history.Add(milliseconds, time, new Dictionary<string, double?>());
    }

    public bool Add(MonitorSnapshot snapshot)
    {
        if (lastTimestamp is { } last && snapshot.MonotonicMilliseconds <= last) return false;
        var row = snapshot.Target is { } target
            ? snapshot.Processes.FirstOrDefault(process => process.ProcessId == target.ProcessId && process.IsTarget)
            : null;
        var projected = Collectors.SystemTelemetryPublisher.ProjectGpu(snapshot, snapshot.System ?? new(), row);
        var changed = lastTimestamp.HasValue && gpuLuid != projected.GpuAdapterLuid;
        if (changed) history.ClearMetrics(GpuMetrics);
        gpuLuid = projected.GpuAdapterLuid;
        lastTimestamp = snapshot.MonotonicMilliseconds;
        history.Add(snapshot.MonotonicMilliseconds, snapshot.Time, LiveGraph.Read(snapshot with { System = projected }));
        return changed;
    }

    public IReadOnlyList<MetricHistoryPoint> Window(long endMilliseconds, TimeSpan duration) =>
        history.Window(endMilliseconds, duration);
}

public static class LiveGraph
{
    public static IReadOnlyList<GraphMetric> Metrics { get; } =
    [
        new("cpu", "CPU load", "Processor", "%", s => s.System is { CpuLoadAvailable: false } && s.CpuCounters?.Measurement is Collectors.CpuMeasurement.Etw or Collectors.CpuMeasurement.Capacity ? null : s.MachineCpuPercent, 100),
        new("core", "Busiest core", "Processor", "%", s => s.System is { MaxCoreLoadAvailable: true } t ? t.MaxCoreLoadPercent : null, 100),
        new("cpu-temperature", "CPU temperature", "Processor", "C", s => s.System is { CpuTemperatureAvailable: true } t ? t.CpuTemperatureCelsius : null),
        new("cpu-power", "CPU package power", "Processor", "W", s => s.System is { CpuPackagePowerAvailable: true } t ? t.CpuPackagePowerWatts : null),
        new("gpu", "Selected GPU load", "Graphics", "%", s => s.System is { GpuLoadAvailable: true } t ? t.GpuLoadPercent : null, 100),
        new("gpu-temperature", "Selected GPU temperature", "Graphics", "C", s => s.System is { GpuTemperatureAvailable: true } t ? t.GpuTemperatureCelsius : null),
        new("vram", "Selected GPU memory", "Graphics", "GB", s => s.System is { VramUsedAvailable: true } t ? t.VramUsedMB / 1024 : null),
        new("memory", "RAM in use", "Memory", "GB", s => s.System is { MemoryAvailable: true } t ? t.MemoryUsedGB : null),
        new("commit", "Commit charge", "Memory", "%", s => s.System is { CommitPercentAvailable: true } t ? t.CommitPercent : null, 100),
        new("faults", "Page-ins", "Memory", "/s", s => s.System is { HardFaultsAvailable: true } t ? t.HardFaultsPerSecond : null),
        new("interrupt", "Busiest-core DPC / ISR", "Responsiveness", "%", s => s.KernelMaxCoreInterruptPercent ??
            (s.System is { MaxCoreDpcIsrAvailable: true } t ? t.MaxCoreDpcIsrPercent : null), 100),
        new("cpu-wait", "Thread wait for a core (p99)", "Responsiveness", "ms", s => s.CpuWait?.P99Ms),
        new("wake", "Wake lag", "Responsiveness", "ms", s => s.System is { WakeLatencyAvailable: true } t ? t.WakeLatencyMs : null),
        new("read-latency", "Busiest disk read latency", "Storage", "ms", s => s.System is { DiskReadLatencyAvailable: true } t ? t.DiskReadLatencyMs : null),
        new("write-latency", "Busiest disk write latency", "Storage", "ms", s => s.System is { DiskWriteLatencyAvailable: true } t ? t.DiskWriteLatencyMs : null),
        new("disk-read", "Disk read", "Storage", "MB/s", s => s.System is { DiskAvailable: true } t ? t.DiskReadMBps : null),
        new("disk-write", "Disk write", "Storage", "MB/s", s => s.System is { DiskAvailable: true } t ? t.DiskWriteMBps : null),
        new("download", "Download", "Network", "Mbps", s => s.System is { NetworkAvailable: true } t ? t.NetworkReceiveMbps : null),
        new("upload", "Upload", "Network", "Mbps", s => s.System is { NetworkAvailable: true } t ? t.NetworkTransmitMbps : null),
        new("gateway", "Gateway probe elapsed", "Network", "ms", s =>
            s.GatewayPing is { ProbeTimeMs: >= 0 and var elapsed } gateway &&
            double.IsFinite(elapsed) && s.Time >= gateway.Time && s.Time - gateway.Time < TimeSpan.FromSeconds(5)
                ? elapsed : null),
    ];

    public static IReadOnlyDictionary<string, double?> Read(MonitorSnapshot snapshot) =>
        Metrics.ToDictionary(metric => metric.Id, metric => metric.Read(snapshot));

    public static double? Value(MetricHistoryPoint point, string id) =>
        point.Values.TryGetValue(id, out var value) && value is >= 0 && double.IsFinite(value.Value) ? value : null;

    public static double Maximum(IEnumerable<MetricHistoryPoint> points, IEnumerable<GraphMetric> metrics, bool fixedScale = true)
    {
        var selected = metrics.ToArray();
        var reference = fixedScale ? selected.Select(metric => metric.FixedMaximum ?? 0).DefaultIfEmpty(0).Max() : 0;
        return GraphScale.Maximum(selected.SelectMany(metric => points.Select(point => Value(point, metric.Id) ?? 0)), reference);
    }

    public static MetricHistoryPoint? Nearest(IReadOnlyList<MetricHistoryPoint> points, double milliseconds) =>
        points.MinBy(point => Math.Abs(point.MonotonicMilliseconds - milliseconds)) is { } nearest &&
        Math.Abs(nearest.MonotonicMilliseconds - milliseconds) <= 1500 ? nearest : null;

    public static (long Timestamp, double? Value)? NearestSample(
        IReadOnlyList<(long Timestamp, double? Value)> samples, double milliseconds)
    {
        if (samples.Count == 0 || !double.IsFinite(milliseconds)) return null;
        var nearest = samples.MinBy(sample => Math.Abs(sample.Timestamp - milliseconds));
        return Math.Abs(nearest.Timestamp - milliseconds) <= 1500 ? nearest : null;
    }

    /// <summary>Retains each time bucket's endpoints and extrema without joining across missing measurements.</summary>
    public static IReadOnlyList<(long Timestamp, double? Value)> Envelope(
        IReadOnlyList<(long Timestamp, double? Value)> samples, long end, TimeSpan duration, int buckets)
    {
        if (duration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(duration));
        if (buckets <= 0) throw new ArgumentOutOfRangeException(nameof(buckets));
        var start = end - duration.TotalMilliseconds;
        var result = new List<(long Timestamp, double? Value)>();
        var current = long.MinValue;
        var bucketMilliseconds = duration.TotalMilliseconds / Math.Max(1, buckets - 1);
        var group = new List<(long Timestamp, double? Value)>();
        long? previous = null;
        void Flush()
        {
            if (group.Count == 0) return;
            var run = new List<(long Timestamp, double? Value)>();
            void FlushRun()
            {
                if (run.Count == 0) return;
                var minimum = run.MinBy(sample => sample.Value);
                var maximum = run.MaxBy(sample => sample.Value);
                foreach (var sample in new[] { run[0], minimum, maximum, run[^1] }.Distinct().OrderBy(sample => sample.Timestamp))
                    result.Add(sample);
                run.Clear();
            }
            foreach (var sample in group)
            {
                if (sample.Value is >= 0 && double.IsFinite(sample.Value.Value)) run.Add(sample);
                else
                {
                    FlushRun();
                    result.Add((sample.Timestamp, null));
                }
            }
            FlushRun();
        }
        foreach (var sample in samples)
        {
            if (sample.Timestamp < start || sample.Timestamp > end) continue;
            var bucket = buckets == 1 ? 0 : (long)Math.Floor(sample.Timestamp / bucketMilliseconds);
            if (bucket != current)
            {
                Flush();
                group.Clear();
                current = bucket;
            }
            if (previous is { } timestamp && sample.Timestamp - timestamp > 3000)
                group.Add((sample.Timestamp - 1, null));
            group.Add(sample);
            previous = sample.Timestamp;
        }
        Flush();
        return result;
    }
}

public sealed class GraphViewport
{
    public double DurationMilliseconds { get; private set; } = 60_000;
    public double EndMilliseconds { get; private set; }
    public double StartMilliseconds => EndMilliseconds - DurationMilliseconds;
    public bool Following { get; private set; } = true;

    public void Update(long oldest, long latest)
    {
        EndMilliseconds = Following ? latest : Math.Clamp(EndMilliseconds,
            Math.Min(latest, oldest + DurationMilliseconds), latest);
    }

    public void SetRange(TimeSpan duration, long latest)
    {
        DurationMilliseconds = Math.Clamp(duration.TotalMilliseconds, 10_000, MetricHistory.RetentionMilliseconds);
        Resume(latest);
    }

    public void Resume(long latest) { Following = true; EndMilliseconds = latest; }
    public void Freeze() => Following = false;

    public void Zoom(double factor, double anchor, long oldest, long latest)
    {
        anchor = Math.Clamp(anchor, 0, 1);
        var time = StartMilliseconds + anchor * DurationMilliseconds;
        DurationMilliseconds = Math.Clamp(DurationMilliseconds * factor, 10_000, MetricHistory.RetentionMilliseconds);
        EndMilliseconds = time + (1 - anchor) * DurationMilliseconds;
        Following = false;
        Update(oldest, latest);
    }

    public void Pan(double milliseconds, long oldest, long latest)
    {
        Following = false;
        EndMilliseconds += milliseconds;
        Update(oldest, latest);
    }
}
