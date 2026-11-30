namespace ResponsivenessManager.Core.Startup;

public sealed record StartupComparisonWindow(double StartSeconds, double EndSeconds);
public sealed record StartupEntryComparison(
    string Id, string Name, StartupProcessCosts Previous, StartupProcessCosts Current,
    double? PreviousLaunchFromLogonSeconds, double? CurrentLaunchFromLogonSeconds,
    bool ConfigurationMatches, string Observation);
public sealed record StartupCaptureComparison(
    string PreviousId, StartupComparisonWindow PreviousWindow, StartupComparisonWindow CurrentWindow,
    StartupEntryComparison[] Entries);

public static class StartupCaptureComparer
{
    public static StartupCaptureComparison? Compare(StartupCaptureResult current,
        IEnumerable<StartupCaptureResult> history, double maximumSeconds = 120)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumSeconds, StartupCaptureAnalyzer.ActivityBucketSeconds);
        if (!double.IsFinite(maximumSeconds)) throw new ArgumentOutOfRangeException(nameof(maximumSeconds));
        var kind = current.Boot?.BootKind ?? current.BootKind;
        if (kind is "Unknown" or "Resume" || current.UserSid is null ||
            Window(current, maximumSeconds) is not { } currentWindow)
            return null;
        var previous = history.Where(candidate => candidate.Id != current.Id && candidate.StartedUtc < current.StartedUtc &&
                (candidate.Boot?.BootKind ?? candidate.BootKind) == kind && candidate.UserSid == current.UserSid &&
                Window(candidate, maximumSeconds) is not null)
            .OrderByDescending(candidate => candidate.StartedUtc).FirstOrDefault();
        if (previous is null) return null;
        var previousWindow = Window(previous, maximumSeconds)!;
        var seconds = Math.Min(currentWindow.EndSeconds - currentWindow.StartSeconds,
            previousWindow.EndSeconds - previousWindow.StartSeconds);
        currentWindow = currentWindow with { EndSeconds = currentWindow.StartSeconds + seconds };
        previousWindow = previousWindow with { EndSeconds = previousWindow.StartSeconds + seconds };
        var oldEntries = previous.Inventory.DistinctBy(entry => entry.Id).ToDictionary(entry => entry.Id);
        var newEntries = current.Inventory.DistinctBy(entry => entry.Id).ToDictionary(entry => entry.Id);
        var oldProcesses = previous.Processes.Where(process => process.StartupEntryId is not null)
            .GroupBy(process => process.StartupEntryId!).ToDictionary(group => group.Key, group => group.ToArray());
        var newProcesses = current.Processes.Where(process => process.StartupEntryId is not null)
            .GroupBy(process => process.StartupEntryId!).ToDictionary(group => group.Key, group => group.ToArray());
        var entries = oldProcesses.Keys.Union(newProcesses.Keys, StringComparer.Ordinal).Select(id =>
        {
            oldEntries.TryGetValue(id, out var oldEntry);
            newEntries.TryGetValue(id, out var newEntry);
            var oldGroup = oldProcesses.GetValueOrDefault(id) ?? [];
            var newGroup = newProcesses.GetValueOrDefault(id) ?? [];
            var same = oldEntry is not null && newEntry is not null && oldEntry.Command == newEntry.Command &&
                oldEntry.Enabled == newEntry.Enabled && oldEntry.Trigger == newEntry.Trigger &&
                oldEntry.UserSid == newEntry.UserSid && oldEntry.SessionId == newEntry.SessionId;
            var before = Costs(previous, oldGroup, previousWindow);
            var after = Costs(current, newGroup, currentWindow);
            if (previous.CpuMethod != current.CpuMethod)
            {
                before = before with { CpuMilliseconds = null };
                after = after with { CpuMilliseconds = null };
            }
            return new StartupEntryComparison(id, newEntry?.Name ?? oldEntry?.Name ?? id, before, after,
                Launch(oldGroup, previous.LogonOffsetSeconds!.Value), Launch(newGroup, current.LogonOffsetSeconds!.Value),
                same, !same ? "Configuration differs / deltas withheld" :
                    oldGroup.Length == 0 ? "Not observed in previous capture" :
                    newGroup.Length == 0 ? "Not observed in selected capture" : "Candidate attribution / observed costs");
        }).OrderByDescending(row => row.Current.CpuMilliseconds)
            .ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        return new(previous.Id, previousWindow, currentWindow, entries);
    }

    private static double? Launch(StartupProcessObservation[] processes, double logon) =>
        processes.Where(process => !process.PresentAtTraceStart).Select(process => (double?)(process.LaunchSeconds - logon)).Min();

    private static StartupComparisonWindow? Window(StartupCaptureResult capture, double maximumSeconds)
    {
        if (capture.AnalysisVersion < 8 || capture.LogonOffsetSeconds is not { } logon || capture.DurationSeconds is not { } duration ||
            !double.IsFinite(logon) || !double.IsFinite(duration) || logon < 0 || logon >= duration)
            return null;
        var bucket = StartupCaptureAnalyzer.ActivityBucketSeconds;
        var start = logon;
        var seconds = Math.Floor(Math.Min(duration - start, maximumSeconds) / bucket) * bucket;
        return seconds >= bucket ? new(start, start + seconds) : null;
    }

    private static StartupProcessCosts Costs(StartupCaptureResult capture, StartupProcessObservation[] processes,
        StartupComparisonWindow window)
    {
        var active = processes.Where(process => process.LaunchSeconds < window.EndSeconds &&
            (process.ExitSeconds is null || process.ExitSeconds > window.StartSeconds)).ToArray();
        if (active.Length == 0 || capture.EventsLost > 0 || active.Any(process => process.LogonActivity is null))
            return new(null, null, null);
        var activity = active.SelectMany(process => process.LogonActivity!)
            .Where(item => item.OffsetSeconds >= window.StartSeconds - 0.000001 &&
                item.OffsetSeconds <= window.EndSeconds - StartupCaptureAnalyzer.ActivityBucketSeconds + 0.000001).ToArray();
        return new(
            active.All(process => process.CpuMilliseconds is not null) && activity.All(item => item.CpuMilliseconds is not null)
                ? activity.Sum(item => item.CpuMilliseconds!.Value) : null,
            active.All(process => process.ReadBytes is not null) && activity.All(item => item.ReadBytes is not null)
                ? SumBytes(activity.Select(item => item.ReadBytes!.Value)) : null,
            active.All(process => process.WriteBytes is not null) && activity.All(item => item.WriteBytes is not null)
                ? SumBytes(activity.Select(item => item.WriteBytes!.Value)) : null);
    }

    private static long SumBytes(IEnumerable<long> values)
    {
        var total = 0L;
        foreach (var value in values)
            total = value > long.MaxValue - total ? long.MaxValue : total + value;
        return total;
    }
}
