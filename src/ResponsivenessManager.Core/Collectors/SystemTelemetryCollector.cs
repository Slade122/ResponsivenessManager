using ResponsivenessManager.Core.Hardware;
using ResponsivenessManager.Core.ResourceMonitor;

namespace ResponsivenessManager.Core.Collectors;

/// <summary>App-owned system measurements. Never starts or reads FrameOverlay.</summary>
public sealed class SystemTelemetryCollector : IDisposable
{
    internal const string NativeSource = "Responsiveness Manager native collectors";
    private CpuPerformanceCounters? cpu;
    private HardwareCounters? hardware;
    private readonly CpuSensorMonitor sensors = new();
    private readonly WindowsStorageMonitor storage = new();
    private readonly WindowsNetworkMonitor network = new();
    private readonly CpuClockPeak clockPeak = new();
    private int processorCount;
    private int? packageCount;

    public CpuPerformanceSnapshot? Cpu { get; private set; }
    public HardwareCounterSample Hardware { get; private set; } = HardwareCounterSample.Empty;

    public OverlayTelemetry Sample(CpuMeasurement measurement = CpuMeasurement.Utility, CpuSchedulerFrame? scheduler = null)
    {
        var count = CpuPerformanceCounters.ActiveProcessorCount;
        if (cpu is null || processorCount != count)
        {
            cpu?.Dispose();
            cpu = new();
            processorCount = count;
            try
            {
                var topology = CpuTopologyReader.Parse(CpuTopologyReader.CaptureNative());
                packageCount = topology.Cores.Count > 0 && topology.Cores.All(core => core.PackageId.HasValue)
                    ? topology.Cores.Select(core => core.PackageId).Distinct().Count() : null;
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException)
            {
                System.Diagnostics.Trace.WriteLine($"Package counter coverage unavailable: {exception.Message}");
                packageCount = null;
            }
        }
        hardware ??= new();
        var raw = cpu.Sample();
        clockPeak.Observe(raw);
        Cpu = CpuPerformanceCounters.Measure(raw, measurement, scheduler, clockPeak.PerformancePercent);
        Hardware = hardware.Sample([], includeReliability: false) with { Storage = storage.Sample(), Network = network.Sample() };
        return Project(Cpu, Hardware, SystemCountersCollector.ReadMemoryUsage(), sensors.Latest, packageCount);
    }

