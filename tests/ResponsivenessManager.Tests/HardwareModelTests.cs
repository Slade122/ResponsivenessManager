using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Analysis;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Hardware;

namespace ResponsivenessManager.Tests;

public class HardwareModelTests
{
    [ThreadStatic]
    private static List<uint>? propertyReadSizes;

    [Fact]
    public void SystemPageInputsArePagesNotFaultEventsOrProofOfMemoryPressure()
    {
        var telemetry = new OverlayTelemetry { HardFaultsAvailable = true, HardFaultsPerSecond = 3000 };
        var snapshot = new MonitorSnapshot(DateTime.Now, null, telemetry, 0, [], [], [], 0,
            new(Severity.Good, 0, "", "", []), new(false, false, null, 0, 0, 0, 0), 0);
        var memory = new HardwareModelBuilder().Build(HardwareInventory.Empty, snapshot, HardwareCounterSample.Empty)
            .Single(component => component.Category == "Memory");
        var observation = Assert.Single(memory.Observations, item => item.Text.Contains("pages read"));

        Assert.Equal(Severity.Notice, observation.Severity);
        Assert.Equal(0, Assert.Single(memory.Readings, item => item.Name == "Page-ins").Level);
        Assert.Contains("mapped-file", observation.Text);
        Assert.Contains("do not alone establish memory pressure", observation.Text);
    }

    [Fact]
    public void BusiestCpuInterruptsDoNotInheritAnAggregateDriversAttribution()
    {
        var drivers = new[] { new DriverRow("example.sys", "Example", 10, 0, 40, 0.1, 0.1) };
        var snapshot = new MonitorSnapshot(DateTime.Now, null, new OverlayTelemetry(), 0, [], drivers, [], 0,
            new(Severity.Good, 0, "", "", []), new(false, false, null, 0, 0, 0, 0), 0)
        { KernelMaxCoreInterruptPercent = 45 };
        var processor = new HardwareModelBuilder().Build(HardwareInventory.Empty, snapshot, HardwareCounterSample.Empty)
            .Single(component => component.Category == "Processor");
        var observation = Assert.Single(processor.Observations, item => item.Text.Contains("busiest CPU"));

        Assert.Contains("example.sys", observation.Text);
        Assert.Contains("not necessarily on that CPU", observation.Text);
        Assert.DoesNotContain("most of it", observation.Text);
    }

    [Fact]
    public void ProcessorHardwareShowsActiveClockForEveryLogicalCpu()
    {
        var telemetry = new OverlayTelemetry
        {
            CpuCoreClocksAvailable = true,
            CpuCoreActiveMHz = [5412, 0, 3900],
        };
        var snapshot = new MonitorSnapshot(DateTime.Now, null, telemetry, 0, [], [], [], 0,
            new(Severity.Good, 0, "", "", []), new(false, false, null, 0, 0, 0, 0), 0);

        var processor = new HardwareModelBuilder().Build(HardwareInventory.Empty, snapshot, HardwareCounterSample.Empty)
            .Single(component => component.Category == "Processor");
        var readings = processor.Readings.Where(reading => reading.Name.Contains(" active clock")).ToDictionary(reading => reading.Name);

        Assert.Equal(3, readings.Count);
        Assert.Equal(5412, readings["Logical CPU 0 active clock"].Value);
        Assert.Equal("--", readings["Logical CPU 1 active clock"].Text);
        Assert.Equal(3900, readings["Logical CPU 2 active clock"].Value);
    }

    [Fact]
    public void ProcessorHardwareDoesNotShowPerCpuClocksWhenUnavailable()
    {
        var telemetry = new OverlayTelemetry { CpuCoreActiveMHz = [5412] };
        var snapshot = new MonitorSnapshot(DateTime.Now, null, telemetry, 0, [], [], [], 0,
            new(Severity.Good, 0, "", "", []), new(false, false, null, 0, 0, 0, 0), 0);

        var processor = new HardwareModelBuilder().Build(HardwareInventory.Empty, snapshot, HardwareCounterSample.Empty)
            .Single(component => component.Category == "Processor");

        Assert.DoesNotContain(processor.Readings, reading => reading.Name.Contains(" active clock"));
    }

