using System.Runtime.InteropServices;

namespace ResponsivenessManager.Core.Collectors;

/// <summary>
/// Adds extended kernel group-mask bits (PERFINFO_GROUPMASK) to an already running system-logger session.
/// TraceEvent only exposes the first mask (EnableFlags); minifilter timing lives in mask 4. Reusing the app's
/// session matters: system-logger slots are limited and the flight recorder plus Windows already use most of them.
/// </summary>
internal static class KernelGroupMask
{
    private const int TraceSystemTraceEnableFlagsInfo = 4;
    private const int PropertiesSize = 120;
    private const int NameBytes = 1024;
    private const int MaskCount = 8;

    /// <summary>ORs <paramref name="bits"/> into mask <paramref name="index"/>; returns false when Windows refuses.</summary>
    public static bool TryAdd(string sessionName, int index, uint bits)
    {
        var properties = new byte[PropertiesSize + 2 * NameBytes];
        BitConverter.TryWriteBytes(properties.AsSpan(0), properties.Length);
        BitConverter.TryWriteBytes(properties.AsSpan(112), PropertiesSize);
        BitConverter.TryWriteBytes(properties.AsSpan(116), PropertiesSize + NameBytes);
        if (ControlTraceW(0, sessionName, properties, 0) != 0)
        {
            return false;
        }

        var handle = BitConverter.ToUInt64(properties, 8);
        var masks = new uint[MaskCount];
        if (TraceQueryInformation(handle, TraceSystemTraceEnableFlagsInfo, masks, MaskCount * sizeof(uint), out _) != 0)
        {
            return false;
        }

        masks[index] |= bits;
        return TraceSetInformation(handle, TraceSystemTraceEnableFlagsInfo, masks, MaskCount * sizeof(uint)) == 0;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int ControlTraceW(ulong handle, string name, byte[] properties, uint controlCode);

    [DllImport("advapi32.dll")]
    private static extern int TraceQueryInformation(ulong handle, int informationClass, uint[] information, int length, out int returnLength);

    [DllImport("advapi32.dll")]
    private static extern int TraceSetInformation(ulong handle, int informationClass, uint[] information, int length);
}
