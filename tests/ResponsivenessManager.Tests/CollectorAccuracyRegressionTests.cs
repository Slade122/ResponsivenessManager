using System.Diagnostics;
using System.Runtime.InteropServices;
using ResponsivenessManager.Core.Collectors;

namespace ResponsivenessManager.Tests;

public sealed class CollectorAccuracyRegressionTests
{
    [Fact]
    public void ProcessCpuPercentUsesWholeMachineProcessorDenominator()
    {
        Assert.Equal(25, ProcessSampler.CpuPercent(1_000, 1_000, 4));
    }

    [Fact]
    public void ReusedThreadIdStartsANewCpuAndContextSwitchBaseline()
    {
        var old = new ProcessSampler.ThreadState(1000, 100, 10, 1);
        Assert.Equal((30L, 3L), ProcessSampler.ThreadDeltas(30, 3, 20, old));
        Assert.Equal((25L, 4L), ProcessSampler.ThreadDeltas(1025, 104, 10, old));
    }

    [Fact]
    public void ThreadContextSwitchCounterWrapsWithinTheSameLifetime()
    {
        var old = new ProcessSampler.ThreadState(1000, uint.MaxValue - 1, 10, 1);
        Assert.Equal((25L, 5L), ProcessSampler.ThreadDeltas(1025, 3, 10, old));
        Assert.Equal((30L, 3L), ProcessSampler.ThreadDeltas(30, 3, 20, default));
    }

    [Fact]
    public void ProcessSamplerDenominatorIncludesEveryActiveProcessorGroup()
    {
        uint total = 0;
        var groupCount = GetActiveProcessorGroupCount();
        for (ushort group = 0; group < groupCount; group++)
        {
            total += GetActiveProcessorCount(group);
        }

        Assert.Equal(total, (uint)ProcessSampler.ActiveProcessorCount);
    }

    [Fact]
    public void DriverResolverTreatsNeverLoadedInventoryAsReloadDue()
    {
        Assert.True(DriverResolver.IsReloadDue(1, long.MinValue));
        Assert.False(DriverResolver.IsReloadDue(10_000, 0));
        Assert.True(DriverResolver.IsReloadDue(10_001, 0));
    }

    [Fact]
    public void KernelDrainExposesMonotonicElapsedWindowDuration()
    {
        var start = 1_000L;
        Assert.Equal(0, KernelTraceCollector.DrainElapsedSeconds(0, start));
        Assert.Equal(1, KernelTraceCollector.DrainElapsedSeconds(start, start + Stopwatch.Frequency));
    }

    [Theory]
    [InlineData("192.0.2.1", "198.51.100.1")]
    [InlineData("2001:db8::1", "2001:db8::2")]
    public void KernelReceiveAndSendBytesBelongToTheRemoteEndpoint(string remoteText, string localText)
    {
        using var collector = new KernelTraceCollector();
        var remote = System.Net.IPAddress.Parse(remoteText);
        var local = System.Net.IPAddress.Parse(localText);
        collector.OnNetwork(42, 100, remote, local, received: true);
        collector.OnNetwork(42, 200, local, remote, received: false);
        var sample = collector.Drain();
        var endpoint = Assert.Single(sample.Endpoints);
        Assert.Equal((42, remoteText), endpoint.Key);
        Assert.Equal(100, endpoint.Value.Received);
        Assert.Equal(200, endpoint.Value.Sent);
        Assert.Equal(100, sample.Network[42].Received);
        Assert.Equal(200, sample.Network[42].Sent);
    }

    [Fact]
    public void CpuFrequencyCounterPreservesValidZeroReading()
    {
        Assert.Equal(0, CpuPerformanceCounters.ValidCounterDouble(0, 0, 0));
    }

    [Fact]
    public void GpuCounterAvailabilityIsPerCounterAndValidZeroIsRetained()
    {
        var initial = new GpuProcessUsage(0, null, 0);
        var engine = GpuProcessCounters.AccumulateEngine(initial, 0, "3D");
        Assert.True(engine.EngineAvailable);
        Assert.Null(engine.AdapterIndex);
        engine = GpuProcessCounters.AccumulateEngine(engine, 25, "3D", 2);
        Assert.Equal(2, engine.AdapterIndex);
        Assert.False(engine.DedicatedMemoryAvailable);
        Assert.Equal(25, engine.EnginePercent);

        var memory = GpuProcessCounters.AccumulateDedicatedMemory(initial, 0);
        Assert.False(memory.EngineAvailable);
        Assert.True(memory.DedicatedMemoryAvailable);
        Assert.Equal(0, memory.DedicatedBytes);

        var combined = GpuProcessCounters.AccumulateDedicatedMemory(engine, 0);
        Assert.True(combined.EngineAvailable);
        Assert.True(combined.DedicatedMemoryAvailable);
    }

    [Fact]
    public void DxgiPayloadPointerParserAcceptsOnlyNonzeroPointerValues()
    {
        Assert.True(KernelTraceCollector.TryParsePresentSwapChainPointer((ulong)0x1234, out var pointer));
        Assert.Equal(0x1234UL, pointer);
        Assert.True(KernelTraceCollector.TryParsePresentSwapChainPointer(new UIntPtr(0x1234), out pointer));
        Assert.Equal(0x1234UL, pointer);
        Assert.False(KernelTraceCollector.TryParsePresentSwapChainPointer(0UL, out _));
        Assert.False(KernelTraceCollector.TryParsePresentSwapChainPointer("0x1234", out _));
        Assert.False(KernelTraceCollector.TryParsePresentSwapChainPointer(null, out _));
    }

    [Fact]
    public void DxgiSelectionKeepsOneActiveSwapChainAndResetsOnlyAfterInactivity()
    {
        var selector = new PresentStreamSelector(TimeSpan.FromSeconds(15).Ticks);
        Assert.Equal(PresentStreamDecision.Started, selector.Observe(42, 0x100, 100));
        Assert.Equal(PresentStreamDecision.Ignored, selector.Observe(42, 0x200, 200));
        Assert.Equal(PresentStreamDecision.Selected, selector.Observe(42, 0x100, 300));
        Assert.Equal((ulong?)0x100, selector.Selected(42));

        Assert.Equal(PresentStreamDecision.Switched,
            selector.Observe(42, 0x200, 300 + TimeSpan.FromSeconds(15).Ticks + 1));
        Assert.Equal((ulong?)0x200, selector.Selected(42));
        selector.Reset(42);
        Assert.Null(selector.Selected(42));
    }

    [DllImport("kernel32.dll")]
    private static extern ushort GetActiveProcessorGroupCount();

    [DllImport("kernel32.dll")]
    private static extern uint GetActiveProcessorCount(ushort groupNumber);
}
