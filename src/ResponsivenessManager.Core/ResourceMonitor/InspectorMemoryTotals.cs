using System.Diagnostics.CodeAnalysis;

namespace ResponsivenessManager.Core.ResourceMonitor;

public sealed record InspectorMemoryTotals(DateTime Time, long Committed, long Reserved, long Private, long Mapped, long Image)
{
    public static bool TryCapture(InspectorResult result, [NotNullWhen(true)] out InspectorMemoryTotals? totals)
    {
        totals = null;
        if (!result.IsCompleteMemoryMap || result.MemoryMapTime is not { } capturedAt) return false;
        long committed = 0, reserved = 0, privateBytes = 0, mapped = 0, image = 0;
        foreach (var row in result.Rows)
        {
            if (row.MemoryRegion is not { } region) continue;
            var size = checked((long)region.Length);
            if (region.State == 0x1000) committed = checked(committed + size);
            else if (region.State == 0x2000) reserved = checked(reserved + size);
            if (region.Type == 0x20000) privateBytes = checked(privateBytes + size);
            else if (region.Type == 0x40000) mapped = checked(mapped + size);
            else if (region.Type == 0x1000000) image = checked(image + size);
        }
        totals = new(capturedAt, committed, reserved, privateBytes, mapped, image);
        return true;
    }

    public IReadOnlyList<InspectorEntry> Compare(InspectorMemoryTotals current) =>
    [
        Change("Committed address space", Committed, current.Committed),
        Change("Reserved address space", Reserved, current.Reserved),
        Change("Private regions", Private, current.Private),
        Change("Mapped regions", Mapped, current.Mapped),
        Change("Image regions", Image, current.Image)
    ];

    private InspectorEntry Change(string label, long before, long after)
    {
        var delta = after - before;
        var change = delta < 0 ? $"-{ByteUnits.Size(-delta)}" : $"+{ByteUnits.Size(delta)}";
        return new InspectorEntry($"Change: {label}", change, "")
        {
            Fields = [$"Change: {label}", change, "", "", "", ByteUnits.Size(before), ByteUnits.Size(after), Time.ToString("G")]
        };
    }
}
