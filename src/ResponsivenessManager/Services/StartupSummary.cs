using ResponsivenessManager.Core.Startup;

namespace ResponsivenessManager.Services;

internal enum StartupAppScope { Observed, AllProcesses, WindowsFlagged, Unmatched, Current }

internal enum StartupActivityMetric { Cpu, Read, Write, Launch, PrivateMemory }

internal sealed record StartupGroupedApp(
    StartupActivityGroup Group, double? FirstLaunch, double? CpuMilliseconds,
    long? ReadBytes, long? WriteBytes, long? LargestSampledPrivateBytes);

internal static class StartupAppGrouping
{
    public static StartupGroupedApp[] Build(StartupCaptureResult capture,
        IEnumerable<StartupProcessObservation> processes, StartupTimeRange? range)
    {
        var groups = StartupActivityOverview.Build(capture with { Processes = processes.ToArray() }, matchedOnly: true);
        return groups.Select(group =>
        {
            var costs = group.Processes.Select(process => range is null
                ? (process.CpuMilliseconds, process.ReadBytes, process.WriteBytes,
                    process.Memory.Select(sample => sample.PrivateWorkingSetBytes).Where(value => value is >= 0).Max())
                : IntervalCosts(capture, process, range)).ToArray();
            return new StartupGroupedApp(group,
                group.Processes.Where(process => !process.PresentAtTraceStart &&
                    double.IsFinite(process.LaunchSeconds) && process.LaunchSeconds >= 0)
                    .Select(process => (double?)process.LaunchSeconds).Min(),
                costs.All(cost => cost.Item1 is not null) ? costs.Sum(cost => cost.Item1!.Value) : null,
                SumKnownBytes(costs.Select(cost => cost.Item2)),
                SumKnownBytes(costs.Select(cost => cost.Item3)),
                costs.Select(cost => cost.Item4).Max());
        }).ToArray();
    }

    private static (double?, long?, long?, long?) IntervalCosts(
        StartupCaptureResult capture, StartupProcessObservation process, StartupTimeRange range)
    {
        var cost = StartupTimeline.Costs(capture, process, range);
        return (cost.CpuMilliseconds, cost.ReadBytes, cost.WriteBytes,
            cost.PeakPrivateWorkingSetBytes is >= 0 ? cost.PeakPrivateWorkingSetBytes : null);
    }

    private static long? SumKnownBytes(IEnumerable<long?> values)
    {
        var total = 0L;
        foreach (var value in values)
        {
            if (value is not >= 0) return null;
            total = value.Value > long.MaxValue - total ? long.MaxValue : total + value.Value;
        }
        return total;
    }
}

internal sealed record StartupOverviewProcess(StartupProcessObservation Process, long SampledPrivateBytes);

internal sealed record StartupOverviewRecording(
    int ProcessCount, int ObservedLaunches, int MatchedProcesses, int MatchedEntries,
    StartupOverviewProcess[] LargestMemorySamples)
{
    public static StartupOverviewRecording? Create(StartupCaptureResult? capture)
    {
        if (capture is null) return null;
        var services = capture.Inventory.Where(entry => entry.IsService).Select(entry => entry.Id)
            .ToHashSet(StringComparer.Ordinal);
        var processes = capture.Processes;
        var matches = processes.Where(process => process.StartupEntryId is { } id && !services.Contains(id)).ToArray();
        var largest = processes.Select(process => new StartupOverviewProcess(process,
                process.Memory.Select(sample => sample.PrivateWorkingSetBytes)
                    .Where(bytes => bytes is >= 0).Max() ?? -1))
            .Where(item => item.SampledPrivateBytes >= 0)
            .OrderByDescending(item => item.SampledPrivateBytes)
            .ThenBy(item => item.Process.Image, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Process.ProcessId)
            .Take(5).ToArray();
        return new(processes.Length,
            processes.Count(process => !process.PresentAtTraceStart &&
                double.IsFinite(process.LaunchSeconds) && process.LaunchSeconds >= 0),
            matches.Length,
            matches.Select(process => process.StartupEntryId).Distinct(StringComparer.Ordinal).Count(),
            largest);
    }
}

