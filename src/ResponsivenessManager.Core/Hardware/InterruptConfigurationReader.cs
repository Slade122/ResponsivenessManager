using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using Microsoft.Win32;

namespace ResponsivenessManager.Core.Hardware;

public enum InterruptMode { LineBased, MessageSignaled, Unknown }

/// <summary>Allocated interrupts and optional registry policy; affinity bits identify logical processors in processor group zero.</summary>
public sealed record DeviceInterruptConfiguration(
    string InstanceId, string Name, string? Service, InterruptMode Mode, int Messages,
    IReadOnlyList<long> Irqs, ulong? AllocatedAffinity, bool? MsiSupportedSetting, int? MessageLimit,
    string? Policy, string? Priority, ulong? AffinityOverride, bool SharedLine)
{
    internal string? SharedWith { get; init; }

    /// <summary>MSI usually reports no fixed allocation because Windows steers it at run time; saved stall traces show where it landed.
    /// A registry policy is only a request, so it never stands in for the allocation.</summary>
    public string AffinityText => AllocatedAffinity is null or 0 && AffinityOverride is > 0 ? "affinity unknown" : FormatAffinity(AllocatedAffinity);

    public string Summary
    {
        get
        {
            var interrupt = Mode switch
            {
                InterruptMode.MessageSignaled => $"MSI, {Messages} {(Messages == 1 ? "message" : "messages")}",
                InterruptMode.LineBased => $"Line-based IRQ {FormatIrqs(Irqs)}" +
                    (SharedLine ? SharedWith is { Length: > 0 } ? $" (shared with {SharedWith})" : " (shared)" : ""),
                _ => "Interrupt mode unknown",
            };
            var affinity = AffinityText;
            if (affinity.StartsWith("core ", StringComparison.Ordinal) && char.IsAsciiDigit(affinity[5])) affinity += " only";
            return $"{interrupt}, {affinity}" + (Priority is { Length: > 0 } ? $", {Priority} priority" : "");
        }
    }

    private static string FormatIrqs(IReadOnlyList<long> irqs)
    {
        var numbers = irqs.Distinct().Order().ToArray();
        var ranges = new List<string>();
        for (var index = 0; index < numbers.Length; index++)
        {
            var first = numbers[index];
            while (index + 1 < numbers.Length && numbers[index] < long.MaxValue && numbers[index + 1] == numbers[index] + 1) index++;
            ranges.Add(first == numbers[index] ? $"{first}" : $"{first}–{numbers[index]}");
        }
        return string.Join(", ", ranges);
    }

    internal static string FormatAffinity(ulong? affinity)
    {
        if (affinity is null or 0) return "core chosen by Windows";
        var mask = affinity.Value;
        var processors = Math.Min(Environment.ProcessorCount, 64);
        var all = processors == 64 ? ulong.MaxValue : (1UL << processors) - 1;
        if (mask == ulong.MaxValue || mask == all) return "all cores";

        var ranges = new List<string>();
        var count = 0;
        for (var index = 0; index < 64; index++)
        {
            if ((mask & (1UL << index)) == 0) continue;
            var first = index;
            count++;
            while (index < 63 && (mask & (1UL << (index + 1))) != 0) { index++; count++; }
            ranges.Add(first == index ? $"{first}" : $"{first}–{index}");
        }
        return $"{(count == 1 ? "core" : "cores")} {string.Join(", ", ranges)}";
    }
}

/// <summary>Fast read-only Configuration Manager enumeration; registry settings are policy, not proof of MSI allocation.</summary>
public static unsafe partial class InterruptConfigurationReader
{
    private const uint PresentOnly = 0x100;
    private const uint BufferSmall = 0x1A;
    private const uint IrqResource = 4;

    public static IReadOnlyList<DeviceInterruptConfiguration> Read()
    {
        var devices = new List<DeviceInterruptConfiguration>();
        foreach (var id in PresentDeviceIds())
        {
            if (CM_Locate_DevNodeW(out var node, id, 0) != 0) continue;
            var (irqs, affinity) = AllocatedInterrupts(node);
            if (irqs.Count == 0) continue;

            var settings = ReadSettings(id);
            devices.Add(new DeviceInterruptConfiguration(id,
                Property(node, 0xD) ?? Property(node, 1) ?? id, Property(node, 5),
                DetermineMode(irqs, settings.MsiSupported), irqs.Count, irqs, affinity,
                settings.MsiSupported, settings.MessageLimit, settings.Policy, settings.Priority, settings.Affinity, false));
        }
        return WithSharedLines(devices);
    }