    [Theory]
    [InlineData(1, "Device")]
    [InlineData(3, null)]
    [InlineData(4, null)]
    [InlineData(8, null)]
    public unsafe void DevicePropertyReadsSmallStringsOnceAndKeepsUnavailableValuesMissing(uint scenario, string? expected)
    {
        propertyReadSizes = [];
        var result = DeviceReader.ReadStringProperty(scenario, Guid.Empty, 7, &ReadProperty);
        Assert.Equal(expected, result);
        Assert.Single(propertyReadSizes);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(6)]
    public unsafe void DevicePropertyGrowthRetriesWithoutTruncationOrReadingBeyondTheReturnedValue(uint scenario)
    {
        propertyReadSizes = [];
        var result = DeviceReader.ReadStringProperty(scenario, Guid.Empty, 7, &ReadProperty);
        Assert.Equal(scenario == 6 ? "short" : new string('\u03A9', 2048), result);
        Assert.Equal(2, propertyReadSizes.Count);
        Assert.True(propertyReadSizes[1] > propertyReadSizes[0]);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(7)]
    public unsafe void FailedOrRepeatedlyGrowingDevicePropertiesStayUnavailable(uint scenario)
    {
        propertyReadSizes = [];
        Assert.Null(DeviceReader.ReadStringProperty(scenario, Guid.Empty, 7, &ReadProperty));
        Assert.Equal(2, propertyReadSizes.Count);
    }

    private static unsafe uint ReadProperty(uint node, ref DeviceReader.PropertyKey key, out uint type, byte* buffer, ref uint size, uint flags)
    {
        Assert.Equal(Guid.Empty, key.Category);
        Assert.Equal(7U, key.Id);
        Assert.Equal(0U, flags);
        propertyReadSizes!.Add(size);
        type = node == 3 ? 7U : 0x12U;
        if (node == 4 || node == 5 && propertyReadSizes.Count == 2) return 0x25;
        if (node == 8) { size = 0; return 0; }
        if (node == 7 && propertyReadSizes.Count == 2) { size *= 2; return 0x1A; }
        var text = node == 1 ? " Device \0" : node == 6 && propertyReadSizes.Count == 2 ? "short\0" : new string('\u03A9', 2048) + "\0";
        var bytes = System.Text.Encoding.Unicode.GetBytes(text);
        if (size < bytes.Length)
        {
            size = (uint)bytes.Length;
            return 0x1A;
        }
        var destination = new Span<byte>(buffer, (int)size);
        destination.Fill(0xCC);
        bytes.CopyTo(destination);
        size = (uint)bytes.Length;
        return 0;
    }

    [Theory]
    [InlineData("CPU Fan")]
    [InlineData("Pump")]
    [InlineData("Chassis Fan")]
    public void ZeroTachometerReadingDoesNotEstablishCoolingFailure(string header)
    {
        var telemetry = new OverlayTelemetry { BoardFans = [new(header, 0)], BoardStoppedFans = [header] };
        var snapshot = new MonitorSnapshot(DateTime.Now, null, telemetry, 0, [], [], [], 0,
            new(Severity.Good, 0, "", "", []), new(false, false, null, 0, 0, 0, 0), 0);
        var board = new HardwareModelBuilder().Build(HardwareInventory.Empty, snapshot, HardwareCounterSample.Empty)
            .Single(component => component.Category == "Motherboard");
        var observation = Assert.Single(board.Observations);
        Assert.Equal(Severity.Notice, observation.Severity);
        Assert.Contains(header, observation.Text);
        Assert.Contains("report 0 RPM", observation.Text);
        Assert.Contains("do not establish", observation.Text);
        Assert.DoesNotContain("stopped after spinning", observation.Text);
        Assert.Contains(board.Readings, reading => reading.Name == header && reading.Value == 0);
    }

    [Fact]
    public void MaximumOperatingDiskTemperatureDoesNotProveFirmwareThrottling()
    {
        var inventory = HardwareInventory.Empty with
        {
            Disks = [new(0, "SSD", "NVMe", "SSD", 1L << 40, "Healthy", null)],
        };
        var counters = HardwareCounterSample.Empty with
        {
            Reliability = new Dictionary<int, DiskReliability> { [0] = new(40, 42, null, null, null, null) },
        };
        var disk = new HardwareModelBuilder().Build(inventory, null, counters).Single(item => item.Category == "Storage");
        Assert.Contains(disk.Facts, fact => fact.Name == "Maximum operating temperature" && fact.Value == "42 °C");
        Assert.Contains(disk.Observations, observation => observation.Text.Contains("maximum operating temperature"));
        Assert.DoesNotContain(disk.Observations, observation => observation.Text.Contains("throttle"));
    }

