using ResponsivenessManager.Core.Collectors;

namespace ResponsivenessManager.Core.Recording;

/// <summary>One statistic summarised over a whole recording. Data sizes are stored in bytes and shown scaled.</summary>
public sealed record RecordingMetric(string Group, string Name, double Value, string Unit = "", string Format = "0.0",
    bool? HigherIsBetter = null, bool IsData = false)
{
    public string Text => IsData ? ByteUnits.Size(Value) + Unit : ByteUnits.Quantity(Value, Unit, Format);
}

/// <summary>
/// Extracts recorded sample statistics into averages, tails and peaks so two recordings can be compared
/// broadly: frames, CPU/GPU limits and temperatures, memory, disk, network, kernel interrupts, file-system filters,
/// board sensors and each recurring process. Values describe the recording; they are not causes.
/// </summary>
public static class RecordingMetrics
{
    public const string ProcessGroupPrefix = "Process: ";
    private const int MaximumProcesses = 30;
    private const int MaximumDrivers = 12;

    public static IReadOnlyList<RecordingMetric> From(IReadOnlyList<RecordingFrame> frames)
    {
        if (frames.Count == 0) return [];
        var metrics = new List<RecordingMetric>();
        var minutes = Math.Max(1.0 / 60, RecordingSummary.ObservationDuration(frames).TotalMinutes);

        void Add(string group, string name, IEnumerable<double?> source, string unit = "", string format = "0.0", bool? higherIsBetter = null,
            bool average = true, bool p95 = false, bool peak = false, bool low = false, bool isData = false)
        {
            var values = source.Where(value => value is { } v && double.IsFinite(v)).Select(value => value!.Value).Order().ToArray();
            if (values.Length == 0)
            {
                return;
            }

            if (average) metrics.Add(new(group, $"{name} (avg)", values.Average(), unit, format, higherIsBetter, isData));
            if (p95 && values.Length >= 5) metrics.Add(new(group, $"{name} (95th %)", Percentile(values, 0.95), unit, format, higherIsBetter, isData));
            if (peak) metrics.Add(new(group, $"{name} (peak)", values[^1], unit, format, higherIsBetter, isData));
            if (low) metrics.Add(new(group, $"{name} (lowest)", values[0], unit, format, higherIsBetter, isData));
        }

        var systems = frames.Select(frame => frame.Evidence?.System).ToArray();
        IEnumerable<double?> System(Func<OverlayTelemetry, bool> available, Func<OverlayTelemetry, double> value) =>
            systems.Select(system => system is not null && available(system) ? value(system) : (double?)null);

        const string Frames = "Frames & latency";
        Add(Frames, "Frame / Present rate (/s)", frames.Select(frame => frame.Fps).Where(value => value >= 0), "", "0", average: false, low: true);
        Add(Frames, "1% low rate (/s)", frames.Select(frame => frame.OnePercentLowFps).Where(value => value >= 0), "", "0", average: false, low: true);
        Add(Frames, "Latency", frames.Select(frame => frame.LatencyMs).Where(value => value >= 0), "ms", "0.0", false, average: false, peak: true);
        Add(Frames, "Worst frame (10 s)", frames.Select(frame => frame.Evidence?.RollingWorstFrameMs), "ms", "0.0", false, p95: true, peak: true);
        Add(Frames, "Median frame (10 s)", frames.Select(frame => frame.Evidence?.RollingMedianFrameMs), "ms", "0.00", false);
        Add(Frames, "CPU busy per frame", System(s => s.CpuBusyAvailable, s => s.CpuBusyMs), "ms", "0.00", false, p95: true);
        Add(Frames, "GPU busy per frame", System(s => s.GpuBusyAvailable, s => s.GpuBusyMs), "ms", "0.00", false, p95: true);
        metrics.Add(new(Frames, "Hitches (total)", frames.Sum(frame => frame.NewHitches), "", "0", false));
        var bound = frames.Select(frame => frame.Evidence?.Bound).Where(value => !string.IsNullOrEmpty(value)).ToArray();
        if (bound.Length > 0)
        {
            metrics.Add(new(Frames, "GPU-bound samples (%)", bound.Count(value => value == "GPU") * 100.0 / bound.Length, "", "0"));
        }

        const string Responsiveness = "Responsiveness";
        Add(Responsiveness, "Foreground UI response", frames.Select(frame => frame.TargetUiMs), "ms", "0.0", false, p95: true, peak: true);
        Add(Responsiveness, "Timer wake delay", frames.Select(frame => frame.WakeLatencyMs), "ms", "0.00", false, p95: true, peak: true);
        metrics.Add(new(Responsiveness, "Samples with a recorded hung window",
            frames.Count(frame => frame.Evidence?.Processes.Any(process => process.Hung) == true), "", "0"));

        const string Cpu = "CPU";
        Add(Cpu, "Total CPU", frames.Select(frame => (double?)frame.MachineCpuPercent), "%", "0.0", false, p95: true, peak: true);
        Add(Cpu, "Busiest core", System(s => s.MaxCoreLoadAvailable, s => s.MaxCoreLoadPercent), "%", "0", false, p95: true);
        Add(Cpu, "Clock", System(s => s.CpuClockAvailable, s => s.CpuClockMHz), "MHz", "0", true, low: true);
        Add(Cpu, "Fastest core clock", systems.Select(s => s is { CpuCoreClocksAvailable: true, CpuMaxActiveCoreMHz: > 0 } ? s.CpuMaxActiveCoreMHz : (double?)null), "MHz", "0", true);
        Add(Cpu, "Speed allowed by limits", System(s => s.CpuPerformanceLimitAvailable, s => s.CpuPerformanceLimitPercent), "%", "0", true, low: true);
        var throttled = systems.Where(s => s is { CpuPerformanceLimitFlagsAvailable: true }).ToArray();
        if (throttled.Length > 0)
        {
            metrics.Add(new(Cpu, "Samples with a performance limit flag", throttled.Count(s => s!.CpuPerformanceLimitFlags != 0), "", "0"));
        }

        Add(Cpu, "Temperature", System(s => s.CpuTemperatureAvailable, s => s.CpuTemperatureCelsius), "°C", "0.0", false, peak: true);
        Add(Cpu, "CCD temperature", System(s => s.CpuCcdTemperatureAvailable, s => s.CpuCcdTemperatureMaxCelsius), "°C", "0.0", false, peak: true);
        Add(Cpu, "Thermal headroom", System(s => s.CpuTemperatureAvailable && s.CpuThermalLimitAvailable,
            s => s.CpuThermalLimitCelsius - s.CpuTemperatureCelsius), "°C", "0.0", true, low: true);
        Add(Cpu, "Package power", System(s => s.CpuPackagePowerAvailable, s => s.CpuPackagePowerWatts), "W", "0.0", null, peak: true);
        Add(Cpu, "PPT use", System(s => s.CpuPowerLimitsAvailable && s.CpuPptLimitWatts > 0, s => s.CpuPptWatts * 100 / s.CpuPptLimitWatts), "%", "0", false, peak: true);
        Add(Cpu, "TDC use", System(s => s.CpuPowerLimitsAvailable && s.CpuTdcLimitAmps > 0, s => s.CpuTdcAmps * 100 / s.CpuTdcLimitAmps), "%", "0", false, peak: true);
        Add(Cpu, "EDC use", System(s => s.CpuPowerLimitsAvailable && s.CpuEdcLimitAmps > 0, s => s.CpuEdcAmps * 100 / s.CpuEdcLimitAmps), "%", "0", false, peak: true);

        const string Gpu = "GPU";
        var windowsDevices = frames.SelectMany(frame => frame.Evidence?.GpuAdapters ?? [])
            .GroupBy(sample => sample.Adapter.Luid).ToArray();
        foreach (var device in windowsDevices)
        {
            var adapter = device.First().Adapter;
            var group = $"GPU: {adapter.Name} [{adapter.Id}]";
            var samples = frames.Select(frame => frame.Evidence?.GpuAdapters?
                .FirstOrDefault(sample => sample.Adapter.Luid == adapter.Luid)).ToArray();
            Add(group, "Load", samples.Select(sample => sample?.LoadPercent), "%", "0", null, p95: true);
            Add(group, "Dedicated memory used", samples.Select(sample => (double?)sample?.DedicatedUsedBytes),
                "", "0", false, peak: true, isData: true);
            Add(group, "Shared memory used", samples.Select(sample => (double?)sample?.SharedUsedBytes),
                "", "0", false, peak: true, isData: true);
            foreach (var engine in device.SelectMany(sample => sample.Engines.Keys).Distinct().Order(StringComparer.Ordinal))
                Add(group, engine, samples.Select(sample => sample?.Engines.GetValueOrDefault(engine)),
                    "%", "0", null, p95: true);
            foreach (var sensor in device.SelectMany(sample => sample.Sensors).Select(sensor => (sensor.Name, sensor.Kind, sensor.Unit)).Distinct())
                Add(group, $"{sensor.Name} ({sensor.Kind})", samples.Select(sample => sample?.Sensors
                        .FirstOrDefault(reading => reading.Name == sensor.Name && reading.Kind == sensor.Kind)?.Value),
                    sensor.Unit, "0.##", null, peak: true);
        }
        var gpuDevices = frames.SelectMany(frame => frame.Evidence?.GpuStates ?? [])
            .GroupBy(gpu => (gpu.Index, gpu.Name))
            .ToArray();
        if (gpuDevices.Length == 0 && windowsDevices.Length == 0)
        {
            Add(Gpu, "Load", frames.Select(frame => frame.GpuLoadPercent), "%", "0", null, p95: true);
            Add(Gpu, "Clock", System(s => s.GpuClockAvailable, s => s.GpuClockMHz), "MHz", "0", true, low: true);
            Add(Gpu, "Temperature", System(s => s.GpuTemperatureAvailable, s => s.GpuTemperatureCelsius), "°C", "0", false, peak: true);
            Add(Gpu, "Power limit use", System(s => s.GpuPowerAvailable, s => s.GpuPowerPercent), "%", "0", false, peak: true);
            Add(Gpu, "Fan", System(s => s.GpuFanAvailable, s => s.GpuFanRpm), "RPM", "0", false);
            Add(Gpu, "Video memory used", System(s => s.VramUsedAvailable, s => ByteUnits.FromMebibytes(s.VramUsedMB)), "", "0", false, peak: true, isData: true);
        }
        else
        {
            foreach (var group in gpuDevices)
            {
                var (index, name) = group.Key;
                var matchingAdapter = windowsDevices.Select(device => device.First().Adapter)
                    .FirstOrDefault(adapter => Hardware.HardwareModelBuilder.MatchGpuSample(adapter, [group.First()],
                        windowsDevices.Count(device => device.First().Adapter.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)))?.Index == index);
                var gpuGroup = matchingAdapter is null ? $"GPU {index}: {name}" : $"GPU: {matchingAdapter.Name} [{matchingAdapter.Id}]";
                IEnumerable<Hardware.NvmlGpuSample?> Samples() => frames.Select(frame =>
                    frame.Evidence?.GpuStates?.FirstOrDefault(gpu => gpu.Index == index && gpu.Name == name));
                var samples = Samples().ToArray();
                Add(gpuGroup, matchingAdapter is null ? "Load" : "NVML load", samples.Select(gpu => gpu?.UtilizationPercent), "%", "0", null, p95: true);
                Add(gpuGroup, "Graphics clock", samples.Select(gpu => gpu?.GraphicsClockMHz), "MHz", "0", true, low: true);
                Add(gpuGroup, "Temperature", samples.Select(gpu => gpu?.TemperatureCelsius), "°C", "0", false, peak: true);
                Add(gpuGroup, "Power limit use", samples.Select(gpu =>
                    gpu?.PowerWatts is { } watts && gpu.PowerLimitWatts is { } limit && limit > 0 ? watts / limit * 100 : (double?)null),
                    "%", "0", false, peak: true);
                Add(gpuGroup, "Video memory used", samples.Select(gpu =>
                    gpu?.MemoryUsedBytes is { } bytes ? (double?)bytes : null), "", "0", false, peak: true, isData: true);
                Add(gpuGroup, "Memory clock", samples.Select(gpu => gpu?.MemoryClockMHz), "MHz", "0", true, low: true);
                Add(gpuGroup, "Fan duty", samples.Select(gpu => gpu?.FanPercent), "%", "0", false);
            }
        }

