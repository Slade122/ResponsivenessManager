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
}