    private static HardwareDevice Device(string id, string name, string deviceClass, PcieLink? link = null, int problem = 0) =>
        new(id, name, deviceClass, "svc", "svc.sys", "1.0", null, null, null, null, problem, link);

    private static HardwareInventory Inventory(IReadOnlyList<HardwareDevice> devices, IReadOnlyList<MemoryModule>? memory = null,
        IReadOnlyList<DisplayMode>? displays = null, IReadOnlyList<NetworkAdapterInfo>? adapters = null) =>
        HardwareInventory.Empty with { Devices = devices, Memory = memory ?? [], Displays = displays ?? [], Adapters = adapters ?? [], ReadAt = DateTime.Now };

    private static NvmlGpuSample GpuSample(int index, string name, string busId, double memoryClock) =>
        new NvmlGpuSample(DateTime.Now, index, name, busId, index, 2000, memoryClock, 100, 200, 50, index == 0 ? 25 : 75, 10, 0,
            4, 16, 4, 16, 0, 30, index == 0 ? 8L << 30 : 4L << 30, 12L << 30);

    [Theory]
    [InlineData(0UL, "none", false)]
    [InlineData(0x103UL, "idle, app clock setting, display clock setting", false)]
    [InlineData(0x200UL, "unrecognized flags (0x200)", false)]
    [InlineData(0x204UL, "software power cap, unrecognized flags (0x200)", true)]
    [InlineData(0x8000000000000000UL, "unrecognized flags (0x8000000000000000)", false)]
    public void GpuClockFlagsPreserveReasonsWithoutInventingThrottling(ulong mask, string reasons, bool throttled)
    {
        var gpu = Device(@"PCI\GPU", "NVIDIA fixture GPU", "Display");
        var sample = GpuSample(0, gpu.Name, "00000000:01:00.0", 1200) with { ClockEventReasons = mask };
        var snapshot = new MonitorSnapshot(DateTime.Now, null, null, 0, [], [], [], 0,
            new(Severity.Good, 0, "", "", []), new(false, false, null, 0, 0, 0, 0), 0) { GpuStates = [sample] };
        var component = new HardwareModelBuilder().Build(Inventory([gpu]), snapshot, HardwareCounterSample.Empty)
            .Single(item => item.Category == "Graphics");

        Assert.Equal(throttled, sample.Throttled);
        Assert.Contains(component.Facts, fact => fact.Name == "Clock limiters" && fact.Value == reasons);
        Assert.Equal(throttled, component.Observations.Any(observation => observation.Text.Contains("clocks are being held down")));
    }

    [Fact]
    public void MissingGpuClockTelemetryIsUnavailableRatherThanNone()
    {
        var gpu = Device(@"PCI\GPU", "NVIDIA fixture GPU", "Display");
        var sample = GpuSample(0, gpu.Name, "00000000:01:00.0", 1200) with { ClockEventReasons = null };
        var snapshot = new MonitorSnapshot(DateTime.Now, null, null, 0, [], [], [], 0,
            new(Severity.Good, 0, "", "", []), new(false, false, null, 0, 0, 0, 0), 0) { GpuStates = [sample] };
        var component = new HardwareModelBuilder().Build(Inventory([gpu]), snapshot, HardwareCounterSample.Empty)
            .Single(item => item.Category == "Graphics");

        Assert.Contains(component.Facts, fact => fact.Name == "Clock limiters" && fact.Value == "unavailable");
        Assert.DoesNotContain(component.Observations, observation => observation.Text.Contains("clocks are being held down"));
    }

