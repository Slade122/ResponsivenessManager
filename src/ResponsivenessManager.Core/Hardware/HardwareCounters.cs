using System.Management;
using System.Runtime.InteropServices;

namespace ResponsivenessManager.Core.Hardware;

/// <summary>Missing or invalid PDH measurements are NaN, not measured zeroes.</summary>
public sealed record DiskCounters(double ActivePercent, double ReadLatencyMs, double WriteLatencyMs, double ReadBytesPerSecond,
    double WriteBytesPerSecond, double QueueLength, string Volumes)
{
    public double? ReadOperationsPerSecond { get; init; }
    public double? WriteOperationsPerSecond { get; init; }
    public double? MeasuredReadLatencyMs => MeasuredLatency(ReadOperationsPerSecond, ReadLatencyMs);
    public double? MeasuredWriteLatencyMs => MeasuredLatency(WriteOperationsPerSecond, WriteLatencyMs);

    private static double? MeasuredLatency(double? operations, double latency) =>
        operations is > 0 && double.IsFinite(operations.Value) && double.IsFinite(latency) && latency >= 0 ? latency : null;
}

/// <summary>Missing or invalid PDH measurements are NaN; unavailable bandwidth is null.</summary>
public sealed record AdapterCounters(double ReceiveBytesPerSecond, double SendBytesPerSecond, double? BandwidthBitsPerSecond,
    double ReceiveErrors, double SendErrors, double ReceiveDiscards);

/// <summary>MaximumTemperatureCelsius is the provider's maximum temperature for normal operation.</summary>
public sealed record DiskReliability(double? TemperatureCelsius, double? MaximumTemperatureCelsius, double? WearPercent,
    double? ReadErrorsUncorrected, double? WriteErrorsUncorrected, double? PowerOnHours);

/// <summary>One sample of per-device counters; error counts are totals since boot.</summary>
public sealed record HardwareCounterSample(
    IReadOnlyDictionary<int, DiskCounters> Disks,
    IReadOnlyDictionary<string, AdapterCounters> Adapters,
    IReadOnlyDictionary<int, DiskReliability> Reliability,
    IReadOnlyDictionary<string, PcieLink> Links)
{
    public double? PagesInputPerSecond { get; init; }
    public StorageInventorySample Storage { get; init; } = StorageInventorySample.Empty;
    public WindowsNetworkSample Network { get; init; } = WindowsNetworkSample.Empty;
    public IReadOnlyDictionary<string, double> EnergyMeterMilliwatts { get; init; } = new Dictionary<string, double>();
    public static readonly HardwareCounterSample Empty = new(new Dictionary<int, DiskCounters>(), new Dictionary<string, AdapterCounters>(),
        new Dictionary<int, DiskReliability>(), new Dictionary<string, PcieLink>());
}

/// <summary>
/// PDH physical-disk and network-interface counters plus storage reliability (refreshed every minute: it is a
/// WMI query) and live PCIe link state. Keep one instance; rate counters need consecutive collections.
/// </summary>
public sealed unsafe partial class HardwareCounters : IDisposable
{
    private const uint FormatDouble = 0x200 | 0x8000;
    private const uint PdhMoreData = 0x800007D2;
    private static readonly TimeSpan ReliabilityInterval = TimeSpan.FromMinutes(1);
    private readonly Dictionary<string, nint> counters = [];
    private nint query;
    private DateTime reliabilityAt = DateTime.MinValue;
    private IReadOnlyDictionary<int, DiskReliability> reliability = new Dictionary<int, DiskReliability>();

    public HardwareCounters(bool collectPerformance = true)
    {
        if (!collectPerformance) return;
        if (PdhOpenQueryW(null, 0, out query) != 0)
        {
            query = 0;
            return;
        }

        foreach (var path in new[]
        {
            @"\PhysicalDisk(*)\% Idle Time",
            @"\PhysicalDisk(*)\Avg. Disk sec/Read",
            @"\PhysicalDisk(*)\Avg. Disk sec/Write",
            @"\PhysicalDisk(*)\Disk Read Bytes/sec",
            @"\PhysicalDisk(*)\Disk Write Bytes/sec",
            @"\PhysicalDisk(*)\Disk Reads/sec",
            @"\PhysicalDisk(*)\Disk Writes/sec",
            @"\PhysicalDisk(*)\Current Disk Queue Length",
            @"\Network Interface(*)\Bytes Received/sec",
            @"\Network Interface(*)\Bytes Sent/sec",
            @"\Network Interface(*)\Current Bandwidth",
            @"\Network Interface(*)\Packets Received Errors",
            @"\Network Interface(*)\Packets Outbound Errors",
            @"\Network Interface(*)\Packets Received Discarded",
            @"\Memory\Pages Input/sec",
            @"\Energy Meter(*)\Power",
        })
        {
            if (PdhAddEnglishCounterW(query, path, 0, out var counter) == 0)
            {
                counters[path] = counter;
            }
        }

        PdhCollectQueryData(query);
    }

