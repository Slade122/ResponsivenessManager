using ResponsivenessManager.Services;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using ResponsivenessManager.Controls;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Hardware;
using ResponsivenessManager.Core.Improvements;
using ResponsivenessManager.ViewModels;
using Windows.UI;

namespace ResponsivenessManager;

/// <summary>System overview with resource telemetry and retained, GPU-composited history.</summary>
public sealed partial class MainWindow
{
    private ResourceInstrument gpuCard = null!;
    private readonly Dictionary<string, ResourceInstrument> gpuCards = new(StringComparer.OrdinalIgnoreCase);
    private ResourceInstrument cpuCard = null!;
    private ResourceInstrument systemCard = null!;
    private ResourceInstrument memoryCard = null!;
    private ResourceInstrument networkCard = null!;
    private ResourceInstrument diskCard = null!;
    private readonly List<ResourceInstrument> resourceInstruments = [];
    private SystemActivityView machineOverview = null!;
    private double? overviewNetworkDirectionCapacity;

    private void BuildResourceStrip()
    {
        Root.Children.Remove(VerdictPanel);
        VerdictPanel.Margin = new Microsoft.UI.Xaml.Thickness(0);
        OverviewDashboard.Children.Insert(0, VerdictPanel);
        gpuCard = AddCard("GPU", ThemePalette.SeriesCyan3);
        cpuCard = AddCard("CPU", ThemePalette.SeriesBlue3, () => _ = ShowCpuDetailsAsync());
        systemCard = AddCard("SYSTEM", ThemePalette.SeriesOrange5);
        memoryCard = AddCard("MEMORY", ThemePalette.SeriesPurple2);
        networkCard = AddCard("NETWORK", ThemePalette.SeriesTeal1);
        diskCard = AddCard("DISK", ThemePalette.SeriesNeutral2);
        machineOverview = new SystemActivityView();
        ResourceStrip.Children.Add(machineOverview);
        OverviewHistoryRange.SelectedIndex = settings.OverviewHistoryMinutes switch { 5 => 1, 15 => 2, _ => 0 };
    }

    private ResourceInstrument AddCard(string title, Color accent, Action? openDetails = null)
    {
        var minutes = settings.OverviewHistoryMinutes is 5 or 15 ? settings.OverviewHistoryMinutes : 1;
        var card = new ResourceInstrument(title, accent, ShowDialogAsync, openDetails, minutes * 60);
        resourceInstruments.Add(card);
        return card;
    }

