using ResponsivenessManager.Core.Collectors;

namespace ResponsivenessManager.Tests;

public sealed class DriverFilterEventTimeCaptureTests
{
    private static DriverFilterEventTimeCapture Create(int pending = 8, int snapshots = 8, int routines = 8, int cores = 8) =>
        new(0, 100, pending, snapshots, routines, cores);

    [Fact]
    public void KernelGroupsOutOfOrderCompletionsIntoRoutineAndCoreStats()
    {
        var capture = Create();
        capture.AddInterrupt(90, new(KernelEventKind.Isr, 1, 2, 1, 7, 300));
        capture.AdvanceKernel(95);
        capture.AddInterrupt(20, new(KernelEventKind.Dpc, 1, 0.2, 0, 8, 200));
        capture.AddInterrupt(60, new(KernelEventKind.Dpc, 1, 2, 0, 9, 100));
        capture.AddInterrupt(100, new(KernelEventKind.Dpc, 2, 4, 1, 10, 400));

        var result = capture.AdvanceKernel(200);
        Assert.Equal(2, result.Seconds.Count);
        var first = result.Seconds[0];
        var routine = first.Window.Routines[1];
        Assert.Equal((2, 1), (routine.DpcCount, routine.IsrCount));
        Assert.Equal(4.2, routine.TotalMs, 8);
        Assert.Equal(2, routine.LongestMs);
        Assert.Equal(100, routine.LongestEndTicks);
        Assert.Equal(0, routine.LongestCpu);
        Assert.Equal(9, routine.LongestProcessId);
        Assert.Equal(2, routine.Buckets[4]);
        Assert.Equal(2.2, first.Window.CoreInterruptMs[0], 8);
        Assert.Equal(2, first.Window.CoreInterruptMs[1]);
        Assert.Equal(1, result.Seconds[1].Window.Routines[2].DpcCount);
        Assert.False(result.IsPartial);
    }

    [Fact]
    public void FilterIsIndependentAndRequiresExplicitProgressBeforeEvenEmptySeconds()
    {
        var capture = Create();
        capture.AddFilter(70, new(1, 12, 9));
        capture.AddFilter(20, new(1, 1, -1, true));
        Assert.Equal(2, capture.AdvanceKernel(200).Seconds.Count);
        var noProgress = capture.AdvanceFilter(300);
        Assert.False(noProgress.ProgressObserved);
        Assert.Empty(noProgress.Seconds);
        Assert.Equal(0, capture.FilterWatermarkTicks);

        capture.ObserveFilterProgress(200);
        var result = capture.AdvanceFilter(300);
        Assert.True(result.ProgressObserved);
        Assert.Equal(200, capture.FilterWatermarkTicks);
        Assert.Equal(2, result.Seconds.Count);
        var stats = result.Seconds[0].Window.FilterRoutines[1];
        Assert.Equal(2, stats.Count);
        Assert.Equal(13, stats.TotalMs);
        Assert.Equal(1, stats.PostOperationMs);
        Assert.Equal(2, stats.SlowCount);
        Assert.Equal(1, stats.VerySlowCount);
        Assert.Equal(12, stats.LongestMs);
        Assert.Equal(9, stats.LongestProcessId);
        Assert.Empty(result.Seconds[1].Window.FilterRoutines);
        Assert.False(result.IsPartial);
    }

    [Fact]
    public void KeyLimitsPreserveOtherDimensionAndReportPartialPerSecond()
    {
        var capture = Create(routines: 1, cores: 1);
        capture.AddInterrupt(1, new(KernelEventKind.Dpc, 1, 1, 0, 1, 1));
        var routineDropped = capture.AddInterrupt(2, new(KernelEventKind.Isr, 2, 2, 0, 1, 2));
        var coreDropped = capture.AddInterrupt(3, new(KernelEventKind.Dpc, 1, 3, 1, 1, 3));
        Assert.True(routineDropped.RoutineLimitExceeded);
        Assert.False(routineDropped.CoreLimitExceeded);
        Assert.True(coreDropped.CoreLimitExceeded);
        var batch = capture.AdvanceKernel(100);
        var second = Assert.Single(batch.Seconds);
        Assert.True(batch.IsPartial);
        Assert.Equal(1, second.RoutineLimitEvents);
        Assert.Equal(1, second.CoreLimitEvents);
        Assert.Equal(4, second.Window.Routines[1].TotalMs);
        Assert.Equal(3, second.Window.CoreInterruptMs[0]);

        capture.AddFilter(1, new(3, 1, 1));
        Assert.True(capture.AddFilter(2, new(4, 2, 1)).RoutineLimitExceeded);
        capture.ObserveFilterProgress(100);
        var filter = capture.AdvanceFilter(100);
        Assert.True(filter.IsPartial);
        Assert.Single(Assert.Single(filter.Seconds).Window.FilterRoutines);
    }

    [Fact]
    public void LateWindowCapacityAndResetAreReportedIndependently()
    {
        var capture = Create(pending: 1, snapshots: 1);
        capture.AddInterrupt(200, new(KernelEventKind.Dpc, 1, 1, 0, 1, 1));
        Assert.Equal(EventTimeAddResult.CapacityExceeded,
            capture.AddInterrupt(100, new(KernelEventKind.Dpc, 1, 1, 0, 1, 1)).Delivery);
        var jump = capture.AdvanceKernel(400);
        Assert.Equal(3, jump.OmittedWindows);
        Assert.Equal(1, jump.CapacityRejectedEvents);
        Assert.True(jump.IsPartial);
        Assert.Equal(EventTimeAddResult.Late,
            capture.AddInterrupt(100, new(KernelEventKind.Dpc, 1, 1, 0, 1, 1)).Delivery);
        Assert.Equal(1, capture.AdvanceKernel(400).LateEvents);

        capture.AddFilter(1, new(5, 2, 7));
        var reset = capture.ResetFilter(150);
        Assert.Equal(1, reset.DroppedPendingWindows);
        Assert.Equal(2, reset.SkippedWindows);
        var unavailable = capture.AdvanceFilter(500);
        Assert.Empty(unavailable.Seconds);
        Assert.True(unavailable.TraceHealthReset);
        Assert.False(unavailable.ProgressObserved);
        capture.ObserveFilterProgress(300);
        var recovered = capture.AdvanceFilter(300);
        Assert.Equal(200, Assert.Single(recovered.Seconds).StartTicks);
        Assert.Empty(recovered.Seconds[0].Window.FilterRoutines);
        Assert.Equal(400, capture.KernelWatermarkTicks);
    }

    [Fact]
    public void InvalidPayloadsAndRegressingProgressAreRejected()
    {
        var capture = Create();
        Assert.Throws<ArgumentOutOfRangeException>(() => capture.AddInterrupt(0, new(KernelEventKind.DiskIo, 1, 1, 0, 0, 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => capture.AddInterrupt(0, new(KernelEventKind.Dpc, 1, double.NaN, 0, 0, 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => capture.AddFilter(0, new(1, -1, 0)));
        capture.ObserveFilterProgress(100);
        Assert.Throws<ArgumentOutOfRangeException>(() => capture.ObserveFilterProgress(99));
    }
}
