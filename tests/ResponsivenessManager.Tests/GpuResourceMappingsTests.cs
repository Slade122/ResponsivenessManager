using System.Buffers.Binary;
using ResponsivenessManager.Core.ResourceMonitor;

namespace ResponsivenessManager.Tests;

public sealed class GpuResourceMappingsTests
{
    [Fact]
    public void CombinesOverlappingRangesWithoutDoubleCountingAndPreservesAmbiguity()
    {
        var mappings = new GpuResourceMappings();
        mappings.ObserveResource(1, GpuResourceKind.Buffer, false);
        mappings.ObserveResource(2, GpuResourceKind.Texture2D, false);
        mappings.ObserveMapping(2, 0, Payload(1, 10, 0, 100));
        mappings.ObserveMapping(2, 0, Payload(1, 10, 50, 100));
        mappings.ObserveMapping(2, 0, Payload(2, 10, 125, 75));
        mappings.ObserveMapping(2, 0, Payload(0, 11, 0, 25, semantic: 5));

        var totals = mappings.Summarize().ToDictionary(item => item.Kind, item => item.Bytes);
        Assert.Equal(125UL, totals[GpuResourceKind.Buffer]);
        Assert.Equal(25UL, totals[GpuResourceKind.Mixed]);
        Assert.Equal(50UL, totals[GpuResourceKind.Texture2D]);
        Assert.Equal(25UL, totals[GpuResourceKind.Unclassified]);
        Assert.False(mappings.Incomplete);
    }

    [Fact]
    public void ResourceReuseCannotRelabelAnOlderMapping()
    {
        var mappings = new GpuResourceMappings();
        mappings.ObserveMapping(2, 0, Payload(1, 10, 0, 100));
        mappings.ObserveResource(1, GpuResourceKind.Buffer, false, rundown: true);
        Assert.Equal(GpuResourceKind.Buffer, Assert.Single(mappings.Summarize()).Kind);
        mappings.ObserveResource(1, GpuResourceKind.Buffer, true);
        mappings.ObserveResource(1, GpuResourceKind.Texture2D, false);
        mappings.ObserveMapping(1, 0, Payload(1, 11, 0, 200));
        var totals = mappings.Summarize().ToDictionary(item => item.Kind, item => item.Bytes);
        Assert.Equal(100UL, totals[GpuResourceKind.Unclassified]);
        Assert.Equal(200UL, totals[GpuResourceKind.Texture2D]);
        mappings.ObserveMapping(3, 0, Payload(1, 10, 0, 100));
        Assert.Equal(new GpuMappingBytes(GpuResourceKind.Texture2D, 200), Assert.Single(mappings.Summarize()));
    }

    [Fact]
    public void InvalidOrLostEventsAndCapacityLimitAreVisible()
    {
        var mappings = new GpuResourceMappings(1);
        mappings.ObserveMapping(1, 0, Payload(1, 10, 0, 100));
        mappings.ObserveMapping(1, 0, Payload(2, 11, 0, 100));
        Assert.True(mappings.Incomplete);
        Assert.Equal(100UL, Assert.Single(mappings.Summarize()).Bytes);

        var invalid = new GpuResourceMappings();
        invalid.ObserveMapping(1, 1, Payload(1, 10, 0, 100));
        invalid.ObserveMapping(1, 0, Payload(1, 10, ulong.MaxValue, 2));
        invalid.ObserveMapping(3, 0, Payload(1, 10, 0, 100));
        Assert.True(invalid.Incomplete);
        Assert.Empty(invalid.Summarize());
    }

    [Fact]
    public void DuplicateEventsAndExplicitLossMarkTheSnapshotIncomplete()
    {
        var duplicate = new GpuResourceMappings();
        duplicate.ObserveMapping(1, 0, Payload(1, 10, 0, 100));
        duplicate.ObserveMapping(2, 0, Payload(1, 10, 0, 100));
        Assert.True(duplicate.Incomplete);
        Assert.Equal(100UL, Assert.Single(duplicate.Summarize()).Bytes);

        var lost = new GpuResourceMappings();
        lost.MarkIncomplete();
        Assert.True(lost.Incomplete);
    }

