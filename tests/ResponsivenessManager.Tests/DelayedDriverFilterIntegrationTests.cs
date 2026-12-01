using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Analysis;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.ResourceMonitor;

namespace ResponsivenessManager.Tests;

public sealed class DelayedDriverFilterIntegrationTests
{
    private const long S = TimeSpan.TicksPerSecond;
    private static DriverInfo Resolve(ulong _) => new("driver.sys", "Driver");

    [Fact]
    public void CollectorCoordinatorRequiresIndependentProgressAndEmitsEachSecondOnce()
    {
        var capture = new DriverFilterCaptureCoordinator();
        capture.Finish(0, true, true);
        var kernel = capture.KernelGeneration;
        var filter = capture.FilterGeneration;
        capture.AddInterrupt(S / 2, kernel, new(KernelEventKind.Dpc, 1, 2, 0, 7, 42));
        capture.AddFilter(S / 2, filter, new(2, 3, 7));
        capture.ObserveKernel(3 * S, kernel);

        var first = capture.Finish(3 * S, true, true);
        Assert.Equal(1, Assert.Single(first.Kernel).Window.Routines[1].DpcCount);
        Assert.Empty(first.Filter);
        Assert.Empty(capture.Finish(3 * S, true, true).Kernel);

        capture.AddFilter(2 * S, filter, null);
        var delivered = capture.Finish(3 * S, true, true);
        Assert.Equal(3, Assert.Single(delivered.Filter).Window.FilterRoutines[2].TotalMs);
        Assert.Empty(capture.Finish(3 * S, true, true).Filter);
    }

    [Fact]
    public void LateDeliveryAndHealthLossResetOnlyAffectedStreamAndRejectOldGeneration()
    {
        var capture = new DriverFilterCaptureCoordinator();
        capture.Finish(0, true, true);
        var kernel = capture.KernelGeneration;
        var filter = capture.FilterGeneration;
        capture.ObserveKernel(3 * S, kernel);
        Assert.Single(capture.Finish(3 * S, true, true).Kernel);
        capture.AddInterrupt(S / 2, kernel, new(KernelEventKind.Isr, 1, 1, 0, 1, 1));
        var late = capture.Finish(3 * S, true, true);
        Assert.NotNull(late.KernelIssue);
        Assert.Empty(late.Kernel);
        Assert.Null(late.FilterIssue);
        Assert.NotEqual(kernel, capture.KernelGeneration);
        Assert.Equal(filter, capture.FilterGeneration);
        capture.AddInterrupt(4 * S, kernel, new(KernelEventKind.Dpc, 1, 1, 0, 1, 1));
        capture.ObserveKernel(6 * S, capture.KernelGeneration);
        Assert.Empty(Assert.Single(capture.Finish(6 * S, true, true).Kernel).Window.Routines);

        var loss = capture.Finish(6 * S, true, false);
        Assert.NotNull(loss.FilterIssue);
        Assert.NotEqual(filter, capture.FilterGeneration);
        Assert.Empty(capture.Finish(7 * S, true, true).Filter);
    }

    [Fact]
    public void RollupDeduplicatesBinsClearsGapsAndExpiresWithoutFabricatingFilterProgress()
    {
        var rollup = new DelayedDriverFilterRollup();
        var first = Second(0, 10, 4);
        rollup.Update(2 * S, true, [first], true, [first], Resolve);
        Assert.Equal(10, Assert.Single(rollup.DriverRows).DpcPerSecond);
        Assert.Equal(4, Assert.Single(rollup.FilterRows).CallbacksPerSecond);
        Assert.Equal(1, rollup.CorePercent(1)![0]);

        rollup.Update(2 * S + 1, true, [first], true, [first], Resolve);
        Assert.Equal(10, Assert.Single(rollup.DriverRows).DpcPerSecond);
        Assert.Equal(4, Assert.Single(rollup.FilterRows).CallbacksPerSecond);
        var gap = Second(2 * S, 2, 1);
        rollup.Update(3 * S, true, [gap], true, [gap], Resolve);
        Assert.Equal(2, Assert.Single(rollup.DriverRows).DpcPerSecond);
        Assert.Equal(1, Assert.Single(rollup.FilterRows).CallbacksPerSecond);
        rollup.Update(9 * S, true, [], true, [], Resolve);
        Assert.Null(rollup.DriverEnd);
        Assert.Null(rollup.FilterEnd);
        Assert.Null(rollup.CorePercent(1));
    }

