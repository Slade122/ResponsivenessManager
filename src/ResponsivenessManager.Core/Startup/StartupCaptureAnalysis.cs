namespace ResponsivenessManager.Core.Startup;

public enum StartupCaptureEventKind
{
    ProcessStart,
    ProcessEnd,
    ThreadStart,
    ThreadEnd,
    ImageLoad,
    Sample,
    DiskIoStart,
    DiskIo,
    ContextSwitch,
    ReadyThread,
    HardFault,
    ServiceTransition,
    BootMarker
}

public sealed record StartupCaptureTraceEvent
{
    public StartupCaptureEventKind Kind { get; init; }
    public double OffsetSeconds { get; init; }
    public int ProcessId { get; init; }
    public int ParentProcessId { get; init; }
    public int SessionId { get; init; }
    public int ThreadId { get; init; }
    public int ProcessorNumber { get; init; }
    public string Image { get; init; } = "";
    public string ImageFileHint { get; init; } = "";
    public string CommandLine { get; init; } = "";
    public bool CommandLineTruncated { get; init; }
    public string? UserSid { get; init; }
    public bool PresentAtTraceStart { get; init; }
    public bool IsWrite { get; init; }
    public ulong RequestId { get; init; }
    public long TransferBytes { get; init; }
    public int DiskNumber { get; init; } = -1;
    public double DiskServiceTimeMilliseconds { get; init; }
    public bool ExecutingDpc { get; init; }
    public bool ExecutingIsr { get; init; }
    public int RelatedThreadId { get; init; }
    public int RelatedProcessId { get; init; }
    public int State { get; init; }
    public double DurationMilliseconds { get; init; }
    public string Name { get; init; } = "";
    public string Correlation { get; init; } = "";
}

public sealed record StartupCaptureTraceData
{
    public required StartupCaptureTraceEvent[] Events { get; init; }
    public double DurationSeconds { get; init; }
    public int ProcessorCount { get; init; }
    public long EventsLost { get; init; }
    public bool Truncated { get; init; }
    public bool SamplingSourcePresent { get; init; }
    public double? SamplingIntervalMilliseconds { get; init; }
    public double SamplingIntervalValidFromSeconds { get; init; }
    public bool DiskIoSourcePresent { get; init; }
    public bool DiskIoStartSourcePresent { get; init; }
    public int AnalysisLimitSeconds { get; init; } = 300;
    public double? LastCapturedOffsetSeconds { get; init; }
    public bool SchedulerSourcePresent { get; init; }
    public bool HardFaultSourcePresent { get; init; }
    public IReadOnlyDictionary<ulong, string?> FileNames { get; init; } = new Dictionary<ulong, string?>();
}

public static class StartupCaptureAnalyzer
{
    internal const int Version = 22;
    internal const string SettledTraceLossWarning = "Settled time unavailable: ETW events were lost. The trace cannot establish when startup became quiet.";
    private const double MaximumSystemSampleGapSeconds = 0.5;
    internal const int MaximumDurationSeconds = 1200;
    private const int MaximumProcesses = 20_000;
    private const int MaximumHardFaultBuckets = 250_000;
    public const int ActivityBucketSeconds = 5;

    public static StartupCaptureResult Analyze(
        StartupCaptureTraceData trace,
        IReadOnlyList<StartupEntry> inventory,
        string id,
        DateTime startedUtc,
        DateTime endedUtc,
        string stopReason,
        string? userSid = null,
        StartupBootRecord? boot = null) =>
        Analyze(trace, inventory, id, startedUtc, endedUtc, stopReason, userSid, boot, CancellationToken.None);

