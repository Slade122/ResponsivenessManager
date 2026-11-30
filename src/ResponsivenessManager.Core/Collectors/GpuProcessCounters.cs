using System.Runtime.InteropServices;
using System.Diagnostics;
using ResponsivenessManager.Core.Hardware;

namespace ResponsivenessManager.Core.Collectors;

public sealed record GpuProcessMemory(ulong? AdapterLuid, string AdapterName, long? DedicatedBytes)
{
    public int? DisplayIndex { get; init; }
}
public sealed record GpuProcessEngine(ulong? AdapterLuid, string AdapterName, string Engine, double? Percent);

public readonly record struct GpuProcessUsage(
    double EnginePercent,
    string? Engine,
    long DedicatedBytes,
    bool EngineAvailable = false,
    bool DedicatedMemoryAvailable = false)
{
    public int? AdapterIndex { get; init; }
    public ulong? AdapterLuid { get; init; }
    public IReadOnlyList<GpuProcessMemory> MemoryAllocations { get; init; } = [];
    public IReadOnlyDictionary<ulong, double?>? AdapterEnginePeaks { get; init; }

    public void Deconstruct(out double enginePercent, out string? engine, out long dedicatedBytes)
    {
        enginePercent = EnginePercent;
        engine = Engine;
        dedicatedBytes = DedicatedBytes;
    }
}

/// <summary>
/// Per-process GPU engine utilisation and dedicated VRAM from the built-in "GPU Engine" and "GPU Process Memory"
/// performance counters (WDDM). GPU % is the busiest engine for that process, which is how Task Manager reports it.
/// </summary>
public sealed unsafe partial class GpuProcessCounters : IDisposable
{
    private const uint FormatDouble = 0x00000200;
    private const uint FormatLarge = 0x00000400;
    private const uint FormatNoCap100 = 0x00008000;
    private const uint PdhMoreData = 0x800007D2;

    private nint query;
    private nint engineCounter;
    private nint memoryCounter;
    private nint adapterDedicatedCounter;
    private nint adapterSharedCounter;
    private byte[] scratch = new byte[256 * 1024];
    private readonly IReadOnlyList<WindowsGpuAdapter> adapters;
    private readonly Dictionary<ulong, int> adapterIndices;
    private readonly HashSet<ulong> softwareAdapters;
    private readonly GpuSensorMonitor? sensors;
    private readonly WindowsGpuSensors? nativeSensors;
    private readonly DxCoreGpuTelemetry? nativeTelemetry;
    public IReadOnlyList<WindowsGpuSample> AdapterSamples { get; private set; } = [];

    public bool Available { get; }

    public GpuProcessCounters() : this(false) { }

    internal GpuProcessCounters(bool enginesOnly)
    {
        if (!enginesOnly)
        {
            sensors = new GpuSensorMonitor();
            nativeSensors = new WindowsGpuSensors();
            nativeTelemetry = new DxCoreGpuTelemetry();
        }
        var detected = WindowsGpuAdapters.Read();
        softwareAdapters = detected.Where(adapter => adapter.IsSoftware).Select(adapter => adapter.Luid).ToHashSet();
        adapters = detected.Where(adapter => !adapter.IsSoftware).ToArray();
        adapterIndices = adapters.Select((adapter, index) => (adapter.Luid, index))
            .ToDictionary(item => item.Luid, item => item.index);
        if (PdhOpenQueryW(null, 0, out query) != 0)
        {
            return;
        }

        var engine = PdhAddEnglishCounterW(query, @"\GPU Engine(*)\Utilization Percentage", 0, out engineCounter);
        var memory = enginesOnly ? 1u : PdhAddEnglishCounterW(query, @"\GPU Process Memory(*)\Dedicated Usage", 0, out memoryCounter);
        Available = engine == 0 || memory == 0;
        if (engine != 0)
        {
            engineCounter = 0;
        }

        if (memory != 0)
        {
            memoryCounter = 0;
        }

        if (!enginesOnly)
        {
            AddAdapterCounter(@"\GPU Adapter Memory(*)\Dedicated Usage", out adapterDedicatedCounter);
            AddAdapterCounter(@"\GPU Adapter Memory(*)\Shared Usage", out adapterSharedCounter);
        }
        PdhCollectQueryData(query);
    }

