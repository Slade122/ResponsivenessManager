using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace ResponsivenessManager.Core.Hardware;

public sealed record WindowsGpuAdapter(ulong Luid, string Name, long DedicatedCapacityBytes, long SharedCapacityBytes,
    string? InstanceId, string? Location)
{
    public string Id => $"{Luid:X16}";
    public bool IsSoftware { get; init; }
    public bool? IsIntegrated { get; init; }
    public string? DriverVersion { get; init; }
}

public sealed record WindowsGpuSample(WindowsGpuAdapter Adapter, double? LoadPercent,
    IReadOnlyDictionary<string, double?> Engines, long? DedicatedUsedBytes, long? SharedUsedBytes)
{
    public IReadOnlyList<GpuSensorReading> Sensors { get; init; } = [];
    public string SensorStatus { get; init; } = "Sensor telemetry unavailable.";
    public string EngineSource { get; init; } = "Windows WDDM counters";
    public string MemorySource { get; init; } = "Windows WDDM counters";
    public string? TelemetryStatus { get; init; }

    public GpuSensorReading? PreferSensor(string name, string kind, string unit, double? vendorValue)
    {
        static bool Valid(double? value) => value is >= 0 and var number && double.IsFinite(number);
        var matches = Sensors.Where(sensor => sensor.Name == name && sensor.Kind == kind &&
            sensor.Unit == unit && Valid(sensor.Value));
        return matches.FirstOrDefault(sensor => sensor.Source == "Windows D3DKMT")
            ?? (Valid(vendorValue) ? new GpuSensorReading(name, kind, vendorValue, unit) { Source = "NVML" } : null)
            ?? matches.FirstOrDefault();
    }

    public KeyValuePair<string, double?>? BusiestEngine => Engines
        .Where(engine => engine.Value is >= 0 && double.IsFinite(engine.Value.Value))
        .OrderByDescending(engine => engine.Value)
        .Select(engine => (KeyValuePair<string, double?>?)engine)
        .FirstOrDefault();

    public static string EngineLabel(string instance)
    {
        var typeAt = instance.IndexOf("_engtype_", StringComparison.Ordinal);
        if (typeAt < 0) return instance;
        var type = instance[(typeAt + 9)..] switch
        {
            "VideoDecode" => "Video decode", "VideoEncode" => "Video encode", "VideoProcessing" => "Video processing",
            var name => name,
        };
        var engineAt = instance.LastIndexOf("_eng_", typeAt, StringComparison.Ordinal);
        var label = engineAt >= 0 ? $"{type} / {instance[(engineAt + 5)..typeAt]}" : type;
        return WindowsGpuSensors.ParseNode(instance) is { Physical: > 0 } node ? $"{label} (physical {node.Physical})" : label;
    }
}

public sealed record GpuSensorReading(string Name, string Kind, double? Value, string Unit)
{
    public string? Source { get; init; }
}

internal static unsafe partial class WindowsGpuAdapters
{
    internal static IReadOnlyList<WindowsGpuAdapter> Read()
    {
        var result = new List<WindowsGpuAdapter>();
        var devices = new List<(string Id, string? Location)>();
        try
        {
            using var search = new ManagementObjectSearcher("SELECT PNPDeviceID FROM Win32_VideoController");
            using var rows = search.Get();
            foreach (ManagementObject row in rows)
            {
                using (row)
                {
                    var id = Convert.ToString(row["PNPDeviceID"]) ?? "";
                    using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{id}");
                    devices.Add((id, key?.GetValue("LocationInformation") as string));
                }
            }
        }
        catch (Exception exception) when (exception is ManagementException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Trace.WriteLine($"GPU PCI inventory: {exception.Message}");
        }

        var iid = new Guid("770AAE78-F26F-4DBA-A829-253C83D1B387");
        var status = CreateDXGIFactory1(&iid, out var factory);
        if (status < 0)
        {
            Trace.WriteLine($"DXGI adapter enumeration failed: 0x{status:X8}");
            return result;
        }
        try
        {
            var table = *(nint**)factory;
            var enumerate = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)table[12];
            for (uint index = 0; ; index++)
            {
                nint adapter = 0;
                status = enumerate(factory, index, &adapter);
                if (status == unchecked((int)0x887A0002)) break;
                Marshal.ThrowExceptionForHR(status);
                try
                {
                    var getDescription = (delegate* unmanaged[Stdcall]<nint, AdapterDescription*, int>)(*(nint**)adapter)[10];
                    AdapterDescription description = default;
                    Marshal.ThrowExceptionForHR(getDescription(adapter, &description));
                    var pci = $"PCI\\VEN_{description.Vendor:X4}&DEV_{description.Device:X4}&SUBSYS_{description.Subsystem:X8}&REV_{description.Revision:X2}";
                    var matches = devices.Where(device => device.Id.StartsWith(pci, StringComparison.OrdinalIgnoreCase)).ToArray();
                    var luid = ((ulong)(uint)description.LuidHigh << 32) | description.LuidLow;
                    result.Add(new(luid, new string(description.Name), checked((long)description.DedicatedVideoMemory),
                        checked((long)description.SharedSystemMemory), matches.Length == 1 ? matches[0].Id : null,
                        matches.Length == 1 ? matches[0].Location : null)
                    {
                        IsSoftware = (description.Flags & 2) != 0,
                    });
                }
                finally { Marshal.Release(adapter); }
            }
        }
        finally { Marshal.Release(factory); }
        return result;
    }

    internal static ulong? ParseLuid(ReadOnlySpan<char> instance)
    {
        var start = instance.IndexOf("luid_0x");
        if (start < 0) return null;
        var parts = instance[(start + 7)..];
        var end = parts.IndexOf('_');
        if (end < 0 || !uint.TryParse(parts[..end], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var high))
            return null;
        parts = parts[(end + 1)..];
        if (!parts.StartsWith("0x")) return null;
        parts = parts[2..];
        end = parts.IndexOf('_');
        return uint.TryParse(end < 0 ? parts : parts[..end], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var low)
            ? ((ulong)high << 32) | low : null;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct AdapterDescription
    {
        public fixed char Name[128];
        public uint Vendor, Device, Subsystem, Revision;
        public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public uint LuidLow;
        public int LuidHigh;
        public uint Flags;
    }

    [LibraryImport("dxgi.dll")]
    private static partial int CreateDXGIFactory1(Guid* iid, out nint factory);
}