    [Fact]
    public void RepeatedCreateDoesNotRelabelOldMappings()
    {
        var mappings = new GpuResourceMappings();
        mappings.ObserveResource(1, GpuResourceKind.Buffer, false);
        mappings.ObserveMapping(1, 0, Payload(1, 10, 0, 100));
        mappings.ObserveResource(1, GpuResourceKind.Buffer, false);
        mappings.ObserveMapping(1, 0, Payload(1, 11, 0, 200));
        var totals = mappings.Summarize().ToDictionary(item => item.Kind, item => item.Bytes);
        Assert.True(mappings.Incomplete);
        Assert.Equal(100UL, totals[GpuResourceKind.Unclassified]);
        Assert.Equal(200UL, totals[GpuResourceKind.Buffer]);
    }

    [Fact]
    public void OverflowAcrossAllocationsIsNotReportedAsAValidTotal()
    {
        var mappings = new GpuResourceMappings();
        mappings.ObserveMapping(1, 0, Payload(0, 10, 0, ulong.MaxValue, semantic: 5));
        mappings.ObserveMapping(1, 0, Payload(0, 11, 0, 1, semantic: 5));
        Assert.Empty(mappings.Summarize());
        Assert.True(mappings.Incomplete);
    }

    [Fact]
    public void ExcludingHeapBackingDoesNotRelabelOtherResources()
    {
        var mappings = new GpuResourceMappings();
        mappings.ObserveResource(1, GpuResourceKind.D3d12Buffer, false);
        mappings.ObserveResource(2, GpuResourceKind.D3d12Texture2D, false);
        mappings.ObserveMapping(2, 0, Payload(1, 10, 0, 100));
        mappings.ObserveMapping(2, 0, Payload(2, 11, 0, 200));
        mappings.ExcludeResource(1);
        var totals = mappings.Summarize().ToDictionary(item => item.Kind, item => item.Bytes);
        Assert.Equal(100UL, totals[GpuResourceKind.Unclassified]);
        Assert.Equal(200UL, totals[GpuResourceKind.D3d12Texture2D]);
        mappings.ExcludeD3d12Resources();
        Assert.Equal(new GpuMappingBytes(GpuResourceKind.Unclassified, 300), Assert.Single(mappings.Summarize()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingMetadataNeverClassifiesPossibleD3d12HeapBacking(bool incomplete)
    {
        var mappings = new GpuResourceMappings();
        mappings.ObserveResource(1, GpuResourceKind.D3d12Buffer, false);
        mappings.ObserveResource(2, GpuResourceKind.D3d12Texture2D, false);
        mappings.ObserveResource(3, GpuResourceKind.Buffer, false);
        mappings.ObserveMapping(2, 0, Payload(1, 10, 0, 100));
        mappings.ObserveMapping(2, 0, Payload(2, 11, 0, 200));
        mappings.ObserveMapping(2, 0, Payload(3, 12, 0, 300));
        if (incomplete) mappings.MarkIncomplete();

        GpuResourceCollector.ExcludeUncertainD3d12(mappings, new HashSet<ulong> { 4 },
            [(4, 5)], [(5, 1)]);

        var totals = mappings.Summarize().ToDictionary(item => item.Kind, item => item.Bytes);
        Assert.Equal(incomplete ? 300UL : 100UL, totals[GpuResourceKind.Unclassified]);
        Assert.Equal(300UL, totals[GpuResourceKind.Buffer]);
        if (!incomplete) Assert.Equal(200UL, totals[GpuResourceKind.D3d12Texture2D]);
        else Assert.False(totals.ContainsKey(GpuResourceKind.D3d12Texture2D));
    }

    private static byte[] Payload(ulong resource, ulong allocation, ulong offset, ulong size, uint flags = 0, uint semantic = 0)
    {
        var bytes = new byte[40];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0), resource);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8), allocation);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(16), offset);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(24), size);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(32), flags);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(36), semantic);
        return bytes;
    }
}
