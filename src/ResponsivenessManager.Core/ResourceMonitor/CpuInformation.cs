using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Hardware;

namespace ResponsivenessManager.Core.ResourceMonitor;

public sealed record CpuInformationMetric(string Id, string Label, string Value, string Detail);
public sealed record CpuInformationSection(string Id, string Title, string Detail, IReadOnlyList<CpuInformationMetric> Metrics);

public static class CpuInformation
{
    public static IReadOnlyList<CpuInformationSection> Build(CpuTopology? topology, CpuUsageFrame? frame,
        OverlayTelemetry? sensors, CpuPowerPolicy? policy)
    {
        var processors = topology?.Cores.SelectMany(core => core.Processors).Distinct().ToArray() ?? [];
        var readings = processors.Select(id => frame?.Processors.GetValueOrDefault(id)).ToArray();
        double? Mean(Func<CpuProcessorReading, double?> select) =>
            ObservedAggregate.Mean(readings.Select(reading => reading is null ? null : Valid(select(reading))));
        var load = new List<CpuInformationMetric>();
        var usage = readings.Select(reading => Valid(reading?.LoadPercent)).ToArray();
        var busiest = Enumerable.Range(0, usage.Length).Where(index => usage[index].HasValue)
            .OrderByDescending(index => usage[index]).Select(index => (int?)index).FirstOrDefault();
        var measurement = frame?.Measurement ?? CpuMeasurement.Utility;
        Add(load, "Total", CpuMeasurements.Name(measurement),
            Format(frame?.TotalPercent ?? (measurement is CpuMeasurement.Etw or CpuMeasurement.Capacity ? null : Mean(reading => reading.LoadPercent)), "%"),
            CpuMeasurements.Describe(measurement));
        var multipleGroups = processors.Select(id => id.Group).Distinct().Take(2).Count() > 1;
        Add(load, "Busiest", "Busiest CPU", busiest is { } index
            ? $"{usage[index]:0}% (CPU {(multipleGroups ? processors[index].ToString() : processors[index].Number.ToString())})" : "--",
            $"Busiest logical processor / {usage.Count(value => value.HasValue)}/{processors.Length} readings.");
        Add(load, "Split", "User / kernel", $"{Format(Mean(reading => reading.UserPercent) is null ? null : CpuUsageHistory.Split(frame, CpuUsageMetric.User), "%")} / {Format(Mean(reading => reading.PrivilegedPercent) is null ? null : CpuUsageHistory.Split(frame, CpuUsageMetric.Kernel), "%")}",
            $"{CpuMeasurements.Name(measurement)} split by the user/kernel time ratio.");

        var speed = new List<CpuInformationMetric>();
        speed.Add(ReportedClocks(processors, frame));
        var performance = readings.Select(reading => Valid(reading?.PerformancePercent)).OfType<double>().ToArray();
        Add(speed, "Boost", "Above nominal", performance.Length > 0 ? $"{performance.Count(value => value > 100)} / {performance.Length}" : "--",
            "Windows performance while executing above 100% of each processor's nominal value. Not turbo headroom or a count of physical cores.");
        if (sensors is { CpuCoreClocksAvailable: true })
        {
            if (Valid(sensors.CpuMaxActiveCoreMHz) is > 0 and var active)
                Add(speed, "Active", "Active peak", Format(active / 1000, " GHz", "0.00"),
                    "Peak active sensor clock while executing (APERF/MPERF). Sensor array indices are not assigned to Windows CPU identities.");
            if (sensors.CpuCoreEffectiveMHz is { Length: > 0 } effective && effective.All(value => Valid(value).HasValue))
                Add(speed, "Effective", "Effective mean", Format(effective.Average() / 1000, " GHz", "0.00"),
                    $"Mean of {effective.Length} reported sensor entries, including idle zeros. Not an average of active-only clocks or a per-core mapping.");
        }

        var limits = new List<CpuInformationMetric>();
        var temperature = sensors is { CpuTemperatureAvailable: true } && double.IsFinite(sensors.CpuTemperatureCelsius)
            ? (double?)sensors.CpuTemperatureCelsius : null;
        var power = sensors is { CpuPackagePowerAvailable: true } ? Valid(sensors.CpuPackagePowerWatts) : null;
        Add(limits, "Temperature", "CPU temperature", Format(temperature, " C"),
            $"System/package sensor, not the selected logical processor. {sensors?.CpuTemperatureSource} High temperature alone does not establish throttling.");
        Add(limits, "Power", "Package power", Format(power, " W", "0.0"),
            $"Measured package power, not a configured TDP or power-limit value. {sensors?.CpuPackagePowerSource}");
        if (temperature.HasValue && sensors is { CpuThermalLimitAvailable: true } && Valid(sensors.CpuThermalLimitCelsius) is > 0 and var thermalLimit)
            Add(limits, "Thermal", "Thermal margin", Format(thermalLimit - temperature.Value, " C"),
                "Measured temperature subtracted from the reported firmware thermal limit. Not a verified throttling reason.");
        if (sensors is { CpuPowerLimitsAvailable: true })
        {
            var caps = new[] { ("PPT", sensors.CpuPptWatts, sensors.CpuPptLimitWatts),
                ("TDC", sensors.CpuTdcAmps, sensors.CpuTdcLimitAmps), ("EDC", sensors.CpuEdcAmps, sensors.CpuEdcLimitAmps) };
            var cap = caps.Where(item => Valid(item.Item2).HasValue && Valid(item.Item3) is > 0 and < OverlayTelemetry.BoardUnlimitedPowerLimit)
                .Select(item => (Name: item.Item1, Percent: item.Item2 / item.Item3 * 100))
                .Where(item => double.IsFinite(item.Percent))
                .OrderByDescending(item => item.Percent).FirstOrDefault();
            if (cap.Name is not null)
                Add(limits, "Cap", "Closest firmware cap", $"{cap.Name} {cap.Percent:0}%",
                    $"Measured use against a real PPT/TDC/EDC limit, not proof of throttling. {sensors.CpuPowerLimitSource}");
        }
        var ceilings = readings.Select(reading => Valid(reading?.LimitPercent)).OfType<double>().ToArray();
        var flags = readings.Where(reading => reading?.LimitFlags is > 0).ToArray();
        Add(limits, "Ceiling", "OS performance ceiling", Range(ceilings, 1, "%", "0"),
            $"Relative to base clock; {flags.Length} processors report undecoded limit flags. " +
            string.Join(", ", flags.Take(8).Select(reading => $"{reading!.Processor}: 0x{reading.LimitFlags:X}")));
        Add(limits, "Policy", "Power plan", policy?.Scheme ?? "--",
            $"Power source: {policy?.OnAcPower switch { true => "AC", false => "battery", _ => "unknown" }}. Policy permits or restricts boost; it is not measured performance.");
        Add(limits, "BoostPolicy", "Boost / max state", policy is null ? "--" :
            $"{policy.BoostModeText} / {(policy.MaximumState is { } maximum ? $"{maximum}%" : "--")}",
            "Active AC/battery Windows boost policy and maximum processor state. Firmware and hardware still determine actual clocks.");

        var layout = new List<CpuInformationMetric>();
        if (topology is { Cores.Count: > 0 })
        {
            var cores = topology.Cores;
            Add(layout, "Layout", "Physical / logical", $"{cores.Count} cores / {processors.Length} threads", topology.Source);
            Add(layout, "Packages", "Packages", GroupCount(cores.Select(core => core.PackageId)),
                "Distinct reported packages. Partial coverage is labeled known.");
            Add(layout, "Numa", "NUMA nodes", GroupCount(cores.Select(core => core.NumaNode)),
                "Distinct reported NUMA nodes. Partial coverage is labeled known; NUMA, cache and core-type boundaries need not coincide.");
            Add(layout, "Smt", "Threads per core", string.Join(" / ", cores.GroupBy(core => core.Processors.Count)
                .OrderBy(group => group.Key).Select(group => $"{group.Count()} cores x {group.Key}")),
                "Logical threads exposed per physical core. Single-threaded does not establish E-core identity.");
            var caches = cores.Where(core => core.CacheId.HasValue).GroupBy(core => (core.PackageId, core.CacheId)).ToArray();
            if (caches.Length > 0)
                Add(layout, "Cache", "Shared L3", string.Join(" / ", caches.Select(group => group.Select(core => core.CacheBytes)
                    .OfType<long>().Where(bytes => bytes > 0).Distinct().ToArray())
                    .Select(bytes => bytes.Length == 1 ? bytes[0] : 0).GroupBy(bytes => bytes).OrderByDescending(group => group.Key)
                    .Select(group => group.Key > 0 ? $"{ByteUnits.Size(group.Key)} x {group.Count()}" : $"{group.Count()} size unknown")),
                    $"{caches.Length} verified shared-cache groups; {cores.Count(core => core.CacheId.HasValue)}/{cores.Count} cores covered. L3 groups are not assumed to be CCDs.");
            var types = cores.GroupBy(core => core.CoreType ?? (core.EfficiencyClass is { } efficiency ? $"Class {efficiency}" : "Unclassified")).ToArray();
            if (types.Length > 1 || cores.Any(core => core.CoreType is not null))
                Add(layout, "Types", "Core types", string.Join(" / ", types.Select(group => $"{group.Key} x {group.Count()}")),
                    "Verified types or neutral Windows efficiency classes. Class numbers alone do not identify P, E or LP-E cores.");
            var ccds = cores.Where(core => core.CcdId.HasValue).Select(core => (core.PackageId, core.CcdId)).Distinct().Count();
            if (ccds > 0)
                Add(layout, "Ccd", "Verified CCDs", $"{ccds}", $"{cores.Count(core => core.CcdId.HasValue)}/{cores.Count} cores have verified CCD identities.");
        }
        else Add(layout, "Layout", "Physical / logical", "--", "Waiting for native topology discovery.");
        return new CpuInformationSection[]
        {
            new("Load", "Load", "Selected CPU measurement; not useful throughput.", load),
            new("Speed", "Speed (CPU-wide)", "Sensor clocks are CPU-wide; Windows clocks map to logical processors.", speed),
            new("Limits", "Limits", sensors?.CpuSensorStatus ?? "Measured sensors and reported limits only.", limits),
            new("Topology", "Topology", $"{topology?.Source}\n{topology?.Status}", layout),
        };
    }

