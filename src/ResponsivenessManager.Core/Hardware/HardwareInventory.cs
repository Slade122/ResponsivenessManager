using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using ResponsivenessManager.Core.Collectors;

namespace ResponsivenessManager.Core.Hardware;

/// <summary>Negotiated and maximum PCI Express link. Generation 1-6 maps to 2.5-64 GT/s.</summary>
public sealed record PcieLink(int CurrentGeneration, int CurrentWidth, int MaximumGeneration, int MaximumWidth)
{
    public string CurrentText => $"PCIe {Generation(CurrentGeneration)} x{CurrentWidth}";
    public string MaximumText => $"PCIe {Generation(MaximumGeneration)} x{MaximumWidth}";
    public bool Narrowed => CurrentWidth > 0 && MaximumWidth > 0 && CurrentWidth < MaximumWidth;
    public bool Slowed => CurrentGeneration > 0 && MaximumGeneration > 0 && CurrentGeneration < MaximumGeneration;

    /// <summary>Usable one-direction bandwidth in bytes per second after line encoding.</summary>
    public static double Bandwidth(int generation, int width) => width * generation switch
    {
        1 => 250e6,
        2 => 500e6,
        3 => 984.6e6,
        4 => 1969e6,
        5 => 3938e6,
        6 => 7563e6,
        _ => 0,
    };

    private static string Generation(int generation) => generation > 0 ? $"{generation}.0" : "?";
}

