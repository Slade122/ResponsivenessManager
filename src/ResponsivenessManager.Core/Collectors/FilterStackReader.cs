using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace ResponsivenessManager.Core.Collectors;

/// <summary>One loaded minifilter as Filter Manager reports it (same source as <c>fltmc filters</c>).</summary>
public sealed record FilterStackEntry(string Name, string Altitude, int Instances, int Frame)
{
    public double AltitudeValue => double.TryParse(Altitude, System.Globalization.NumberStyles.Float,
        System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : 0;
}

/// <summary>Enumerates loaded minifilters with altitude, instance count and frame. Requires administrator.</summary>
internal static partial class FilterStackReader
{
    private const int FilterAggregateStandardInformation = 2;
    private const uint IsMinifilter = 1;
    private const int NoMoreItems = unchecked((int)0x80070103);

    public static IReadOnlyList<FilterStackEntry> Read()
    {
        var entries = new List<FilterStackEntry>();
        var buffer = Marshal.AllocHGlobal(4096);
        nint handle = 0;
        try
        {
            var result = FilterFindFirst(FilterAggregateStandardInformation, buffer, 4096, out var returned, out handle);
            while (result == 0)
            {
                Parse(buffer, (int)returned, entries);
                result = FilterFindNext(handle, FilterAggregateStandardInformation, buffer, 4096, out returned);
            }
            if (result != NoMoreItems) Marshal.ThrowExceptionForHR(result);
        }
        finally
        {
            if (handle != 0) FilterFindClose(handle);
            Marshal.FreeHGlobal(buffer);
        }
        return entries.OrderByDescending(entry => entry.AltitudeValue).ToArray();
    }

    internal static void Parse(nint buffer, int length, List<FilterStackEntry> entries)
    {
        ReadOnlySpan<byte> data;
        unsafe { data = new ReadOnlySpan<byte>((void*)buffer, length); }
        Parse(data, entries);
    }

    internal static void Parse(ReadOnlySpan<byte> data, List<FilterStackEntry> entries)
    {
        var offset = 0;
        while (offset + 28 <= data.Length)
        {
            var entry = data[offset..];
            var next = BinaryPrimitives.ReadInt32LittleEndian(entry);
            if ((BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]) & IsMinifilter) != 0)
            {
                var frame = BinaryPrimitives.ReadInt32LittleEndian(entry[12..]);
                var instances = BinaryPrimitives.ReadInt32LittleEndian(entry[16..]);
                var name = Text(entry, BinaryPrimitives.ReadUInt16LittleEndian(entry[22..]), BinaryPrimitives.ReadUInt16LittleEndian(entry[20..]));
                var altitude = Text(entry, BinaryPrimitives.ReadUInt16LittleEndian(entry[26..]), BinaryPrimitives.ReadUInt16LittleEndian(entry[24..]));
                if (name.Length > 0) entries.Add(new(name, altitude, instances, frame));
            }
            if (next <= 0) break;
            offset += next;
        }
    }

    private static string Text(ReadOnlySpan<byte> entry, int offset, int length) =>
        offset > 0 && length > 0 && offset + length <= entry.Length ? Encoding.Unicode.GetString(entry.Slice(offset, length)) : "";

    [LibraryImport("fltlib.dll")]
    private static partial int FilterFindFirst(int informationClass, nint buffer, uint bufferSize, out uint bytesReturned, out nint filterFind);

    [LibraryImport("fltlib.dll")]
    private static partial int FilterFindNext(nint filterFind, int informationClass, nint buffer, uint bufferSize, out uint bytesReturned);

    [LibraryImport("fltlib.dll")]
    private static partial int FilterFindClose(nint filterFind);
}
