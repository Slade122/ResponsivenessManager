using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Analysis;
using ResponsivenessManager.Core.Collectors;

namespace ResponsivenessManager.Tests;

public sealed class CollectionInterpretationAccuracyTests
{
    [Theory]
    [InlineData(0, 0, true)]
    [InlineData(999, 999, true)]
    [InlineData(1000, 0, false)]
    [InlineData(0, 1000, false)]
    [InlineData(-1, 0, false)]
    [InlineData(0, -1, false)]
    [InlineData(double.NaN, 0, false)]
    [InlineData(0, double.PositiveInfinity, false)]
    public void HeldOrMalformedLatencyDoesNotBecomeAFreshMeasurement(double latencyAge, double frameAge, bool expected)
    {
        var system = new OverlayTelemetry { LatencyAvailable = true, LatencyMs = 12,
            LatencyAgeMs = latencyAge, FrameSampleAgeMs = frameAge };
        Assert.Equal(expected, system.HasFreshLatency);
    }

    [Fact]
    public void NewPipeMetadataRetainsIndependentFrameAndNetworkOwners()
    {
        var system = OverlayPipeClient.Parse("""
            {"frameProcessId":10,"networkFlowProcessId":20,"frameSwapChain":123456789,
             "framePacingSource":"Displayed intervals","frameSampleAgeMs":100,"latencyAgeMs":500,
             "latencyMs":12,"latencyAvailable":true}
            """)!;
        Assert.Equal(10u, system.FrameProcessId);
        Assert.Equal(20u, system.NetworkFlowProcessId);
        Assert.Equal(123456789ul, system.FrameSwapChain);
        Assert.Equal("Displayed intervals", system.FramePacingSource);
        Assert.True(system.HasFreshLatency);
    }

    [Fact]
    public void NativeLatencyAllowsMeasuredServiceDelayButNeverReusesAHeldObservation()
    {
        var telemetry = OverlayPipeClient.Parse("""
            {"frameProcessId":42,"frameSwapChain":1,"latencyCaptureQpc":12345,
             "frameSampleAgeMs":1500,"latencyAgeMs":1500,"latencyMs":12,"latencyAvailable":true}
            """)!;
        Assert.True(telemetry.HasFreshLatency);
        var tracker = new LatencyObservationTracker();
        Assert.True(tracker.Observe(telemetry));
        Assert.False(tracker.Observe(telemetry));
        Assert.False(telemetry.WithTransportAge(1500).HasFreshLatency);
        Assert.Equal(0, telemetry.TransportAgeMs);
    }

    [Fact]
    public void MissingMeasurementsCannotProduceAClaimOfNormalResponsiveness()
    {
        var result = VerdictEngine.Evaluate(new(null, null, null, 0, null, [], []));
        Assert.DoesNotContain("running smoothly", result.Headline);
        Assert.Contains("response data unavailable", result.Headline);
        Assert.Contains("No continuous Present data or completed UI response check", result.Detail);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(-1)]
    public void InvalidResponseMeasurementsCannotEstablishResponsiveness(double value)
    {
        var target = new TargetSummary(42, "app", false, null, value, "estimate", null);
        var row = new ProcessRow(42, "app", 0, 0, value, false, 0, 0, null, null, 0, 0, true);

        var result = VerdictEngine.Evaluate(new(target, row, null, 0, null, [], []));

        Assert.Equal(Severity.Notice, result.Severity);
        Assert.Contains("response data unavailable", result.Headline);
        Assert.DoesNotContain(result.Findings, finding => finding.Title.Contains("NaN") || finding.Title.Contains("Infinity"));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(0)]
    public void InvalidPresentRateDoesNotEstablishResponsiveness(double rate)
    {
        var frames = new FrameStats(rate, 30, 10, 20, 0, 100);
        var target = new TargetSummary(42, "app", false, frames, null, null, null);

        var result = VerdictEngine.Evaluate(new(target, null, null, 0, null, [], []));

        Assert.Contains("response data unavailable", result.Headline);
    }

    [Fact]
    public void NonFiniteSensorValueDoesNotCreateAProblemFinding()
    {
        var system = new OverlayTelemetry { CommitPercentAvailable = true, CommitPercent = double.NaN };
        var result = VerdictEngine.Evaluate(new(null, null, system, 0, null, [], []));

        Assert.DoesNotContain(result.Findings, finding => finding.Title.Contains("Memory commit"));
        Assert.DoesNotContain("NaN", result.Headline);
    }

