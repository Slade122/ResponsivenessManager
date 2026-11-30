using ResponsivenessManager.Core;
using ResponsivenessManager.Core.ResourceMonitor;

namespace ResponsivenessManager.Tests;

public sealed class RecentResourceProcessesTests
{
    [Fact]
    public void FillsWithMostRecentlyActiveProcessesWithoutDuplicatingLiveRows()
    {
        var history = new RecentResourceProcesses();
        var first = Process(10, 100);
        var second = Process(20, 200);
        history.Observe(first, 50, 1_000);
        history.Observe(second, 30, 2_000);
        history.Observe(first, 0, 3_000);
        history.Observe(Process(30, 300), double.NaN, 3_000);

        Assert.Equal([second, first], history.Read(3_000, []));
        Assert.Equal(first, Assert.Single(history.Read(3_000, [second])));
        Assert.Equal(second, Assert.Single(history.Read(61_000, [])));
        Assert.False(history.Prune(62_000));
    }

    [Fact]
    public void RecycledPidDoesNotHideOlderIdentityAndFutureSamplesAreNotShown()
    {
        var history = new RecentResourceProcesses();
        var earlier = Process(10, 100);
        var later = Process(10, 200);
        history.Observe(earlier, 10, 1_000);
        history.Observe(later, 10, 2_000);

        Assert.Equal(earlier, Assert.Single(history.Read(1_500, [])));
        Assert.Equal(earlier, Assert.Single(history.Read(2_000, [later])));
    }

    private static ProcessRow Process(int pid, long created) =>
        new(pid, $"app-{pid}", 0, 0, null, false, 0, 0, null, null, 0, 0, false, CreateTime: created);
}
