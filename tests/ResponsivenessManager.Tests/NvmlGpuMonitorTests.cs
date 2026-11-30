using System.Diagnostics;
using ResponsivenessManager.Core.Hardware;
using Xunit.Abstractions;

namespace ResponsivenessManager.Tests;

public sealed class NvmlGpuMonitorTests(ITestOutputHelper output)
{
    [Fact]
    public void DecodeReasonsReturnsHumanReadableReasons()
    {
        var reasons = NvmlGpuMonitor.DecodeReasons(0x1 | 0x4 | 0x20 | 0x100);

        Assert.Equal(["idle", "software power cap", "software thermal", "display clock setting"], reasons);
    }

    [Fact]
    public void DecodeReasonsPreservesUnrecognizedBits()
    {
        Assert.Equal(["software power cap", "unrecognized flags (0x200)"],
            NvmlGpuMonitor.DecodeReasons(0x204));
    }

    [Fact]
    public void ObserveRecordsStateAndMemoryClockChanges()
    {
        using var monitor = new NvmlGpuMonitor();
        var start = new DateTime(2026, 1, 1, 12, 0, 0);
        monitor.Observe(0, 8, 500, start);
        monitor.Observe(0, 7, 500, start.AddMilliseconds(50));
        monitor.Observe(0, 7, 600, start.AddMilliseconds(100));
        monitor.Observe(0, 7, 650, start.AddMilliseconds(150));

        var changes = monitor.ChangesBetween(start, start.AddSeconds(1));
        Assert.Equal(2, changes.Count);
        Assert.Equal((8, 7), (changes[0].FromState, changes[0].ToState));
        Assert.Equal((500d, 600d), (changes[1].FromMemoryClockMHz, changes[1].ToMemoryClockMHz));
    }

    [Fact]
    public void LiveMonitorReadsNvidiaGpuWhenAvailable()
    {
        using var monitor = new NvmlGpuMonitor();
        if (!monitor.Available)
        {
            output.WriteLine($"NVML unavailable: {monitor.Status}");
            return;
        }

        monitor.Start();
        var timeout = Stopwatch.StartNew();
        while (monitor.Latest.Count == 0 && timeout.Elapsed < TimeSpan.FromSeconds(5)) Thread.Sleep(20);

        var sample = monitor.Latest.FirstOrDefault(item =>
            item.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
            item.Name.Contains("RTX", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(sample);
        output.WriteLine($"NVML sample: {sample!.Name}; bus {sample.BusId}; P{sample.PerformanceState}; " +
            $"graphics {sample.GraphicsClockMHz} MHz; memory {sample.MemoryClockMHz} MHz; " +
            $"power {sample.PowerWatts}/{sample.PowerLimitWatts} W; temp {sample.TemperatureCelsius} C; " +
            $"util {sample.UtilizationPercent}% / memory {sample.MemoryUtilizationPercent}%; " +
            $"PCIe {sample.PcieGeneration} x{sample.PcieWidth} (max {sample.PcieMaxGeneration} x{sample.PcieMaxWidth}); " +
            $"replays {sample.PcieReplays}; fan {sample.FanPercent}%; reasons {string.Join(", ", sample.Reasons)}");
        output.WriteLine($"Fast poll cost: {monitor.LastFastPollDurationMilliseconds:F4} ms; interval {monitor.PollIntervalMilliseconds} ms");
    }
}


