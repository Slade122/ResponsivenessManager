namespace ResponsivenessManager.Core;

public static class GpuMemoryDisplay
{
    public static string Format(ProcessRow row, bool detailed = false)
    {
        if (row.GpuMemoryAllocations.Count > 0)
        {
            var shown = row.GpuMemoryAllocations.Where(allocation => allocation.DedicatedBytes is null or > 0)
                .OrderBy(allocation => allocation.DisplayIndex)
                .ThenBy(allocation => allocation.AdapterName, StringComparer.Ordinal)
                .ThenBy(allocation => allocation.AdapterLuid)
                .Select(allocation => $"{(detailed ? allocation.AdapterName : allocation.DisplayIndex is { } index ? $"G{index}" : "G?")}: {(allocation.DedicatedBytes is { } bytes ? ByteUnits.Size(bytes) : "--")}");
            return string.Join(detailed ? Environment.NewLine : " · ", shown);
        }
        return row.GpuMemoryAvailable == false ? "--"
            : row.GpuDedicatedBytes > 0 ? $"{(detailed ? "Unattributed" : "G?")}: {ByteUnits.Size(row.GpuDedicatedBytes)}" : "";
    }
}