    private void OverviewHistoryRange_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (OverviewHistoryRange?.SelectedItem is not ComboBoxItem { Tag: string tag } || !int.TryParse(tag, out var minutes)) return;
        settings.OverviewHistoryMinutes = minutes;
        foreach (var card in resourceInstruments) card.SetHistoryMinutes(minutes);
        machineOverview?.Refresh();
        if (!settings.TrySave(out var error)) Notify($"Could not save overview history: {error}");
    }

    private void ApplyResources(MonitorSnapshot snapshot)
    {
        ObserveResourceProcesses(snapshot);
        storageHistory.Track(snapshot.MonotonicMilliseconds, snapshot.Time, snapshot.HardwareCounters);
        networkUsageHistory.Track(snapshot.MonotonicMilliseconds, snapshot.Time, snapshot.HardwareCounters?.Network);
        driverUsageHistory.Track(snapshot);
        RecordCpuUsage(snapshot);
        RecordCpuApplication(snapshot);
        SampleMemoryWhenCollectorIdle();
        var s = snapshot.System;
        var hardwareErrors = snapshot.HardwareErrors;
        var kernelCoreInterrupt = snapshot.KernelMaxCoreInterruptPercent;
        var gateway = snapshot.GatewayPing;
        double? Value(bool available, double value) => s is not null && available && double.IsFinite(value) && value >= 0 ? value : null;
        static string? Text(double? value, string format) => value?.ToString(format);
        static Brush For(HeatScale scale, double? value) => HeatBrushes.For(scale, value);
        static string LimitText(double limit) => limit >= OverlayTelemetry.BoardUnlimitedPowerLimit ? "board" : limit.ToString("0");

        UpdateGpuResources(snapshot, s, Value, Text, For);

        var cpuLoad = Value(s?.CpuLoadAvailable == true, s?.CpuLoadPercent ?? 0);
        var coreLoad = Value(s?.MaxCoreLoadAvailable == true, s?.MaxCoreLoadPercent ?? 0);
        var cpuClock = Value(s?.CpuClockAvailable == true, (s?.CpuClockMHz ?? 0) / 1000);
        var cpuLimit = Value(s?.CpuPerformanceLimitAvailable == true, s?.CpuPerformanceLimitPercent ?? 0);
        var cpuTemp = Value(s?.CpuTemperatureAvailable == true, s?.CpuTemperatureCelsius ?? 0);
        var cpuPower = Value(s?.CpuPackagePowerAvailable == true, s?.CpuPackagePowerWatts ?? 0);
        var cpuLimitUse = s?.CpuPowerLimitUse;
        var limitFlags = s is { CpuPerformanceLimitFlagsAvailable: true } ? $" Limit flags 0x{s.CpuPerformanceLimitFlags:X}." : "";
        var cpuMeasurement = snapshot.CpuCounters?.Measurement ?? CpuMeasurement.Utility;
        var cpuMetrics = new List<CardMetric>
        {
            new("LOAD", Text(cpuLoad, "0'%'"), For(Heat.Load, cpuLoad),
                CpuMeasurements.Describe(cpuMeasurement) + (cpuLoad is null && cpuMeasurement is CpuMeasurement.Etw or CpuMeasurement.Capacity
                    ? "\n" + (snapshot.CpuCounters?.Error ?? $"{CpuMeasurements.Name(cpuMeasurement)} unavailable.") : "") + "\nChange the CPU measurement in Settings."),
            new("CORE", Text(coreLoad, "0'%'"), For(Heat.CoreLoad, coreLoad), "Busiest logical core", coreLoad, "%", 100),
            new("GHz", Text(cpuClock, "0.00"), cpuLimit is null ? null : For(Heat.CpuLimit, cpuLimit),
                $"Reported CPU clock; source and averaging depend on available telemetry.{(cpuLimit is { } limit ? $" Windows performance limit {limit:0}% of nominal." : "")}{limitFlags}"),
        };
        if (cpuTemp is not null)
        {
            var thermal = s!.CpuThermalHeadroomCelsius is { } headroom
                ? $" Firmware thermal limit {s.CpuThermalLimitCelsius:0} C ({headroom:0} C headroom)." : "";
            var ccd = s.CpuCcdTemperatureAvailable ? $" Hottest CCD {s.CpuCcdTemperatureMaxCelsius:0.0} C." : "";
            cpuMetrics.Add(new("TEMP", Text(cpuTemp, "0'°'"),
                s.CpuThermalHeadroomCelsius is { } h ? For(Heat.ThermalHeadroom, h) : For(Heat.CpuTemperature, cpuTemp),
                $"{s.CpuTemperatureSource ?? "CPU sensor"}. Temperature interpretation depends on the reported sensor.{ccd}{thermal}",
                cpuTemp, "C", s.CpuThermalLimitAvailable ? s.CpuThermalLimitCelsius : null));
        }

        if (cpuPower is not null)
        {
            cpuMetrics.Add(new("WATTS", Text(cpuPower, "0"), null,
                $"CPU package power. {s?.CpuPackagePowerSource ?? "Sensor source not recorded."} This is not a configured TDP or proof of throttling.", cpuPower, "W"));
        }
        if (s is { CpuPowerLimitsAvailable: true })
        {
            var detail = $"PPT {s.CpuPptWatts:0}/{LimitText(s.CpuPptLimitWatts)} W, TDC {s.CpuTdcAmps:0}/{LimitText(s.CpuTdcLimitAmps)} A, EDC {s.CpuEdcAmps:0}/{LimitText(s.CpuEdcLimitAmps)} A. {s.CpuPowerLimitSource}.";
            cpuMetrics.Add(cpuLimitUse is { } use
                ? new("PWR LIMIT", $"{use.Percent:0}%", For(Heat.PowerLimitUse, use.Percent), $"Closest firmware cap: {use.Name}; not verified throttling.\n{detail}")
                : new("PWR LIMIT", "Board", null, $"PPT/TDC/EDC uncapped; other limits may apply.\n{detail}"));
        }
        else
        {
            cpuMetrics.Add(new("PWR LIMIT", null, null, s?.CpuSensorStatus ?? "Waiting for CPU sensor telemetry."));
        }

        if (s is { CpuCoreClocksAvailable: true })
        {
            var belowBase = s.SaturatedCoreActiveMHz is { } saturated && saturated < s.CpuCoreBaseMHz * Heat.SaturatedCoreBelowBaseFraction;
            var shownMHz = s.CpuBusiestCoreActiveMHz > 0 ? s.CpuBusiestCoreActiveMHz : s.CpuMaxActiveCoreMHz;
            var busiest = s.CpuBusiestCore >= 0
                ? $"Busiest LP {s.CpuBusiestCore}: {s.CpuBusiestCoreBusyPercent:0}% busy / {s.CpuBusiestCoreActiveMHz / 1000:0.00} GHz active.\n" : "";
            var derived = cpuClock is { } d ? $" CPU-wide derived clock {d:0.00} GHz." : "";
            var limitText = cpuLimit is { } windowsLimit ? $" Windows performance limit {windowsLimit:0}% of nominal." : "";
            cpuMetrics[2] = new("GHz", shownMHz > 0 ? (shownMHz / 1000).ToString("0.00") : null,
                belowBase ? HeatBrushes.ForLevel(Heat.LevelOf(Severity.Warning)) : cpuLimit is null ? null : For(Heat.CpuLimit, cpuLimit),
                $"{busiest}Fastest: {s.CpuMaxActiveCoreMHz / 1000:0.00} GHz / Base: {s.CpuCoreBaseMHz / 1000:0.00} GHz.\nSource: PawnIO APERF/MPERF.{(belowBase ? " Saturated core below base clock." : "")}{derived}{limitText}{limitFlags}");
        }
        else if (!string.IsNullOrEmpty(s?.CpuCoreClockStatus))
        {
            cpuMetrics[2] = cpuMetrics[2] with { ToolTip = $"{cpuMetrics[2].ToolTip} Per-core clocks unavailable: {s.CpuCoreClockStatus}" };
        }

        cpuCard.Update(cpuMetrics, cpuLoad, 100, For(Heat.Load, cpuLoad), "CPU load",
            sampleTime: snapshot.Time, sampleMilliseconds: snapshot.MonotonicMilliseconds);

        var dpc = kernelCoreInterrupt ?? Value(s?.MaxCoreDpcIsrAvailable == true, s?.MaxCoreDpcIsrPercent ?? 0);
        var wake = Value(s?.WakeLatencyAvailable == true, s?.WakeLatencyMs ?? 0);
        var cpuWait = snapshot.CpuWait;
        var cpuWaitP99 = cpuWait?.P99Ms;
        var cpuWaitTip = cpuWait is null
            ? "Needs administrator kernel tracing without lost events."
            : $"99% of wake-ups got a core within {cpuWait.P99Ms:0.00} ms (worst {cpuWait.LongestMs:0.0} ms, {cpuWait.WaitsOver4Ms} over 4 ms)." +
              (cpuWait.WorstProcess is { } worst ? $" Most waiting: {worst} (p99 {cpuWait.WorstProcessP99Ms:0.0} ms)." : "");
        CardMetric[] wakeMetric = s?.WakeLatencyAvailable == true
            ? [new("WAKE LAG ms", Text(wake, "0.00"), For(Heat.Wake, wake), "Delay observed by the overlay timing probe.", wake, "ms")]
            : [];
        systemCard.Update(
        [
            new("DPC/ISR", Text(dpc, "0.0'%'"), For(Heat.DpcCorePercent, dpc),
                kernelCoreInterrupt.HasValue ? "Busiest logical processor's interrupt-time share over the latest ETW collection interval. This is utilization, not end-to-end delay."
                    : "Busiest logical processor's DPC/ISR share from Windows counters."),
            new("CPU WAIT ms", Text(cpuWaitP99, "0.00"), For(Heat.CpuWait, cpuWaitP99), cpuWaitTip, cpuWaitP99, "ms"),
            .. wakeMetric,
            .. BoardMetrics(s),
            HardwareErrorMetric(hardwareErrors),
        ], dpc, 100, For(Heat.DpcCorePercent, dpc), "DPC/ISR on the busiest core",
            sampleTime: snapshot.Time, sampleMilliseconds: snapshot.MonotonicMilliseconds);

        static CardMetric HardwareErrorMetric(HardwareErrorSummary? summary) => summary switch
        {
            null => new("HW ERRORS", null),
            { Available: false } => new("HW ERRORS", null, null, summary.Status),
            { Events.Count: 0 } => new("HW ERRORS", "0", null, summary.Breakdown() + " Windows Hardware Error Architecture log. Absence of logged errors does not establish hardware stability."),
            _ => new("HW ERRORS", summary.Events.Count.ToString(), HeatBrushes.ForLevel(Heat.LevelOf(summary.Fatal > 0 ? Severity.Problem : Severity.Warning)), summary.Breakdown()),
        };

        static IEnumerable<CardMetric> BoardMetrics(OverlayTelemetry? s)
        {
            if (s is null || string.IsNullOrEmpty(s.BoardSensorChip))
            {
                yield return new("BOARD", null, null, s?.BoardSensorStatus ?? "Waiting for board sensor telemetry.");
                yield break;
            }
            var stopped = s.BoardStoppedFans ?? [];
            var fans = string.Join(", ", (s.BoardFans ?? []).Select(fan => $"{fan.Name} {(fan.Rpm > 0 ? $"{fan.Rpm:0} RPM" : "0")}"));
            var rails = string.Join(", ", (s.BoardVoltages ?? []).Select(rail => $"{rail.Name} {rail.Volts:0.000} V"));
            var socket = s.BoardCpuSocketTemperatureAvailable ? $" CPU socket sensor {s.BoardCpuSocketTemperatureCelsius:0} C." : "";
            var detail = $"{s.BoardName} {s.BoardSensorChip} via PawnIO.{socket} Fans: {fans}. Rails: {rails}.{(string.IsNullOrEmpty(s.BoardSensorStatus) ? "" : $" {s.BoardSensorStatus}")}";
            var cpuFan = (s.BoardFans ?? []).FirstOrDefault(fan => fan.Name == "CPU_FAN");
            var fastest = (s.BoardFans ?? []).OrderByDescending(fan => fan.Rpm).FirstOrDefault();
            var shown = cpuFan is { Rpm: > 0 } ? cpuFan : fastest;
            yield return new("FAN RPM", stopped.Length > 0 ? "Stopped" : shown is { Rpm: > 0 } ? $"{shown.Rpm:0}" : null,
                stopped.Length > 0 ? HeatBrushes.ForLevel(1) : null,
                stopped.Length > 0 ? $"Stopped after spinning: {string.Join(", ", stopped)}. {detail}" : $"{shown?.Name ?? "Fan"} RPM. {detail}");
            var board = s.BoardMotherboardTemperatureAvailable ? s.BoardMotherboardTemperatureCelsius : (double?)null;
            var railIssue = s.BoardRailsOutOfTolerance;
            yield return new("BOARD", board?.ToString("0'°'"),
                railIssue.Count > 0 ? HeatBrushes.ForLevel(Heat.LevelOf(Severity.Warning)) : HeatBrushes.For(Heat.MotherboardTemperature, board),
                $"Motherboard (SYSTIN) temperature.{(railIssue.Count > 0 ? $" Out of tolerance: {string.Join(", ", railIssue.Select(rail => $"{rail.Name} {rail.Volts:0.00} V"))}." : "")} {detail}");
        }

        var memoryUsed = Value(s?.MemoryAvailable == true && s.MemoryTotalGB > 0, s?.MemoryUsedGB ?? 0);
        var memoryPercent = memoryUsed is not null ? memoryUsed / s!.MemoryTotalGB * 100 : null;
        var commit = Value(s?.CommitPercentAvailable == true, s?.CommitPercent ?? 0);
        var faults = Value(s?.HardFaultsAvailable == true, s?.HardFaultsPerSecond ?? 0);
        memoryCard.Update(
        [
            new("RAM GB", memoryUsed is null ? null : $"{memoryUsed:0.0}/{s!.MemoryTotalGB:0}", For(Heat.Memory, memoryPercent),
                "Physical RAM in use against usable capacity.", memoryUsed, "GB", s?.MemoryTotalGB),
            new("COMMIT", Text(commit, "0'%'"), For(Heat.Memory, commit), "Committed memory vs. RAM + page file", commit, "%", 100),
            new("PAGE-INS/s", Text(faults, "#,0"), null, "Windows Memory / Pages Input/sec: pages read from disk, including executable and mapped-file reads. Not the number of hard-fault events; alone it does not prove memory pressure.", faults, "/s"),
        ], memoryUsed, s?.MemoryTotalGB ?? 0, For(Heat.Memory, memoryPercent), "RAM used", unit: "GB",
            sampleTime: snapshot.Time, sampleMilliseconds: snapshot.MonotonicMilliseconds);

        var receive = Value(s?.NetworkAvailable == true, s?.NetworkReceiveMbps ?? 0);
        var transmit = Value(s?.NetworkAvailable == true, s?.NetworkTransmitMbps ?? 0);
        var rtt = Value(s?.PeerRttAvailable == true, s?.PeerRttMs ?? 0);
        var jitter = Value(s?.PeerJitterAvailable == true, s?.PeerJitterMs ?? 0);
        var loss = Value(s?.PeerLossAvailable == true, s?.PeerLossPercent ?? 0);
        var rttLevel = Math.Max(rtt is null ? 0 : Heat.Rtt.Level(rtt.Value), jitter is null ? 0 : Heat.Jitter.Level(jitter.Value));
        var networkHealth = NetworkTelemetryHealth.Evaluate(s);
        var flowState = networkHealth.Label;
        var flowDetails = s is null ? "Native system telemetry unavailable."
            : $"App flow: {s.NetworkFlowStatus ?? "status unavailable"}" +
              (s.NetworkFlowAvailable ? $" | PID {s.NetworkFlowProcessId}: {ByteUnits.Rate(ByteUnits.FromMegabits(s.NetworkFlowReceiveMbps))} ↓ / {ByteUnits.Rate(ByteUnits.FromMegabits(s.NetworkFlowTransmitMbps))} ↑ to {s.NetworkFlowPeer ?? "unknown peer"} ({s.NetworkFlowWindowSeconds ?? 5:0.0} s window)" : "") +
              (s.NetworkFlowLostEvents > 0 ? $" | {s.NetworkFlowLostEvents} ETW events lost" : "") +
              $" | RTT: {(s.PeerRttAvailable ? $"{s.PeerRttMs:0.0} ms ({s.PeerRttSource})" : s.PeerRttStatus ?? "unavailable")}";
        var gatewayAge = gateway is not null ? snapshot.Time - gateway.Time : TimeSpan.MaxValue;
        var gatewayProbe = gateway is not null && gatewayAge >= TimeSpan.Zero && gatewayAge < TimeSpan.FromSeconds(5)
            ? gateway.ProbeTimeMs : null;
        var traffic = receive is { } received && transmit is { } sent ? received + sent : (double?)null;
        overviewNetworkDirectionCapacity = s?.NetworkDirectionCapacityBytesPerSecond;
        if (overviewNetworkDirectionCapacity is null && s?.Source is null)
        {
            var links = hardwareInventory.Adapters.Where(adapter => adapter.Connected && adapter.LinkBitsPerSecond is > 0).ToArray();
            if (links.Length > 0) overviewNetworkDirectionCapacity = links.Sum(adapter => (double)adapter.LinkBitsPerSecond!.Value) / 8;
        }
        networkCard.Update(
        [
            new("DOWN/s", receive is { } down ? ByteUnits.Rate(ByteUnits.FromMegabits(down)) : null, null, "Whole-PC network download per second", receive, "Mbps", overviewNetworkDirectionCapacity / 125_000),
            new("UP/s", transmit is { } up ? ByteUnits.Rate(ByteUnits.FromMegabits(up)) : null, null, "Whole-PC network upload per second", transmit, "Mbps", overviewNetworkDirectionCapacity / 125_000),
            new("GW PROBE ms", Text(gatewayProbe, "0.00"), HeatBrushes.Neutral,
                $"Gateway: {gateway?.Address ?? "(unavailable)"} / {gateway?.Status ?? "Waiting"}\nICMP elapsed time includes local scheduling; ~1 probe/s.\n60 s: median {Text(gateway?.MedianProbeMs, "0.00") ?? "--"} ms / p95 {Text(gateway?.P95ProbeMs, "0.00") ?? "--"} ms / {gateway?.Timeouts ?? 0}/{gateway?.Attempts ?? 0} timeouts.",
                gatewayProbe, "ms"),
            new(s?.PeerRttSource == "UDP~" ? "EST PING ms" : "PING ms", Text(rtt, "0.0"), HeatBrushes.ForLevel(rttLevel),
                $"Round-trip time to the server the foreground app is talking to.{(s?.PeerRttSource == "UDP~" ? " Estimated from packet timing (UDP), so treat it as approximate." : "")} {flowDetails}"),
            new("JITTER ms", Text(jitter, "0.0"), For(Heat.Jitter, jitter),
                "Variation reported for the foreground app's peer timing. Not gateway jitter and not proof of game or call impact.", jitter, "ms"),
            new("RESENT", Text(loss, "0.0'%'"), For(Heat.Loss, loss), "Reported retransmission share for the observed app flow. Retransmissions can have several causes; this is not a direct measurement of network packet loss.", loss, "%", 100),
            new("APP NET", flowState switch { "ACTIVE" => "Tracking", "IDLE" => "No traffic", "ADMIN" => "Blocked", "LOST" => "Dropping", _ => "Off" }, flowState == "ACTIVE" ? HeatBrushes.Neutral : HeatBrushes.Stale,  $"{networkHealth.Summary} {networkHealth.NextStep} {flowDetails}"),
        ], traffic is { } mbps ? ByteUnits.FromMegabits(mbps) : null, overviewNetworkDirectionCapacity * 2 ?? 0,
            HeatBrushes.Neutral, "Network receive + send", unit: "B/s",
            sampleTime: snapshot.Time, sampleMilliseconds: snapshot.MonotonicMilliseconds);

        var read = Value(s?.DiskAvailable == true, s?.DiskReadMBps ?? 0);
        var write = Value(s?.DiskAvailable == true, s?.DiskWriteMBps ?? 0);
        var readLatency = Value(s?.DiskReadLatencyAvailable == true, s?.DiskReadLatencyMs ?? 0);
        var writeLatency = Value(s?.DiskWriteLatencyAvailable == true, s?.DiskWriteLatencyMs ?? 0);
        var nativeHardware = snapshot.HardwareCounters ??
            (Environment.TickCount64 - latestHardwareCountersAt is >= 0 and <= 3000 ? latestHardwareCounters : null);
        var physicalDisks = nativeHardware?.Disks;
        static double? SumDiskValues(IEnumerable<double>? values)
        {
            var measured = values?.ToArray();
            return measured is { Length: > 0 } && measured.All(value => double.IsFinite(value) && value >= 0) ? measured.Sum() : null;
        }
        var physicalRead = SumDiskValues(physicalDisks?.Values.Select(disk => disk.ReadBytesPerSecond));
        var physicalWrite = SumDiskValues(physicalDisks?.Values.Select(disk => disk.WriteBytesPerSecond));
        var busiestDisk = physicalDisks?.Where(disk => double.IsFinite(disk.Value.ActivePercent) && disk.Value.ActivePercent >= 0)
            .OrderByDescending(disk => disk.Value.ActivePercent).FirstOrDefault();
        double? diskActive = busiestDisk is { Value: { } counter } ? counter.ActivePercent : null;
        var diskName = busiestDisk is { Value: { } diskCounter } disk
            ? $"Disk {disk.Key} ({diskCounter.Volumes})" : null;
        diskCard.Update(
        [
            new("READ/s", physicalRead is { } readBytes ? ByteUnits.Rate(readBytes) : read is { } readRate ? ByteUnits.Rate(ByteUnits.FromMegabytes(readRate)) : null,
                null, "Total measured physical-disk reads per second.", physicalRead / 1_000_000 ?? read, "MB/s"),
            new("WRITE/s", physicalWrite is { } writeBytes ? ByteUnits.Rate(writeBytes) : write is { } writeRate ? ByteUnits.Rate(ByteUnits.FromMegabytes(writeRate)) : null,
                null, "Total measured physical-disk writes per second.", physicalWrite / 1_000_000 ?? write, "MB/s"),
            new("Busiest disk", diskName, null, "Physical disk with the highest measured active time. Active time is not a measurement of maximum transfer capacity."),
            new("READ ms", Text(readLatency, "0.0"), For(Heat.DiskLatency, readLatency), "Average read latency of the busiest physical disk.", readLatency, "ms"),
            new("WRITE ms", Text(writeLatency, "0.0"), For(Heat.DiskLatency, writeLatency), "Average write latency of the busiest physical disk.", writeLatency, "ms"),
        ], diskActive, 100, For(Heat.Load, diskActive), "Busiest physical disk active time",
            sampleTime: snapshot.Time, sampleMilliseconds: snapshot.MonotonicMilliseconds);
        machineOverview.Update(snapshot, resourceInstruments, nativeHardware);
    }

    private void UpdateGpuResources(MonitorSnapshot snapshot, OverlayTelemetry? system,
        Func<bool, double, double?> value, Func<double?, string, string?> text, Func<HeatScale, double?, Brush> brush)
    {
        if (snapshot.GpuAdapters.Count > 0)
        {
            resourceInstruments.Remove(gpuCard);
            var ids = snapshot.GpuAdapters.Select(sample => sample.Adapter.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var removed in gpuCards.Keys.Where(id => !ids.Contains(id)).ToArray())
            {
                resourceInstruments.Remove(gpuCards[removed]);
                gpuCards.Remove(removed);
            }
            var nvidiaCount = snapshot.GpuAdapters.Count(sample => sample.Adapter.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase));
            foreach (var sample in snapshot.GpuAdapters)
            {
                if (!gpuCards.TryGetValue(sample.Adapter.Id, out var card))
                {
                    card = AddCard($"GPU {gpuCards.Count} · {sample.Adapter.Name}", ThemePalette.SeriesCyan3);
                    resourceInstruments.Remove(card);
                    resourceInstruments.Insert(gpuCards.Count, card);
                    gpuCards.Add(sample.Adapter.Id, card);
                }
                var sensors = HardwareModelBuilder.MatchGpuSample(sample.Adapter, snapshot.GpuStates, nvidiaCount);
                UpdateWindowsGpuCard(card, sample, sensors, snapshot, text, brush);
            }
            return;
        }
        var adapters = hardwareInventory.Devices
            .Where(device => device.Class.Equals("Display", StringComparison.OrdinalIgnoreCase) && device.IsPci)
            .OrderByDescending(device => device.DedicatedMemoryBytes ?? 0)
            .ToArray();
        if (adapters.Length > 1)
        {
            resourceInstruments.Remove(gpuCard);
            var ids = adapters.Select(device => device.InstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var removed in gpuCards.Keys.Where(id => !ids.Contains(id)).ToArray())
            {
                resourceInstruments.Remove(gpuCards[removed]);
                gpuCards.Remove(removed);
            }

            var nvidiaCount = adapters.Count(device => device.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase));
            var samples = snapshot.GpuStates.Count > 0
                ? snapshot.GpuStates
                : snapshot.GpuState is { } one ? [one] : [];
            foreach (var adapter in adapters)
            {
                if (!gpuCards.TryGetValue(adapter.InstanceId, out var card))
                {
                    card = AddCard($"GPU · {adapter.Name}", ThemePalette.SeriesCyan3);
                    gpuCards.Add(adapter.InstanceId, card);
                }

                var sample = HardwareModelBuilder.MatchGpuSample(adapter, samples, nvidiaCount);
                UpdateGpuCard(card, adapter, sample, snapshot, value, text, brush);
            }

            return;
        }

        foreach (var card in gpuCards.Values) resourceInstruments.Remove(card);
        gpuCards.Clear();
        if (!resourceInstruments.Contains(gpuCard)) resourceInstruments.Insert(0, gpuCard);

        var gpuLoad = value(system?.GpuLoadAvailable == true, system?.GpuLoadPercent ?? 0);
        var gpuTemp = value(system?.GpuTemperatureAvailable == true, system?.GpuTemperatureCelsius ?? 0);
        var gpuClock = value(system?.GpuClockAvailable == true, (system?.GpuClockMHz ?? 0) / 1000);
        var gpuPower = value(system?.GpuPowerAvailable == true, system?.GpuPowerPercent ?? 0);
        var vramUsed = value(system?.VramUsedAvailable == true && system.VramTotalMB > 0, (system?.VramUsedMB ?? 0) / 1024);
        var vramPercent = vramUsed is not null ? system!.VramUsedMB / system.VramTotalMB * 100 : (double?)null;
        gpuCard.Update(
        [
            new("LOAD", text(gpuLoad, "0'%'"), brush(Heat.Load, gpuLoad)),
            new("TEMP", text(gpuTemp, "0'°'"), brush(Heat.GpuTemperature, gpuTemp), GraphValue: gpuTemp, GraphUnit: "C"),
            new("GHz", text(gpuClock, "0.00"), gpuPower is null ? null : brush(Heat.GpuPower, gpuPower), gpuPower is null ? null : $"Board power {gpuPower:0}% of limit"),
            new("VRAM GB", vramUsed is null ? null : $"{vramUsed:0.0}/{system!.VramTotalMB / 1024:0}", brush(Heat.Memory, vramPercent)),
            new("FAN RPM", system is { GpuFanAvailable: true } ? $"{system.GpuFanRpm:0}" : null, null,
                system is { GpuFanAvailable: true }
                    ? "Reported GPU fan speed. A zero reading alone does not establish why the fan is stopped."
                    : "GPU fan-speed telemetry is unavailable."),
        ], gpuLoad, 100, brush(Heat.Load, gpuLoad), "GPU load",
            sampleTime: snapshot.Time, sampleMilliseconds: snapshot.MonotonicMilliseconds);
    }

    private static void UpdateWindowsGpuCard(ResourceInstrument card, WindowsGpuSample sample, NvmlGpuSample? sensors,
        MonitorSnapshot snapshot, Func<double?, string, string?> text, Func<HeatScale, double?, Brush> brush)
    {
        const double gibibyte = 1_073_741_824d;
        var adapter = sample.Adapter;
        card.AdapterLuid = adapter.Luid;
        var load = sample.LoadPercent;
        var dedicated = sample.DedicatedUsedBytes / gibibyte;
        var shared = sample.SharedUsedBytes / gibibyte;
        // NVML samples at 1 Hz; LHM sensors refresh every 2 s, so NVML wins for headline values when present.
        var temperatureSensor = sensors?.TemperatureCelsius is not null ? null
            : sample.Sensors.FirstOrDefault(sensor => sensor.Kind == "Temperature" && sensor.Name == "GPU Core")
                ?? sample.Sensors.FirstOrDefault(sensor => sensor.Kind == "Temperature");
        var temperature = sensors?.TemperatureCelsius ?? temperatureSensor?.Value;
        var clockSensor = sensors?.GraphicsClockMHz is not null ? null
            : sample.Sensors.FirstOrDefault(sensor => sensor.Kind == "Clock" && sensor.Name == "GPU Core");
        var clockMHz = sensors?.GraphicsClockMHz ?? clockSensor?.Value;
        var metrics = new List<CardMetric>
        {
            new("LOAD", text(load, "0'%'"), brush(Heat.Load, load),
                $"{sample.EngineSource}: busiest engine across all processes on this adapter, identified by adapter LUID."),
            new("DEDICATED GB", dedicated is { } used ? $"{used:0.00}/{adapter.DedicatedCapacityBytes / gibibyte:0.00}" : null,
                null, $"{sample.MemorySource}: dedicated memory usage against DXGI driver-exposed capacity; reserved memory can make capacity smaller than installed VRAM.",
                dedicated, "GB", adapter.DedicatedCapacityBytes > 0 ? adapter.DedicatedCapacityBytes / gibibyte : null),
            new("SHARED GB", shared is { } sharedUsed ? $"{sharedUsed:0.00}/{adapter.SharedCapacityBytes / gibibyte:0.00}" : null,
                null, "System RAM used by this GPU. Shared capacity is a limit, not reserved VRAM.",
                shared, "GB", adapter.SharedCapacityBytes > 0 ? adapter.SharedCapacityBytes / gibibyte : null),
            new("TEMP", text(temperature, "0'°'"), brush(Heat.GpuTemperature, temperature),
                temperatureSensor is not null ? $"{temperatureSensor.Name}. {sample.SensorStatus}"
                    : sensors is not null ? "NVML temperature for this adapter." : sample.SensorStatus,
                temperature, "C"),
            new("GHz", clockMHz is { } clock ? $"{clock / 1000:0.00}" : null, null,
                clockSensor is not null ? $"{clockSensor.Name}. {sample.SensorStatus}"
                    : sensors is not null ? "NVML graphics clock." : sample.SensorStatus,
                clockMHz / 1000, "GHz"),
        };
        var powerSensor = sensors?.PowerWatts is not null ? null
            : sample.Sensors.FirstOrDefault(sensor => sensor.Kind == "Power" && sensor.Name == "GPU Package")
                ?? sample.Sensors.FirstOrDefault(sensor => sensor.Kind == "Power");
        var powerWatts = sensors?.PowerWatts ?? powerSensor?.Value;
        var memoryClockSensor = sensors?.MemoryClockMHz is not null ? null
            : sample.Sensors.FirstOrDefault(sensor => sensor.Kind == "Clock" && sensor.Name == "GPU Memory");
        var memoryClock = sensors?.MemoryClockMHz ?? memoryClockSensor?.Value;
        metrics.Add(new("WATTS", text(powerWatts, "0.0"), null,
            powerSensor is not null ? $"{powerSensor.Name}. {sample.SensorStatus}"
                : sensors is not null ? "NVML board power." : sample.SensorStatus, powerWatts, "W"));
        metrics.Add(new("MEM MHz", text(memoryClock, "0"), null,
            memoryClockSensor is not null ? $"{memoryClockSensor.Name}. {sample.SensorStatus}"
                : sensors is not null ? "NVML memory clock." : sample.SensorStatus, memoryClock, "MHz", GraphOnly: true));
        if (sensors is not null)
        {
            metrics.Add(new("FAN %", text(sensors.FanPercent, "0"), null, "NVML fan duty, not RPM.", sensors.FanPercent, "%", 100, GraphOnly: true));
        }
        foreach (var engine in sample.Engines.OrderBy(engine => engine.Key, StringComparer.Ordinal))
        {
            var label = WindowsGpuSample.EngineLabel(engine.Key);
            metrics.Add(new(label, text(engine.Value, "0'%'"), brush(Heat.Load, engine.Value),
                $"{sample.EngineSource}: engine {engine.Key} across processes on {adapter.Name}. Different engines are not additive.",
                engine.Value, "%", 100, GraphOnly: true));
        }
        foreach (var sensor in sample.Sensors)
        {
            var label = $"{sensor.Name} ({sensor.Kind}, {sensor.Unit})";
            metrics.Add(new(label, text(sensor.Value, "0.##"), null, sample.SensorStatus,
                sensor.Value, sensor.Unit, sensor.Unit == "%" ? 100 : null, GraphOnly: true));
        }
        card.Update(metrics, load, 100, brush(Heat.Load, load), $"{adapter.Name} busiest WDDM engine",
            sampleTime: snapshot.Time, sampleMilliseconds: snapshot.MonotonicMilliseconds);
    }

    private static void UpdateGpuCard(ResourceInstrument card, HardwareDevice adapter, NvmlGpuSample? sample,
        MonitorSnapshot snapshot, Func<bool, double, double?> value, Func<double?, string, string?> text,
        Func<HeatScale, double?, Brush> brush)
    {
        if (sample is null)
        {
            card.Update(
            [
                new("LOAD", null, null, "Per-adapter telemetry is unavailable; system-wide readings are intentionally not assigned to a specific GPU."),
                new("TEMP", null, null, "Per-adapter telemetry is unavailable."),
                new("VRAM", adapter.DedicatedMemoryBytes is > 0 ? $"--/{ByteUnits.Size(adapter.DedicatedMemoryBytes.Value)}" : null, null,
                    "Dedicated memory capacity is static inventory; current usage is unavailable for this adapter."),
            ], null, 100, HeatBrushes.Stale, $"{adapter.Name} load",
                sampleTime: snapshot.Time, sampleMilliseconds: snapshot.MonotonicMilliseconds);
            return;
        }

        var load = value(sample.UtilizationPercent.HasValue, sample.UtilizationPercent ?? 0);
        var temperature = value(sample.TemperatureCelsius.HasValue, sample.TemperatureCelsius ?? 0);
        var power = sample.PowerWatts is { } watts && sample.PowerLimitWatts is { } limit && limit > 0
            ? watts / limit * 100 : (double?)null;
        var memoryUsed = sample.MemoryUsedBytes;
        var memoryTotal = sample.MemoryTotalBytes ?? adapter.DedicatedMemoryBytes;
        var memoryPercent = memoryUsed is { } used && memoryTotal is > 0 ? used / (double)memoryTotal.Value * 100 : (double?)null;
        var metrics = new List<CardMetric>
        {
            new("LOAD", text(load, "0'%'"), brush(Heat.Load, load)),
            new("TEMP", text(temperature, "0'°'"), brush(Heat.GpuTemperature, temperature), GraphValue: temperature, GraphUnit: "C"),
            new("GHz", sample.GraphicsClockMHz is { } clock ? $"{clock / 1000:0.00}" : null,
                power is null ? null : brush(Heat.GpuPower, power), power is null ? "Board power telemetry unavailable." : $"Board power {power:0}% of limit"),
            new("VRAM GB", memoryUsed is { } usedBytes && memoryTotal is > 0
                ? $"{usedBytes / 1_073_741_824d:0.0}/{memoryTotal.Value / 1_073_741_824d:0.0}" : null, brush(Heat.Memory, memoryPercent)),
            new("FAN %", sample.FanPercent is { } fan ? $"{fan:0}" : null, null,
                "NVML reports fan duty percent; this is not fan RPM."),
        };
        card.Update(metrics, load, 100, brush(Heat.Load, load), $"{sample.Name} load",
            sampleTime: snapshot.Time, sampleMilliseconds: snapshot.MonotonicMilliseconds);
    }
}
