using System.Diagnostics;
using System.Text;
using ResponsivenessManager.Core.Startup;

namespace ResponsivenessManager.Tests;

public sealed class StartupCaptureTests
{
    [Fact]
    public void MissingSchedulerSourceDoesNotProduceInventedWaitIntervalsOrSummaries()
    {
        var result = StartupCaptureAnalyzer.Analyze(new StartupCaptureTraceData
        {
            Events = [ProcessStart(100, 0, "app.exe"), new() { Kind = StartupCaptureEventKind.ThreadStart,
                OffsetSeconds = 0, ProcessId = 100, ThreadId = 10, PresentAtTraceStart = true }],
            DurationSeconds = 10
        }, [], "capture", DateTime.UnixEpoch, DateTime.UnixEpoch.AddSeconds(10), "test");
        Assert.False(result.SchedulerEvidencePresent);
        Assert.Empty(result.ThreadIntervals);
        Assert.Empty(Assert.Single(result.Processes).SchedulerActivity);
    }

    [Fact]
    public void SchedulerSeparatesBlockedFromRunnableAndPreservesReadyingContext()
    {
        var tracker = new StartupWaitTracker();
        tracker.Register(10, "process", 0, 100);
        tracker.Observe(new() { Kind = StartupCaptureEventKind.ContextSwitch, OffsetSeconds = 1, ThreadId = 10, State = 5, Name = "Executive" });
        tracker.Observe(new() { Kind = StartupCaptureEventKind.ReadyThread, OffsetSeconds = 3, ThreadId = 10, RelatedProcessId = 200, RelatedThreadId = 20 });
        tracker.Observe(new() { Kind = StartupCaptureEventKind.ReadyThread, OffsetSeconds = 3.5, ThreadId = 10, RelatedProcessId = 300 });
        tracker.Observe(new() { Kind = StartupCaptureEventKind.ContextSwitch, OffsetSeconds = 4, RelatedThreadId = 10 });
        Assert.Collection(tracker.Intervals,
            item => { Assert.Equal("Blocked", item.Kind); Assert.Equal(1, item.StartSeconds); Assert.Equal(3, item.EndSeconds); },
            item => { Assert.Equal("Ready", item.Kind); Assert.Equal(3, item.StartSeconds); Assert.Equal(4, item.EndSeconds);
                Assert.Equal(200, item.ReadyingProcessId); Assert.Equal(20, item.ReadyingThreadId); });
    }

    [Fact]
    public void SchedulerNeverInventsBlockedTimeWithoutWakeupAndClosesExitedThreads()
    {
        var tracker = new StartupWaitTracker();
        tracker.Register(10, "process", 0);
        tracker.Observe(new() { Kind = StartupCaptureEventKind.ContextSwitch, OffsetSeconds = 1, ThreadId = 10, State = 5 });
        tracker.Observe(new() { Kind = StartupCaptureEventKind.ContextSwitch, OffsetSeconds = 2, RelatedThreadId = 10 });
        Assert.Equal("Off CPU / wake-up missing", Assert.Single(tracker.Intervals).Kind);
        tracker.Observe(new() { Kind = StartupCaptureEventKind.ContextSwitch, OffsetSeconds = 3, ThreadId = 10, State = 1 });
        tracker.EndProcess("process", 4);
        Assert.True(tracker.Intervals[1].Incomplete);
        tracker.Observe(new() { Kind = StartupCaptureEventKind.ReadyThread, OffsetSeconds = 5, ThreadId = 10 });
        tracker.Complete(8);
        Assert.Equal(2, tracker.Intervals.Count);
    }

    [Fact]
    public void SchedulerRejectsStalePidEventsAfterThreadReuse()
    {
        var tracker = new StartupWaitTracker();
        tracker.Register(10, "old", 0, 100);
        tracker.Observe(new() { Kind = StartupCaptureEventKind.ContextSwitch, OffsetSeconds = 1, ThreadId = 10, ProcessId = 100, State = 5 });
        tracker.Register(10, "new", 2, 200);
        tracker.End(10, 3, 100);
        tracker.Observe(new() { Kind = StartupCaptureEventKind.ContextSwitch, OffsetSeconds = 4, ThreadId = 10, ProcessId = 200, State = 1 });
        tracker.Observe(new() { Kind = StartupCaptureEventKind.ContextSwitch, OffsetSeconds = 5, RelatedThreadId = 10, RelatedProcessId = 100 });
        tracker.Observe(new() { Kind = StartupCaptureEventKind.ContextSwitch, OffsetSeconds = 6, RelatedThreadId = 10, RelatedProcessId = 200 });
        Assert.Equal("old", tracker.Intervals[0].ProcessId);
        Assert.True(tracker.Intervals[0].Incomplete);
        Assert.Equal("new", tracker.Intervals[1].ProcessId);
        Assert.Equal(6, tracker.Intervals[1].EndSeconds);
    }

    [Fact]
    public void HardFaultFileNamesCanUseLaterRundownButNeverAnAmbiguousReusedKey()
    {
        var names = new StartupFileNameIndex();
        names.Add(1, @"C:\Windows\image.dll");
        names.Add(2, @"C:\Old\image.dll");
        names.Add(2, @"C:\Other\image.dll");
        var tracker = new StartupWaitTracker(fileNames: names.Names);
        tracker.Observe(new() { Kind = StartupCaptureEventKind.HardFault, OffsetSeconds = 1, RequestId = 1 });
        tracker.Observe(new() { Kind = StartupCaptureEventKind.HardFault, OffsetSeconds = 2, RequestId = 2 });
        Assert.Equal(@"C:\Windows\image.dll", tracker.HardFaults[0].File);
        Assert.Empty(tracker.HardFaults[1].File);
    }

    [Fact]
    public void HardFaultOwnershipRequiresWholeIntervalWithinCurrentThreadLifetime()
    {
        var tracker = new StartupWaitTracker();
        tracker.Register(10, "new", 5, 200);
        tracker.Observe(new() { Kind = StartupCaptureEventKind.HardFault, OffsetSeconds = 6, ThreadId = 10, ProcessId = 200,
            DurationMilliseconds = 2000, TransferBytes = 4096, Name = "image.dll" });
        tracker.Observe(new() { Kind = StartupCaptureEventKind.HardFault, OffsetSeconds = 7, ThreadId = 10, ProcessId = 200,
            DurationMilliseconds = 100, TransferBytes = 8192, Name = "image.dll" });
        Assert.Null(tracker.HardFaults[0].ProcessId);
        Assert.Equal("new", tracker.HardFaults[1].ProcessId);
        Assert.Equal(6.9, tracker.HardFaults[1].StartSeconds, 6);
        tracker.EndProcess("new", 8);
        tracker.Observe(new() { Kind = StartupCaptureEventKind.HardFault, OffsetSeconds = 9, ThreadId = 10, DurationMilliseconds = 10 });
        Assert.Null(tracker.HardFaults[2].ProcessId);
    }

    [Fact]
    public void HardFaultTotalsSurviveTheDetailedEventLimit()
    {
        var tracker = new StartupWaitTracker();
        for (var index = 0; index < 20_001; index++)
            tracker.Observe(new() { Kind = StartupCaptureEventKind.HardFault, OffsetSeconds = index / 1000d, TransferBytes = 4096 });

        Assert.Equal(20_000, tracker.HardFaults.Count);
        Assert.Equal(20_001, tracker.HardFaultCosts.Count);
        Assert.True(tracker.HardFaultDetailsLimited);
        Assert.False(tracker.Truncated);
    }

    [Fact]
    public void SchedulerSummariesIncludeSubMillisecondReadyTimeAcrossBucketBoundaries()
    {
        var tracker = new StartupWaitTracker(15);
        tracker.Register(10, "process", 0);
        tracker.Observe(new() { Kind = StartupCaptureEventKind.ContextSwitch, OffsetSeconds = 4.9998, ThreadId = 10, State = 1 });
        tracker.Observe(new() { Kind = StartupCaptureEventKind.ContextSwitch, OffsetSeconds = 5.0002, RelatedThreadId = 10 });
        Assert.Empty(tracker.Intervals);
        var activity = tracker.Activity()["process"];
        Assert.Equal(0.2, activity[0].ReadyMilliseconds, 5);
        Assert.Equal(0.2, activity[1].ReadyMilliseconds, 5);
    }

    [Fact]
    public void SchedulerInitialStateIsUnknownAndOpenKnownStateIsRightCensored()
    {
        var tracker = new StartupWaitTracker(15);
        tracker.Register(10, "process", 0, initialStateUnknown: true);
        tracker.Observe(new() { Kind = StartupCaptureEventKind.ContextSwitch, OffsetSeconds = 2, RelatedThreadId = 10 });
        tracker.Observe(new() { Kind = StartupCaptureEventKind.ContextSwitch, OffsetSeconds = 4, ThreadId = 10, State = 5 });
        tracker.Complete(8);
        var activity = tracker.Activity()["process"];
        Assert.Equal(2000, activity[0].UnknownMilliseconds);
        Assert.Equal(0, activity[1].UnknownMilliseconds);
        Assert.Equal(1000, activity[0].BlockedMilliseconds);
        Assert.Equal(3000, activity[1].BlockedMilliseconds);
    }