    public HardwareCounterSample Sample(IEnumerable<string> linkDevices, bool includeReliability = true)
    {
        var disks = new Dictionary<int, DiskCounters>();
        var adapters = new Dictionary<string, AdapterCounters>(StringComparer.OrdinalIgnoreCase);
        var collected = query != 0 && PdhCollectQueryData(query) == 0;
        if (collected)
        {
            var idle = Array(@"\PhysicalDisk(*)\% Idle Time");
            var read = Array(@"\PhysicalDisk(*)\Avg. Disk sec/Read");
            var write = Array(@"\PhysicalDisk(*)\Avg. Disk sec/Write");
            var readBytes = Array(@"\PhysicalDisk(*)\Disk Read Bytes/sec");
            var writeBytes = Array(@"\PhysicalDisk(*)\Disk Write Bytes/sec");
            var queue = Array(@"\PhysicalDisk(*)\Current Disk Queue Length");
            var readOperations = Array(@"\PhysicalDisk(*)\Disk Reads/sec");
            var writeOperations = Array(@"\PhysicalDisk(*)\Disk Writes/sec");
            foreach (var instance in idle.Keys.Concat(read.Keys).Concat(write.Keys).Concat(readBytes.Keys).Concat(writeBytes.Keys)
                         .Concat(queue.Keys).Concat(readOperations.Keys).Concat(writeOperations.Keys).Distinct(StringComparer.Ordinal))
            {
                var space = instance.IndexOf(' ');
                if (!int.TryParse(space < 0 ? instance : instance[..space], out var number))
                {
                    continue;
                }

                var idlePercent = Reading(idle, instance);
                disks[number] = new DiskCounters(double.IsFinite(idlePercent) ? Math.Clamp(100 - idlePercent, 0, 100) : double.NaN,
                    Reading(readOperations, instance) == 0 ? double.NaN : Reading(read, instance) * 1000,
                    Reading(writeOperations, instance) == 0 ? double.NaN : Reading(write, instance) * 1000,
                    Reading(readBytes, instance), Reading(writeBytes, instance),
                    Reading(queue, instance), space < 0 ? "" : instance[(space + 1)..])
                {
                    ReadOperationsPerSecond = ValidOperations(Reading(readOperations, instance)),
                    WriteOperationsPerSecond = ValidOperations(Reading(writeOperations, instance)),
                };
            }

            var received = Array(@"\Network Interface(*)\Bytes Received/sec");
            var sent = Array(@"\Network Interface(*)\Bytes Sent/sec");
            var bandwidth = Array(@"\Network Interface(*)\Current Bandwidth");
            var receiveErrors = Array(@"\Network Interface(*)\Packets Received Errors");
            var sendErrors = Array(@"\Network Interface(*)\Packets Outbound Errors");
            var discards = Array(@"\Network Interface(*)\Packets Received Discarded");
            foreach (var (instance, bytes) in received)
            {
                adapters[instance] = new AdapterCounters(bytes, Reading(sent, instance),
                    bandwidth.TryGetValue(instance, out var bits) && bits > 0 ? bits : null,
                    Reading(receiveErrors, instance), Reading(sendErrors, instance), Reading(discards, instance));
            }
        }

        if (includeReliability && DateTime.UtcNow - reliabilityAt >= ReliabilityInterval)
        {
            reliabilityAt = DateTime.UtcNow;
            reliability = ReadReliability();
        }

        var links = new Dictionary<string, PcieLink>(StringComparer.OrdinalIgnoreCase);
        foreach (var device in linkDevices)
        {
            if (DeviceReader.ReadLink(device) is { } link)
            {
                links[device] = link;
            }
        }

        double? pageIns = null;
        if (collected && counters.TryGetValue(@"\Memory\Pages Input/sec", out var pageCounter) &&
            PdhGetFormattedCounterValue(pageCounter, FormatDouble, out _, out var pageValue) == 0 &&
            pageValue.Status is 0 or 1 && double.IsFinite(pageValue.Double) && pageValue.Double >= 0)
            pageIns = pageValue.Double;
        return new HardwareCounterSample(disks, adapters, reliability, links)
        {
            PagesInputPerSecond = pageIns,
            EnergyMeterMilliwatts = collected ? Array(@"\Energy Meter(*)\Power") : new Dictionary<string, double>(),
        };
    }