    [Fact]
    public void QuietCpuWaitIsNotAClaimAboutOverallSystemResponsiveness()
    {
        var wait = new CpuWaitSummary(0.2, 20, 100, 1, 0, null, 0);
        var result = VerdictEngine.Evaluate(new(null, null, null, 0, null, [], []) { CpuWait = wait });

        Assert.Equal(Severity.Notice, result.Severity);
        Assert.Contains("p99", result.Headline);
        Assert.Contains("CPU scheduling only", result.Detail);
        Assert.DoesNotContain("within", result.Headline);
    }

    [Fact]
    public void EmptyCpuWaitSampleIsNotReportedAsMeasured()
    {
        var wait = new CpuWaitSummary(0, 0, 0, 0, 0, null, 0);
        var result = VerdictEngine.Evaluate(new(null, null, null, 0, null, [], []) { CpuWait = wait });

        Assert.Contains("response data unavailable", result.Headline);
        Assert.DoesNotContain("0.0 ms", result.Detail);
    }

    [Fact]
    public void FirmwarePowerLimitProducesInvestigationNotASettingChange()
    {
        var system = new OverlayTelemetry { CpuPptWatts = 99, CpuPptLimitWatts = 100, CpuPowerLimitsAvailable = true };
        var result = VerdictEngine.Evaluate(new(null, null, system, 0, null, [], []));
        var finding = Assert.Single(result.Findings, item => item.Title.Contains("firmware limit"));

        Assert.Contains("does not prove", finding.Detail);
        Assert.DoesNotContain("Raise", finding.Detail);
    }

    [Fact]
    public void OnDemandPresentsCannotEstablishResponsiveness()
    {
        var frames = new FrameStats(12, 3, 60, 300, 0, 100, Continuous: false);
        var target = new TargetSummary(42, "terminal.exe", false, frames, null, null, null);

        var result = VerdictEngine.Evaluate(new(target, null, null, 0, null, [], []));

        Assert.Contains("response data unavailable", result.Headline);
        Assert.Contains("No continuous Present data", result.Detail);
    }

    [Fact]
    public void UiProbeDoesNotTurnOnDemandPresentsIntoStutterEvidence()
    {
        var frames = new FrameStats(12, 3, 60, 300, 0, 100, Continuous: false);
        var target = new TargetSummary(42, "terminal.exe", false, frames, null, null, null);
        var row = new ProcessRow(42, "terminal.exe", 0, 0, 5, false, 0, 0, null, null, 0, 0, true);

        var result = VerdictEngine.Evaluate(new(target, row, null, 0, null, [], []));

        Assert.Equal(Severity.Good, result.Severity);
        Assert.DoesNotContain("Presents/s", result.Headline);
        Assert.Contains("rendering stalls can't be assessed", result.Detail);
    }

    [Theory]
    [InlineData(30, true)]
    [InlineData(120, true)]
    [InlineData(30, false)]
    public void GpuTimingHeuristicDoesNotGradePresentRate(double rate, bool loadAvailable)
    {
        var frames = new FrameStats(rate, rate, 1000 / rate, 1000 / rate, 0, 100, Continuous: false);
        var target = new TargetSummary(42, "app", false, frames, null, null, "GPU");
        var row = new ProcessRow(42, "app", 0, 0, 5, false, 0, 0, null, null, 0, 0, true);
        var system = new OverlayTelemetry { GpuLoadAvailable = loadAvailable, GpuLoadPercent = 80 };

        var result = VerdictEngine.Evaluate(new(target, row, system, 0, null, [], []));

        Assert.Equal(Severity.Good, result.Severity);
        Assert.Contains("rendering stalls can't be assessed", result.Detail);
        var timing = Assert.Single(result.Findings, finding => finding.Title.Contains("GPU timing"));
        Assert.Equal(Severity.Good, timing.Severity);
        Assert.Contains("heuristic, not proof", timing.Detail);
    }

    [Fact]
    public void RetransmissionAndVariationAreNotCalledPacketLossOrConfidenceIntervals()
    {
        var system = new OverlayTelemetry { PeerLossAvailable = true, PeerLossPercent = 20,
            PeerJitterAvailable = true, PeerJitterMs = 100, PeerRttSource = "TCP", NetworkFlowPeer = "192.0.2.1" };
        var findings = VerdictEngine.Evaluate(new(null, null, system, 0, null, [], [])).Findings;
        Assert.Contains(findings, finding => finding.Title.Contains("TCP retransmission ratio"));
        Assert.DoesNotContain(findings, finding => finding.Title.Contains("packet loss") || finding.Title.Contains('±'));
        Assert.Contains(findings, finding => finding.Detail.Contains("RTT variation estimator"));
    }