/// <summary>A present Plug and Play device with its driver, as Device Manager would show it.</summary>
public sealed record HardwareDevice(
    string InstanceId,
    string Name,
    string Class,
    string? Service,
    string? DriverFile,
    string? DriverVersion,
    DateTime? DriverDate,
    string? DriverProvider,
    string? Manufacturer,
    string? Location,
    int ProblemCode,
    PcieLink? Link)
{
    /// <summary>Dedicated memory from the display driver's registry key; display adapters only.</summary>
    public long? DedicatedMemoryBytes { get; init; }
    /// <summary>Nearest PCI ancestor (e.g. the NVMe controller of a disk); null for PCI devices themselves.</summary>
    public string? PciParentInstanceId { get; init; }
    public bool IsPci => InstanceId.StartsWith(@"PCI\", StringComparison.OrdinalIgnoreCase);
}

public sealed record ProcessorInfo(string Name, string? Manufacturer, int Cores, int LogicalProcessors, int MaximumClockMHz,
    long L2Bytes, long L3Bytes, string? Socket);

public sealed record MemoryModule(string Slot, string? Manufacturer, string? PartNumber, long CapacityBytes, int RatedMTs, int ConfiguredMTs);

public sealed record PhysicalDiskInfo(int Number, string Name, string Bus, string Media, long SizeBytes, string Health, string? Firmware)
{
    public string? InstanceId { get; init; }
}

public sealed record NetworkAdapterInfo(string Name, string? ConnectionName, long? LinkBitsPerSecond, bool Connected, string? InstanceId);

public sealed record BoardInfo(string? Manufacturer, string? Product, string? BiosVendor, string? BiosVersion, DateTime? BiosDate);

/// <summary>Static description of the machine. Read off the UI thread; takes around a second.</summary>
public sealed record HardwareInventory(
    ProcessorInfo? Processor,
    IReadOnlyList<MemoryModule> Memory,
    IReadOnlyList<PhysicalDiskInfo> Disks,
    IReadOnlyList<NetworkAdapterInfo> Adapters,
    BoardInfo? Board,
    IReadOnlyList<HardwareDevice> Devices,
    IReadOnlyList<DisplayMode> Displays,
    DateTime ReadAt,
    IReadOnlyList<string> Errors)
{
    public static readonly HardwareInventory Empty = new(null, [], [], [], null, [], [], DateTime.MinValue, []);

    public IReadOnlyList<DeviceInterruptConfiguration> Interrupts { get; init; } = [];

    public DeviceInterruptConfiguration? Interrupt(string instanceId) =>
        Interrupts.FirstOrDefault(item => string.Equals(item.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase));

    public HardwareDevice? Device(string? instanceId) =>
        instanceId is null ? null : Devices.FirstOrDefault(device => string.Equals(device.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase));
}

public static class HardwareInventoryReader
{
    public static HardwareInventory Read()
    {
        var errors = new List<string>();
        T? Try<T>(string what, Func<T> read)
        {
            try
            {
                return read();
            }
            catch (Exception exception) when (exception is ManagementException or COMException or UnauthorizedAccessException or InvalidOperationException
                or FormatException or InvalidCastException)
            {
                errors.Add($"{what}: {exception.Message.Trim()}");
                return default;
            }
        }

        var devices = Try("Devices", DeviceReader.ReadAll) ?? [];
        var diskIds = Try("Disk drives", () => Query("SELECT Index, PNPDeviceID FROM Win32_DiskDrive")
            .GroupBy(row => Convert.ToInt32(row["Index"])).ToDictionary(group => group.Key, group => group.First()["PNPDeviceID"] as string)) ?? [];
        return new HardwareInventory(
            Try("Processor", ReadProcessor),
            Try("Memory", ReadMemory) ?? [],
            Try("Physical disks", () => ReadDisks(diskIds)) ?? [],
            Try("Network adapters", ReadAdapters) ?? [],
            Try("Motherboard", ReadBoard),
            devices,
            Try("Displays", SystemConfigurationReader.ReadDisplays) ?? [],
            DateTime.Now,
            errors)
        {
            Interrupts = Try("Interrupts", InterruptConfigurationReader.Read) ?? [],
        };
    }

    /// <summary>Copies the selected properties out so the WMI COM objects are released now, not by the finalizer.</summary>
    internal static List<WmiRow> Query(string query, string scope = @"root\cimv2")
    {
        using var searcher = new ManagementObjectSearcher(scope, query);
        using var results = searcher.Get();
        var rows = new List<WmiRow>();
        foreach (var result in results)
        {
            using (result)
            {
                rows.Add(new WmiRow(result.Properties.Cast<PropertyData>()
                    .ToDictionary(property => property.Name, property => (object?)property.Value, StringComparer.OrdinalIgnoreCase)));
            }
        }

        return rows;
    }

    internal sealed class WmiRow(Dictionary<string, object?> values)
    {
        public object? this[string name] => values.GetValueOrDefault(name);
    }

    private static ProcessorInfo? ReadProcessor()
    {
        var rows = Query("SELECT Name, Manufacturer, NumberOfCores, NumberOfLogicalProcessors, MaxClockSpeed, L2CacheSize, L3CacheSize, SocketDesignation FROM Win32_Processor");
        if (rows.Count == 0)
        {
            return null;
        }

        var first = rows[0];
        return new ProcessorInfo(
            (first["Name"] as string)?.Trim() ?? "Processor",
            first["Manufacturer"] as string,
            rows.Sum(row => Convert.ToInt32(row["NumberOfCores"] ?? 0)),
            rows.Sum(row => Convert.ToInt32(row["NumberOfLogicalProcessors"] ?? 0)),
            Convert.ToInt32(first["MaxClockSpeed"] ?? 0),
            rows.Sum(row => Convert.ToInt64(row["L2CacheSize"] ?? 0)) * 1024,
            rows.Sum(row => Convert.ToInt64(row["L3CacheSize"] ?? 0)) * 1024,
            first["SocketDesignation"] as string);
    }

    private static List<MemoryModule> ReadMemory() =>
        Query("SELECT BankLabel, DeviceLocator, Manufacturer, PartNumber, Capacity, Speed, ConfiguredClockSpeed FROM Win32_PhysicalMemory")
            .Select(row => new MemoryModule(
                string.Join(" / ", new[] { row["BankLabel"] as string, row["DeviceLocator"] as string }.Where(text => !string.IsNullOrWhiteSpace(text)).Select(text => text!.Trim())),
                (row["Manufacturer"] as string)?.Trim(),
                (row["PartNumber"] as string)?.Trim(),
                Convert.ToInt64(row["Capacity"] ?? 0L),
                Convert.ToInt32(row["Speed"] ?? 0),
                Convert.ToInt32(row["ConfiguredClockSpeed"] ?? 0)))
            .ToList();

    private static List<PhysicalDiskInfo> ReadDisks(IReadOnlyDictionary<int, string?> instanceIds) =>
        Query("SELECT DeviceId, FriendlyName, BusType, MediaType, Size, HealthStatus, FirmwareVersion FROM MSFT_PhysicalDisk", @"root\Microsoft\Windows\Storage")
            .Select(row =>
            {
                var number = int.TryParse(row["DeviceId"] as string, out var parsed) ? parsed : -1;
                return new PhysicalDiskInfo(
                    number,
                    (row["FriendlyName"] as string)?.Trim() ?? $"Disk {number}",
                    Convert.ToInt32(row["BusType"] ?? 0) switch
                    {
                        1 => "SCSI", 3 => "ATA", 6 => "Fibre Channel", 7 => "USB", 8 => "RAID", 9 => "iSCSI", 10 => "SAS", 11 => "SATA",
                        12 => "SD", 13 => "MMC", 15 => "File-backed virtual", 16 => "Storage Spaces", 17 => "NVMe", _ => "Unknown bus",
                    },
                    Convert.ToInt32(row["MediaType"] ?? 0) switch { 3 => "HDD", 4 => "SSD", 5 => "SCM", _ => "Unspecified media" },
                    Convert.ToInt64(row["Size"] ?? 0UL),
                    Convert.ToInt32(row["HealthStatus"] ?? 5) switch { 0 => "Healthy", 1 => "Warning", 2 => "Unhealthy", _ => "Unknown" },
                    (row["FirmwareVersion"] as string)?.Trim()) { InstanceId = instanceIds.GetValueOrDefault(number) };
            })
            .Where(disk => disk.Number >= 0)
            .OrderBy(disk => disk.Number)
            .ToList();

    private static List<NetworkAdapterInfo> ReadAdapters() =>
        Query("SELECT Name, NetConnectionID, Speed, NetConnectionStatus, PNPDeviceID FROM Win32_NetworkAdapter WHERE PhysicalAdapter = TRUE")
            .Where(row => row["PNPDeviceID"] is string id && (id.StartsWith(@"PCI\", StringComparison.OrdinalIgnoreCase) || id.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase)))
            .Select(row =>
            {
                var connected = Convert.ToInt32(row["NetConnectionStatus"] ?? 0) == 2;
                var speed = row["Speed"] is { } value ? Convert.ToInt64(value) : (long?)null;
                return new NetworkAdapterInfo((row["Name"] as string) ?? "Network adapter", row["NetConnectionID"] as string,
                    connected && speed is > 0 and < long.MaxValue ? speed : null, connected, row["PNPDeviceID"] as string);
            })
            .ToList();

    private static BoardInfo? ReadBoard()
    {
        var board = Query("SELECT Manufacturer, Product FROM Win32_BaseBoard").FirstOrDefault();
        var bios = Query("SELECT Manufacturer, SMBIOSBIOSVersion, ReleaseDate FROM Win32_BIOS").FirstOrDefault();
        DateTime? released = bios?["ReleaseDate"] is string text && text.Length >= 8 &&
            DateTime.TryParseExact(text[..8], "yyyyMMdd", null, System.Globalization.DateTimeStyles.None, out var date) ? date : null;
        return board is null && bios is null ? null : new BoardInfo(
            (board?["Manufacturer"] as string)?.Trim(), (board?["Product"] as string)?.Trim(),
            (bios?["Manufacturer"] as string)?.Trim(), (bios?["SMBIOSBIOSVersion"] as string)?.Trim(), released);
    }
}

/// <summary>Configuration Manager reads: fast (no WMI) and safe to repeat for live PCIe link state.</summary>
public static unsafe partial class DeviceReader
{
    private const uint PresentOnly = 0x100;
    private const uint BufferSmall = 0x1A;
    private const uint TypeString = 0x12;
    private const uint TypeUInt32 = 0x7;
    private const uint TypeFileTime = 0x10;
    private static readonly Guid General = new("a45c254e-df1c-4efd-8020-67d146a850e0");
    private static readonly Guid Driver = new("a8b865dd-2e3d-4094-ad97-e593a70c75d6");
    private static readonly Guid Pci = new("3ab22e31-8264-4b4e-9af5-a8d2d8e33e62");
    private static readonly Guid Name = new("b725f130-47ef-101a-a5f1-02608c9ebac0");

    public static List<HardwareDevice> ReadAll()
    {
        if (CM_Get_Device_ID_List_SizeW(out var length, null, PresentOnly) != 0 || length == 0)
        {
            return [];
        }

        var buffer = new char[length];
        fixed (char* pointer = buffer)
        {
            if (CM_Get_Device_ID_ListW(null, pointer, length, PresentOnly) != 0)
            {
                return [];
            }
        }

        var devices = new List<HardwareDevice>();
        foreach (var id in new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (CM_Locate_DevNodeW(out var node, id, 0) != 0)
            {
                continue;
            }

            var service = String(node, General, 6);
            var deviceClass = String(node, General, 9) ?? "";
            devices.Add(new HardwareDevice(
                id,
                String(node, Name, 10) ?? String(node, General, 2) ?? id,
                deviceClass,
                service,
                DriverFile(service),
                String(node, Driver, 3),
                FileTime(node, Driver, 2),
                String(node, Driver, 9),
                String(node, General, 13),
                String(node, General, 15),
                CM_Get_DevNode_Status(out _, out var problem, node, 0) == 0 ? (int)problem : 0,
                Link(node))
            {
                DedicatedMemoryBytes = deviceClass.Equals("Display", StringComparison.OrdinalIgnoreCase) ? DedicatedMemory(String(node, General, 11)) : null,
                PciParentInstanceId = id.StartsWith(@"PCI\", StringComparison.OrdinalIgnoreCase) ? null : PciParent(node),
            });
        }

        return devices;
    }

    /// <summary>Current link of one device; links retrain at runtime (GPUs drop speed when idle).</summary>
    public static PcieLink? ReadLink(string instanceId) => CM_Locate_DevNodeW(out var node, instanceId, 0) == 0 ? Link(node) : null;

    /// <summary>Windows' CM_PROB_* text for the codes users actually meet.</summary>
    public static string ProblemText(int code) => code switch
    {
        1 => "not configured correctly (code 1)",
        3 => "driver may be corrupted or memory is low (code 3)",
        10 => "cannot start (code 10)",
        12 => "cannot find enough free resources (code 12)",
        14 => "needs a restart (code 14)",
        18 => "drivers need reinstalling (code 18)",
        19 => "registry configuration is damaged (code 19)",
        21 => "is being removed (code 21)",
        22 => "is disabled (code 22)",
        24 => "is not present or not working properly (code 24)",
        28 => "has no driver installed (code 28)",
        29 => "is disabled in firmware (code 29)",
        31 => "driver could not load (code 31)",
        32 => "driver service is disabled (code 32)",
        37 => "driver failed to initialise (code 37)",
        39 => "driver is corrupted or missing (code 39)",
        43 => "was stopped after reporting problems (code 43)",
        45 => "is not connected (code 45)",
        48 => "driver is blocked for known compatibility issues (code 48)",
        52 => "driver signature could not be verified (code 52)",
        _ => $"reports problem code {code}",
    };

    private static PcieLink? Link(uint node)
    {
        var current = UInt32(node, Pci, 9);
        var width = UInt32(node, Pci, 10);
        var maximum = UInt32(node, Pci, 11);
        var maximumWidth = UInt32(node, Pci, 12);
        return current is null && width is null ? null
            : new PcieLink((int)(current ?? 0), (int)(width ?? 0), (int)(maximum ?? 0), (int)(maximumWidth ?? 0));
    }

    private static string? PciParent(uint node)
    {
        var current = node;
        var buffer = stackalloc char[512];
        for (var depth = 0; depth < 6 && CM_Get_Parent(out var parent, current, 0) == 0; depth++)
        {
            if (CM_Get_Device_IDW(parent, buffer, 512, 0) == 0)
            {
                var id = new string(buffer);
                if (id.StartsWith(@"PCI\", StringComparison.OrdinalIgnoreCase))
                {
                    return id;
                }
            }

            current = parent;
        }

        return null;
    }

    private static string? DriverFile(string? service)
    {
        if (string.IsNullOrEmpty(service))
        {
            return null;
        }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{service}");
            if (key?.GetValue("ImagePath") is string path && path.Length > 0)
            {
                return Path.GetFileName(path.Trim('"'));
            }
        }
        catch (Exception exception) when (exception is System.Security.SecurityException or UnauthorizedAccessException or IOException or ArgumentException)
        {
        }

        return service + ".sys";
    }

    private static long? DedicatedMemory(string? driverKey)
    {
        if (driverKey is null)
        {
            return null;
        }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Control\Class\{driverKey}");
            return key?.GetValue("HardwareInformation.qwMemorySize") switch
            {
                long value => value,
                byte[] { Length: 8 } bytes => BitConverter.ToInt64(bytes),
                int value => (uint)value,
                byte[] { Length: 4 } bytes => BitConverter.ToUInt32(bytes),
                _ => null,
            };
        }
        catch (Exception exception) when (exception is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    private static string? String(uint node, Guid category, uint id) =>
        ReadStringProperty(node, category, id, &CM_Get_DevNode_PropertyW);

    internal static string? ReadStringProperty(uint node, Guid category, uint id,
        delegate*<uint, ref PropertyKey, out uint, byte*, ref uint, uint, uint> read)
    {
        var key = new PropertyKey { Category = category, Id = id };
        Span<byte> buffer = stackalloc byte[512];
        var size = (uint)buffer.Length;
        uint type;
        uint status;
        fixed (byte* pointer = buffer)
            status = read(node, ref key, out type, pointer, ref size, 0);

        if (status == BufferSmall && type == TypeString && size > buffer.Length)
        {
            buffer = new byte[size];
            fixed (byte* pointer = buffer)
                status = read(node, ref key, out type, pointer, ref size, 0);
        }

        if (status != 0 || type != TypeString || size < 2 || size > buffer.Length)
            return null;

        var text = System.Text.Encoding.Unicode.GetString(buffer[..(int)size]).TrimEnd('\0').Trim();
        return text.Length == 0 ? null : text;
    }

    private static uint? UInt32(uint node, Guid category, uint id)
    {
        var key = new PropertyKey { Category = category, Id = id };
        uint value = 0;
        uint size = sizeof(uint);
        return CM_Get_DevNode_PropertyW(node, ref key, out var type, (byte*)&value, ref size, 0) == 0 && type == TypeUInt32 ? value : null;
    }

    private static DateTime? FileTime(uint node, Guid category, uint id)
    {
        var key = new PropertyKey { Category = category, Id = id };
        long value = 0;
        uint size = sizeof(long);
        return CM_Get_DevNode_PropertyW(node, ref key, out var type, (byte*)&value, ref size, 0) == 0 && type == TypeFileTime && value > 0
            ? DateTime.FromFileTimeUtc(value).Date : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PropertyKey
    {
        public Guid Category;
        public uint Id;
    }

    [LibraryImport("cfgmgr32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint CM_Get_Device_ID_List_SizeW(out uint length, string? filter, uint flags);

    [LibraryImport("cfgmgr32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint CM_Get_Device_ID_ListW(string? filter, char* buffer, uint length, uint flags);

    [LibraryImport("cfgmgr32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint CM_Locate_DevNodeW(out uint node, string id, uint flags);

    [LibraryImport("cfgmgr32.dll")]
    private static partial uint CM_Get_DevNode_PropertyW(uint node, ref PropertyKey key, out uint type, byte* buffer, ref uint size, uint flags);

    [LibraryImport("cfgmgr32.dll")]
    private static partial uint CM_Get_DevNode_Status(out uint status, out uint problem, uint node, uint flags);

    [LibraryImport("cfgmgr32.dll")]
    private static partial uint CM_Get_Parent(out uint parent, uint node, uint flags);

    [LibraryImport("cfgmgr32.dll")]
    private static partial uint CM_Get_Device_IDW(uint node, char* buffer, uint length, uint flags);
}
