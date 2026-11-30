using System.Diagnostics;
using ResponsivenessManager.Core.Hardware;
using Xunit.Abstractions;

namespace ResponsivenessManager.Tests;

public sealed class InterruptConfigurationTests(ITestOutputHelper output)
{
    private static DeviceInterruptConfiguration Device(ulong? affinity = null, InterruptMode mode = InterruptMode.MessageSignaled,
        int messages = 4, IReadOnlyList<long>? irqs = null, string? priority = null, bool shared = false,
        string id = "device", string name = "Device", string? service = null) =>
        new(id, name, service, mode, messages, irqs ?? [0xFFFFFFFE], affinity, true, null, null, priority, null, shared);

    [Theory]
    [InlineData(1UL, "core 0")]
    [InlineData(15UL, "cores 0–3")]
    [InlineData(60UL, "cores 2–5")]
    [InlineData(0b110101UL, "cores 0, 2, 4–5")]
    [InlineData(0x8000000000000000UL, "core 63")]
    [InlineData(ulong.MaxValue, "all cores")]
    [InlineData(0UL, "core chosen by Windows")]
    [InlineData(null, "core chosen by Windows")]
    public void AffinityFormatsAllocatedLogicalProcessorRanges(ulong? affinity, string expected) =>
        Assert.Equal(IsAllCores(affinity) ? "all cores" : expected, Device(affinity).AffinityText);

    private static bool IsAllCores(ulong? affinity)
    {
        var processors = Math.Min(Environment.ProcessorCount, 64);
        var all = processors == 64 ? ulong.MaxValue : (1UL << processors) - 1;
        return affinity == all;
    }

    [Fact]
    public void RequestedAffinityIsNotMisrepresentedAsActualAllocation()
    {
        var device = Device() with { AffinityOverride = 1, Policy = "SpecifiedProcessors" };
        Assert.Equal("affinity unknown", device.AffinityText);
        var processors = Math.Min(Environment.ProcessorCount, 64);
        var all = processors == 64 ? ulong.MaxValue : (1UL << processors) - 1;
        Assert.Equal("all cores", Device(all).AffinityText);
    }

    [Fact]
    public void SummaryFormatsMsiCountsPriorityAndSharedLine()
    {
        Assert.Equal($"MSI, 4 messages, {(IsAllCores(15) ? "all cores" : "cores 0–3")}, normal priority", Device(15, priority: "normal").Summary);
        var oneCore = IsAllCores(1) ? "all cores" : "core 0 only";
        Assert.Equal($"MSI, 1 message, {oneCore}", Device(1, messages: 1).Summary);
        Assert.Equal($"Line-based IRQ 16 (shared), {oneCore}",
            Device(1, InterruptMode.LineBased, 1, [16], shared: true).Summary);
        Assert.Equal("Interrupt mode unknown, core chosen by Windows", Device(mode: InterruptMode.Unknown).Summary);
        Assert.Equal("Line-based IRQ 0, 8–10, 16, core chosen by Windows", Device(mode: InterruptMode.LineBased, irqs: [16, 10, 0, 9, 8, 8]).Summary);
    }

    [Fact]
    public void SharingUsesActualLineAllocationsAndNamesPeersNotMsiVectors()
    {
        var devices = InterruptConfigurationReader.WithSharedLines([
            Device(1, InterruptMode.LineBased, 2, [16, 16], id: "a", name: "Audio"),
            Device(1, InterruptMode.LineBased, 1, [16], id: "b", name: "USB"),
            Device(1, InterruptMode.LineBased, 1, [17], id: "c"),
            Device(1, irqs: [16], id: "d"),
        ]);
        Assert.True(devices[0].SharedLine);
        Assert.Equal($"Line-based IRQ 16 (shared with USB), {(IsAllCores(1) ? "all cores" : "core 0 only")}", devices[0].Summary);
        Assert.True(devices[1].SharedLine);
        Assert.False(devices[2].SharedLine);
        Assert.False(devices[3].SharedLine);
    }

