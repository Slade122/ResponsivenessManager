using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Analysis;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Hardware;
using ResponsivenessManager.Core.Recording;

namespace ResponsivenessManager.Tests;

public class AnalysisTests
{
    private static readonly long Ms = TimeSpan.TicksPerMillisecond;
    private static readonly DriverInfo Gpu = new("nvlddmkm.sys", "NVIDIA kernel driver");

    private static List<long> Presents(long start, int count, double intervalMs, params (int Index, double Ms)[] slow)
    {
        var times = new List<long> { start };
        for (var index = 1; index < count; index++)
        {
            var interval = slow.FirstOrDefault(item => item.Index == index) is { Ms: > 0 } hit ? hit.Ms : intervalMs;
            times.Add(times[^1] + (long)(interval * Ms));
        }

        return times;
    }

    [Fact]
    public void HeatMatchesOverlayEndpointsAndDirection()
    {
        Assert.Equal(new HeatColor(61, 220, 132), Heat.Color(0));
        Assert.Equal(new HeatColor(255, 77, 77), Heat.Color(1));
        Assert.Equal(0, Heat.Fps.Level(144));
        Assert.Equal(1, Heat.Fps.Level(20));
        Assert.Equal(Severity.Problem, Heat.CpuLimit.Severity(70));
        Assert.Equal(Severity.Good, Heat.CpuLimit.Severity(100));
    }

    [Fact]
    public void FrameStatsCountOneHitchAtSteadyHundredFps()
    {
        var presents = Presents(0, 500, 10, (250, 50));
        var stats = FrameAnalysis.Compute(presents, presents[^1])!;
        Assert.Equal(10, stats.MedianMs, 3);
        Assert.Equal(1, stats.Hitches);
        Assert.Equal(50, stats.WorstMs, 3);
        Assert.Equal(1000 / ((3 * 10 + 50) / 4.0), stats.OnePercentLowFps, 3);

        var hitches = FrameAnalysis.FindHitches(presents, 0, presents[^1], stats.MedianMs);
        var hitch = Assert.Single(hitches);
        Assert.Equal(50, hitch.FrameMs, 3);
        Assert.Equal(presents[249], hitch.StartTicks);
    }

    [Fact]
    public void FrameStatsNeedEnoughFrames()
    {
        Assert.Null(FrameAnalysis.Compute(Presents(0, 10, 10), 100 * Ms));
    }

    [Fact]
    public void EvenFrameCountMedianAveragesTheMiddlePair()
    {
        // 21 presents = 20 intervals: ten at 10 ms, ten at 20 ms.
        var presents = Presents(0, 21, 10, Enumerable.Range(11, 10).Select(index => (index, 20.0)).ToArray());
        var stats = FrameAnalysis.Compute(presents, presents[^1])!;
        Assert.Equal(20, stats.Frames);
        Assert.Equal(15, stats.MedianMs, 3);
    }

    [Fact]
    public void HitchThresholdRequiresPracticalDurationAndExcess()
    {
        Assert.Equal(20, FrameAnalysis.HitchThresholdMs(10));
        Assert.Equal(20, FrameAnalysis.HitchThresholdMs(2));
        Assert.Equal(40, FrameAnalysis.HitchThresholdMs(20));
    }

    [Theory]
    [InlineData(249.9, false)]
    [InlineData(250, true)]
    [InlineData(500, true)]
    [InlineData(double.PositiveInfinity, false)]
    public void DefaultHitchViewIncludesConfirmedFramesOfAtLeast250Milliseconds(double frameMs, bool expected) =>
        Assert.Equal(expected, FrameAnalysis.IsProminentHitch(frameMs));

    [Fact]
    public void ShortMixedPacingIntervalsDoNotBecomeHundredsOfHitches()
    {
        var presents = Presents(0, 1500, 0.8, (100, 6), (200, 10), (300, 16.67), (1400, 40));
        var stats = FrameAnalysis.Compute(presents, presents[^1])!;
        Assert.Equal(1, stats.Hitches);
        Assert.Equal(40, Assert.Single(FrameAnalysis.FindHitches(presents, 0, presents[^1], stats.MedianMs)).FrameMs);
    }