    [Fact]
    public void NarrowedGpuLinkIsANoticeNotAWarningWithoutTrafficEvidence()
    {
        var gpu = Device(@"PCI\VEN_10DE&DEV_2684\1", "RTX", "Display", new PcieLink(1, 8, 4, 16)) with { DedicatedMemoryBytes = 24L << 30 };
        var component = new HardwareModelBuilder().Build(Inventory([gpu]), null, HardwareCounterSample.Empty)
            .Single(item => item.Category == "Graphics");

        Assert.Equal(Severity.Notice, component.Severity);
        Assert.Contains(component.Observations, observation => observation.Severity == Severity.Notice &&
            observation.Text.Contains("x8 of x16") && observation.Text.Contains("Impact unknown"));
        Assert.DoesNotContain(component.Observations, observation => observation.Text.Contains("bandwidth"));
        Assert.Contains(component.Observations, observation => observation.Severity == Severity.Good && observation.Text.Contains("Gen 1"));
        Assert.Contains(component.Facts, fact => fact.Name == "PCIe link" && fact.Value.StartsWith("PCIe 1.0 x8"));
    }

    [Theory]
    [InlineData(14e9, Severity.Warning, "full at x8 of x16")]
    [InlineData(1e9, Severity.Notice, "x8 of x16 lanes; link 6% used now")]
    public void NarrowedGpuLinkIsOnlyAWarningWhenMeasuredTrafficFillsIt(double toDevice, Severity severity, string text)
    {
        var gpu = Device(@"PCI\GPU", "NVIDIA fixture GPU", "Display", new PcieLink(4, 8, 4, 16));
        var sample = GpuSample(0, gpu.Name, "00000000:01:00.0", 1200) with
        {
            PcieGeneration = 4, PcieWidth = 8, PcieReceiveBytesPerSecond = toDevice, PcieTransmitBytesPerSecond = 50e6,
        };
        var snapshot = new MonitorSnapshot(DateTime.Now, null, null, 0, [], [], [], 0,
            new(Severity.Good, 0, "", "", []), new(false, false, null, 0, 0, 0, 0), 0) { GpuStates = [sample] };
        var component = new HardwareModelBuilder().Build(Inventory([gpu]), snapshot, HardwareCounterSample.Empty)
            .Single(item => item.Category == "Graphics");

        Assert.Contains(component.Observations, observation => observation.Severity == severity && observation.Text.Contains(text));
        Assert.Contains(component.Readings, reading => reading.Name == "PCIe in" && reading.Value == toDevice);
        Assert.DoesNotContain(component.Observations, observation => observation.Text.Contains("Impact unknown"));
    }

    [Fact]
    public void LiveLinkOverridesInventoryLink()
    {
        var gpu = Device(@"PCI\GPU", "GPU", "Display", new PcieLink(4, 16, 4, 16));
        var counters = HardwareCounterSample.Empty with { Links = new Dictionary<string, PcieLink> { [gpu.InstanceId] = new(4, 4, 4, 16) } };
        var component = new HardwareModelBuilder().Build(Inventory([gpu]), null, counters).Single(item => item.Category == "Graphics");

        Assert.Equal(Severity.Notice, component.Severity);
    }

    [Fact]
    public void ReportsTelemetryForEachGpuByPciLocation()
    {
        var first = Device(@"PCI\GPU\0", "NVIDIA GeForce RTX A", "Display") with
        {
            Location = "PCI bus 1, device 0, function 0",
        };
        var second = Device(@"PCI\GPU\1", "NVIDIA GeForce RTX B", "Display") with
        {
            Location = "PCI bus 9, device 0, function 0",
        };
        var samples = new[]
        {
            GpuSample(0, "NVIDIA GeForce RTX A", "00000000:01:00.0", 1200),
            GpuSample(1, "NVIDIA GeForce RTX B", "00000000:09:00.0", 6000),
        };
        var snapshot = new MonitorSnapshot(DateTime.Now, null, null, 0, [], [], [], 0,
            new(Severity.Good, 0, "", "", []), new(false, false, null, 0, 0, 0, 0), 0)
        {
            GpuStates = samples,
            GpuStateChangesLastMinuteByIndex = new Dictionary<int, int> { [0] = 2, [1] = 5 },
            GpuPcieReplaysSinceStartByIndex = new Dictionary<int, long> { [0] = 3, [1] = 7 },
        };

        var components = new HardwareModelBuilder().Build(Inventory([first, second]), snapshot, HardwareCounterSample.Empty)
            .Where(item => item.Category == "Graphics")
            .ToDictionary(item => item.Name);

        Assert.Equal(1200, components[first.Name].Readings.Single(reading => reading.Name == "Memory clock").Value);
        Assert.Equal(6000, components[second.Name].Readings.Single(reading => reading.Name == "Memory clock").Value);
        Assert.Equal(25, components[first.Name].Readings.Single(reading => reading.Name == "Load").Value);
        Assert.Equal(75, components[second.Name].Readings.Single(reading => reading.Name == "Load").Value);
        Assert.Equal(8L << 30, components[first.Name].Readings.Single(reading => reading.Name == "Video memory used").Value);
        Assert.Equal(4L << 30, components[second.Name].Readings.Single(reading => reading.Name == "Video memory used").Value);
        Assert.Equal(2, components[first.Name].Readings.Single(reading => reading.Name == "P-state / memory clock changes (1 min)").Value);
        Assert.Equal(5, components[second.Name].Readings.Single(reading => reading.Name == "P-state / memory clock changes (1 min)").Value);
        Assert.Contains(components[first.Name].Facts, fact => fact.Name == "PCIe replays since start" && fact.Value == "3");
        Assert.Contains(components[second.Name].Facts, fact => fact.Name == "PCIe replays since start" && fact.Value == "7");
    }

