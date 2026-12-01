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
    public double? InterruptWindowSeconds { get; init; }
    public double? UiResponseBaselineMs { get; init; }
    public double? TargetCpuWaitBaselineMs { get; init; }
    public double? SystemCpuWaitBaselineMs { get; init; }
    public double? LatencyBaselineMs { get; init; }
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
        var urgentEvents = new List<Finding>();
        var name = input.Target?.Name ?? "The foreground app";
        var system = input.System;
        var row = input.TargetRow;
        var frames = input.Target?.Frames is { Continuous: true, Fps: > 0, OnePercentLowFps: >= 0 } candidate &&
            double.IsFinite(candidate.Fps) && double.IsFinite(candidate.OnePercentLowFps) ? candidate : null;
        var hasUiResponse = row?.UiResponseMs is >= 0 and var responseMs && double.IsFinite(responseMs);
        var hasLatency = input.Target?.LatencyMs is >= 0 and var latencyMs && double.IsFinite(latencyMs);
        var machineWait = input.CpuWait is { P99Ms: >= 0, Waits: > 0 } measuredWait && double.IsFinite(measuredWait.P99Ms)
            ? measuredWait : null;

        if (row is { Hung: true })
        {
            findings.Add(new Finding(Severity.Problem, 1, $"{name} is not responding", "The window missed the response check. Preserve unsaved work and inspect its UI-thread wait while it is unresponsive."));
        }
        else if (hasUiResponse && row?.UiResponseMs is { } uiMs)
        {
            Add(findings, Heat.UiResponse, uiMs, $"{name}'s UI message probe took {uiMs:0} ms{Compared(input.UiResponseBaselineMs)}", "Open its process details to see what the UI thread is busy with. Window message round trip only. Not keyboard, mouse or rendering latency." +
                Baseline(input.UiResponseBaselineMs, "UI probes"), baseline: input.UiResponseBaselineMs);
        }

        if (input.RecentHitches.Count > 0)
        {
            var dominant = input.RecentHitches
                .GroupBy(hitch => hitch.Primary.Kind)
                .OrderByDescending(group => group.Count())
                .First();
            var example = input.RecentHitches.MaxBy(hitch => hitch.FrameMs)!;
            var worstFrame = example.FrameMs;
            var count = input.RecentHitches.Count;
            var level = Math.Max(Heat.Hitches.Level(count), Heat.HitchFrameMs.Level(worstFrame));
            if (Heat.SeverityOf(level) >= Severity.Notice)
            {
                findings.Add(new Finding(Heat.SeverityOf(level), level,
                    $"{count} hitch{(count == 1 ? "" : "es")} in 10 s, associated with {HitchCorrelator.Describe(dominant.Key)}",
                    $"Worst Present interval: {worstFrame:0} ms (10-second median at detection: {example.TypicalMs:0.0} ms). {example.Primary.Text}. Association does not establish cause."));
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

        var coreInterruptValue = input.KernelMaxCoreInterruptPercent ??
            (system is { MaxCoreDpcIsrAvailable: true } ? system.MaxCoreDpcIsrPercent : (double?)null);
        var coreInterrupt = coreInterruptValue is >= 0 and var interruptValue && double.IsFinite(interruptValue)
            ? coreInterruptValue : null;
        var waitCause = CpuWaitCause(input, coreInterrupt);
        var findingsBeforeWait = findings.Count;
        if (row?.CpuWaitP99Ms is >= 0 and var targetWait && double.IsFinite(targetWait))
        {
            var longest = row.CpuWaitLongestMs is >= 0 and var longestMs && double.IsFinite(longestMs)
                ? $" Longest wait {longestMs:0.0} ms." : "";
            Add(findings, Heat.ProcessCpuWait, targetWait, $"{name}'s CPU-ready wait p99 estimate: {targetWait:0.0} ms{Compared(input.TargetCpuWaitBaselineMs)}",
                waitCause.Action + longest + " One event-time second, delayed 2–3 seconds for ETW delivery." +
                Baseline(input.TargetCpuWaitBaselineMs, "per-second target p99 estimates"), baseline: input.TargetCpuWaitBaselineMs);
        }

        if (machineWait is { } machineCpuWait)
        {
            var hit = machineCpuWait.WorstProcess is not null && double.IsFinite(machineCpuWait.WorstProcessP99Ms) &&
                machineCpuWait.WorstProcessP99Ms >= 0
                ? $" Highest ranked process p99: {machineCpuWait.WorstProcess} ({machineCpuWait.WorstProcessP99Ms:0.0} ms)." : "";
            Add(findings, Heat.CpuWait, machineCpuWait.P99Ms, $"System CPU-ready wait p99 estimate: {machineCpuWait.P99Ms:0.0} ms{Compared(input.SystemCpuWaitBaselineMs)}",
                waitCause.Action + hit + " One event-time second, delayed 2–3 seconds for ETW delivery." +
                Baseline(input.SystemCpuWaitBaselineMs, "per-second system p99 estimates"), baseline: input.SystemCpuWaitBaselineMs);
        }

        var waitSymptoms = findings.Skip(findingsBeforeWait).ToList();
        var waitIncludesTopOther = waitCause.HasTopOtherContext && waitSymptoms.Count > 0;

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

        if (input.Drivers.FirstOrDefault(driver => double.IsFinite(driver.LongestMs) && driver.LongestMs >= 0 &&
                                                   double.IsFinite(driver.CorePercent) && driver.CorePercent >= 0) is { } driver)
        {
            var level = Math.Max(Heat.DpcLongestMs.Level(driver.LongestMs), Heat.DpcCorePercent.Level(driver.CorePercent));
            if (Heat.SeverityOf(level) >= Severity.Notice)
            {
                findings.Add(new Finding(Severity.Notice, Heat.LevelOf(Severity.Notice),
                    $"Driver interrupt activity observed: {driver.Description} ({driver.FileName})",
                    $"Longest interrupt {driver.LongestMs:0.00} ms; {CpuShare.Format(driver.CorePercent)} CPU over 10 s. Compare Interrupts with a recording taken during the slowdown; overlap alone does not establish cause."));
            }
        }

        if (coreInterrupt is { } core && Heat.SeverityOf(Heat.DpcCorePercent.Level(core)) >= Severity.Notice)
        {
            var top = input.Drivers.Where(driver => double.IsFinite(driver.CorePercent) && driver.CorePercent >= 0)
                .MaxBy(driver => driver.CorePercent);
            var title = $"DPC/ISR kept the busiest CPU {core:0}% busy";
            var source = input.KernelMaxCoreInterruptPercent is not null ? " (kernel timing)" :
                input.InterruptWindowSeconds is { } seconds ? $" (Windows counter, {seconds:0.#}-second average)" : " (Windows counter)";
            findings.Add(new Finding(Severity.Notice, Heat.LevelOf(Severity.Notice), title,
                "Threads on that CPU can't run during DPC/ISR activity" + source + ". This alone does not establish a slowdown. " +
                (top is null ? "Compare the Interrupts page with a recording taken during a slowdown."
                    : $"{top.FileName} has the highest recent driver total across CPUs; it is not necessarily responsible for this CPU's activity. Compare Interrupts with a recording taken during a slowdown.")));
        }

        if (row is not null && row.HardFaultsPerSecond > 0)
        {
            var duration = row is { KernelCountersAvailable: true, HardFaultWaitMs: >= 0 and var ms, KernelSampleSeconds: > 0 and var seconds } &&
                double.IsFinite(ms) && double.IsFinite(seconds)
                ? $" Recent observed page-in durations total {ms:0} ms over {seconds:0.##} s; this delayed window may not overlap the current fault rate, and durations can overlap." : "";
            Add(findings, Heat.ProcessHardFaults, row.HardFaultsPerSecond, $"{name}: {row.HardFaultsPerSecond:0} hard faults/s",
                "Page-ins include first-time and mapped-file loads, not just memory pressure." + duration);
        }

        if (system is { CommitPercentAvailable: true })
        {
            Add(findings, Heat.Memory, system.CommitPercent, $"Memory commit at {system.CommitPercent:0}%", "Check committed memory and the commit limit on the Memory page. Allocations can fail when the limit is reached.");
        }

        if (row?.DiskLatencyMs is { } diskMs)
        {
            Add(findings, Heat.DiskLatency, diskMs, $"{name}'s recent completed disk requests average {diskMs:0} ms", "Check the Storage page for the busy drive. This delayed estimate is average read/write service time, not whole file operations or proof of a current slowdown.");
        }

        if (system is { CpuPerformanceLimitAvailable: true } && system.CpuPerformanceLimitPercent < 100)
        {
            Add(findings, Heat.CpuLimit, system.CpuPerformanceLimitPercent, $"Windows CPU performance limit at {system.CpuPerformanceLimitPercent:0}% of nominal",
                "Check power plan and cooling in CPU details. Windows reports reduced guaranteed performance.");
        }

        if (system?.CpuThermalHeadroomCelsius is { } thermalHeadroom && thermalHeadroom <= Heat.ThermalHeadroom.Bad + 2)
        {
            Add(findings, Heat.ThermalHeadroom, thermalHeadroom, $"CPU at {system.CpuTemperatureCelsius:0} C, {thermalHeadroom:0} C below its {system.CpuThermalLimitCelsius:0} C firmware limit",
                "Check CPU temperatures and clocks during the slowdown. Being near the reported limit does not by itself prove throttling.");
        }

        if (system?.CpuPowerLimitUse is { Percent: >= 95 } powerUse)
        {
            Add(findings, Heat.PowerLimitUse, powerUse.Percent, $"CPU {powerUse.Name} at {powerUse.Percent:0}% of its firmware limit",
                "Compare CPU clocks, temperature, and workload during the slowdown. A reading near a limit does not prove it caused a slowdown.");
        }

        if (system?.SaturatedCoreActiveMHz is { } coreMHz && system.CpuCoreBaseMHz > 0 &&
            coreMHz < system.CpuCoreBaseMHz * Heat.SaturatedCoreBelowBaseFraction)
        {
            findings.Add(new Finding(Severity.Warning, Heat.LevelOf(Severity.Warning),
                $"Busiest CPU core runs {coreMHz:0} MHz while {system.CpuBusiestCoreBusyPercent:0}% busy, below its {system.CpuCoreBaseMHz:0} MHz base clock",
                "Compare clock, temperature, and power readings during the slowdown; this observation does not identify the limiting factor."));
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
            var finding = new Finding(severity, Heat.LevelOf(severity),
                fatal
                    ? $"{hardware.Fatal} uncorrected hardware error(s) logged by WHEA in the last {hardware.WindowDays} days"
                    : $"{hardware.Events.Count} corrected hardware error(s) logged by WHEA in the last {hardware.WindowDays} days{(recent.Length > 0 ? $", {recent.Length} in the last 24 h" : "")}",
                $"Latest: {latest.Describe()}. Check the event details and recurrence; corrected and uncorrected errors do not identify a cause on their own.")
            { History = recent.Length == 0 };
            findings.Add(finding);
            if (recent.Any(error => error.Kind == HardwareErrorKind.Fatal || error.Uncorrected))
                urgentEvents.Add(finding);
        }

        if (input.SystemEvents is { Available: true } systemEvents)
        {
            var firstEventFinding = findings.Count;
            AddSystemEventFindings(findings, systemEvents, DateTime.Now);
            if (systemEvents.Between(DateTime.Now.AddMinutes(-2), DateTime.Now)
                .Any(item => item.Responsiveness && item.Weight >= SystemEventWeight.Significant && item.Area != SystemEventArea.Hardware))
                urgentEvents.AddRange(findings.Skip(firstEventFinding).Where(finding => !finding.History));
        }

        if (system is { BoardMotherboardTemperatureAvailable: true })
        {
            Add(findings, Heat.MotherboardTemperature, system.BoardMotherboardTemperatureCelsius,
                $"Motherboard sensor at {system.BoardMotherboardTemperatureCelsius:0} C",
                "Check the sensor's identity and compare readings during the slowdown; motherboard sensor locations vary.");
        }

        if (system is { WakeLatencyAvailable: true })
        {
            Add(findings, Heat.Wake, system.WakeLatencyMs, $"The diagnostic timer woke {system.WakeLatencyMs:0.0} ms late", "Compare CPU-ready waits and driver interrupts at the same time. This measures the diagnostic timer thread, not the target app.");
        }

        if (!waitIncludesTopOther && input.MachineCpuPercent >= 85 && input.TopOther is { } other && Busy(other) >= 15)
        {
            findings.Add(new Finding(Severity.Warning, Heat.Load.Level(input.MachineCpuPercent), $"CPU {input.MachineCpuPercent:0}% busy, {other.Name} is {Busy(other):0}% busy",
                $"Check CPU activity for {other.Name} during the slowdown; high usage alone does not establish a cause." +
                (machineWait is { } busyWait ? $" System CPU-ready wait p99 estimate: {busyWait.P99Ms:0.0} ms." : "")));
        }

        if (hasLatency && input.Target?.LatencyMs is { } latency)
        {
            var firstLatencyFinding = findings.Count;
            Add(findings, Heat.Latency, latency, $"{latency:0} ms reported latency ({input.Target.LatencySource}){Compared(input.LatencyBaselineMs)}",
                "Compare this source-specific estimate during the slowdown. It is not a measured input-to-display delay." +
                Baseline(input.LatencyBaselineMs, "source-specific latency estimates"), baseline: input.LatencyBaselineMs);
            responseSymptoms.AddRange(findings.Skip(firstLatencyFinding));
        }

        if (system is { PeerLossAvailable: true })
        {
            Add(findings, Heat.Loss, system.PeerLossPercent, $"{system.PeerLossPercent:0.0}% TCP retransmission ratio to {system.NetworkFlowPeer}", "Check Wi-Fi or cabling, or the remote server. Share of TCP data sent again on the foreground app's connection.");
        }

        if (system is { PeerJitterAvailable: true })
        {
            Add(findings, Heat.Jitter, system.PeerJitterMs, $"Network timing variation {system.PeerJitterMs:0} ms to {system.NetworkFlowPeer}", "Compare the connection during the slowdown. TCP: Windows RTT variation estimator; UDP: receive-burst spacing.");
        }

        findings.Sort((left, right) => right.Level.CompareTo(left.Level));
        var worst = responseSymptoms.Concat(waitSymptoms).Concat(urgentEvents)
            .Where(finding => finding.Severity >= Severity.Notice && !finding.History)
            .MaxBy(finding => finding.Level);
        if (worst is null)
        {
            var hasResponseEvidence = frames is not null || hasLatency || hasUiResponse || row is { Hung: true };
            if (!hasResponseEvidence && input.Target is null && machineWait is not null)
            {
                var headline = $"System CPU-ready wait p99 estimate: {machineWait.P99Ms:0.0} ms";
                const string detail = "This covers CPU scheduling only. Pick an app to check its Present intervals and UI response.";
                return new Verdict(Severity.Notice, Heat.LevelOf(Severity.Notice), headline, detail, findings);
            }

            if (!hasResponseEvidence)
            {
                var headline = $"{name}: response data unavailable";
                var detail = "No continuous Present data or completed UI response check yet; system readings alone cannot establish it was responsive." +
                    (row?.CpuWaitP99Ms is >= 0 and var quietWait && double.IsFinite(quietWait) ? $" Its CPU-ready wait p99 estimate: {quietWait:0.0} ms." : "") +
                    (machineWait is { } systemWait ? $" System CPU-ready wait p99 estimate: {systemWait.P99Ms:0.0} ms." : "");
                findings.Add(new Finding(Severity.Notice, Heat.LevelOf(Severity.Notice), headline, detail));
                return new Verdict(Severity.Notice, Heat.LevelOf(Severity.Notice), headline, detail, findings);
            }

            var frameDetail = frames is not null ? $" at {frames.Fps:0} Presents/s, 1% low {frames.OnePercentLowFps:0}" : "";
            var good = findings.FirstOrDefault(finding => !finding.History && finding.Severity < Severity.Notice);
            var goodDetail = frames is null
                ? "No continuous Present data; rendering stalls can't be assessed." + (good is null ? "" : $" {good.Title}.")
                : good?.Title ?? "No response measurements qualified under the current criteria; unmeasured causes remain possible.";
            if (findings.Any(finding => finding.Severity >= Severity.Notice))
                goodDetail += " Background observations are listed in Details; they do not establish a slowdown.";
            return new Verdict(Severity.Good, 0, $"{name}: no qualifying response finding in available measurements{frameDetail}", goodDetail, findings);
        }

        return Synthesize(findings, responseSymptoms, waitSymptoms, urgentEvents, worst);
    }

    /// <summary>
    /// One moment, one verdict: what the user feels leads; the strongest condition present at the same moment is attached to it.
    /// CPU-wait symptoms include context to investigate without asserting a cause.
    /// </summary>
    private static Verdict Synthesize(List<Finding> findings, List<Finding> responseSymptoms, List<Finding> waitSymptoms,
        List<Finding> urgentEvents, Finding worst)
    {
        var symptom = responseSymptoms.Concat(waitSymptoms).Where(finding => finding.Severity >= Severity.Notice).MaxBy(finding => finding.Level);
        if (symptom is null || urgentEvents.Contains(worst) && worst.Level > symptom.Level)
        {
            return new Verdict(worst.Severity, worst.Level, worst.Title, worst.Detail, findings);
        }

        var detail = symptom.Detail;
        if (responseSymptoms.Contains(symptom) && findings
                .Where(finding => finding.Severity >= Severity.Notice && !finding.History && !responseSymptoms.Contains(finding))
                .MaxBy(finding => finding.Level) is { } condition)
        {
            detail += $" Also observed: {condition.Title}. This does not establish a cause.";
        }

        return new Verdict(symptom.Severity, symptom.Level, symptom.Title, detail, findings);
    }

    /// <summary>
    /// Suggests context to investigate for ready-thread waits; concurrent activity does not establish a cause.
    /// </summary>
    // Contention compares scheduler time on both sides; utility moves with boost.
    private static double Busy(ProcessRow row) => row.BusyCpuPercent ?? row.CpuPercent;

    internal static (string Action, bool HasTopOtherContext) CpuWaitCause(VerdictInput input, double? coreInterrupt)
    {
        if (coreInterrupt is { } core && Heat.SeverityOf(Heat.DpcCorePercent.Level(core)) >= Severity.Notice &&
            input.Drivers.Where(driver => double.IsFinite(driver.CorePercent) && driver.CorePercent >= 0)
                .MaxBy(driver => driver.CorePercent) is { } driver)
        {
            return ($"Check Interrupts: the busiest CPU spent {core:0}% in DPC/ISR. {driver.FileName} had the highest recent total across CPUs; its contribution to that CPU is unknown, and the activity may not overlap the delayed wait.", false);
        }

        if (input.MachineCpuPercent >= 85 && input.TopOther is { } other && Busy(other) >= 15)
        {
            return ($"Check {other.Name} in CPU details: the system is {input.MachineCpuPercent:0}% busy and that process is {Busy(other):0}% busy. Current usage may not coincide with the delayed wait and does not establish cause.", true);
        }

        if (input.MachineCpuPercent >= 85)
        {
            return ($"Check CPU details: the system is {input.MachineCpuPercent:0}% busy. Compare process activity during the wait.", false);
        }

        if (input.System is { CpuPerformanceLimitAvailable: true, CpuPerformanceLimitPercent: < 100 } limited)
        {
            return ($"Check CPU details: Windows reports a {limited.CpuPerformanceLimitPercent:0}% performance limit. Its relationship to this wait is not established.", false);
        }

        return ("Check the CPU page for activity during the wait. The cause cannot be established from average CPU usage alone.", false);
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
            var latest = recent.OrderByDescending(item => item.Weight).ThenByDescending(item => item.Time).First();
            findings.Add(new Finding(Severity.Warning, Heat.LevelOf(Severity.Warning),
                $"Windows recently logged: {latest.Title}" + (recent.Length > 1 ? $" (+{recent.Length - 1} more)" : ""),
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

    private static void Add(List<Finding> findings, HeatScale scale, double value, string title, string detail,
        Severity minimumSeverity = Severity.Notice, double? baseline = null)
    {
        if (!double.IsFinite(value)) return;
        var level = scale.Level(value);
        var severity = Heat.SeverityOf(level);
        if (severity >= minimumSeverity && !(severity < Severity.Problem &&
            baseline is >= 0 and var normal && double.IsFinite(normal) && value <= normal))
        {
            findings.Add(new Finding(severity, level, title, detail));
        }
    }

    private static string Baseline(double? value, string description) =>
        value is >= 0 and var baseline && double.IsFinite(baseline)
            ? $" Typical: {baseline:0.00} ms (median of per-second {description} in the preceding 60 s, excluding the latest 5 s)."
            : " A 60-second baseline is not available.";

    private static string Compared(double? value) =>
        value is >= 0 and var baseline && double.IsFinite(baseline) ? $" (usual {baseline:0.00} ms)" : "";
}
