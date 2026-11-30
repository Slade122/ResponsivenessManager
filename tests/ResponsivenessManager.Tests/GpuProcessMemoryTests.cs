using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Recording;

namespace ResponsivenessManager.Tests;

public sealed class GpuProcessMemoryTests
{
    [Fact]
    public void MemoryOwnershipIsIndependentOfTheBusiestEngineAndRetainsBothAdapters()
    {
        var initial = new GpuProcessUsage(90, "3D", 0) { AdapterLuid = 1 };
        var first = GpuProcessCounters.AccumulateMemoryAllocation(initial, 2, "AMD integrated", 512L << 20);
        var both = GpuProcessCounters.AccumulateMemoryAllocation(first, 1, "NVIDIA RTX", 2L << 30);
        var combined = GpuProcessCounters.AccumulateMemoryAllocation(both, 2, "AMD integrated", 256L << 20);
        Assert.Equal(1UL, combined.AdapterLuid);
        Assert.Equal(2, combined.MemoryAllocations.Count);
        Assert.Equal(768L << 20, combined.MemoryAllocations.Single(allocation => allocation.AdapterLuid == 2).DedicatedBytes);
        Assert.Equal(512L << 20, first.MemoryAllocations.Single().DedicatedBytes);
        var row = Row() with { GpuMemoryAllocations = combined.MemoryAllocations };
        var display = GpuMemoryDisplay.Format(row, detailed: true);
        Assert.Contains("AMD integrated: " + ByteUnits.Size(768L << 20), display);
        Assert.Contains("NVIDIA RTX: " + ByteUnits.Size(2L << 30), display);
        var snapshot = new MonitorSnapshot(DateTime.Now, null, null, 0, [row], [], [], 0,
            new(Severity.Good, 0, "", "", []), new(false, false, null, 0, 0, 0, 0));
        var evidence = SessionRecorder.ToFrame(snapshot).Evidence!;
        Assert.Equal(combined.MemoryAllocations, evidence.Processes.Single().GpuMemoryAllocations);
    }

    [Fact]
    public void MissingCounterOnOneAdapterDoesNotHideKnownAllocationOnTheOther()
    {
        var usage = GpuProcessCounters.AccumulateMemoryAllocation(default, 1, "NVIDIA RTX", 2L << 30);
        usage = GpuProcessCounters.AccumulateMemoryAllocation(usage, 2, "AMD integrated", null);
        usage = GpuProcessCounters.AccumulateMemoryAllocation(usage, 2, "AMD integrated", 512L << 20);
        var text = GpuMemoryDisplay.Format(Row() with { GpuMemoryAllocations = usage.MemoryAllocations, GpuMemoryAvailable = false }, detailed: true);
        Assert.Contains("AMD integrated: --", text);
        Assert.Contains("NVIDIA RTX: " + ByteUnits.Size(2L << 30), text);
    }

    [Fact]
    public void AccumulatingCounterInstancesKeepsDisplayIdentityAndPublishedSnapshotsImmutable()
    {
        var first = GpuProcessCounters.AccumulateMemoryAllocation(default, 1, "NVIDIA RTX", 200, 0);
        var both = GpuProcessCounters.AccumulateMemoryAllocation(first, 2, "AMD integrated", 100, 1);
        var updated = GpuProcessCounters.AccumulateMemoryAllocation(both, 1, "NVIDIA RTX", 50, 0);
        Assert.Equal(200, first.MemoryAllocations.Single().DedicatedBytes);
        Assert.Equal(200, both.MemoryAllocations.Single(allocation => allocation.AdapterLuid == 1).DedicatedBytes);
        Assert.Equal(250, updated.MemoryAllocations.Single(allocation => allocation.DisplayIndex == 0).DedicatedBytes);
        Assert.Equal(100, updated.MemoryAllocations.Single(allocation => allocation.DisplayIndex == 1).DedicatedBytes);
        Assert.Equal($"G0: {ByteUnits.Size(250)} · G1: {ByteUnits.Size(100)}",
            GpuMemoryDisplay.Format(Row() with { GpuMemoryAllocations = updated.MemoryAllocations }));
    }

    [Fact]
    public void OverflowAndUnidentifiedCountersCannotBeMislabelledAsAnotherAdapter()
    {
        var first = GpuProcessCounters.AccumulateMemoryAllocation(default, 1, "NVIDIA RTX", long.MaxValue, 0);
        var overflow = GpuProcessCounters.AccumulateMemoryAllocation(first, 1, "NVIDIA RTX", 1, 0);
        var unknown = GpuProcessCounters.AccumulateMemoryAllocation(overflow, null, "Unidentified GPU", 0);
        Assert.Null(unknown.MemoryAllocations.Single(allocation => allocation.DisplayIndex == 0).DedicatedBytes);
        var unidentified = Assert.Single(unknown.MemoryAllocations, allocation => allocation.AdapterLuid is null);
        Assert.Null(unidentified.DisplayIndex);
        Assert.Equal(0, unidentified.DedicatedBytes);
        Assert.Equal(long.MaxValue, first.MemoryAllocations.Single().DedicatedBytes);
    }

    [Fact]
    public void CompactAllocationLabelsKeepFullGpuNamesOutOfTheRow()
    {
        var row = Row() with
        {
            GpuMemoryAllocations =
            [
                new(1, "NVIDIA GeForce RTX 4090", 2L << 30) { DisplayIndex = 0 },
                new(2, "AMD Radeon(TM) Graphics", 256L << 20) { DisplayIndex = 1 },
            ],
        };
        var text = GpuMemoryDisplay.Format(row);
        Assert.Equal($"G0: {ByteUnits.Size(2L << 30)} · G1: {ByteUnits.Size(256L << 20)}", text);
        Assert.DoesNotContain(Environment.NewLine, text);
        Assert.Contains("NVIDIA GeForce RTX 4090", GpuMemoryDisplay.Format(row, detailed: true));
    }

    [Fact]
    public void LegacyTotalIsExplicitlyUnattributedAndZeroAllocationsStayQuiet()
    {
        Assert.StartsWith("G?:", GpuMemoryDisplay.Format(Row() with { GpuDedicatedBytes = 2L << 30 }));
        Assert.Equal("", GpuMemoryDisplay.Format(Row() with
        {
            GpuMemoryAllocations = [new(1, "NVIDIA RTX", 0), new(2, "AMD integrated", 0)],
        }));
    }

    private static ProcessRow Row() => new(42, "worker.exe", 0, 0, null, false, 0, 0, null, null, 0, 0, true);
}
