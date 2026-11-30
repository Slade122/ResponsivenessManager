namespace ResponsivenessManager.Core.ResourceMonitor;

public sealed record MemoryBarPart(string Label, long Bytes, string Description)
{
    public string Key { get; init; } = Label;
}
public sealed record PhysicalMemoryPfnRow(string Use, string Description, long TotalBytes, long? InUseBytes,
    long? ActiveBytes, long? StandbyBytes, long? ModifiedBytes, long? TransitionBytes);

public static class MemoryBarBreakdown
{
    public static IReadOnlyList<PhysicalMemoryPfnRow> PfnRows(PhysicalMemoryScan scan)
    {
        if (scan.Error is not null || scan.TotalBytes <= 0) return [];
        return
        [
            .. scan.Uses.Select(row => new PhysicalMemoryPfnRow(row.Use, row.Description, row.TotalBytes, row.InUseBytes,
                row.ActiveBytes, row.StandbyBytes, row.ModifiedBytes, row.TransitionBytes)),
            .. Pfn(scan).Where(part => part.Key is "Zeroed" or "Free" or "Bad-page list")
                .Select(part => new PhysicalMemoryPfnRow(part.Key, part.Description, part.Bytes, null, null, null, null, null)),
        ];
    }

    public static IReadOnlyList<MemoryBarPart> Pfn(PhysicalMemoryScan scan)
    {
        if (scan.Error is not null || scan.TotalBytes <= 0) return [];
        MemoryBarPart[] parts =
        [
            .. scan.Uses.Select(row => new MemoryBarPart(row.Use, row.TotalBytes, row.Description)),
            new("Zeroed", scan.ZeroBytes, "Zeroed physical pages ready for allocation."),
            new("Free", scan.FreeBytes, "Free physical pages."),
            new("Bad-page list", scan.BadBytes, "Windows' bad-page list from this snapshot; not a hardware test."),
        ];
        return parts.Where(part => part.Bytes > 0).ToArray();
    }

    public static IReadOnlyList<MemoryBarPart> Pool(IReadOnlyList<PoolTagRow> rows, bool paged)
    {
        long Bytes(PoolTagRow row) => paged ? row.PagedBytes : row.NonPagedBytes;
        var top = rows.Where(row => Bytes(row) > 0)
            .OrderByDescending(Bytes).ThenBy(row => row.Tag, StringComparer.Ordinal).Take(5).ToArray();
        var parts = top.Select(row => new MemoryBarPart(row.Tag, Bytes(row),
            $"{(paged ? "Paged" : "Nonpaged")} allocations tagged {row.Tag}. Share of collected pool allocations, not a capacity limit." +
            (row.Definition is { } definition ? "\n" + definition.Details : ""))).ToList();
        var remaining = rows.Sum(Bytes) - parts.Sum(part => part.Bytes);
        if (remaining > 0)
            parts.Add(new("Other tags", remaining, "All remaining tags in this pool, including those outside the visible table rows."));
        return parts;
    }
}
