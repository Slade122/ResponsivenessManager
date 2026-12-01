using ResponsivenessManager.Core.Collectors;

namespace ResponsivenessManager.Tests;

public class ReadyWaitTrackerTests
{
    private static readonly long Ms = TimeSpan.TicksPerMillisecond;

    [Fact]
    public void SwitchInReturnsWaitSinceReady()
    {
        var tracker = new ReadyWaitTracker();
        tracker.Ready(10, 1_000 * Ms);
        tracker.Ready(10, 1_002 * Ms);

        Assert.Equal(3, tracker.SwitchIn(10, 1_003 * Ms));
        Assert.Null(tracker.SwitchIn(10, 1_004 * Ms));
    }

    [Fact]
    public void UnseenStaleAndForgottenThreadsYieldNoWait()
    {
        var tracker = new ReadyWaitTracker();
        Assert.Null(tracker.SwitchIn(5, 10 * Ms));

        tracker.Ready(6, 0);
        Assert.Null(tracker.SwitchIn(6, 6_000 * Ms));

        tracker.Ready(7, 0);
        tracker.Forget(7);
        Assert.Null(tracker.SwitchIn(7, Ms));
        Assert.Equal(0, tracker.Pending);
    }

    [Fact]
    public void SwitchOutDiscardsReadyLeftByLostSwitchIn()
    {
        var tracker = new ReadyWaitTracker();
        tracker.Ready(10, 0);
        // Switch-in at 1 ms was lost; thread ran, then went to sleep.
        tracker.SwitchOut(10, stillReady: false, 3_000 * Ms);
        tracker.Ready(10, 3_500 * Ms);
        Assert.Equal(1, tracker.SwitchIn(10, 3_501 * Ms));

        tracker.SwitchOut(11, stillReady: true, 10 * Ms);
        Assert.Equal(2, tracker.SwitchIn(11, 12 * Ms));
    }

    [Fact]
    public void StatsReportTailAndLongWaits()
    {
        var stats = new ReadyWaitStats();
        for (var index = 0; index < 98; index++) stats.Add(0.02);
        stats.Add(5);
        stats.Add(20);

        Assert.Equal(2, stats.CountAtLeast(4));
        Assert.Equal(8, stats.PercentileMs(99));
        Assert.Equal(20, stats.PercentileMs(100));
        Assert.Equal(0.05, stats.PercentileMs(50));
        Assert.Null(new ReadyWaitStats().PercentileMs(99));
    }

    [Theory]
    [InlineData(0.72, 0.75)]
    [InlineData(0.91, 0.95)]
    [InlineData(1.02, 1.05)]
    public void PercentileDistinguishesCommonSubTwoMillisecondWaits(double wait, double expected)
    {
        var stats = new ReadyWaitStats();
        for (var index = 0; index < 100; index++) stats.Add(wait);
        stats.Add(3);

        Assert.Equal(expected, stats.PercentileMs(99));
    }

    [Fact]
    public void LongWaitThresholdIncludesItsExactBoundary()
    {
        var stats = new ReadyWaitStats();
        stats.Add(3.999);
        stats.Add(4);
        stats.Add(5);
        Assert.Equal(2, stats.CountAtLeast(4));
    }

    [Fact]
    public void SummaryNamesWorstRealProcess()
    {
        var machine = new ReadyWaitStats();
        var idle = new ReadyWaitStats();
        var game = new ReadyWaitStats();
        idle.Add(50);
        for (var index = 0; index < CpuWaitSummary.MinimumWaitsToRank; index++) game.Add(10);
        var rare = new ReadyWaitStats();
        rare.Add(20);
        machine.Add(50);
        machine.Add(10);

        var summary = CpuWaitSummary.From(machine, new Dictionary<int, ReadyWaitStats> { [0] = idle, [42] = game, [7] = rare }, 2,
            id => id == 42 ? "game.exe" : null);

        Assert.NotNull(summary);
        Assert.Equal("game.exe", summary.WorstProcess);
        Assert.Equal(10, summary.WorstProcessP99Ms);
        Assert.Equal(2, summary.WaitsOver4Ms);
    }

    [Fact]
    public void DelayedWaitsAreGroupedByEventTimeInsteadOfDeliveryOrder()
    {
        var capture = new ReadyWaitCapture(0);
        capture.Add(42, 1900 * Ms, 8);
        capture.Add(42, 1100 * Ms, 0.1);
        capture.Add(7, 2100 * Ms, 30);
        capture.Observe(2500 * Ms);

        Assert.Null(capture.Snapshot(3999 * Ms));
        var first = capture.Snapshot(4000 * Ms)!;
        Assert.Equal(2000 * Ms, first.EndTicks);
        Assert.Equal(2, first.Machine.Count);
        Assert.Equal(8, first.Machine.LongestMs);
        Assert.Equal(2, first.Processes[42].Count);
        Assert.False(first.Processes.ContainsKey(7));

        capture.Add(42, 1500 * Ms, 4);
        Assert.Equal(2, first.Machine.Count); // A published snapshot cannot be mutated by late events.
        Assert.Equal(3, capture.Snapshot(4250 * Ms)!.Machine.Count);

        capture.Observe(3000 * Ms);
        var second = capture.Snapshot(5000 * Ms)!;
        Assert.Equal(3000 * Ms, second.EndTicks);
        Assert.Equal(1, second.Machine.Count);
        Assert.Equal(30, second.Processes[7].LongestMs);
    }

    [Fact]
    public void WaitWindowRequiresDeliveryAndFullCoverageAfterReset()
    {
        var capture = new ReadyWaitCapture(0);
        capture.Add(42, 1500 * Ms, 1);
        capture.Observe(1999 * Ms);
        Assert.Null(capture.Snapshot(4000 * Ms));
        capture.Observe(2000 * Ms);
        Assert.NotNull(capture.Snapshot(4000 * Ms));

        var oldGeneration = capture.Generation;
        capture.Reset(4100 * Ms);
        capture.Add(42, 4200 * Ms, 2);
        capture.Add(42, 5200 * Ms, 50, oldGeneration);
        capture.Add(42, 5100 * Ms, 3);
        capture.Observe(6000 * Ms);
        Assert.Null(capture.Snapshot(7000 * Ms));
        var recovered = capture.Snapshot(8000 * Ms)!;
        Assert.Equal(1, recovered.Machine.Count);
        Assert.Equal(3, recovered.Machine.LongestMs);
    }

    [Fact]
    public void LastCompletedWaitWindowSurvivesDelayedWatermarkButExpires()
    {
        var capture = new ReadyWaitCapture(0);
        capture.Add(42, 1500 * Ms, 1);
        capture.Observe(2000 * Ms);
        Assert.NotNull(capture.Snapshot(4000 * Ms));
        Assert.NotNull(capture.Snapshot(5000 * Ms));
        Assert.NotNull(capture.Snapshot(7000 * Ms));
        Assert.Null(capture.Snapshot(7001 * Ms));
        capture.Observe(3000 * Ms);
        Assert.Null(capture.Snapshot(5000 * Ms)); // The newly completed second has no waits.
    }

    [Fact]
    public void ResetRejectsProgressFromOldGeneration()
    {
        var capture = new ReadyWaitCapture(0);
        var previous = capture.Generation;
        capture.Reset(1000 * Ms);
        capture.Add(42, 1500 * Ms, 1);
        capture.Observe(3000 * Ms, previous);
        Assert.Null(capture.Snapshot(4000 * Ms));
        capture.Observe(2000 * Ms, capture.Generation);
        Assert.NotNull(capture.Snapshot(4000 * Ms));
    }
}
