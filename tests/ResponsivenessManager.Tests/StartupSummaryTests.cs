using ResponsivenessManager.Core.Startup;
using ResponsivenessManager.Services;

namespace ResponsivenessManager.Tests;

public sealed class StartupSummaryTests
{
    [Fact]
    public void MatchedAppsGroupProcessesWithoutInventingMissingMetrics()
    {
        var capture = new StartupCaptureResult
        {
            Id = "capture", DurationSeconds = 20,
            Inventory =
            [
                new StartupEntry { Id = "app", Name = "Example", Source = "Registry", Command = "example.exe" },
                new StartupEntry { Id = "service:one", Name = "Service", Source = "Service", Command = "service.exe" }
            ],
            Processes =
            [
                new() { Id = "1", Image = "one.exe", StartupEntryId = "app", LaunchSeconds = 2,
                    CpuMilliseconds = 20, ReadBytes = 100, WriteBytes = 30,
                    Activity = [new(0, 10, 40, 10), new(10, 10, 60, 20)],
                    Memory = [new(1, null, null, 100), new(12, null, null, 500)] },
                new() { Id = "2", Image = "two.exe", StartupEntryId = "app", PresentAtTraceStart = true,
                    CpuMilliseconds = null, ReadBytes = 200, WriteBytes = 40,
                    Activity = [new(0, null, 70, 30)],
                    Memory = [new(2, null, null, 300)] },
                new() { Id = "3", Image = "service.exe", StartupEntryId = "service:one" },
                new() { Id = "4", Image = "unmatched.exe" }
            ]
        };
        var full = Assert.Single(StartupAppGrouping.Build(capture, capture.Processes, null));
        Assert.Equal("Example", full.Group.Name);
        Assert.Equal(2, full.Group.Processes.Length);
        Assert.Equal(2, full.FirstLaunch);
        Assert.Null(full.CpuMilliseconds);
        Assert.Equal(300, full.ReadBytes);
        Assert.Equal(70, full.WriteBytes);
        Assert.Equal(500, full.LargestSampledPrivateBytes);

        var interval = Assert.Single(StartupAppGrouping.Build(capture, capture.Processes, new StartupTimeRange(0, 5)));
        Assert.Null(interval.CpuMilliseconds);
        Assert.Equal(110, interval.ReadBytes);
        Assert.Equal(40, interval.WriteBytes);
        Assert.Equal(300, interval.LargestSampledPrivateBytes);
        Assert.Empty(StartupAppGrouping.Build(capture, [], null));
    }

    [Fact]
    public void GroupedAppsDoNotInventLaunchesOrOverflowDiskTotals()
    {
        var capture = new StartupCaptureResult
        {
            Id = "capture",
            Processes =
            [
                new() { Id = "one", StartupEntryId = "app", PresentAtTraceStart = true,
                    ReadBytes = long.MaxValue, WriteBytes = 1 },
                new() { Id = "two", StartupEntryId = "app", LaunchSeconds = double.NaN,
                    ReadBytes = 1, WriteBytes = null }
            ]
        };
        var app = Assert.Single(StartupAppGrouping.Build(capture, capture.Processes, null));
        Assert.Null(app.FirstLaunch);
        Assert.Equal(long.MaxValue, app.ReadBytes);
        Assert.Null(app.WriteBytes);
        Assert.Null(app.LargestSampledPrivateBytes);
    }

    [Fact]
    public void OverviewRecordingUsesObservedEvidenceAndSampledMemory()
    {
        var capture = new StartupCaptureResult
        {
            Id = "capture",
            Inventory = [new StartupEntry { Id = "service:one", Name = "Service", Source = "Service", Command = "service.exe" }],
            Processes =
            [
                new() { Id = "1", ProcessId = 1, Image = "first.exe", StartupEntryId = "app",
                    Memory = [new(0, null, null, 100), new(5, null, null, 300)] },
                new() { Id = "2", ProcessId = 2, Image = "second.exe", PresentAtTraceStart = true,
                    StartupEntryId = "service:one", Memory = [new(0, null, null, 200)] },
                new() { Id = "3", ProcessId = 3, Image = "unknown.exe", StartupEntryId = "app",
                    Memory = [new(0, null, null, null)] },
                new() { Id = "4", ProcessId = 4, Image = "invalid.exe", LaunchSeconds = double.NaN,
                    Memory = [new(0, null, null, -1)] }
            ]
        };
        var overview = StartupOverviewRecording.Create(capture)!;
        Assert.Equal(4, overview.ProcessCount);
        Assert.Equal(2, overview.ObservedLaunches);
        Assert.Equal(2, overview.MatchedProcesses);
        Assert.Equal(1, overview.MatchedEntries);
        Assert.Equal(new long[] { 300, 200 }, overview.LargestMemorySamples.Select(item => item.SampledPrivateBytes));
        Assert.Equal(new[] { "1", "2" }, overview.LargestMemorySamples.Select(item => item.Process.Id));
        Assert.Null(StartupOverviewRecording.Create(null));
        Assert.Empty(StartupOverviewRecording.Create(new StartupCaptureResult { Id = "empty" })!.LargestMemorySamples);
    }

