using ResponsivenessManager.Core.ResourceMonitor;

namespace ResponsivenessManager.Tests;

public sealed class MemoryBarBreakdownTests
{
    [Fact]
    public void EveryPfnBarSegmentHasATableRowWithoutInventingActiveFreeOrBadPages()
    {
        var scan = new PhysicalMemoryScan([new("Process private", "", 100, 20, 30, 5)],
            10, 11, 12, 188, DateTimeOffset.Now, TimeSpan.Zero, null);
        var rows = MemoryBarBreakdown.PfnRows(scan);
        var bar = MemoryBarBreakdown.Pfn(scan);

        Assert.Equal(scan.TotalBytes, rows.Sum(row => row.TotalBytes));
        Assert.Equal(bar.Select(part => part.Key), rows.Select(row => row.Use));
        Assert.Equal(bar.Select(part => part.Bytes), rows.Select(row => row.TotalBytes));
        Assert.Equal(105, Assert.Single(rows, row => row.Use == "Process private").InUseBytes);
        Assert.All(rows.Where(row => row.Use != "Process private"), row =>
        {
            Assert.Null(row.InUseBytes);
            Assert.Null(row.ActiveBytes);
            Assert.Null(row.StandbyBytes);
            Assert.Null(row.ModifiedBytes);
            Assert.Null(row.TransitionBytes);
        });
        Assert.Empty(MemoryBarBreakdown.PfnRows(scan with { Error = "Denied" }));
    }

    [Fact]
    public void PfnBarKeepsIndividualUsesAndEveryPhysicalPageList()
    {
        PhysicalMemoryUseRow[] rows =
        [
            new("Mapped file", "File contents", 10, 20, 30, 40),
            new("Metafile", "File-system metadata", 50, 60, 70, 80),
            new("Future use", "Unknown category", 90, 100, 110, 120),
        ];
        var scan = new PhysicalMemoryScan(rows, 1, 2, 3, rows.Sum(row => row.TotalBytes) + 6,
            DateTimeOffset.Now, TimeSpan.Zero, null);
        var parts = MemoryBarBreakdown.Pfn(scan).ToDictionary(part => part.Label);

        Assert.Equal(scan.TotalBytes, parts.Values.Sum(part => part.Bytes));
        Assert.Equal(100, parts["Mapped file"].Bytes);
        Assert.Equal(260, parts["Metafile"].Bytes);
        Assert.Equal(420, parts["Future use"].Bytes);
        Assert.Equal(1, parts["Zeroed"].Bytes);
        Assert.Equal(2, parts["Free"].Bytes);
        Assert.Equal(3, parts["Bad-page list"].Bytes);
        Assert.Empty(MemoryBarBreakdown.Pfn(scan with { Error = "Denied" }));
        Assert.Empty(MemoryBarBreakdown.Pfn(scan with { TotalBytes = 0 }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EachPoolRanksItsOwnTagsAndIncludesEveryRemainingAllocation(bool paged)
    {
        var rows = Enumerable.Range(1, 3400)
            .Select(index => new PoolTagRow($"T{index:D4}", index * 4096L, (3401L - index) * 8192, index))
            .ToArray();
        var parts = MemoryBarBreakdown.Pool(rows, paged);

        Assert.Equal(6, parts.Count);
        Assert.Equal(paged ? "T3400" : "T0001", parts[0].Label);
        Assert.Equal(rows.Sum(row => paged ? row.PagedBytes : row.NonPagedBytes), parts.Sum(part => part.Bytes));
        Assert.Equal("Other tags", parts[^1].Label);
        Assert.All(parts, part => Assert.True(part.Bytes > 0));
    }

    [Fact]
    public void EmptyAndZeroSizedPoolsDoNotShowInventedAllocations()
    {
        Assert.Empty(MemoryBarBreakdown.Pool([], true));
        PoolTagRow[] rows = [new("Only", 4096, 0, 1)];
        Assert.Equal(4096, Assert.Single(MemoryBarBreakdown.Pool(rows, true)).Bytes);
        Assert.Empty(MemoryBarBreakdown.Pool(rows, false));
    }
}