        const string Memory = "Memory";
        Add(Memory, "In use", System(s => s.MemoryAvailable, s => s.MemoryUsedGB * 1024 * 1_048_576), "", "0", false, peak: true, isData: true);
        Add(Memory, "Commit", System(s => s.CommitPercentAvailable, s => s.CommitPercent), "%", "0", false, peak: true);
        Add(Memory, "System page-ins", System(s => s.HardFaultsAvailable && s.Source == SystemTelemetryCollector.NativeSource, s => s.HardFaultsPerSecond), "/s", "0", null, p95: true, peak: true);
        Add(Memory, "System page-ins / faults (legacy source)", System(s => s.HardFaultsAvailable && s.Source != SystemTelemetryCollector.NativeSource, s => s.HardFaultsPerSecond), "/s", "0", null, p95: true, peak: true);
        Add(Memory, "Hard faults (foreground)", frames.Select(frame => frame.TargetHardFaultsPerSecond), "/s", "0", null, peak: true);

        const string Disk = "Disk";
        Add(Disk, "Read latency", System(s => s.DiskReadLatencyAvailable, s => s.DiskReadLatencyMs), "ms", "0.0", false, p95: true, peak: true);
        Add(Disk, "Write latency", System(s => s.DiskWriteLatencyAvailable, s => s.DiskWriteLatencyMs), "ms", "0.0", false, p95: true, peak: true);
        Add(Disk, "Read rate", System(s => s.DiskAvailable, s => ByteUnits.FromMegabytes(s.DiskReadMBps)), "/s", "0", null, peak: true, isData: true);
        Add(Disk, "Write rate", System(s => s.DiskAvailable, s => ByteUnits.FromMegabytes(s.DiskWriteMBps)), "/s", "0", null, peak: true, isData: true);