    internal static OverlayTelemetry Project(CpuPerformanceSnapshot cpu, HardwareCounterSample hardware,
        SystemMemoryUsage? memory, OverlayTelemetry? sensors = null, int? expectedPackageCount = null)
    {
        static bool Valid(double? value) => value is { } number && double.IsFinite(number) && number >= 0;
        static double? Sum(IEnumerable<double> values) => ObservedAggregate.Sum(values.Select(value => (double?)value));
        var loads = cpu.Processors.Select(processor => processor.LoadPercent).ToArray();
        var validLoads = loads.Where(load => Valid(load) && load <= CpuPerformanceCounters.MaximumLoadPercent).Select(load => load!.Value).ToArray();
        // Utility without _Total falls back to busy time. ETW and Capacity never fall back: missing coverage stays unknown.
        var cpuLoad = cpu.TotalPercent ?? (cpu.Measurement is CpuMeasurement.Etw or CpuMeasurement.Capacity ? null
            : ObservedAggregate.Mean(loads.Select(load => load <= CpuPerformanceCounters.MaximumLoadPercent ? load : null)));
        var completeCpu = cpuLoad.HasValue;
        var clocks = cpu.Processors.Select(processor => processor.ActualMHz).Where(clock => Valid(clock) && clock > 0).ToArray();
        var limits = cpu.Processors.Select(processor => processor.LimitPercent).Where(Valid).ToArray();
        var flags = cpu.Processors.Select(processor => processor.LimitFlags).ToArray();
        var interrupts = cpu.Processors.Select(processor => Valid(processor.DpcPercent) && Valid(processor.InterruptPercent)
            ? processor.DpcPercent + processor.InterruptPercent : null).Where(Valid).ToArray();
        var memoryValid = memory is { TotalBytes: > 0, AvailableBytes: >= 0 } && memory.AvailableBytes <= memory.TotalBytes;
        var commitValid = memory is { CommitBytes: >= 0, CommitLimitBytes: > 0 } && memory.CommitBytes <= memory.CommitLimitBytes;
        var received = Sum(hardware.Adapters.Values.Select(adapter => adapter.ReceiveBytesPerSecond));
        var sent = Sum(hardware.Adapters.Values.Select(adapter => adapter.SendBytesPerSecond));
        var bandwidth = Sum(hardware.Adapters.Values.Select(adapter => adapter.BandwidthBitsPerSecond is > 0 and var bits ? bits : double.NaN));
        var reads = Sum(hardware.Disks.Values.Select(disk => disk.ReadBytesPerSecond));
        var writes = Sum(hardware.Disks.Values.Select(disk => disk.WriteBytesPerSecond));
        var busiest = hardware.Disks.Values.Where(disk => Valid(disk.ActivePercent)).MaxBy(disk => disk.ActivePercent);
        var packagePower = PackagePowerWatts(hardware.EnergyMeterMilliwatts, expectedPackageCount);
        return (sensors ?? new()) with
        {
            Source = NativeSource,
            SnapshotUptimeMs = (ulong)Environment.TickCount64,
            CpuLoadAvailable = completeCpu,
            CpuLoadPercent = cpuLoad ?? 0,
            MaxCoreLoadAvailable = validLoads.Length > 0,
            MaxCoreLoadPercent = validLoads.Length > 0 ? validLoads.Max() : 0,
            CpuClockAvailable = clocks.Length > 0,
            CpuClockMHz = clocks.Length > 0 ? clocks.Average()!.Value : 0,
            CpuPackagePowerAvailable = packagePower.HasValue || sensors?.CpuPackagePowerAvailable == true,
            CpuPackagePowerWatts = packagePower ?? sensors?.CpuPackagePowerWatts ?? 0,
            CpuPackagePowerSource = packagePower.HasValue
                ? $"Windows Energy Meter / {expectedPackageCount} CPU package-domain meters, averaged over the sample interval."
                : sensors?.CpuPackagePowerAvailable == true ? "LibreHardwareMonitor package sensors." : null,
            CpuPerformanceLimitAvailable = limits.Length > 0,
            CpuPerformanceLimitPercent = limits.Length > 0 ? limits.Min()!.Value : 0,
            CpuPerformanceLimitFlagsAvailable = flags.Length > 0 && flags.All(flag => flag.HasValue),
            CpuPerformanceLimitFlags = flags.Where(flag => flag.HasValue).Aggregate(0u, (result, flag) => result | flag!.Value),
            MaxCoreDpcIsrAvailable = interrupts.Length > 0 && interrupts.Length == cpu.Processors.Count,
            MaxCoreDpcIsrPercent = interrupts.Length > 0 && interrupts.Length == cpu.Processors.Count ? interrupts.Max()!.Value : 0,
            MemoryAvailable = memoryValid,
            MemoryTotalGB = memoryValid ? memory!.TotalBytes / 1073741824.0 : 0,
            MemoryUsedGB = memoryValid ? (memory!.TotalBytes - memory.AvailableBytes) / 1073741824.0 : 0,
            CommitPercentAvailable = commitValid,
            CommitPercent = commitValid ? memory!.CommitBytes * 100.0 / memory.CommitLimitBytes : 0,
            HardFaultsAvailable = Valid(hardware.PagesInputPerSecond),
            HardFaultsPerSecond = Valid(hardware.PagesInputPerSecond) ? hardware.PagesInputPerSecond!.Value : 0,
            NetworkAvailable = received.HasValue && sent.HasValue,
            NetworkReceiveMbps = (received ?? 0) / 125000,
            NetworkTransmitMbps = (sent ?? 0) / 125000,
            NetworkDirectionCapacityBytesPerSecond = bandwidth / 8,
            NetworkFlowStatus = "Selected-peer timing is not available from the native interface counters.",
            DiskAvailable = reads.HasValue && writes.HasValue,
            DiskReadMBps = (reads ?? 0) / 1000000,
            DiskWriteMBps = (writes ?? 0) / 1000000,
            DiskReadLatencyAvailable = busiest?.MeasuredReadLatencyMs.HasValue == true,
            DiskReadLatencyMs = busiest?.MeasuredReadLatencyMs ?? 0,
            DiskWriteLatencyAvailable = busiest?.MeasuredWriteLatencyMs.HasValue == true,
            DiskWriteLatencyMs = busiest?.MeasuredWriteLatencyMs ?? 0,
            FrameSampleAgeMs = double.MaxValue,
        };
    }

    internal static double? PackagePowerWatts(IReadOnlyDictionary<string, double> milliwatts, int? expectedPackages)
    {
        if (expectedPackages is not > 0) return null;
        var packages = new Dictionary<uint, double>();
        foreach (var (name, value) in milliwatts)
        {
            const string prefix = "RAPL_Package";
            const string suffix = "_PKG";
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
            var identifier = name.AsSpan(prefix.Length, name.Length - prefix.Length - suffix.Length);
            if (!uint.TryParse(identifier, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var package) ||
                !double.IsFinite(value) || value < 0 || !packages.TryAdd(package, value)) return null;
        }
        var watts = packages.Values.Sum() / 1000;
        return packages.Count == expectedPackages && double.IsFinite(watts) ? watts : null;
    }

    public void Dispose()
    {
        cpu?.Dispose();
        hardware?.Dispose();
        sensors.Dispose();
    }
}
