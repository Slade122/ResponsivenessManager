using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Hardware;
using ResponsivenessManager.Core.Recording;
using ResponsivenessManager.Core.ResourceMonitor;
using ResponsivenessManager.Services;
using System.Text.Json;

namespace ResponsivenessManager.Tests;

public sealed class CpuProcessUsageTests
{
    private const long Second = TimeSpan.TicksPerSecond;
    private static readonly ProcessIdentity Root = new(100, 1000, "app");
    private static ProcessSample Sample(int id, long birth, int parent = 0) =>
        new(id, "app", 0, 0, 0, 0, 0, 0, 0, 0, 0, birth, ParentProcessId: parent);
    private static CpuApplicationCapture Capture(params CpuLogicalProcessorId[] processors)
    {
        var capture = new CpuApplicationCapture(Root, processors, 100 * Second);
        capture.Observe([Sample(100, 1000)]);
        return capture;
    }
    private static void Switch(CpuApplicationCapture capture, int cpu, int oldThread, int process, int thread, double seconds) =>
        capture.Switch(cpu, oldThread, process, thread, (long)(seconds * Second), (long)(seconds * Second));
    private static ProcessRow Row(int id, double total, double? user, double? kernel) =>
        new(id, $"process-{id}", total, 0, null, false, 0, 0, null, null, 0, 0, false)
        { UserCpuPercent = user, KernelCpuPercent = kernel };

