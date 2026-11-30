using ResponsivenessManager.Core.Collectors;

namespace ResponsivenessManager.Core.Analysis;

public sealed record VerdictInput(
    TargetSummary? Target,
    ProcessRow? TargetRow,
    OverlayTelemetry? System,
    double MachineCpuPercent,
    ProcessRow? TopOther,
    IReadOnlyList<DriverRow> Drivers,
    IReadOnlyList<HitchEvent> RecentHitches)
{
    public HardwareErrorSummary? HardwareErrors { get; init; }
    public SystemEventSummary? SystemEvents { get; init; }
    public double? KernelMaxCoreInterruptPercent { get; init; }
    public IReadOnlyList<Hardware.NvmlGpuSample> GpuStates { get; init; } = [];
    public IReadOnlyList<Hardware.WindowsGpuSample> GpuAdapters { get; init; } = [];
    /// <summary>Machine-wide ready→running waits from the kernel trace; null when the sample was incomplete.</summary>
    public CpuWaitSummary? CpuWait { get; init; }
}

/// <summary>Turns measurements into plain-English findings, worst first. Every finding cites the number behind it.</summary>
public static class VerdictEngine
{
    public static Verdict Evaluate(VerdictInput input)
    {
        var findings = new List<Finding>();
        var name = input.Target?.Name ?? "The foreground app";
        var system = input.System;
        var row = input.TargetRow;

        if (row is { Hung: true })
        {
            findings.Add(new Finding(Severity.Problem, 1, $"{name} is not responding", "Give it a few seconds, then end the task if clicks still do nothing. The window missed the response check."));
        }
        else if (row?.UiResponseMs is { } uiMs)
        {
            Add(findings, Heat.UiResponse, uiMs, $"{name}'s UI message probe took {uiMs:0} ms", "Open its process details to see what the UI thread is busy with. Window message round trip only. Not keyboard, mouse or rendering latency.");
        }

        if (input.RecentHitches.Count > 0)
        {
            var dominant = input.RecentHitches
                .GroupBy(hitch => hitch.Primary.Kind)
                .OrderByDescending(group => group.Count())
                .First();
            var example = dominant.OrderByDescending(hitch => hitch.FrameMs).First();
            var worstFrame = input.RecentHitches.Max(hitch => hitch.FrameMs);
            var count = input.RecentHitches.Count;
            var level = Math.Max(Heat.Hitches.Level(count), Heat.HitchFrameMs.Level(worstFrame));
            if (Heat.SeverityOf(level) >= Severity.Notice)
            {
                findings.Add(new Finding(Heat.SeverityOf(level), level,
                    $"{count} hitch{(count == 1 ? "" : "es")} in 10 s, associated with {HitchCorrelator.Describe(dominant.Key)}",
                    $"Worst: {worstFrame:0} ms frame (normal {example.TypicalMs:0.0} ms). {example.Primary.Text}."));
            }
        }

        var responseSymptoms = findings.ToList();

        // A saturated thread in a GPU-bound app is a spin/worker thread, not the limiter.
        if (row is not null && row.BusiestThreadPercent >= 90 && input.Target?.Bound != "GPU")
        {
            var title = $"{name} has a saturated CPU thread ({row.BusiestThreadPercent:0}%)";
            findings.Add(new Finding(Severity.Warning, Heat.CoreLoad.Level(row.BusiestThreadPercent), title,
                "Open CPU details to check clocks and boost. " +
                (input.Target?.Bound == "CPU" ? "Frames are CPU-bound too. " : "") +
                "Frame caps, waiting or spinning can keep a thread busy."));
        }

        var coreInterrupt = input.KernelMaxCoreInterruptPercent ??
            (system is { MaxCoreDpcIsrAvailable: true } ? system.MaxCoreDpcIsrPercent : (double?)null);
        var waitCause = CpuWaitCause(input, coreInterrupt);
        var findingsBeforeWait = findings.Count;
        if (row?.CpuWaitP99Ms is { } targetWait)
        {
            var longest = row.CpuWaitLongestMs is { } longestMs ? $" Longest wait {longestMs:0.0} ms." : "";
            Add(findings, Heat.ProcessCpuWait, targetWait, $"{name} waited up to {targetWait:0.0} ms for a CPU core (p99)", waitCause.Action + longest);
        }

        if (input.CpuWait is { } machineCpuWait)
        {
            var hit = machineCpuWait.WorstProcess is null ? "" : $" Hit hardest: {machineCpuWait.WorstProcess} (p99 {machineCpuWait.WorstProcessP99Ms:0.0} ms).";
            Add(findings, Heat.CpuWait, machineCpuWait.P99Ms, $"Threads waited up to {machineCpuWait.P99Ms:0.0} ms for a CPU core (p99)", waitCause.Action + hit);
        }

        var waitSymptoms = findings.Skip(findingsBeforeWait).ToList();
        var waitBlamedTopOther = waitCause.BlamesTopOther && waitSymptoms.Count > 0;

        if (input.Target?.Bound == "GPU")
        {
            var adapterIndex = input.TargetRow?.GpuAdapterIndex;
            var gpu = adapterIndex is { } index
                ? input.GpuStates.FirstOrDefault(sample => sample.Index == index)
                : input.GpuAdapters.Count <= 1 && input.GpuStates.Count == 1 ? input.GpuStates[0] : null;
            var windowsGpu = input.TargetRow?.GpuAdapterLuid is { } luid
                ? input.GpuAdapters.FirstOrDefault(sample => sample.Adapter.Luid == luid)
                : input.GpuAdapters.Count == 1 ? input.GpuAdapters[0] : null;
            var gpuLoad = windowsGpu?.LoadPercent ?? gpu?.UtilizationPercent ??
                (input.GpuAdapters.Count == 0 && input.GpuStates.Count == 0 && system is { GpuLoadAvailable: true } ? system.GpuLoadPercent : (double?)null);
            var powerPercent = gpu?.PowerWatts is { } watts && gpu.PowerLimitWatts is { } limit && limit > 0
                ? watts / limit * 100
                : input.GpuAdapters.Count == 0 && input.GpuStates.Count == 0 && system is { GpuPowerAvailable: true } ? system.GpuPowerPercent : (double?)null;
            var power = powerPercent is >= 98 ? $", reported power indicator {powerPercent:0}%" : "";
            if (gpuLoad is { } load)
            {
                var gpuName = windowsGpu?.Adapter.Name ?? gpu?.Name;
                var nameAndLoad = gpuName is null ? $"{load:0}% adapter load" : $"{gpuName} at {load:0}% load";
                findings.Add(new Finding(Severity.Good, Heat.LevelOf(Severity.Good), $"GPU timing occupies most of the Present interval ({nameAndLoad}{power})",
                    "This timing ratio is a heuristic, not proof of a bottleneck. Lower graphics settings only if the rate is too low for your needs."));
            }
            else
            {
                findings.Add(new Finding(Severity.Good, Heat.LevelOf(Severity.Good), "GPU timing occupies most of the Present interval",
                    "This timing ratio is a heuristic, not proof of a bottleneck. GPU load couldn't be matched to this app."));
            }
        }

        if (input.Drivers.Count > 0)
        {
            var driver = input.Drivers[0];
            var level = Math.Max(Heat.DpcLongestMs.Level(driver.LongestMs), Heat.DpcCorePercent.Level(driver.CorePercent));
            if (Heat.SeverityOf(level) >= Severity.Notice)
            {
                findings.Add(new Finding(Severity.Notice, Heat.LevelOf(Severity.Notice),
                    $"Driver interrupt activity observed: {driver.Description} ({driver.FileName})",
                    $"Update or roll back this driver if stutter lines up with it. Longest interrupt {driver.LongestMs:0.00} ms; {CpuShare.Format(driver.CorePercent)} CPU over 10 s."));
            }
        }

        if (coreInterrupt is { } core && Heat.SeverityOf(Heat.DpcCorePercent.Level(core)) >= Severity.Notice)
        {
            var top = input.Drivers.MaxBy(driver => driver.CorePercent);
            var title = $"DPC/ISR kept the busiest CPU {core:0}% busy";
            var source = input.KernelMaxCoreInterruptPercent is null ? " (coarse counter)" : " (exact kernel timing)";
            findings.Add(new Finding(Severity.Notice, Heat.LevelOf(Severity.Notice), title,
                "Threads on that CPU can't run during DPC/ISR activity" + source + ". " +
                (top is null ? "Check the Interrupts page for driver activity."
                    : $"{top.FileName} has the highest recent driver total across CPUs; it is not necessarily responsible for this CPU's activity.")));
        }

        if (row is not null && row.HardFaultsPerSecond > 0)
        {
            var duration = row is { KernelCountersAvailable: true, HardFaultWaitMs: >= 0 and var ms, KernelSampleSeconds: > 0 and var seconds } &&
                double.IsFinite(ms) && double.IsFinite(seconds)
                ? $" Observed page-in durations total {ms:0} ms over {seconds:0.##} s; concurrent durations can overlap." : "";
            Add(findings, Heat.ProcessHardFaults, row.HardFaultsPerSecond, $"{name}: {row.HardFaultsPerSecond:0} hard faults/s",
                "Page-ins include first-time and mapped-file loads, not just memory pressure." + duration);
        }

        if (system is { CommitPercentAvailable: true })
        {
            Add(findings, Heat.Memory, system.CommitPercent, $"Memory commit at {system.CommitPercent:0}%", "Close unused apps or enlarge the page file. Near 100%, allocations fail.");
        }

        if (row?.DiskLatencyMs is { } diskMs)
        {
            Add(findings, Heat.DiskLatency, diskMs, $"{name}'s completed disk requests average {diskMs:0} ms", "Check the Storage page for the busy drive. Average read/write service time, not whole file operations.");
        }

        if (system is { CpuPerformanceLimitAvailable: true } && system.CpuPerformanceLimitPercent < 100)
        {
            Add(findings, Heat.CpuLimit, system.CpuPerformanceLimitPercent, $"Windows CPU performance limit at {system.CpuPerformanceLimitPercent:0}% of nominal",
                "Check power plan and cooling in CPU details. Windows reports reduced guaranteed performance.");
        }

        if (system?.CpuThermalHeadroomCelsius is { } thermalHeadroom && thermalHeadroom <= Heat.ThermalHeadroom.Bad + 2)
        {
            Add(findings, Heat.ThermalHeadroom, thermalHeadroom, $"CPU at {system.CpuTemperatureCelsius:0} C, {thermalHeadroom:0} C below its {system.CpuThermalLimitCelsius:0} C firmware limit",
                "Improve CPU cooling. Boost drops as it nears the limit.");
        }

        if (system?.CpuPowerLimitUse is { Percent: >= 95 } powerUse)
        {
            Add(findings, Heat.PowerLimitUse, powerUse.Percent, $"CPU {powerUse.Name} at {powerUse.Percent:0}% of its firmware limit",
                "Raise the firmware power limit if cooling allows. Boost is capped here.");
        }

        if (system?.SaturatedCoreActiveMHz is { } coreMHz && system.CpuCoreBaseMHz > 0 &&
            coreMHz < system.CpuCoreBaseMHz * Heat.SaturatedCoreBelowBaseFraction)
        {
            findings.Add(new Finding(Severity.Warning, Heat.LevelOf(Severity.Warning),
                $"Busiest CPU core runs {coreMHz:0} MHz while {system.CpuBusiestCoreBusyPercent:0}% busy, below its {system.CpuCoreBaseMHz:0} MHz base clock",
                "Check cooling, VRM temperature and firmware power limits. A busy core below base is being held back, not idling."));
        }

        foreach (var fan in system?.BoardStoppedFans ?? [])
        {
            findings.Add(new Finding(Severity.Notice, Heat.LevelOf(Severity.Notice), $"{fan} reports 0 RPM",
                "Check the fan if temperatures climb. Fan-stop curves stop fans on purpose, so 0 RPM alone does not establish a cooling failure."));
        }

        foreach (var rail in system?.BoardRailsOutOfTolerance ?? [])
        {
            findings.Add(new Finding(Severity.Warning, Heat.LevelOf(Severity.Warning),
                $"{rail.Name} rail measured {rail.Volts:0.00} V ({(rail.Volts - rail.Nominal) / rail.Nominal * 100:+0;-0}% from nominal)",
                "Recheck under load before replacing the PSU. Outside ATX ±5% even allowing for sensor error."));
        }

        if (input.HardwareErrors is { Available: true, Events.Count: > 0 } hardware)
        {
            var recent = hardware.Since(DateTime.Now.AddDays(-1)).ToArray();
            var fatal = hardware.Fatal > 0;
            var severity = fatal || recent.Length > 0 ? Severity.Problem : Severity.Warning;
            var latest = hardware.Events[^1];
            findings.Add(new Finding(severity, Heat.LevelOf(severity),
                fatal
                    ? $"{hardware.Fatal} uncorrected hardware error(s) logged by WHEA in the last {hardware.WindowDays} days"
                    : $"{hardware.Events.Count} corrected hardware error(s) logged by WHEA in the last {hardware.WindowDays} days{(recent.Length > 0 ? $", {recent.Length} in the last 24 h" : "")}",
                $"Return CPU and memory to stock and re-check. Latest: {latest.Describe()}. Corrected errors point at unstable overclocks, marginal RAM or a flaky PCIe link; uncorrected ones crash.")
            { History = recent.Length == 0 });
        }

        if (input.SystemEvents is { Available: true } systemEvents)
        {
            AddSystemEventFindings(findings, systemEvents, DateTime.Now);
        }

        if (system is { BoardMotherboardTemperatureAvailable: true })
        {
            Add(findings, Heat.MotherboardTemperature, system.BoardMotherboardTemperatureCelsius,
                $"Motherboard sensor at {system.BoardMotherboardTemperatureCelsius:0} C",
                "Improve case airflow. The board sensor reads air around the chipset and VRM.");
        }

        if (system is { WakeLatencyAvailable: true })
        {
            Add(findings, Heat.Wake, system.WakeLatencyMs, $"The diagnostic timer woke {system.WakeLatencyMs:0.0} ms late", "Check CPU wait and driver interrupts for the cause. Overlay timer thread only.");
        }

        if (!waitBlamedTopOther && input.MachineCpuPercent >= 85 && input.TopOther is { } other && Busy(other) >= 15)
        {
            findings.Add(new Finding(Severity.Warning, Heat.Load.Level(input.MachineCpuPercent), $"CPU {input.MachineCpuPercent:0}% busy, {other.Name} is {Busy(other):0}% busy",
                $"Pause or lower the priority of {other.Name}, then check {name} again." +
                (input.CpuWait is { } busyWait ? $" Threads waited up to {busyWait.P99Ms:0.0} ms for a core (p99)." : "")));
        }

        if (input.Target?.LatencyMs is { } latency)
        {
            Add(findings, Heat.Latency, latency, $"{latency:0} ms reported latency ({input.Target.LatencySource})", "Cap FPS just below refresh or turn on the game's low-latency mode. PresentMon estimate, not measured input-to-display.");
        }

        if (system is { PeerLossAvailable: true })
        {
            Add(findings, Heat.Loss, system.PeerLossPercent, $"{system.PeerLossPercent:0.0}% TCP retransmission ratio to {system.NetworkFlowPeer}", "Check Wi-Fi or cabling, or the remote server. Share of TCP data sent again on the foreground app's connection.");
        }

        if (system is { PeerJitterAvailable: true })
        {
            Add(findings, Heat.Jitter, system.PeerJitterMs, $"Network timing variation {system.PeerJitterMs:0} ms to {system.NetworkFlowPeer}", "Use a wired connection if this persists. TCP: Windows RTT variation estimator; UDP: receive-burst spacing.");
        }

        findings.Sort((left, right) => right.Level.CompareTo(left.Level));
        var worst = findings.FirstOrDefault(finding => finding.Severity >= Severity.Notice && !finding.History);
        if (worst is null)
        {
            var hasResponseEvidence = input.Target?.Frames is { Continuous: true } || input.Target?.LatencyMs is not null ||
                row?.UiResponseMs is not null || row is { Hung: true };
            if (!hasResponseEvidence && input.Target is null && input.CpuWait is { } machineWait)
            {
                var headline = $"No system slowdown measured: threads got a core within {machineWait.P99Ms:0.0} ms (p99)";
                const string detail = "Pick an app to also check its frames and UI.";
                return new Verdict(Severity.Good, 0, headline, detail, findings);
            }

            if (!hasResponseEvidence)
            {
                var headline = $"{name}: response data unavailable";
                var detail = "No continuous Present data or completed UI response check yet; system readings alone cannot establish it was responsive." +
                    (row?.CpuWaitP99Ms is { } quietWait ? $" Its threads waited up to {quietWait:0.0} ms for a core (p99)." : "") +
                    (input.CpuWait is { } systemWait ? $" System-wide, threads got a core within {systemWait.P99Ms:0.0} ms (p99)." : "");
                findings.Add(new Finding(Severity.Notice, Heat.LevelOf(Severity.Notice), headline, detail));
                return new Verdict(Severity.Notice, Heat.LevelOf(Severity.Notice), headline, detail, findings);
            }

            var frames = input.Target?.Frames is { Continuous: true } stats ? $" at {stats.Fps:0} Presents/s, 1% low {stats.OnePercentLowFps:0}" : "";
            var good = findings.FirstOrDefault(finding => !finding.History);
            var goodDetail = input.Target?.Frames is not { Continuous: true }
                ? "No continuous Present data; rendering stalls can't be assessed." + (good is null ? "" : $" {good.Title}.")
                : good?.Title ?? "Everything measured looks normal.";
            return new Verdict(Severity.Good, 0, $"{name}: no slowdown detected{frames}", goodDetail, findings);
        }

        return Synthesize(findings, responseSymptoms, waitSymptoms, worst);
    }

