using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Hardware;
using ResponsivenessManager.Core.Recording;

namespace ResponsivenessManager.Tests;

public sealed class WindowsGpuTelemetryTests
{
    [Fact]
    public void WindowsSensorsUseDocumentedUnitsAndDoNotTurnPowerPercentageIntoWatts()
    {
        var sensors = WindowsGpuSensors.Project(0, new()
        {
            Temperature = 625, Power = 421, FanRpm = 1200, MemoryFrequency = 1_250_000_000, MaximumMemoryFrequency = 2_000_000_000,
        }, null);
        Assert.Equal(62.5, sensors.Single(sensor => sensor.Kind == "Temperature").Value);
        Assert.Equal(1250, sensors.Single(sensor => sensor.Kind == "Clock").Value);
        Assert.Equal(42.1, sensors.Single(sensor => sensor.Kind == "Load").Value);
        Assert.DoesNotContain(sensors, sensor => sensor.Unit == "W");
        Assert.All(sensors, sensor => Assert.Equal("Windows D3DKMT", sensor.Source));
    }

    [Fact]
    public void UnsupportedOrFailedNativeQueriesDoNotInventZeroSensors()
    {
        Assert.Empty(WindowsGpuSensors.Project(unchecked((int)0xC000000D), new() { Temperature = 500 }, null));
        Assert.Empty(WindowsGpuSensors.Project(0, new(), null));
        var stopped = Assert.Single(WindowsGpuSensors.Project(0, new(), new() { MaximumFanRpm = 3000 }));
        Assert.Equal("Fan", stopped.Kind);
        Assert.Equal(0, stopped.Value);
    }

    [Fact]
    public void NativeClocksRejectObservedIntelDriverValuesAboveItsOwnReportedCeiling()
    {
        Assert.Null(WindowsGpuSensors.ClockMHz(8_550_000_000, 1_550_000_000, 1_550_000_000));
        Assert.Null(WindowsGpuSensors.ClockMHz(600_000_000, 0, 0));
        Assert.Null(WindowsGpuSensors.ClockMHz(0, 1_550_000_000, 1_550_000_000));
        Assert.Equal(10701, WindowsGpuSensors.ClockMHz(10_701_000_000, 10_501_000_000, 10_701_000_000));
    }

    [Fact]
    public void NativeSensorsTakePrecedenceWithoutDiscardingVendorOnlyReadings()
    {
        var native = new GpuSensorReading("GPU Core", "Temperature", 50, "C") { Source = "Windows D3DKMT" };
        var merged = GpuSensorMonitor.Merge([native],
        [
            new("GPU Core", "Temperature", 60, "C"),
            new("GPU Hot Spot", "Temperature", 70, "C"),
            new("GPU Package", "Power", 100, "W"),
        ]);
        Assert.Equal(3, merged.Count);
        Assert.Same(native, merged.Single(sensor => sensor.Name == "GPU Core"));
        Assert.Contains(merged, sensor => sensor.Unit == "W");
    }

    [Fact]
    public void HeadlineSensorsPreferValidWindowsValuesAndPreserveVendorFallback()
    {
        var sample = new WindowsGpuSample(Adapter(1, "GPU", "GPU"), null, new Dictionary<string, double?>(), null, null)
        {
            Sensors =
            [
                new("GPU Core", "Temperature", 51, "C") { Source = "Windows D3DKMT" },
                new("GPU Memory", "Clock", double.NaN, "MHz") { Source = "Windows D3DKMT" },
                new("GPU Memory", "Clock", 900, "MHz") { Source = "LibreHardwareMonitor" },
            ],
        };

        var temperature = sample.PreferSensor("GPU Core", "Temperature", "C", 60);
        Assert.Equal(51, temperature?.Value);
        Assert.Equal("Windows D3DKMT", temperature?.Source);
        var memory = sample.PreferSensor("GPU Memory", "Clock", "MHz", 1000);
        Assert.Equal(1000, memory?.Value);
        Assert.Equal("NVML", memory?.Source);
        Assert.Equal(900, sample.PreferSensor("GPU Memory", "Clock", "MHz", double.NaN)?.Value);
        Assert.Null(sample.PreferSensor("GPU Core", "Clock", "MHz", -1));
    }

