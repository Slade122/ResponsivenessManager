using System.Text.Json;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Hardware;
using ResponsivenessManager.Core.ResourceMonitor;

namespace ResponsivenessManager.Tests;

public sealed class SystemTelemetryTests
{
    [Fact]
    public void OptionalGpuInitializationFailurePreservesWindowsCountersAndBacksOff()
    {
        var attempts = 0;
        using var sensors = new GpuSensorMonitor(() =>
        {
            attempts++;
            throw new InvalidOperationException("Provider unavailable");
        });
        var native = new WindowsGpuSample(new(7, "Native GPU", 1024, 2048, null, null), 25,
            new Dictionary<string, double?> { ["3D"] = 25 }, 256, 512)
        {
            Sensors = [new("GPU Core", "Temperature", 50, "C") { Source = "Windows D3DKMT" }],
            SensorStatus = "Windows D3DKMT available.",
        };
        var result = Assert.Single(sensors.Sample([native]));
        Assert.Equal(25, result.LoadPercent);
        Assert.Equal(256, result.DedicatedUsedBytes);
        Assert.Equal(512, result.SharedUsedBytes);
        Assert.Equal(50, Assert.Single(result.Sensors).Value);
        Assert.Contains("Windows D3DKMT", result.SensorStatus);
        Assert.Contains("Provider unavailable", result.SensorStatus);
        Assert.Single(sensors.Sample([native]));
        Assert.Equal(1, attempts);
    }

    [Fact]
    public void WindowsPackagePowerExcludesOverlappingDomainsAndRequiresEverySocket()
    {
        var meters = new Dictionary<string, double>
        {
            ["RAPL_Package0_PKG"] = 22000,
            ["RAPL_Package1_PKG"] = 31000,
            ["RAPL_Package0_DRAM"] = 10000,
            ["RAPL_Package0_PP0"] = 12000,
            ["_Total"] = 75000,
        };
        Assert.Equal(53, SystemTelemetryCollector.PackagePowerWatts(meters, 2));
        Assert.Null(SystemTelemetryCollector.PackagePowerWatts(meters, 3));
        Assert.Null(SystemTelemetryCollector.PackagePowerWatts(meters, null));
        meters["RAPL_Package1_PKG"] = double.NaN;
        Assert.Null(SystemTelemetryCollector.PackagePowerWatts(meters, 2));
    }

    [Fact]
    public void WindowsEnergyMeterPrecedesOptionalLibraryPowerAndPreservesValidatedZero()
    {
        var hardware = HardwareCounterSample.Empty with
        {
            EnergyMeterMilliwatts = new Dictionary<string, double> { ["RAPL_Package0_PKG"] = 0 },
        };
        var telemetry = SystemTelemetryCollector.Project(new(DateTime.Now, [], null), hardware, null,
            new() { CpuPackagePowerAvailable = true, CpuPackagePowerWatts = 50 }, expectedPackageCount: 1);
        Assert.True(telemetry.CpuPackagePowerAvailable);
        Assert.Equal(0, telemetry.CpuPackagePowerWatts);
        Assert.Contains("Windows Energy Meter", telemetry.CpuPackagePowerSource);
    }