        const string Network = "Network";
        Add(Network, "Download rate", System(s => s.NetworkAvailable, s => ByteUnits.FromMegabits(s.NetworkReceiveMbps)), "/s", "0", null, peak: true, isData: true);
        Add(Network, "Upload rate", System(s => s.NetworkAvailable, s => ByteUnits.FromMegabits(s.NetworkTransmitMbps)), "/s", "0", null, peak: true, isData: true);
        Add(Network, "Round trip", System(s => s.PeerRttAvailable, s => s.PeerRttMs), "ms", "0.0", false, p95: true);
        Add(Network, "Jitter", System(s => s.PeerJitterAvailable, s => s.PeerJitterMs), "ms", "0.0", false, p95: true);
        Add(Network, "Retransmission share", System(s => s.PeerLossAvailable, s => s.PeerLossPercent), "%", "0.00", false, peak: true);
        Add(Network, "Gateway probe elapsed time", frames.Where(frame =>
            frame.GatewayPing is { } gateway && frame.Time >= gateway.Time && frame.Time - gateway.Time < TimeSpan.FromSeconds(5))
            .Select(frame => frame.GatewayPing!).DistinctBy(gateway => (gateway.Address, gateway.Time)).Select(gateway => gateway.ProbeTimeMs),
            "ms", "0.00", false, p95: true, peak: true);

