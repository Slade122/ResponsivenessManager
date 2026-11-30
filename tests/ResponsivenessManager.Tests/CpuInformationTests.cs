using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Hardware;
using ResponsivenessManager.Core.ResourceMonitor;

namespace ResponsivenessManager.Tests;

public sealed class CpuInformationTests
{
    private static CpuCore Core(int index, int group = 0) => new($"core-{group}-{index}", index,
        new CpuLogicalProcessorId[] { new((ushort)group, (byte)index) }, 0, 0, 0, 32L << 20, null, null, null, null);
    private static CpuTopology Topology(params CpuCore[] cores) => new(cores, "fixture", null);
    private static CpuUsageFrame Frame(params CpuProcessorReading[] readings) => new(1000,
        readings.ToDictionary(reading => { CpuLogicalProcessorId.TryParse(reading.Processor, out var id); return id; }), null);
    private static string Value(IReadOnlyList<CpuInformationSection> sections, string section, string metric) =>
        sections.Single(item => item.Id == section).Metrics.Single(item => item.Id == metric).Value;

    [Fact]
    public void LowTotalStillExposesASaturatedLogicalProcessorAcrossGroups()
    {
        var topology = Topology(Enumerable.Range(0, 64).Select(index => Core(index % 32, index / 32)).ToArray());
        var readings = topology.Cores.SelectMany(core => core.Processors).Select(id =>
            new CpuProcessorReading(id.ToString(), id == new CpuLogicalProcessorId(1, 0) ? 100 : 0, 4000, 110, 100, 0)
            { UserPercent = id.Group == 1 && id.Number == 0 ? 75 : 0, PrivilegedPercent = id.Group == 1 && id.Number == 0 ? 25 : 0 }).ToArray();
        var sections = CpuInformation.Build(topology, Frame(readings), null, null);
        Assert.Equal("2%", Value(sections, "Load", "Total"));
        Assert.Equal("100% (CPU 1,0)", Value(sections, "Load", "Busiest"));
        var partial = CpuInformation.Build(topology, Frame(readings[..^1]), null, null);
        Assert.Equal("2%", Value(partial, "Load", "Total"));
        var minority = CpuInformation.Build(topology, Frame(readings[..31]), null, null);
        Assert.Equal("--", Value(minority, "Load", "Total"));
    }

    [Fact]
    public void FrequencyUtilityIsNotLabeledAsStandardCpuTime()
    {
        var sections = CpuInformation.Build(Topology(Core(0)),
            Frame(new CpuProcessorReading("0,0", 40, null, null, null, null) { BusyPercent = 30 }) with
            { UtilityPercent = 45, BusyPercent = 30 }, null, null);
        var utility = sections.Single(section => section.Id == "Load").Metrics.Single(metric => metric.Id == "Total");

        Assert.Equal("Utility", utility.Label);
        Assert.Contains("clock", utility.Detail);
        Assert.Contains("100%", utility.Detail);
        Assert.DoesNotContain("Task Manager", utility.Detail);
    }

    [Fact]
    public void UserKernelSplitAddsUpToTheUtilityTotalEvenWithMissingSplitCounters()
    {
        var topology = Topology(Core(0), Core(1));
        // Core 0 is capped at 100 under boost; core 1 has load but no split counters.
        var frame = Frame(new("0,0", 100, null, null, null, null) { UserPercent = 75, PrivilegedPercent = 25 },
            new("0,1", 50, null, null, null, null)) with { UtilityPercent = 90 };
        var sections = CpuInformation.Build(topology, frame, null, null);
        Assert.Equal("90%", Value(sections, "Load", "Total"));
        Assert.Equal("68% / 23%", Value(sections, "Load", "Split"));
    }

    [Fact]
    public void ReportedActiveAndEffectiveClocksRemainDistinctAndIdleZerosCount()
    {
        var topology = Topology(Core(0), Core(1));
        var frame = Frame(new("0,0", 10, 3000, 100, 100, 0), new("0,1", 10, 4000, 125, 100, 0));
        var sensors = new OverlayTelemetry
        {
            CpuCoreClocksAvailable = true,
            CpuMaxActiveCoreMHz = 5500,
            CpuCoreEffectiveMHz = [4000, 0],
            CpuBusiestCore = 99,
        };
        var sections = CpuInformation.Build(topology, frame, sensors, null);
        Assert.Equal($"{3:0.00}-{4:0.00} GHz", Value(sections, "Speed", "Reported"));
        Assert.Equal($"{5.5:0.00} GHz", Value(sections, "Speed", "Active"));
        Assert.Equal($"{2:0.00} GHz", Value(sections, "Speed", "Effective"));
        Assert.Equal("1 / 2", Value(sections, "Speed", "Boost"));
        var invalid = CpuInformation.Build(topology, frame,
            new() { CpuCoreClocksAvailable = true, CpuCoreEffectiveMHz = [4000, double.NaN] }, null);
        Assert.DoesNotContain(invalid.Single(section => section.Id == "Speed").Metrics, metric => metric.Id == "Effective");
    }

    [Fact]
    public void UnsupportedSensorsDoNotTurnPopulatedDefaultsIntoMeasurements()
    {
        var sections = CpuInformation.Build(Topology(Core(0)), null,
            new() { CpuTemperatureCelsius = 90, CpuPackagePowerWatts = 100, CpuCoreEffectiveMHz = [4000] }, null);
        Assert.Equal("--", Value(sections, "Limits", "Temperature"));
        Assert.Equal("--", Value(sections, "Limits", "Power"));
        Assert.DoesNotContain(sections.Single(section => section.Id == "Speed").Metrics, metric => metric.Id == "Effective");
        Assert.Equal("--", Value(sections, "Load", "Total"));
    }