    [Fact]
    public void HardwarePagePrefersWindowsSensorsButKeepsVendorOnlyMetrics()
    {
        var adapter = Adapter(1, "NVIDIA RTX", @"PCI\GPU\1");
        var sample = new WindowsGpuSample(adapter, 30, new Dictionary<string, double?>(), 0, 0)
        {
            Sensors =
            [
                new("GPU Core", "Temperature", 50, "C") { Source = "Windows D3DKMT" },
                new("GPU Memory", "Clock", 1200, "MHz") { Source = "Windows D3DKMT" },
            ],
        };
        var time = DateTime.Now;
        var snapshot = new MonitorSnapshot(time, null, null, 0, [], [], [], 0,
            new(Severity.Good, 0, "", "", []), new(false, false, null, 0, 0, 0, 0), 0)
        {
            GpuAdapters = [sample],
            GpuStates = [new NvmlGpuSample(time, 0, "NVIDIA RTX", null, 0, 2000, 1000,
                100, 200, 60, 30, 20, 0, 4, 16, 4, 16, 0, 30)],
        };

        var graphics = new HardwareModelBuilder().Build(
            HardwareInventory.Empty with { Devices = [Device(adapter)], ReadAt = time }, snapshot, HardwareCounterSample.Empty)
            .Single(component => component.Category == "Graphics");

        Assert.Equal(50, graphics.Readings.Single(reading => reading.Name == "Temperature").Value);
        Assert.Equal(1200, graphics.Readings.Single(reading => reading.Name == "Memory clock").Value);
        Assert.Equal(2000, graphics.Readings.Single(reading => reading.Name == "Graphics clock").Value);
        Assert.Equal(100, graphics.Readings.Single(reading => reading.Name == "Board power").Value);
    }

    [Theory]
    [InlineData("phys_0_eng_10_engtype_Copy", 0u, 10u)]
    [InlineData("phys_1_eng_2_engtype_3D", 1u, 2u)]
    public void NativeNodeQueriesKeepPhysicalAndEngineIdentity(string key, uint physical, uint ordinal) =>
        Assert.Equal((physical, ordinal), WindowsGpuSensors.ParseNode(key));

    [Theory]
    [InlineData("eng_0_engtype_3D")]
    [InlineData("phys_bad_eng_0_engtype_3D")]
    [InlineData("phys_0_eng_-1_engtype_3D")]
    public void NativeNodeQueriesRejectUnidentifiedEngines(string key) =>
        Assert.Null(WindowsGpuSensors.ParseNode(key));

    [Fact]
    public void MissingGpuEngineReadingsDoNotThrowOrBecomeAnIdleEngine()
    {
        var sample = new WindowsGpuSample(Adapter(1, "GPU", "GPU"), null, new Dictionary<string, double?>(), null, null);
        Assert.Null(sample.BusiestEngine);
        sample = sample with { Engines = new Dictionary<string, double?>
        {
            ["missing"] = null, ["invalid"] = double.NaN, ["negative"] = -1, ["infinite"] = double.PositiveInfinity,
        } };
        Assert.Null(sample.BusiestEngine);
    }

    [Fact]
    public void BusiestGpuEnginePreservesIdentityWithoutAddingDifferentEngines()
    {
        var sample = new WindowsGpuSample(Adapter(1, "GPU", "GPU"), 70,
            new Dictionary<string, double?> { ["3D"] = 20, ["Copy"] = 70, ["Compute"] = double.NaN }, null, null);
        Assert.Equal("Copy", sample.BusiestEngine?.Key);
        Assert.Equal(70d, sample.BusiestEngine?.Value);
    }