    [Fact]
    public void DoesNotMisattributeNvmlSamplesWhenMultipleGpuLocationsAreUnknown()
    {
        var first = Device(@"PCI\GPU\0", "NVIDIA GeForce RTX A", "Display");
        var second = Device(@"PCI\GPU\1", "NVIDIA GeForce RTX B", "Display");
        var snapshot = new MonitorSnapshot(DateTime.Now, null, null, 0, [], [], [], 0,
            new(Severity.Good, 0, "", "", []), new(false, false, null, 0, 0, 0, 0), 0)
        {
            GpuStates =
            [
                GpuSample(0, "NVIDIA GeForce RTX A", "00000000:01:00.0", 1200),
                GpuSample(1, "NVIDIA GeForce RTX B", "00000000:09:00.0", 6000),
            ],
        };

        var components = new HardwareModelBuilder().Build(Inventory([first, second]), snapshot, HardwareCounterSample.Empty)
            .Where(item => item.Category == "Graphics");

        Assert.All(components, component => Assert.DoesNotContain(component.Readings, reading => reading.Name == "Memory clock"));

        var partialSnapshot = snapshot with { GpuStates = [snapshot.GpuStates[0]] };
        var partialComponents = new HardwareModelBuilder().Build(Inventory([first, second]), partialSnapshot, HardwareCounterSample.Empty)
            .Where(item => item.Category == "Graphics");
        Assert.All(partialComponents, component => Assert.DoesNotContain(component.Readings, reading => reading.Name == "Memory clock"));
    }

    [Fact]
    public void FlagsSlowDisplaySlowMemoryAndProblemDevices()
    {
        var components = new HardwareModelBuilder().Build(
            Inventory(
                [Device(@"USB\VID_0000&PID_0002\1", "Unknown USB Device", "USB", problem: 43)],
                [new MemoryModule("A1", "Vendor", "KIT-1", 16L << 30, 6000, 4800), new MemoryModule("B1", "Vendor", "KIT-1", 16L << 30, 6000, 6000)],
                [new DisplayMode(@"\\.\DISPLAY1", 2560, 1440, 60, 165)]),
            null, HardwareCounterSample.Empty);

        Assert.Equal(Severity.Warning, components.Single(item => item.Category == "Displays").Severity);
        var memory = components.Single(item => item.Category == "Memory");
        Assert.Contains(memory.Observations, observation => observation.Text.Contains("A1 runs at 4800"));
        Assert.DoesNotContain(memory.Observations, observation => observation.Text.Contains("B1"));
        var problem = components.Single(item => item.Category == "Devices with problems");
        Assert.Equal(Severity.Warning, problem.Severity);
        Assert.Contains("code 43", problem.Summary);
    }