        const string Kernel = "Kernel & drivers";
        var driverFrames = WindowSamples(frames, evidence => evidence?.KernelDriverWindowEndTicks).ToArray();
        var filterFrames = WindowSamples(frames, evidence => evidence?.FilterWindowEndTicks).ToArray();
        Add(Kernel, "Busiest core DPC/ISR", frames.Select(frame => frame.MaxCoreDpcIsrPercent), "%", "0.00", false, p95: true, peak: true);
        Add(Kernel, "Busiest core DPC/ISR (exact)", frames.Select(frame => frame.Evidence?.KernelMaxCoreInterruptPercent), "%", "0.00", false, peak: true);
        Add(Kernel, "Longest driver interrupt", driverFrames.Select(frame => frame.TopDriverLongestMs), "ms", "0.000", false, p95: true, peak: true);
        metrics.Add(new(Kernel, "Process starts per minute", frames.Sum(frame => frame.Evidence?.Launches?.Count ?? 0) / minutes, "", "0.0"));
        metrics.Add(new(Kernel, "GPU device creations per minute",
            frames.Sum(frame => frame.Evidence?.GpuCreations?.Sum(creation => creation.Devices) ?? 0) / minutes, "", "0.0"));
        var lostCounters = frames.Select(frame => frame.Evidence?.EventsLost).OfType<long>().Where(value => value >= 0).ToArray();
        if (lostCounters.Length > 0)
            metrics.Add(new(Kernel, "Session event-loss counter (peak)", lostCounters.Max(), "", "0", false));
        Add(Kernel, "Running processes", frames.Select(frame => (double?)frame.Evidence?.ProcessCount), "", "0");