    [Fact]
    public void MessageProbesAndDiskRequestsRetainTheirActualScope()
    {
        var row = new ProcessRow(42, "app", 0, 0, 200, false, 0, 0, null, 50, 0, 0, true);
        var findings = VerdictEngine.Evaluate(new(null, row, null, 0, null, [], [])).Findings;
        Assert.Contains(findings, finding => finding.Title.Contains("UI message probe") &&
            finding.Detail.Contains("Not keyboard, mouse"));
        Assert.Contains(findings, finding => finding.Title.Contains("completed disk requests") &&
            finding.Detail.Contains("read/write"));
        Assert.DoesNotContain(findings, finding => finding.Title.Contains("handle input") || finding.Title.Contains("disk reads take"));
    }

    [Fact]
    public void DuplicateAndOutOfOrderPresentTimesAreNotZeroOrNegativeFrameIntervals()
    {
        var presents = Enumerable.Range(0, 30).Select(index => index * TimeSpan.TicksPerMillisecond * 10L).ToList();
        presents.Insert(5, presents[5]);
        presents.Insert(10, presents[9] - 1);
        var result = FrameAnalysis.Compute(presents, presents[^1])!;
        Assert.True(double.IsFinite(result.Fps));
        Assert.True(result.Fps > 0);
        Assert.True(result.MedianMs > 0);
        Assert.Equal(29, result.Frames);
    }

    [Theory]
    [InlineData(0ul, true)]
    [InlineData(10000ul, true)]
    [InlineData(7001ul, true)]
    [InlineData(7000ul, false)]
    [InlineData(10001ul, false)]
    public void QueuedTelemetryIsNotMistakenForANewMeasurement(ulong sentAt, bool expected)
    {
        Assert.Equal(expected, OverlayPipeClient.IsFreshMessage(new OverlayTelemetry { SnapshotUptimeMs = sentAt }, 10000));
    }

    [Fact]
    public void DriverRatesUseElapsedSecondsRatherThanAssumedPollingCadence()
    {
        var aggregator = new DriverAggregator();
        var routine = new RoutineStats { DpcCount = 1, IsrCount = 1, TotalMs = 40, LongestMs = 30 };
        var result = Assert.Single(aggregator.Add(new Dictionary<ulong, RoutineStats> { [1] = routine },
            _ => new DriverInfo("test.sys", "Test"), 2));
        Assert.Equal(0.5, result.DpcPerSecond);
        Assert.Equal(0.5, result.IsrPerSecond);
        Assert.Equal(2, result.CorePercent);
    }

    [Fact]
    public void LongestInterruptCarriesProcessorVictimAndDriverVersion()
    {
        var aggregator = new DriverAggregator();
        var routines = new Dictionary<ulong, RoutineStats>
        {
            [1] = new() { DpcCount = 1, TotalMs = 1.5, LongestMs = 1.5, LongestEndTicks = 1, LongestCpu = 0, LongestProcessId = 4321 },
            [2] = new() { DpcCount = 1, TotalMs = 0.2, LongestMs = 0.2, LongestEndTicks = 2, LongestCpu = 3, LongestProcessId = 0 },
        };
        aggregator.Add(routines, _ => new DriverInfo("nvlddmkm.sys", "NVIDIA") { Version = "621.01" });
        var driver = Assert.Single(aggregator.LastSecond);
        Assert.Equal((0, 4321, "621.01"), (driver.Cpu!.Value, driver.InterruptedProcessId!.Value, driver.Version));
        Assert.Equal("interrupted msedge.exe (4321) on CPU 0", (driver with { InterruptedProcess = "msedge.exe" }).VictimText);
        Assert.Equal("CPU 3 was idle", (driver with { Cpu = 3, InterruptedProcessId = 0 }).VictimText);
    }

    [Fact]
    public void KernelThroughputDisplayUsesActualDrainDurationAndPreservesStoredTotals()
    {
        var row = new ProcessRow(42, "test", 0, 0, null, false, 0, 0, null, null, 8, 0, false,
            DiskReadMBps: 6, DiskWriteMBps: 2, NetworkReceiveMbps: 10, NetworkSendMbps: 4)
        { KernelSampleSeconds = 2, KernelCountersAvailable = true };
        Assert.Equal(3, row.DiskReadRateMBps);
        Assert.Equal(1, row.DiskWriteRateMBps);
        Assert.Equal(5, row.NetworkReceiveRateMbps);
        Assert.Equal(2, row.NetworkSendRateMbps);
        Assert.Equal(6, row.DiskReadMBps);
        Assert.Null((row with { KernelCountersAvailable = false }).DiskReadRateMBps);
        Assert.Null((row with { KernelSampleSeconds = 0 }).NetworkReceiveRateMbps);
        Assert.Null((row with { KernelSampleSeconds = double.NaN }).DiskWriteRateMBps);
    }
}
