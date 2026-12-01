using System.Globalization;
using System.Text.RegularExpressions;
using ResponsivenessManager.Core.Analysis;
using ResponsivenessManager.Core.Collectors;

namespace ResponsivenessManager.Core.Hardware;

/// <summary>A live sensor value. Minimum/Average/Maximum cover the time since the app started.</summary>
public sealed record HardwareReading(string Name, double Value, string Unit, double Level)
{
    public double Minimum { get; init; } = double.NaN;
    public double Average { get; init; } = double.NaN;
    public double Maximum { get; init; } = double.NaN;
    /// <summary>Most recent samples, oldest first (about one per second, last two minutes).</summary>
    public IReadOnlyList<double> Recent { get; init; } = [];

    public string Text => Format(Value, Unit);

    public static string Format(double value, string unit)
    {
        if (!double.IsFinite(value))
        {
            return "--";
        }

        var culture = CultureInfo.CurrentCulture;
        return unit switch
        {
            "B" => ByteUnits.Size(value),
            "B/s" => ByteUnits.Rate(value),
            "bit/s" => value >= 1e9 ? $"{(value / 1e9).ToString("0.#", culture)} Gb/s" : $"{(value / 1e6).ToString("0", culture)} Mb/s",
            "%" => $"{value.ToString("0.0", culture)} %",
            CpuShare.LogicalCpuUnit => CpuShare.Format(value),
            "°C" => $"{value.ToString("0", culture)} °C",
            "MHz" => value >= 1000 ? $"{(value / 1000).ToString("0.00", culture)} GHz" : $"{value.ToString("0", culture)} MHz",
            "ms" => $"{value.ToString(value < 10 ? "0.00" : "0.0", culture)} ms",
            "V" => $"{value.ToString("0.000", culture)} V",
            "W" or "A" => $"{value.ToString("0.0", culture)} {unit}",
            "P" => $"P{value.ToString(value == Math.Floor(value) ? "0" : "0.0", culture)}",
            "" => value.ToString(value == Math.Floor(value) ? "0" : "0.0", culture),
            _ => $"{value.ToString(value == Math.Floor(value) ? "0" : "0.0", culture)} {unit}",
        };
    }
}

public sealed record HardwareFact(string Name, string Value);

public sealed record HardwareObservation(Severity Severity, string Text);

public sealed record HardwareComponent(
    string Id,
    string Category,
    string Name,
    string Summary,
    IReadOnlyList<HardwareReading> Readings,
    IReadOnlyList<HardwareFact> Facts,
    IReadOnlyList<HardwareObservation> Observations)
{
    /// <summary>Worst observation; drives the tab badge.</summary>
    public Severity Severity => Observations.Count == 0 ? Severity.Good : Observations.Max(observation => observation.Severity);

    /// <summary>Heat of the list dot: the worst of the observations and live readings.</summary>
    public double Level => Math.Max(Heat.LevelOf(Severity), Readings.Count == 0 ? 0 : Readings.Max(reading => reading.Level));

    public string? Headline => Observations.Where(observation => observation.Severity > Severity.Good)
        .OrderByDescending(observation => observation.Severity).FirstOrDefault()?.Text;
}