        const string Defender = "Defender (known components)";
        var defenderSamples = frames.Select(frame => frame.Evidence?.Defender).ToArray();
        var defenderIoSamples = WindowSamples(frames, evidence => evidence?.KernelEventWindowEndTicks).Select(frame => frame.Evidence?.Defender).ToArray();
        var defenderDriverSamples = driverFrames.Select(frame => frame.Evidence?.Defender).ToArray();
        var defenderFilterSamples = filterFrames.Select(frame => frame.Evidence?.Defender).ToArray();
        Add(Defender, "Process CPU", defenderSamples.Select(sample => sample?.CpuPercent), "%", "0.00", null, peak: true);
        Add(Defender, "Disk read", defenderIoSamples.Select(sample => sample?.ReadMBps * 1_048_576),
            "/s", "0", null, peak: true, isData: true);
        Add(Defender, "Disk write", defenderIoSamples.Select(sample => sample?.WriteMBps * 1_048_576),
            "/s", "0", null, peak: true, isData: true);
        Add(Defender, "Network receive", defenderIoSamples.Select(sample => sample?.ReceiveMbps * 125_000),
            "/s", "0", null, peak: true, isData: true);
        Add(Defender, "Network send", defenderIoSamples.Select(sample => sample?.SendMbps * 125_000),
            "/s", "0", null, peak: true, isData: true);
        Add(Defender, "Longest file callback (rolling)", defenderFilterSamples.Select(sample => sample?.LongestFilterMs),
            "ms", "0.00", null, peak: true);
        Add(Defender, "Driver DPC/ISR CPU", defenderDriverSamples.Select(sample => sample?.InterruptMsPerSecond / 10 / CpuShare.Processors),
            "%", "0.00", null, peak: true);
        foreach (var image in defenderSamples.SelectMany(sample => sample?.Processes ?? [])
            .Select(process => process.Image).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var group = $"Defender process: {image}";
            var samples = defenderSamples.Select(sample => sample?.Processes.Where(process =>
                string.Equals(process.Image, image, StringComparison.OrdinalIgnoreCase)).ToArray()).ToArray();
            var ioSamples = defenderIoSamples.Select(sample => sample?.Processes.Where(process =>
                string.Equals(process.Image, image, StringComparison.OrdinalIgnoreCase)).ToArray()).ToArray();
            static IEnumerable<double?> Values(IEnumerable<Analysis.DefenderProcessActivity[]?> source, Func<Analysis.DefenderProcessActivity, double?> select) => source.Select(processes =>
            {
                if (processes is not { Length: > 0 }) return (double?)null;
                var values = processes.Select(select).ToArray();
                return values.All(value => value is not null) ? values.Sum(value => value!.Value) : (double?)null;
            });
            Add(group, "CPU", Values(samples, process => process.CpuPercent), "%", "0.00", null, peak: true);
            Add(group, "Disk read", Values(ioSamples, process => process.ReadMBps * 1_048_576), "/s", "0", null, isData: true);
            Add(group, "Disk write", Values(ioSamples, process => process.WriteMBps * 1_048_576), "/s", "0", null, isData: true);
            Add(group, "Network receive", Values(ioSamples, process => process.ReceiveMbps * 125_000), "/s", "0", null, isData: true);
            Add(group, "Network send", Values(ioSamples, process => process.SendMbps * 125_000), "/s", "0", null, isData: true);
        }
        foreach (var image in defenderSamples.SelectMany(sample => sample?.Drivers ?? [])
            .Select(driver => driver.Image).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var group = $"Defender driver: {image}";
            var samples = defenderDriverSamples.Select(sample => sample?.Drivers.FirstOrDefault(driver =>
                string.Equals(driver.Image, image, StringComparison.OrdinalIgnoreCase))).ToArray();
            var filterSamples = defenderFilterSamples.Select(sample => sample?.Drivers.FirstOrDefault(driver =>
                string.Equals(driver.Image, image, StringComparison.OrdinalIgnoreCase))).ToArray();
            Add(group, "Longest file callback (rolling)", filterSamples.Select(driver => driver?.LongestFilterMs),
                "ms", "0.00", null, peak: true);
            Add(group, "DPC/ISR CPU", samples.Select(driver => driver?.InterruptMsPerSecond / 10 / CpuShare.Processors),
                "%", "0.00", null, peak: true);
        }