    private void AddAdapterCounter(string path, out nint counter)
    {
        var status = PdhAddEnglishCounterW(query, path, 0, out counter);
        if (status == 0) return;
        counter = 0;
        Trace.WriteLine($"GPU adapter counter unavailable ({path}): 0x{status:X8}");
    }

    public Dictionary<int, GpuProcessUsage> Sample()
    {
        var result = new Dictionary<int, GpuProcessUsage>();
        AdapterSamples = adapters.Select(adapter => new WindowsGpuSample(adapter, null,
            new Dictionary<string, double?>(), null, null)).ToArray();
        if (query == 0 || PdhCollectQueryData(query) != 0)
        {
            AdapterSamples = AddSensors(AdapterSamples);
            return result;
        }

        var engines = new Dictionary<ulong, Dictionary<string, double?>>();
        if (engineCounter != 0)
        {
            var unavailablePids = new HashSet<int>();
            var processAdapterEngines = new Dictionary<int, Dictionary<ulong, double?>>();
            ReadArray(engineCounter, FormatDouble | FormatNoCap100, (name, value) =>
            {
                var valid = value.Status is 0 or 1 && double.IsFinite(value.Double) && value.Double >= 0;
                var luid = WindowsGpuAdapters.ParseLuid(name);
                if (luid is { } softwareLuid && softwareAdapters.Contains(softwareLuid)) return;
                if (luid is { } adapterLuid && EngineKey(name) is { } engineKey)
                {
                    if (!engines.TryGetValue(adapterLuid, out var adapterEngines))
                        engines.Add(adapterLuid, adapterEngines = []);
                    AccumulateAdapterEngine(adapterEngines, engineKey, valid ? value.Double : null);
                }
                if (ParsePid(name) is not { } pid)
                {
                    return;
                }

                var current = result.GetValueOrDefault(pid);
                if (luid is { } processAdapter)
                {
                    if (!processAdapterEngines.TryGetValue(pid, out var peaks))
                    {
                        processAdapterEngines.Add(pid, peaks = []);
                        current = current with { AdapterEnginePeaks = peaks };
                    }
                    AccumulateProcessAdapterEngine(peaks, processAdapter, valid ? value.Double : null);
                }
                if (!valid)
                {
                    unavailablePids.Add(pid);
                    result[pid] = current with { EngineAvailable = false };
                    return;
                }

                var accumulated = AccumulateEngine(current, value.Double, EngineType(name), PhysicalIndex(name));
                if (value.Double > current.EnginePercent) accumulated = accumulated with { AdapterLuid = luid };
                result[pid] = unavailablePids.Contains(pid) ? accumulated with { EngineAvailable = false } : accumulated;
            });
        }

        if (memoryCounter != 0)
        {
            var unavailablePids = new HashSet<int>();
            ReadArray(memoryCounter, FormatLarge, (name, value) =>
            {
                if (ParsePid(name) is not { } pid)
                {
                    return;
                }

                var current = result.GetValueOrDefault(pid);
                var luid = WindowsGpuAdapters.ParseLuid(name);
                if (luid is { } softwareLuid && softwareAdapters.Contains(softwareLuid)) return;
                int? displayIndex = luid is { } knownLuid && adapterIndices.TryGetValue(knownLuid, out var index) ? index : null;
                var memoryAdapter = displayIndex is { } knownIndex ? adapters[knownIndex] : null;
                current = AccumulateMemoryAllocation(current, memoryAdapter?.Luid, memoryAdapter?.Name ?? "Unidentified GPU",
                    value.Status is 0 or 1 && value.Large >= 0 ? value.Large : null, displayIndex);
                if (value.Status is 0 or 1 && value.Large >= 0)
                {
                    var accumulated = AccumulateDedicatedMemory(current, value.Large);
                    result[pid] = unavailablePids.Contains(pid) ? accumulated with { DedicatedMemoryAvailable = false } : accumulated;
                }
                else
                {
                    unavailablePids.Add(pid);
                    result[pid] = current with { DedicatedMemoryAvailable = false };
                }
            });
        }

        var dedicated = ReadAdapterMemory(adapterDedicatedCounter);
        var shared = ReadAdapterMemory(adapterSharedCounter);
        AdapterSamples = AddSensors(adapters.Select(adapter =>
        {
            var values = engines.GetValueOrDefault(adapter.Luid) ?? [];
            var load = ResourceMonitor.ObservedAggregate.Max(values.Values);
            return new WindowsGpuSample(adapter, load, values, dedicated.GetValueOrDefault(adapter.Luid),
                shared.GetValueOrDefault(adapter.Luid));
        }).ToArray());
        return result;
    }

