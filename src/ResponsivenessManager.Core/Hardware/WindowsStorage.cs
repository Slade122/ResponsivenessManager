using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ResponsivenessManager.Core.Hardware;

public sealed record StorageDisk(int Number, string Key, string Name, string Bus, string Media,
    long? CapacityBytes, string? Firmware, uint? LogicalSectorBytes, uint? PhysicalSectorBytes, bool? TrimSupported)
{
    public string? ReportedHealth { get; init; }
    public DiskReliability? Reliability { get; init; }
    public double? TemperatureCelsius { get; init; }
    public long HealthSampleMilliseconds { get; init; }
}

public sealed record StorageVolume(string Id, IReadOnlyList<string> MountPoints, string Label, string FileSystem,
    IReadOnlyList<int> DiskNumbers, long? TotalBytes, long? AvailableBytes, long? UsedBytes, string? Status);

public sealed record StorageInventorySample(long MonotonicMilliseconds, IReadOnlyList<StorageDisk> Disks,
    IReadOnlyList<StorageVolume> Volumes, string? Status)
{
    public static readonly StorageInventorySample Empty = new(0, [], [], "Waiting for storage device discovery.");
}

/// <summary>Slow device/volume queries never block the shared one-second performance sampler.</summary>
internal sealed class WindowsStorageMonitor
{
    private readonly WindowsStorageReader reader = new();
    private Task<StorageInventorySample>? pending;
    private long started = -60_000, healthAt = -60_000;
    private StorageInventorySample latest = StorageInventorySample.Empty;

    internal StorageInventorySample Sample()
    {
        var now = Environment.TickCount64;
        if (pending is { IsCompleted: true })
        {
            try { latest = pending.GetAwaiter().GetResult(); }
            catch (Exception exception) when (exception is Win32Exception or IOException or InvalidOperationException)
            {
                var message = $"Storage discovery failed: {exception.Message}";
                Trace.WriteLine(message);
                latest = latest with { Status = message };
            }
            pending = null;
        }
        if (pending is null && now - started >= 5000)
        {
            started = now;
            var health = now - healthAt >= 60_000;
            if (health) healthAt = now;
            pending = Task.Run(() => reader.Read(health));
        }
        else if (pending is { IsCompleted: false } && now - started > 10000)
            latest = latest with { Status = "Storage discovery/health query is still pending; cached device and volume facts may be stale." };
        return latest;
    }
}

internal sealed unsafe partial class WindowsStorageReader
{
    private sealed record Device(string Target, string Serial, StorageDisk Disk);
    private Dictionary<int, Device> devices = [];
    private string? healthError;