    [Theory]
    [InlineData("phys_0_eng_0_engtype_3D", "3D / 0")]
    [InlineData("phys_0_eng_10_engtype_Copy", "Copy / 10")]
    [InlineData("phys_0_eng_1_engtype_VideoDecode", "Video decode / 1")]
    [InlineData("phys_1_eng_0_engtype_3D", "3D / 0 (physical 1)")]
    [InlineData("3D", "3D")]
    public void EngineLabelsKeepIdentityWithoutExposingCounterSyntax(string instance, string expected) =>
        Assert.Equal(expected, WindowsGpuSample.EngineLabel(instance));

    [Theory]
    [InlineData("pid_42_luid_0x0_0x143E9_phys_0_eng_0_engtype_3D", 0x143E9UL)]
    [InlineData("pid_42_luid_0x1_0x143E9_phys_0_eng_0_engtype_3D", 0x1000143E9UL)]
    [InlineData("luid_0x0_0x1468341_phys_0", 0x1468341UL)]
    [InlineData("pid_42_phys_0_eng_0_engtype_3D", null)]
    [InlineData("luid_0xInvalid_0x1_phys_0", null)]
    public void CounterIdentityUsesTheEntireLuidInsteadOfPhysicalIndex(string instance, ulong? expected) =>
        Assert.Equal(expected, WindowsGpuAdapters.ParseLuid(instance));

    [Fact]
    public void EngineLoadSumsProcessesWithoutCombiningDifferentEnginesAndKeepsMissingValues()
    {
        var engines = new Dictionary<string, double?>();
        GpuProcessCounters.AccumulateAdapterEngine(engines, "3D", 25);
        GpuProcessCounters.AccumulateAdapterEngine(engines, "3D", 30);
        GpuProcessCounters.AccumulateAdapterEngine(engines, "Copy", 0);
        Assert.Equal(55, engines["3D"]);
        Assert.Equal(0, engines["Copy"]);
        GpuProcessCounters.AccumulateAdapterEngine(engines, "3D", 80);
        Assert.Equal(100, engines["3D"]);
        GpuProcessCounters.AccumulateAdapterEngine(engines, "Copy", null);
        GpuProcessCounters.AccumulateAdapterEngine(engines, "Copy", 20);
        Assert.Null(engines["Copy"]);
    }

    [Fact]
    public void ProcessEnginePeaksKeepSecondaryAdaptersAndIsolateMissingSamples()
    {
        var peaks = new Dictionary<ulong, double?>();
        GpuProcessCounters.AccumulateProcessAdapterEngine(peaks, 1, 80);
        GpuProcessCounters.AccumulateProcessAdapterEngine(peaks, 2, 20);
        GpuProcessCounters.AccumulateProcessAdapterEngine(peaks, 2, 35);
        GpuProcessCounters.AccumulateProcessAdapterEngine(peaks, 2, 10);
        Assert.Equal(80, peaks[1]);
        Assert.Equal(35, peaks[2]);

        GpuProcessCounters.AccumulateProcessAdapterEngine(peaks, 1, null);
        GpuProcessCounters.AccumulateProcessAdapterEngine(peaks, 1, 10);
        Assert.Null(peaks[1]);
        Assert.Equal(35, peaks[2]);
    }