    [Theory]
    [InlineData(CpuTopologyGrouping.Hardware)]
    [InlineData(CpuTopologyGrouping.Numa)]
    [InlineData(CpuTopologyGrouping.Cache)]
    [InlineData(CpuTopologyGrouping.Package)]
    [InlineData(CpuTopologyGrouping.Total)]
    public void GroupClocksFollowSelectedTopologyAndProcessorIdentities(CpuTopologyGrouping grouping)
    {
        var topology = Topology(
            Core(0) with { NumaNode = 0, CacheId = 0, CoreType = "P" },
            Core(1) with { NumaNode = 1, CacheId = 1, CoreType = "E" },
            Core(0, 1) with { Index = 2, PackageId = 1, NumaNode = 2, CacheId = 0, CoreType = "P" },
            Core(1, 1) with { Index = 3, PackageId = 1, NumaNode = 3, CacheId = 1, CoreType = "E" });
        var frame = Frame(new("1,1", 10, 5000, 100, 100, 0), new("0,1", 10, 3500, 100, 100, 0),
            new("1,0", 10, 4500, 100, 100, 0), new("0,0", 10, 3000, 100, 100, 0));
        var clocks = CpuTopologyGroups.Build(topology, grouping)
            .Select(group => CpuInformation.ReportedClocks(group.Cores.SelectMany(core => core.Processors), frame).Value);
        var expected = grouping switch
        {
            CpuTopologyGrouping.Total => new[] { $"{3:0.00}-{5:0.00} GHz" },
            CpuTopologyGrouping.Package => new[] { $"{3:0.00}-{3.5:0.00} GHz", $"{4.5:0.00}-{5:0.00} GHz" },
            _ => new[] { $"{3:0.00} GHz", $"{3.5:0.00} GHz", $"{4.5:0.00} GHz", $"{5:0.00} GHz" },
        };
        Assert.Equal(expected, clocks);
    }

    [Fact]
    public void GroupClocksExcludeMissingInvalidAndDuplicateProcessorEntries()
    {
        CpuLogicalProcessorId[] processors = [new(0, 0), new(0, 1), new(0, 2), new(0, 3), new(0, 4), new(1, 0), new(0, 0)];
        var frame = Frame(new("0,0", 10, 4000, 100, 100, 0), new("0,1", 10, 0, 100, 100, 0),
            new("0,2", 10, -1, 100, 100, 0), new("0,3", 10, double.NaN, 100, 100, 0),
            new("0,4", 10, double.PositiveInfinity, 100, 100, 0));
        var clocks = CpuInformation.ReportedClocks(processors, frame);
        Assert.Equal($"{4:0.00} GHz", clocks.Value);
        Assert.Contains("1/6 logical processors", clocks.Detail);
        var stale = CpuInformation.ReportedClocks(processors, null);
        Assert.Equal("--", stale.Value);
        Assert.Contains("0/6 logical processors", stale.Detail);
        Assert.Equal("--", CpuInformation.ReportedClocks(processors.Skip(1).Take(4), frame).Value);
    }

    [Fact]
    public void BoardUnlimitedAndInvalidCapsAreNotReportedAsRealFirmwareCaps()
    {
        var sections = CpuInformation.Build(null, null, new()
        {
            CpuPowerLimitsAvailable = true,
            CpuPptWatts = 150,
            CpuPptLimitWatts = 1000,
            CpuTdcAmps = double.NaN,
            CpuTdcLimitAmps = 150,
            CpuEdcAmps = 100,
            CpuEdcLimitAmps = 0,
        }, null);
        Assert.DoesNotContain(sections.Single(section => section.Id == "Limits").Metrics, metric => metric.Id == "Cap");
        var measured = CpuInformation.Build(null, null, new()
        {
            CpuPowerLimitsAvailable = true,
            CpuPptWatts = 99,
            CpuPptLimitWatts = 100,
            CpuTdcAmps = 50,
            CpuTdcLimitAmps = 100,
            CpuEdcAmps = 40,
            CpuEdcLimitAmps = 100,
            CpuTemperatureAvailable = true,
            CpuTemperatureCelsius = 90,
            CpuThermalLimitAvailable = true,
            CpuThermalLimitCelsius = 95,
        }, new("Balanced", true, 0, 99));
        Assert.Equal("PPT 99%", Value(measured, "Limits", "Cap"));
        Assert.Equal("5 C", Value(measured, "Limits", "Thermal"));
        Assert.Equal("Disabled / 99%", Value(measured, "Limits", "BoostPolicy"));
    }

    [Fact]
    public void TopologyRetainsAsymmetricCachesAndNeutralClassesWithoutInventingCcds()
    {
        var topology = Topology(Core(0) with { CacheId = 0, CacheBytes = 96L << 20, EfficiencyClass = 0 },
            Core(1) with { CacheId = 1, CacheBytes = 32L << 20, EfficiencyClass = 1, NumaNode = null });
        var sections = CpuInformation.Build(topology, null, null, null);
        var metrics = sections.Single(section => section.Id == "Topology").Metrics;
        Assert.Contains("96", Value(sections, "Topology", "Cache"));
        Assert.Contains("32", Value(sections, "Topology", "Cache"));
        Assert.Contains("Class 0", Value(sections, "Topology", "Types"));
        Assert.Contains("Class 1", Value(sections, "Topology", "Types"));
        Assert.Contains("known", Value(sections, "Topology", "Numa"));
        Assert.DoesNotContain(metrics, metric => metric.Id == "Ccd");
        var verified = CpuInformation.Build(Topology(Core(0) with { CcdId = 0 }, Core(1) with { CcdId = 1 }), null, null, null);
        Assert.Equal("2", Value(verified, "Topology", "Ccd"));
    }
}