    /// <summary>
    /// One moment, one verdict: what the user feels leads; the strongest condition present at the same moment is attached to it.
    /// CPU-wait symptoms already name their cause.
    /// </summary>
    private static Verdict Synthesize(List<Finding> findings, List<Finding> responseSymptoms, List<Finding> waitSymptoms, Finding worst)
    {
        var symptom = responseSymptoms.Concat(waitSymptoms).Where(finding => finding.Severity >= Severity.Notice).MaxBy(finding => finding.Level);
        if (symptom is null)
        {
            return new Verdict(worst.Severity, worst.Level, worst.Title, worst.Detail, findings);
        }

        var detail = symptom.Detail;
        if (responseSymptoms.Contains(symptom) && findings
                .Where(finding => finding.Severity >= Severity.Notice && !finding.History && !responseSymptoms.Contains(finding))
                .MaxBy(finding => finding.Level) is { } condition)
        {
            detail += $" Also now: {condition.Title}.";
        }

        return new Verdict(worst.Severity, worst.Level, symptom.Title, detail, findings);
    }

    /// <summary>
    /// Suggests context to investigate for ready-thread waits; concurrent activity does not establish a cause.
    /// </summary>
    // Contention compares scheduler time on both sides; utility moves with boost.
    private static double Busy(ProcessRow row) => row.BusyCpuPercent ?? row.CpuPercent;

