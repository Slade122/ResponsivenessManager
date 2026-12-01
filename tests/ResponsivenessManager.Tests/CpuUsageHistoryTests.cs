using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Hardware;
using ResponsivenessManager.Core.ResourceMonitor;

namespace ResponsivenessManager.Tests;

public sealed class CpuUsageHistoryTests
{
    [Fact]
    public void RetainsOneMinuteAtQuarterSecondIntervals()
    {
        var id = new CpuLogicalProcessorId(0, 0);
        var topology = Topology(Core(0, id));
        var history = new CpuUsageHistory();
        for (var milliseconds = 0; milliseconds <= 60_000; milliseconds += 250)
            history.Add(topology, Sample(milliseconds, Reading("0,0", 40)));
        Assert.Equal(241, history.Count);
        Assert.Equal(0, history.Values(id, 60_000)[0].Timestamp);
    }

    [Fact]
    public void WholeCpuHistoryAveragesAllProcessorGroupsAndRetainsSplitAndRealZero()
    {
        var history = new CpuUsageHistory();
        var topology = Topology(Core(0, new CpuLogicalProcessorId(0, 7)), Core(1, new CpuLogicalProcessorId(1, 7)));
        history.Add(topology, Sample(1000,
            Reading("1,7", 80) with { UserPercent = 60, PrivilegedPercent = 20 },
            Reading("0,7", 20) with { UserPercent = 10, PrivilegedPercent = 10 }));
        Assert.Equal(50, history.Total());
        Assert.Equal(35, history.Total(CpuUsageMetric.User));
        Assert.Equal(15, history.Total(CpuUsageMetric.Kernel));
        history.Add(topology, Sample(2000,
            Reading("0,7", 0) with { UserPercent = 0, PrivilegedPercent = 0 },
            Reading("1,7", 0) with { UserPercent = 0, PrivilegedPercent = 0 }));
        Assert.Equal(new double?[] { 50, 0 }, history.TotalValues(2000).Select(point => point.Value));
        Assert.Equal(new double?[] { 35, 0 }, history.TotalValues(2000, CpuUsageMetric.User).Select(point => point.Value));
        Assert.Equal(new double?[] { 15, 0 }, history.TotalValues(2000, CpuUsageMetric.Kernel).Select(point => point.Value));
    }

    [Fact]
    public void WholeCpuHistoryAveragesReportingProcessorsAndRejectsDuplicates()
    {
        var history = new CpuUsageHistory();
        var topology = Topology(Core(0, new CpuLogicalProcessorId(0, 0)), Core(1, new CpuLogicalProcessorId(1, 0)));
        history.Add(topology, Sample(1000, Reading("0,0", 40)));
        history.Add(topology, Sample(2000, Reading("0,0", 40), Reading("1,0", double.NaN)));
        history.Add(topology, Sample(3000, Reading("0,0", 40), Reading("1,0", 80), Reading("1,0", 20)));
        Assert.All(history.TotalValues(3000), point => Assert.Equal(40, point.Value));
        var wide = new CpuUsageHistory();
        var three = Topology(Core(0, new CpuLogicalProcessorId(0, 0)), Core(1, new CpuLogicalProcessorId(0, 1)),
            Core(2, new CpuLogicalProcessorId(0, 2)));
        wide.Add(three, Sample(1000, Reading("0,0", 40)));
        Assert.Null(wide.Total());
        history.Add(topology, Sample(4000,
            Reading("0,0", 40) with { UserPercent = 10, PrivilegedPercent = 30 },
            Reading("1,0", 80) with { PrivilegedPercent = 20 }));
        Assert.Equal(60, history.Total());
        Assert.Equal(10, history.Total(CpuUsageMetric.User));
        Assert.Equal(25, history.Total(CpuUsageMetric.Kernel));
        history.Add(Topology(), Sample(5000));
        Assert.Null(history.Total());
        Assert.Single(history.TotalValues(5000));
    }

    [Fact]
    public void UserAndKernelRemainSeparateAndMissingSplitDoesNotBecomeZero()
    {
        var id = new CpuLogicalProcessorId(0, 0);
        var history = new CpuUsageHistory();
        var topology = Topology(Core(0, id));
        history.Add(topology, Sample(1000, Reading("0,0", 70) with { UserPercent = 45, PrivilegedPercent = 25, DpcPercent = 4, InterruptPercent = 1 }));
        history.Add(topology, Sample(2000, Reading("0,0", 10) with { UserPercent = 0, PrivilegedPercent = double.NaN, DpcPercent = -1 }));
        Assert.Equal(70, history.Values(id, 2000)[0].Value);
        Assert.Equal(45, history.Values(id, 2000, CpuUsageMetric.User)[0].Value);
        Assert.Equal(25, history.Values(id, 2000, CpuUsageMetric.Kernel)[0].Value);
        Assert.Equal(0, history.Values(id, 2000, CpuUsageMetric.User)[1].Value);
        Assert.Null(history.Values(id, 2000, CpuUsageMetric.Kernel)[1].Value);
        Assert.Null(history.Latest!.Processors[id].DpcPercent);
    }

    private static CpuCore Core(int index, params CpuLogicalProcessorId[] processors) =>
        new($"core-{index}", index, processors, 0, 0, index / 8, 32L << 20, null, 0, null, null);
    private static CpuTopology Topology(params CpuCore[] cores) => new(cores, "fixture", null);
    private static CpuPerformanceSnapshot Sample(long time, params CpuProcessorReading[] readings) =>
        new(DateTime.UnixEpoch.AddMilliseconds(time), readings, null) { MonotonicMilliseconds = time };
    private static CpuProcessorReading Reading(string id, double? value) => new(id, value, null, null, null, null);

