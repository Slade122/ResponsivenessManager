using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace ResponsivenessManager.Core.Hardware;

internal sealed unsafe partial class WindowsGpuSensors
{
    private readonly Dictionary<ulong, (long Time, GpuSensorReading[] Sensors, string Status)> cache = [];
    // Engines whose node reports its own clock ceiling, per adapter; nodes without a clock or sharing one are not re-queried.
    private readonly Dictionary<ulong, (HashSet<string> Engines, string[] Clocked)> clockNodes = [];

    internal IReadOnlyList<WindowsGpuSample> Sample(IReadOnlyList<WindowsGpuSample> adapters)
    {
        var now = Environment.TickCount64;
        var result = new List<WindowsGpuSample>(adapters.Count);
        foreach (var adapter in adapters)
        {
            if (!cache.TryGetValue(adapter.Adapter.Luid, out var previous) || now - previous.Time >= 2000)
            {
                var (readings, status) = Read(adapter);
                if (previous.Status != status)
                    Trace.WriteLine($"Windows GPU sensors ({adapter.Adapter.Name}): {status}");
                previous = (now, readings, status);
                cache[adapter.Adapter.Luid] = previous;
            }
            result.Add(adapter with { Sensors = previous.Sensors, SensorStatus = previous.Status });
        }
        return result;
    }

    private (GpuSensorReading[], string) Read(WindowsGpuSample sample)
    {
        var open = new OpenAdapter { LuidLow = (uint)sample.Adapter.Luid, LuidHigh = (int)(sample.Adapter.Luid >> 32) };
        try
        {
            var status = D3DKMTOpenAdapterFromLuid(ref open);
            if (status != 0) return ([], $"D3DKMT adapter open unavailable (NTSTATUS 0x{status:X8}).");
            try
            {
                uint count = 0;
                status = Query(open.Handle, 30, &count, sizeof(uint));
                if (status != 0 || count != 1)
                    return ([], $"D3DKMT physical identity unavailable or linked ({count} adapters, NTSTATUS 0x{status:X8}); sensors withheld.");
                AdapterPerformance performance = default;
                status = Query(open.Handle, 62, &performance, sizeof(AdapterPerformance));
                AdapterCapabilities capabilities = default;
                var capsStatus = Query(open.Handle, 63, &capabilities, sizeof(AdapterCapabilities));
                var sensors = Project(status, performance, capsStatus == 0 ? capabilities : null).ToList();
                var invalidClocks = status == 0 && performance.MemoryFrequency > 0 &&
                    ClockMHz(performance.MemoryFrequency, performance.MaximumMemoryFrequency, performance.MaximumMemoryFrequencyOverclocked) is null ? 1 : 0;
                var luid = sample.Adapter.Luid;
                var discover = !clockNodes.TryGetValue(luid, out var known) || !known.Engines.SetEquals(sample.Engines.Keys);
                var ceilings = new List<(string Engine, ulong Maximum, ulong Overclocked)>();
                foreach (var engine in discover ? sample.Engines.Keys.OrderBy(NodeOrder).ToArray() : known.Clocked)
                {
                    if (ParseNode(engine) is not { Physical: 0 } node) continue;
                    var data = new NodePerformance { NodeOrdinal = node.Ordinal };
                    if (Query(open.Handle, 61, &data, sizeof(NodePerformance)) != 0) continue;
                    if (discover)
                    {
                        var (maximum, overclocked) = (data.MaximumFrequency, data.MaximumFrequencyOverclocked);
                        if (maximum == 0 && overclocked == 0) continue;
                        if (ceilings.Any(seen => seen.Maximum == maximum && seen.Overclocked == overclocked)) continue;
                        ceilings.Add((engine, maximum, overclocked));
                    }
                    if (ClockMHz(data.Frequency, data.MaximumFrequency, data.MaximumFrequencyOverclocked) is { } clock)
                        sensors.Add(Reading($"GPU {WindowsGpuSample.EngineLabel(engine)}", "Clock", clock, "MHz"));
                    else if (data.Frequency > 0) invalidClocks++;
                }
                if (discover) clockNodes[luid] = (sample.Engines.Keys.ToHashSet(), ceilings.Select(ceiling => ceiling.Engine).ToArray());
                return (sensors.ToArray(), status == 0
                    ? $"Windows D3DKMT: {sensors.Count} supported sensor readings; {invalidClocks} inconsistent clocks withheld; unsupported fields withheld."
                    : $"D3DKMT adapter performance unavailable (NTSTATUS 0x{status:X8}); {sensors.Count} engine readings; {invalidClocks} inconsistent clocks withheld.");
            }
            finally
            {
                var handle = open.Handle;
                var closeStatus = D3DKMTCloseAdapter(ref handle);
                if (closeStatus != 0) Trace.WriteLine($"D3DKMT adapter close failed: NTSTATUS 0x{closeStatus:X8}.");
            }
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return ([], $"Windows GPU sensor API unavailable: {exception.Message}");
        }
    }