    [Fact]
    public void ActivityChartsOnlyShowObservedLaunchesAndSampledMemory()
    {
        var group = new StartupActivityGroup("app", "App",
        [
            new() { Id = "one", LaunchSeconds = 2,
                Memory = [new(1, null, null, 100), new(6, null, null, 200), new(double.NaN, null, null, 900)] },
            new() { Id = "two", LaunchSeconds = 3, PresentAtTraceStart = true,
                Memory = [new(2, null, null, 150), new(7, null, null, null)] },
            new() { Id = "three", LaunchSeconds = 5.2 }
        ], [new(0, 10, 1024, null)], 10, 1024, null);

        Assert.Equal(new[] { (0d, (double?)1), (5d, (double?)1) },
            StartupActivityChart.Points(group, StartupActivityMetric.Launch));
        Assert.Equal(new[] { (0d, (double?)150), (5d, (double?)200) },
            StartupActivityChart.Points(group, StartupActivityMetric.PrivateMemory));
        Assert.Equal(new[] { (0d, (double?)1024) }, StartupActivityChart.Points(group, StartupActivityMetric.Read));
        Assert.Equal(new[] { (0d, (double?)null) }, StartupActivityChart.Points(group, StartupActivityMetric.Write));
    }

    [Fact]
    public void AppViewAndCoverageReflectAvailableEvidence()
    {
        var boot = new StartupBootRecord { Id = "boot", ReportedUtc = DateTime.UtcNow,
            Diagnostics = [new(DateTime.UtcNow, "1", 101, "Application", "app.exe", "App", null, null, null, null)] };
        var capture = new StartupCaptureResult { Id = "capture", EvidenceTruncated = true };
        Assert.Equal(StartupAppScope.Observed, StartupSummary.InitialAppScope(boot, capture));
        Assert.Equal(StartupAppScope.WindowsFlagged, StartupSummary.InitialAppScope(boot, null));
        Assert.Equal(StartupAppScope.Current, StartupSummary.InitialAppScope(boot with { Diagnostics = [] }, null));
        Assert.Equal("Incomplete recording", StartupSummary.CoverageLabel(capture));
        Assert.Equal("Windows history only", StartupSummary.CoverageLabel(null));
    }

    [Fact]
    public void OverviewComparesOnlyEarlierSameTypeWithValidWindowsTimes()
    {
        var now = DateTime.UtcNow;
        var selected = new StartupBootRecord { Id = "current", ReportedUtc = now, BootKind = "Full boot", BootMilliseconds = 12000 };
        var history = new[]
        {
            selected,
            selected with { Id = "first", ReportedUtc = now.AddMinutes(-1), BootMilliseconds = 8000 },
            selected with { Id = "second", ReportedUtc = now.AddMinutes(-2), BootMilliseconds = 10000 },
            selected with { Id = "invalid", ReportedUtc = now.AddMinutes(-3), BootMilliseconds = double.NaN },
            selected with { Id = "fast", ReportedUtc = now.AddMinutes(-4), BootKind = "Fast Startup", BootMilliseconds = 1000 },
            selected with { Id = "later", ReportedUtc = now.AddMinutes(1), BootMilliseconds = 2000 },
        };
        Assert.Contains("3.0 seconds longer", StartupHistoryPresentation.OverviewComparison(selected, history));
        Assert.Contains("2 earlier", StartupHistoryPresentation.OverviewComparison(selected, history));
        Assert.Equal(new[] { "first", "second", "invalid" },
            StartupHistoryPresentation.EarlierComparable(selected, history).Select(boot => boot.Id));
        Assert.Empty(StartupHistoryPresentation.EarlierComparable(selected with { BootKind = "Unknown" }, history));
    }

    [Fact]
    public void ComparisonDoesNotTreatMissingTimingAsZero()
    {
        var boot = new StartupBootRecord { Id = "one", ReportedUtc = DateTime.UtcNow, BootMilliseconds = 1000 };
        Assert.Contains("unavailable", StartupHistoryPresentation.Difference(boot, boot with { BootMilliseconds = null }));
        Assert.Contains("2.0 seconds longer", StartupHistoryPresentation.Difference(boot with { BootMilliseconds = 3000 }, boot));
        Assert.Contains("same", StartupHistoryPresentation.Difference(boot, boot));
    }

    [Fact]
    public void ComparisonBarsUseOneScaleAndKeepUnknownValuesUnknown()
    {
        Assert.Equal(new double?[] { 1, 0.5, 0, null, null, null },
            StartupHistoryPresentation.BarFractions(1000, 500, 0, null, double.NaN, -1));
        Assert.Equal(new double?[] { 0, null }, StartupHistoryPresentation.BarFractions(0, null));
    }

