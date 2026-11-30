using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using ResponsivenessManager.Core.Hardware;
using ResponsivenessManager.Core.ResourceMonitor;
using Xunit.Abstractions;

namespace ResponsivenessManager.Tests;

public sealed class WindowsStorageTests(ITestOutputHelper output)
{
    [Fact]
    public void VolumeExtentsKeepEveryDiskWithoutDuplicatingSpanningVolumeCapacity()
    {
        var data = new byte[8 + 3 * 24];
        BinaryPrimitives.WriteUInt32LittleEndian(data, 3);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(32), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(56), 0);
        Assert.Equal([0, 2], WindowsStorageReader.ParseExtents(data));
        Assert.Null(WindowsStorageReader.ParseExtents(data[..32]));
        Assert.Null(WindowsStorageReader.ParseExtents(null));
    }

    [Fact]
    public void NativeDescriptorsRejectInvalidOffsetsAndUnterminatedStrings()
    {
        var data = new byte[64];
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16), 40);
        Encoding.ASCII.GetBytes("Native disk").CopyTo(data, 40);
        Assert.Equal("Native disk", WindowsStorageReader.DescriptorString(data, 16));
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16), uint.MaxValue);
        Assert.Empty(WindowsStorageReader.DescriptorString(data, 16));
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16), 63);
        data[63] = 65;
        Assert.Empty(WindowsStorageReader.DescriptorString(data, 16));
    }

    [Fact]
    public void TemperatureRequiresARealCompositeSensorAndRejectsUnsupportedSentinel()
    {
        var data = new byte[40];
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), 40);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(12), 1);
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(26), 45);
        Assert.Equal(45, WindowsStorageReader.Temperature(data));
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(26), short.MinValue);
        Assert.Null(WindowsStorageReader.Temperature(data));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(12), 0);
        Assert.Null(WindowsStorageReader.Temperature(data));
    }

    [Fact]
    public void VolumeAllocationUnitsAreOverflowChecked()
    {
        Assert.Equal(40960, WindowsStorageReader.AllocationBytes(10, 8, 512));
        Assert.Null(WindowsStorageReader.AllocationBytes(ulong.MaxValue, 8, 512));
        Assert.Null(WindowsStorageReader.AllocationBytes(10, 0, 512));
    }

    [Fact]
    public void IdleIoHasRealZeroThroughputButNoInventedZeroLatency()
    {
        var values = StorageUsageHistory.Values(new(0, 0, 0, 0, 0, 0, "") { ReadOperationsPerSecond = 0, WriteOperationsPerSecond = 0 });
        Assert.Equal(0, values["Read"]);
        Assert.Equal(0, values["ReadIOPS"]);
        Assert.Null(values["ReadMs"]);
        Assert.Null(values["WriteMs"]);
        Assert.All(StorageUsageHistory.Values(null).Values, value => Assert.Null(value));
    }

    [Fact]
    public void HistoriesStayWithDeviceIdentityAndDoNotBridgeReplacementOrMissingSamples()
    {
        var history = new StorageUsageHistory();
        var disk = new StorageDisk(0, "original", "Disk", "NVMe", "SSD", 100, null, 512, 4096, true);
        HardwareCounterSample Sample(long at, StorageDisk identity) => HardwareCounterSample.Empty with
        {
            Disks = new Dictionary<int, DiskCounters> { [0] = new(25, 2, 0, 1024, 0, 1, "") { ReadOperationsPerSecond = 10, WriteOperationsPerSecond = 0 } },
            Storage = new(at, [identity], [], null),
        };
        history.Track(1000, DateTime.Now, Sample(1000, disk));
        history.Track(2000, DateTime.Now, Sample(2000, disk with { Key = "replacement" }));
        Assert.Equal(1024, history.Get("original")!.Points[0].Values["Read"]);
        Assert.Null(history.Get("original")!.Points[1].Values["Read"]);
        Assert.Single(history.Get("replacement")!.Points);
        history.Track(40000, DateTime.Now, Sample(2000, disk with { Key = "replacement" }));
        Assert.Null(history.Get("replacement")!.Points.Last().Values["Read"]);
    }

    [Fact]
    public void DiskAttributionSurvivesJsonAndOldFileRowsStayUnattributed()
    {
        var row = new FileActivityRow(42, "file", 100, 0, "Normal", 2) { DiskNumber = 3 };
        Assert.Equal(3, JsonSerializer.Deserialize<FileActivityRow>(JsonSerializer.Serialize(row))!.DiskNumber);
        Assert.Null(JsonSerializer.Deserialize<FileActivityRow>("""{"ProcessId":42,"File":"old","ReadBytesPerSecond":0,"WriteBytesPerSecond":0,"Priority":"","ResponseMs":0}""")!.DiskNumber);
    }

    [Fact]
    public async Task NativeReadOnlyInventoryMapsLocalVolumesAndKeepsDeviceIdentity()
    {
        if (!OperatingSystem.IsWindows()) return;
        var reader = new WindowsStorageReader();
        var first = reader.Read(includeHealth: true);
        output.WriteLine(JsonSerializer.Serialize(first));
        Assert.NotEmpty(first.Disks);
        Assert.Equal(first.Disks.Count, first.Disks.Select(disk => disk.Key).Distinct().Count());
        Assert.All(first.Disks, disk => Assert.True(disk.Number >= 0));
        Assert.Contains(first.Volumes, volume => volume.DiskNumbers.Count > 0 && volume.TotalBytes > 0);
        var next = reader.Read();
        Assert.Equal(first.Disks.Select(disk => disk.Key), next.Disks.Select(disk => disk.Key));
        Assert.All(next.Volumes.Where(volume => volume.TotalBytes.HasValue), volume =>
        {
            Assert.True(volume.TotalBytes > 0);
            Assert.True(volume.AvailableBytes is >= 0 && volume.AvailableBytes <= volume.TotalBytes);
            Assert.True(volume.UsedBytes is >= 0 && volume.UsedBytes <= volume.TotalBytes);
        });
        using var performance = new HardwareCounters();
        await Task.Delay(1100);
        var measured = performance.Sample([], includeReliability: false);
        Assert.Contains(next.Disks, disk => measured.Disks.ContainsKey(disk.Number));
        output.WriteLine(JsonSerializer.Serialize(measured.Disks.ToDictionary(pair => pair.Key, pair => StorageUsageHistory.Values(pair.Value))));
        Assert.All(measured.Disks.Values, counter =>
        {
            if (counter.ReadOperationsPerSecond == 0) Assert.True(double.IsNaN(counter.ReadLatencyMs));
            if (counter.WriteOperationsPerSecond == 0) Assert.True(double.IsNaN(counter.WriteLatencyMs));
        });
    }
}