    internal static IReadOnlyList<GpuSensorReading> Project(int status, AdapterPerformance data, AdapterCapabilities? caps)
    {
        if (status != 0) return [];
        var result = new List<GpuSensorReading>();
        if (data.Temperature > 0)
            result.Add(Reading("GPU Core", "Temperature", data.Temperature / 10.0, "C"));
        if (ClockMHz(data.MemoryFrequency, data.MaximumMemoryFrequency, data.MaximumMemoryFrequencyOverclocked) is { } memoryClock)
            result.Add(Reading("GPU Memory", "Clock", memoryClock, "MHz"));
        if (data.Power > 0)
            result.Add(Reading("GPU Power (% of limit)", "Load", data.Power / 10.0, "%"));
        // A successful all-zero response is also returned by drivers without fan telemetry.
        if (data.FanRpm > 0 || caps is { MaximumFanRpm: > 0 })
            result.Add(Reading("GPU Fan", "Fan", data.FanRpm, "RPM"));
        return result;
    }

    private static GpuSensorReading Reading(string name, string kind, double value, string unit) =>
        new(name, kind, value, unit) { Source = "Windows D3DKMT" };

    internal static double? ClockMHz(ulong frequency, ulong maximum, ulong maximumOverclocked)
    {
        var ceiling = Math.Max(maximum, maximumOverclocked);
        return frequency > 0 && ceiling > 0 && frequency <= ceiling ? frequency / 1_000_000.0 : null;
    }

    private static uint NodeOrder(string engine) => ParseNode(engine)?.Ordinal ?? uint.MaxValue;

    internal static (uint Physical, uint Ordinal)? ParseNode(string engine)
    {
        if (!engine.StartsWith("phys_", StringComparison.Ordinal)) return null;
        var value = engine.AsSpan(5);
        var split = value.IndexOf("_eng_");
        if (split < 0 || !uint.TryParse(value[..split], NumberStyles.None, CultureInfo.InvariantCulture, out var physical)) return null;
        value = value[(split + 5)..];
        split = value.IndexOf("_engtype_");
        return split >= 0 && uint.TryParse(value[..split], NumberStyles.None, CultureInfo.InvariantCulture, out var ordinal)
            ? (physical, ordinal) : null;
    }

    private static int Query(uint handle, uint type, void* data, int size)
    {
        var query = new AdapterQuery { Handle = handle, Type = type, Data = data, Size = (uint)size };
        return D3DKMTQueryAdapterInfo(ref query);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OpenAdapter
    {
        public uint LuidLow;
        public int LuidHigh;
        public uint Handle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterQuery
    {
        public uint Handle, Type;
        public void* Data;
        public uint Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct AdapterPerformance
    {
        public uint PhysicalAdapterIndex;
        public ulong MemoryFrequency, MaximumMemoryFrequency, MaximumMemoryFrequencyOverclocked, MemoryBandwidth, PcieBandwidth;
        public uint FanRpm, Power, Temperature;
        public byte PowerStateOverride;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct AdapterCapabilities
    {
        public uint PhysicalAdapterIndex;
        public ulong MaximumMemoryBandwidth, MaximumPcieBandwidth;
        public uint MaximumFanRpm, MaximumTemperature, WarningTemperature;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NodePerformance
    {
        public uint NodeOrdinal, PhysicalAdapterIndex;
        public ulong Frequency, MaximumFrequency, MaximumFrequencyOverclocked;
        public uint Voltage, MaximumVoltage, MaximumVoltageOverclocked;
        public ulong MaximumTransitionLatency;
    }

    [LibraryImport("gdi32.dll")]
    private static partial int D3DKMTOpenAdapterFromLuid(ref OpenAdapter adapter);
    [LibraryImport("gdi32.dll")]
    private static partial int D3DKMTQueryAdapterInfo(ref AdapterQuery query);
    [LibraryImport("gdi32.dll")]
    private static partial int D3DKMTCloseAdapter(ref uint handle);
}