    /// <summary>Matches a service name or its registered driver filename, preferring the largest allocation.</summary>
    public static DeviceInterruptConfiguration? ForService(IReadOnlyList<DeviceInterruptConfiguration> all, string driverFileName)
    {
        if (string.IsNullOrWhiteSpace(driverFileName)) return null;
        var file = Path.GetFileName(driverFileName.Trim().Trim('"'));
        var serviceName = file.EndsWith(".sys", StringComparison.OrdinalIgnoreCase) ? file[..^4] : file;
        var services = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { serviceName };
        foreach (var service in all.Select(device => device.Service).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (services.Contains(service)) continue;
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{service}");
                if (key?.GetValue("ImagePath") is string imagePath &&
                    string.Equals(Path.GetFileName(Environment.ExpandEnvironmentVariables(imagePath.Trim().Trim('"'))), file, StringComparison.OrdinalIgnoreCase))
                {
                    services.Add(service);
                }
            }
            catch (Exception exception) when (RegistryUnavailable(exception)) { }
        }
        return all.Where(device => device.Service is not null && services.Contains(device.Service))
            .MaxBy(device => device.Messages);
    }

    internal static InterruptMode DetermineMode(IReadOnlyList<long> irqs, bool? msiSupported) => irqs.Count == 0
        ? InterruptMode.Unknown
        : irqs.Any(irq => irq < 0 || irq >= 0x80000000L) || (msiSupported == true && irqs.Count > 1)
            ? InterruptMode.MessageSignaled : InterruptMode.LineBased;

    internal static IReadOnlyList<DeviceInterruptConfiguration> WithSharedLines(IReadOnlyList<DeviceInterruptConfiguration> devices)
    {
        var owners = devices.Where(device => device.Mode == InterruptMode.LineBased)
            .SelectMany(device => device.Irqs.Distinct().Select(irq => (irq, device)))
            .GroupBy(item => item.irq).ToDictionary(group => group.Key, group => group.Select(item => item.device).ToArray());
        return devices.Select(device =>
        {
            if (device.Mode != InterruptMode.LineBased) return device;
            var peers = device.Irqs.SelectMany(irq => owners[irq])
                .Where(other => !string.Equals(other.InstanceId, device.InstanceId, StringComparison.OrdinalIgnoreCase))
                .DistinctBy(other => other.InstanceId, StringComparer.OrdinalIgnoreCase).ToArray();
            return device with { SharedLine = peers.Length > 0, SharedWith = peers.Length > 0 ? string.Join(", ", peers.Select(peer => peer.Name)) : null };
        }).ToArray();
    }

    private static string[] PresentDeviceIds()
    {
        // Devices can arrive between sizing and reading the MULTI_SZ.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (CM_Get_Device_ID_List_SizeW(out var length, null, PresentOnly) != 0 || length < 2) return [];
            var buffer = new char[length];
            uint result;
            fixed (char* pointer = buffer) result = CM_Get_Device_ID_ListW(null, pointer, length, PresentOnly);
            if (result == 0) return new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries);
            if (result != BufferSmall) return [];
        }
        return [];
    }

    private static (List<long> Irqs, ulong? Affinity) AllocatedInterrupts(uint node)
    {
        var result = ReadLogConfiguration(node, 2);
        return result.Irqs.Count > 0 ? result : ReadLogConfiguration(node, 3);
    }

    private static (List<long> Irqs, ulong? Affinity) ReadLogConfiguration(uint node, uint kind)
    {
        var irqs = new List<long>();
        ulong affinity = 0;
        var affinityKnown = true;
        if (CM_Get_First_Log_Conf(out var configuration, node, kind) != 0) return (irqs, null);
        nuint descriptor = 0;
        try
        {
            while (CM_Get_Next_Res_Des(out var next, descriptor == 0 ? configuration : descriptor, IrqResource, out _, 0) == 0)
            {
                if (descriptor != 0) CM_Free_Res_Des_Handle(descriptor);
                descriptor = next;
                if (CM_Get_Res_Des_Data_Size(out var size, descriptor, 2) != 0 || size < sizeof(IrqDescriptor)) continue;
                var buffer = new byte[size];
                fixed (byte* pointer = buffer)
                {
                    if (CM_Get_Res_Des_Data(descriptor, pointer, size, 2) != 0) continue;
                    var irq = *(IrqDescriptor*)pointer;
                    irqs.Add(irq.AllocatedNumber);
                    if (irq.Affinity == 0) affinityKnown = false;
                    affinity |= irq.Affinity;
                }
            }
        }
        finally
        {
            if (descriptor != 0) CM_Free_Res_Des_Handle(descriptor);
            CM_Free_Log_Conf_Handle(configuration);
        }
        return (irqs, irqs.Count > 0 && affinityKnown ? affinity : null);
    }

    private static string? Property(uint node, uint property)
    {
        uint size = 0;
        if (CM_Get_DevNode_Registry_PropertyW(node, property, out var type, null, ref size, 0) != BufferSmall || type != 1 || size < 2) return null;
        var buffer = new byte[size];
        fixed (byte* pointer = buffer)
        {
            if (CM_Get_DevNode_Registry_PropertyW(node, property, out _, pointer, ref size, 0) != 0) return null;
        }
        var text = Encoding.Unicode.GetString(buffer).TrimEnd('\0').Trim();
        return text.Length == 0 ? null : text;
    }

    private static Settings ReadSettings(string id)
    {
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{id}\Device Parameters\Interrupt Management");
            using var msi = root?.OpenSubKey("MessageSignaledInterruptProperties");
            using var policy = root?.OpenSubKey("Affinity Policy");
            return new Settings(Dword(msi, "MSISupported") is { } supported ? supported != 0 : null,
                Dword(msi, "MessageNumberLimit"),
                Dword(policy, "DevicePolicy") switch
                {
                    0 => "MachineDefault", 1 => "AllCloseProcessors", 2 => "OneCloseProcessor", 3 => "AllProcessorsInMachine",
                    4 => "SpecifiedProcessors", 5 => "SpreadMessagesAcrossAllProcessors", _ => null,
                },
                Dword(policy, "DevicePriority") switch { 0 => "undefined", 1 => "low", 2 => "normal", 3 => "high", _ => null },
                AffinityMask(policy?.GetValue("AssignmentSetOverride")));
        }
        catch (Exception exception) when (RegistryUnavailable(exception)) { return default; }
    }

    private static int? Dword(RegistryKey? key, string name) => key?.GetValue(name) is int value ? value : null;

    internal static ulong? AffinityMask(object? value)
    {
        if (value is not byte[] { Length: > 0 and <= 8 } bytes) return null;
        ulong mask = 0;
        for (var index = 0; index < bytes.Length; index++) mask |= (ulong)bytes[index] << (index * 8);
        return mask;
    }

    private static bool RegistryUnavailable(Exception exception) => exception is SecurityException or UnauthorizedAccessException or IOException or ArgumentException;

    private readonly record struct Settings(bool? MsiSupported, int? MessageLimit, string? Policy, string? Priority, ulong? Affinity);

    // IRQ_DES_64 uses a DWORD Flags in the legacy API layout (CM_RESDES_WIDTH_64 = 2).
    // Its flag 0x2 means edge-triggered, NOT CM_RESOURCE_INTERRUPT_MESSAGE from CM_PARTIAL_RESOURCE_DESCRIPTOR.
    [StructLayout(LayoutKind.Sequential)]
    private struct IrqDescriptor
    {
        public uint Count;
        public uint Type;
        public uint Flags;
        public uint AllocatedNumber;
        public ulong Affinity;
    }

    [LibraryImport("cfgmgr32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint CM_Get_Device_ID_List_SizeW(out uint length, string? filter, uint flags);
    [LibraryImport("cfgmgr32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint CM_Get_Device_ID_ListW(string? filter, char* buffer, uint length, uint flags);
    [LibraryImport("cfgmgr32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint CM_Locate_DevNodeW(out uint node, string id, uint flags);
    [LibraryImport("cfgmgr32.dll")]
    private static partial uint CM_Get_DevNode_Registry_PropertyW(uint node, uint property, out uint type, byte* buffer, ref uint size, uint flags);
    [LibraryImport("cfgmgr32.dll")]
    private static partial uint CM_Get_First_Log_Conf(out nuint configuration, uint node, uint flags);
    [LibraryImport("cfgmgr32.dll")]
    private static partial uint CM_Get_Next_Res_Des(out nuint descriptor, nuint previous, uint type, out uint resourceType, uint flags);
    [LibraryImport("cfgmgr32.dll")]
    private static partial uint CM_Get_Res_Des_Data_Size(out uint size, nuint descriptor, uint flags);
    [LibraryImport("cfgmgr32.dll")]
    private static partial uint CM_Get_Res_Des_Data(nuint descriptor, byte* buffer, uint size, uint flags);
    [LibraryImport("cfgmgr32.dll")]
    private static partial uint CM_Free_Res_Des_Handle(nuint descriptor);
    [LibraryImport("cfgmgr32.dll")]
    private static partial uint CM_Free_Log_Conf_Handle(nuint configuration);
}