    [Fact]
    public void JoinsByGroupAndNumberNotSampleOrderAndPreservesMissingReadings()
    {
        var first = new CpuLogicalProcessorId(0, 7);
        var second = new CpuLogicalProcessorId(1, 7);
        var topology = Topology(Core(0, first), Core(1, second));
        var history = new CpuUsageHistory();
        history.Add(topology, Sample(1000, Reading("1,7", 90), Reading("0,7", 0), Reading("0,1", 50)));
        Assert.Equal(0, history.Latest!.Processors[first].LoadPercent);
        Assert.Equal(90, history.Latest.Processors[second].LoadPercent);
        Assert.Contains("no verified topology match", history.Latest.Status);
        history.Add(topology, Sample(2000, Reading("0,7", double.NaN)));
        Assert.Null(history.Latest!.Processors[first].LoadPercent);
        Assert.False(history.Latest.Processors.ContainsKey(second));
        Assert.Null(history.Values(second, 2000)[^1].Value);
    }

    [Fact]
    public void PauseResumeCreatesAGapRatherThanAConnectingLine()
    {
        var id = new CpuLogicalProcessorId(0, 0);
        var topology = Topology(Core(0, id));
        var history = new CpuUsageHistory();
        history.Add(topology, Sample(1000, Reading("0,0", 10)));
        history.Add(topology, Sample(10_000, Reading("0,0", 90)));
        var graph = LiveGraph.Envelope(history.Values(id, 10_000), 10_000, TimeSpan.FromSeconds(60), 80);
        Assert.Contains(graph, point => point.Value is null);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(301)]
    [InlineData(double.PositiveInfinity)]
    public void InvalidUsageDoesNotBecomeARealZero(double value)
    {
        var id = new CpuLogicalProcessorId(0, 0);
        var history = new CpuUsageHistory();
        history.Add(Topology(Core(0, id)), Sample(1000, Reading("0,0", value)));
        Assert.Null(history.Latest!.Processors[id].LoadPercent);
    }

    [Fact]
    public void BoostedUtilityAboveOneHundredIsPreserved()
    {
        var id = new CpuLogicalProcessorId(0, 0);
        var history = new CpuUsageHistory();
        history.Add(Topology(Core(0, id)), Sample(1000, Reading("0,0", 101)));
        Assert.Equal(101, history.Latest!.Processors[id].LoadPercent);
    }

    [Fact]
    public void DuplicateIdentityIsUnavailableRatherThanArbitrarilyAssigned()
    {
        var id = new CpuLogicalProcessorId(0, 0);
        var history = new CpuUsageHistory();
        history.Add(Topology(Core(0, id)), Sample(1000, Reading("0,0", 10), Reading("0,0", 95)));
        Assert.Empty(history.Latest!.Processors);
        Assert.Contains("Duplicate", history.Latest.Status);
    }

    [Fact]
    public void HistoryIsBoundedAndTopologyChangesCannotInheritOldMeasurements()
    {
        var id = new CpuLogicalProcessorId(0, 0);
        var topology = Topology(Core(0, id));
        var history = new CpuUsageHistory();
        for (var second = 0; second <= 600; second++)
            history.Add(topology, Sample(second * 1000, Reading("0,0", 20)));
        Assert.Equal(61, history.Count);
        history.Add(topology, Sample(600_000, Reading("0,0", 99)));
        Assert.Equal(20, history.Latest!.Processors[id].LoadPercent);
        history.Add(Topology(Core(1, id)), Sample(601_000, Reading("0,0", null)));
        Assert.Equal(1, history.Count);
        Assert.Null(history.Values(id, 601_000)[0].Value);
    }

    [Theory]
    [InlineData(128)]
    [InlineData(256)]
    [InlineData(512)]
    public void CacheGroupsPreserveFullSizedTopologiesWithoutInventingCcds(int count)
    {
        var cores = Enumerable.Range(0, count / 2).Select(index => Core(index,
            new((ushort)(index * 2 / 64), (byte)(index * 2 % 64)),
            new((ushort)((index * 2 + 1) / 64), (byte)((index * 2 + 1) % 64)))).ToArray();
        var groups = CpuTopologyGroups.Build(Topology(cores), CpuTopologyGrouping.Hardware);
        Assert.Equal(count, groups.SelectMany(group => group.Cores).SelectMany(core => core.Processors).Distinct().Count());
        Assert.All(groups, group => Assert.Contains("L3 group", group.Title));
        Assert.DoesNotContain(groups, group => group.Title.Contains("CCD"));
    }

    [Fact]
    public void HardwareAndNumaGroupingsRetainIndependentBoundaries()
    {
        var topology = Topology(
            Core(0, new CpuLogicalProcessorId(0, 0)) with { CcdId = 0, NumaNode = 0 },
            Core(1, new CpuLogicalProcessorId(0, 1)) with { CcdId = 1, NumaNode = 0 },
            Core(2, new CpuLogicalProcessorId(0, 2)) with { CcdId = 1, NumaNode = 1 });
        var hardware = CpuTopologyGroups.Build(topology, CpuTopologyGrouping.Hardware);
        Assert.Equal(2, hardware.Count);
        Assert.Contains("CCD 1", hardware[1].Title);
        var numa = CpuTopologyGroups.Build(topology, CpuTopologyGrouping.Numa);
        Assert.Equal(2, numa.Count);
        Assert.Equal(2, numa[0].Cores.Count);
    }
}