    private IReadOnlyList<WindowsGpuSample> AddSensors(IReadOnlyList<WindowsGpuSample> samples)
    {
        var native = nativeTelemetry?.Sample(samples) ?? samples;
        return sensors is null ? native : sensors.Sample(nativeSensors!.Sample(native));
    }

    internal static void AccumulateAdapterEngine(Dictionary<string, double?> engines, string key, double? value)
    {
        if (!engines.TryGetValue(key, out var previous)) engines[key] = value is { } measured ? Math.Min(100, measured) : null;
        else engines[key] = previous is { } before && value is { } next ? Math.Min(100, before + next) : null;
    }

    internal static void AccumulateProcessAdapterEngine(Dictionary<ulong, double?> peaks, ulong adapter, double? value)
    {
        peaks[adapter] = peaks.TryGetValue(adapter, out var previous)
            ? previous is { } before && value is { } next ? Math.Max(before, next) : null
            : value;
    }

    private static string? EngineKey(ReadOnlySpan<char> name)
    {
        var index = name.IndexOf("phys_");
        if (index < 0) index = name.IndexOf("eng_");
        return index < 0 ? null : name[index..].ToString();
    }

    private Dictionary<ulong, long?> ReadAdapterMemory(nint counter)
    {
        var values = new Dictionary<ulong, long?>();
        if (counter == 0) return values;
        ReadArray(counter, FormatLarge, (name, value) =>
        {
            if (WindowsGpuAdapters.ParseLuid(name) is not { } luid) return;
            long? bytes = value.Status is 0 or 1 && value.Large >= 0 ? value.Large : null;
            if (!values.TryGetValue(luid, out var previous)) values[luid] = bytes;
            else values[luid] = previous is { } before && bytes is { } next && next <= long.MaxValue - before ? before + next : null;
        });
        return values;
    }

    internal static GpuProcessUsage AccumulateEngine(GpuProcessUsage current, double percentage, string? engine, int? adapterIndex = null) =>
        current with
        {
            EnginePercent = Math.Max(current.EnginePercent, percentage),
            Engine = percentage > current.EnginePercent ? engine : current.Engine,
            AdapterIndex = percentage > current.EnginePercent ? adapterIndex : current.AdapterIndex,
            EngineAvailable = true,
        };

    internal static GpuProcessUsage AccumulateDedicatedMemory(GpuProcessUsage current, long bytes) =>
        current with
        {
            DedicatedBytes = bytes > long.MaxValue - current.DedicatedBytes ? long.MaxValue : current.DedicatedBytes + bytes,
            DedicatedMemoryAvailable = true,
        };

    internal static GpuProcessUsage AccumulateMemoryAllocation(GpuProcessUsage current, ulong? luid, string name, long? bytes,
        int? displayIndex = null)
    {
        var previous = current.MemoryAllocations ?? [];
        var index = -1;
        for (var candidate = 0; candidate < previous.Count; candidate++)
            if (previous[candidate].AdapterLuid == luid) { index = candidate; break; }
        var allocations = new GpuProcessMemory[previous.Count + (index < 0 ? 1 : 0)];
        for (var candidate = 0; candidate < previous.Count; candidate++) allocations[candidate] = previous[candidate];
        if (index >= 0)
        {
            bytes = previous[index].DedicatedBytes is { } before && bytes is { } next &&
                next <= long.MaxValue - before ? before + next : null;
        }
        else index = previous.Count;
        allocations[index] = new(luid, name, bytes) { DisplayIndex = displayIndex };
        return current with { MemoryAllocations = allocations };
    }