    [Fact]
    public void MissingHistoryDoesNotImplyAHealthyStartup()
    {
        var summary = StartupSummary.Create(null, null, true);
        Assert.Equal("Unavailable", summary.Time);
        Assert.Contains("did not provide", summary.Findings);
        Assert.Contains("unavailable", summary.Coverage);
        Assert.DoesNotContain("Windows history only", summary.Coverage);
    }

    [Fact]
    public void HistoricalReportExplainsTimeAndUncertainty()
    {
        var boot = new StartupBootRecord { Id = "boot", ReportedUtc = DateTime.UtcNow, BootMilliseconds = 12400 };
        var summary = StartupSummary.Create(boot, null, false);
        Assert.Equal("12.4 seconds", summary.Time);
        Assert.Contains("not the time", summary.TimeExplanation);
        Assert.Contains("does not rule out", summary.Findings);
        Assert.Contains("Record the next startup", summary.Coverage);
    }

    [Fact]
    public void FlaggedItemAndIncompleteEvidenceArePresentedWithoutAssertingCause()
    {
        var boot = new StartupBootRecord
        {
            Id = "boot", ReportedUtc = DateTime.UtcNow,
            Diagnostics = [new(DateTime.UtcNow, "1", 101, "Application", "app.exe", "Example app",
                null, null, 1200, 400)]
        };
        var capture = new StartupCaptureResult { Id = "capture", EventsLost = 1 };
        var summary = StartupSummary.Create(boot, capture, false);
        Assert.Contains("Example app", summary.Findings);
        Assert.Contains("do not prove", summary.Findings);
        Assert.Contains("incomplete", summary.Coverage);
    }

    [Fact]
    public void TruncatedRecordingAndWarningsAreNotPresentedAsComplete()
    {
        var capture = new StartupCaptureResult { Id = "capture", EvidenceTruncated = true, Warnings = ["limited"] };
        var summary = StartupSummary.Create(null, capture, false);
        Assert.Contains("incomplete", summary.Coverage);
        Assert.Contains("additional limitations", summary.Coverage);
        Assert.Contains("Apps may still have run", summary.Observed);
    }

    [Fact]
    public void RecordedMatchesAreNotDescribedAsCauses()
    {
        var capture = new StartupCaptureResult
        {
            Id = "capture",
            Inventory = [new StartupEntry { Id = "service:one", Name = "Service", Source = "Service", Command = "service.exe" }],
            Processes =
            [
                new StartupProcessObservation { Id = "1", StartupEntryId = "entry" },
                new StartupProcessObservation { Id = "2", StartupEntryId = "service:one" }
            ]
        };
        var summary = StartupSummary.Create(null, capture, false);
        Assert.Contains("1 process", summary.Observed);
        Assert.Contains("does not prove a delay", summary.Observed);
        Assert.Equal("", StartupSummary.Create(null, null, false).Observed);
    }

    [Fact]
    public void RecordedTimelinePreservesWaitAndOpenEndedEvidence()
    {
        var capture = new StartupCaptureResult
        {
            Id = "capture",
            BootPhases =
            [
                new() { Key = "kernel", Name = "Starting Windows", StartSeconds = 0, EndSeconds = 2 },
                new() { Key = "credentials", Name = "Waiting for sign-in", StartSeconds = 2, EndSeconds = 12, UserWait = true },
                new() { Key = "explorer", Name = "Starting desktop", StartSeconds = 12, EndSeconds = 15, OpenEnded = true }
            ]
        };
        var timeline = StartupOverviewTimeline.Create(null, capture);
        Assert.Equal(3, timeline.Stages.Length);
        Assert.Equal(10, timeline.Stages[1].Seconds);
        Assert.Contains("not a Windows delay", timeline.Stages[1].Note);
        Assert.StartsWith("At least", timeline.Stages[2].Duration);
        Assert.Contains("ended", timeline.Stages[2].Note);
    }

    [Fact]
    public void InvalidRecordedIntervalsAreNotDrawnAsContinuous()
    {
        var capture = new StartupCaptureResult
        {
            Id = "capture",
            BootPhases = [new() { Key = "kernel", Name = "Starting", StartSeconds = 1, EndSeconds = 2 }]
        };
        Assert.Empty(StartupOverviewTimeline.Create(null, capture).Stages);
    }

    [Fact]
    public void HistoricalTimelineRequiresConsistentWindowsDurations()
    {
        var boot = new StartupBootRecord { Id = "boot", ReportedUtc = DateTime.UtcNow,
            MainPathMilliseconds = 2000, PostBootMilliseconds = 3000, BootMilliseconds = 5000 };
        var timeline = StartupOverviewTimeline.Create(boot, null);
        Assert.Equal(new[] { 2d, 3d }, timeline.Stages.Select(stage => stage.Seconds));
        Assert.Contains("Sign-in wait is not included", timeline.Description);
        Assert.Empty(StartupOverviewTimeline.Create(boot with { BootMilliseconds = 6000 }, null).Stages);
        Assert.Empty(StartupOverviewTimeline.Create(null, null).Stages);
    }
}
