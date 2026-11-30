namespace ResponsivenessManager.Core.Startup;

public sealed record StartupCompletionEvidence(
    double? LastMatchedLaunchSeconds,
    double? LastMatchedActivityBucketEndSeconds,
    int MatchedEntries,
    int ProcessesWithoutObservedExit);

public static class StartupCompletionAnalyzer
{
    public static StartupCompletionEvidence Build(StartupCaptureResult capture)
    {
        ArgumentNullException.ThrowIfNull(capture);
        if (capture.SessionId is null || capture.LogonOffsetSeconds is null)
            return new(null, null, 0, 0);
        var cohort = capture.Processes.Where(process =>
            process.StartupEntryId is not null && !process.PresentAtTraceStart &&
            process.SessionId == capture.SessionId &&
            process.LaunchSeconds >= capture.LogonOffsetSeconds).ToArray();
        var lastLaunch = cohort.Select(process => (double?)process.LaunchSeconds).Max();
        var lastActivity = cohort.SelectMany(process => process.Activity)
            .Where(item => item.CpuMilliseconds is > 0 || item.ReadBytes is > 0 || item.WriteBytes is > 0)
            .Select(item => (double?)Math.Min(capture.DurationSeconds ?? item.OffsetSeconds + StartupCaptureAnalyzer.ActivityBucketSeconds,
                item.OffsetSeconds + StartupCaptureAnalyzer.ActivityBucketSeconds))
            .Max();
        return new StartupCompletionEvidence(
            lastLaunch, lastActivity,
            cohort.Select(process => process.StartupEntryId).Distinct(StringComparer.Ordinal).Count(),
            cohort.Count(process => process.ExitSeconds is null));
    }
}
