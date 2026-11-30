using System.ComponentModel;
using System.Runtime.InteropServices;

namespace ResponsivenessManager.Core.Collectors;

internal static class TraceSessionControl
{
    private const int PropertiesSize = 120;
    private const int NameBytes = 1024;
    private const int ErrorInstanceNotFound = 4201;

    public static bool Stop(string name)
    {
        var properties = new byte[PropertiesSize + NameBytes];
        BitConverter.TryWriteBytes(properties.AsSpan(0), properties.Length);
        BitConverter.TryWriteBytes(properties.AsSpan(116), PropertiesSize);
        var error = ControlTrace(0, name, properties, 1);
        if (error is not (0 or ErrorInstanceNotFound))
            throw new Win32Exception(error, $"Cannot stop trace session {name}");
        return error == 0;
    }

    [DllImport("advapi32.dll", EntryPoint = "ControlTraceW", CharSet = CharSet.Unicode)]
    private static extern int ControlTrace(ulong handle, string name, byte[] properties, uint control);
}