    [Fact]
    public void PartialOrLossDiscardsRollingEstimates()
    {
        var rollup = new DelayedDriverFilterRollup();
        rollup.Update(S, true, [Second(0, 3, 3)], true, [Second(0, 3, 3)], Resolve);
        rollup.Update(2 * S, true, [Second(S, 1, 1) with { RoutineLimitEvents = 1 }],
            false, [], Resolve);
        Assert.Empty(rollup.DriverRows);
        Assert.Empty(rollup.FilterRows);
        Assert.Null(rollup.DriverEnd);
        Assert.Null(rollup.FilterEnd);
    }

    [Fact]
    public void IoLatestSnapshotLatchesAcrossFastTicksButExpiresAndInvalidates()
    {
        var io = new KernelIoSnapshot(1, 0, S, S, new KernelWindow(), 0, 0, 0);
        var current = MonitorEngine.SelectIoSnapshot(null, [io], 2 * S, false);
        Assert.Same(io, current);
        Assert.Same(io, MonitorEngine.SelectIoSnapshot(current, [], 2 * S + S / 4, false));
        Assert.Null(MonitorEngine.SelectIoSnapshot(current, [], 6 * S + 1, false));
        Assert.Null(MonitorEngine.SelectIoSnapshot(current, [io], 2 * S, true));
    }

    [Fact]
    public void StalledIoClearsRollingRowsAndResumesOnlyFromNewData()
    {
        var files = new RollingActivity<(int, string, int?)>(TimeSpan.FromMinutes(1));
        var endpoints = new RollingActivity<(int, string)>(TimeSpan.FromMinutes(1));
        var window = new KernelWindow();
        window.Files[(1, "file", 0)] = new FileIoStats { Count = 1, ReadBytes = 20 };
        window.Endpoints[(1, "peer")] = new NetworkBytes { Received = 30 };
        var io = new KernelIoSnapshot(1, 0, S, S, window, 0, 0, 0);
        MonitorEngine.AddIoActivity(files, endpoints, [io], (_, _) => true);
        Assert.Equal(1, files.Seconds(2 * S));
        Assert.Equal(1, endpoints.Seconds(2 * S));
        var fresh = MonitorEngine.SelectIoSnapshot(io, [], 2 * S + S / 4, false);
        MonitorEngine.ClearIoActivityWhenUnavailable(files, endpoints, fresh);
        Assert.Equal(1, files.Seconds(2 * S));

        var stale = MonitorEngine.SelectIoSnapshot(io, [], 6 * S + 1, false);
        MonitorEngine.ClearIoActivityWhenUnavailable(files, endpoints, stale);
        Assert.Equal(0, files.Seconds(6 * S + 1));
        Assert.Equal(0, endpoints.Seconds(6 * S + 1));
    }

    [Fact]
    public void IoPartialLateGapAndGenerationChangesAreDiscontinuities()
    {
        var io = new KernelIoSnapshot(1, S, 2 * S, 2 * S, new KernelWindow(), 0, 0, 0);
        Assert.False(MonitorEngine.HasIoDiscontinuity([io], S, 1));
        Assert.True(MonitorEngine.HasIoDiscontinuity([io with { DroppedInWindow = 1 }], S, 1));
        Assert.True(MonitorEngine.HasIoDiscontinuity([io with { LateSinceReset = 1 }], S, 1));
        Assert.True(MonitorEngine.HasIoDiscontinuity([io with { BeyondRetentionSinceReset = 1 }], S, 1));
        Assert.True(MonitorEngine.HasIoDiscontinuity([io], 0, 1));
        Assert.True(MonitorEngine.HasIoDiscontinuity([io], S, 2));
        Assert.True(MonitorEngine.HasIoDiscontinuity([io, io with { StartTicks = 3 * S, EndTicks = 4 * S, WatermarkTicks = 4 * S }], S, 1));
    }

    [Fact]
    public void MissingDriverWindowDoesNotBecomeZeroDefenderInterruptActivity()
    {
        var snapshot = new MonitorSnapshot(DateTime.Now, null, null, 0, [], [], [], 0,
            new(Severity.Good, 0, "", "", []), new(false, true, null, 0, 0, 0, 0), SampleSeconds: 1)
        {
            DefenderDriverInventory = new(DateTime.Now, [new("WdFilter.sys", "Running")], null),
        };
        var evidence = DefenderPerformance.Observe(snapshot);
        Assert.Null(evidence.CurrentInterruptMs);
        Assert.Null(evidence.Drivers.Single(row => row.Image == "WdFilter.sys").InterruptMsPerSecond);
    }

    private static DriverFilterSecond Second(long start, int count, int filterCount)
    {
        var window = new KernelWindow();
        window.Routines.Add(1, new RoutineStats { DpcCount = count, TotalMs = 10 });
        window.CoreInterruptMs.Add(0, 10);
        window.FilterRoutines.Add(2, new FilterRoutineStats { Count = filterCount, TotalMs = filterCount });
        return new(start, start + S, window, 0, 0);
    }
}