    [Fact]
    public void HardwareAndRecordingsKeepMixedVendorGpuReadingsSeparate()
    {
        var first = Adapter(1, "NVIDIA RTX", @"PCI\GPU\1");
        var second = Adapter(2, "AMD integrated", @"PCI\GPU\2");
        var samples = new[]
        {
            new WindowsGpuSample(first, 30, new Dictionary<string, double?> { ["phys_0_eng_0_engtype_3D"] = 30 }, 4L << 30, 1L << 30)
            {
                Sensors = [new("GPU Core", "Temperature", 45, "C"), new("GPU Core", "Clock", 2000, "MHz")],
            },
            new WindowsGpuSample(second, 0, new Dictionary<string, double?> { ["phys_0_eng_0_engtype_3D"] = 0 }, 512L << 20, 256L << 20)
            {
                Sensors = [new("GPU VR SoC", "Temperature", 55, "C"), new("GPU Core", "Clock", 600, "MHz")],
            },
        };
        var snapshot = new MonitorSnapshot(DateTime.Now, null, null, 0, [], [], [], 0,
            new(Severity.Good, 0, "", "", []), new(false, false, null, 0, 0, 0, 0), 0)
        {
            GpuAdapters = samples,
        };
        var devices = new[] { Device(first), Device(second) };
        var components = new HardwareModelBuilder().Build(
            HardwareInventory.Empty with { Devices = devices, ReadAt = DateTime.Now }, snapshot, HardwareCounterSample.Empty);
        var graphics = components.Where(component => component.Category == "Graphics").ToDictionary(component => component.Name);
        Assert.Equal(30, graphics[first.Name].Readings.Single(reading => reading.Name == "Load").Value);
        Assert.Equal(0, graphics[second.Name].Readings.Single(reading => reading.Name == "Load").Value);
        Assert.Equal(600, graphics[second.Name].Readings.Single(reading => reading.Name == "GPU Core (Clock)").Value);
        Assert.DoesNotContain(graphics[second.Name].Readings, reading => reading.Name == "GPU Core (Temperature)");

        var frame = SessionRecorder.ToFrame(snapshot);
        Assert.Equal(2, frame.Evidence!.GpuAdapters!.Count);
        var metrics = RecordingMetrics.From([frame]);
        Assert.Equal(4L << 30, metrics.Single(metric => metric.Group.Contains(first.Id) && metric.Name == "Dedicated memory used (avg)").Value);
        Assert.Equal(256L << 20, metrics.Single(metric => metric.Group.Contains(second.Id) && metric.Name == "Shared memory used (avg)").Value);
        Assert.Equal(55, metrics.Single(metric => metric.Group.Contains(second.Id) && metric.Name == "GPU VR SoC (Temperature) (peak)").Value);
        Assert.DoesNotContain(metrics, metric => metric.Group == "GPU");
    }

    [Fact]
    public void IntegratedGpuTargetIsNotAttributedToTheSoleNvidiaAdapter()
    {
        var time = DateTime.Now;
        var target = new ProcessRow(42, "integrated.exe", 0, 0, null, false, 0, 0, null, null, 0, 0, true)
        {
            GpuAdapterLuid = 2,
        };
        var snapshot = new MonitorSnapshot(time, null, null, 0, [target], [], [], 0,
            new(Severity.Good, 0, "", "", []), new(false, false, null, 0, 0, 0, 0), 0)
        {
            GpuAdapters =
            [
                new(Adapter(1, "NVIDIA RTX", @"PCI\GPU\1"), 99, new Dictionary<string, double?>(), 0, 0),
                new(Adapter(2, "AMD integrated", @"PCI\GPU\2"), 10, new Dictionary<string, double?>(), 0, 0),
            ],
            GpuStates = [new NvmlGpuSample(time, 0, "NVIDIA RTX", "00000000:01:00.0", 0, 2000, 1000,
                100, 200, 50, 99, 20, 0, 4, 16, 4, 16, 0, 30, 0, 8L << 30)],
        };
        var frame = SessionRecorder.ToFrame(snapshot);
        Assert.Equal(10, frame.GpuLoadPercent);
        Assert.Null(frame.Evidence!.GpuState);
        var unknown = SessionRecorder.ToFrame(snapshot with { Processes = [target with { GpuAdapterLuid = null }] });
        Assert.Null(unknown.GpuLoadPercent);
        Assert.Null(unknown.Evidence!.GpuState);
    }

    private static WindowsGpuAdapter Adapter(ulong luid, string name, string id) => new(luid, name, 8L << 30, 16L << 30, id, null);
    private static HardwareDevice Device(WindowsGpuAdapter adapter) => new(adapter.InstanceId!, adapter.Name, "Display",
        null, null, null, null, null, null, null, 0, null);
}