    internal static (string Action, bool BlamesTopOther) CpuWaitCause(VerdictInput input, double? coreInterrupt)
    {
        if (coreInterrupt is { } core && Heat.SeverityOf(Heat.DpcCorePercent.Level(core)) >= Severity.Notice &&
            input.Drivers.MaxBy(driver => driver.CorePercent) is { } driver)
        {
            return ($"Check Interrupts: the busiest CPU spent {core:0}% in DPC/ISR. {driver.FileName} had the highest recent total across CPUs; its contribution to that CPU is unknown.", false);
        }

        if (input.MachineCpuPercent >= 85 && input.TopOther is { } other && Busy(other) >= 15)
        {
            return ($"Pause or lower the priority of {other.Name}: CPU is {input.MachineCpuPercent:0}% busy and it is {Busy(other):0}% busy.", true);
        }

        if (input.MachineCpuPercent >= 85)
        {
            return ($"Close background work: CPU is {input.MachineCpuPercent:0}% busy across many processes.", false);
        }

        if (input.System is { CpuPerformanceLimitAvailable: true, CpuPerformanceLimitPercent: < 100 } limited)
        {
            return ($"Check power plan and cooling: Windows caps the CPU at {limited.CpuPerformanceLimitPercent:0}%.", false);
        }

        return ("Check the CPU page for bursty work running alongside; cores aren't full, so waits come from short spikes or priority.", false);
    }

