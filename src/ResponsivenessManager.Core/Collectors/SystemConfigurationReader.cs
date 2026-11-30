using System.Runtime.InteropServices;

namespace ResponsivenessManager.Core.Collectors;

public sealed record DisplayMode(string Device, int Width, int Height, int CurrentHz, int MaximumHz);

public sealed record CpuPowerPolicy(string? Scheme, bool? OnAcPower, uint? BoostMode, uint? MaximumState)
{
    public string BoostModeText => BoostMode switch
    {
        0 => "Disabled",
        1 => "Enabled",
        2 => "Aggressive",
        3 => "Efficient enabled",
        4 => "Efficient aggressive",
        5 => "Aggressive at guaranteed",
        6 => "Efficient aggressive at guaranteed",
        null => "Not exposed",
        var mode => $"Mode {mode}",
    };
}

/// <summary>Reads the active CPU power policy and display modes from Windows.</summary>
public static class SystemConfigurationReader
{
    public static CpuPowerPolicy ReadCpuPowerPolicy()
    {
        var (scheme, name) = ReadPowerScheme();
        bool? onAc = GetSystemPowerStatus(out var power) ? power.AcLineStatus switch { 0 => false, 1 => true, _ => null } : null;
        if (scheme is not { } active || onAc is null)
        {
            return new(name, onAc, null, null);
        }

        var subgroup = new Guid("54533251-82be-4824-96c1-47b60b740d00");
        var boost = new Guid("be337238-0d82-4146-a960-4f3749d470c7");
        var maximum = new Guid("bc5038f7-23e0-4960-96da-33abaf5935ec");
        uint? Read(Guid setting)
        {
            uint value;
            var status = onAc.Value
                ? PowerReadACValueIndex(IntPtr.Zero, ref active, ref subgroup, ref setting, out value)
                : PowerReadDCValueIndex(IntPtr.Zero, ref active, ref subgroup, ref setting, out value);
            return status == 0 ? value : null;
        }

        return new(name, onAc, Read(boost), Read(maximum));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte AcLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadACValueIndex(IntPtr root, ref Guid scheme, ref Guid subgroup, ref Guid setting, out uint value);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadDCValueIndex(IntPtr root, ref Guid scheme, ref Guid subgroup, ref Guid setting, out uint value);

    private static (Guid?, string?) ReadPowerScheme()
    {
        if (PowerGetActiveScheme(IntPtr.Zero, out var pointer) != 0 || pointer == IntPtr.Zero)
        {
            return (null, null);
        }

        try
        {
            var scheme = Marshal.PtrToStructure<Guid>(pointer);
            uint size = 0;
            PowerReadFriendlyName(IntPtr.Zero, ref scheme, IntPtr.Zero, IntPtr.Zero, null, ref size);
            if (size == 0)
            {
                return (scheme, null);
            }

            var buffer = new byte[size];
            return PowerReadFriendlyName(IntPtr.Zero, ref scheme, IntPtr.Zero, IntPtr.Zero, buffer, ref size) == 0
                ? (scheme, System.Text.Encoding.Unicode.GetString(buffer).TrimEnd('\0'))
                : (scheme, null);
        }
        finally
        {
            LocalFree(pointer);
        }
    }

    internal static IReadOnlyList<DisplayMode> ReadDisplays()
    {
        const int EnumCurrentSettings = -1;
        const int AttachedToDesktop = 0x1;
        var displays = new List<DisplayMode>();
        var device = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
        for (uint index = 0; EnumDisplayDevices(null, index, ref device, 0); index++)
        {
            if ((device.StateFlags & AttachedToDesktop) != 0)
            {
                var current = new DevMode { Size = (short)Marshal.SizeOf<DevMode>() };
                if (EnumDisplaySettings(device.DeviceName, EnumCurrentSettings, ref current))
                {
                    var maximum = (int)current.DisplayFrequency;
                    var mode = new DevMode { Size = (short)Marshal.SizeOf<DevMode>() };
                    for (var modeIndex = 0; EnumDisplaySettings(device.DeviceName, modeIndex, ref mode); modeIndex++)
                    {
                        if (mode.PelsWidth == current.PelsWidth && mode.PelsHeight == current.PelsHeight)
                        {
                            maximum = Math.Max(maximum, (int)mode.DisplayFrequency);
                        }
                    }

                    displays.Add(new DisplayMode(MonitorName(device.DeviceName), (int)current.PelsWidth, (int)current.PelsHeight, (int)current.DisplayFrequency, maximum));
                }
            }

            device = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
        }

        return displays;
    }

    private static string MonitorName(string adapterDevice)
    {
        var monitor = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
        return EnumDisplayDevices(adapterDevice, 0, ref monitor, 0) && !string.IsNullOrWhiteSpace(monitor.DeviceString) && monitor.DeviceString != "Generic PnP Monitor"
            ? monitor.DeviceString
            : adapterDevice.Replace(@"\\.\", "");
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct DisplayDevice
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        public short SpecVersion;
        public short DriverVersion;
        public short Size;
        public short DriverExtra;
        public int Fields;
        public int PositionX;
        public int PositionY;
        public int DisplayOrientation;
        public int DisplayFixedOutput;
        public short Color;
        public short Duplex;
        public short YResolution;
        public short TTOption;
        public short Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string FormName;
        public short LogPixels;
        public int BitsPerPel;
        public uint PelsWidth;
        public uint PelsHeight;
        public int DisplayFlags;
        public uint DisplayFrequency;
        public int IcmMethod;
        public int IcmIntent;
        public int MediaType;
        public int DitherType;
        public int Reserved1;
        public int Reserved2;
        public int PanningWidth;
        public int PanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "EnumDisplayDevicesW")]
    internal static extern bool EnumDisplayDevices(string? device, uint index, ref DisplayDevice displayDevice, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "EnumDisplaySettingsW")]
    internal static extern bool EnumDisplaySettings(string device, int modeNumber, ref DevMode devMode);

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr rootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadFriendlyName(IntPtr rootPowerKey, ref Guid schemeGuid, IntPtr subGroup, IntPtr setting, byte[]? buffer, ref uint bufferSize);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