        var drivers = driverFrames.SelectMany(frame => frame.Evidence?.InterruptDrivers ?? []).GroupBy(driver => driver.Driver, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(group => group.Max(driver => driver.LongestMs)).Take(MaximumDrivers);
        foreach (var driver in drivers)
        {
            var group = $"Driver: {driver.Key}";
            var samples = driverFrames.Select(frame => (Driver: frame.Evidence?.InterruptDrivers?.FirstOrDefault(item =>
                string.Equals(item.Driver, driver.Key, StringComparison.OrdinalIgnoreCase)), Seconds: frame.Evidence?.KernelDriverSampleSeconds ?? frame.Evidence?.KernelSampleSeconds))
                .Where(item => item.Driver is not null).ToArray();
            Add(group, "Longest DPC/ISR", samples.Select(item => (double?)item.Driver!.LongestMs), "ms", "0.000", false, p95: true, peak: true);
            Add(group, "Aggregate interrupt time", samples.Select(item => item.Seconds is > 0 and var seconds && double.IsFinite(seconds)
                ? (double?)CpuShare.ToMachine(item.Driver!.TotalMs / (seconds * 10)) : null), "%", "0.00", false, peak: true);
            Add(group, "DPCs", samples.Select(item => item.Seconds is > 0 and var seconds && double.IsFinite(seconds)
                ? (double?)(item.Driver!.Dpcs / seconds) : null), "/s", "0", null);
            metrics.Add(new(group, "Samples among longest", samples.Length, "", "0", false));
        }

        foreach (var filter in filterFrames.SelectMany(frame => frame.Evidence?.FileSystemFilters ?? []).GroupBy(row => row.FileName, StringComparer.OrdinalIgnoreCase))
        {
            var group = $"Filter: {filter.Key}";
            Add(group, "Average call", filter.Select(row => row.CallbacksPerSecond > 0 ? (double?)(row.AverageMs * 1000) : null), "µs", "0.0", false);
            Add(group, "Callbacks", filter.Select(row => (double?)row.CallbacksPerSecond), "/s", "0", null);
            Add(group, "Longest callback", filter.Select(row => (double?)row.LongestMs), "ms", "0.000", false, average: false, peak: true);
        }

        const string Board = "Board";
        Add(Board, "Motherboard temperature", System(s => s.BoardMotherboardTemperatureAvailable, s => s.BoardMotherboardTemperatureCelsius), "°C", "0.0", false, peak: true);
        Add(Board, "CPU socket temperature", System(s => s.BoardCpuSocketTemperatureAvailable, s => s.BoardCpuSocketTemperatureCelsius), "°C", "0.0", false, peak: true);
        foreach (var fan in systems.SelectMany(s => s?.BoardFans ?? []).Select(fan => fan.Name).Distinct())
        {
            Add(Board, $"{fan} fan", systems.Select(s => s?.BoardFans?.FirstOrDefault(item => item.Name == fan)?.Rpm), "RPM", "0");
        }

        foreach (var voltage in systems.SelectMany(s => s?.BoardVoltages ?? []).Select(item => item.Name).Distinct())
        {
            Add(Board, $"{voltage} voltage", systems.Select(s => s?.BoardVoltages?.FirstOrDefault(item => item.Name == voltage)?.Volts), "V", "0.000", low: true, peak: true);
        }

        AddProcesses(frames, metrics, Add);
        return metrics;
    }