internal static class StartupActivityChart
{
    public static (double Offset, double? Value)[] Points(StartupActivityGroup group, StartupActivityMetric metric)
    {
        static bool Valid(double offset) => double.IsFinite(offset) && offset >= 0;
        if (metric == StartupActivityMetric.Launch)
            return group.Processes.Where(process => !process.PresentAtTraceStart && Valid(process.LaunchSeconds))
                .GroupBy(process => Math.Floor(process.LaunchSeconds / 5) * 5)
                .Select(bucket => (bucket.Key, (double?)bucket.Count())).OrderBy(point => point.Key).ToArray();
        if (metric == StartupActivityMetric.PrivateMemory)
            return group.Processes.SelectMany(process => process.Memory)
                .Where(sample => sample.PrivateWorkingSetBytes is >= 0 && Valid(sample.OffsetSeconds))
                .GroupBy(sample => Math.Floor(sample.OffsetSeconds / 5) * 5)
                .Select(bucket => (bucket.Key, (double?)bucket.Max(sample => sample.PrivateWorkingSetBytes!.Value)))
                .OrderBy(point => point.Key).ToArray();
        return group.Activity.Where(item => Valid(item.OffsetSeconds)).Select(item => (item.OffsetSeconds, metric switch
        {
            StartupActivityMetric.Read => (double?)item.ReadBytes,
            StartupActivityMetric.Write => item.WriteBytes,
            _ => item.CpuMilliseconds
        })).ToArray();
    }
}

internal sealed record StartupSummary(string Time, string TimeExplanation, string Findings, string Observed, string Coverage)
{
    public static StartupAppScope InitialAppScope(StartupBootRecord? boot, StartupCaptureResult? capture) =>
        capture is not null ? StartupAppScope.Observed :
        boot?.Diagnostics.Any(item => item.Category != "Service") == true ? StartupAppScope.WindowsFlagged : StartupAppScope.Current;

    public static string CoverageLabel(StartupCaptureResult? capture) =>
        capture is null ? "Windows history only" : capture.Partial || capture.EventsLost > 0 || capture.EvidenceTruncated
            ? "Incomplete recording" : "Recorded";

    public static StartupSummary Create(StartupBootRecord? boot, StartupCaptureResult? capture, bool bootSourceIncomplete)
    {
        var time = boot?.BootMilliseconds is { } milliseconds && double.IsFinite(milliseconds) && milliseconds >= 0
            ? $"{milliseconds / 1000:0.0} seconds" : "Unavailable";
        var timeExplanation = time == "Unavailable"
            ? "Windows did not report a startup time for this selection."
            : "Reported by Windows; not the time from pressing the power button until every app is ready.";
        var findings = boot is null
            ? "Windows did not provide a startup report for this selection."
            : boot.Diagnostics.Length == 0
                ? "Windows did not flag any items in the available report. This does not rule out other delays."
                : $"Windows flagged {boot.Diagnostics.Length:N0} item{(boot.Diagnostics.Length == 1 ? "" : "s")} for extra startup time, including {boot.Diagnostics[0].FriendlyName}. These reports do not prove the cause of a slowdown.";
        var coverage = capture is null
            ? boot is null
                ? "No startup information is available. Record the next startup to see observed app activity."
                : "Windows history only. Record the next startup to see observed app activity."
            : capture.Partial || capture.EventsLost > 0 || capture.EvidenceTruncated
                ? "This recording is incomplete. Some app activity may be missing."
                : "This recording includes observed app activity; it does not show when every app was ready.";
        if (bootSourceIncomplete || boot?.Warnings.Length > 0)
            coverage += " Some Windows startup information is unavailable.";
        if (capture?.Warnings.Length > 0)
            coverage += " The recording has additional limitations; see Measurement details.";
        var services = capture?.Inventory.Where(entry => entry.IsService).Select(entry => entry.Id)
            .ToHashSet(StringComparer.Ordinal) ?? [];
        var observedCount = capture?.Processes.Count(process => process.StartupEntryId is { } id && !services.Contains(id)) ?? 0;
        var observed = capture is null ? "" : observedCount == 0
            ? "No startup-entry matches were observed. Apps may still have run."
            : $"The recording matched {observedCount:N0} process{(observedCount == 1 ? "" : "es")} to startup entries. " +
              "A match does not prove a delay.";
        return new(time, timeExplanation, findings, observed, coverage);
    }
}

internal static class StartupHistoryPresentation
{
    public static double?[] BarFractions(params double?[] values)
    {
        var maximum = values.Where(value => value is >= 0 && double.IsFinite(value.Value))
            .Select(value => value!.Value).DefaultIfEmpty(0).Max();
        return values.Select(value => value is >= 0 && double.IsFinite(value.Value)
            ? (double?)(maximum > 0 ? value.Value / maximum : 0) : null).ToArray();
    }

    public static StartupBootRecord[] EarlierComparable(StartupBootRecord? selected, IEnumerable<StartupBootRecord> history)
    {
        if (selected is null || selected.BootKind is "Unknown" or "Resume") return [];
        return history.Where(boot => boot.Id != selected.Id && boot.BootKind == selected.BootKind &&
                (boot.BootStartUtc ?? boot.ReportedUtc) < (selected.BootStartUtc ?? selected.ReportedUtc))
            .OrderByDescending(boot => boot.BootStartUtc ?? boot.ReportedUtc).ToArray();
    }

