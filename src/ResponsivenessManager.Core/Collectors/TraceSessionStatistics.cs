using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace ResponsivenessManager.Core.Collectors;

public sealed record TraceSessionStatistics(uint EventsLost, uint BufferCount, uint FreeBuffers,
    uint RealTimeBuffersLost, int? Error);

internal static unsafe partial class TraceSessionStatisticsReader
{
    private const int PropertiesSize = 120;
    private const int NameBytes = 1024;

    internal static TraceSessionStatistics Read(string sessionName)
    {
        Span<byte> data = stackalloc byte[PropertiesSize + NameBytes];
        data.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(data, (uint)data.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(data[116..], PropertiesSize);
        fixed (byte* pointer = data)
        {
            var status = ControlTraceW(0, sessionName, pointer, 0);
            return status == 0 ? Parse(data) : new(0, 0, 0, 0, status);
        }
    }

    internal static TraceSessionStatistics Parse(ReadOnlySpan<byte> data) =>
        new(BinaryPrimitives.ReadUInt32LittleEndian(data[88..]),
            BinaryPrimitives.ReadUInt32LittleEndian(data[80..]),
            BinaryPrimitives.ReadUInt32LittleEndian(data[84..]),
            BinaryPrimitives.ReadUInt32LittleEndian(data[100..]), null);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int ControlTraceW(ulong handle, string sessionName, byte* properties, uint controlCode);
}