    [Fact]
    public void LegacyCpuPreferencesKeepTheirExistingTimeDisplay()
    {
        var settings = JsonSerializer.Deserialize("""{"CpuUserKernelOverlay":false,"CpuTopProcessCount":0}""",
            SettingsJsonContext.Default.AppSettings)!;
        Assert.False(settings.CpuShowUser ?? settings.CpuUserKernelOverlay);
        Assert.False(settings.CpuShowKernel ?? settings.CpuUserKernelOverlay);
        Assert.DoesNotContain("CpuTopProcessCount", JsonSerializer.Serialize(settings, SettingsJsonContext.Default.AppSettings));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void CpuTimeVisibilityAndProcessListTogglePersistIndependently(bool user, bool kernel)
    {
        var settings = new AppSettings { CpuShowUser = user, CpuShowKernel = kernel, CpuTopProcesses = false };
        var json = JsonSerializer.Serialize(settings, SettingsJsonContext.Default.AppSettings);
        var restored = JsonSerializer.Deserialize(json, SettingsJsonContext.Default.AppSettings)!;
        Assert.Equal(user, restored.CpuShowUser);
        Assert.Equal(kernel, restored.CpuShowKernel);
        Assert.False(restored.CpuTopProcesses);
    }

    [Fact]
    public void CpuComponentsUseMatchingIntervalsAndRejectResets()
    {
        var user = ProcessSampler.CpuComponent(1500, 1000, 1000, 4);
        var kernel = ProcessSampler.CpuComponent(750, 250, 1000, 4);
        Assert.Equal(12.5, user);
        Assert.Equal(25, user + kernel);
        Assert.Null(ProcessSampler.CpuComponent(5, 10, 1000, 4));
        Assert.Null(ProcessSampler.CpuComponent(15, 10, 0, 4));
    }

    [Fact]
    public void CycleTotalIsSplitByTickRatioAndUnknownWithoutTicks()
    {
        Assert.Equal((0.375, 0.125), ProcessSampler.SplitByTime(0.5, 3, 1));
        Assert.Equal((null, null), ProcessSampler.SplitByTime(0.05, 0, 0));
        Assert.Equal((0, 0), ProcessSampler.SplitByTime(0, 0, 0));
        Assert.Equal((null, null), ProcessSampler.SplitByTime(0.4, null, 0.5));
    }

    [Fact]
    public void UtilityPreservesBoostAndBoundsTheBusyTimeFactor()
    {
        Assert.Equal((50.0, (double?)1.25), CpuPerformanceCounters.UtilityLoad(40, 50));
        Assert.Equal((130.0, (double?)1.625), CpuPerformanceCounters.UtilityLoad(80, 130));
        Assert.Equal((40.0, (double?)null), CpuPerformanceCounters.UtilityLoad(40, null));
        Assert.Equal((3.0, (double?)null), CpuPerformanceCounters.UtilityLoad(0, 3));
        Assert.Equal((90.0, (double?)CpuPerformanceCounters.MaximumUtilityScale), CpuPerformanceCounters.UtilityLoad(1, 90));
        Assert.Equal((20.0, (double?)null), CpuPerformanceCounters.UtilityLoad(null, 20));
    }

    [Fact]
    public void UserKernelSplitAddsUpToTheLoadAndIsUnknownWithoutARatio()
    {
        Assert.Equal(((double?)37.5, (double?)12.5), CpuPerformanceCounters.SplitLoad(50, 30, 10));
        Assert.Equal(((double?)0, (double?)0), CpuPerformanceCounters.SplitLoad(0, 0, 0));
        Assert.Equal(((double?)null, (double?)null), CpuPerformanceCounters.SplitLoad(10, 0, 0));
        Assert.Equal(((double?)7.5, (double?)2.5), CpuPerformanceCounters.SplitLoad(10, 0, 0, 0.75));
        Assert.Equal(((double?)null, (double?)null), CpuPerformanceCounters.SplitLoad(10, null, 3));
    }

    [Fact]
    public void ProcessUtilityKeepsBusyTimeAndTheBusiestThreadUnscaled()
    {
        var scaled = Assert.Single(MonitorEngine.ToUtility([new ProcessSample(1, "a", 90, 60, 1, 0, 0, 0, 1, 1, 0) { UserCpuPercent = 50, KernelCpuPercent = null }], 1.5));
        Assert.Equal((100.0, 60.0, 75.0, (double?)null, (double?)90), (scaled.CpuPercent, scaled.BusiestThreadPercent, scaled.UserCpuPercent!.Value, scaled.KernelCpuPercent, scaled.BusyCpuPercent));
    }

    [Fact]
    public void CycleSharesScaledByMachineUtilityAddUpToTheHeadline()
    {
        var scale = MonitorEngine.ProcessUtilityScale(30, 20, 9);
        Assert.Equal(1.5, scale);
        ProcessSample[] samples = [new(1, "a", 12, 0, 1, 0, 0, 0, 1, 1, 0) { BusyCpuPercent = 12 }, new(2, "b", 8, 0, 1, 0, 0, 0, 1, 1, 0) { BusyCpuPercent = 8 }];
        Assert.Equal(30, MonitorEngine.ToUtility(samples, scale).Sum(sample => sample.CpuPercent), 6);
        Assert.Equal(1.2, MonitorEngine.ProcessUtilityScale(30, null, 1.2));
        Assert.Null(MonitorEngine.ProcessUtilityScale(30, 0, null));
        Assert.Equal(CpuPerformanceCounters.MinimumUtilityScale, MonitorEngine.ProcessUtilityScale(1, 50, null));
    }

    [Fact]
    public void OverlayIsUnknownWithoutAMatchingIntervalAndNeverExceedsTheCoreLoad()
    {
        var core = new CpuLogicalProcessorId(0, 0);
        var other = new CpuLogicalProcessorId(0, 1);
        var frame = new CpuApplicationFrame(Root, 1000, 1, new Dictionary<CpuLogicalProcessorId, double?> { [core] = 40, [other] = 10 }, null) { Total = 20 };
        var unknown = MonitorEngine.ToUtility(frame, null);
        Assert.All(unknown.Processors.Values, value => Assert.Null(value));
        Assert.Null(unknown.Total);
        Assert.Contains("waiting for matching CPU counter intervals", unknown.Status);
        var scaled = MonitorEngine.ToUtility(frame, (1.5, new() { [core] = (2.0, 70.0) }));
        Assert.Equal(70, scaled.Processors[core]);
        Assert.Null(scaled.Processors[other]);
        // A processor without a utility factor must not pass busy time through as utility.
        Assert.Null(MonitorEngine.ToUtility(frame, (1.5, new() { [core] = (null, 70.0) })).Processors[core]);
        Assert.Equal(30, scaled.Total);
    }

    [Fact]
    public void OverlayScaleUsesTheCompleteOverlappingSecond()
    {
        var core = new CpuLogicalProcessorId(0, 0);
        MonitorEngine.UtilityScaleSample[] samples =
        [
            new(0, 500, 1, new() { [core] = (1, 20) }),
            new(500, 1000, 2, new() { [core] = (2, 60) }),
            new(1000, 2000, 3, new() { [core] = (3, 80) }),
        ];
        var scales = MonitorEngine.UtilityScalesForWindow(samples, 1250)!.Value;
        Assert.Equal(2, scales.Machine);
        Assert.Equal((2.0, 55.0), scales.Processors[core]);
        Assert.Null(MonitorEngine.UtilityScalesForWindow(samples.Skip(1), 1250));
    }

    [Fact]
    public void OverlayWithholdsProcessorScaleWhenAnyPartOfTheWindowIsMissing()
    {
        var core = new CpuLogicalProcessorId(0, 0);
        MonitorEngine.UtilityScaleSample[] samples =
        [
            new(0, 500, 1, new() { [core] = (1, 20) }),
            new(500, 2000, 2, new() { [core] = (null, 60) }),
        ];
        var scales = MonitorEngine.UtilityScalesForWindow(samples, 1000)!.Value;
        Assert.Equal(1.5, scales.Machine);
        Assert.Null(scales.Processors[core].Scale);
        Assert.Equal(40, scales.Processors[core].Load);
    }

    [Fact]
    public void TopCountRanksAllProcessesByTheSelectedCpuComponent()
    {
        ProcessRow[] rows = [Row(1, 30, 29, 1), Row(2, 40, 2, 38), Row(3, 10, 5, 5), Row(4, double.NaN, null, null)];
        Assert.Equal(new[] { 2, 1 }, CpuProcessUsage.Top(rows, 2, CpuProcessMetric.Total).Select(row => row.ProcessId));
        Assert.Equal(1, Assert.Single(CpuProcessUsage.Top(rows, 1, CpuProcessMetric.User)).ProcessId);
        Assert.Equal(2, Assert.Single(CpuProcessUsage.Top(rows, 1, CpuProcessMetric.Kernel)).ProcessId);
        Assert.Equal(3, CpuProcessUsage.Top(rows, int.MaxValue, CpuProcessMetric.User).Count);
        Assert.Throws<ArgumentOutOfRangeException>(() => CpuProcessUsage.Top(rows, 0, CpuProcessMetric.Total));
        ProcessRow[] busy = [Row(1, 30, null, null) with { BusyCpuPercent = 10 }, Row(2, 20, null, null) with { BusyCpuPercent = 25 }];
        Assert.Equal(2, Assert.Single(CpuProcessUsage.Top(busy, 1, CpuProcessMetric.Busy)).ProcessId);
    }

    [Fact]
    public void CycleFloorRestoresExitedCyclesWithoutDraggingCalibrationDown()
    {
        Assert.Equal((100.0, (double?)100), ProcessSampler.CycleTotal(100, 1, null, exited: false));
        Assert.Equal((90.0, (double?)null), ProcessSampler.CycleTotal(90, 1, null, exited: true));
        // Exit or an unseen start/exit inside the interval: floor at calibration, keep calibration.
        Assert.Equal((100.0, (double?)100), ProcessSampler.CycleTotal(90, 1, 100, exited: true));
        Assert.Equal((100.0, (double?)100), ProcessSampler.CycleTotal(90, 1, 100, exited: false));
        var (total, calibration) = ProcessSampler.CycleTotal(105, 1, 100, exited: false);
        Assert.Equal(105, total);
        Assert.Equal(101, calibration!.Value, 6);
    }

    [Fact]
    public void FamilyIncludesDescendantsButRejectsReusedParentsAndRoots()
    {
        ProcessSample[] rows = [Sample(100, 1000), Sample(101, 1100, 100), Sample(102, 1200, 101),
            Sample(103, 1050, 101), Sample(201, 1400, 202), Sample(202, 1300, 201)];
        Assert.Equal(new[] { 100, 101, 102 }, CpuProcessUsage.Family(Root, rows).Select(process => process.ProcessId));
        Assert.Empty(CpuProcessUsage.Family(Root with { CreateTime = 500 }, rows));
    }

    [Fact]
    public void SchedulerResidencyFollowsMigrationAcrossProcessorGroups()
    {
        CpuLogicalProcessorId first = new(0, 0), second = new(1, 0);
        var capture = Capture(first, second);
        Switch(capture, 0, 0, 100, 1, 100);
        Switch(capture, 1, 0, 999, 2, 100);
        Switch(capture, 0, 1, 999, 3, 100.5);
        Switch(capture, 1, 2, 100, 1, 100.5);
        Switch(capture, 0, 3, 999, 3, 102);
        var frame = capture.Snapshot(103 * Second)!;
        Assert.Null(frame.Status);
        Assert.Equal(50, frame.Processors[first]);
        Assert.Equal(50, frame.Processors[second]);
        var aligned = Capture(first);
        Switch(aligned, 0, 0, 100, 1, 100);
        Switch(aligned, 0, 1, 100, 1, 102);
        Assert.Equal(498000, aligned.Snapshot(103 * Second, monotonicMilliseconds: 500000)!.Milliseconds);
    }

    [Fact]
    public void ShortLivedChildrenCountAndReusedPidsDoNotInheritMembership()
    {
        CpuLogicalProcessorId cpu = new(0, 0);
        var capture = Capture(cpu);
        Switch(capture, 0, 0, 999, 2, 100);
        capture.ProcessStarted(101, 100, (long)(100.1 * Second));
        Switch(capture, 0, 2, 101, 11, 100.2);
        capture.ProcessStopped(101, (long)(100.8 * Second));
        Switch(capture, 0, 11, 999, 2, 100.8);
        capture.ProcessStarted(101, 999, (long)(100.9 * Second));
        Switch(capture, 0, 2, 101, 12, 100.9);
        Switch(capture, 0, 12, 999, 2, 102);
        Assert.Equal(60, capture.Snapshot(103 * Second)!.Processors[cpu]!.Value, 5);
    }

    [Fact]
    public void MissingTransitionsAndLostEventsProduceGapsNotZeros()
    {
        CpuLogicalProcessorId cpu = new(0, 0);
        var capture = Capture(cpu);
        Switch(capture, 0, 0, 100, 1, 100);
        Switch(capture, 0, 99, 999, 2, 101);
        Switch(capture, 0, 2, 999, 2, 102);
        Assert.Null(capture.Snapshot(103 * Second)!.Processors[cpu]);
        var lost = capture.Snapshot(104 * Second, "events lost")!;
        Assert.Equal("events lost", lost.Status);
        Assert.Null(lost.Processors[cpu]);
        Switch(capture, 0, 0, 100, 1, 105);
        Switch(capture, 0, 1, 100, 1, 106);
        Assert.Equal(100, capture.Snapshot(108 * Second)!.Processors[cpu]);
    }

    [Fact]
    public void IdleThreadIsKnownZeroEvenWithoutAResolvedProcessId()
    {
        CpuLogicalProcessorId cpu = new(0, 0);
        var capture = Capture(cpu);
        Switch(capture, 0, 0, -1, 0, 100);
        Switch(capture, 0, 0, -1, 0, 102);
        var frame = capture.Snapshot(103 * Second)!;
        Assert.Null(frame.Status);
        Assert.Equal(0, frame.Processors[cpu]);
    }

    [Fact]
    public void UnresolvedSwitchOwnersResolveFromThreadLifetimesWithoutInheritingReusedIds()
    {
        CpuLogicalProcessorId cpu = new(0, 0);
        var capture = Capture(cpu);
        capture.ObserveThreads([(7, 100, 90 * Second)]);
        Switch(capture, 0, 0, -1, 7, 100);
        Switch(capture, 0, 7, 999, 2, 100.5);
        capture.ThreadStopped(7, (long)(100.6 * Second));
        capture.ThreadStarted(7, 999, (long)(100.7 * Second));
        Switch(capture, 0, 2, -1, 7, 100.8);
        Switch(capture, 0, 7, 999, 2, 102);
        var frame = capture.Snapshot(103 * Second)!;
        Assert.Null(frame.Status);
        Assert.Equal(50, frame.Processors[cpu]!.Value, 5);
    }

    [Fact]
    public void ValuesAverageAttributedTimeAndGapOnlyWhenMostOfTheSecondIsUnknown()
    {
        CpuLogicalProcessorId cpu = new(0, 0), other = new(1, 0);
        var mostly = Capture(cpu, other);
        Switch(mostly, 0, 0, 100, 1, 100);
        Switch(mostly, 0, 1, -1, 8, 100.5);
        Switch(mostly, 0, 8, 999, 2, 100.9);
        Switch(mostly, 1, 0, 999, 3, 100);
        Switch(mostly, 0, 2, 999, 2, 102);
        Switch(mostly, 1, 3, 999, 3, 102);
        var frame = mostly.Snapshot(103 * Second)!;
        Assert.Equal(500 / 6d, frame.Processors[cpu]!.Value, 5);
        Assert.Equal(0, frame.Processors[other]);
        Assert.Equal(50 / 1.6, frame.Total!.Value, 5);
        var unknown = Capture(cpu, other);
        Switch(unknown, 0, 0, 100, 1, 100);
        Switch(unknown, 0, 1, -1, 8, 100.2);
        Switch(unknown, 1, 0, 100, 4, 100);
        Switch(unknown, 0, 8, 100, 1, 102);
        Switch(unknown, 1, 4, 100, 4, 102);
        frame = unknown.Snapshot(103 * Second)!;
        Assert.Null(frame.Processors[cpu]);
        Assert.Equal(100, frame.Processors[other]);
        Assert.Equal(100, frame.Total);
        Assert.Equal(100, ObservedAggregate.Mean([100, null]));
        Assert.Null(ObservedAggregate.Mean([100, null, null]));
        Assert.Equal(7, ObservedAggregate.Max([7, 3, null]));
        Assert.Equal(10, ObservedAggregate.Sum([7, 3, double.NaN]));
    }

    [Fact]
    public void HistoryDoesNotInventMissingCoreValuesAndClearsOnIdentityChange()
    {
        CpuLogicalProcessorId first = new(0, 0), second = new(1, 0);
        var history = new CpuApplicationHistory();
        history.Add(new(Root, 1000, 1, new Dictionary<CpuLogicalProcessorId, double?> { [first] = 50, [second] = null }, null));
        Assert.Null(history.Current(null, 1000));
        Assert.Equal(50, history.Current(first, 1000));
        Assert.Null(history.Current(first, 7000));
        history.Add(new(Root with { CreateTime = 2000 }, 2000, 1,
            new Dictionary<CpuLogicalProcessorId, double?> { [first] = 20 }, null));
        Assert.Single(history.Values(first, 2000));
        for (var index = 5; index < 205; index++)
            history.Add(new(Root with { CreateTime = 2000 }, index * 500, 1,
                new Dictionary<CpuLogicalProcessorId, double?> { [first] = 20 }, null));
        Assert.InRange(history.Values(first, 102000).Count, 1, 121);
    }
}
