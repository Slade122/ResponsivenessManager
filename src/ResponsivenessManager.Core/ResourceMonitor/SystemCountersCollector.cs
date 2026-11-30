using System.Runtime.InteropServices;

namespace ResponsivenessManager.Core.ResourceMonitor;

/// <summary>
/// PDH counters behind Resource Monitor's memory bar, storage table and network utilisation.
/// Rate counters need two collections, so keep one instance alive while the tab is visible.
/// </summary>
public sealed unsafe partial class SystemCountersCollector : IDisposable
{
    private const uint FormatDouble = 0x200 | 0x8000;
    private const uint FormatLarge = 0x400;
    private const uint PdhMoreData = 0x800007D2;
    private readonly HashSet<string> errors = [];
    private readonly HashSet<string> sampleErrors = [];
    private readonly Dictionary<string, nint> counters = [];
    private nint query;
    private readonly bool collectStorage;
    private readonly bool collectNetwork;

    public SystemCountersCollector(bool collectStorage = true, bool collectNetwork = true)
    {
        this.collectStorage = collectStorage;
        this.collectNetwork = collectNetwork;
        var status = PdhOpenQueryW(null, 0, out query);
        if (status != 0)
        {
            errors.Add($"PDH unavailable (0x{status:X8}).");
            query = 0;
            return;
        }

        foreach (var path in new[]
        {
            @"\Memory\Modified Page List Bytes",
            @"\Memory\Standby Cache Core Bytes",
            @"\Memory\Standby Cache Normal Priority Bytes",
            @"\Memory\Standby Cache Reserve Bytes",
            @"\Memory\Free & Zero Page List Bytes",
            @"\Memory\Page Faults/sec",
            @"\LogicalDisk(*)\% Idle Time",
            @"\LogicalDisk(*)\Avg. Disk Queue Length",
            @"\PhysicalDisk(*)\% Idle Time",
            @"\Network Interface(*)\Bytes Total/sec",
            @"\Network Interface(*)\Current Bandwidth",
            @"\Processor Information(_Total)\% Processor Performance",
        })
        {
            if (!collectStorage && (path.StartsWith(@"\LogicalDisk", StringComparison.Ordinal) || path.StartsWith(@"\PhysicalDisk", StringComparison.Ordinal)))
                continue;
            if (!collectNetwork && path.StartsWith(@"\Network Interface", StringComparison.Ordinal))
                continue;
            status = PdhAddEnglishCounterW(query, path, 0, out var counter);
            if (status == 0)
            {
                counters[path] = counter;
            }
            else
            {
                errors.Add($"{path} not exposed (0x{status:X8}).");
            }
        }

        PdhCollectQueryData(query);
    }