    private static void AddProcesses(IReadOnlyList<RecordingFrame> frames, List<RecordingMetric> metrics,
        Action<string, string, IEnumerable<double?>, string, string, bool?, bool, bool, bool, bool, bool> add)
    {
        // A second's evidence holds the processes that ranked on any resource; PIDs of one program are summed per second.
        var perSecond = frames.Where(frame => frame.Evidence is not null)
            .Select(frame => frame.Evidence!.Processes.GroupBy(process => process.Identity.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase))
            .ToArray();
        var ioPerSecond = frames.Where(frame => frame.Evidence is not null)
            .Select(frame => (frame.Evidence!.KernelEventWindowEndTicks,
                Processes: frame.Evidence.Processes.GroupBy(process => process.Identity.Name, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase)))
            .ToArray();
        if (perSecond.Length == 0)
        {
            return;
        }

        var ranked = perSecond.SelectMany(second => second)
            .GroupBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() * 10 >= perSecond.Length || group.Any(pair => pair.Value.Any(process => process.Hung || process.UiResponseMs >= 100)))
            .OrderByDescending(group => group.Sum(pair => pair.Value.Sum(process => process.CpuPercent + process.GpuPercent)))
            .Take(MaximumProcesses)
            .Select(group => group.Key);
        foreach (var name in ranked)
        {
            var group = ProcessGroupPrefix + name;
            var present = perSecond.Select(second => second.GetValueOrDefault(name)).Where(processes => processes is not null).Select(processes => processes!).ToArray();
            var seenWindows = new HashSet<long>();
            var ioPresent = ioPerSecond.Where(second => second.Processes.ContainsKey(name) &&
                    (second.KernelEventWindowEndTicks is not { } end || seenWindows.Add(end)))
                .Select(second => second.Processes[name]).ToArray();
            add(group, "CPU", present.Select(p => (double?)p.Sum(process => process.CpuPercent)), "%", "0.0", false, true, true, false, false, false);
            add(group, "Busiest thread", present.Select(p => (double?)CpuShare.ToMachine(p.Max(process => process.BusiestThreadPercent))), "%", "0.00", false, true, false, true, false, false);
            add(group, "GPU", present.Select(p => p.All(process => process.GpuAvailable == true)
                ? (double?)p.Sum(process => process.GpuPercent) : null), "%", "0", null, true, false, true, false, false);
            add(group, "UI response", present.Select(p => p.Max(process => process.UiResponseMs)), "ms", "0.0", false, true, true, true, false, false);
            add(group, "Hard faults", present.Select(p => (double?)p.Sum(process => process.HardFaultsPerSecond)), "/s", "0", null, true, false, true, false, false);
            add(group, "Disk latency", ioPresent.Select(p => p.Max(process => process.DiskLatencyMs)), "ms", "0.0", false, true, false, true, false, false);
            add(group, "Disk rate", ioPresent.Select(p => SumRate(p, process => ByteUnits.FromMebibytes(process.DiskReadMBps + process.DiskWriteMBps))), "/s", "0", null, true, false, false, false, true);
            add(group, "Network rate", ioPresent.Select(p => SumRate(p, process => ByteUnits.FromMegabits(process.ReceiveMbps + process.SendMbps))), "/s", "0", null, true, false, false, false, true);
            add(group, "Memory (working set)", present.Select(p => (double?)p.Sum(process => process.WorkingSetBytes)), "", "0", false, true, false, true, false, true);
            add(group, "Private memory", present.Select(p => (double?)p.Sum(process => process.PrivateBytes)), "", "0", false, false, false, true, false, true);
            var hung = present.Count(p => p.Any(process => process.Hung));
            if (hung > 0)
            {
                metrics.Add(new(group, "Recorded samples not responding", hung, "", "0", false));
            }

            metrics.Add(new(group, "Samples retained", present.Length, "", "0"));
        }
    }

    private static IEnumerable<RecordingFrame> WindowSamples(IEnumerable<RecordingFrame> frames, Func<RecordingEvidence?, long?> identity)
    {
        var seen = new HashSet<long>();
        foreach (var frame in frames)
            if (identity(frame.Evidence) is not { } end || seen.Add(end))
                yield return frame;
    }

    private static double? SumRate(ProcessEvidence[] processes, Func<ProcessEvidence, double> total)
    {
        double sum = 0;
        foreach (var process in processes)
        {
            if (process.KernelCountersAvailable != true || process.KernelSampleSeconds is not { } seconds ||
                !double.IsFinite(seconds) || seconds <= 0) return null;
            var value = total(process);
            if (!double.IsFinite(value) || value < 0) return null;
            sum += value / seconds;
        }
        return sum;
    }

    private static double Percentile(double[] sorted, double fraction) =>
        sorted[(int)Math.Min(sorted.Length - 1, Math.Ceiling(sorted.Length * fraction) - 1)];
}