    internal static StartupCaptureResult Analyze(
        StartupCaptureTraceData trace,
        IReadOnlyList<StartupEntry> inventory,
        string id,
        DateTime startedUtc,
        DateTime endedUtc,
        string stopReason,
        string? userSid,
        StartupBootRecord? boot,
        CancellationToken cancellationToken,
        StartupLogonMarker? logon = null,
        IEnumerable<StartupCaptureTraceEvent>? sortedEvents = null,
        IReadOnlyList<StartupTaskLaunch>? taskLaunches = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(trace);
        ArgumentNullException.ThrowIfNull(trace.Events);
        ArgumentNullException.ThrowIfNull(inventory);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (trace.DurationSeconds < 0 || double.IsNaN(trace.DurationSeconds) || double.IsInfinity(trace.DurationSeconds))
            throw new InvalidDataException("Trace duration is invalid.");
        if (trace.AnalysisLimitSeconds is <= 0 or > MaximumDurationSeconds)
            throw new InvalidDataException("Trace analysis window is invalid.");

        var warnings = new List<string>();
        var duration = Math.Min(trace.DurationSeconds, trace.AnalysisLimitSeconds);
        var truncated = trace.Truncated;
        if (trace.Truncated)
            duration = Math.Min(duration, trace.LastCapturedOffsetSeconds ?? trace.Events.Select(item => item.OffsetSeconds)
                .Where(offset => double.IsFinite(offset) && offset >= 0).DefaultIfEmpty(0).Max());
        var logonOffset = logon is not null && logon.TimeUtc >= startedUtc &&
            logon.TimeUtc <= startedUtc.AddSeconds(duration)
                ? (logon.TimeUtc - startedUtc).TotalSeconds : (double?)null;
        if (trace.DurationSeconds > trace.AnalysisLimitSeconds)
            warnings.Add($"The trace exceeded its {trace.AnalysisLimitSeconds}-second analysis window; later events were not analyzed.");
        if (trace.Truncated)
            warnings.Add($"Analysis stopped at its bounded event-storage limit near +{duration:0.0} seconds; coverage around the cutoff and later events is incomplete.");
        if (trace.EventsLost > 0)
            warnings.Add($"{trace.EventsLost:N0} ETW events were lost; affected trace-based measurements are incomplete.");
        warnings.Add("WPR/ETW collection overhead contributes to the observed system load.");
        warnings.Add($"Analysis is bounded to {trace.AnalysisLimitSeconds} seconds; delayed startup tasks outside the analyzed window are not covered.");

        var ordered = (sortedEvents ?? trace.Events
            .Select((item, index) => (item, index))
            .OrderBy(item => item.item.OffsetSeconds)
            .ThenBy(item => item.index)
            .Select(item => item.item))
            .Where(item => item.OffsetSeconds >= 0 && item.OffsetSeconds <= duration);

        var processes = new List<ProcessLifetime>();
        var activeProcesses = new Dictionary<int, ProcessLifetime>();
        var activeThreads = new Dictionary<int, (int ProcessId, ProcessLifetime Lifetime)>();
        var diskRequests = new Dictionary<ulong, ProcessLifetime>();
        var sampleGaps = new double[trace.AnalysisLimitSeconds];
        double? firstSampleOffset = null;
        var lastSampleOffset = 0d;
        var activeSampleCounts = new int[trace.AnalysisLimitSeconds];
        var diskIntervals = new Dictionary<int, List<(double Start, double End)>>();
        var diskStreamObserved = false;
        var diskByteStreamObserved = false;
        var waits = new StartupWaitTracker(duration, trace.FileNames);
        var phases = new StartupBootPhaseTracker(logonOffset, logonOffset is null ? null : logon!.SessionId);

        var eventIndex = 0;
        foreach (var item in ordered)
        {
            if ((eventIndex++ & 4095) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            phases.Advance(item, item.Kind == StartupCaptureEventKind.BootMarker &&
                activeProcesses.TryGetValue(item.ProcessId, out var emitter) ? emitter.SessionId : null);
            switch (item.Kind)
            {
                case StartupCaptureEventKind.ProcessStart:
                {
                    if (item.ProcessId <= 0)
                        break;
                    if (activeProcesses.Remove(item.ProcessId, out var previous))
                    {
                        previous.ExitSeconds = item.OffsetSeconds;
                        waits.EndProcess(previous.Id, item.OffsetSeconds);
                        warnings.Add($"PID {item.ProcessId} was reused without a recorded stop event.");
                    }
                    if (processes.Count >= MaximumProcesses)
                    {
                        truncated = true;
                        continue;
                    }
                    var process = new ProcessLifetime
                    {
                        Id = $"{item.ProcessId}@{item.OffsetSeconds:R}#{processes.Count}",
                        Index = processes.Count,
                        ProcessId = item.ProcessId,
                        ParentProcessId = item.ParentProcessId,
                        SessionId = item.SessionId,
                        Image = item.Image,
                        ImageFileHint = item.ImageFileHint,
                        CommandLine = item.CommandLine,
                        CommandLineTruncated = item.CommandLineTruncated,
                        UserSid = item.UserSid,
                        LaunchSeconds = item.PresentAtTraceStart ? 0 : item.OffsetSeconds,
                        PresentAtTraceStart = item.PresentAtTraceStart
                    };
                    processes.Add(process);
                    activeProcesses[item.ProcessId] = process;
                    break;
                }
                case StartupCaptureEventKind.ProcessEnd:
                    if (activeProcesses.Remove(item.ProcessId, out var endedProcess))
                    {
                        endedProcess.ExitSeconds = Math.Max(endedProcess.LaunchSeconds, item.OffsetSeconds);
                        waits.EndProcess(endedProcess.Id, item.OffsetSeconds);
                    }
                    break;
                case StartupCaptureEventKind.ThreadStart:
                    if (item.ThreadId > 0 && activeProcesses.TryGetValue(item.ProcessId, out var threadOwner))
                    {
                        activeThreads[item.ThreadId] = (item.ProcessId, threadOwner);
                        waits.Register(item.ThreadId, threadOwner.Id, item.OffsetSeconds, item.ProcessId,
                            trace.SchedulerSourcePresent && item.PresentAtTraceStart);
                    }
                    break;
                case StartupCaptureEventKind.ThreadEnd:
                    waits.End(item.ThreadId, item.OffsetSeconds, item.ProcessId);
                    if (activeThreads.TryGetValue(item.ThreadId, out var oldThread) &&
                        (item.ProcessId <= 0 || oldThread.ProcessId == item.ProcessId))
                        activeThreads.Remove(item.ThreadId);
                    break;
                case StartupCaptureEventKind.ImageLoad:
                    if (activeProcesses.TryGetValue(item.ProcessId, out var imageOwner) &&
                        string.IsNullOrWhiteSpace(imageOwner.Image) &&
                        !string.IsNullOrWhiteSpace(item.Image) &&
                        !string.IsNullOrWhiteSpace(imageOwner.ImageFileHint) &&
                        string.Equals(
                            Path.GetFileName(item.Image),
                            Path.GetFileName(imageOwner.ImageFileHint),
                            StringComparison.OrdinalIgnoreCase))
                        imageOwner.Image = item.Image;
                    break;
                case StartupCaptureEventKind.Sample:
                {
                    if (!trace.SamplingSourcePresent || item.ProcessorNumber < 0 || item.ProcessorNumber >= 4096 ||
                        item.OffsetSeconds < trace.SamplingIntervalValidFromSeconds)
                        break;
                    if (firstSampleOffset is null) firstSampleOffset = item.OffsetSeconds;
                    else if (item.OffsetSeconds - lastSampleOffset is var gap && gap > 0)
                        for (var gapBin = Math.Max(0, (int)lastSampleOffset); gapBin <= Math.Min(sampleGaps.Length - 1, (int)item.OffsetSeconds); gapBin++)
                            sampleGaps[gapBin] = Math.Max(sampleGaps[gapBin], gap);
                    lastSampleOffset = Math.Max(lastSampleOffset, item.OffsetSeconds);
                    ProcessLifetime? sampleOwner = null;
                    if (!item.ExecutingDpc && !item.ExecutingIsr && item.ProcessId > 0)
                    {
                        if (activeThreads.TryGetValue(item.ThreadId, out var thread) &&
                            thread.ProcessId == item.ProcessId &&
                            activeProcesses.TryGetValue(item.ProcessId, out var current) &&
                            ReferenceEquals(thread.Lifetime, current))
                            sampleOwner = current;
                        else if (!activeThreads.ContainsKey(item.ThreadId))
                            activeProcesses.TryGetValue(item.ProcessId, out sampleOwner);
                        if (sampleOwner is not null)
                        {
                            sampleOwner.SampleCount++;
                            sampleOwner.GetActivity(item.OffsetSeconds).SampleCount++;
                            if (logonOffset is { } origin && item.OffsetSeconds >= origin)
                                sampleOwner.GetLogonActivity(item.OffsetSeconds - origin).SampleCount++;
                        }
                    }
                    var activeSample = item.ProcessId > 0 || item.ExecutingDpc || item.ExecutingIsr;
                    phases.Sample(item.OffsetSeconds, activeSample, sampleOwner?.Index ?? -1);

                    if (activeSample)
                    {
                        var bin = (int)Math.Floor(item.OffsetSeconds);
                        if (bin >= 0 && bin < activeSampleCounts.Length)
                            activeSampleCounts[bin]++;
                    }
                    break;
                }
                case StartupCaptureEventKind.DiskIoStart:
                    if (item.RequestId != 0 && activeProcesses.TryGetValue(item.ProcessId, out var requestOwner))
                    {
                        if (!diskRequests.TryAdd(item.RequestId, requestOwner))
                            warnings.Add("A reused disk request identifier replaced an unfinished owner mapping.");
                    }
                    break;
                case StartupCaptureEventKind.DiskIo:
                {
                    if (item.DiskNumber < 0 || item.DiskServiceTimeMilliseconds <= 0 ||
                        double.IsNaN(item.DiskServiceTimeMilliseconds) ||
                        double.IsInfinity(item.DiskServiceTimeMilliseconds))
                        break;
                    diskStreamObserved = true;
                    diskByteStreamObserved = true;
                    var end = item.OffsetSeconds;
                    var start = Math.Max(0, end - item.DiskServiceTimeMilliseconds / 1000);
                    if (end > start)
                    {
                        if (!diskIntervals.TryGetValue(item.DiskNumber, out var intervals))
                            diskIntervals[item.DiskNumber] = intervals = [];
                        intervals.Add((start, end));
                    }
                    ProcessLifetime? diskOwner = null;
                    if (item.RequestId != 0 && diskRequests.Remove(item.RequestId, out var requestLifetime))
                        diskOwner = requestLifetime;
                    else if (!trace.DiskIoStartSourcePresent)
                        activeProcesses.TryGetValue(item.ProcessId, out diskOwner);
                    if (diskOwner is not null && diskOwner.ProcessId == item.ProcessId)
                    {
                        diskOwner.DiskRequests++;
                        phases.Disk(item.OffsetSeconds, diskOwner.Index, item.IsWrite, item.TransferBytes);
                        diskOwner.LongestDiskServiceMilliseconds = Math.Max(diskOwner.LongestDiskServiceMilliseconds, item.DiskServiceTimeMilliseconds);
                        if (item.IsWrite)
                        {
                            diskOwner.WriteBytes = SaturatingAdd(diskOwner.WriteBytes, item.TransferBytes);
                            var activity = diskOwner.GetActivity(item.OffsetSeconds);
                            activity.WriteBytes = SaturatingAdd(activity.WriteBytes, item.TransferBytes);
                            if (logonOffset is { } origin && item.OffsetSeconds >= origin)
                            {
                                var logonActivity = diskOwner.GetLogonActivity(item.OffsetSeconds - origin);
                                logonActivity.WriteBytes = SaturatingAdd(logonActivity.WriteBytes, item.TransferBytes);
                            }
                        }
                        else
                        {
                            diskOwner.ReadBytes = SaturatingAdd(diskOwner.ReadBytes, item.TransferBytes);
                            var activity = diskOwner.GetActivity(item.OffsetSeconds);
                            activity.ReadBytes = SaturatingAdd(activity.ReadBytes, item.TransferBytes);
                            if (logonOffset is { } origin && item.OffsetSeconds >= origin)
                            {
                                var logonActivity = diskOwner.GetLogonActivity(item.OffsetSeconds - origin);
                                logonActivity.ReadBytes = SaturatingAdd(logonActivity.ReadBytes, item.TransferBytes);
                            }
                        }
                    }
                    break;
                }
                case StartupCaptureEventKind.ContextSwitch:
                case StartupCaptureEventKind.ReadyThread:
                case StartupCaptureEventKind.HardFault:
                case StartupCaptureEventKind.ServiceTransition:
                    waits.Observe(item);
                    break;
            }
        }
        waits.Complete(duration);
        var schedulerActivity = waits.Activity();
        if (waits.Truncated) warnings.Add("Detailed wait/fault evidence reached its storage bound; later intervals may be absent.");
        if (waits.DetailsLimited) warnings.Add("Wait details per 5 s: 50 ready, 50 blocked (>=1 ms), 10 unknown.\nSummaries retain all observed intervals, including incomplete waits.");
        if (waits.HardFaultDetailsLimited)
            warnings.Add("Hard-fault file/thread drill-down is limited to the first 20,000 events; aggregate totals are complete unless evidence truncation is reported.");
        if (!trace.SchedulerSourcePresent) warnings.Add("Scheduler switch/ready-thread evidence was not recorded; wait causality is unavailable.");
        if (!trace.HardFaultSourcePresent) warnings.Add("Hard-fault evidence was not recorded; memory-related page-in delays cannot be reconstructed.");

        if (trace.EventsLost > 0 || truncated)
        {
            foreach (var process in processes)
                process.SampleCount = 0;
        }

        var samplingInterval = trace.SamplingIntervalMilliseconds is > 0 and < 1000 &&
            double.IsFinite(trace.SamplingIntervalValidFromSeconds) &&
            trace.SamplingIntervalValidFromSeconds >= 0 &&
            double.IsFinite(trace.SamplingIntervalMilliseconds.Value)
                ? trace.SamplingIntervalMilliseconds.Value
                : (double?)null;
        var samples = new List<StartupActivitySample>();
        var cpuCoverageAvailable = samplingInterval is not null &&
            trace.EventsLost == 0 &&
            !truncated &&
            trace.ProcessorCount > 0;
        if (trace.SamplingSourcePresent && samplingInterval is null)
            warnings.Add("Authoritative ETW sample-interval metadata is absent, invalid, or changed during capture; CPU measurements are unavailable.");
        var earlyCpuUnknown = samplingInterval is not null &&
            processes.Any(process => process.LaunchSeconds < trace.SamplingIntervalValidFromSeconds);
        if (earlyCpuUnknown)
            warnings.Add("CPU totals for processes launched before authoritative sample-interval metadata remain unavailable.");
        if (!trace.SamplingSourcePresent)
            warnings.Add("The sampled-profile stream is absent; CPU measurements are unavailable.");
        if (trace.DiskIoSourcePresent && !diskStreamObserved)
            warnings.Add("No usable disk-service intervals were recorded; disk activity is unavailable.");
        if (!trace.DiskIoSourcePresent)
            warnings.Add("The disk-I/O stream is absent; disk activity is unavailable.");
        if (!trace.DiskIoStartSourcePresent)
            warnings.Add("Disk request-init events are absent; per-process disk-byte totals are unavailable.");
        if (diskStreamObserved && trace.EventsLost == 0 && !truncated)
            diskByteStreamObserved = true;
        var mergedDiskIntervals = diskIntervals.ToDictionary(
            item => item.Key,
            item => MergeIntervals(item.Value));

        var binCount = Math.Min(trace.AnalysisLimitSeconds, (int)Math.Floor(duration));
        for (var bin = 0; bin < binCount; bin++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var start = (double)bin;
            var end = start + 1;
            double? cpu = null;
            if (cpuCoverageAvailable && samplingInterval is { } interval &&
                IsCoveredSampleBin(sampleGaps, firstSampleOffset, lastSampleOffset, bin, interval))
            {
                var normalized = activeSampleCounts[bin] * interval /
                    (1000 * (end - start) * trace.ProcessorCount) * 100;
                cpu = Math.Clamp(normalized, 0, 100);
            }

            double? disk = null;
            if (diskStreamObserved && trace.EventsLost == 0 && !truncated)
                disk = DiskUtilization(mergedDiskIntervals, start, end);
            samples.Add(new StartupActivitySample(start + 0.5, cpu, disk));
        }
        if (cpuCoverageAvailable && samples.Any(sample => sample.CpuPercent is null))
            warnings.Add("Some sampled CPU seconds had gaps in the system-wide sample stream and remain unavailable.");

        var observations = processes.Select(process => new StartupProcessObservation
        {
            Id = process.Id,
            ProcessId = process.ProcessId,
            ParentProcessId = process.ParentProcessId,
            SessionId = process.SessionId,
            UserSid = process.UserSid,
            Image = process.Image,
            CommandLine = process.CommandLine,
            LaunchSeconds = process.LaunchSeconds,
            ExitSeconds = process.ExitSeconds,
            CpuMilliseconds = samplingInterval is { } sampleInterval && trace.EventsLost == 0 && !truncated &&
                process.LaunchSeconds >= trace.SamplingIntervalValidFromSeconds
                ? process.SampleCount * sampleInterval
                : null,
            ReadBytes = diskByteStreamObserved && trace.DiskIoStartSourcePresent && trace.EventsLost == 0 && !truncated
                ? process.ReadBytes
                : null,
            WriteBytes = diskByteStreamObserved && trace.DiskIoStartSourcePresent && trace.EventsLost == 0 && !truncated
                ? process.WriteBytes
                : null,
            DiskRequests = diskByteStreamObserved && trace.DiskIoStartSourcePresent && trace.EventsLost == 0 && !truncated
                ? process.DiskRequests : null,
            LongestDiskServiceMilliseconds = diskByteStreamObserved && trace.DiskIoStartSourcePresent &&
                trace.EventsLost == 0 && !truncated && process.DiskRequests > 0
                    ? process.LongestDiskServiceMilliseconds : null,
            Activity = process.Activity.OrderBy(item => item.Key).Select(item => new StartupProcessActivity(
                item.Key * ActivityBucketSeconds,
                samplingInterval is { } interval && trace.EventsLost == 0 && !truncated &&
                    item.Key * ActivityBucketSeconds >= trace.SamplingIntervalValidFromSeconds
                    ? item.Value.SampleCount * interval : null,
                diskByteStreamObserved && trace.DiskIoStartSourcePresent && trace.EventsLost == 0 && !truncated
                    ? item.Value.ReadBytes : null,
                diskByteStreamObserved && trace.DiskIoStartSourcePresent && trace.EventsLost == 0 && !truncated
                    ? item.Value.WriteBytes : null)).ToArray(),
            LogonActivity = logonOffset is { } origin ? process.LogonActivity.OrderBy(item => item.Key)
                .Select(item => new StartupProcessActivity(origin + item.Key * ActivityBucketSeconds,
                    samplingInterval is { } interval && trace.EventsLost == 0 && !truncated &&
                        origin + item.Key * ActivityBucketSeconds >= trace.SamplingIntervalValidFromSeconds
                            ? item.Value.SampleCount * interval : null,
                    diskByteStreamObserved && trace.DiskIoStartSourcePresent && trace.EventsLost == 0 && !truncated
                        ? item.Value.ReadBytes : null,
                    diskByteStreamObserved && trace.DiskIoStartSourcePresent && trace.EventsLost == 0 && !truncated
                        ? item.Value.WriteBytes : null)).ToArray() : null,
            PresentAtTraceStart = process.PresentAtTraceStart,
            SchedulerActivity = schedulerActivity.GetValueOrDefault(process.Id) ?? []
        }).ToArray();
        if (processes.Any(process => string.IsNullOrWhiteSpace(process.Image)))
            warnings.Add("Some process images could not be resolved to full paths; exact startup attribution may be absent.");
        if (processes.Any(process => process.CommandLineTruncated))
            warnings.Add("Some process command lines exceeded the capture limit; exact argument matching is unavailable for those processes.");
        if (processes.Any(process => process.SessionId > 0 && process.UserSid is null))
            warnings.Add("ETW did not expose a user SID for some session processes; user-specific startup entries were not cross-attributed.");

        if (inventory.Any(entry => entry.Enabled is null))
            warnings.Add("Entries with unknown enabled state can be command-matched candidates; an observed match does not prove enabled state or launch causality.");
        cancellationToken.ThrowIfCancellationRequested();
        var attributed = StartupAttribution.Match(observations, inventory.ToArray(), taskLaunches, startedUtc);
        cancellationToken.ThrowIfCancellationRequested();
        var firstMatchedLaunch = attributed
            .Where(process => process.StartupEntryId is not null && !process.PresentAtTraceStart &&
                process.SessionId > 0 && userSid is not null &&
                (process.UserSid == userSid ||
                 (process.UserSid is null && logonOffset is not null && process.SessionId == logon!.SessionId)) &&
                (logonOffset is null || (process.SessionId == logon!.SessionId && process.LaunchSeconds >= logonOffset)))
            .Select(process => (double?)process.LaunchSeconds)
            .Min() ?? logonOffset;
        var completeEvidence = trace.EventsLost == 0 && !truncated;
        var settled = FindSettledTime(samples, attributed, completeEvidence, firstMatchedLaunch,
            logonOffset is null ? null : logon!.SessionId);
        if (settled is null)
        {
            warnings.Add(trace.EventsLost > 0
                ? SettledTraceLossWarning
                : truncated
                    ? "Settled time unavailable: the analysis reached its evidence limit."
                    : firstMatchedLaunch is null
                        ? "Settling was not estimated: no matched startup launch in the target user's interactive session or proven logon marker was observed."
                        : "No ten consecutive seconds of verified low CPU and disk activity were found after the matched startup cohort. Missing activity samples do not count as idle.");
        }
        var report = boot is { BootStartUtc: { } bootStart, MainPathMilliseconds: { } mainPath, PostBootMilliseconds: { } postBoot } &&
            Math.Abs((bootStart - startedUtc).TotalSeconds) <= 120
                ? new StartupBootReport((bootStart - startedUtc).TotalSeconds + (mainPath + (boot.SignInWaitMilliseconds ?? 0)) / 1000,
                    (bootStart - startedUtc).TotalSeconds + (mainPath + postBoot + (boot.SignInWaitMilliseconds ?? 0)) / 1000)
                : null;
        var hardFaultBuckets = new Dictionary<(string? ProcessId, int Bucket), long>();
        var hardFaultBucketsTruncated = false;
        foreach (var fault in waits.HardFaultCosts)
        {
            var key = (fault.ProcessId, (int)Math.Floor(fault.EndSeconds / ActivityBucketSeconds));
            if (!hardFaultBuckets.TryGetValue(key, out var total))
            {
                if (hardFaultBuckets.Count >= MaximumHardFaultBuckets)
                {
                    hardFaultBucketsTruncated = true;
                    break;
                }
                total = 0;
            }
            var bytes = Math.Max(0, fault.Bytes);
            hardFaultBuckets[key] = bytes > long.MaxValue - total ? long.MaxValue : total + bytes;
        }
        if (hardFaultBucketsTruncated)
            warnings.Add("Per-process hard-fault activity reached its storage bound; affected interval totals are unavailable.");
        var hardFaultActivity = hardFaultBuckets.Select(item =>
            new StartupHardFaultBucket(item.Key.ProcessId, item.Key.Bucket * (double)ActivityBucketSeconds, item.Value)).ToArray();
        var bootPhases = phases.Build(duration, start => IdleAfter(samples, start), report, samplingInterval, trace.ProcessorCount, trace.SamplingIntervalValidFromSeconds,
            cpuCoverageAvailable, diskByteStreamObserved && trace.DiskIoStartSourcePresent && completeEvidence,
            diskStreamObserved && completeEvidence ? (start, end) => DiskUtilization(mergedDiskIntervals, start, end) : null,
            trace.HardFaultSourcePresent && completeEvidence && !waits.Truncated ? waits.HardFaultCosts : null,
            waits.Services, index => (processes[index].Id,
                string.IsNullOrWhiteSpace(processes[index].Image) ? processes[index].ImageFileHint : processes[index].Image,
                processes[index].CommandLine), cancellationToken);
        if (bootPhases.Length == 0)
            warnings.Add("Boot phases unavailable: no smss.exe start was recorded (fast-startup resume or late trace start).");
        else if (!phases.MarkersPresent)
            warnings.Add("Winlogon markers were not recorded; sign-in screen and waiting time are combined.");
        if (bootPhases.Length > 0 && !phases.PnpMarkerSeen)
            warnings.Add("No Plug and Play timing markers were recorded. Driver image mappings, when shown, are timestamps, not initialization durations.");
        if (phases.StepsLimited)
            warnings.Add("Boot-step evidence reached its storage bound; later steps are absent.");
        if (phases.StepsUnmatched > 0)
            warnings.Add($"{phases.StepsUnmatched:N0} boot-step markers had no unambiguous start/stop partner and were not shown.");
        if (phases.LogonIgnored)
            warnings.Add("The sign-in event time preceded the recorded sign-in screen; it was not used as a phase boundary.");
        return new StartupCaptureResult
        {
            AnalysisVersion = Version,
            Id = id,
            StartedUtc = startedUtc,
            EndedUtc = endedUtc,
            DurationSeconds = duration,
            BootKind = boot?.BootKind ?? "Unknown",
            TimingOrigin = logonOffset is null ? "Trace start; logon marker unavailable" :
                "Trace start; logon correlated using LocalSessionManager event 21 wall-clock timestamp",
            LogonOffsetSeconds = logonOffset,
            UserSid = userSid,
            SessionId = logonOffset is null ? null : logon!.SessionId,
            CpuMethod = samplingInterval is { } measuredInterval
                ? $"Estimated sampled CPU; ETW PerfInfo interval metadata {measuredInterval:0.###} ms"
                : "Unavailable",
            Partial = trace.EventsLost > 0 ||
                truncated ||
                earlyCpuUnknown ||
                samplingInterval is null ||
                !diskStreamObserved ||
                !trace.DiskIoStartSourcePresent,
            EventsLost = trace.EventsLost,
            StopReason = stopReason,
            SettledAfterSeconds = settled,
            Boot = boot,
            Inventory = inventory.ToArray(),
            Processes = attributed,
            Samples = samples.ToArray(),
            Warnings = warnings.Distinct(StringComparer.Ordinal).ToArray(),
            EvidenceTruncated = truncated || waits.Truncated || hardFaultBucketsTruncated,
            SchedulerEvidencePresent = trace.SchedulerSourcePresent,
            SchedulerDetailsLimited = waits.DetailsLimited,
            HardFaultEvidencePresent = trace.HardFaultSourcePresent,
            ThreadIntervals = waits.Intervals.ToArray(),
            HardFaults = waits.HardFaults.ToArray(),
            HardFaultBuckets = hardFaultActivity,
            ServiceTransitions = waits.Services.ToArray(),
            BootPhases = bootPhases
        };
    }

    private static double? IdleAfter(IReadOnlyList<StartupActivitySample> samples, double start)
    {
        var quiet = 0;
        foreach (var sample in samples)
        {
            var binStart = sample.OffsetSeconds - 0.5;
            if (binStart < start) continue;
            quiet = sample.CpuPercent is < 20 && sample.DiskActivePercent is < 20 ? quiet + 1 : 0;
            if (quiet == 10) return binStart + 1;
        }
        return null;
    }

    private static double? FindSettledTime(
        IReadOnlyList<StartupActivitySample> samples,
        IReadOnlyList<StartupProcessObservation> processes,
        bool completeTrace,
        double? firstMatchedLaunch,
        int? sessionId)
    {
        if (!completeTrace || firstMatchedLaunch is null)
            return null;
        var matchedLaunches = processes
            .Where(process => process.StartupEntryId is not null && !process.PresentAtTraceStart &&
                process.LaunchSeconds >= firstMatchedLaunch && (sessionId is null || process.SessionId == sessionId))
            .Select(process => process.LaunchSeconds)
            .Order()
            .ToArray();
        var lastMatchedLaunch = matchedLaunches.Length == 0 ? firstMatchedLaunch.Value : matchedLaunches[^1];
        var quietSeconds = 0;
        for (var index = 0; index < samples.Count; index++)
        {
            var sample = samples[index];
            var start = sample.OffsetSeconds - 0.5;
            var end = start + 1;
            var launched = matchedLaunches.Any(offset => offset >= start && offset < end);
            if (start <= lastMatchedLaunch)
            {
                quietSeconds = 0;
                continue;
            }
            if (sample.CpuPercent is < 10 && sample.DiskActivePercent is < 10 && !launched)
            {
                quietSeconds++;
                if (quietSeconds == 10)
                    return end;
            }
            else
            {
                quietSeconds = 0;
            }
        }
        return null;
    }

    // Idle processors with tick suppression emit no samples, so coverage is judged on the system-wide stream:
    // samples must span the second with no gap long enough to hide lost work. Missing per-CPU samples count as idle.
    private static bool IsCoveredSampleBin(double[] gaps, double? firstSample, double lastSample, int bin, double intervalMilliseconds)
    {
        var tolerance = intervalMilliseconds * 2.5 / 1000;
        return firstSample is { } first && first <= bin + tolerance && lastSample >= bin + 1 - tolerance &&
            gaps[bin] <= MaximumSystemSampleGapSeconds;
    }

    private static double DiskUtilization(
        IReadOnlyDictionary<int, List<(double Start, double End)>> intervalsByDisk,
        double start,
        double end)
    {
        var maximum = 0d;
        foreach (var intervals in intervalsByDisk.Values)
        {
            var index = FirstIntervalEndingAfter(intervals, start);
            if (index >= intervals.Count || intervals[index].Start >= end)
                continue;
            var union = 0d;
            for (; index < intervals.Count && intervals[index].Start < end; index++)
            {
                union += Math.Max(0, Math.Min(end, intervals[index].End) - Math.Max(start, intervals[index].Start));
            }
            maximum = Math.Max(maximum, union);
        }
        return Math.Clamp(maximum / (end - start) * 100, 0, 100);
    }

    private static List<(double Start, double End)> MergeIntervals(List<(double Start, double End)> intervals)
    {
        var ordered = intervals.OrderBy(interval => interval.Start).ToArray();
        var merged = new List<(double Start, double End)>(ordered.Length);
        foreach (var interval in ordered)
        {
            if (merged.Count == 0 || interval.Start > merged[^1].End)
                merged.Add(interval);
            else
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, interval.End));
        }
        return merged;
    }

    private static int FirstIntervalEndingAfter(List<(double Start, double End)> intervals, double offset)
    {
        var low = 0;
        var high = intervals.Count;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (intervals[middle].End <= offset)
                low = middle + 1;
            else
                high = middle;
        }
        return low;
    }

    private static long SaturatingAdd(long left, long right)
    {
        if (right <= 0)
            return left;
        return left > long.MaxValue - right ? long.MaxValue : left + right;
    }

    private sealed class ProcessLifetime
    {
        public required string Id { get; init; }
        public int Index { get; init; }
        public int ProcessId { get; init; }
        public int ParentProcessId { get; init; }
        public int SessionId { get; init; }
        public required string Image { get; set; }
        public string ImageFileHint { get; init; } = "";
        public required string CommandLine { get; init; }
        public bool CommandLineTruncated { get; init; }
        public string? UserSid { get; init; }
        public double LaunchSeconds { get; init; }
        public double? ExitSeconds { get; set; }
        public bool PresentAtTraceStart { get; init; }
        public long SampleCount { get; set; }
        public long ReadBytes { get; set; }
        public long WriteBytes { get; set; }
        public long DiskRequests { get; set; }
        public double LongestDiskServiceMilliseconds { get; set; }
        public Dictionary<int, ActivityBucket> Activity { get; } = [];
        public Dictionary<int, ActivityBucket> LogonActivity { get; } = [];

        public ActivityBucket GetLogonActivity(double seconds)
        {
            var index = (int)(seconds / ActivityBucketSeconds);
            if (!LogonActivity.TryGetValue(index, out var bucket))
                LogonActivity[index] = bucket = new ActivityBucket();
            return bucket;
        }

        public ActivityBucket GetActivity(double seconds)
        {
            var index = (int)(seconds / ActivityBucketSeconds);
            if (!Activity.TryGetValue(index, out var bucket))
                Activity[index] = bucket = new ActivityBucket();
            return bucket;
        }
    }

    private sealed class ActivityBucket
    {
        public long SampleCount { get; set; }
        public long ReadBytes { get; set; }
        public long WriteBytes { get; set; }
    }
}
