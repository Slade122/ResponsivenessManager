using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Analysis;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Recording;
using System.Text.Json;

namespace ResponsivenessManager.Tests;

public sealed class DefenderPerformanceTests
{
    [Fact]
    public void TargetHitchCountDisclosesMissingPresentCoverage()
    {
        var snapshot = Snapshot([]) with
        {
            Target = new(42, "editor", false, new(30, 20, 33, 50, 0, 100, Continuous: false), null, null, null),
        };
        var evidence = DefenderPerformance.Observe(snapshot);
        Assert.Contains("Present coverage incomplete", DefenderPerformance.DescribeTarget(snapshot, evidence));

        snapshot = snapshot with
        {
            Target = snapshot.Target! with { Frames = snapshot.Target.Frames! with { Continuous = true } },
            Status = snapshot.Status with
            {
                TraceHealth = new(new(0, 0, 0, 0, null), new(0, 0, 0, 0, null), 0, 0, 0, true, true),
            },
        };
        Assert.DoesNotContain("incomplete", DefenderPerformance.DescribeTarget(snapshot, evidence));
        snapshot = snapshot with { Status = snapshot.Status with
        {
            TraceHealth = snapshot.Status.TraceHealth! with { NewPresentEventsLost = 1 },
        } };
        Assert.Contains("Present coverage incomplete", DefenderPerformance.DescribeTarget(snapshot, evidence));
        snapshot = snapshot with { Status = snapshot.Status with
        {
            TraceHealth = snapshot.Status.TraceHealth! with
            {
                NewPresentEventsLost = 0,
                Present = snapshot.Status.TraceHealth.Present with { Error = 5 },
            },
        } };
        Assert.Contains("Present coverage incomplete", DefenderPerformance.DescribeTarget(snapshot, evidence));
    }

    [Fact]
    public void OneDriverStatusFailureDoesNotHideOtherSuccessfulNativeQueries()
    {
        var evidence = DefenderPerformance.Observe(Snapshot([]) with
        {
            DefenderDriverInventory = new(DateTime.Now,
                [new("WdFilter.sys", "Running"), new("MsSecFlt.sys", "Unavailable")], "MsSecFlt.sys: Access denied."),
        });
        Assert.Equal("Running", evidence.Drivers.Single(row => row.Image == "WdFilter.sys").State);
        Assert.Equal("Unavailable", evidence.Drivers.Single(row => row.Image == "MsSecFlt.sys").State);
    }

    [Fact]
    public void RunningDriversWithoutObservedRoutinesDoNotInventDurationSamples()
    {
        var evidence = DefenderPerformance.Observe(Snapshot([]) with
        {
            FilterTracing = true,
            DefenderDriverInventory = new(DateTime.Now, [new("WdFilter.sys", "Running")], null),
        });
        var driver = evidence.Drivers.Single(row => row.Image == "WdFilter.sys");
        Assert.Null(driver.LongestFilterMs);
        Assert.Null(driver.LongestInterruptMs);
        Assert.Null(evidence.LongestFilterMs);
        Assert.Equal(0d, driver.InterruptMsPerSecond);
    }

    [Fact]
    public void FilterMeasurementsRemainAvailableWhenOnlyTheKernelSessionLosesEvents()
    {
        var snapshot = Snapshot([]) with
        {
            Status = new(false, true, null, 0, 100, 0, 0) { NewEventsLost = 100 },
            FilterTracing = true,
            FileSystemFilters = [new("WdFilter.sys", "", null, 10, 2, 4)],
        };
        var evidence = DefenderPerformance.Observe(snapshot);
        Assert.Equal(4d, evidence.LongestFilterMs);
        Assert.Null(evidence.InterruptMsPerSecond);
    }

    [Fact]
    public void MissingOrLostTelemetryDoesNotBecomeZeroActivity()
    {
        var evidence = DefenderPerformance.Observe(Snapshot([]));
        Assert.Null(evidence.CpuPercent);
        Assert.Null(evidence.ReadMBps);
        Assert.Null(evidence.LongestFilterMs);
        var lost = Snapshot([Process(1, "MsMpEng.exe")]) with
        {
            FilterTracing = true,
            Status = new(false, true, null, 0, 1, 0, 0),
        };
        evidence = DefenderPerformance.Observe(lost);
        Assert.Null(evidence.ReadMBps);
        Assert.Null(evidence.LongestFilterMs);
    }

    [Fact]
    public void DiskRatesUseMeasuredIntervalAndFilterEvidenceUsesDefenderOnly()
    {
        var process = Process(1, "MsMpEng.exe") with
        {
            DiskReadMBps = 12,
            DiskWriteMBps = 4,
            KernelSampleSeconds = 2,
            KernelCountersAvailable = true,
        };
        var snapshot = Snapshot([process]) with
        {
            FilterTracing = true,
            FileSystemFilters =
            [
                new("Other.sys", "", null, 1, 500, 50),
                new("WdFilter.sys", "", null, 1, 20, 4),
            ],
        };
        var evidence = DefenderPerformance.Observe(snapshot);
        Assert.Equal(6d, evidence.ReadMBps);
        Assert.Equal(2d, evidence.WriteMBps);
        Assert.Equal(4d, evidence.LongestFilterMs);
    }

