using ResponsivenessManager.Core.ResourceMonitor;

namespace ResponsivenessManager.Tests;

public sealed class MemoryUsageHistoryTests
{
    [Fact]
    public void FullSessionRetainsFifteenMinutesAndRangesUseTimeNotPointCount()
    {
        var history = new MemoryUsageHistory();
        var time = new DateTime(2026, 1, 1);
        for (var second = 0; second <= 960; second++)
            history.Add(second * 1000, time.AddSeconds(second), Memory(), second, second * 100);

        Assert.Equal(61, history.Window(960_000, 1).Count);
        Assert.Equal(301, history.Window(960_000, 5).Count);
        Assert.Equal(901, history.Window(960_000, 15).Count);
        var last = history.Window(960_000, 1)[^1];
        Assert.Equal(2048d, last.Values[MemoryUsageHistory.Physical]);
        Assert.Equal(4096d, last.Values[MemoryUsageHistory.Commit]);
        Assert.Equal(8192d, last.Values[MemoryUsageHistory.PhysicalCapacity]);
        Assert.Equal(16384d, last.Values[MemoryUsageHistory.CommitCapacity]);
        Assert.Equal(96000d, last.Values[MemoryUsageHistory.PageFaults]);
    }

    [Fact]
    public void PageFaultsRemainIndependentOfHardFaultsAndMissingMemorySamples()
    {
        var history = new MemoryUsageHistory();
        history.Add(1000, DateTime.Now, null, 2, 200);
        history.Add(2000, DateTime.Now, Memory(), 3, double.NaN);
        history.Add(3000, DateTime.Now, Memory(), null, 0);
        history.Add(4000, DateTime.Now, Memory(), 5, -1);
        var points = history.Window(4000, 1);
        Assert.Null(points[0].Values[MemoryUsageHistory.Physical]);
        Assert.Equal(200d, points[0].Values[MemoryUsageHistory.PageFaults]);
        Assert.Equal(2d, points[0].Values[MemoryUsageHistory.Faults]);
        Assert.Null(points[1].Values[MemoryUsageHistory.PageFaults]);
        Assert.Equal(3d, points[1].Values[MemoryUsageHistory.Faults]);
        Assert.Equal(0d, points[2].Values[MemoryUsageHistory.PageFaults]);
        Assert.Null(points[2].Values[MemoryUsageHistory.Faults]);
        Assert.Null(points[3].Values[MemoryUsageHistory.PageFaults]);
    }

    [Fact]
    public void MissingAndInconsistentCountersDoNotInventUsageWhileRealZeroIsPreserved()
    {
        var history = new MemoryUsageHistory();
        history.Add(1000, DateTime.Now, null, 0);
        history.Add(2000, DateTime.Now, Memory() with { InUseBytes = 99999, CommitBytes = 99999 }, double.NaN);
        history.Add(3000, DateTime.Now, Memory() with { InUseBytes = 0, CommitBytes = 0 }, 0);
        var points = history.Window(3000, 1);
        Assert.Null(points[0].Values[MemoryUsageHistory.Physical]);
        Assert.Null(points[0].Values[MemoryUsageHistory.Commit]);
        Assert.Equal(0d, points[0].Values[MemoryUsageHistory.Faults]);
        Assert.Null(points[1].Values[MemoryUsageHistory.Physical]);
        Assert.Null(points[1].Values[MemoryUsageHistory.Commit]);
        Assert.Null(points[1].Values[MemoryUsageHistory.Faults]);
        Assert.Equal(0d, points[2].Values[MemoryUsageHistory.Physical]);
        Assert.Equal(0d, points[2].Values[MemoryUsageHistory.Commit]);
    }

    [Fact]
    public void DuplicateRefreshAndMissingIntervalsDoNotFabricateSamples()
    {
        var history = new MemoryUsageHistory();
        history.Add(1000, DateTime.Now, Memory(), 10);
        history.Add(1000, DateTime.Now, Memory() with { InUseBytes = 0 }, 0);
        history.Add(61_000, DateTime.Now, Memory(), 20);
        var points = history.Window(61_000, 1);
        Assert.Equal(2, points.Count);
        var envelope = LiveGraph.Envelope(points.Select(point => (point.MonotonicMilliseconds,
            point.Values[MemoryUsageHistory.Physical])).ToArray(), 61_000, TimeSpan.FromMinutes(1), 80);
        Assert.Contains(envelope, point => point.Value is null);
        Assert.Equal(2048d, points[0].Values[MemoryUsageHistory.Physical]);
    }

    [Fact]
    public void HardFaultHistoryRejectsStaleEmptyAndInvalidProcessSamples()
    {
        Assert.Null(MemoryUsageHistory.HardFaultRate(5000, 1000, [10, 20]));
        Assert.Null(MemoryUsageHistory.HardFaultRate(1000, 5000, [10, 20]));
        Assert.Null(MemoryUsageHistory.HardFaultRate(1000, 1000, []));
        Assert.Null(MemoryUsageHistory.HardFaultRate(1000, 1000, [10, -1]));
        Assert.Null(MemoryUsageHistory.HardFaultRate(1000, 1000, [10, double.NaN]));
        Assert.Equal(30d, MemoryUsageHistory.HardFaultRate(1000, 1000, [10, 20]));
        Assert.Equal(0d, MemoryUsageHistory.HardFaultRate(1000, 1000, [0, 0]));
    }

    private static MemoryComposition Memory() => new(8192, 8192, 2048, 1024, 2048, 3072, 4096, 16384);
}