    public static string OverviewComparison(StartupBootRecord? selected, IEnumerable<StartupBootRecord> history)
    {
        if (selected is null || ValidTime(selected.BootMilliseconds) is not { } current)
            return "Not enough Windows timing data to compare this startup.";
        if (selected.BootKind is "Unknown" or "Resume")
            return "This startup type cannot be compared with earlier Windows startup reports.";
        var values = EarlierComparable(selected, history).Take(5).Select(boot => ValidTime(boot.BootMilliseconds))
            .OfType<double>().Order().ToArray();
        if (values.Length == 0) return "No earlier startup of the same type has a Windows time to compare.";
        var middle = values.Length / 2;
        var median = values.Length % 2 == 0 ? (values[middle - 1] + values[middle]) / 2 : values[middle];
        var difference = (current - median) / 1000;
        var comparison = Math.Abs(difference) < 0.05 ? "About the same" :
            $"{Math.Abs(difference):0.0} seconds {(difference > 0 ? "longer" : "shorter")}";
        return $"{comparison} than the median of {values.Length} earlier {selected.BootKind} " +
            $"startup{(values.Length == 1 ? "" : "s")} ({median / 1000:0.0} seconds).";
    }

    public static string Difference(StartupBootRecord? selected, StartupBootRecord? earlier)
    {
        if (ValidTime(selected?.BootMilliseconds) is not { } current ||
            ValidTime(earlier?.BootMilliseconds) is not { } previous)
            return "Windows startup time is unavailable for one or both startups.";
        var difference = (current - previous) / 1000;
        return Math.Abs(difference) < 0.05 ? "Windows reported about the same startup time." :
            $"Windows reported {Math.Abs(difference):0.0} seconds {(difference > 0 ? "longer" : "shorter")} for the selected startup.";
    }

    private static double? ValidTime(double? value) =>
        value is { } time && double.IsFinite(time) && time >= 0 ? time : null;
}

internal sealed record StartupOverviewStage(string Key, string Name, double Seconds, string Duration, string Note);
internal sealed record StartupOverviewTimeline(string Description, StartupOverviewStage[] Stages)
{
        public static StartupOverviewTimeline Create(StartupBootRecord? boot, StartupCaptureResult? capture)
        {
            var phases = capture?.BootPhases ?? [];
            if (phases.Length > 0)
            {
                var stages = new List<StartupOverviewStage>();
                var previousEnd = 0d;
                for (var index = 0; index < phases.Length; index++)
                {
                    var phase = phases[index];
                    if (!double.IsFinite(phase.StartSeconds) || !double.IsFinite(phase.EndSeconds) ||
                        Math.Abs(phase.StartSeconds - previousEnd) > 0.001 || phase.EndSeconds <= phase.StartSeconds ||
                        (phase.OpenEnded && index != phases.Length - 1))
                        return new("The recorded stages cannot be shown as a timeline. See detailed analysis.", []);
                    var seconds = phase.EndSeconds - phase.StartSeconds;
                    var note = phase.UserWait ? "Waiting for you, not a Windows delay." :
                        phase.WaitMerged ? "Includes time waiting at the sign-in screen." : "";
                    if (phase.OpenEnded) note += (note.Length > 0 ? " " : "") + "Recording ended before this stage did.";
                    else if (phase.EndEstimated) note += (note.Length > 0 ? " " : "") + "End is estimated.";
                    stages.Add(new(phase.Key, phase.Name, seconds,
                        $"{(phase.OpenEnded ? "At least " : phase.EndEstimated ? "About " : "")}{seconds:0.0} seconds", note));
                    previousEnd = phase.EndSeconds;
                }
                return new("Recorded from trace start. Stage widths show elapsed time, including sign-in wait. Windows startup time uses different boundaries.", stages.ToArray());
            }

            if (boot?.MainPathMilliseconds is { } main && boot.PostBootMilliseconds is { } post &&
                boot.BootMilliseconds is { } total && double.IsFinite(main) && double.IsFinite(post) && double.IsFinite(total) &&
                main > 0 && post > 0 && Math.Abs(main + post - total) <= 1)
                return new("Windows-reported startup work. Sign-in wait is not included; this is not power-button-to-ready time.",
                [
                    new("kernel", "Starting Windows", main / 1000, $"{main / 1000:0.0} seconds", ""),
                    new("post", "Background startup work", post / 1000, $"{post / 1000:0.0} seconds", "")
                ]);

            return new("A stage-by-stage timeline is unavailable for this startup.", []);
    }
}