/// <summary>
/// Turns the static inventory, the latest monitor snapshot and per-device counters into components with
/// observations drawn only from what was measured. Holds since-start history; call from one thread at a time.
/// </summary>
public sealed class HardwareModelBuilder
{
    public static readonly string[] CategoryOrder = ["Processor", "Graphics", "Memory", "Storage", "Network", "Motherboard", "Displays", "Devices with problems", "Other devices"];
    private static readonly string[] OtherClasses = ["MEDIA", "SCSIAdapter", "HDC", "USB", "Bluetooth", "Camera", "Image"];
    private const double BusyGpuPercent = 30;
    private const double BusyDiskPercent = 20;
    private static readonly Regex PciLocationPattern = new(
        @"PCI bus\s+(\d+),\s*device\s+(\d+),\s*function\s+(\d+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly Dictionary<string, (double Minimum, double Maximum, double Sum, long Count)> history = [];
    private readonly Dictionary<string, Queue<double>> recent = [];
    private const int RecentSamples = 120;
    private readonly Dictionary<string, double> errorBaselines = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> fullSpeedSeen = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Devices whose PCIe link should be re-read every sample.</summary>
    public static IEnumerable<string> LinkDevices(HardwareInventory inventory) => inventory.Devices
        .Where(device => device.Link is not null && !device.Class.Equals("System", StringComparison.OrdinalIgnoreCase))
        .Select(device => device.InstanceId);

    public IReadOnlyList<HardwareComponent> Build(HardwareInventory inventory, MonitorSnapshot? snapshot, HardwareCounterSample counters,
        CpuPowerPolicy? powerPolicy = null)
    {
        buildingInventory = inventory;
        var components = new List<HardwareComponent>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var system = snapshot?.System;
        var drivers = snapshot?.Drivers ?? [];
        PcieLink? LiveLink(HardwareDevice? device) => device is null ? null : counters.Links.GetValueOrDefault(device.InstanceId) ?? device.Link;

        components.Add(Processor(inventory, snapshot, powerPolicy, drivers, used));

        var adapters = inventory.Devices.Where(device => device.Class.Equals("Display", StringComparison.OrdinalIgnoreCase) && device.IsPci)
            .OrderByDescending(device => device.DedicatedMemoryBytes ?? 0).ToList();
        var nvidiaAdapterCount = adapters.Count(device => device.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase));
        for (var index = 0; index < adapters.Count; index++)
        {
            used.Add(adapters[index].InstanceId);
            components.Add(Graphics(adapters[index], adapters.Count == 1 ? system : null, LiveLink(adapters[index]), drivers,
                snapshot, nvidiaAdapterCount));
        }

        components.Add(Memory(inventory, system, snapshot?.HardwareErrors));

        foreach (var disk in inventory.Disks)
        {
            var device = inventory.Device(disk.InstanceId);
            var controller = inventory.Device(device?.PciParentInstanceId);
            if (device is not null)
            {
                used.Add(device.InstanceId);
            }

            if (controller is not null)
            {
                used.Add(controller.InstanceId);
            }

            components.Add(Disk(disk, device, controller, LiveLink(controller), counters, drivers));
        }

        foreach (var adapter in inventory.Adapters)
        {
            var device = inventory.Device(adapter.InstanceId);
            if (device is not null)
            {
                used.Add(device.InstanceId);
            }

            components.Add(Network(adapter, device, LiveLink(device), counters, drivers));
        }

        components.Add(Board(inventory.Board, system));

        foreach (var display in inventory.Displays)
        {
            components.Add(Display(display));
        }

        foreach (var device in inventory.Devices.Where(device => device.ProblemCode != 0))
        {
            used.Add(device.InstanceId);
            components.Add(ProblemDevice(device));
        }

        foreach (var device in inventory.Devices.Where(device => !used.Contains(device.InstanceId) &&
            OtherClasses.Contains(device.Class, StringComparer.OrdinalIgnoreCase) && IsPhysical(device) &&
            !(device.Class.Equals("USB", StringComparison.OrdinalIgnoreCase) && !device.IsPci)))
        {
            components.Add(OtherDevice(device, LiveLink(device), drivers));
        }

        return components.Select(WithHistory)
            .OrderBy(component => Array.IndexOf(CategoryOrder, component.Category))
            .ThenBy(component => component.Category == "Other devices" ? component.Name : "", StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>Hardware on a physical bus; excludes software-enumerated nodes (Bluetooth services, virtual audio, ROOT\ devices).</summary>
    private static bool IsPhysical(HardwareDevice device) =>
        device.IsPci || device.InstanceId.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase) ||
        device.InstanceId.StartsWith(@"HDAUDIO\", StringComparison.OrdinalIgnoreCase);

    private static HardwareComponent Processor(HardwareInventory inventory, MonitorSnapshot? snapshot, CpuPowerPolicy? policy,
        IReadOnlyList<DriverRow> drivers, HashSet<string> used)
    {
        var processor = inventory.Processor;
        var system = snapshot?.System;
        var readings = new List<HardwareReading>();
        var facts = new List<HardwareFact>();
        var observations = new List<HardwareObservation>();
        if (system is not null)
        {
            Add(readings, "Load", system.CpuLoadAvailable, system.CpuLoadPercent, "%", Heat.Load);
            Add(readings, "Busiest core load", system.MaxCoreLoadAvailable, system.MaxCoreLoadPercent, "%", Heat.CoreLoad);
            Add(readings, "Clock", system.CpuClockAvailable, system.CpuClockMHz, "MHz");
            Add(readings, "Fastest core clock", system.CpuCoreClocksAvailable && system.CpuMaxActiveCoreMHz > 0, system.CpuMaxActiveCoreMHz, "MHz");
            Add(readings, "Busiest core clock", system.CpuCoreClocksAvailable && system.CpuBusiestCoreActiveMHz > 0, system.CpuBusiestCoreActiveMHz, "MHz");
            if (system.CpuCoreClocksAvailable && system.CpuCoreActiveMHz is { } activeClocks)
            {
                for (var index = 0; index < activeClocks.Length; index++)
                {
                    var activeClock = activeClocks[index];
                    readings.Add(new HardwareReading(
                        $"Logical CPU {index} active clock",
                        double.IsFinite(activeClock) && activeClock > 0 ? activeClock : double.NaN,
                        "MHz",
                        0));
                }
            }

            Add(readings, "Speed allowed by limits", system.CpuPerformanceLimitAvailable, system.CpuPerformanceLimitPercent, "%", Heat.CpuLimit);
            Add(readings, "Temperature", system.CpuTemperatureAvailable, system.CpuTemperatureCelsius, "°C", Heat.CpuTemperature);
            Add(readings, "Hottest CCD", system.CpuCcdTemperatureAvailable, system.CpuCcdTemperatureMaxCelsius, "°C", Heat.CpuTemperature);
            Add(readings, "Thermal headroom", system.CpuThermalHeadroomCelsius is not null, system.CpuThermalHeadroomCelsius ?? 0, "°C", Heat.ThermalHeadroom);
            Add(readings, "Package power", system.CpuPackagePowerAvailable, system.CpuPackagePowerWatts, "W");
            if (system.CpuPowerLimitsAvailable)
            {
                Add(readings, "Socket power (PPT)", true, system.CpuPptWatts, "W");
                Add(readings, "Sustained current (TDC)", true, system.CpuTdcAmps, "A");
                Add(readings, "Peak current (EDC)", true, system.CpuEdcAmps, "A");
                if (system.CpuPowerLimitUse is { } use)
                {
                    Add(readings, $"Closest to its limit ({use.Name})", true, use.Percent, "%", Heat.PowerLimitUse);
                }
            }

            var interrupt = snapshot!.KernelMaxCoreInterruptPercent ?? (system.MaxCoreDpcIsrAvailable ? system.MaxCoreDpcIsrPercent : (double?)null);
            Add(readings, "Busiest CPU in DPC + ISR", interrupt is not null, interrupt ?? 0, "%", Heat.DpcCorePercent);

            if (system.CpuThermalHeadroomCelsius is < 5 and var headroom)
            {
                observations.Add(new(Severity.Warning, $"Only {headroom:0} °C below the firmware thermal limit ({system.CpuThermalLimitCelsius:0} °C); the CPU will lower clocks to stay under it."));
            }

            if (system.CpuPowerLimitUse is { Percent: >= 98 } limit)
            {
                observations.Add(new(Severity.Warning, $"{limit.Name} is at {limit.Percent:0}% of its firmware limit; clocks are being held back by power delivery."));
            }

            if (system.SaturatedCoreActiveMHz is { } saturated && system.CpuCoreBaseMHz > 0 && saturated < system.CpuCoreBaseMHz * Heat.SaturatedCoreBelowBaseFraction)
            {
                observations.Add(new(Severity.Warning, $"A fully busy core runs at {saturated:0} MHz, below its {system.CpuCoreBaseMHz:0} MHz base clock; something outside the workload is limiting it."));
            }

            // Utility falls with the limit, so gate on busy time or the notice hides the heaviest throttling.
            if (system.CpuPerformanceLimitAvailable && (snapshot.MachineBusyPercent ?? (system.CpuLoadAvailable ? system.CpuLoadPercent : null)) is >= 50 and var busyLoad
                && system.CpuPerformanceLimitPercent < 80)
            {
                observations.Add(new(Severity.Notice, $"{busyLoad:0}% busy, the CPU delivers {system.CpuPerformanceLimitPercent:0}% of its nominal performance."));
            }

            if (interrupt is { } dpc && Heat.DpcCorePercent.Severity(dpc) >= Severity.Warning)
            {
                var top = drivers.OrderByDescending(driver => driver.CorePercent).FirstOrDefault();
                observations.Add(new(Severity.Warning, $"The busiest CPU spends {dpc:0.0}% of its time in DPC/ISR; work scheduled on that CPU waits." +
                    (top is null ? "" : $" {top.FileName} has the highest recent total across CPUs, not necessarily on that CPU.")));
            }
        }

        if (snapshot?.CpuGaps is { } gaps)
        {
            Add(readings, "Hidden stalls (1 min)", true, gaps.UnexplainedLastMinute, "", Heat.HiddenStalls);
            Add(readings, "Worst hidden stall (1 min)", true, gaps.WorstUnexplainedUsLastMinute, "µs", Heat.HiddenStallUs);
            facts.Add(new("Hidden stalls since start", gaps.GapsTotal == 0 ? "none" :
                $"{gaps.UnexplainedTotal:#,0} unexplained of {gaps.GapsTotal:#,0} probe interruptions" +
                (gaps.WorstEverTime is { } worstAt ? $"; worst {gaps.WorstEverUs:0} µs on CPU {gaps.WorstEverCpu} at {worstAt:T}" : "")));
            if (Heat.HiddenStallUs.Severity(gaps.WorstUnexplainedUsLastMinute) >= Severity.Warning)
            {
                var cpus = string.Join(", ", gaps.UnexplainedByCpuLastMinute.OrderByDescending(pair => pair.Value).Take(3).Select(pair => $"CPU {pair.Key} ×{pair.Value}"));
                observations.Add(new(Severity.Warning,
                    $"A real-time probe thread was frozen for up to {gaps.WorstUnexplainedUsLastMinute:0} µs with no DPC/ISR on that core ({cpus}). " +
                    "Causes outside Windows' view: firmware SMIs, the hypervisor (VBS/Hyper-V), or a higher-priority real-time thread."));
            }
        }

        var errors = snapshot?.HardwareErrors?.Events.Where(error => error.Kind is HardwareErrorKind.CorrectedMachineCheck or HardwareErrorKind.Fatal).ToList() ?? [];
        if (errors.Count > 0)
        {
            observations.Add(new(errors.Any(error => !error.Corrected) ? Severity.Problem : Severity.Warning,
                $"{errors.Count} CPU machine-check error(s) logged by WHEA in the last {snapshot!.HardwareErrors!.WindowDays} days. Latest: {errors[^1].Describe()}."));
        }

        if (policy?.BoostMode == 0)
        {
            observations.Add(new(Severity.Warning, "Processor boost is disabled in the active power plan; the CPU cannot exceed its base clock."));
        }

        if (policy?.MaximumState is < 100 and var maximum)
        {
            observations.Add(new(Severity.Warning, $"The active power plan caps the processor at {maximum}% of its maximum state."));
        }

        if (processor is not null)
        {
            facts.Add(new("Model", processor.Name));
            facts.Add(new("Cores / threads", $"{processor.Cores} / {processor.LogicalProcessors}"));
            if (processor.MaximumClockMHz > 0)
            {
                facts.Add(new("Rated clock", HardwareReading.Format(processor.MaximumClockMHz, "MHz")));
            }

            if (system is { CpuCoreBaseMHz: > 0 })
            {
                facts.Add(new("Base clock (measured reference)", HardwareReading.Format(system.CpuCoreBaseMHz, "MHz")));
            }

            if (processor.L2Bytes > 0)
            {
                facts.Add(new("L2 cache", ByteUnits.Size(processor.L2Bytes)));
            }

            if (processor.L3Bytes > 0)
            {
                facts.Add(new("L3 cache", ByteUnits.Size(processor.L3Bytes)));
            }

            if (!string.IsNullOrWhiteSpace(processor.Socket))
            {
                facts.Add(new("Socket", processor.Socket));
            }
        }

        if (system is not null)
        {
            if (system.CpuThermalLimitAvailable)
            {
                facts.Add(new("Thermal limit", $"{system.CpuThermalLimitCelsius:0} °C"));
            }

            if (system.CpuPowerLimitsAvailable)
            {
                facts.Add(new("Power limits", system.CpuPowerLimitsBoardUnlimited ? "Board-unlimited"
                    : $"PPT {Limit(system.CpuPptLimitWatts, "W")}, TDC {Limit(system.CpuTdcLimitAmps, "A")}, EDC {Limit(system.CpuEdcLimitAmps, "A")}"));
            }

            if (!string.IsNullOrWhiteSpace(system.CpuTemperatureSource))
            {
                facts.Add(new("Temperature source", system.CpuTemperatureSource));
            }
        }

        if (policy is not null)
        {
            facts.Add(new("Power plan", policy.Scheme ?? "Unknown"));
            if (policy.BoostMode is { } boost)
            {
                facts.Add(new("Boost mode", boost switch { 0 => "Disabled", 1 => "Enabled", 2 => "Aggressive", 3 => "Efficient enabled", 4 => "Efficient aggressive", _ => boost.ToString(CultureInfo.InvariantCulture) }));
            }
        }

        var driverDevice = inventory.Devices.FirstOrDefault(device => device.Class.Equals("Processor", StringComparison.OrdinalIgnoreCase));
        if (driverDevice is not null)
        {
            foreach (var device in inventory.Devices.Where(device => device.Class.Equals("Processor", StringComparison.OrdinalIgnoreCase)))
            {
                used.Add(device.InstanceId);
            }

            DriverFacts(facts, driverDevice);
            DriverEvidence(readings, observations, driverDevice, drivers);
        }

        var summary = Join(
            Reading(readings, "Load") is { } load ? $"{load.Value:0}% load" : null,
            Reading(readings, "Temperature") is { } temperature ? temperature.Text : null,
            Reading(readings, "Fastest core clock") is { } clock ? clock.Text : null,
            processor is null ? null : $"{processor.Cores}C/{processor.LogicalProcessors}T");
        return new HardwareComponent("cpu", "Processor", processor?.Name ?? "Processor", summary, readings, facts, observations);
    }

    private HardwareComponent Graphics(HardwareDevice device, OverlayTelemetry? system, PcieLink? link, IReadOnlyList<DriverRow> drivers,
        MonitorSnapshot? snapshot, int nvidiaAdapterCount)
    {
        var driverEvents = snapshot?.GpuDriverEvents;
        var gpuSamples = snapshot is { GpuStates.Count: > 0 } gpuSnapshot
            ? gpuSnapshot.GpuStates
            : snapshot?.GpuState is { } one ? [one] : [];
        var gpuState = device.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
            ? MatchGpuSample(device, gpuSamples, nvidiaAdapterCount)
            : null;
        var readings = new List<HardwareReading>();
        var facts = new List<HardwareFact>();
        var observations = new List<HardwareObservation>();
        var windowsGpu = snapshot?.GpuAdapters.FirstOrDefault(sample =>
            string.Equals(sample.Adapter.InstanceId, device.InstanceId, StringComparison.OrdinalIgnoreCase));
        if (windowsGpu is not null)
        {
            Add(readings, "Load", windowsGpu.LoadPercent.HasValue, windowsGpu.LoadPercent ?? 0, "%", Heat.Load);
            Add(readings, "Dedicated memory used", windowsGpu.DedicatedUsedBytes.HasValue, windowsGpu.DedicatedUsedBytes ?? 0, "B");
            Add(readings, "Shared memory used", windowsGpu.SharedUsedBytes.HasValue, windowsGpu.SharedUsedBytes ?? 0, "B");
            foreach (var engine in windowsGpu.Engines.OrderBy(engine => engine.Key, StringComparer.Ordinal))
                Add(readings, engine.Key, engine.Value.HasValue, engine.Value ?? 0, "%", Heat.Load);
            facts.Add(new("Adapter LUID", windowsGpu.Adapter.Id));
            facts.Add(new("Shared memory limit", ByteUnits.Size(windowsGpu.Adapter.SharedCapacityBytes)));
            facts.Add(new("Live telemetry", "Windows WDDM adapter counters"));
            facts.Add(new("Sensors", windowsGpu.SensorStatus));
            foreach (var sensor in windowsGpu.Sensors)
            {
                var name = $"{sensor.Name} ({sensor.Kind})";
                Add(readings, name, sensor.Value.HasValue, sensor.Value ?? 0, sensor.Unit);
            }
        }
        if (system is not null && gpuState is null && windowsGpu is null)
        {
            Add(readings, "Load", system.GpuLoadAvailable, system.GpuLoadPercent, "%", Heat.Load);
            Add(readings, "Temperature", system.GpuTemperatureAvailable, system.GpuTemperatureCelsius, "°C", Heat.GpuTemperature);
            Add(readings, "Clock", system.GpuClockAvailable, system.GpuClockMHz, "MHz");
            Add(readings, "Power (of limit)", system.GpuPowerAvailable, system.GpuPowerPercent, "%", Heat.GpuPower);
            Add(readings, "Fan", system.GpuFanAvailable, system.GpuFanRpm, "RPM");
            Add(readings, "Video memory used", system.VramUsedAvailable, ByteUnits.FromMebibytes(system.VramUsedMB), "B");
            if (system.VramUsedAvailable && system.VramTotalMB > 0)
            {
                Add(readings, "Video memory use", true, system.VramUsedMB / system.VramTotalMB * 100, "%", Heat.Memory);
            }
        }

        var gpuLoad = windowsGpu?.LoadPercent ?? gpuState?.UtilizationPercent ??
            (windowsGpu is null && system is { GpuLoadAvailable: true } ? system.GpuLoadPercent : (double?)null);
        var busy = gpuLoad >= BusyGpuPercent;
        LinkEvidence(readings, facts, observations, device, link, busy, gpuLoad is { } measuredLoad ? $"{measuredLoad:0}% GPU load" : null,
            gpuState?.PcieReceiveBytesPerSecond, gpuState?.PcieTransmitBytesPerSecond);
        if (device.DedicatedMemoryBytes is > 0 and var memory)
        {
            facts.Insert(0, new("Dedicated memory", ByteUnits.Size(memory)));
        }

        DriverFacts(facts, device);
        DriverEvidence(readings, observations, device, drivers);
        if (snapshot is { } gpuSnapshotForChanges && gpuState is { } nvml)
        {
            int? changes = gpuSnapshotForChanges.GpuStateChangesLastMinuteByIndex.TryGetValue(nvml.Index, out var count)
                ? count
                : gpuSnapshotForChanges.GpuStates.Count == 0 && gpuSnapshotForChanges.GpuState?.Index == nvml.Index
                    ? gpuSnapshotForChanges.GpuStateChangesLastMinute
                    : null;
            long? replays = gpuSnapshotForChanges.GpuPcieReplaysSinceStartByIndex.TryGetValue(nvml.Index, out var replayCount)
                ? replayCount
                : gpuSnapshotForChanges.GpuStates.Count == 0 && gpuSnapshotForChanges.GpuState?.Index == nvml.Index
                    ? gpuSnapshotForChanges.GpuPcieReplaysSinceStart
                    : null;
            NvmlEvidence(readings, facts, observations, nvml, changes, replays, windowsGpu);
        }

        if (driverEvents is { Available: true })
        {
            facts.Add(new($"Driver resets/errors ({driverEvents.WindowDays} d)", driverEvents.Events.Count == 0 ? "none" :
                $"{driverEvents.Resets} resets, {driverEvents.Exceptions} Xid, {driverEvents.Events.Count} total"));
            if (driverEvents.Events.Count > 0)
            {
                observations.Add(new(driverEvents.Resets > 0 ? Severity.Problem : Severity.Warning, driverEvents.Breakdown()));
            }
        }

        var summary = Join(
            Reading(readings, "Load") is { } load ? $"{load.Value:0}% load" : null,
            Reading(readings, "Temperature")?.Text,
            link?.CurrentText,
            device.DedicatedMemoryBytes is > 0 ? ByteUnits.Size(device.DedicatedMemoryBytes.Value) : null);
        return new HardwareComponent(Id(device), "Graphics", device.Name, summary, readings, facts, observations);
    }

    public static NvmlGpuSample? MatchGpuSample(HardwareDevice device, IReadOnlyList<NvmlGpuSample> samples, int nvidiaAdapterCount)
    {
        if (!device.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) return null;
        if (samples.Count == 0) return null;
        if (samples.Count == 1 && nvidiaAdapterCount == 1) return samples[0];
        if (TryNvmlPciAddress(samples, out var byAddress) &&
            TryPciLocation(device.Location, out var location) &&
            byAddress.TryGetValue(location, out var sample))
            return sample;
        return null;
    }

    public static NvmlGpuSample? MatchGpuSample(WindowsGpuAdapter adapter, IReadOnlyList<NvmlGpuSample> samples, int nvidiaAdapterCount) =>
        MatchGpuSample(new HardwareDevice(adapter.InstanceId ?? adapter.Id, adapter.Name, "Display", null, null,
            null, null, null, null, adapter.Location, 0, null), samples, nvidiaAdapterCount);

    private static bool TryNvmlPciAddress(IReadOnlyList<NvmlGpuSample> samples,
        out Dictionary<(int Bus, int Device, int Function), NvmlGpuSample> devices)
    {
        devices = [];
        foreach (var sample in samples)
        {
            var parts = sample.BusId?.Split(':');
            var address = parts?.LastOrDefault()?.Split('.');
            if (parts is not { Length: >= 3 } || address is not { Length: 2 } ||
                !int.TryParse(parts[^2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var bus) ||
                !int.TryParse(address[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var device) ||
                !int.TryParse(address[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var function))
                continue;
            devices[(bus, device, function)] = sample;
        }

        return devices.Count > 0;
    }

    private static bool TryPciLocation(string? text, out (int Bus, int Device, int Function) address)
    {
        address = default;
        if (text is null) return false;
        var match = PciLocationPattern.Match(text);
        return match.Success &&
            int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out address.Bus) &&
            int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out address.Device) &&
            int.TryParse(match.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out address.Function);
    }

    private static void NvmlEvidence(List<HardwareReading> readings, List<HardwareFact> facts, List<HardwareObservation> observations,
        NvmlGpuSample gpu, int? stateChangesLastMinute, long? replaysSinceStart, WindowsGpuSample? windowsGpu)
    {
        if (windowsGpu is null)
            Add(readings, "Load", gpu.UtilizationPercent.HasValue, gpu.UtilizationPercent ?? 0, "%", Heat.Load);
        var temperature = windowsGpu is null ? gpu.TemperatureCelsius : windowsGpu.PreferSensor("GPU Core", "Temperature", "C", gpu.TemperatureCelsius)?.Value;
        var graphicsClock = windowsGpu is null ? gpu.GraphicsClockMHz : windowsGpu.PreferSensor("GPU Core", "Clock", "MHz", gpu.GraphicsClockMHz)?.Value;
        var memoryClock = windowsGpu is null ? gpu.MemoryClockMHz : windowsGpu.PreferSensor("GPU Memory", "Clock", "MHz", gpu.MemoryClockMHz)?.Value;
        Add(readings, "Temperature", temperature.HasValue, temperature ?? 0, "°C", Heat.GpuTemperature);
        Add(readings, "Graphics clock", graphicsClock.HasValue, graphicsClock ?? 0, "MHz");
        Add(readings, "Memory controller load", gpu.MemoryUtilizationPercent.HasValue, gpu.MemoryUtilizationPercent ?? 0, "%", Heat.Load);
        if (gpu.MemoryUsedBytes.HasValue && gpu.MemoryTotalBytes is > 0)
        {
            Add(readings, "Video memory used", true, gpu.MemoryUsedBytes.Value, "B");
            Add(readings, "Video memory use", true, gpu.MemoryUsedBytes.Value / (double)gpu.MemoryTotalBytes.Value * 100, "%", Heat.Memory);
        }

        if (gpu.PerformanceState is { } state)
        {
            Add(readings, "Performance state (P0 = full)", true, state, "P");
        }

        Add(readings, "Memory clock", memoryClock.HasValue, memoryClock ?? 0, "MHz");
        Add(readings, "Board power", gpu.PowerWatts.HasValue, gpu.PowerWatts ?? 0, "W");
        Add(readings, "Fan", gpu.FanPercent.HasValue, gpu.FanPercent ?? 0, "%");
        if (gpu.PowerWatts.HasValue && gpu.PowerLimitWatts is > 0)
        {
            Add(readings, "Power (of limit)", true, gpu.PowerWatts.Value / gpu.PowerLimitWatts.Value * 100, "%", Heat.GpuPower);
        }
        if (stateChangesLastMinute is { } changes)
        {
            Add(readings, "P-state / memory clock changes (1 min)", true, changes, "");
        }

        if (gpu.PowerLimitWatts is { } limit)
        {
            facts.Add(new("Power limit", $"{limit:0} W"));
        }

        if (gpu.PcieGeneration is { } generation && gpu.PcieWidth is { } width)
        {
            facts.Add(new("PCIe link (NVML)", $"Gen {generation} x{width}" +
                (gpu.PcieMaxGeneration is { } maxGeneration && gpu.PcieMaxWidth is { } maxWidth ? $" (max Gen {maxGeneration} x{maxWidth})" : "")));
        }

        if (replaysSinceStart is { } replays)
        {
            facts.Add(new("PCIe replays since start", $"{replays:#,0}"));
            if (replays > 0)
            {
                observations.Add(new(Severity.Warning, $"{replays:#,0} PCIe packet replays since start: the link to the GPU is retransmitting. Reseat the card or check the riser/slot."));
            }
        }

        var reasons = gpu.Reasons;
        facts.Add(new("Clock limiters", !gpu.ClockEventReasons.HasValue ? "unavailable"
            : reasons.Count == 0 ? "none" : string.Join(", ", reasons)));
        if (gpu.Throttled)
        {
            observations.Add(new(Severity.Notice, $"GPU clocks are being held down right now: {string.Join(", ", reasons)}."));
        }
    }

    private static HardwareComponent Memory(HardwareInventory inventory, OverlayTelemetry? system, HardwareErrorSummary? errors)
    {
        var readings = new List<HardwareReading>();
        var facts = new List<HardwareFact>();
        var observations = new List<HardwareObservation>();
        var modules = inventory.Memory;
        var total = modules.Sum(module => module.CapacityBytes);
        if (system is not null)
        {
            Add(readings, "In use", system.MemoryAvailable, system.MemoryUsedGB * 1024d * 1024 * 1024, "B");
            if (system.MemoryAvailable && system.MemoryTotalGB > 0)
            {
                Add(readings, "Use", true, system.MemoryUsedGB / system.MemoryTotalGB * 100, "%", Heat.Memory);
            }

            Add(readings, "Commit", system.CommitPercentAvailable, system.CommitPercent, "%", Heat.Memory);
            Add(readings, "Page-ins", system.HardFaultsAvailable, system.HardFaultsPerSecond, "/s");
            if (system.CommitPercentAvailable && system.CommitPercent >= 90)
            {
                observations.Add(new(Severity.Warning, $"Commit charge is at {system.CommitPercent:0}% of the limit; allocations will start failing or the page file will grow."));
            }

            if (system.HardFaultsAvailable && Heat.HardFaults.Severity(system.HardFaultsPerSecond) >= Severity.Warning)
            {
                observations.Add(new(Severity.Notice, $"{system.HardFaultsPerSecond:0} pages read from storage per second; mapped-file loads also count and do not alone establish memory pressure."));
            }
        }

        foreach (var module in modules)
        {
            var speed = module.ConfiguredMTs > 0 ? $"{module.ConfiguredMTs} MT/s" : "";
            var rated = module.RatedMTs > 0 && module.RatedMTs != module.ConfiguredMTs ? $" (rated {module.RatedMTs})" : "";
            facts.Add(new(module.Slot.Length > 0 ? module.Slot : "Module", $"{ByteUnits.Size(module.CapacityBytes)} {module.Manufacturer} {module.PartNumber} {speed}{rated}".Replace("  ", " ").Trim()));
            if (module.ConfiguredMTs > 0 && module.RatedMTs > 0 && module.ConfiguredMTs < module.RatedMTs)
            {
                observations.Add(new(Severity.Notice, $"{module.Slot} runs at {module.ConfiguredMTs} MT/s, below the {module.RatedMTs} MT/s it reports as rated."));
            }
        }

        var parts = modules.Select(module => module.PartNumber).Where(part => !string.IsNullOrWhiteSpace(part)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (parts.Count > 1)
        {
            observations.Add(new(Severity.Notice, $"Mixed memory kits ({string.Join(", ", parts)}); timings fall back to what every module supports."));
        }

        var speeds = modules.Select(module => module.ConfiguredMTs).Where(speed => speed > 0).Distinct().ToList();
        if (speeds.Count > 1)
        {
            observations.Add(new(Severity.Notice, $"Modules report different configured speeds ({string.Join(", ", speeds)} MT/s)."));
        }

        var memoryErrors = errors?.Events.Where(error => error.Kind == HardwareErrorKind.CorrectedMemory).ToList() ?? [];
        if (memoryErrors.Count > 0)
        {
            observations.Add(new(Severity.Warning, $"{memoryErrors.Count} corrected memory error(s) logged by WHEA in the last {errors!.WindowDays} days. Latest: {memoryErrors[^1].Describe()}."));
        }

        if (modules.Count > 0)
        {
            facts.Insert(0, new("Installed", $"{ByteUnits.Size(total)} in {modules.Count} module(s)"));
        }

        var summary = Join(
            total > 0 ? ByteUnits.Size(total) : null,
            speeds.Count > 0 ? $"{speeds.Max()} MT/s" : null,
            Reading(readings, "Use") is { } use ? $"{use.Value:0}% used" : null);
        return new HardwareComponent("memory", "Memory", modules.Count > 0 ? $"{modules.Count} × {ByteUnits.Size(modules[0].CapacityBytes)} {modules[0].Manufacturer}".Trim() : "Memory",
            summary, readings, facts, observations);
    }

    private HardwareComponent Disk(PhysicalDiskInfo disk, HardwareDevice? device, HardwareDevice? controller, PcieLink? link,
        HardwareCounterSample counters, IReadOnlyList<DriverRow> drivers)
    {
        var readings = new List<HardwareReading>();
        var facts = new List<HardwareFact>();
        var observations = new List<HardwareObservation>();
        var live = counters.Disks.GetValueOrDefault(disk.Number);
        if (live is not null)
        {
            Add(readings, "Active time", true, live.ActivePercent, "%", Heat.Load);
            Add(readings, "Read latency", live.MeasuredReadLatencyMs.HasValue, live.MeasuredReadLatencyMs ?? 0, "ms", Heat.DiskLatency);
            Add(readings, "Write latency", live.MeasuredWriteLatencyMs.HasValue, live.MeasuredWriteLatencyMs ?? 0, "ms", Heat.DiskLatency);
            Add(readings, "Read", true, live.ReadBytesPerSecond, "B/s");
            Add(readings, "Write", true, live.WriteBytesPerSecond, "B/s");
            Add(readings, "Queue length", true, live.QueueLength, "");
            var worst = new[] { live.MeasuredReadLatencyMs, live.MeasuredWriteLatencyMs }.OfType<double>().DefaultIfEmpty(0).Max();
            if (live.ActivePercent >= 5 && Heat.DiskLatency.Severity(worst) >= Severity.Warning)
            {
                observations.Add(new(Severity.Warning, $"Read or write requests averaged {worst:0} ms while the disk was {live.ActivePercent:0}% busy; activity on this disk may be affected."));
            }
        }

        if (counters.Reliability.GetValueOrDefault(disk.Number) is { } reliability)
        {
            Add(readings, "Temperature", reliability.TemperatureCelsius is not null, reliability.TemperatureCelsius ?? 0, "°C", new HeatScale(50, 75));
            Add(readings, "Wear", reliability.WearPercent is not null, reliability.WearPercent ?? 0, "%", new HeatScale(50, 95));
            Add(readings, "Uncorrected read errors", reliability.ReadErrorsUncorrected is not null, reliability.ReadErrorsUncorrected ?? 0, "", new HeatScale(0, 1));
            Add(readings, "Uncorrected write errors", reliability.WriteErrorsUncorrected is not null, reliability.WriteErrorsUncorrected ?? 0, "", new HeatScale(0, 1));
            if (reliability.PowerOnHours is { } hours)
            {
                facts.Add(new("Power-on time", $"{hours:0} h ({hours / 24 / 365:0.0} years)"));
            }

            if (reliability.MaximumTemperatureCelsius is { } maximum)
            {
                facts.Add(new("Maximum operating temperature", $"{maximum:0} °C"));
                if (reliability.TemperatureCelsius is { } temperature && temperature >= maximum - 5)
                {
                    observations.Add(new(Severity.Warning, $"Drive is at {temperature:0} °C, within 5 °C of its reported maximum operating temperature of {maximum:0} °C."));
                }
            }

            if (reliability.WearPercent is >= 90 and var wear)
            {
                observations.Add(new(Severity.Warning, $"Drive reports {wear:0}% of its rated write endurance used."));
            }

            var uncorrected = (reliability.ReadErrorsUncorrected ?? 0) + (reliability.WriteErrorsUncorrected ?? 0);
            if (uncorrected > 0)
            {
                observations.Add(new(Severity.Problem, $"Drive reports {uncorrected:0} uncorrected read/write error(s); data on it is at risk."));
            }
        }

        if (!disk.Health.Equals("Healthy", StringComparison.OrdinalIgnoreCase))
        {
            observations.Add(new(disk.Health == "Unhealthy" ? Severity.Problem : Severity.Warning, $"Windows reports the drive's health as {disk.Health}."));
        }

        facts.Add(new("Bus / media", $"{disk.Bus} {disk.Media}"));
        facts.Add(new("Capacity", ByteUnits.Size(disk.SizeBytes)));
        facts.Add(new("Health", disk.Health));
        if (!string.IsNullOrWhiteSpace(disk.Firmware))
        {
            facts.Add(new("Firmware", disk.Firmware));
        }

        if (live is { Volumes.Length: > 0 })
        {
            facts.Add(new("Volumes", live.Volumes));
        }

        facts.Add(new("Disk number", disk.Number.ToString(CultureInfo.InvariantCulture)));
        if (controller is not null)
        {
            facts.Add(new("Controller", controller.Name));
            var busy = live is not null && live.ActivePercent >= BusyDiskPercent;
            LinkEvidence(readings, facts, observations, controller, link, busy, live is null ? null : $"{live.ActivePercent:0}% active");
            DriverFacts(facts, controller);
            DriverEvidence(readings, observations, controller, drivers);
        }
        else if (device is not null)
        {
            DriverFacts(facts, device);
            DriverEvidence(readings, observations, device, drivers);
        }

        var summary = Join($"{disk.Bus} {disk.Media}", ByteUnits.Size(disk.SizeBytes), live is null ? null : $"{live.ActivePercent:0}% active",
            Reading(readings, "Temperature")?.Text);
        return new HardwareComponent($"disk:{disk.Number}", "Storage", $"{string.Join(' ', disk.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries))} (disk {disk.Number})",
            summary, readings, facts, observations);
    }

    private HardwareComponent Network(NetworkAdapterInfo adapter, HardwareDevice? device, PcieLink? link, HardwareCounterSample counters,
        IReadOnlyList<DriverRow> drivers)
    {
        var readings = new List<HardwareReading>();
        var facts = new List<HardwareFact>();
        var observations = new List<HardwareObservation>();
        var instance = HardwareCounters.InstanceName(adapter.Name);
        var live = counters.Adapters.GetValueOrDefault(instance);
        var bandwidth = live?.BandwidthBitsPerSecond ?? adapter.LinkBitsPerSecond;
        if (live is not null)
        {
            Add(readings, "Receive", true, live.ReceiveBytesPerSecond, "B/s");
            Add(readings, "Send", true, live.SendBytesPerSecond, "B/s");
            if (adapter.Connected && bandwidth is > 0)
            {
                Add(readings, "Utilisation", true, Math.Max(live.ReceiveBytesPerSecond, live.SendBytesPerSecond) * 8 / bandwidth.Value * 100, "%", Heat.Load);
            }

            var receiveErrors = SinceStart($"{instance}|rx", live.ReceiveErrors);
            var sendErrors = SinceStart($"{instance}|tx", live.SendErrors);
            var discards = SinceStart($"{instance}|drop", live.ReceiveDiscards);
            Add(readings, "Receive errors since start", true, receiveErrors, "", new HeatScale(0, 100));
            Add(readings, "Send errors since start", true, sendErrors, "", new HeatScale(0, 100));
            Add(readings, "Discarded packets since start", true, discards, "", new HeatScale(0, 1000));
            var knownErrors = (double.IsFinite(receiveErrors) ? receiveErrors : 0) +
                (double.IsFinite(sendErrors) ? sendErrors : 0);
            static string ErrorText(double value) => double.IsFinite(value) ? $"{value:0}" : "unavailable";
            if (knownErrors > 0)
            {
                observations.Add(new(knownErrors >= 100 ? Severity.Warning : Severity.Notice,
                    $"{knownErrors:0} observed packet errors since the app started ({ErrorText(receiveErrors)} received, {ErrorText(sendErrors)} sent); corrupted frames may require retransmission, which adds latency."));
            }

            facts.Add(new("Errors since boot", $"{ErrorText(live.ReceiveErrors)} received, {ErrorText(live.SendErrors)} sent, {ErrorText(live.ReceiveDiscards)} discarded"));
        }

        facts.Add(new("Connection", adapter.ConnectionName ?? "--"));
        facts.Add(new("State", adapter.Connected ? "Connected" : "Disconnected"));
        if (adapter.Connected && bandwidth is > 0)
        {
            facts.Add(new("Link speed", HardwareReading.Format(bandwidth.Value, "bit/s")));
        }

        if (device is not null)
        {
            LinkEvidence(readings, facts, observations, device, link, false, null);
            DriverFacts(facts, device);
            DriverEvidence(readings, observations, device, drivers);
        }

        var summary = adapter.Connected
            ? Join(bandwidth is > 0 ? HardwareReading.Format(bandwidth.Value, "bit/s") : null,
                Join(Reading(readings, "Receive") is { } receive ? $"↓ {receive.Text}" : null,
                    Reading(readings, "Send") is { } send ? $"↑ {send.Text}" : null))
            : "Disconnected";
        return new HardwareComponent($"nic:{adapter.InstanceId ?? adapter.Name}", "Network", adapter.ConnectionName is { Length: > 0 } name ? $"{name} — {adapter.Name}" : adapter.Name,
            summary, readings, facts, observations);
    }

    private static HardwareComponent Board(BoardInfo? board, OverlayTelemetry? system)
    {
        var readings = new List<HardwareReading>();
        var facts = new List<HardwareFact>();
        var observations = new List<HardwareObservation>();
        if (system is not null)
        {
            Add(readings, "Motherboard temperature", system.BoardMotherboardTemperatureAvailable, system.BoardMotherboardTemperatureCelsius, "°C", Heat.MotherboardTemperature);
            Add(readings, "CPU socket temperature", system.BoardCpuSocketTemperatureAvailable, system.BoardCpuSocketTemperatureCelsius, "°C", Heat.CpuTemperature);
            foreach (var fan in system.BoardFans ?? [])
            {
                Add(readings, fan.Name, true, fan.Rpm, "RPM");
            }

            var outOfTolerance = system.BoardRailsOutOfTolerance;
            foreach (var rail in system.BoardVoltages ?? [])
            {
                var bad = outOfTolerance.Any(item => item.Name == rail.Name);
                readings.Add(new HardwareReading(rail.Name, rail.Volts, "V", bad ? 1 : 0));
            }

            foreach (var (name, volts, nominal) in outOfTolerance)
            {
                observations.Add(new(Severity.Warning, $"{name} rail reads {volts:0.00} V, {Math.Abs(volts - nominal) / nominal * 100:0}% from nominal {nominal:0.0} V."));
            }

            if (system.BoardStoppedFans is { Length: > 0 } stopped)
            {
                observations.Add(new(Severity.Notice, $"Fan header(s) report 0 RPM after earlier nonzero readings: {string.Join(", ", stopped)}. Tachometer readings alone do not establish whether a fan is expected to run or cooling has failed."));
            }

            if (!string.IsNullOrWhiteSpace(system.BoardSensorChip))
            {
                facts.Add(new("Sensor chip", system.BoardSensorChip));
            }
        }

        if (board is not null)
        {
            facts.Insert(0, new("Board", $"{board.Manufacturer} {board.Product}".Trim()));
            facts.Add(new("BIOS", $"{board.BiosVendor} {board.BiosVersion}".Trim()));
            if (board.BiosDate is { } date)
            {
                facts.Add(new("BIOS date", date.ToString("d", CultureInfo.CurrentCulture)));
            }
        }

        var summary = Join(board?.BiosVersion is { } version ? $"BIOS {version}" : null, Reading(readings, "Motherboard temperature")?.Text);
        return new HardwareComponent("board", "Motherboard", board is null ? system?.BoardName ?? "Motherboard" : $"{board.Manufacturer} {board.Product}".Trim(),
            summary, readings, facts, observations);
    }

    private static HardwareComponent Display(DisplayMode display)
    {
        var observations = new List<HardwareObservation>();
        if (display.MaximumHz > 0 && display.CurrentHz > 0 && display.CurrentHz < display.MaximumHz)
        {
            observations.Add(new(Severity.Warning, $"Running at {display.CurrentHz} Hz but the display supports {display.MaximumHz} Hz at this resolution; motion is less smooth and input feels slower."));
        }

        var facts = new List<HardwareFact>
        {
            new("Resolution", $"{display.Width} × {display.Height}"),
            new("Refresh rate", $"{display.CurrentHz} Hz"),
            new("Highest supported", display.MaximumHz > 0 ? $"{display.MaximumHz} Hz" : "--"),
        };
        return new HardwareComponent($"display:{display.Device}", "Displays", display.Device.TrimStart('\\', '.'),
            $"{display.Width}×{display.Height} @ {display.CurrentHz} Hz", [], facts, observations);
    }

    private static HardwareComponent ProblemDevice(HardwareDevice device)
    {
        var severity = device.ProblemCode == 22 ? Severity.Notice : Severity.Warning;
        var facts = new List<HardwareFact> { new("Class", device.Class), new("Problem code", device.ProblemCode.ToString(CultureInfo.InvariantCulture)) };
        DriverFacts(facts, device);
        return new HardwareComponent(Id(device), "Devices with problems", device.Name, DeviceReader.ProblemText(device.ProblemCode), [], facts,
            [new(severity, $"{device.Name} {DeviceReader.ProblemText(device.ProblemCode)}.")]);
    }

    private HardwareComponent OtherDevice(HardwareDevice device, PcieLink? link, IReadOnlyList<DriverRow> drivers)
    {
        var readings = new List<HardwareReading>();
        var facts = new List<HardwareFact> { new("Class", device.Class) };
        var observations = new List<HardwareObservation>();
        LinkEvidence(readings, facts, observations, device, link, false, null);
        DriverFacts(facts, device);
        DriverEvidence(readings, observations, device, drivers);
        var activity = Reading(readings, "Driver DPC + ISR time");
        return new HardwareComponent(Id(device), "Other devices", device.Name,
            Join(device.Class, device.DriverFile, activity is { Value: > 0 } ? $"{activity.Text} DPC/ISR" : null), readings, facts, observations);
    }

    private const double SaturatedLinkPercent = 80;

    private void LinkEvidence(List<HardwareReading> readings, List<HardwareFact> facts, List<HardwareObservation> observations,
        HardwareDevice device, PcieLink? link, bool busy, string? load, double? toDeviceBytesPerSecond = null, double? fromDeviceBytesPerSecond = null)
    {
        if (link is null || link.CurrentWidth == 0)
        {
            return;
        }

        readings.Add(new HardwareReading("PCIe generation", link.CurrentGeneration, "", link.Slowed && busy ? 0.7 : 0));
        readings.Add(new HardwareReading("PCIe lanes", link.CurrentWidth, "", link.Narrowed ? 0.3 : 0));
        facts.Add(new("PCIe link", $"{link.CurrentText} (supports {link.MaximumText})"));
        facts.Add(new("PCIe bandwidth", $"{ByteUnits.Rate(PcieLink.Bandwidth(link.CurrentGeneration, link.CurrentWidth))} of {ByteUnits.Rate(PcieLink.Bandwidth(link.MaximumGeneration, link.MaximumWidth))} per direction"));
        if (!link.Slowed)
        {
            fullSpeedSeen.Add(device.InstanceId);
        }

        var capacity = PcieLink.Bandwidth(link.CurrentGeneration, link.CurrentWidth);
        double? linkUse = null;
        if (toDeviceBytesPerSecond is { } toDevice && fromDeviceBytesPerSecond is { } fromDevice)
        {
            Add(readings, "PCIe in", true, toDevice, "B/s");
            Add(readings, "PCIe out", true, fromDevice, "B/s");
            if (capacity > 0)
            {
                linkUse = Math.Max(toDevice, fromDevice) / capacity * 100;
                Add(readings, "PCIe link use", true, linkUse.Value, "%", Heat.Load);
            }
        }

        if (linkUse >= SaturatedLinkPercent && !link.Slowed)
        {
            observations.Add(link.Narrowed
                ? new(Severity.Warning, $"PCIe link {linkUse:0}% full at x{link.CurrentWidth} of x{link.MaximumWidth} lanes. Check slot sharing or seating.")
                : new(Severity.Notice, $"PCIe link {linkUse:0}% used."));
        }
        else if (link.Narrowed)
        {
            // A narrower link is configuration, not a demonstrated bottleneck, unless measured traffic fills it.
            observations.Add(new(Severity.Notice, linkUse is { } use
                ? $"Running at x{link.CurrentWidth} of x{link.MaximumWidth} lanes; link {use:0}% used now."
                : $"Running at x{link.CurrentWidth} of x{link.MaximumWidth} lanes. Impact unknown; bus traffic isn't measured."));
        }

        if (link.Slowed && busy)
        {
            observations.Add(new(Severity.Warning,
                $"Stuck at PCIe Gen {link.CurrentGeneration} of {link.MaximumGeneration} while busy ({load}). Check riser, slot or BIOS link speed."));
        }
        else if (link.Slowed)
        {
            observations.Add(new(Severity.Good, fullSpeedSeen.Contains(device.InstanceId)
                ? $"Idling at PCIe Gen {link.CurrentGeneration} to save power (Gen {link.MaximumGeneration} seen)."
                : $"Idling at PCIe Gen {link.CurrentGeneration} of {link.MaximumGeneration}. Normal power saving."));
        }
    }

    private static void DriverEvidence(List<HardwareReading> readings, List<HardwareObservation> observations, HardwareDevice device, IReadOnlyList<DriverRow> drivers)
    {
        if (device.DriverFile is null || drivers.FirstOrDefault(row => row.FileName.Equals(device.DriverFile, StringComparison.OrdinalIgnoreCase)) is not { } row)
        {
            return;
        }

        readings.Add(new HardwareReading("Driver DPCs", row.DpcPerSecond, "/s", 0));
        readings.Add(new HardwareReading("Driver ISRs", row.IsrPerSecond, "/s", 0));
        readings.Add(new HardwareReading("Driver DPC + ISR CPU", row.CorePercent, CpuShare.LogicalCpuUnit, Heat.DpcCorePercent.Level(row.CorePercent)));
        readings.Add(new HardwareReading("Driver longest DPC/ISR (10 s)", row.LongestMs, "ms", Heat.DpcLongestMs.Level(row.LongestMs)));
        if (Heat.DpcLongestMs.Severity(row.LongestMs) >= Severity.Warning)
        {
            observations.Add(new(row.LongestMs >= 4 ? Severity.Problem : Severity.Warning,
                $"{row.FileName} had a {row.LongestMs:0.00} ms DPC/ISR interval in the last 10 s. Threads on that CPU could not run during it; higher-priority interrupts can still occur."));
        }
        else if (Heat.DpcCorePercent.Severity(row.CorePercent) >= Severity.Warning)
        {
            observations.Add(new(Severity.Notice, $"{row.FileName} uses {CpuShare.Format(row.CorePercent)} CPU in DPC/ISR across CPUs; the per-CPU distribution is unknown."));
        }
    }

    [ThreadStatic]
    private static HardwareInventory? buildingInventory;

    private static void DriverFacts(List<HardwareFact> facts, HardwareDevice device)
    {
        if (buildingInventory?.Interrupt(device.InstanceId) is { } interrupt)
        {
            facts.Add(new("Interrupts", interrupt.Summary));
        }

        if (device.DriverFile is not null)
        {
            facts.Add(new("Driver", device.DriverFile));
        }

        if (device.DriverVersion is not null)
        {
            facts.Add(new("Driver version", device.DriverDate is { } date ? $"{device.DriverVersion} ({date:yyyy-MM-dd})" : device.DriverVersion));
        }

        if (device.DriverProvider is not null)
        {
            facts.Add(new("Driver provider", device.DriverProvider));
        }

        if (device.Manufacturer is not null)
        {
            facts.Add(new("Manufacturer", device.Manufacturer));
        }

        if (device.Location is not null)
        {
            facts.Add(new("Location", device.Location));
        }

        facts.Add(new("Instance", device.InstanceId));
    }

    private double SinceStart(string key, double total)
    {
        if (!double.IsFinite(total) || total < 0)
            return double.NaN;
        if (!errorBaselines.TryGetValue(key, out var baseline) || total < baseline)
        {
            errorBaselines[key] = baseline = total;
        }

        return total - baseline;
    }

    private HardwareComponent WithHistory(HardwareComponent component) => component with
    {
        Readings = component.Readings.Select(reading =>
        {
            var key = $"{component.Id}|{reading.Name}";
            var value = reading.Value;
            if (!double.IsFinite(value))
            {
                return reading;
            }

            var entry = history.TryGetValue(key, out var existing)
                ? (Math.Min(existing.Minimum, value), Math.Max(existing.Maximum, value), existing.Sum + value, existing.Count + 1)
                : (value, value, value, 1L);
            history[key] = entry;
            if (!recent.TryGetValue(key, out var samples))
            {
                recent[key] = samples = new Queue<double>(RecentSamples + 1);
            }

            samples.Enqueue(value);
            if (samples.Count > RecentSamples)
            {
                samples.Dequeue();
            }

            return reading with { Minimum = entry.Item1, Maximum = entry.Item2, Average = entry.Item3 / entry.Item4, Recent = samples.ToArray() };
        }).ToList(),
    };

    private static void Add(List<HardwareReading> readings, string name, bool available, double value, string unit, HeatScale? scale = null)
    {
        if (available && double.IsFinite(value))
        {
            readings.Add(new HardwareReading(name, value, unit, scale?.Level(value) ?? 0));
        }
    }

    private static HardwareReading? Reading(List<HardwareReading> readings, string name) => readings.FirstOrDefault(reading => reading.Name == name);

    private static string Join(params string?[] parts) => string.Join(" · ", parts.Where(part => !string.IsNullOrWhiteSpace(part)));

    private static string Limit(double value, string unit) => value <= 0 ? "--" : value >= OverlayTelemetry.BoardUnlimitedPowerLimit ? "unlimited" : $"{value:0} {unit}";

    private static string Id(HardwareDevice device) => $"dev:{device.InstanceId}";
}