    internal StorageInventorySample Read(bool includeHealth = false)
    {
        var errors = new List<string>();
        var current = new Dictionary<int, Device>();
        foreach (var name in DosNames(null, errors).Where(name => name.StartsWith("PhysicalDrive", StringComparison.OrdinalIgnoreCase)))
        {
            if (!int.TryParse(name.AsSpan(13), out var number) || number < 0) continue;
            var target = DosNames(name, errors).FirstOrDefault();
            if (target is null) continue;
            using var handle = Open(@"\\.\" + name);
            if (handle.IsInvalid)
            {
                errors.Add($"Disk {number}: device access unavailable ({Marshal.GetLastPInvokeError()}).");
                continue;
            }
            var identity = Control(handle, 0x2D1080, [], 12);
            if (identity is not { Length: >= 12 } || U32(identity, 4) != number)
            {
                errors.Add($"Disk {number}: device number could not be verified.");
                continue;
            }
            var descriptor = Property(handle, 0);
            var vendor = DescriptorString(descriptor, 12);
            var product = DescriptorString(descriptor, 16);
            var serial = DescriptorString(descriptor, 24);
            var firmware = DescriptorString(descriptor, 20);
            var bus = descriptor is { Length: >= 32 } ? BusName(U32(descriptor, 28)) : "Not reported";
            var geometry = Control(handle, 0x700A0, [], 256);
            long? capacity = geometry is { Length: >= 32 } && BinaryPrimitives.ReadInt64LittleEndian(geometry.AsSpan(24)) is > 0 and var length ? length : null;
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{target}|{vendor}|{product}|{serial}|{capacity}")));
            if (devices.TryGetValue(number, out var cached) && cached.Disk.Key == key && capacity is > 0 && descriptor is not null)
            {
                current[number] = cached;
                continue;
            }
            var alignment = Property(handle, 6);
            var seek = Property(handle, 7);
            var trim = Property(handle, 8);
            var disk = new StorageDisk(number, key, string.Join(" ", new[] { vendor, product }.Where(value => value.Length > 0)),
                bus, seek is { Length: >= 9 } ? seek[8] != 0 ? "Seeking media" : "Non-seeking media" : "Not reported",
                capacity, firmware.Length > 0 ? firmware : null,
                alignment is { Length: >= 24 } && U32(alignment, 16) > 0 ? U32(alignment, 16) : null,
                alignment is { Length: >= 24 } && U32(alignment, 20) > 0 ? U32(alignment, 20) : null,
                trim is { Length: >= 9 } ? trim[8] != 0 : null);
            if (disk.Name.Length == 0) disk = disk with { Name = $"Disk {number}" };
            if (descriptor is null) errors.Add($"Disk {number}: storage descriptor unavailable; unsupported facts remain unreported.");
            current[number] = new(target, serial, disk);
        }
        devices = current;
        if (includeHealth) ReadHealth(errors);
        if (healthError is not null) errors.Add(healthError);
        var volumes = ReadVolumes(errors);
        return new(Environment.TickCount64, devices.Values.Select(device => device.Disk).OrderBy(disk => disk.Number).ToArray(),
            volumes, errors.Count == 0 ? null : string.Join(" ", errors.Distinct()));
    }

    private void ReadHealth(List<string> errors)
    {
        healthError = null;
        var timestamp = Environment.TickCount64;
        foreach (var (number, device) in devices.ToArray())
        {
            using var handle = Open(@"\\.\PhysicalDrive" + number);
            var temperature = handle.IsInvalid ? null : Temperature(Property(handle, 52));
            devices[number] = device with { Disk = device.Disk with
            {
                TemperatureCelsius = temperature, Reliability = null, ReportedHealth = null, HealthSampleMilliseconds = timestamp,
            } };
        }
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage",
                "SELECT * FROM MSFT_PhysicalDisk");
            searcher.Options.Timeout = TimeSpan.FromSeconds(5);
            using var results = searcher.Get();
            var rows = results.Cast<ManagementObject>().ToArray();
            try
            {
                foreach (var (number, device) in devices.ToArray())
                {
                    if (device.Serial.Length == 0 || devices.Values.Count(item => string.Equals(item.Serial, device.Serial, StringComparison.OrdinalIgnoreCase)) != 1) continue;
                    var matches = rows.Where(row => string.Equals((row["SerialNumber"] as string)?.Trim(), device.Serial, StringComparison.OrdinalIgnoreCase)
                        && row["Size"] is { } size && Convert.ToUInt64(size) == (ulong?)device.Disk.CapacityBytes).ToArray();
                    if (matches.Length != 1) continue;
                    var row = matches[0];
                    DiskReliability? reliability = null;
                    try
                    {
                        using var related = row.GetRelated("MSFT_StorageReliabilityCounter",
                            null, null, null, null, null, false, new System.Management.EnumerationOptions { Timeout = TimeSpan.FromSeconds(5) });
                        foreach (var reading in related)
                        {
                            using (reading)
                            {
                                static double? Value(object? value) => value is not null && Convert.ToDouble(value) is >= 0 and var number && double.IsFinite(number) ? number : null;
                                reliability = new(Value(reading["Temperature"]) is > 0 and var temperature ? temperature : null,
                                    Value(reading["TemperatureMax"]) is > 0 and var maximum ? maximum : null, Value(reading["Wear"]),
                                    Value(reading["ReadErrorsUncorrected"]), Value(reading["WriteErrorsUncorrected"]), Value(reading["PowerOnHours"]));
                            }
                            break;
                        }
                    }
                    catch (Exception exception) when (exception is ManagementException or COMException or UnauthorizedAccessException or InvalidOperationException)
                    {
                        healthError = Join(healthError, $"Disk {number}: reliability counters unavailable ({exception.Message}).");
                        Trace.WriteLine(healthError);
                    }
                    var disk = device.Disk with
                    {
                        Media = Convert.ToInt32(row["MediaType"] ?? 0) switch { 3 => "HDD", 4 => "SSD", 5 => "Storage-class memory", _ => device.Disk.Media },
                        ReportedHealth = Convert.ToInt32(row["HealthStatus"] ?? 5) switch { 0 => "Healthy", 1 => "Warning", 2 => "Unhealthy", _ => null },
                        Reliability = reliability,
                        TemperatureCelsius = device.Disk.TemperatureCelsius ?? reliability?.TemperatureCelsius,
                    };
                    devices[number] = device with { Disk = disk };
                }
            }
            finally { foreach (var row in rows) row.Dispose(); }
        }
        catch (Exception exception) when (exception is ManagementException or COMException or UnauthorizedAccessException or InvalidOperationException or InvalidCastException or FormatException or OverflowException)
        {
            healthError = $"Storage health provider unavailable: {exception.Message}";
            Trace.WriteLine(healthError);
            errors.Add(healthError);
        }
    }

    private static IReadOnlyList<StorageVolume> ReadVolumes(List<string> errors)
    {
        var result = new List<StorageVolume>();
        var name = stackalloc char[1024];
        var enumeration = FindFirstVolumeW(name, 1024);
        if (enumeration == -1)
        {
            errors.Add($"Volume enumeration unavailable ({Marshal.GetLastPInvokeError()}).");
            return result;
        }
        try
        {
            do
            {
                var id = new string(name);
                var driveType = GetDriveTypeW(id);
                if (driveType is not (2 or 3 or 6)) continue;
                using var handle = Open(id.TrimEnd('\\'));
                var extents = handle.IsInvalid ? null : Control(handle, 0x560000, [], 65536);
                var disks = ParseExtents(extents);
                var status = disks is null ? "Volume-to-disk mapping unavailable." : null;
                if (disks is null) errors.Add("Some local volumes could not be mapped to Windows devices.");
                var mounts = VolumePaths(id, out var mountError);
                if (mountError is not null) status = Join(status, mountError);
                var label = new char[261];
                var fileSystem = new char[64];
                uint fileSystemFlags;
                bool volumeInformation;
                fixed (char* labelPointer = label, fsPointer = fileSystem)
                {
                    volumeInformation = GetVolumeInformationW(id, labelPointer, (uint)label.Length, out _, out _, out fileSystemFlags, fsPointer, (uint)fileSystem.Length);
                    if (!volumeInformation)
                        status = Join(status, $"Filesystem information unavailable ({Marshal.GetLastPInvokeError()}).");
                }
                long? total = null, available = null, used = null;
                var spaceStatus = GetDiskSpaceInformationW(id, out var space);
                if (spaceStatus >= 0)
                {
                    total = AllocationBytes(space.Total, space.SectorsPerUnit, space.BytesPerSector);
                    available = AllocationBytes(space.Available, space.SectorsPerUnit, space.BytesPerSector);
                    used = AllocationBytes(space.Used, space.SectorsPerUnit, space.BytesPerSector);
                    if (total is not > 0 || available > total || used > total)
                    {
                        total = available = used = null;
                        status = Join(status, "Inconsistent volume space withheld.");
                    }
                }
                else if (volumeInformation && (fileSystemFlags & 0x20) == 0 &&
                    GetDiskFreeSpaceExW(id, out _, out var size, out var free) && size is > 0 and <= long.MaxValue && free <= size)
                {
                    // This fallback is exact only when the filesystem does not support caller quotas.
                    total = (long)size;
                    available = (long)free;
                    used = (long)(size - free);
                }
                else status = Join(status, $"Volume space unavailable (0x{spaceStatus:X8}); unsupported, locked or offline volumes are not shown as empty.");
                result.Add(new(id, mounts, new string(label).TrimEnd('\0'), new string(fileSystem).TrimEnd('\0'),
                    disks ?? [], total, available, used, status));
            } while (FindNextVolumeW(enumeration, name, 1024));
            var error = Marshal.GetLastPInvokeError();
            if (error != 18) errors.Add($"Volume enumeration incomplete ({error}).");
        }
        finally { FindVolumeClose(enumeration); }
        return result;
    }

    internal static long? AllocationBytes(ulong units, uint sectors, uint bytes)
    {
        var unit = (ulong)sectors * bytes;
        return unit > 0 && units <= long.MaxValue / unit ? (long)(units * unit) : null;
    }

    internal static IReadOnlyList<int>? ParseExtents(byte[]? data)
    {
        if (data is not { Length: >= 8 }) return null;
        var count = U32(data, 0);
        if (count is 0 or > 2048 || 8L + count * 24L > data.Length) return null;
        var disks = new HashSet<int>();
        for (var index = 0; index < count; index++)
        {
            var number = U32(data, 8 + index * 24);
            if (number > int.MaxValue) return null;
            disks.Add((int)number);
        }
        return disks.Order().ToArray();
    }

    internal static double? Temperature(byte[]? data)
    {
        if (data is not { Length: >= 40 } || U32(data, 4) > data.Length) return null;
        var count = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(12));
        if (count == 0 || 24L + count * 16L > data.Length) return null;
        for (var index = 0; index < count; index++)
        {
            var offset = 24 + index * 16;
            if (BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset)) != 0) continue;
            var temperature = BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(offset + 2));
            return temperature is > -273 and < 200 ? temperature : null;
        }
        return null;
    }

    internal static string DescriptorString(byte[]? data, int offset)
    {
        if (data is null || offset < 0 || offset > data.Length - 4) return "";
        var start = U32(data, offset);
        if (start < 36 || start >= data.Length) return "";
        var end = Array.IndexOf(data, (byte)0, (int)start);
        return end < 0 ? "" : Encoding.ASCII.GetString(data, (int)start, end - (int)start).Trim();
    }

    private static byte[]? Property(SafeFileHandle handle, uint property)
    {
        var input = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(input, property);
        var header = Control(handle, 0x2D1400, input, 8);
        if (header is not { Length: >= 8 }) return null;
        var size = U32(header, 4);
        return size is >= 8 and <= 65536 ? Control(handle, 0x2D1400, input, (int)size) : null;
    }

    private static byte[]? Control(SafeFileHandle handle, uint code, byte[] input, int size)
    {
        var output = new byte[size];
        fixed (byte* inBuffer = input, outBuffer = output)
        {
            if (!DeviceIoControl(handle, code, inBuffer, (uint)input.Length, outBuffer, (uint)size, out var written, 0) || written > size) return null;
            return output.AsSpan(0, (int)written).ToArray();
        }
    }

    private static IReadOnlyList<string> DosNames(string? name, List<string> errors)
    {
        var buffer = new char[65536];
        fixed (char* pointer = buffer)
        {
            var length = QueryDosDeviceW(name, pointer, (uint)buffer.Length);
            if (length > 0) return new string(pointer, 0, (int)length).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        }
        errors.Add($"Storage device enumeration unavailable ({Marshal.GetLastPInvokeError()}).");
        return [];
    }

    private static IReadOnlyList<string> VolumePaths(string id, out string? error)
    {
        var buffer = new char[32768];
        fixed (char* pointer = buffer)
        {
            if (GetVolumePathNamesForVolumeNameW(id, pointer, (uint)buffer.Length, out var length))
            {
                error = null;
                return new string(pointer, 0, (int)Math.Min(length, (uint)buffer.Length)).Split('\0', StringSplitOptions.RemoveEmptyEntries);
            }
        }
        error = $"Volume mount points unavailable ({Marshal.GetLastPInvokeError()}).";
        return [];
    }

    private static uint U32(byte[] data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset));
    private static string Join(string? first, string second) => first is null ? second : first + " " + second;
    private static string BusName(uint bus) => bus switch
    {
        1 => "SCSI", 3 => "ATA", 6 => "Fibre Channel", 7 => "USB", 8 => "RAID", 9 => "iSCSI", 10 => "SAS",
        11 => "SATA", 12 => "SD", 13 => "MMC", 14 => "Virtual", 15 => "File-backed virtual", 16 => "Storage Spaces", 17 => "NVMe", _ => "Not reported",
    };
    private static SafeFileHandle Open(string path) => CreateFileW(path, 0, 7, 0, 3, 0, 0);

    [StructLayout(LayoutKind.Sequential)]
    private struct DiskSpace
    {
        public ulong Total, Available, PoolUnavailable, CallerTotal, CallerAvailable, CallerPoolUnavailable, Used,
            Reserved, StorageReserve, AvailableCommitted, PoolAvailable;
        public uint SectorsPerUnit, BytesPerSector;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint creation, uint flags, nint template);
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle handle, uint code, void* input, uint inputSize, void* output, uint outputSize, out uint written, nint overlapped);
    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial uint QueryDosDeviceW(string? name, char* target, uint length);
    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint FindFirstVolumeW(char* name, uint length);
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FindNextVolumeW(nint enumeration, char* name, uint length);
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FindVolumeClose(nint enumeration);
    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetDriveTypeW(string path);
    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumePathNamesForVolumeNameW(string volume, char* paths, uint length, out uint required);
    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumeInformationW(string volume, char* label, uint labelSize, out uint serial, out uint maximum, out uint flags, char* fileSystem, uint fileSystemSize);
    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GetDiskSpaceInformationW(string volume, out DiskSpace space);
    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetDiskFreeSpaceExW(string volume, out ulong callerAvailable, out ulong total, out ulong free);
}