    [Fact]
    public void NativeCountersSupplyStandaloneCpuMemoryNetworkAndStorage()
    {
        var cpu = new CpuPerformanceSnapshot(DateTime.Now,
        [
            new("0,0", 0, 3200, null, 100, 0) { DpcPercent = 0, InterruptPercent = 0 },
            new("1,0", 80, 4800, null, 90, 2) { DpcPercent = 1, InterruptPercent = 2 },
        ], null);
        var hardware = HardwareCounterSample.Empty with
        {
            Adapters = new Dictionary<string, AdapterCounters>
            {
                ["Physical"] = new(125000, 250000, 1000000000, 0, 0, 0),
                ["Virtual"] = new(375000, 0, 10000000000, 0, 0, 0),
            },
            Disks = new Dictionary<int, DiskCounters> { [0] = new(20, 1, 2, 1000000, 2000000, 0, "C:") },
            PagesInputPerSecond = 0,
        };
        var telemetry = SystemTelemetryCollector.Project(cpu, hardware,
            new(32L << 30, 8L << 30, 16L << 30, 64L << 30));
        Assert.True(telemetry.CpuLoadAvailable);
        Assert.Equal(40, telemetry.CpuLoadPercent);
        Assert.Equal(80, telemetry.MaxCoreLoadPercent);
        Assert.Equal(4000, telemetry.CpuClockMHz);
        Assert.Equal(2u, telemetry.CpuPerformanceLimitFlags);
        Assert.True(telemetry.MaxCoreDpcIsrAvailable);
        Assert.Equal(3, telemetry.MaxCoreDpcIsrPercent);
        Assert.True(telemetry.MemoryAvailable);
        Assert.Equal(24, telemetry.MemoryUsedGB);
        Assert.Equal(25, telemetry.CommitPercent);
        Assert.True(telemetry.HardFaultsAvailable);
        Assert.Equal(0, telemetry.HardFaultsPerSecond);
        Assert.Equal(4, telemetry.NetworkReceiveMbps);
        Assert.Equal(2, telemetry.NetworkTransmitMbps);
        Assert.Equal(1375000000, telemetry.NetworkDirectionCapacityBytesPerSecond);
        Assert.Equal(1, telemetry.DiskReadMBps);
        Assert.Equal(2, telemetry.DiskWriteMBps);
        Assert.False(telemetry.CpuCoreClocksAvailable); // Windows clocks are not APERF/MPERF.
        Assert.False(telemetry.HasFreshFrameTiming);
    }

    [Fact]
    public void BusiestInterruptCoreIsUnavailableWhenAnyProcessorCounterIsMissing()
    {
        var cpu = new CpuPerformanceSnapshot(DateTime.Now,
        [
            new("0,0", 0, 3200, null, null, null) { DpcPercent = 1, InterruptPercent = 2 },
            new("0,1", 0, 3200, null, null, null) { DpcPercent = null, InterruptPercent = 0 },
        ], null);
        var telemetry = SystemTelemetryCollector.Project(cpu, HardwareCounterSample.Empty, null);
        Assert.False(telemetry.MaxCoreDpcIsrAvailable);
    }

    [Fact]
    public void PartialCpuCoverageAveragesReportingProcessorsWithoutInventingActiveClocks()
    {
        var cpu = new CpuPerformanceSnapshot(DateTime.Now,
        [
            new("0,0", 0, 0, null, null, null),
            new("1,0", null, double.NaN, null, null, null),
        ], "Partial counters");
        var telemetry = SystemTelemetryCollector.Project(cpu, HardwareCounterSample.Empty, null);
        Assert.True(telemetry.CpuLoadAvailable);
        Assert.Equal(0, telemetry.CpuLoadPercent);
        Assert.True(telemetry.MaxCoreLoadAvailable);
        Assert.Equal(0, telemetry.MaxCoreLoadPercent);
        Assert.False(telemetry.CpuClockAvailable);
        Assert.False(telemetry.MemoryAvailable);
        Assert.False(telemetry.CommitPercentAvailable);
        Assert.False(telemetry.NetworkAvailable);
    }

    [Fact]
    public void UnknownLinkCapacityDoesNotDiscardMeasuredTraffic()
    {
        var hardware = HardwareCounterSample.Empty with
        {
            Adapters = new Dictionary<string, AdapterCounters> { ["Virtual"] = new(0, 125000, null, 0, 0, 0) },
        };
        var telemetry = SystemTelemetryCollector.Project(new(DateTime.Now, [], null), hardware, new(100, 100, 0, 200));
        Assert.True(telemetry.NetworkAvailable);
        Assert.Equal(0, telemetry.NetworkReceiveMbps);
        Assert.Equal(1, telemetry.NetworkTransmitMbps);
        Assert.Null(telemetry.NetworkDirectionCapacityBytesPerSecond);
        Assert.True(telemetry.MemoryAvailable);
        Assert.True(telemetry.CommitPercentAvailable);
        Assert.Equal(0, telemetry.MemoryUsedGB);
        Assert.Equal(0, telemetry.CommitPercent);
    }

