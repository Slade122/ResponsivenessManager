namespace ResponsivenessManager.Core.Startup;

public sealed record StartupTimeRange(double StartSeconds, double EndSeconds)
{
    public double DurationSeconds => Math.Max(0, EndSeconds - StartSeconds);
    public bool Overlaps(double start, double end) => start < EndSeconds && end > StartSeconds;
}

public sealed record StartupThreadInterval(string ProcessId, int ThreadId, double StartSeconds, double EndSeconds,
    string Kind, string WaitReason, int? ReadyingProcessId, int? ReadyingThreadId, bool Incomplete = false);
public sealed record StartupHardFault(string? ProcessId, int ThreadId, double StartSeconds, double EndSeconds,
    long Bytes, string File);
public readonly record struct StartupHardFaultCost(string? ProcessId, double EndSeconds, long Bytes);
public readonly record struct StartupHardFaultBucket(string? ProcessId, double OffsetSeconds, long Bytes);
public sealed record StartupServiceTransition(string Service, int ProcessId, double OffsetSeconds, int State);
public sealed record StartupProcessMemorySample(double OffsetSeconds, long? PrivateCommitBytes,
    long? WorkingSetBytes, long? PrivateWorkingSetBytes);
public sealed record StartupSystemMemorySample(double OffsetSeconds, long? AvailableBytes, long? PhysicalTotalBytes,
    long? CommitBytes, long? CommitLimitBytes, double? CpuPercent, double CollectionMilliseconds)
{
    public double? DiskActivePercent { get; init; }
}
public sealed record StartupMilestone(string Name, double OffsetSeconds, string Source, string Detail);
public sealed record StartupShellResponse(double OffsetSeconds, double? Milliseconds, string Detail);
public sealed record StartupSchedulerActivity(double OffsetSeconds, double ReadyMilliseconds, double BlockedMilliseconds,
    double UnknownMilliseconds);
public sealed record StartupIntervalCosts(double? CpuMilliseconds, long? ReadBytes, long? WriteBytes,
    long? PeakPrivateCommitBytes, long? PeakWorkingSetBytes, long? PeakPrivateWorkingSetBytes, int MemorySamples,
    double? ReadyMilliseconds, double? BlockedMilliseconds, long? HardFaultBytes);

public static class StartupTimeline
{
    public static IEnumerable<StartupPhaseStep> LongestPhaseSteps(IEnumerable<StartupPhaseStep> steps, int limit) =>
        steps.Where(step => step.EndSeconds > step.StartSeconds)
            .OrderByDescending(step => step.EndSeconds - step.StartSeconds)
            .ThenBy(step => step.StartSeconds).Take(limit);

    public static StartupTimeRange Range(StartupCaptureResult capture, double start, double end)
    {
        var duration = Math.Max(0, capture.DurationSeconds ?? 0);
        if (!double.IsFinite(start) || !double.IsFinite(end) || end < start)
            throw new ArgumentOutOfRangeException(nameof(start));
        return new(Math.Clamp(start, 0, duration), Math.Clamp(end, 0, duration));
    }

    public static StartupIntervalCosts Costs(StartupCaptureResult capture, StartupProcessObservation process, StartupTimeRange range)
    {
        // Event-derived activity has five-second precision; edge buckets are excluded rather than prorated.
        var activity = process.Activity.Where(item => item.OffsetSeconds >= range.StartSeconds - 0.000001 &&
            item.OffsetSeconds + StartupCaptureAnalyzer.ActivityBucketSeconds <= range.EndSeconds + 0.000001).ToArray();
        var memory = process.Memory.Where(item => item.OffsetSeconds >= range.StartSeconds && item.OffsetSeconds < range.EndSeconds).ToArray();
        var scheduler = process.SchedulerActivity.Where(item => item.OffsetSeconds >= range.StartSeconds - 0.000001 &&
            item.OffsetSeconds + 5 <= range.EndSeconds + 0.000001).ToArray();
        var hasFullBucket = Math.Ceiling(range.StartSeconds / 5) * 5 + 5 <= range.EndSeconds + 0.000001;
        var complete = capture.EventsLost == 0 && !capture.EvidenceTruncated;
        var knownWaits = hasFullBucket && process.SchedulerActivity.Length > 0 && scheduler.All(item => item.UnknownMilliseconds < 0.000001);
        return new(
            hasFullBucket && process.CpuMilliseconds is not null && activity.All(item => item.CpuMilliseconds is not null)
                ? activity.Sum(item => item.CpuMilliseconds!.Value) : null,
            hasFullBucket && process.ReadBytes is not null && activity.All(item => item.ReadBytes is not null)
                ? Sum(activity.Select(item => item.ReadBytes!.Value)) : null,
            hasFullBucket && process.WriteBytes is not null && activity.All(item => item.WriteBytes is not null)
                ? Sum(activity.Select(item => item.WriteBytes!.Value)) : null,
            Peak(memory.Select(item => item.PrivateCommitBytes)), Peak(memory.Select(item => item.WorkingSetBytes)),
            Peak(memory.Select(item => item.PrivateWorkingSetBytes)), memory.Length,
            capture.SchedulerEvidencePresent && complete && knownWaits ? scheduler.Sum(item => item.ReadyMilliseconds) : null,
            capture.SchedulerEvidencePresent && complete && knownWaits ? scheduler.Sum(item => item.BlockedMilliseconds) : null,
            capture.HardFaultEvidencePresent && complete
                ? capture.HardFaultBuckets.Length > 0
                    ? hasFullBucket
                        ? Sum(capture.HardFaultBuckets.Where(item => item.ProcessId == process.Id &&
                            item.OffsetSeconds >= range.StartSeconds - 0.000001 &&
                            item.OffsetSeconds + StartupCaptureAnalyzer.ActivityBucketSeconds <= range.EndSeconds + 0.000001)
                            .Select(item => item.Bytes))
                        : null
                    : Sum(capture.HardFaults.Where(item => item.ProcessId == process.Id &&
                        item.EndSeconds >= range.StartSeconds && item.EndSeconds < range.EndSeconds).Select(item => item.Bytes))
                : null);
    }

    public static StartupMilestone[] Milestones(StartupCaptureResult capture)
    {
        var result = new List<StartupMilestone>(capture.Milestones);
        if (capture.LogonOffsetSeconds is { } logon)
            result.Add(new("Interactive sign-in", logon, "LocalSessionManager event 21",
                "Account/session logon marker, not shell visibility or readiness."));
        var shell = capture.Processes.Where(process => !process.PresentAtTraceStart &&
                process.SessionId == capture.SessionId &&
                Path.GetFileName(process.Image).Equals("explorer.exe", StringComparison.OrdinalIgnoreCase) &&
                (capture.LogonOffsetSeconds is null || process.LaunchSeconds >= capture.LogonOffsetSeconds))
            .OrderBy(process => process.LaunchSeconds).FirstOrDefault();
        if (shell is not null)
            result.Add(new("Explorer launched", shell.LaunchSeconds, "ETW process start",
                $"PID {shell.ProcessId}. Launch is not evidence that the desktop was visible or usable."));
        return result.OrderBy(item => item.OffsetSeconds).ToArray();
    }

    private static long? Peak(IEnumerable<long?> values)
    {
        var known = values.OfType<long>().ToArray();
        return known.Length == 0 ? null : known.Max();
    }

    private static long Sum(IEnumerable<long> values)
    {
        var total = 0L;
        foreach (var value in values)
            if (value > 0) total = value > long.MaxValue - total ? long.MaxValue : total + value;
        return total;
    }
}