    public SystemCounters Sample()
    {
        sampleErrors.Clear();
        if (query == 0)
        {
            return new(null, [], [], null, string.Join(" ", errors));
        }
        var status = PdhCollectQueryData(query);
        if (status != 0)
            return new(null, [], [], null, $"PDH collection failed (0x{status:X8}).");

        var memory = ReadMemory();
        var logicalIdle = Array(@"\LogicalDisk(*)\% Idle Time");
        var logicalQueue = Array(@"\LogicalDisk(*)\Avg. Disk Queue Length");
        var physicalNames = Array(@"\PhysicalDisk(*)\% Idle Time").Keys.Where(name => name != "_Total").ToList();
        var storage = new List<StorageRow>();
        foreach (var drive in collectStorage ? DriveInfo.GetDrives() : [])
        {
            var letter = drive.Name.TrimEnd('\\');
            long? free = null, total = null;
            try
            {
                if (drive.IsReady)
                {
                    free = drive.AvailableFreeSpace;
                    total = drive.TotalSize;
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            double? active = logicalIdle.TryGetValue(letter, out var idle) ? Math.Clamp(100 - idle, 0, 100) : null;
            double? queue = logicalQueue.TryGetValue(letter, out var length) ? length : null;
            if (active is null && total is null)
            {
                continue;
            }

            var physical = physicalNames.FirstOrDefault(name => name.Split(' ').Skip(1).Contains(letter, StringComparer.OrdinalIgnoreCase)) ?? "";
            storage.Add(new StorageRow(letter, physical, active, free, total, queue));
        }

        var traffic = Array(@"\Network Interface(*)\Bytes Total/sec");
        var bandwidth = Array(@"\Network Interface(*)\Current Bandwidth");
        var adapters = (collectNetwork ? traffic : []).Select(pair => new AdapterRow(pair.Key, pair.Value,
                bandwidth.TryGetValue(pair.Key, out var bits) && bits > 0 ? Math.Clamp(pair.Value * 8 / bits * 100, 0, 100) : null))
            .OrderByDescending(adapter => adapter.BytesPerSecond).ToList();
        var frequency = Single(@"\Processor Information(_Total)\% Processor Performance");
        var pageFaults = Single(@"\Memory\Page Faults/sec");
        var allErrors = errors.Concat(sampleErrors).ToArray();
        return new(memory, storage, adapters, frequency, allErrors.Length == 0 ? null : string.Join(" ", allErrors))
        {
            PageFaultsPerSecond = pageFaults,
        };
    }

    public static SystemMemoryUsage? ReadMemoryUsage()
    {
        var status = new MemoryStatusEx { Length = (uint)sizeof(MemoryStatusEx) };
        if (!GlobalMemoryStatusEx(ref status))
        {
            System.Diagnostics.Trace.WriteLine("GlobalMemoryStatusEx: system memory usage unavailable.");
            return null;
        }
        var performance = new PerformanceInformation { Size = (uint)sizeof(PerformanceInformation) };
        if (!GetPerformanceInfo(ref performance, performance.Size))
        {
            System.Diagnostics.Trace.WriteLine("GetPerformanceInfo: system commit usage unavailable.");
            return new((long)status.TotalPhys, (long)status.AvailPhys, -1, 0);
        }
        return new((long)status.TotalPhys, (long)status.AvailPhys,
            checked((long)performance.CommitTotal * (long)performance.PageSize),
            checked((long)performance.CommitLimit * (long)performance.PageSize));
    }

    private MemoryComposition? ReadMemory()
    {
        var status = new MemoryStatusEx { Length = (uint)sizeof(MemoryStatusEx) };
        if (!GlobalMemoryStatusEx(ref status))
        {
            sampleErrors.Add("Physical memory status is unavailable.");
            return null;
        }

        var installed = GetPhysicallyInstalledSystemMemory(out var kilobytes) ? (long)kilobytes * 1024 : (long)status.TotalPhys;
        var modified = Large(@"\Memory\Modified Page List Bytes");
        var standby = Large(@"\Memory\Standby Cache Core Bytes") + Large(@"\Memory\Standby Cache Normal Priority Bytes") +
            Large(@"\Memory\Standby Cache Reserve Bytes");
        var free = Large(@"\Memory\Free & Zero Page List Bytes");
        var memory = MemoryComposition.From(installed, (long)status.TotalPhys, modified, standby, free,
            (long)(status.TotalPageFile - status.AvailPageFile), (long)status.TotalPageFile);
        if (memory is null)
            sampleErrors.Add("Memory composition is unavailable: component counters are missing or inconsistent.");
        return memory;
    }

    private long? Large(string path)
    {
        if (!counters.TryGetValue(path, out var counter))
        {
            return null;
        }

        var result = PdhGetFormattedCounterValue(counter, FormatLarge, out _, out var value);
        var reading = LargeValue(result, value.Status, value.Large);
        if (reading is null) sampleErrors.Add($"{path} has no valid sample.");
        return reading;
    }

    internal static long? LargeValue(uint result, uint status, long value) =>
        result == 0 && status is 0 or 1 && value >= 0 ? value : null;

    private double? Single(string path)
    {
        if (!counters.TryGetValue(path, out var counter))
        {
            return null;
        }

        var result = PdhGetFormattedCounterValue(counter, FormatDouble, out _, out var value);
        if (result == 0 && value.Status is 0 or 1 && double.IsFinite(value.Double) && value.Double >= 0)
            return value.Double;
        sampleErrors.Add($"{path} has no valid sample.");
        return null;
    }

    private Dictionary<string, double> Array(string path)
    {
        var values = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (!counters.TryGetValue(path, out var counter))
        {
            return values;
        }

        uint size = 0;
        var status = PdhGetFormattedCounterArrayW(counter, FormatDouble, ref size, out _, null);
        if (status != PdhMoreData || size == 0)
        {
            sampleErrors.Add($"{path} has no valid instances.");
            return values;
        }

        var buffer = NativeMemory.Alloc(size);
        try
        {
            status = PdhGetFormattedCounterArrayW(counter, FormatDouble, ref size, out var count, buffer);
            if (status != 0)
            {
                sampleErrors.Add($"{path} could not be read (0x{status:X8}).");
                return values;
            }

            var item = (CounterItem*)buffer;
            for (var index = 0; index < count; index++)
            {
                var name = new string(item[index].Name);
                if (item[index].Value.Status is 0 or 1 && double.IsFinite(item[index].Value.Double) && item[index].Value.Double >= 0)
                {
                    // Duplicate instance names (e.g. two identical adapters) are summed rather than dropped.
                    values[name] = values.GetValueOrDefault(name) + item[index].Value.Double;
                }
                else sampleErrors.Add($"{path}: {name} has no valid sample.");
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
        [FieldOffset(8)] public long Large;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CounterItem
    {
        public char* Name;
        public CounterValue Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PerformanceInformation
    {
        public uint Size;
        public nuint CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable, SystemCache,
            KernelTotal, KernelPaged, KernelNonpaged, PageSize;
        public uint HandleCount, ProcessCount, ThreadCount;
    }

    [LibraryImport("psapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetPerformanceInfo(ref PerformanceInformation information, uint size);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(ref MemoryStatusEx status);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetPhysicallyInstalledSystemMemory(out ulong kilobytes);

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