    public IReadOnlyList<GpuProcessEngine> ReadProcessEngines(int processId)
    {
        if (processId <= 0) throw new ArgumentOutOfRangeException(nameof(processId));
        if (query == 0 || engineCounter == 0) throw new InvalidOperationException("GPU engine counters are unavailable.");
        var status = PdhCollectQueryData(query);
        if (status != 0) throw new InvalidOperationException($"GPU counter collection failed (PDH 0x{status:X8}).");
        var engines = new Dictionary<(ulong? Luid, string Engine), double?>();
        if (!ReadArray(engineCounter, FormatDouble | FormatNoCap100, (name, value) =>
        {
            if (ParsePid(name) != processId) return;
            var luid = WindowsGpuAdapters.ParseLuid(name);
            if (luid is { } known && softwareAdapters.Contains(known)) return;
            var engine = EngineKey(name);
            if (engine is null) return;
            var valid = value.Status is 0 or 1 && double.IsFinite(value.Double) && value.Double >= 0;
            var key = (luid, engine);
            var measured = valid ? Math.Min(100, value.Double) : (double?)null;
            if (!engines.TryGetValue(key, out var previous)) engines[key] = measured;
            else engines[key] = previous is { } before && measured is { } next ? Math.Min(100, before + next) : null;
        })) throw new InvalidOperationException("GPU engine counter instances could not be read.");
        return engines.Select(pair => new GpuProcessEngine(pair.Key.Luid,
            adapters.FirstOrDefault(adapter => adapter.Luid == pair.Key.Luid)?.Name ?? "Unidentified GPU",
            pair.Key.Engine, pair.Value)).ToArray();
    }

    private bool ReadArray(nint counter, uint format, Action<ReadOnlySpan<char>, CounterValue> visit)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var size = (uint)scratch.Length;
            uint status;
            uint count;
            fixed (byte* buffer = scratch)
            {
                status = PdhGetFormattedCounterArrayW(counter, format, ref size, out count, buffer);
                if (status == 0)
                {
                    var items = (CounterItem*)buffer;
                    for (var index = 0; index < count; index++)
                    {
                        visit(new ReadOnlySpan<char>(items[index].Name, StringLength(items[index].Name)), items[index].Value);
                    }

                    return true;
                }
            }

            if (status != PdhMoreData)
            {
                return false;
            }
            scratch = new byte[Math.Max(size, (uint)scratch.Length * 2)];
        }
        return false;
    }

    private static int StringLength(char* text)
    {
        var length = 0;
        while (text[length] != '\0')
        {
            length++;
        }

        return length;
    }

    /// <summary>Instance names look like "pid_1234_luid_0x0_0xD1F3_phys_0_eng_0_engtype_3D".</summary>
    internal static int? ParsePid(ReadOnlySpan<char> name)
    {
        if (!name.StartsWith("pid_"))
        {
            return null;
        }

        var digits = name[4..];
        var end = digits.IndexOf('_');
        return int.TryParse(end < 0 ? digits : digits[..end], out var pid) && pid > 0 ? pid : null;
    }

    internal static string? EngineType(ReadOnlySpan<char> name)
    {
        var index = name.LastIndexOf("engtype_");
        return index < 0 ? null : name[(index + 8)..].ToString();
    }

    internal static int? PhysicalIndex(ReadOnlySpan<char> name)
    {
        var index = name.LastIndexOf("phys_");
        if (index < 0) return null;
        var value = name[(index + 5)..];
        var end = value.IndexOf('_');
        return int.TryParse(end < 0 ? value : value[..end], out var physicalIndex) && physicalIndex >= 0
            ? physicalIndex
            : null;
    }

    public void Dispose()
    {
        nativeTelemetry?.Dispose();
        sensors?.Dispose();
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

        public readonly uint Status => Value.Status;
    }

    [LibraryImport("pdh.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint PdhOpenQueryW(string? dataSource, nint userData, out nint query);

    [LibraryImport("pdh.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint PdhAddEnglishCounterW(nint query, string path, nint userData, out nint counter);

    [LibraryImport("pdh.dll")]
    private static partial uint PdhCollectQueryData(nint query);

    [LibraryImport("pdh.dll")]
    private static partial uint PdhGetFormattedCounterArrayW(nint counter, uint format, ref uint bufferSize, out uint itemCount, byte* buffer);

    [LibraryImport("pdh.dll")]
    private static partial uint PdhCloseQuery(nint query);
}