    [Fact]
    public void ProcessTotalsIncludeAllComponentsWithoutPrefixMatchingOrSharedHosts()
    {
        var names = new[] { "MsMpEng.exe", "nissrv", "MPDEFENDERCORESERVICE.EXE", "MsSense.exe",
            "SenseIR.exe", "SenseNdr.exe", "MpDlpService.exe", "smartscreen.exe", "SecurityHealthService.exe" };
        var rows = names.Select((name, index) => Process(index + 1, name) with
        {
            DiskReadMBps = 4,
            DiskWriteMBps = 2,
            NetworkReceiveMbps = 8,
            NetworkSendMbps = 4,
            KernelSampleSeconds = 2,
            KernelCountersAvailable = true,
        }).Concat([Process(100, "MsMpEngHelper.exe"), Process(101, "svchost.exe"), Process(102, "SenseRandom.exe")]).ToArray();
        var evidence = DefenderPerformance.Observe(Snapshot(rows));
        Assert.Equal(names.Length, evidence.Processes.Count);
        Assert.Equal((double)names.Length, evidence.CpuPercent);
        Assert.Equal(names.Length * 2d, evidence.ReadMBps);
        Assert.Equal((double)names.Length, evidence.WriteMBps);
        Assert.Equal(names.Length * 4d, evidence.ReceiveMbps);
        Assert.Equal(names.Length * 2d, evidence.SendMbps);
        Assert.DoesNotContain(evidence.Processes, process => process.ProcessId >= 100);
    }

    [Fact]
    public void MissingComponentCounterMakesTotalUnavailableWithoutDroppingItsRow()
    {
        var evidence = DefenderPerformance.Observe(Snapshot(
        [
            Process(1, "MsMpEng") with { KernelSampleSeconds = 1, KernelCountersAvailable = true, DiskReadMBps = 5 },
            Process(2, "NisSrv") with { KernelCountersAvailable = false },
        ]));
        Assert.Equal(2, evidence.Processes.Count);
        Assert.Null(evidence.ReadMBps);
        Assert.Equal(5d, evidence.Processes.Single(process => process.ProcessId == 1).ReadMBps);
        Assert.Equal(2d, evidence.CpuPercent);
        evidence = DefenderPerformance.Observe(Snapshot(
        [
            Process(1, "MsMpEng") with { CpuPercent = double.NaN },
            Process(2, "NisSrv"),
        ]));
        Assert.Null(evidence.CpuPercent);
        Assert.True(evidence.ActivityObserved);
    }

    [Fact]
    public void FileAndNetworkDriversKeepDifferentMeasurementsAndInactiveStates()
    {
        var snapshot = Snapshot([]) with
        {
            FilterTracing = true,
            DefenderDriverInventory = new(DateTime.Now,
                [new("WdNisDrv.sys", "Running"), new("MsSecWfp.sys", "Stopped")], null),
            FileSystemFilters =
            [
                new("WdFilter.sys", "", null, 1, 20, 4),
                new("MsSecFlt.sys", "", null, 1, 30, 8),
                new("Other.sys", "", null, 1, 900, 90),
            ],
            Drivers = [new("WdNisDrv.sys", "", 1, 0, 0.5, 0.2, 0.2),
                new("Wdf01000.sys", "", 1, 0, 90, 10, 10)],
        };
        var evidence = DefenderPerformance.Observe(snapshot);
        Assert.Equal(8d, evidence.LongestFilterMs);
        Assert.Equal(5d, evidence.InterruptMsPerSecond);
        var network = evidence.Drivers.Single(driver => driver.Image == "WdNisDrv.sys");
        Assert.Null(network.LongestFilterMs);
        Assert.Equal(5d, network.InterruptMsPerSecond);
        var stopped = evidence.Drivers.Single(driver => driver.Image == "MsSecWfp.sys");
        Assert.Equal("Stopped", stopped.State);
        Assert.Null(stopped.InterruptMsPerSecond);
        Assert.DoesNotContain(evidence.Drivers, driver => driver.Image == "Wdf01000.sys");
        var metrics = RecordingMetrics.From([SessionRecorder.ToFrame(snapshot)]);
        Assert.Contains(metrics, metric => metric.Group == "Defender driver: WdNisDrv.sys" &&
            metric.Name == "DPC/ISR CPU (avg)" && Math.Abs(metric.Value - 0.5 / CpuShare.Processors) < 1e-9 && metric.Unit == "%");
    }