    /// <summary>
    /// Fresh stall-relevant entries describe what is happening now; critical entries from the last day describe the machine's health.
    /// WHEA entries are skipped because the hardware-error finding already reports them.
    /// </summary>
    internal static void AddSystemEventFindings(List<Finding> findings, SystemEventSummary summary, DateTime now)
    {
        var recent = summary.Between(now - TimeSpan.FromMinutes(2), now)
            .Where(item => item.Responsiveness && item.Weight >= SystemEventWeight.Minor && item.Area != SystemEventArea.Hardware)
            .ToArray();
        if (recent.Length > 0)
        {
            var latest = recent[^1];
            findings.Add(new Finding(Severity.Warning, Heat.LevelOf(Severity.Warning),
                $"Windows just logged: {latest.Title}" + (recent.Length > 1 ? $" (+{recent.Length - 1} more)" : ""),
                $"{latest.Source} at {latest.Time:HH:mm:ss}. {latest.Advice} The Events tab shows the 7-day picture."));
        }

        var critical = summary.Signatures.Where(signature => signature.Weight == SystemEventWeight.Critical && signature.Last24Hours > 0 &&
            signature.Area != SystemEventArea.Hardware).ToArray();
        if (critical.Length > 0)
        {
            var worst = critical[0];
            findings.Add(new Finding(Severity.Warning, Heat.LevelOf(Severity.Warning),
                $"Windows logged {critical.Sum(signature => signature.Last24Hours)} critical event(s) in the last 24 h: {worst.Title}",
                $"{worst.Latest.Source}, last at {worst.Last:MMM dd HH:mm}. {worst.Latest.Advice}")
            { History = true });
        }
    }

    private static void Add(List<Finding> findings, HeatScale scale, double value, string title, string detail, Severity minimumSeverity = Severity.Notice)
    {
        var level = scale.Level(value);
        var severity = Heat.SeverityOf(level);
        if (severity >= minimumSeverity)
        {
            findings.Add(new Finding(severity, level, title, detail));
        }
    }
}