    public static CpuInformationMetric ReportedClocks(IEnumerable<CpuLogicalProcessorId> processors, CpuUsageFrame? frame)
    {
        var identities = processors.Distinct().ToArray();
        var clocks = identities.Select(id => Valid(frame?.Processors.GetValueOrDefault(id)?.ActualMHz))
            .OfType<double>().Where(value => value > 0).ToArray();
        return new("Reported", "Reported clocks", Range(clocks, 1000, " GHz", "0.00"),
            $"Windows-reported clock range / {clocks.Length}/{identities.Length} logical processors; missing values excluded.");
    }

    private static double? Valid(double? value) => value is >= 0 && double.IsFinite(value.Value) ? value : null;
    private static string Format(double? value, string unit, string format = "0") =>
        value is { } number ? number.ToString(format) + unit : "--";
    private static string Range(double[] values, double divisor, string unit, string format) =>
        values.Length == 0 ? "--" : values.Min() == values.Max() ? Format(values[0] / divisor, unit, format) :
            $"{(values.Min() / divisor).ToString(format)}-{(values.Max() / divisor).ToString(format)}{unit}";
    private static string GroupCount(IEnumerable<int?> values)
    {
        var all = values.ToArray();
        var known = all.OfType<int>().Distinct().Count();
        return known == 0 ? "--" : known + (all.Any(value => value is null) ? " known" : "");
    }
    private static void Add(List<CpuInformationMetric> rows, string id, string label, string value, string detail) =>
        rows.Add(new(id, label, value, detail));
}