    [Fact]
    public void MsiDetectionUsesAllocationNotMerelyEnabledRegistryPolicy()
    {
        Assert.Equal(InterruptMode.MessageSignaled, InterruptConfigurationReader.DetermineMode([0xFFFFFFFE], null));
        Assert.Equal(InterruptMode.MessageSignaled, InterruptConfigurationReader.DetermineMode([-2], false));
        Assert.Equal(InterruptMode.MessageSignaled, InterruptConfigurationReader.DetermineMode([32, 33], true));
        Assert.Equal(InterruptMode.LineBased, InterruptConfigurationReader.DetermineMode([16], true));
        Assert.Equal(InterruptMode.LineBased, InterruptConfigurationReader.DetermineMode([16, 17], false));
        Assert.Equal(InterruptMode.Unknown, InterruptConfigurationReader.DetermineMode([], true));
    }

    [Fact]
    public void RegistryAffinityDecodesLittleEndianBinaryWithoutInventingMissingValues()
    {
        Assert.Equal(0x8000000000000001UL, InterruptConfigurationReader.AffinityMask(new byte[] { 1, 0, 0, 0, 0, 0, 0, 128 }));
        Assert.Equal(15UL, InterruptConfigurationReader.AffinityMask(new byte[] { 15, 0, 0, 0 }));
        Assert.Null(InterruptConfigurationReader.AffinityMask(null));
        Assert.Null(InterruptConfigurationReader.AffinityMask(Array.Empty<byte>()));
        Assert.Null(InterruptConfigurationReader.AffinityMask(new byte[9]));
    }

    [Fact]
    public void ServiceLookupIsCaseInsensitiveAndPrefersLargestAllocation()
    {
        var small = Device(messages: 1, service: "nvlddmkm");
        var large = Device(messages: 8, service: "NVLDDMKM", id: "large");
        Assert.Same(large, InterruptConfigurationReader.ForService([small, large], @"C:\Windows\System32\drivers\nvlddmkm.SYS"));
        Assert.Null(InterruptConfigurationReader.ForService([small], ""));
        Assert.Null(InterruptConfigurationReader.ForService([], "nvlddmkm.sys"));
    }

    [Fact]
    public void LiveReadFindsNvidiaMsiAndReportsAllocatedDeviceConfiguration()
    {
        var timer = Stopwatch.StartNew();
        var devices = InterruptConfigurationReader.Read();
        timer.Stop();
        output.WriteLine($"Read(): {timer.Elapsed.TotalMilliseconds:F2} ms; {devices.Count} devices");
        foreach (var device in devices)
        {
            output.WriteLine($"{device.Name} [{device.Service}]: {device.Summary}; IRQs={string.Join(",", device.Irqs)}; " +
                $"affinity=0x{device.AllocatedAffinity:X}; MSI setting={device.MsiSupportedSetting}; limit={device.MessageLimit}; " +
                $"policy={device.Policy ?? "unset"}; priority={device.Priority ?? "unset"}; override=0x{device.AffinityOverride:X}");
        }
        Assert.NotEmpty(devices);
        var gpu = InterruptConfigurationReader.ForService(devices, "nvlddmkm.sys");
        Assert.NotNull(gpu);
        Assert.Equal("nvlddmkm", gpu.Service, ignoreCase: true);
        Assert.Equal(InterruptMode.MessageSignaled, gpu.Mode);
        if (devices.Any(device => string.Equals(device.Service, "e2fnexpress", StringComparison.OrdinalIgnoreCase)))
        {
            var ethernet = InterruptConfigurationReader.ForService(devices, "e2fn.sys");
            Assert.NotNull(ethernet);
            Assert.Equal("e2fnexpress", ethernet.Service, ignoreCase: true);
        }
        Assert.All(devices, device => Assert.Equal(device.Irqs.Count, device.Messages));
    }
}