    [Fact]
    public void RealMstscOnDemandBurstsAreUnconfirmedNotHitches()
    {
        // 30 s of DXGI Present_Start from mstsc: ~22 ms bursts of 8-35 frames ending in 60-1000 ms idle gaps.
        var presents = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "mstsc-presents.txt"))
            .Select(line => (long)(double.Parse(line, System.Globalization.CultureInfo.InvariantCulture) * Ms)).ToList();
        var hitches = FrameAnalysis.FindHitches(presents, 0, presents[^1], 22, null, out var unconfirmed);
        Assert.Empty(hitches);
        Assert.Equal(57, unconfirmed);
    }

    [Fact]
    public void SteadyAnimationStallsAreConfirmedBetweenSteadyFrames()
    {
        // 60 FPS for 30 s with a 50 ms stall every 2 s.
        var stalls = Enumerable.Range(1, 14).Select(second => (second * 120, 50.0)).ToArray();
        var presents = Presents(0, 1800, 16.7, stalls);
        var hitches = FrameAnalysis.FindHitches(presents, 0, presents[^1], 16.7, null, out var unconfirmed);
        Assert.Equal(14, hitches.Count);
        Assert.Equal(0, unconfirmed);
        Assert.All(hitches, hitch => Assert.Equal(50, hitch.FrameMs, 0));
    }

    [Fact]
    public void StallWithoutResumedFramesStaysUnconfirmed()
    {
        var presents = Presents(0, 200, 16.7, (198, 400));
        var hitches = FrameAnalysis.FindHitches(presents, 0, presents[^1], 16.7, null, out var unconfirmed);
        Assert.Empty(hitches);
        Assert.Equal(1, unconfirmed);
    }

    [Fact]
    public void GapsInsideUnscorableSpansAreDropped()
    {
        var presents = Presents(0, 400, 16.7, (200, 3000));
        var spans = new[] { new UnscorableSpan(presents[199] + Ms, presents[199] + 2 * Ms) };
        var hitches = FrameAnalysis.FindHitches(presents, 0, presents[^1], 16.7, spans, out var unconfirmed);
        Assert.Empty(hitches);
        Assert.Equal(0, unconfirmed);
        Assert.Equal(0, FrameAnalysis.Compute(presents, presents[^1], spans)!.Hitches);
    }

    [Fact]
    public void OnDemandPresenterGapsAreNotHitches()
    {
        // Terminal-style: ~7 FPS with idle pauses between keystrokes.
        var slowCadence = Presents(0, 60, 130, (20, 1600), (40, 3200));
        var slow = FrameAnalysis.Compute(slowCadence, slowCadence[^1])!;
        Assert.False(slow.Continuous);
        Assert.Equal(0, slow.Hitches);

        // Animation bursts at 60 FPS separated by long idle stretches.
        var bursts = Presents(0, 40, 16.7, (20, 6000));
        var burst = FrameAnalysis.Compute(bursts, bursts[^1])!;
        Assert.False(burst.Continuous);
        Assert.Equal(0, burst.Hitches);
    }

    [Fact]
    public void SteadyRendererKeepsLongStallAsHitch()
    {
        var presents = Presents(0, 400, 16.7, (200, 2000));
        var stats = FrameAnalysis.Compute(presents, presents[^1])!;
        Assert.True(stats.Continuous);
        Assert.Equal(1, stats.Hitches);
    }

    [Fact]
    public void RenderThreadBreakdownReplacesUnidentifiedCause()
    {
        var hitch = HitchCorrelator.Correlate(new FrameHitch(0, 500 * Ms, 500, 16), 42, "game", [], _ => Gpu, null);
        Assert.Equal(CauseKind.AppSide, hitch.Primary.Kind);
        var thread = new ResponsivenessManager.Core.Recording.EventThreadIdentity(new ResponsivenessManager.Core.Recording.ProcessIdentity(42, 1, "game"), 7, 1);
        ResponsivenessManager.Core.Recording.ResponseEventWindow Window(params ResponsivenessManager.Core.Recording.LoggedThreadInterval[] intervals) =>
            new(thread, ResponsivenessManager.Core.Recording.ResponseWindowKind.PresentInterval, 0, 500 * Ms, true, null, true, "", intervals, []);

        var waiting = HitchCorrelator.WithRenderThread(hitch, Window(
            new(0, 20 * Ms, ResponsivenessManager.Core.Improvements.SchedulerState.Running, null, 0),
            new(20 * Ms, 500 * Ms, ResponsivenessManager.Core.Improvements.SchedulerState.Waiting, "Kernel wait reason 15", 0)), eventsLost: false);
        Assert.Equal(CauseKind.RenderWaiting, waiting.Primary.Kind);
        Assert.Equal(480, waiting.Primary.Ms, 3);
        Assert.Contains("work queue", waiting.Primary.Text);
        Assert.DoesNotContain(waiting.Causes, cause => cause.Kind == CauseKind.AppSide);

        var ready = HitchCorrelator.WithRenderThread(hitch, Window(
            new(0, 100 * Ms, ResponsivenessManager.Core.Improvements.SchedulerState.Running, null, 0),
            new(100 * Ms, 500 * Ms, ResponsivenessManager.Core.Improvements.SchedulerState.Ready, null, 0)), eventsLost: false);
        Assert.Equal(CauseKind.CpuContention, ready.Primary.Kind);
        Assert.True(ready.Primary.Exact);

        var uncovered = HitchCorrelator.WithRenderThread(hitch, Window(
            new ResponsivenessManager.Core.Recording.LoggedThreadInterval(0, 100 * Ms, ResponsivenessManager.Core.Improvements.SchedulerState.Running, null, 0)), eventsLost: false);
        Assert.Same(hitch, uncovered);
        Assert.Same(hitch, HitchCorrelator.WithRenderThread(hitch, Window(
            new ResponsivenessManager.Core.Recording.LoggedThreadInterval(0, 500 * Ms, ResponsivenessManager.Core.Improvements.SchedulerState.Running, null, 0)), eventsLost: true));
    }

    [Fact]
    public void LongHitchContextTakesWorstSecond()
    {
        var merged = SecondContext.Merge([
            new SecondContext(1 * TimeSpan.TicksPerSecond, 40, 30, "a", 5, null) { TargetCpuWaitLongestMs = 1 },
            new SecondContext(2 * TimeSpan.TicksPerSecond, 99, 95, "b", 60, null) { TargetCpuWaitLongestMs = 12 },
        ])!;
        Assert.Equal(99, merged.TargetBusiestThreadPercent);
        Assert.Equal("b", merged.TopOtherName);
        Assert.Equal(12, merged.TargetCpuWaitLongestMs);
    }

    [Fact]
    public void OverlappingDriverInterruptIsPrimaryCause()
    {
        var hitch = new FrameHitch(100 * Ms, 130 * Ms, 30, 7);
        var events = new List<TimedKernelEvent>
        {
            new(KernelEventKind.Dpc, 110 * Ms, 113 * Ms, 3, 0x1000, -1),
            new(KernelEventKind.Isr, 120 * Ms, 121 * Ms, 1, 0x1000, -1),
            new(KernelEventKind.Dpc, 200 * Ms, 205 * Ms, 5, 0x1000, -1),
            new(KernelEventKind.HardFault, 105 * Ms, 115 * Ms, 10, 0, 999),
        };
        var context = new SecondContext(131 * Ms, 99, 50, null, 0, 0.5);

        var result = HitchCorrelator.Correlate(hitch, 42, "game", events, _ => Gpu, context);

        Assert.Equal(CauseKind.Driver, result.Primary.Kind);
        Assert.Equal(4, result.Primary.Ms, 3);
        Assert.Contains("nvlddmkm.sys", result.Primary.Text);
        Assert.DoesNotContain(result.Causes, cause => cause.Kind == CauseKind.Paging);
        Assert.Equal(CauseKind.CpuSaturated, result.Causes[^1].Kind);
    }

    [Fact]
    public void TargetHardFaultsAreAttributedAndClampedToFrame()
    {
        var hitch = new FrameHitch(0, 40 * Ms, 40, 8);
        var events = new List<TimedKernelEvent>
        {
            new(KernelEventKind.HardFault, -10 * Ms, 20 * Ms, 30, 0, 42),
            new(KernelEventKind.HardFault, 10 * Ms, 35 * Ms, 25, 0, 42),
        };

        var result = HitchCorrelator.Correlate(hitch, 42, "game", events, _ => Gpu, null);

        Assert.Equal(CauseKind.Paging, result.Primary.Kind);
        Assert.Equal(40, result.Primary.Ms, 3);
    }

    [Fact]
    public void TinyOverlapsAreNotBlamedAndAppSideIsReported()
    {
        var hitch = new FrameHitch(0, 60 * Ms, 60, 7);
        var events = new List<TimedKernelEvent> { new(KernelEventKind.Dpc, 10 * Ms, 10 * Ms + Ms / 10, 0.1, 1, -1) };

        var result = HitchCorrelator.Correlate(hitch, 42, "game", events, _ => Gpu, new SecondContext(0, 40, 30, null, 0, 0.4));

        var cause = Assert.Single(result.Causes);
        Assert.Equal(CauseKind.AppSide, cause.Kind);
    }

    [Fact]
    public void HiddenFreezeAndGpuStateChangeExplainAHitchWithoutDriverWork()
    {
        var hitch = new FrameHitch(100 * Ms, 160 * Ms, 60, 7);
        var start = new DateTime(100 * Ms, DateTimeKind.Local);
        var result = HitchCorrelator.Correlate(hitch, 42, "game", [], _ => Gpu, new SecondContext(0, 40, 30, null, 0, 0.4) { GpuLimiters = ["power cap"] },
            [new CpuGap(3, 120 * Ms, 420)], [new GpuStateChange(start.AddMilliseconds(-40), 0, 2, 0, 405, 10501)]);

        Assert.Equal(CauseKind.HiddenStall, result.Primary.Kind);
        Assert.Contains("CPU 3 froze for 420 µs", result.Primary.Text);
        var change = Assert.Single(result.Causes, cause => cause.Kind == CauseKind.GpuStateChange);
        Assert.Contains("P2 → P0 40 ms before", change.Text);
        Assert.Contains(result.Causes, cause => cause.Kind == CauseKind.GpuLimited && cause.Text.Contains("power cap"));
        Assert.DoesNotContain(result.Causes, cause => cause.Kind == CauseKind.AppSide);
    }

    [Fact]
    public void UnrelatedGpuStateChangesAreNotAssociatedWithAHitch()
    {
        var startTicks = 10 * TimeSpan.TicksPerSecond + 100 * Ms;
        var hitch = new FrameHitch(startTicks, startTicks + 60 * Ms, 60, 7);
        var unrelated = new[]
        {
            new GpuStateChange(new DateTime(hitch.StartTicks - HitchCorrelator.GpuChangeLeadTicks - Ms, DateTimeKind.Local),
                0, 0, 2, 100, 405),
            new GpuStateChange(new DateTime(hitch.EndTicks + Ms, DateTimeKind.Local), 0, 2, 0, 405, 100),
        };

        var result = HitchCorrelator.Correlate(hitch, 42, "game", [], _ => Gpu, null, gpuChanges: unrelated);

        Assert.DoesNotContain(result.Causes, cause => cause.Kind == CauseKind.GpuStateChange);
        Assert.Equal(CauseKind.AppSide, Assert.Single(result.Causes).Kind);
    }

    private static ProcessRow Row(double busiest = 20, double? ui = 5, bool hung = false, double faults = 0) =>
        new(42, "game.exe", 10, busiest, ui, hung, 144, faults, null, null, 0, 0, true);

    private static TargetSummary Target(string? bound = null) =>
        new(42, "game.exe", false, new FrameStats(144, 110, 6.9, 12, 0, 1440), null, null, bound);

    [Fact]
    public void VerdictIsSmoothWhenNothingIsWrong()
    {
        var verdict = VerdictEngine.Evaluate(new VerdictInput(Target(), Row(), null, 30, null, [], []));
        Assert.Equal(Severity.Good, verdict.Severity);
        Assert.StartsWith("game.exe: no qualifying response finding in available measurements at 144 Presents/s", verdict.Headline);
    }

    [Fact]
    public void VerdictDoesNotCallMissingResponseDataHealthy()
    {
        var verdict = VerdictEngine.Evaluate(new VerdictInput(null, null, null, 0, null, [], []));

        Assert.Equal(Severity.Notice, verdict.Severity);
        Assert.Contains("response data unavailable", verdict.Headline);
        Assert.Contains("cannot establish", verdict.Detail);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void HardFaultDurationsAreNotPresentedAsPercentTimeAndRequireCompleteKernelCoverage(bool complete)
    {
        var row = Row(faults: 500) with { HardFaultWaitMs = 2500, KernelSampleSeconds = 1, KernelCountersAvailable = complete };
        var verdict = VerdictEngine.Evaluate(new VerdictInput(Target(), row, null, 30, null, [], []));
        var finding = Assert.Single(verdict.Findings, item => item.Title.Contains("hard faults/s"));

        Assert.DoesNotContain("back from disk", finding.Title);
        Assert.DoesNotContain("% of the time", finding.Detail);
        Assert.Contains("mapped-file", finding.Detail);
        Assert.Equal(complete, finding.Detail.Contains("2500 ms"));
        if (complete) Assert.Contains("overlap", finding.Detail);
    }

    [Fact]
    public void HungWindowDominatesVerdict()
    {
        var drivers = new List<DriverRow> { new("nvlddmkm.sys", "NVIDIA", 5000, 0, 6, 0.4, 0.2) };
        var verdict = VerdictEngine.Evaluate(new VerdictInput(Target(), Row(hung: true), null, 30, null, drivers, []));
        Assert.Equal(Severity.Problem, verdict.Severity);
        Assert.Equal("game.exe is not responding", verdict.Headline);
    }

    [Fact]
    public void LongDriverInterruptIsContextRatherThanAClaimOfSlowdown()
    {
        var drivers = new List<DriverRow> { new("storport.sys", "Storage port", 100, 0, 1, 1.5, 1.5) };
        var verdict = VerdictEngine.Evaluate(new VerdictInput(Target(), Row(), null, 30, null, drivers, []));
        Assert.Equal(Severity.Good, verdict.Severity);
        Assert.DoesNotContain("storport.sys", verdict.Headline);
        var finding = Assert.Single(verdict.Findings, item => item.Title.Contains("storport.sys"));
        Assert.Contains("Compare Interrupts", finding.Detail);
        Assert.Contains("does not establish cause", finding.Detail);
        Assert.Contains("Background observations", verdict.Detail);
    }

    [Fact]
    public void NormalWaitDoesNotDominateButDeviationAndSevereWaitAreReported()
    {
        var target = Target();
        var input = new VerdictInput(target, Row(), null, 30, null, [], [])
        {
            CpuWait = Wait(3),
            SystemCpuWaitBaselineMs = 3,
        };
        var normal = VerdictEngine.Evaluate(input);
        Assert.DoesNotContain(normal.Findings, finding => finding.Title.StartsWith("System CPU-ready wait"));

        var elevated = VerdictEngine.Evaluate(input with { CpuWait = Wait(3.5) });
        Assert.Contains("3.5 ms (usual 3.00 ms)", elevated.Headline);
        Assert.Contains("preceding 60 s", elevated.Detail);

        var severe = VerdictEngine.Evaluate(input with { CpuWait = Wait(5), SystemCpuWaitBaselineMs = 6 });
        Assert.Contains("5.0 ms", severe.Headline);
        Assert.Equal(Severity.Problem, severe.Severity);
    }

    [Fact]
    public void BackgroundActivityDoesNotHideMissingResponseData()
    {
        var system = new OverlayTelemetry { MaxCoreDpcIsrAvailable = true, MaxCoreDpcIsrPercent = 30 };
        var verdict = VerdictEngine.Evaluate(new(null, null, system, 30, null, [], []));
        Assert.Contains("response data unavailable", verdict.Headline);
        Assert.Contains(verdict.Findings, finding => finding.Title.Contains("DPC/ISR"));
    }

    [Fact]
    public void UiDelayComparesWithBaselineWithoutHidingSeriousDelays()
    {
        var input = new VerdictInput(Target(), Row(ui: 100), null, 30, null, [], [])
        {
            UiResponseBaselineMs = 100,
        };
        Assert.DoesNotContain(VerdictEngine.Evaluate(input).Findings, finding => finding.Title.Contains("UI message probe"));
        var deviation = VerdictEngine.Evaluate(input with { TargetRow = Row(ui: 120) });
        Assert.Contains("120 ms (usual 100.00 ms)", deviation.Headline);
        Assert.Contains("preceding 60 s", deviation.Detail);
        var severe = VerdictEngine.Evaluate(input with { TargetRow = Row(ui: 190), UiResponseBaselineMs = 200 });
        Assert.Equal(Severity.Problem, severe.Severity);
        Assert.Contains("190 ms", severe.Headline);
    }

    [Fact]
    public void LatencyUsesItsOwnBaselineAndDoesNotClaimEndToEndMeasurement()
    {
        var target = Target() with { LatencyMs = 50, LatencySource = "test source" };
        var input = new VerdictInput(target, Row(), null, 30, null, [], []) { LatencyBaselineMs = 50 };
        Assert.DoesNotContain(VerdictEngine.Evaluate(input).Findings, finding => finding.Title.Contains("reported latency"));
        var deviation = VerdictEngine.Evaluate(input with { Target = target with { LatencyMs = 55 } });
        Assert.Contains("55 ms reported latency (test source) (usual 50.00 ms)", deviation.Headline);
        Assert.Contains("not a measured input-to-display delay", deviation.Detail);
    }

    [Fact]
    public void HitchBaselineBelongsToTheWorstHitchEvenWhenAnotherCauseIsDominant()
    {
        var disk = new HitchCause(CauseKind.Disk, "disk activity", 2, true);
        var paging = new HitchCause(CauseKind.Paging, "page activity", 2, true);
        var hitches = new[]
        {
            new HitchEvent(DateTime.Now, 42, "game.exe", 40, 8, [disk]),
            new HitchEvent(DateTime.Now, 42, "game.exe", 45, 9, [disk]),
            new HitchEvent(DateTime.Now, 42, "game.exe", 100, 12, [paging]),
        };
        var verdict = VerdictEngine.Evaluate(new(Target(), Row(), null, 30, null, [], hitches));
        Assert.Contains("Worst Present interval: 100 ms (10-second median at detection: 12.0 ms)", verdict.Detail);
    }

    private static CpuWaitSummary Wait(double p99, string worst = "victim.exe") => new(p99, p99 * 2, 1000, 50, 7, worst, 3);

    [Fact]
    public void NoTargetReportsMachineCpuWaitInsteadOfMissingData()
    {
        var quiet = VerdictEngine.Evaluate(new VerdictInput(null, null, null, 20, null, [], []) { CpuWait = Wait(0.2) });
        Assert.Equal(Severity.Notice, quiet.Severity);
        Assert.Contains("p99 estimate: 0.2 ms", quiet.Headline);
        Assert.DoesNotContain("unavailable", quiet.Headline);
    }

    [Fact]
    public void CpuWaitChainsSymptomToCulpritAndAction()
    {
        var hog = new ProcessRow(9, "encoder.exe", 70, 100, null, false, 0, 0, null, null, 0, 0, false);
        var verdict = VerdictEngine.Evaluate(new VerdictInput(null, null, null, 97, hog, [], []) { CpuWait = Wait(12) });
        var finding = Assert.Single(verdict.Findings, item => item.Title.Contains("CPU-ready wait"));
        Assert.StartsWith("Check encoder.exe in CPU details", finding.Detail);
        Assert.Contains("does not establish cause", finding.Detail);
        Assert.Contains("Highest ranked process p99: victim.exe", finding.Detail);
        Assert.DoesNotContain(verdict.Findings, item => item.Title.StartsWith("CPU 97% busy"));
    }

    [Fact]
    public void ContentionComparesBusyTimeNotBoostedUtility()
    {
        // Boost inflates utility to 20%, but the process only ran 10% of machine time.
        var boosted = new ProcessRow(9, "encoder.exe", 20, 100, null, false, 0, 0, null, null, 0, 0, false) { BusyCpuPercent = 10 };
        var verdict = VerdictEngine.Evaluate(new VerdictInput(null, null, null, 90, boosted, [], []));
        Assert.DoesNotContain(verdict.Findings, item => item.Title.Contains("encoder.exe"));
        var busy = boosted with { BusyCpuPercent = 30 };
        var contended = VerdictEngine.Evaluate(new VerdictInput(null, null, null, 90, busy, [], []));
        Assert.Contains(contended.Findings, item => item.Title == "CPU 90% busy, encoder.exe is 30% busy");
    }

    [Fact]
    public void CpuWaitDoesNotAssignBusiestCoreInterruptsToAnAggregateDriver()
    {
        var drivers = new List<DriverRow> { new("nvlddmkm.sys", "NVIDIA", 5000, 0, 30, 0.4, 0.4) };
        var row = Row() with { CpuWaitP99Ms = 6, CpuWaitLongestMs = 9 };
        var verdict = VerdictEngine.Evaluate(new VerdictInput(Target(), row, null, 97, null, drivers, []) { KernelMaxCoreInterruptPercent = 40 });
        var finding = Assert.Single(verdict.Findings, item => item.Title == "game.exe's CPU-ready wait p99 estimate: 6.0 ms");
        Assert.StartsWith("Check Interrupts:", finding.Detail);
        Assert.Contains("nvlddmkm.sys", finding.Detail);
        Assert.Contains("contribution to that CPU is unknown", finding.Detail);
        var interrupts = Assert.Single(verdict.Findings, item => item.Title.Contains("DPC/ISR kept the busiest CPU"));
        Assert.DoesNotContain("mostly", interrupts.Title);
        Assert.Contains("not necessarily responsible", interrupts.Detail);
    }

    [Fact]
    public void VerdictLeadsWithWhatTheUserFeelsAndAttachesTheConcurrentCondition()
    {
        var hitch = new HitchEvent(DateTime.Now, 42, "game.exe", 120, 7, [new HitchCause(CauseKind.Paging, "12 hard page faults", 20, true)]);
        var system = new OverlayTelemetry { CommitPercentAvailable = true, CommitPercent = 99 };
        var hitches = Enumerable.Repeat(hitch, 5).ToList();
        var verdict = VerdictEngine.Evaluate(new VerdictInput(Target(), Row(), system, 30, null, [], hitches));
        Assert.StartsWith("5 hitches in 10 s", verdict.Headline);
        Assert.EndsWith("Also observed: Memory commit at 99%. This does not establish a cause.", verdict.Detail);
    }

    [Fact]
    public void HitchUsesMeasuredTargetCpuWaitOverOverlayWakeProbe()
    {
        var hitch = new FrameHitch(0, 60 * Ms, 60, 7);
        var context = new SecondContext(0, 20, 95, "encoder.exe", 60, 5) { TargetCpuWaitLongestMs = 8 };
        var result = HitchCorrelator.Correlate(hitch, 42, "game", [], _ => Gpu, context);
        var cause = Assert.Single(result.Causes);
        Assert.Equal(CauseKind.CpuContention, cause.Kind);
        Assert.Contains("waited up to 8.0 ms for a free core", cause.Text);
    }

    [Fact]
    public void SaturatedThreadIsNotBlamedWhenGpuBound()
    {
        var verdict = VerdictEngine.Evaluate(new VerdictInput(Target("GPU"), Row(busiest: 97), null, 40, null, [], []));
        Assert.DoesNotContain(verdict.Findings, finding => finding.Title.Contains("one CPU thread"));

        var hitch = new FrameHitch(0, 60 * Ms, 60, 7);
        var result = HitchCorrelator.Correlate(hitch, 42, "game", [], _ => Gpu, new SecondContext(0, 99, 30, null, 0, 0.4, GpuBound: true));
        Assert.Equal(CauseKind.AppSide, Assert.Single(result.Causes).Kind);
    }

    [Fact]
    public void SingleThreadBottleneckAndHitchesAreExplained()
    {
        var hitch = new HitchEvent(DateTime.Now, 42, "game.exe", 80, 7, [new HitchCause(CauseKind.Paging, "12 hard page faults", 20, true)]);
        var verdict = VerdictEngine.Evaluate(new VerdictInput(Target("CPU"), Row(busiest: 97), null, 40, null, [], [hitch]));
        Assert.Contains(verdict.Findings, finding => finding.Title.Contains("saturated CPU thread (97%)") &&
            finding.Detail.Contains("Frame caps, waiting or spinning can keep a thread busy"));
        Assert.Contains(verdict.Findings, finding => finding.Title == "1 hitch in 10 s, associated with page faults");
    }

    [Fact]
    public void RecordingRoundTripsAndCompares()
    {
        var directory = Path.Combine(Path.GetTempPath(), "rm-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var recorder = new SessionRecorder(directory);
            var path = recorder.Start("game.exe");
            var start = new DateTime(2026, 1, 1, 12, 0, 0);
            for (var second = 0; second < 60; second++)
            {
                var hitches = second % 10 == 0
                    ? new List<HitchEvent> { new(start, 42, "game.exe", 50, 7, [new HitchCause(CauseKind.Driver, "x", 3, true)]) }
                    : [];
                var snapshot = new MonitorSnapshot(start.AddSeconds(second), Target(), null, 40, [Row()], [], hitches, hitches.Count,
                    new Verdict(Severity.Good, 0, "ok", "", []), new CollectorStatus(false, true, null, 0, 0, 1, 100));
                recorder.Write(snapshot);
            }

            recorder.Stop();
            var before = RecordingSummary.Load(path)!;
            Assert.Equal(6, before.Hitches);
            Assert.Equal(6, before.HitchesPerMinute, 3);
            Assert.Equal(144, before.AverageFps!.Value, 3);
            Assert.Equal(("Driver", 6), before.HitchCauses.Single());

            var after = before with { HitchesPerMinute = 1, AverageFps = 160 };
            var rows = RecordingComparison.Compare(before, after);
            Assert.True(rows.Single(row => row.Metric == "Hitches per minute").Improved);
            Assert.Null(rows.Single(row => row.Metric == "Average frame / Present rate (/s)").Improved);
            Assert.Null(rows.Single(row => row.Metric == "Average latency (ms)").Improved);

            Assert.Contains(before.Metrics, metric => metric.Group == "CPU" && metric.Name == "Total CPU (avg)");
            Assert.Contains(before.Metrics, metric => metric.Group.StartsWith(RecordingMetrics.ProcessGroupPrefix, StringComparison.Ordinal));
            var worse = after with
            {
                Metrics = before.Metrics.Select(metric => metric.Name == "Total CPU (avg)" ? metric with { Value = metric.Value * 2 + 10 } : metric).ToArray(),
            };
            var detail = RecordingComparison.Compare(before, worse);
            var cpu = detail.Single(row => row.Group == "CPU" && row.Metric == "Total CPU (avg)");
            Assert.False(cpu.Improved);
            Assert.True(cpu.Notable);
            Assert.True(detail.Count > 20);
            Assert.All(detail.Where(row => row.Group != ComparisonRow.SummaryGroup && row.Metric != "Total CPU (avg)"), row => Assert.Null(row.Improved));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void OverlayPipeLineParses()
    {
        var telemetry = OverlayPipeClient.Parse("""{"wakeLatencyMs":0.9,"wakeLatencyAvailable":true,"bound":"GPU","frameProcessId":28748,"vramUsedMB":6413.5,"cpuClockMHz":5400,"networkReceiveMbps":12.5,"networkFlowAvailable":true,"networkFlowReceiveMbps":8.25,"networkFlowTransmitMbps":1.75,"networkFlowPeer":"192.0.2.1","networkFlowStatus":"Tracking foreground-app network flows","networkFlowLostEvents":2,"peerRttAvailable":false,"peerRttStatus":"Collecting samples","unknownField":1}""")!;
        Assert.Equal(0.9, telemetry.WakeLatencyMs);
        Assert.True(telemetry.WakeLatencyAvailable);
        Assert.Equal("GPU", telemetry.Bound);
        Assert.Equal(28748u, telemetry.FrameProcessId);
        Assert.Equal(6413.5, telemetry.VramUsedMB);
        Assert.Equal(5400, telemetry.CpuClockMHz);
        Assert.Equal(12.5, telemetry.NetworkReceiveMbps);
        Assert.True(telemetry.NetworkFlowAvailable);
        Assert.Equal(8.25, telemetry.NetworkFlowReceiveMbps);
        Assert.Equal(1.75, telemetry.NetworkFlowTransmitMbps);
        Assert.Equal("192.0.2.1", telemetry.NetworkFlowPeer);
        Assert.Equal("Tracking foreground-app network flows", telemetry.NetworkFlowStatus);
        Assert.Equal(2UL, telemetry.NetworkFlowLostEvents);
        Assert.Equal("Collecting samples", telemetry.PeerRttStatus);
        Assert.Null(OverlayPipeClient.Parse("not json"));
    }

    [Fact]
    public void KernelPathsMapToWin32()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Assert.Equal(Path.Combine(windows, @"system32\drivers\tcpip.sys"), DriverResolver.ToWin32Path(@"\SystemRoot\system32\drivers\tcpip.sys"));
        Assert.Equal(@"C:\x\y.sys", DriverResolver.ToWin32Path(@"\??\C:\x\y.sys"));
    }
}