    [Fact]
    public void DetailedEvidenceBoundIsExplicitRatherThanUnbounded()
    {
        var tracker = new StartupWaitTracker();
        tracker.Register(10, "process", 0);
        for (var index = 0; index <= 50_000; index++)
        {
            tracker.Observe(new() { Kind = StartupCaptureEventKind.ContextSwitch, OffsetSeconds = index * 0.02 + 1, ThreadId = 10, State = 1 });
            tracker.Observe(new() { Kind = StartupCaptureEventKind.ContextSwitch, OffsetSeconds = index * 0.02 + 1.01, RelatedThreadId = 10 });
        }
        Assert.False(tracker.Truncated);
        Assert.True(tracker.DetailsLimited);
        Assert.InRange(tracker.Intervals.Count, 10_000, 25_000);
        var activity = tracker.Activity()["process"];
        Assert.Equal(500_010, activity.Sum(item => item.ReadyMilliseconds), 3);
        Assert.True(activity[^1].OffsetSeconds >= 1000);
    }

    [Fact]
    public void IntervalCostsExcludePartialBucketsAndDoNotSumMemoryPeaks()
    {
        var process = new StartupProcessObservation { Id = "p", CpuMilliseconds = 60, ReadBytes = 600, WriteBytes = 0,
            Activity = [new(0, 10, 100, 0), new(5, 20, 200, 0), new(10, 30, 300, 0)],
            Memory = [new(4, 100, 200, 50), new(8, 80, 300, 90), new(12, 500, 600, 450)],
            SchedulerActivity = [new(0, 1000, 0, 0), new(5, 3000, 2000, 0), new(10, 0, 1000, 0)] };
        var capture = new StartupCaptureResult { Id = "capture", DurationSeconds = 15, Processes = [process],
            SchedulerEvidencePresent = true, HardFaultEvidencePresent = true,
            ThreadIntervals = [new("p", 10, 4, 8, "Ready", "", null, null), new("p", 10, 8, 11, "Blocked", "", null, null)],
            HardFaults = [new("p", 10, 9.9, 10, 4096, "image.dll"), new("p", 10, 10.9, 11, 8192, "image.dll")],
            HardFaultBuckets = [new("p", 5, 4096), new("p", 10, 8192)] };
        var costs = StartupTimeline.Costs(capture, process, new(3, 11));
        Assert.Equal(20, costs.CpuMilliseconds);
        Assert.Equal(200, costs.ReadBytes);
        Assert.Equal(100, costs.PeakPrivateCommitBytes);
        Assert.Equal(300, costs.PeakWorkingSetBytes);
        Assert.Equal(90, costs.PeakPrivateWorkingSetBytes);
        Assert.Equal(3000, costs.ReadyMilliseconds);
        Assert.Equal(2000, costs.BlockedMilliseconds);
        Assert.Equal(4096, costs.HardFaultBytes);
        Assert.Null(StartupTimeline.Costs(capture, process, new(6, 9)).CpuMilliseconds);
        Assert.Null(StartupTimeline.Costs(capture, process, new(6, 9)).HardFaultBytes);
        Assert.Null(StartupTimeline.Costs(capture with { EventsLost = 1 }, process, new(0, 15)).ReadyMilliseconds);
        Assert.Null(StartupTimeline.Costs(capture with { EvidenceTruncated = true }, process, new(0, 15)).HardFaultBytes);
        Assert.Null(StartupTimeline.Costs(capture, process with { SchedulerActivity = [new(0, 0, 0, 1000)] }, new(0, 15)).ReadyMilliseconds);
    }