    [Fact]
    public void NetworkServiceAndCurrentDriverActivityCanCoincideButRollingTimeCannot()
    {
        var target = Process(2, "editor") with { CpuPercent = 0, Hung = true };
        var snapshot = Snapshot([target, Process(3, "NisSrv") with { CpuPercent = 0,
            NetworkReceiveMbps = 8, KernelCountersAvailable = true, KernelSampleSeconds = 2 }]) with
        {
            Target = new(2, "editor", true, null, null, null, null),
        };
        Assert.True(DefenderPerformance.Observe(snapshot).Coincided);
        Assert.False(DefenderPerformance.Observe(snapshot with { KernelEventWindowEndTicks = 10 }).Coincided);
        snapshot = snapshot with
        {
            Processes = [target],
            Drivers = [new("WdNisDrv.sys", "", 1, 0, 5, 5, 0)]
        };
        Assert.False(DefenderPerformance.Observe(snapshot).Coincided);
        snapshot = snapshot with { DefenderInterruptDrivers = [new("WdNisDrv.sys", 1, 0, 2, 2, null)] };
        Assert.True(DefenderPerformance.Observe(snapshot).Coincided);
        Assert.False(DefenderPerformance.Observe(snapshot with { KernelDriverWindowEndTicks = 10 }).Coincided);
    }

    [Fact]
    public void GeneralRecordingRetainsDefenderEvenOutsideTopProcessAndFilterLimits()
    {
        var snapshot = Snapshot(Enumerable.Range(1, 80).Select(id => Process(id, $"busy{id}")).Append(
            Process(99, "NisSrv") with { CpuPercent = 0 }).ToArray()) with
        {
            FilterTracing = true,
            FileSystemFilters = Enumerable.Range(1, 8).Select(id =>
                new FilterRow($"Other{id}.sys", "", null, 1, 100, 1)).Append(
                    new("MsSecFlt.sys", "", null, 1, 2, 1)).ToArray(),
        };
        var recording = RecordingEvidence.From(snapshot);
        var defender = Assert.IsType<DefenderLiveEvidence>(recording.Defender);
        Assert.Single(defender.Processes);
        Assert.Equal("NisSrv.exe", defender.Processes[0].Image);
        Assert.Equal(1d, defender.Drivers.Single(driver => driver.Image == "MsSecFlt.sys").LongestFilterMs);
        var restored = JsonSerializer.Deserialize<RecordingEvidence>(JsonSerializer.Serialize(recording))!;
        Assert.Equal(defender.Processes[0], restored.Defender!.Processes[0]);
        var metrics = RecordingMetrics.From([SessionRecorder.ToFrame(snapshot)]);
        Assert.Contains(metrics, metric => metric.Group == "Defender process: NisSrv.exe" && metric.Name == "CPU (avg)");
        Assert.Contains(metrics, metric => metric.Group == "Defender driver: MsSecFlt.sys" &&
            metric.Name == "Longest file callback (rolling) (avg)" && metric.Value == 1 && metric.Unit == "ms");
        Assert.DoesNotContain(metrics, metric => metric.Group == "Defender driver: WdNisDrv.sys");
        var legacy = SessionRecorder.ToFrame(snapshot) with { Evidence = recording with { Defender = null } };
        Assert.DoesNotContain(RecordingMetrics.From([legacy]), metric => metric.Group.StartsWith("Defender"));
    }

    [Fact]
    public void DefenderInterruptsSurviveTopFourDriverLimit()
    {
        var aggregator = new DriverAggregator();
        var routines = Enumerable.Range(1, 6).ToDictionary(id => (ulong)id,
            id => new RoutineStats { DpcCount = 1, TotalMs = 10 - id, LongestMs = 10 - id });
        aggregator.Add(routines, address => new DriverInfo(address == 6 ? "WdNisDrv.sys" : $"Other{address}.sys", ""), 1);
        Assert.DoesNotContain(aggregator.LastSecond, driver => driver.Driver == "WdNisDrv.sys");
        Assert.Equal("WdNisDrv.sys", Assert.Single(aggregator.DefenderLastSecond).Driver);
    }

    [Fact]
    public void OnlyCurrentTargetSlowdownsCountAsCoincidence()
    {
        var snapshot = Snapshot([Process(1, "MsMpEng"), Process(2, "editor")]) with
        {
            Target = new(2, "editor", true, null, null, null, null),
            NewHitches = [new(DateTime.Now, 3, "other", 100, 16, [])],
        };
        Assert.False(DefenderPerformance.Observe(snapshot).Coincided);
        snapshot = snapshot with { Processes = [Process(1, "MsMpEng"), Process(2, "editor") with { Hung = true }] };
        Assert.True(DefenderPerformance.Observe(snapshot).Coincided);
        snapshot = snapshot with { Processes = [Process(2, "editor") with { Hung = true }] };
        Assert.False(DefenderPerformance.Observe(snapshot).Coincided);
        snapshot = snapshot with
        {
            FilterTracing = true,
            FileSystemFilters = [new("WdFilter.sys", "", null, 1, 20, 4)],
        };
        // A rolling filter window is not activity in the current process sample.
        Assert.False(DefenderPerformance.Observe(snapshot).Coincided);
    }

    private static ProcessRow Process(int id, string name) =>
        new(id, name, 1, 0, null, false, 0, 0, null, null, 0, 0, false);

    private static MonitorSnapshot Snapshot(IReadOnlyList<ProcessRow> processes) =>
        new(DateTime.Now, null, null, 0, processes, [], [], 0,
            new(Severity.Good, 0, "", "", []), new(false, true, null, 0, 0, 0, 0), SampleSeconds: 1)
        { KernelDriverSampleSeconds = 1 };
}