    [Fact]
    public void NetworkErrorsCountOnlySinceStartAndKeepHistory()
    {
        var adapter = new NetworkAdapterInfo("Intel(R) Ethernet #2", "Ethernet", 1_000_000_000, true, @"PCI\NIC");
        var instance = HardwareCounters.InstanceName(adapter.Name);
        Assert.Equal("Intel[R] Ethernet _2", instance);
        HardwareCounterSample Sample(double errors, double received) => HardwareCounterSample.Empty with
        {
            Adapters = new Dictionary<string, AdapterCounters> { [instance] = new(received, 0, 1e9, errors, 0, 0) },
        };

        var builder = new HardwareModelBuilder();
        var inventory = Inventory([], adapters: [adapter]);
        var first = builder.Build(inventory, null, Sample(500, 1000)).Single(item => item.Category == "Network");
        Assert.Equal(Severity.Good, first.Severity);

        var second = builder.Build(inventory, null, Sample(503, 3000)).Single(item => item.Category == "Network");
        Assert.Equal(Severity.Notice, second.Severity);
        var receive = second.Readings.Single(reading => reading.Name == "Receive");
        Assert.Equal(1000, receive.Minimum);
        Assert.Equal(3000, receive.Maximum);
        Assert.Equal(2000, receive.Average);
    }

    [Fact]
    public void MissingHardwareCountersAreNotDisplayedAsZeroOrUsedAsErrorBaselines()
    {
        var adapter = new NetworkAdapterInfo("Ethernet", "Ethernet", 1_000_000_000, true, null);
        var builder = new HardwareModelBuilder();
        var inventory = Inventory([], adapters: [adapter]) with
        {
            Disks = [new(0, "SSD", "NVMe", "SSD", 1L << 40, "Healthy", null)],
        };
        HardwareCounterSample Sample(double errors) => HardwareCounterSample.Empty with
        {
            Adapters = new Dictionary<string, AdapterCounters>
            {
                ["Ethernet"] = new(0, double.NaN, 1e9, errors, double.NaN, double.NaN),
            },
            Disks = new Dictionary<int, DiskCounters>
            {
                [0] = new(50, 100, double.NaN, 0, double.NaN, double.NaN, "") { ReadOperationsPerSecond = 1 },
            },
        };
        var first = builder.Build(inventory, null, Sample(double.NaN));
        var nic = first.Single(item => item.Category == "Network");
        Assert.Contains(nic.Readings, reading => reading.Name == "Receive" && reading.Value == 0);
        Assert.DoesNotContain(nic.Readings, reading => reading.Name is "Send" or "Receive errors since start");
        Assert.DoesNotContain("NaN", nic.Summary);
        var disk = first.Single(item => item.Category == "Storage");
        Assert.DoesNotContain(disk.Readings, reading => reading.Name is "Write" or "Write latency" or "Queue length");
        Assert.Contains(disk.Observations, observation => observation.Text.Contains("100 ms"));
        var noOperations = Sample(double.NaN) with
        {
            Disks = new Dictionary<int, DiskCounters> { [0] = new(50, 100, 100, 0, 0, 0, "") },
        };
        var unmeasured = builder.Build(inventory, null, noOperations).Single(item => item.Category == "Storage");
        Assert.DoesNotContain(unmeasured.Readings, reading => reading.Name is "Read latency" or "Write latency");
        Assert.DoesNotContain(unmeasured.Observations, observation => observation.Text.Contains("100 ms"));

        var recovered = builder.Build(inventory, null, Sample(500)).Single(item => item.Category == "Network");
        Assert.Contains(recovered.Readings, reading => reading.Name == "Receive errors since start" && reading.Value == 0);
        var later = builder.Build(inventory, null, Sample(503)).Single(item => item.Category == "Network");
        Assert.Contains(later.Readings, reading => reading.Name == "Receive errors since start" && reading.Value == 3);
        Assert.Equal(Severity.Notice, later.Severity);
    }

    [Fact]
    public void MissingAndInvalidPdhValuesRemainUnavailableButMeasuredZeroSurvives()
    {
        var values = new Dictionary<string, double> { ["zero"] = 0, ["bad"] = -1, ["infinite"] = double.PositiveInfinity };
        Assert.Equal(0, HardwareCounters.Reading(values, "zero"));
        Assert.True(double.IsNaN(HardwareCounters.Reading(values, "missing")));
        Assert.True(double.IsNaN(HardwareCounters.Reading(values, "bad")));
        Assert.True(double.IsNaN(HardwareCounters.Reading(values, "infinite")));
    }
}