    [Fact]
    public void InterruptedObservationFileKeepsValidSamplesAndReportsMissingCleanEnd()
    {
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "startup-observation-" + Guid.NewGuid().ToString("N"))).FullName;
        var path = Path.Combine(directory, "memory.jsonl");
        try
        {
            var sample = new StartupObservationRecord { CaptureId = "capture", Kind = "memory",
                TimeUtc = DateTime.UnixEpoch.AddSeconds(1), BootUtc = DateTime.UnixEpoch, BootRecordId = 1, AvailableBytes = 1000 };
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(sample) + "\n{");
            var result = StartupObservationReader.Read(directory, new StartupCaptureResult
                { Id = "capture", StartedUtc = DateTime.UnixEpoch, DurationSeconds = 10 });
            Assert.Equal(1000, Assert.Single(result.SystemMemory).AvailableBytes);
            Assert.Contains(result.Warnings, warning => warning.Contains("incomplete memory observation", StringComparison.Ordinal));
            Assert.Contains(result.Warnings, warning => warning.Contains("did not record a clean end", StringComparison.Ordinal));
        }
        finally { File.Delete(path); Directory.Delete(directory); }
    }

    [Fact]
    public void MemoryObservationMatchesCreationTimeAndRejectsCaptureOrBootMismatch()
    {
        var capture = new StartupCaptureResult { Id = "capture", StartedUtc = DateTime.UnixEpoch, DurationSeconds = 30,
            Processes = [new() { Id = "old", ProcessId = 10, LaunchSeconds = 1, ExitSeconds = 8 },
                new() { Id = "new", ProcessId = 10, LaunchSeconds = 10 }] };
        var record = new StartupObservationRecord { CaptureId = "capture", Kind = "memory",
            TimeUtc = DateTime.UnixEpoch.AddSeconds(12), BootUtc = DateTime.UnixEpoch, BootRecordId = 5,
            AvailableBytes = 1000, CommitBytes = 2000,
            Processes = [new(10, DateTime.UnixEpoch.AddSeconds(10), 500, 600, 300)] };
        var result = StartupObservationReader.Apply(capture, [record]);
        Assert.Empty(result.Processes[0].Memory);
        Assert.Equal(500, Assert.Single(result.Processes[1].Memory).PrivateCommitBytes);
        Assert.Equal(1000, Assert.Single(result.SystemMemory).AvailableBytes);
        Assert.Empty(StartupObservationReader.Apply(capture, [record with { CaptureId = "other" }]).SystemMemory);
        Assert.Empty(StartupObservationReader.Apply(capture, [record with { BootUtc = DateTime.UnixEpoch.AddMinutes(1) }]).SystemMemory);
        Assert.Empty(StartupObservationReader.Apply(capture, [record with
        { Processes = [new(10, DateTime.UnixEpoch.AddSeconds(1), 500, 600, 300)] }]).Processes[1].Memory);
    }

    [Fact]
    public void IndependentSettlingSurvivesTraceLossButDoesNotReplaceCompleteTraceResult()
    {
        var capture = new StartupCaptureResult
        {
            Id = "capture", StartedUtc = DateTime.UnixEpoch, DurationSeconds = 40,
            LogonOffsetSeconds = 5.5, EventsLost = 46, Warnings = [StartupCaptureAnalyzer.SettledTraceLossWarning]
        };
        var samples = Enumerable.Range(1, 25).Select(second => new StartupObservationRecord
        {
            CaptureId = "capture", Kind = "memory", BootUtc = DateTime.UnixEpoch, BootRecordId = 1,
            TimeUtc = DateTime.UnixEpoch.AddSeconds(second), CpuPercent = 1, DiskActivePercent = second == 8 ? 12 : 1
        }).ToArray();

        var fallback = StartupObservationReader.Apply(capture, samples);
        Assert.Equal(18, fallback.SettledAfterSeconds);
        Assert.True(fallback.SettledFromResourceObservations);
        Assert.Equal(46, fallback.EventsLost);
        Assert.DoesNotContain(StartupCaptureAnalyzer.SettledTraceLossWarning, fallback.Warnings);

        var complete = StartupObservationReader.Apply(capture with { EventsLost = 0, SettledAfterSeconds = 24 }, samples);
        Assert.Equal(24, complete.SettledAfterSeconds);
        Assert.False(complete.SettledFromResourceObservations);
    }

    [Fact]
    public void IndependentSettlingRequiresSignInAndUninterruptedCpuAndDiskCoverage()
    {
        var capture = new StartupCaptureResult
        {
            Id = "capture", StartedUtc = DateTime.UnixEpoch, DurationSeconds = 30,
            LogonOffsetSeconds = 1, EventsLost = 1
        };
        var samples = Enumerable.Range(1, 12).Select(second => new StartupObservationRecord
        {
            CaptureId = "capture", Kind = "memory", BootUtc = DateTime.UnixEpoch, BootRecordId = 1,
            TimeUtc = DateTime.UnixEpoch.AddSeconds(second), CpuPercent = 1, DiskActivePercent = 1
        }).ToArray();

        Assert.Null(StartupObservationReader.Apply(capture with { LogonOffsetSeconds = null }, samples).SettledAfterSeconds);
        Assert.Null(StartupObservationReader.Apply(capture, samples.Where((_, index) => index != 5)).SettledAfterSeconds);
        Assert.Null(StartupObservationReader.Apply(capture, samples.Select(sample => sample with { DiskActivePercent = null })).SettledAfterSeconds);
        Assert.Null(StartupObservationReader.Apply(capture, samples.Select(sample => sample with { CpuPercent = null })).SettledAfterSeconds);
    }

    [Fact]
    public void MemoryDoesNotAttributeAmbiguousLifetimesOrInventMissingPrivateWorkingSet()
    {
        var capture = new StartupCaptureResult { Id = "capture", StartedUtc = DateTime.UnixEpoch, DurationSeconds = 30,
            Processes = [new() { Id = "a", ProcessId = 10, LaunchSeconds = 10 },
                new() { Id = "b", ProcessId = 10, LaunchSeconds = 10.5 }] };
        var record = new StartupObservationRecord { CaptureId = "capture", Kind = "memory",
            TimeUtc = DateTime.UnixEpoch.AddSeconds(12), BootUtc = DateTime.UnixEpoch, BootRecordId = 5,
            Processes = [new(10, DateTime.UnixEpoch.AddSeconds(10), 500, 600, null)] };
        Assert.All(StartupObservationReader.Apply(capture, [record]).Processes, process => Assert.Empty(process.Memory));
        var result = StartupObservationReader.Apply(capture with { Processes = [capture.Processes[0]] }, [record]);
        Assert.Null(Assert.Single(result.Processes[0].Memory).PrivateWorkingSetBytes);
    }

    [Fact]
    public void ShellAndUserMilestonesRequireTargetSessionAndNeverImplyAppReady()
    {
        var capture = new StartupCaptureResult { Id = "capture", StartedUtc = DateTime.UnixEpoch, DurationSeconds = 30, SessionId = 1 };
        var record = new StartupObservationRecord { CaptureId = "capture", Kind = "shell-responsive", SessionId = 2,
            TimeUtc = DateTime.UnixEpoch.AddSeconds(12), BootUtc = DateTime.UnixEpoch, BootRecordId = 5 };
        Assert.Empty(StartupObservationReader.Apply(capture, [record]).Milestones);
        var result = StartupObservationReader.Apply(capture,
            [record with { SessionId = 1 }, record with { SessionId = 1, Kind = "user-usable" }]);
        Assert.Equal(new[] { "Shell probe responsive", "User marked desktop usable" }, result.Milestones.Select(item => item.Name));
    }

    [Fact]
    public void EventStoreRoundTripsNewSchedulerFaultAndServicePayloads()
    {
        using var store = new StartupEventStore(Path.GetTempPath(), chunkSize: 1);
        var events = new StartupCaptureTraceEvent[]
        {
            new() { Kind = StartupCaptureEventKind.ContextSwitch, OffsetSeconds = 1, ThreadId = 10, RelatedThreadId = 20,
                RelatedProcessId = 30, State = 5, Name = "PageIn" },
            new() { Kind = StartupCaptureEventKind.HardFault, OffsetSeconds = 2, DurationMilliseconds = 50, TransferBytes = 4096, Name = "pagefile.sys" },
            new() { Kind = StartupCaptureEventKind.ServiceTransition, OffsetSeconds = 3, ProcessId = 10, State = 4, Name = "ServiceName" }
        };
        foreach (var item in events) store.Add(item);
        store.Complete();
        Assert.True(store.HasScheduler);
        Assert.True(store.HasHardFaults);
        Assert.Equal(events, store.ReadSorted(CancellationToken.None).ToArray());
    }

    [Fact]
    public void TaskTriggerEvidenceRequiresUniqueActionPidImageAndMatchingTaskInstance()
    {
        var time = DateTime.UnixEpoch.AddSeconds(12);
        var instance = Guid.NewGuid();
        var launch = new StartupTaskLaunch(time, @"\Example", @"C:\Apps\example.exe", 123);
        var action = new StartupTaskAction(time, launch.TaskPath, launch.Executable, launch.ProcessId, instance);
        var trigger = new StartupTaskTrigger(time.AddSeconds(-1), launch.TaskPath, "Sign-in", instance);
        var correlated = Assert.Single(StartupTaskLogReader.Correlate([launch], [action], [trigger]));
        Assert.Equal("Sign-in", correlated.TriggerKind);
        Assert.Equal(instance, correlated.InstanceId);
        var entry = new StartupEntry { Id = @"task:\Example:1", Name = "Example", Source = "Scheduled task",
            Command = launch.Executable, Executable = launch.Executable };
        var process = new StartupProcessObservation { Id = "123@12", ProcessId = 123, Image = launch.Executable, LaunchSeconds = 12 };
        var observed = Assert.Single(StartupAttribution.Match([process], [entry], [correlated], DateTime.UnixEpoch));
        Assert.Equal("Sign-in", observed.StartupTriggerKind);
        Assert.Equal(11, observed.StartupTriggerSeconds);
        Assert.Contains(instance.ToString(), observed.Attribution);
        Assert.Null(Assert.Single(StartupTaskLogReader.Correlate([launch], [action],
            [trigger with { InstanceId = Guid.NewGuid() }])).TriggerKind);
        Assert.Null(Assert.Single(StartupTaskLogReader.Correlate([launch],
            [action, action with { InstanceId = Guid.NewGuid() }], [trigger])).TriggerKind);
        Assert.Null(Assert.Single(StartupTaskLogReader.Correlate([launch],
            [action with { Executable = @"C:\Other\example.exe" }], [trigger])).TriggerKind);
        Assert.Null(Assert.Single(StartupAttribution.Match([observed], [])).StartupTriggerKind);
    }

    [Fact]
    public void LogonAlignedActivityKeepsWorkImmediatelyAfterSignInWithoutIncludingEarlierWork()
    {
        var result = StartupCaptureAnalyzer.Analyze(
            new StartupCaptureTraceData
            {
                Events =
                [
                    ProcessStart(1, 0.1, @"C:\Apps\startup.exe"),
                    new() { Kind = StartupCaptureEventKind.Sample, OffsetSeconds = 2, ProcessId = 1 },
                    new() { Kind = StartupCaptureEventKind.Sample, OffsetSeconds = 2.3, ProcessId = 1 },
                    new() { Kind = StartupCaptureEventKind.Sample, OffsetSeconds = 7.3, ProcessId = 1 },
                ],
                DurationSeconds = 20, ProcessorCount = 1, SamplingSourcePresent = true, SamplingIntervalMilliseconds = 10
            }, [], "capture", DateTime.UnixEpoch, DateTime.UnixEpoch.AddSeconds(20), "test", "sid", null,
            CancellationToken.None, new StartupLogonMarker(DateTime.UnixEpoch.AddSeconds(2.2), 1, @"DOMAIN\Person"));
        var activity = Assert.Single(result.Processes).LogonActivity!;
        Assert.Collection(activity,
            item => { Assert.Equal(2.2, item.OffsetSeconds, 6); Assert.Equal(10, item.CpuMilliseconds); },
            item => { Assert.Equal(7.2, item.OffsetSeconds, 6); Assert.Equal(10, item.CpuMilliseconds); });
    }

    [Fact]
    public void TaskLaunchEventCanAttributePidWhenCommandLineIsMissingButRejectsPidReuse()
    {
        var parsed = StartupTaskLogReader.Parse("""
            <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
              <System><Provider Name="Microsoft-Windows-TaskScheduler"/><EventID>129</EventID>
                <TimeCreated SystemTime="2026-11-18T12:24:42Z"/></System>
              <EventData><Data Name="TaskName">\Tasks\Example</Data><Data Name="Path">C:\Apps\example.exe</Data>
                <Data Name="ProcessID">123</Data></EventData>
            </Event>
            """)!;
        var start = parsed.TimeUtc.AddSeconds(-10);
        var entry = new StartupEntry { Id = @"task:\Tasks\Example:1", Name = "Example", Source = "Scheduled task",
            Command = @"C:\Apps\example.exe", Executable = @"C:\Apps\example.exe", Enabled = true };
        var matching = new StartupProcessObservation { Id = "123@10", ProcessId = 123, Image = @"C:\Apps\example.exe", LaunchSeconds = 10 };
        var reused = matching with { Id = "123@50", LaunchSeconds = 50 };
        var result = StartupAttribution.Match([matching, reused], [entry], [parsed], start);
        Assert.Equal(entry.Id, result[0].StartupEntryId);
        Assert.Contains("event 129", result[0].Attribution);
        Assert.Null(result[1].StartupEntryId);
        var closelyReused = matching with { Id = "123@11", LaunchSeconds = 11 };
        var overlapping = StartupAttribution.Match([matching, closelyReused], [entry], [parsed], start);
        Assert.All(overlapping, process => Assert.Null(process.StartupEntryId));
        var differentUser = matching with { UserSid = "S-1-5-21-1" };
        var userEntry = entry with { UserSid = "S-1-5-21-2" };
        Assert.Null(Assert.Single(StartupAttribution.Match([differentUser], [userEntry], [parsed], start)).StartupEntryId);
        var ambiguous = StartupAttribution.Match([matching], [entry, entry with { Id = @"task:\Tasks\Example:2" }], [parsed], start);
        Assert.Null(Assert.Single(ambiguous).StartupEntryId);
        Assert.Contains("Ambiguous", ambiguous[0].Attribution);
    }

    [Fact]
    public void TaskSchedulerCanNormalizeTriggerSidToAccountName()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        Assert.True(StartupRecordingPlatform.TriggerUserMatchesOwner(identity.Name, identity.User!.Value));
        Assert.True(StartupRecordingPlatform.TriggerUserMatchesOwner(identity.User.Value, identity.User.Value));
        var otherSid = identity.User.Value == "S-1-5-18" ? "S-1-5-19" : "S-1-5-18";
        Assert.False(StartupRecordingPlatform.TriggerUserMatchesOwner(identity.User.Value, otherSid));
    }

    [Fact]
    public void CompletionEvidenceIsLimitedToObservedTargetSessionAndNeverInfersReadiness()
    {
        var capture = new StartupCaptureResult
        {
            Id = "capture", DurationSeconds = 12, LogonOffsetSeconds = 3, SessionId = 1,
            Processes =
            [
                new() { Id = "a", StartupEntryId = "entry", SessionId = 1, LaunchSeconds = 4,
                    Activity = [new(5, 5, 0, 0), new(10, null, 100, 0)] },
                new() { Id = "b", StartupEntryId = "entry", SessionId = 1, LaunchSeconds = 6, ExitSeconds = 8 },
                new() { Id = "c", StartupEntryId = "other", SessionId = 2, LaunchSeconds = 11 },
                new() { Id = "d", StartupEntryId = "early", SessionId = 1, LaunchSeconds = 2 }
            ]
        };
        var evidence = StartupCompletionAnalyzer.Build(capture);
        Assert.Equal(6, evidence.LastMatchedLaunchSeconds);
        Assert.Equal(12, evidence.LastMatchedActivityBucketEndSeconds);
        Assert.Equal(1, evidence.MatchedEntries);
        Assert.Equal(1, evidence.ProcessesWithoutObservedExit);
        var empty = StartupCompletionAnalyzer.Build(capture with { Processes = [] });
        Assert.Null(empty.LastMatchedLaunchSeconds);
        Assert.Null(empty.LastMatchedActivityBucketEndSeconds);
        Assert.Null(StartupCompletionAnalyzer.Build(capture with { SessionId = null }).LastMatchedLaunchSeconds);
    }

    [Fact]
    public void ActivityOverviewGroupsRelatedProcessesAndDoesNotInventMissingCosts()
    {
        var capture = new StartupCaptureResult
        {
            Id = "capture",
            Inventory =
            [
                new StartupEntry { Id = "entry", Name = "App", Source = "Run", Command = "app.exe" },
                new StartupEntry { Id = "service:Example", Name = "Background service", Source = "Automatic service", Command = "service.exe" }
            ],
            Processes =
            [
                new() { Id = "p1", StartupEntryId = "entry", CpuMilliseconds = 20, ReadBytes = 10, WriteBytes = 0,
                    Activity = [new(5, 20, 10, 0)] },
                new() { Id = "p2", StartupEntryId = "entry", CpuMilliseconds = 30, ReadBytes = null, WriteBytes = 0,
                    Activity = [new(5, 30, null, 0), new(10, 0, null, 0)] },
                new() { Id = "p3", Image = "other.exe", CpuMilliseconds = 10 },
                new() { Id = "p4", Image = "service.exe", StartupEntryId = "service:Example", CpuMilliseconds = 100,
                    Activity = [new(5, 100, 0, 0)] }
            ]
        };
        var group = Assert.Single(StartupActivityOverview.Build(capture, matchedOnly: true));
        Assert.Equal("App", group.Name);
        Assert.Equal(2, group.Processes.Length);
        Assert.Equal(50, group.CpuMilliseconds);
        Assert.Null(group.ReadBytes);
        Assert.Equal(50, group.Activity[0].CpuMilliseconds);
        Assert.Null(group.Activity[0].ReadBytes);
        Assert.Equal(4, StartupActivityOverview.Build(capture, matchedOnly: false).Length);
    }

    [Fact]
    public void LogonMarkerUsesEventUserAndSessionNotSystemSecurityIdentity()
    {
        var marker = StartupLogonReader.Parse("""
            <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
              <System><Provider Name="Microsoft-Windows-TerminalServices-LocalSessionManager"/>
                <EventID>21</EventID><TimeCreated SystemTime="2026-11-18T12:24:42Z"/>
                <Security UserID="S-1-5-18"/></System>
              <UserData><EventXML xmlns="Event_NS"><User>DOMAIN\Person</User><SessionID>1</SessionID></EventXML></UserData>
            </Event>
            """)!;
        Assert.Equal(@"DOMAIN\Person", marker.User);
        Assert.Equal(1, marker.SessionId);
        Assert.Equal(new DateTime(2026, 11, 18, 12, 24, 42, DateTimeKind.Utc), marker.TimeUtc);
        Assert.Null(StartupLogonReader.Select([marker], @"DOMAIN\Other", marker.TimeUtc.AddMinutes(-1), marker.TimeUtc.AddMinutes(1)).Marker);
        Assert.Equal(marker, StartupLogonReader.Select([marker], @"domain\person", marker.TimeUtc.AddMinutes(-1), marker.TimeUtc.AddMinutes(1)).Marker);
        Assert.Null(StartupLogonReader.Select([marker, marker with { SessionId = 2 }], @"DOMAIN\Person",
            marker.TimeUtc.AddMinutes(-1), marker.TimeUtc.AddMinutes(1)).Marker);
    }

    [Fact]
    public void KnownLogonIsRetainedEvenWithoutMatchedStartupLaunch()
    {
        var result = StartupCaptureAnalyzer.Analyze(
            new StartupCaptureTraceData { Events = [], DurationSeconds = 20 }, [], "capture",
            DateTime.UnixEpoch, DateTime.UnixEpoch.AddSeconds(20), "test", "sid", null, CancellationToken.None,
            new StartupLogonMarker(DateTime.UnixEpoch.AddSeconds(4), 1, @"DOMAIN\Person"));

        Assert.Equal(4, result.LogonOffsetSeconds);
        Assert.Equal(1, result.SessionId);
        Assert.Null(result.SettledAfterSeconds);
        Assert.DoesNotContain(result.Warnings, warning => warning.Contains("no matched startup launch", StringComparison.Ordinal));
    }

    [Fact]
    public void ProcessActivityKeepsCpuAndDiskInTheirObservedTimeBuckets()
    {
        var result = StartupCaptureAnalyzer.Analyze(
            new StartupCaptureTraceData
            {
                Events =
                [
                    ProcessStart(1, 0.1, @"C:\Apps\startup.exe"),
                    new() { Kind = StartupCaptureEventKind.Sample, OffsetSeconds = 1, ProcessId = 1 },
                    new() { Kind = StartupCaptureEventKind.DiskIoStart, OffsetSeconds = 5.1, ProcessId = 1, RequestId = 42 },
                    new() { Kind = StartupCaptureEventKind.DiskIo, OffsetSeconds = 5.2, ProcessId = 1,
                        RequestId = 42, TransferBytes = 4096, DiskNumber = 0, DiskServiceTimeMilliseconds = 5 },
                    new() { Kind = StartupCaptureEventKind.Sample, OffsetSeconds = 6, ProcessId = 1 },
                ],
                DurationSeconds = 10, ProcessorCount = 1, SamplingSourcePresent = true,
                SamplingIntervalMilliseconds = 10, DiskIoSourcePresent = true, DiskIoStartSourcePresent = true
            }, [], "capture", DateTime.UnixEpoch, DateTime.UnixEpoch.AddSeconds(10), "test");

        var observed = Assert.Single(result.Processes);
        Assert.Equal(1, observed.DiskRequests);
        Assert.Equal(5, observed.LongestDiskServiceMilliseconds);
        var activity = observed.Activity;
        Assert.Collection(activity,
            item => { Assert.Equal(0, item.OffsetSeconds); Assert.Equal(10, item.CpuMilliseconds); Assert.Equal(0, item.ReadBytes); },
            item => { Assert.Equal(5, item.OffsetSeconds); Assert.Equal(10, item.CpuMilliseconds); Assert.Equal(4096, item.ReadBytes); });
    }

    [Fact]
    public void ProcessActivityDoesNotInventEarlyCpuOrLostData()
    {
        var trace = new StartupCaptureTraceData
        {
            Events =
            [
                ProcessStart(1, 0.1, @"C:\Apps\startup.exe"),
                new() { Kind = StartupCaptureEventKind.DiskIoStart, OffsetSeconds = 1, ProcessId = 1, RequestId = 1 },
                new() { Kind = StartupCaptureEventKind.DiskIo, OffsetSeconds = 2, ProcessId = 1, RequestId = 1,
                    TransferBytes = 1024, DiskNumber = 0, DiskServiceTimeMilliseconds = 5 },
                new() { Kind = StartupCaptureEventKind.Sample, OffsetSeconds = 6, ProcessId = 1 }
            ],
            DurationSeconds = 10, ProcessorCount = 1, SamplingSourcePresent = true, SamplingIntervalMilliseconds = 10,
            SamplingIntervalValidFromSeconds = 2, DiskIoSourcePresent = true, DiskIoStartSourcePresent = true
        };
        var result = StartupCaptureAnalyzer.Analyze(trace, [], "capture", DateTime.UnixEpoch, DateTime.UnixEpoch.AddSeconds(10), "test");
        var activity = Assert.Single(result.Processes).Activity;
        Assert.Null(activity[0].CpuMilliseconds);
        Assert.Equal(1024, activity[0].ReadBytes);
        Assert.Equal(10, activity[1].CpuMilliseconds);
        var lost = StartupCaptureAnalyzer.Analyze(trace with { EventsLost = 1 }, [], "lost", DateTime.UnixEpoch, DateTime.UnixEpoch.AddSeconds(10), "test");
        Assert.All(Assert.Single(lost.Processes).Activity, item =>
        {
            Assert.Null(item.CpuMilliseconds);
            Assert.Null(item.ReadBytes);
            Assert.Null(item.WriteBytes);
        });
        Assert.Null(Assert.Single(lost.Processes).DiskRequests);
        Assert.Null(Assert.Single(lost.Processes).LongestDiskServiceMilliseconds);
    }

    [Fact]
    public void ArmedButNotYetRunningWprInstanceIsNotAStatusFailure()
    {
        Assert.False(StartupRecordingController.ParseRecordingStatus(
            unchecked((int)0xC5583000), "", "There are no trace profiles running."));
    }

    [Fact]
    public void OtherWprStatusFailuresRemainVisible()
    {
        var exception = Assert.Throws<IOException>(() =>
            StartupRecordingController.ParseRecordingStatus(5, "", "Access is denied."));
        Assert.Contains("Access is denied", exception.Message);
    }

    [Theory]
    [InlineData("WPR recording is in progress...", true)]
    [InlineData("WPR is recording", true)]
    [InlineData("WPR is not recording", false)]
    public void RecordingStatusRecognizesWindowsWprOutput(string output, bool recording)
    {
        Assert.Equal(recording, StartupRecordingController.IsRecordingOutput(output));
    }

    [Fact]
    public void IntervalMetadataDoesNotInvalidateProcessesLaunchedAfterIt()
    {
        var result = StartupCaptureAnalyzer.Analyze(
            new StartupCaptureTraceData
            {
                Events =
                [
                    ProcessStart(1, 0.01, @"C:\Apps\early.exe"),
                    new() { Kind = StartupCaptureEventKind.Sample, OffsetSeconds = 0.02, ProcessId = 1 },
                    ProcessStart(2, 0.1, @"C:\Apps\later.exe"),
                    new() { Kind = StartupCaptureEventKind.Sample, OffsetSeconds = 0.2, ProcessId = 2 }
                ],
                DurationSeconds = 1,
                ProcessorCount = 1,
                SamplingSourcePresent = true,
                SamplingIntervalMilliseconds = 10,
                SamplingIntervalValidFromSeconds = 0.05
            },
            [], "capture", DateTime.UnixEpoch, DateTime.UnixEpoch.AddSeconds(1), "test");

        Assert.Null(result.Processes.Single(process => process.ProcessId == 1).CpuMilliseconds);
        Assert.Equal(10, result.Processes.Single(process => process.ProcessId == 2).CpuMilliseconds);
    }

    [Fact]
    public void LimitingAnalysisToFiveMinutesPreservesMetricsInsideTheWindow()
    {
        var result = StartupCaptureAnalyzer.Analyze(
            new StartupCaptureTraceData
            {
                Events =
                [
                    ProcessStart(1, 0.1, @"C:\Apps\startup.exe"),
                    new() { Kind = StartupCaptureEventKind.Sample, OffsetSeconds = 0.2, ProcessId = 1 },
                    new() { Kind = StartupCaptureEventKind.DiskIoStart, OffsetSeconds = 0.3, ProcessId = 1, RequestId = 1 },
                    new() { Kind = StartupCaptureEventKind.DiskIo, OffsetSeconds = 0.4, ProcessId = 1, RequestId = 1, TransferBytes = 4096,
                        DiskNumber = 0, DiskServiceTimeMilliseconds = 5 },
                    new() { Kind = StartupCaptureEventKind.Sample, OffsetSeconds = 301, ProcessId = 1 }
                ],
                DurationSeconds = 600,
                ProcessorCount = 1,
                SamplingSourcePresent = true,
                SamplingIntervalMilliseconds = 10,
                DiskIoSourcePresent = true,
                DiskIoStartSourcePresent = true
            },
            [], "capture", DateTime.UnixEpoch, DateTime.UnixEpoch.AddSeconds(600), "test");

        var process = Assert.Single(result.Processes);
        Assert.Equal(300, result.DurationSeconds);
        Assert.Equal(10, process.CpuMilliseconds);
        Assert.Equal(4096, process.ReadBytes);
        Assert.False(result.Partial);
    }

    [Fact]
    public void ExtendedRecordingIncludesWorkAfterFiveMinutes()
    {
        var trace = new StartupCaptureTraceData
        {
            Events =
            [
                ProcessStart(1, 0.1, @"C:\Apps\startup.exe"),
                new() { Kind = StartupCaptureEventKind.Sample, OffsetSeconds = 301, ProcessId = 1 }
            ],
            DurationSeconds = 800, AnalysisLimitSeconds = 1200, ProcessorCount = 1,
            SamplingSourcePresent = true, SamplingIntervalMilliseconds = 10
        };
        var result = StartupCaptureAnalyzer.Analyze(trace, [], "capture", DateTime.UnixEpoch, DateTime.UnixEpoch.AddSeconds(800), "test");
        Assert.Equal(800, result.DurationSeconds);
        Assert.Equal(10, Assert.Single(result.Processes).CpuMilliseconds);
        Assert.Equal(300, Assert.Single(Assert.Single(result.Processes).Activity).OffsetSeconds);
    }

    [Fact]
    public void MissingProcessorSamplingDoesNotCrashOrInventMachineCpu()
    {
        var result = StartupCaptureAnalyzer.Analyze(
            new StartupCaptureTraceData
            {
                Events = [ProcessStart(1, 0.1, @"C:\Apps\startup.exe"),
                    new() { Kind = StartupCaptureEventKind.Sample, OffsetSeconds = 0.2, ProcessId = 1, ProcessorNumber = 0 }],
                DurationSeconds = 2, ProcessorCount = 2, SamplingSourcePresent = true, SamplingIntervalMilliseconds = 10
            }, [], "capture", DateTime.UnixEpoch, DateTime.UnixEpoch.AddSeconds(2), "test");
        Assert.All(result.Samples, sample => Assert.Null(sample.CpuPercent));
    }

    [Fact]
    public void TruncatedTraceDoesNotClaimCoverageThroughTheOriginalEnd()
    {
        var result = StartupCaptureAnalyzer.Analyze(
            new StartupCaptureTraceData
            {
                Events = [ProcessStart(1, 0.1, @"C:\Apps\startup.exe"),
                    new() { Kind = StartupCaptureEventKind.Sample, OffsetSeconds = 10, ProcessId = 1 }],
                DurationSeconds = 800, AnalysisLimitSeconds = 1200, Truncated = true
            }, [], "capture", DateTime.UnixEpoch, DateTime.UnixEpoch.AddSeconds(800), "test");
        Assert.Equal(10, result.DurationSeconds);
        Assert.True(result.Partial);
        Assert.Contains(result.Warnings, warning => warning.Contains("event-storage limit", StringComparison.Ordinal));
    }

    [Fact]
    public void EventStoreSortsAcrossChunksAndPreservesEvents()
    {
        var path = Path.GetTempPath();
        var identity = Guid.NewGuid().ToString();
        var first = new StartupCaptureTraceEvent
        {
            Kind = StartupCaptureEventKind.ProcessStart, OffsetSeconds = 2, ProcessId = 12, ParentProcessId = 3,
            SessionId = 1, Image = identity, CommandLine = "arg", UserSid = "S-1-5-18", PresentAtTraceStart = true
        };
        var second = new StartupCaptureTraceEvent
        {
            Kind = StartupCaptureEventKind.DiskIo, OffsetSeconds = 1, ProcessId = 12, RequestId = 5,
            TransferBytes = 4096, DiskNumber = 1, DiskServiceTimeMilliseconds = 2, IsWrite = true
        };
        var third = new StartupCaptureTraceEvent { Kind = StartupCaptureEventKind.ProcessEnd, OffsetSeconds = 2, ProcessId = 12 };
        using var store = new StartupEventStore(path, chunkSize: 1);
        store.Add(first);
        store.Add(second);
        store.Add(third);
        store.Complete();
        Assert.Equal(new[] { second, first, third }, store.ReadSorted(CancellationToken.None).ToArray());
    }

    [Fact]
    public void BootProfileKeepsKernelTraceSequentialWithoutSizeLimit()
    {
        using var stream = typeof(StartupRecordingController).Assembly
            .GetManifestResourceStream("ResponsivenessManager.Core.Startup.StartupBoot.wprp");
        Assert.NotNull(stream);
        var profile = System.Xml.Linq.XDocument.Load(stream);
        var collector = Assert.Single(profile.Descendants("SystemCollector"));
        var maximum = Assert.Single(collector.Elements("MaximumFileSize"));
        Assert.Equal("0", (string?)maximum.Attribute("Value"));
        Assert.Equal("Sequential", (string?)maximum.Attribute("FileMode"));
    }

    [Fact]
    public void LargeAnalysisReportCanBeSavedAndRead()
    {
        var directory = Directory.CreateTempSubdirectory("startup-report-");
        try
        {
            var path = Path.Combine(directory.FullName, "analysis.json");
            var report = new string('x', 51 * 1024 * 1024);
            StartupRecordingController.WriteJsonAtomically(path, report);
            Assert.Equal(report, StartupRecordingController.ReadJson<string>(path));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public void InterruptedCoordinatorAllowsRecoveryInsteadOfStayingRecording(int? taskState)
    {
        var status = StartupRecordingController.ActiveStatus("Recording", taskState, true, false);

        Assert.Equal("Failed", status.State);
        Assert.False(status.CanArm);
        Assert.True(status.CanCancel);
        Assert.Contains("stopped before finalizing", status.Detail);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public void QueuedOrRunningCoordinatorPreventsCompetingCancellation(int taskState)
    {
        var status = StartupRecordingController.ActiveStatus("Recording", taskState, true, false);

        Assert.Equal("Recording", status.State);
        Assert.False(status.CanArm);
        Assert.False(status.CanCancel);
    }

    [Fact]
    public void InterruptedCaptureCannotBeCanceledWithoutAdministratorAccess()
    {
        var status = StartupRecordingController.ActiveStatus("Recording", 3, false, false);

        Assert.Equal("Failed", status.State);
        Assert.False(status.CanCancel);
    }

    [Fact]
    public void PendingNextBootCaptureRemainsArmedAndCancelable()
    {
        var status = StartupRecordingController.ActiveStatus("Armed", 3, true, false);

        Assert.Equal("Armed", status.State);
        Assert.False(status.CanArm);
        Assert.True(status.CanCancel);
    }

    [Fact]
    public async Task CoordinatorIgnoresKernelTraceSizeButStopsBeforeAuxiliaryCap()
    {
        var directory = Directory.CreateTempSubdirectory("startup-size-");
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, "stop.ps1"),
                StartupRecordingController.BuildCoordinatorScript(directory.FullName, directory.FullName, new()
                {
                    Id = "owned", OwnerSid = "S-1-5-18", InstanceName = "owned", TaskName = "test",
                    TaskDescription = "test", State = "Armed", StartedUtc = DateTime.UnixEpoch
                }));
            const string script = """
                $ErrorActionPreference = 'Stop'
                $path = Join-Path (Get-Location) 'stop.ps1'
                $tokens = $null; $errors = $null
                $ast = [System.Management.Automation.Language.Parser]::ParseFile($path, [ref]$tokens, [ref]$errors)
                if ($errors) { throw ($errors | Out-String) }
                $check = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Get-TraceSizeStopReason' }, $false)
                . ([scriptblock]::Create($check.Extent.Text))
                function Write-Length([string]$name, [long]$length) {
                    $file = [IO.File]::Create((Join-Path (Get-Location) $name))
                    try { $file.SetLength($length) } finally { $file.Dispose() }
                }
                $kernel = 'WPR_initiated_owned_boottr_WPR System Collector.etl.001'
                Write-Length 'WPR_initiated_other_boottr_ResponsivenessManagerStartupEvents.etl' 64MB
                Write-Length $kernel 2MB
                if (Get-TraceSizeStopReason (Get-Location) 'owned_boottr') { throw 'Stopped for the kernel trace or another instance.' }
                Write-Length 'WPR_initiated_owned_boottr_ResponsivenessManagerStartupEvents.etl.001' (64MB - 1)
                if (Get-TraceSizeStopReason (Get-Location) 'owned_boottr') { throw 'Stopped below the auxiliary threshold.' }
                Write-Length 'WPR_initiated_owned_boottr_ResponsivenessManagerStartupEvents.etl' 64MB
                if ((Get-TraceSizeStopReason (Get-Location) 'owned_boottr') -notlike '*ResponsivenessManagerStartupEvents*') { throw 'Auxiliary ETL was missed.' }
                """;
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                Arguments = "-NoLogo -NoProfile -NonInteractive -EncodedCommand " +
                    Convert.ToBase64String(Encoding.Unicode.GetBytes(script)),
                WorkingDirectory = directory.FullName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            }) ?? throw new InvalidOperationException("Could not start PowerShell.");
            var error = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { if (!process.HasExited) process.Kill(); throw; }
            Assert.True(process.ExitCode == 0, await error);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void CanceledAnalysisDoesNotReturnAnEmptyCapture()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var exception = Assert.ThrowsAny<OperationCanceledException>(() => StartupCaptureAnalyzer.Analyze(
            new StartupCaptureTraceData { Events = [], DurationSeconds = 20 },
            [],
            "capture",
            DateTime.UnixEpoch,
            DateTime.UnixEpoch.AddSeconds(20),
            "test",
            userSid: null,
            boot: null,
            cancellationToken: cancellation.Token));

        Assert.Equal(cancellation.Token, exception.CancellationToken);
    }

    [Fact]
    public void MissingOrLostStreamsNeverProduceSettledEstimate()
    {
        var result = StartupCaptureAnalyzer.Analyze(
            new StartupCaptureTraceData
            {
                Events = [ProcessStart(10, 0.2, @"C:\Tools\startup.exe", @"C:\Tools\startup.exe", "S-1-5-21-1")],
                DurationSeconds = 20,
                ProcessorCount = 8,
                EventsLost = 1,
                SamplingSourcePresent = false,
                DiskIoSourcePresent = false
            },
            [new StartupEntry
            {
                Id = "entry",
                Name = "Startup",
                Source = "Run",
                Command = @"C:\Tools\startup.exe",
                Executable = @"C:\Tools\startup.exe",
                UserSid = "S-1-5-21-1",
                Enabled = true,
            }],
            "capture",
            DateTime.UnixEpoch,
            DateTime.UnixEpoch.AddSeconds(20),
            "test",
            "S-1-5-21-1");

        Assert.Null(result.SettledAfterSeconds);
        Assert.All(result.Samples, sample =>
        {
            Assert.Null(sample.CpuPercent);
            Assert.Null(sample.DiskActivePercent);
        });
        Assert.Contains(result.Warnings, warning => warning.Contains("events were lost", StringComparison.Ordinal));
        Assert.Contains(result.Processes, process => process.StartupEntryId == "entry");
        Assert.Contains(result.Warnings, warning => warning.StartsWith("Settled time unavailable: ETW events were lost", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Warnings, warning => warning.StartsWith("No ten consecutive", StringComparison.Ordinal));
    }

    [Fact]
    public void DiskActivityUnionsOverlappingIntervalsInsteadOfSummingThem()
    {
        var result = StartupCaptureAnalyzer.Analyze(
            new StartupCaptureTraceData
            {
                Events =
                [
                    DiskIo(0.8, 0.8),
                    DiskIo(0.9, 0.7)
                ],
                DurationSeconds = 1,
                ProcessorCount = 1,
                DiskIoSourcePresent = true
            },
            [],
            "capture",
            DateTime.UnixEpoch,
            DateTime.UnixEpoch.AddSeconds(1),
            "test");

        Assert.Equal(90, Assert.Single(result.Samples).DiskActivePercent!.Value, 6);
    }

    [Fact]
    public void ReusedPidProducesSeparateLifetimeObservations()
    {
        var events = new List<StartupCaptureTraceEvent>
        {
            ProcessStart(4, 0.1, "C:\\Apps\\first.exe")
        };
        events.AddRange(Samples(4, 0.105, 0.4));
        events.Add(new StartupCaptureTraceEvent { Kind = StartupCaptureEventKind.ProcessEnd, ProcessId = 4, OffsetSeconds = 0.4 });
        events.Add(ProcessStart(4, 0.6, "C:\\Apps\\second.exe"));
        events.AddRange(Samples(4, 0.605, 0.9));
        events.Add(new StartupCaptureTraceEvent { Kind = StartupCaptureEventKind.ProcessEnd, ProcessId = 4, OffsetSeconds = 0.9 });
        var result = StartupCaptureAnalyzer.Analyze(
            new StartupCaptureTraceData
            {
                Events = events.ToArray(),
                DurationSeconds = 1,
                ProcessorCount = 1,
                SamplingSourcePresent = true,
                SamplingIntervalMilliseconds = 10
            },
            [],
            "capture",
            DateTime.UnixEpoch,
            DateTime.UnixEpoch.AddSeconds(1),
            "test");

        var processes = result.Processes.OrderBy(process => process.LaunchSeconds).ToArray();
        Assert.Equal(2, processes.Length);
        Assert.NotEqual(processes[0].Id, processes[1].Id);
        Assert.Equal(0.4, processes[0].ExitSeconds!.Value, 6);
        Assert.Equal(0.9, processes[1].ExitSeconds!.Value, 6);
        Assert.Equal(300, processes[0].CpuMilliseconds!.Value, 3);
        Assert.Equal(300, processes[1].CpuMilliseconds!.Value, 3);
    }

    [Fact]
    public void MissingSamplingIntervalMetadataLeavesCpuUnknown()
    {
        var result = StartupCaptureAnalyzer.Analyze(
            new StartupCaptureTraceData
            {
                Events =
                [
                    new StartupCaptureTraceEvent
                    {
                        Kind = StartupCaptureEventKind.Sample,
                        OffsetSeconds = 0.5,
                        ProcessorNumber = 0
                    },
                    DiskIo(0.5, 0.02)
                ],
                DurationSeconds = 12,
                ProcessorCount = 1,
                SamplingSourcePresent = true,
                DiskIoSourcePresent = true
            },
            [],
            "capture",
            DateTime.UnixEpoch,
            DateTime.UnixEpoch.AddSeconds(12),
            "test");

        Assert.All(result.Samples, sample => Assert.Null(sample.CpuPercent));
        Assert.Null(result.SettledAfterSeconds);
        Assert.Contains(result.Warnings, warning => warning.Contains("interval metadata is absent", StringComparison.Ordinal));
    }

    [Fact]
    public void SystemWideSampleGapsLeaveCpuSecondsUnknownButIdleProcessorsDoNot()
    {
        var events = Enumerable.Range(0, 120)
            .Where(index => index is < 30 or >= 90)
            .Select(index => new StartupCaptureTraceEvent
            {
                Kind = StartupCaptureEventKind.Sample,
                OffsetSeconds = index * 0.1 + 0.005,
                ProcessorNumber = 0
            })
            .ToArray();
        var result = StartupCaptureAnalyzer.Analyze(
            new StartupCaptureTraceData
            {
                Events = events,
                DurationSeconds = 12,
                ProcessorCount = 4,
                SamplingSourcePresent = true,
                SamplingIntervalMilliseconds = 10
            },
            [],
            "capture",
            DateTime.UnixEpoch,
            DateTime.UnixEpoch.AddSeconds(12),
            "test");

        Assert.All(result.Samples.Where(sample => sample.OffsetSeconds is > 3 and < 9), sample => Assert.Null(sample.CpuPercent));
        Assert.All(result.Samples.Where(sample => sample.OffsetSeconds is < 2 or (> 10 and < 11)), sample => Assert.Equal(0, sample.CpuPercent));
        Assert.Contains(result.Warnings, warning => warning.Contains("gaps in the system-wide sample stream", StringComparison.Ordinal));
    }

    [Fact]
    public void SettlingRequiresMatchedLaunchAndLateLaunchResetsQuietWindow()
    {
        const string sid = "S-1-5-21-1-2-3-1001";
        const string executable = @"C:\Apps\startup.exe";
        var events = Enumerable.Range(0, 3_500)
            .Select(index => new StartupCaptureTraceEvent
            {
                Kind = StartupCaptureEventKind.Sample,
                OffsetSeconds = index * 0.01 + 0.005,
                ProcessorNumber = 0,
                ProcessId = 0
            })
            .Concat(
            [
                ProcessStart(10, 0.2, executable, $"\"{executable}\" --boot", sid),
                ProcessStart(11, 18.2, executable, $"\"{executable}\" --boot", sid),
                DiskIo(0.55, 0.02),
                DiskIo(18.55, 0.02)
            ])
            .ToArray();
        var entry = new StartupEntry
        {
            Id = "entry",
            Name = "Startup",
            Source = "Run",
            Command = $"\"{executable}\" --boot",
            Executable = executable,
            Arguments = "--boot",
            UserSid = sid,
            Enabled = null
        };

        var result = StartupCaptureAnalyzer.Analyze(
            new StartupCaptureTraceData
            {
                Events = events,
                DurationSeconds = 35,
                ProcessorCount = 1,
                SamplingSourcePresent = true,
                SamplingIntervalMilliseconds = 10,
                DiskIoSourcePresent = true
            },
            [entry],
            "capture",
            DateTime.UnixEpoch,
            DateTime.UnixEpoch.AddSeconds(35),
            "test",
            sid);

        Assert.Equal(2, result.Processes.Count(process => process.StartupEntryId == entry.Id));
        Assert.Equal("Trace start; logon marker unavailable", result.TimingOrigin);
        Assert.Equal(29, result.SettledAfterSeconds);

        var noTargetUserLaunch = StartupCaptureAnalyzer.Analyze(
            new StartupCaptureTraceData
            {
                Events = events.Select(item => item with { SessionId = 0 }).ToArray(),
                DurationSeconds = 35,
                ProcessorCount = 1,
                SamplingSourcePresent = true,
                SamplingIntervalMilliseconds = 10,
                DiskIoSourcePresent = true
            },
            [entry], "system-only", DateTime.UnixEpoch, DateTime.UnixEpoch.AddSeconds(35), "test", sid);
        Assert.Null(noTargetUserLaunch.SettledAfterSeconds);
    }

    [Fact]
    public void BootPhasesFollowProcessStartsAndWinlogonMarkers()
    {
        var trace = new StartupCaptureTraceData
        {
            Events =
            [
                ProcessStart(10, 1, @"C:\Windows\System32\smss.exe"),
                ProcessStart(20, 3, @"C:\Windows\System32\winlogon.exe"),
                Marker("Winlogon", 805, 3.5, "SessionEnv"),
                Marker("Winlogon", 806, 4.25, "SessionEnv"),
                Marker("Winlogon", 203, 5),
                Marker("Winlogon", 204, 8),
                ProcessStart(30, 9, @"C:\Windows\explorer.exe"),
                .. Samples(30, 9, 10),
                Marker("Shell-Core", 27231, 11, processId: 30)
            ],
            DurationSeconds = 15, ProcessorCount = 1, SamplingSourcePresent = true, SamplingIntervalMilliseconds = 10
        };

        var result = StartupCaptureAnalyzer.Analyze(trace, [], "capture", DateTime.UnixEpoch, DateTime.UnixEpoch.AddSeconds(15), "test");

        Assert.Equal(["kernel", "session", "winlogon", "credentials", "logon", "explorer", "post"], result.BootPhases.Select(phase => phase.Key));
        Assert.Equal([0d, 1, 3, 5, 8, 9, 11], result.BootPhases.Select(phase => phase.StartSeconds));
        Assert.True(result.BootPhases.Single(phase => phase.Key == "credentials").UserWait);
        var step = Assert.Single(result.BootPhases.Single(phase => phase.Key == "winlogon").Steps, item => item.Name.Contains("SessionEnv"));
        Assert.Equal(0.75, step.EndSeconds - step.StartSeconds, 3);
        var explorer = result.BootPhases.Single(phase => phase.Key == "explorer");
        var top = Assert.Single(explorer.TopProcesses);
        Assert.Equal("explorer.exe", top.Name);
        Assert.InRange(top.CpuMilliseconds!.Value, 990, 1010);
        Assert.Equal("Capture end", result.BootPhases[^1].EndEvidence);
    }

    [Fact]
    public void BootPhasesAreEmptyWithoutSessionManagerStart()
    {
        var result = StartupCaptureAnalyzer.Analyze(new StartupCaptureTraceData
        {
            Events = [ProcessStart(30, 1, @"C:\Windows\explorer.exe")],
            DurationSeconds = 5
        }, [], "capture", DateTime.UnixEpoch, DateTime.UnixEpoch.AddSeconds(5), "test");

        Assert.Empty(result.BootPhases);
    }

    [Fact]
    public void BootPhasesIgnoreOtherSessionsChildSessionManagersAndExplorerRestarts()
    {
        var trace = new StartupCaptureTraceData
        {
            Events =
            [
                ProcessStart(10, 1, @"C:\Windows\System32\smss.exe"),
                ProcessStart(11, 1.5, @"C:\Windows\System32\smss.exe"),
                ProcessStart(20, 3, @"C:\Windows\System32\winlogon.exe"),
                ProcessStart(21, 3.2, @"C:\Windows\System32\winlogon.exe") with { SessionId = 2 },
                Marker("Winlogon", 203, 4, processId: 21),
                Marker("Winlogon", 203, 5),
                ProcessStart(31, 7.5, @"C:\Windows\explorer.exe") with { SessionId = 2 },
                ProcessStart(30, 8, @"C:\Windows\explorer.exe"),
                ProcessStart(32, 9, @"C:\Windows\explorer.exe")
            ],
            DurationSeconds = 12
        };

        var result = StartupCaptureAnalyzer.Analyze(trace, [], "capture", DateTime.UnixEpoch, DateTime.UnixEpoch.AddSeconds(12), "test",
            null, null, CancellationToken.None, new StartupLogonMarker(DateTime.UnixEpoch.AddSeconds(7), 1, @"DOMAIN\Person"));

        Assert.Equal(["kernel", "session", "winlogon", "credentials", "logon", "explorer"], result.BootPhases.Select(phase => phase.Key));
        Assert.Equal([0d, 1, 3, 5, 7, 8], result.BootPhases.Select(phase => phase.StartSeconds));
        Assert.Contains("event 21", result.BootPhases.Single(phase => phase.Key == "logon").StartEvidence);
        Assert.True(result.BootPhases[^1].OpenEnded);
    }

    [Fact]
    public void BootPhasesIgnoreSignInTimeThatPrecedesWinlogon()
    {
        var trace = new StartupCaptureTraceData
        {
            Events =
            [
                ProcessStart(10, 1, @"C:\Windows\System32\smss.exe"),
                ProcessStart(20, 3, @"C:\Windows\System32\winlogon.exe"),
                ProcessStart(30, 8, @"C:\Windows\explorer.exe")
            ],
            DurationSeconds = 12
        };

        var result = StartupCaptureAnalyzer.Analyze(trace, [], "capture", DateTime.UnixEpoch, DateTime.UnixEpoch.AddSeconds(12), "test",
            null, null, CancellationToken.None, new StartupLogonMarker(DateTime.UnixEpoch.AddSeconds(2), 1, @"DOMAIN\Person"));

        Assert.Equal(["kernel", "session", "winlogon", "explorer"], result.BootPhases.Select(phase => phase.Key));
        Assert.Contains(result.Warnings, warning => warning.Contains("preceded the recorded sign-in screen", StringComparison.Ordinal));
    }

    [Fact]
    public void LastBootPhaseEndsAtWindowsBootReportWhenCpuIsUnknown()
    {
        var trace = new StartupCaptureTraceData
        {
            Events =
            [
                ProcessStart(10, 1, @"C:\Windows\System32\smss.exe"),
                ProcessStart(20, 3, @"C:\Windows\System32\winlogon.exe"),
                ProcessStart(30, 8, @"C:\Windows\explorer.exe")
            ],
            DurationSeconds = 20
        };
        var boot = new StartupBootRecord
        {
            Id = "boot", ReportedUtc = DateTime.UnixEpoch.AddSeconds(30), BootStartUtc = DateTime.UnixEpoch,
            MainPathMilliseconds = 7000, SignInWaitMilliseconds = 1000, PostBootMilliseconds = 4000
        };

        var result = StartupCaptureAnalyzer.Analyze(trace, [], "capture", DateTime.UnixEpoch, DateTime.UnixEpoch.AddSeconds(20), "test",
            null, boot);

        var last = result.BootPhases[^1];
        Assert.Equal("explorer", last.Key);
        Assert.Equal(12, last.EndSeconds, 3);
        Assert.Contains("event 100", last.EndEvidence);
        Assert.False(last.OpenEnded);
        Assert.Null(last.CpuPercent);
    }

    [Fact]
    public void BootStepsPairByCorrelationAndLeaveAmbiguousStopsUnmatched()
    {
        var trace = new StartupCaptureTraceData
        {
            Events =
            [
                ProcessStart(10, 1, @"C:\Windows\System32\smss.exe"),
                Marker("Task Scheduler", 100, 2, "TaskA", correlation: "a"),
                Marker("Task Scheduler", 100, 2.5, "TaskB", correlation: "b"),
                Marker("Task Scheduler", 102, 3, correlation: "b"),
                Marker("Task Scheduler", 102, 4, correlation: "a"),
                Marker("Plug and Play", 212, 5, "x.sys"),
                Marker("Plug and Play", 212, 5.5, "y.sys"),
                Marker("Plug and Play", 213, 6)
            ],
            DurationSeconds = 10
        };

        var result = StartupCaptureAnalyzer.Analyze(trace, [], "capture", DateTime.UnixEpoch, DateTime.UnixEpoch.AddSeconds(10), "test");

        var steps = result.BootPhases.Single(phase => phase.Key == "session").Steps;
        Assert.Equal(2, steps.Single(step => step.Name == "Task: TaskA").EndSeconds - 2, 3);
        Assert.Equal(0.5, steps.Single(step => step.Name == "Task: TaskB").EndSeconds - 2.5, 3);
        Assert.DoesNotContain(steps, step => step.Source == "Plug and Play");
        Assert.Contains(result.Warnings, warning => warning.Contains("no unambiguous start/stop partner", StringComparison.Ordinal));
    }

    [Fact]
    public void BootPhasesKeepAllRecordedStepsAndDistinguishDriverMappingsFromInitialization()
    {
        var pnp = Guid.Parse("9c205a39-1250-487d-abd7-e831c6290539");
        Assert.True(StartupBootPhaseTracker.IsMarker(pnp, 220));
        Assert.True(StartupBootPhaseTracker.IsMarker(pnp, 222));
        Assert.False(StartupBootPhaseTracker.IsMarker(pnp, 221));

        var trace = new StartupCaptureTraceData
        {
            Events =
            [
                new() { Kind = StartupCaptureEventKind.ImageLoad, OffsetSeconds = 0.1, ProcessId = 4,
                    Image = @"C:\Windows\System32\drivers\rundown.sys", PresentAtTraceStart = true },
                new() { Kind = StartupCaptureEventKind.ImageLoad, OffsetSeconds = 0.2, ProcessId = 4,
                    Image = @"C:\Windows\System32\drivers\loaded.sys" },
                new() { Kind = StartupCaptureEventKind.ImageLoad, OffsetSeconds = 0.3, ProcessId = 40,
                    Image = @"C:\Windows\System32\drivers\not-kernel.sys" },
                .. Enumerable.Range(0, 12).SelectMany(index => new[]
                {
                    Marker("Plug and Play", 220, 0.4 + index / 100d, $"driver{index}.sys"),
                    Marker("Plug and Play", 222, 0.405 + index / 100d, $"driver{index}.sys")
                }),
                Marker("Plug and Play", 212, 0.7, "start.sys"),
                Marker("Plug and Play", 213, 0.8, "wrong.sys"),
                ProcessStart(10, 1, @"C:\Windows\System32\smss.exe")
            ],
            DurationSeconds = 2
        };

        var result = StartupCaptureAnalyzer.Analyze(trace, [], "capture", DateTime.UnixEpoch, DateTime.UnixEpoch.AddSeconds(2), "test");
        var steps = result.BootPhases.Single(phase => phase.Key == "kernel").Steps;
        var mapping = Assert.Single(steps, step => step.Source == "Kernel image loader");
        Assert.Equal("Driver image mapped: loaded.sys", mapping.Name);
        Assert.Equal(0.2, mapping.StartSeconds);
        Assert.Equal(mapping.StartSeconds, mapping.EndSeconds);
        Assert.Equal(13, steps.Length);
        Assert.All(steps.Skip(1), step => Assert.Equal(0.005, step.EndSeconds - step.StartSeconds, 6));
    }

    [Fact]
    public void ExplorerRunKeyKeepsTheReportedChildPidNotTheEmitterPid()
    {
        var trace = new StartupCaptureTraceData
        {
            Events =
            [
                ProcessStart(10, 1, @"C:\Windows\System32\smss.exe"),
                Marker("Shell-Core", 9707, 2, "example.exe", processId: 20),
                Marker("Shell-Core", 9708, 2.01, "example.exe", processId: 20) with { RelatedProcessId = 42 },
                Marker("Shell-Core", 9711, 2.1, "folder.exe", processId: 20),
                Marker("Shell-Core", 9712, 2.11, "folder.exe", processId: 20)
            ],
            DurationSeconds = 3
        };
        var result = StartupCaptureAnalyzer.Analyze(trace, [], "capture", DateTime.UnixEpoch, DateTime.UnixEpoch.AddSeconds(3), "test");
        var steps = result.BootPhases.SelectMany(phase => phase.Steps).ToArray();
        Assert.Equal(42, Assert.Single(steps, step => step.Name == "Run key launch: example.exe").ReportedLaunchPid);
        Assert.Null(Assert.Single(steps, step => step.Name == "Startup folder launch: folder.exe").ReportedLaunchPid);
    }

    [Fact]
    public void PhaseZoomRanksClippedSpansAndKeepsOriginalTimingForInspection()
    {
        var trace = new StartupCaptureTraceData
        {
            Events =
            [
                Marker("Shell-Core", 9711, 0.2, "folder.exe"),
                Marker("Plug and Play", 212, 0.4, "driver.sys"),
                Marker("Plug and Play", 213, 0.5, "driver.sys"),
                ProcessStart(10, 1, @"C:\Windows\System32\smss.exe"),
                new() { Kind = StartupCaptureEventKind.ImageLoad, OffsetSeconds = 1, ProcessId = 4,
                    Image = @"C:\Windows\System32\drivers\driver.sys" },
                Marker("Shell-Core", 9712, 1.2, "folder.exe")
            ],
            DurationSeconds = 3
        };
        var result = StartupCaptureAnalyzer.Analyze(trace, [], "capture", DateTime.UnixEpoch, DateTime.UnixEpoch.AddSeconds(3), "test");
        var early = result.BootPhases.Single(phase => phase.Key == "kernel").Steps;
        var late = result.BootPhases.Single(phase => phase.Key == "session").Steps;
        var firstSpan = StartupTimeline.LongestPhaseSteps(early, 1).Single();
        var secondSpan = StartupTimeline.LongestPhaseSteps(late, 5).Single();

        Assert.True(firstSpan.IsExplorerLaunch);
        Assert.True(secondSpan.IsExplorerLaunch);
        Assert.Null(secondSpan.ReportedLaunchPid);
        Assert.Equal((0.2, 1d), (firstSpan.StartSeconds, firstSpan.EndSeconds));
        Assert.Equal((1d, 1.2), (secondSpan.StartSeconds, secondSpan.EndSeconds));
        Assert.Equal(1.2, firstSpan.OriginalEndSeconds);
        Assert.Equal(0.2, secondSpan.OriginalStartSeconds);
        Assert.DoesNotContain(early, step => step.IsDriverMapping);
        Assert.Single(late, step => step.IsDriverMapping);
    }

    [Fact]
    public void BootStepsBoundOpenMarkers()
    {
        var trace = new StartupCaptureTraceData
        {
            Events =
            [
                ProcessStart(10, 1, @"C:\Windows\System32\smss.exe"),
                .. Enumerable.Range(0, 5000).Select(index => Marker("Plug and Play", 212, 2 + index / 10000d, $"d{index}.sys"))
            ],
            DurationSeconds = 5
        };

        var result = StartupCaptureAnalyzer.Analyze(trace, [], "capture", DateTime.UnixEpoch, DateTime.UnixEpoch.AddSeconds(5), "test");

        Assert.Contains(result.Warnings, warning => warning.Contains("storage bound", StringComparison.Ordinal));
    }

    private static StartupCaptureTraceEvent Marker(string source, int id, double offset, string name = "", int processId = 20,
        string correlation = "", int threadId = 0) =>
        new()
        {
            Kind = StartupCaptureEventKind.BootMarker, Image = source, State = id, Name = name, OffsetSeconds = offset,
            ProcessId = processId, Correlation = correlation, ThreadId = threadId
        };

    private static StartupCaptureTraceEvent ProcessStart(
        int processId,
        double offset,
        string image,
        string? commandLine = null,
        string? userSid = null) =>
        new()
        {
            Kind = StartupCaptureEventKind.ProcessStart,
            ProcessId = processId,
            ParentProcessId = 1,
            SessionId = 1,
            OffsetSeconds = offset,
            Image = image,
            ImageFileHint = Path.GetFileName(image),
            CommandLine = commandLine ?? image,
            UserSid = userSid
        };

    private static StartupCaptureTraceEvent DiskIo(double end, double serviceMilliseconds) =>
        new()
        {
            Kind = StartupCaptureEventKind.DiskIo,
            OffsetSeconds = end,
            DiskNumber = 0,
            DiskServiceTimeMilliseconds = serviceMilliseconds * 1_000,
            TransferBytes = 4_096
        };

    private static IEnumerable<StartupCaptureTraceEvent> Samples(int processId, double start, double end)
    {
        for (var offset = start; offset < end; offset += 0.01)
        {
            yield return new StartupCaptureTraceEvent
            {
                Kind = StartupCaptureEventKind.Sample,
                OffsetSeconds = offset,
                ProcessId = processId,
                ThreadId = 123,
                ProcessorNumber = 0
            };
        }
    }
}