    /// <summary>PDH instance name for an adapter description: PDH replaces characters that are reserved in counter paths.</summary>
    public static string InstanceName(string adapter) =>
        adapter.Replace('(', '[').Replace(')', ']').Replace('#', '_').Replace('/', '_').Replace('\\', '_');

    internal static double Reading(IReadOnlyDictionary<string, double> values, string instance) =>
        values.TryGetValue(instance, out var value) && double.IsFinite(value) && value >= 0 ? value : double.NaN;

    private static double? ValidOperations(double value) => double.IsFinite(value) && value >= 0 ? value : null;

    private static Dictionary<int, DiskReliability> ReadReliability()
    {
        var result = new Dictionary<int, DiskReliability>();
        try
        {
            // Enumerating MSFT_StorageReliabilityCounter directly returns nothing; it is only reachable through each disk.
            using var searcher = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT * FROM MSFT_PhysicalDisk");
            using var disks = searcher.Get();
            foreach (var disk in disks.Cast<ManagementObject>())
                using (disk)
                {
                    if (!int.TryParse(disk["DeviceId"] as string, out var number))
                    {
                        continue;
                    }

                    using var related = disk.GetRelated("MSFT_StorageReliabilityCounter");
                    foreach (var row in related)
                        using (row)
                        {
                            static double? Value(object? value) => value is null ? null : Convert.ToDouble(value);
                            var temperature = Value(row["Temperature"]);
                            result[number] = new DiskReliability(temperature is > 0 ? temperature : null, Value(row["TemperatureMax"]) is > 0 and var maximum ? maximum : null,
                                Value(row["Wear"]), Value(row["ReadErrorsUncorrected"]), Value(row["WriteErrorsUncorrected"]), Value(row["PowerOnHours"]));
                            break;
                        }
                }
        }
        catch (Exception exception) when (exception is ManagementException or COMException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.WriteLine($"Storage reliability unavailable: {exception.Message}");
        }

        return result;
    }

    private Dictionary<string, double> Array(string path)
    {
        var values = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (!counters.TryGetValue(path, out var counter))
        {
            return values;
        }

        uint size = 0;
        if (PdhGetFormattedCounterArrayW(counter, FormatDouble, ref size, out _, null) != PdhMoreData || size == 0)
        {
            return values;
        }

        var buffer = NativeMemory.Alloc(size);
        try
        {
            if (PdhGetFormattedCounterArrayW(counter, FormatDouble, ref size, out var count, buffer) != 0)
            {
                return values;
            }

            var item = (CounterItem*)buffer;
            for (var index = 0; index < count; index++)
            {
                if (item[index].Value.Status is 0 or 1 && double.IsFinite(item[index].Value.Double) && item[index].Value.Double >= 0)
                {
                    var name = new string(item[index].Name);
                    values[name] = values.GetValueOrDefault(name) + item[index].Value.Double;
                }
            }
        }
        finally
        {
            NativeMemory.Free(buffer);
        }

        return values;
    }

    public void Dispose()
    {
        if (query != 0)
        {
            PdhCloseQuery(query);
            query = 0;
        }
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct CounterValue
    {
        [FieldOffset(0)] public uint Status;
        [FieldOffset(8)] public double Double;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CounterItem
    {
        public char* Name;
        public CounterValue Value;
    }

    [LibraryImport("pdh.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint PdhOpenQueryW(string? dataSource, nint userData, out nint query);

    [LibraryImport("pdh.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint PdhAddEnglishCounterW(nint query, string path, nint userData, out nint counter);

    [LibraryImport("pdh.dll")]
    private static partial uint PdhCollectQueryData(nint query);

    [LibraryImport("pdh.dll")]
    private static partial uint PdhGetFormattedCounterValue(nint counter, uint format, out uint type, out CounterValue value);

    [LibraryImport("pdh.dll")]
    private static partial uint PdhGetFormattedCounterArrayW(nint counter, uint format, ref uint bufferSize, out uint itemCount, void* items);

    [LibraryImport("pdh.dll")]
    private static partial uint PdhCloseQuery(nint query);
}