    [Fact]
    public void InvalidNativeCountersStayUnavailableAndRemainSerializable()
    {
        var hardware = HardwareCounterSample.Empty with
        {
            Adapters = new Dictionary<string, AdapterCounters> { ["NIC"] = new(double.NaN, -1, null, 0, 0, 0) },
            Disks = new Dictionary<int, DiskCounters> { [0] = new(10, double.NaN, -1, double.NaN, -1, 0, "") },
            PagesInputPerSecond = double.NaN,
        };
        var telemetry = SystemTelemetryCollector.Project(new(DateTime.Now, [], null), hardware, new(100, 101, -1, 0));
        Assert.False(telemetry.MemoryAvailable);
        Assert.False(telemetry.CommitPercentAvailable);
        Assert.False(telemetry.NetworkAvailable);
        Assert.False(telemetry.DiskAvailable);
        Assert.False(telemetry.DiskReadLatencyAvailable);
        Assert.False(telemetry.DiskWriteLatencyAvailable);
        Assert.False(telemetry.HardFaultsAvailable);
        Assert.NotEmpty(JsonSerializer.Serialize(telemetry));
    }

    [Theory]
    [InlineData(null, 3, false)]
    [InlineData(0d, 3, false)]
    [InlineData(-1d, 3, false)]
    [InlineData(double.NaN, 3, false)]
    [InlineData(double.PositiveInfinity, 3, false)]
    [InlineData(1d, double.NaN, false)]
    [InlineData(1d, -1, false)]
    [InlineData(1d, 0, true)]
    [InlineData(1d, 3, true)]
    public void DiskLatencyRequiresValidCompletedOperations(double? operations, double latency, bool expected)
    {
        var disk = new DiskCounters(50, latency, latency, 0, 0, 0, "")
        {
            ReadOperationsPerSecond = operations,
            WriteOperationsPerSecond = operations,
        };
        var hardware = HardwareCounterSample.Empty with { Disks = new Dictionary<int, DiskCounters> { [0] = disk } };
        var telemetry = SystemTelemetryCollector.Project(new(DateTime.Now, [], null), hardware, null);
        var graph = ResponsivenessManager.Core.ResourceMonitor.StorageUsageHistory.Values(disk);

        Assert.Equal(expected, telemetry.DiskReadLatencyAvailable);
        Assert.Equal(expected, telemetry.DiskWriteLatencyAvailable);
        Assert.Equal(expected ? latency : null, graph["ReadMs"]);
        Assert.Equal(expected ? latency : null, graph["WriteMs"]);
        if (expected)
        {
            Assert.Equal(latency, telemetry.DiskReadLatencyMs);
            Assert.Equal(latency, telemetry.DiskWriteLatencyMs);
        }
    }

    [Theory]
    [InlineData("CPU Package")]
    [InlineData("Core (Tctl/Tdie)")]
    [InlineData("Core (Tdie)")]
    public void PackageSensorsSupportExposedIntelAndAmdNamesWithoutGuessingCoreIdentity(string temperatureName)
    {
        var package = CpuSensorMonitor.Package([(temperatureName, "Temperature", 65), ("CPU Package", "Power", 90)]);
        Assert.Equal(65, package.Temperature);
        Assert.Equal(temperatureName, package.Source);
        Assert.Equal(90, package.Power);
    }

    [Fact]
    public void UnknownSensorsAndConflictingPowerSourcesAreNotRelabeledAsPackageMeasurements()
    {
        var package = CpuSensorMonitor.Package(
            [("Temperature #1", "Temperature", 50), ("CPU Package", "Power", 90), ("Package", "Power", 95)]);
        Assert.Null(package.Temperature);
        Assert.Null(package.Power);
        Assert.Null(CpuSensorMonitor.Package([]).Temperature);
    }

    [Fact]
    public void MissingDriverAccessWithholdsAllPackageReadingsInsteadOfAcceptingLibraryDefaults()
    {
        var package = CpuSensorMonitor.Package(
            [("CPU Package", "Temperature", 0), ("CPU Package", "Power", 0)], lowLevelAccess: false);
        Assert.Null(package.Temperature);
        Assert.Null(package.Power);
        Assert.Null(CpuSensorMonitor.Package([("CPU Package", "Power", 0)]).Power);
    }
}
