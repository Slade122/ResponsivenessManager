using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ResponsivenessManager.Core.Hardware;

internal sealed unsafe partial class DxCoreGpuTelemetry : IDisposable
{
    private readonly Dictionary<ulong, Device> devices = [];
    private nint factory;
    private string? initializationError;

    internal DxCoreGpuTelemetry()
    {
        try
        {
            var iid = new Guid("78ee5945-c36e-4b13-a669-005dd11c0f06");
            var status = DXCoreCreateAdapterFactory(&iid, out factory);
            if (status < 0) initializationError = $"DXCore factory unavailable (0x{status:X8}).";
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            initializationError = $"DXCore unavailable: {exception.Message}";
        }
        if (initializationError is not null) Trace.WriteLine(initializationError);
    }

    internal IReadOnlyList<WindowsGpuSample> Sample(IReadOnlyList<WindowsGpuSample> fallback)
    {
        var samples = new List<WindowsGpuSample>(fallback.Count);
        foreach (var sample in fallback)
        {
            var luid = sample.Adapter.Luid;
            if (devices.TryGetValue(luid, out var previous) && !previous.Valid)
            {
                previous.Dispose();
                devices.Remove(luid);
            }
            if (!devices.TryGetValue(luid, out var device) && factory != 0)
            {
                var iid = new Guid("a0783366-cfa3-43be-9d79-55b2da97c63c");
                var open = (delegate* unmanaged[Stdcall]<nint, ulong*, Guid*, nint*, int>)(*(nint**)factory)[4];
                nint adapter = 0;
                var status = open(factory, &luid, &iid, &adapter);
                if (status >= 0)
                {
                    device = new Device(adapter);
                    devices.Add(luid, device);
                }
                else
                {
                    samples.Add(sample with { TelemetryStatus = $"DXCore adapter unavailable (0x{status:X8}); using Windows counters." });
                    continue;
                }
            }
            samples.Add(device is null ? sample with { TelemetryStatus = initializationError } : device.Sample(sample));
        }
        foreach (var removed in devices.Keys.Where(luid => !fallback.Any(sample => sample.Adapter.Luid == luid)).ToArray())
        {
            devices[removed].Dispose();
            devices.Remove(removed);
        }
        return samples;
    }

    internal static double? EnginePercent(ulong before, ulong after, double elapsedMicroseconds)
    {
        if (after < before || elapsedMicroseconds <= 0 || !double.IsFinite(elapsedMicroseconds)) return null;
        var percent = (after - before) / elapsedMicroseconds * 100;
        return double.IsFinite(percent) && percent is >= 0 and <= 100 ? percent : null;
    }

    public void Dispose()
    {
        foreach (var device in devices.Values) device.Dispose();
        devices.Clear();
        if (factory != 0) Marshal.Release(factory);
        factory = 0;
    }

    // Kept independent of native calls so counter gaps and query failures can be
    // exercised with deterministic engine timings.
    internal sealed class EngineRecovery
    {
        private readonly Dictionary<(uint Physical, uint Engine), (ulong Running, long Time)> previous = [];
        private readonly Dictionary<(uint Physical, uint Engine), string> counterKeys = [];

        internal Dictionary<string, double?>? Sample(IReadOnlyDictionary<string, double?> counters,
            Func<List<string>, IReadOnlyList<(EngineIndex Index, string Key)>?> getEngines,
            Func<EngineIndex, (int Status, ulong Running, long Time)> query, List<string> errors)
        {
            Dictionary<string, double?>? values = null;
            var hasKnownNode = false;
            foreach (var key in counters.Keys)
            {
                if (WindowsGpuSensors.ParseNode(key) is not { } node) continue;
                counterKeys[node] = key;
                hasKnownNode = true;
            }
            var needsRecovery = counters.Count == 0 || counterKeys.Values.Any(key => !counters.ContainsKey(key)) ||
                counters.Values.Any(value => value is null);
            if ((needsRecovery || hasKnownNode || previous.Count > 0) && getEngines(errors) is { Count: > 0 } engines)
            {
                foreach (var (index, nativeKey) in engines)
                {
                    var identity = (index.Physical, index.Engine);
                    var key = counterKeys.GetValueOrDefault(identity, nativeKey);
                    var hasCounter = counters.TryGetValue(key, out var counter);
                    var counterValid = counter.HasValue;
                    // Track every reported engine while its counter is healthy, so its
                    // first missing interval can use a fresh DXCore baseline.
                    if (!hasCounter && !previous.ContainsKey(identity) && !needsRecovery) continue;
                    var (status, running, time) = query(index);
                    double? percent = null;
                    if (status >= 0)
                    {
                        if (previous.TryGetValue(identity, out var before))
                        {
                            percent = EnginePercent(before.Running, running,
                                (time - before.Time) * (1_000_000.0 / Stopwatch.Frequency));
                            if (percent is null) errors.Add("Inconsistent DXCore engine interval withheld.");
                        }
                        previous[identity] = (running, time);
                    }
                    else
                    {
                        previous.Remove(identity);
                        errors.Add($"DXCore engine query unavailable (0x{status:X8}).");
                    }
                    if (!counterValid && (percent.HasValue || !hasCounter))
                        (values ??= new(counters))[key] = percent;
                }
            }
            else if (needsRecovery)
                errors.Add("DXCore engine timing unavailable; using Windows counters.");
            return values;
        }
    }

    private sealed class Device(nint adapter) : IDisposable
    {
        private readonly EngineRecovery recovery = new();
        private IReadOnlyList<(EngineIndex Index, string Key)>? inventory;
        private string? previousStatus;

        internal bool Valid => ((delegate* unmanaged[Stdcall]<nint, byte>)(*(nint**)adapter)[3])(adapter) != 0;
        private bool Supports(uint property, int slot) =>
            ((delegate* unmanaged[Stdcall]<nint, uint, byte>)(*(nint**)adapter)[slot])(adapter, property) != 0;

        private int Query<TInput, TOutput>(uint kind, TInput input, out TOutput output, int slot = 9)
            where TInput : unmanaged where TOutput : unmanaged
        {
            output = default;
            fixed (TOutput* result = &output)
                return ((delegate* unmanaged[Stdcall]<nint, uint, nuint, void*, nuint, void*, int>)(*(nint**)adapter)[slot])(
                    adapter, kind, (nuint)sizeof(TInput), &input, (nuint)sizeof(TOutput), result);
        }

        private bool Property<T>(uint property, out T output) where T : unmanaged
        {
            output = default;
            if (!Supports(property, 5)) return false;
            fixed (T* result = &output)
                return ((delegate* unmanaged[Stdcall]<nint, uint, nuint, void*, int>)(*(nint**)adapter)[6])(
                    adapter, property, (nuint)sizeof(T), result) >= 0;
        }

        private IReadOnlyList<(EngineIndex, string)>? Engines(List<string> errors)
        {
            if (inventory is not null) return inventory;
            if (!Property<uint>(15, out var physicalCount) || physicalCount is 0 or > 16 || !Supports(16, 5))
            {
                errors.Add("DXCore engine inventory unavailable.");
                return null;
            }
            var engines = new List<(EngineIndex, string)>();
            var name = stackalloc char[256];
            for (uint physical = 0; physical < physicalCount; physical++)
            {
                var status = Query<uint, uint>(16, physical, out var count, slot: 13);
                if (status < 0 || count > 256)
                {
                    errors.Add($"DXCore engine count unavailable (0x{status:X8}).");
                    return null;
                }
                for (uint engine = 0; engine < count; engine++)
                {
                    var index = new EngineIndex { Physical = physical, Engine = engine };
                    new Span<char>(name, 256).Clear();
                    var input = new EngineNameInput { Index = index, Length = 256, Name = name };
                    status = Query<EngineNameInput, uint>(17, input, out _, slot: 13);
                    var label = status >= 0 ? new string(name, 0, 256).TrimEnd('\0') : "";
                    if (label.Length == 0) label = $"Engine {engine}";
                    engines.Add((index, $"phys_{physical}_eng_{engine}_engtype_{label}"));
                }
            }
            return inventory = engines;
        }

        internal WindowsGpuSample Sample(WindowsGpuSample fallback)
        {
            var errors = new List<string>();
            var hasCounters = fallback.Engines.Count > 0;
            var values = recovery.Sample(fallback.Engines,
                errors => Supports(4, 8) ? Engines(errors) : null, ReadEngine, errors);
            var dedicated = ReadMemory(0, fallback.DedicatedUsedBytes, errors, out var nativeDedicated);
            var shared = ReadMemory(1, fallback.SharedUsedBytes, errors, out var nativeShared);
            var description = fallback.Adapter;
            if (Property<ulong>(1, out var driver))
                description = description with { DriverVersion = $"{driver >> 48}.{(driver >> 32) & 0xFFFF}.{(driver >> 16) & 0xFFFF}.{driver & 0xFFFF}" };
            if (Property<byte>(12, out var integrated))
                description = description with { IsIntegrated = integrated != 0 };
            var detail = errors.Count == 0 ? null : string.Join(" ", errors.Distinct());
            if (detail != previousStatus)
            {
                Trace.WriteLine($"GPU telemetry ({description.Name}): {detail ?? "Windows DXCore active."}");
                previousStatus = detail;
            }
            return fallback with
            {
                Adapter = description,
                Engines = values ?? fallback.Engines,
                LoadPercent = values is null ? fallback.LoadPercent : ResourceMonitor.ObservedAggregate.Max(values.Values),
                DedicatedUsedBytes = dedicated,
                SharedUsedBytes = shared,
                EngineSource = values is null ? fallback.EngineSource : hasCounters ? "Windows DXCore / WDDM counters" : "Windows DXCore",
                MemorySource = nativeDedicated && nativeShared ? "Windows DXCore" : nativeDedicated || nativeShared ? "Windows DXCore / WDDM counters" : fallback.MemorySource,
                TelemetryStatus = detail,
            };
        }

        private (int Status, ulong Running, long Time) ReadEngine(EngineIndex index)
        {
            var started = Stopwatch.GetTimestamp();
            var status = Query<EngineInput, EngineOutput>(4, new() { Index = index }, out var result);
            var time = started + (Stopwatch.GetTimestamp() - started) / 2;
            return (status, result.Running, time);
        }

        private long? ReadMemory(uint type, long? fallback, List<string> errors, out bool native)
        {
            native = false;
            if (!Supports(2, 8) || !Property<uint>(15, out var count) || count is 0 or > 16)
            {
                errors.Add("DXCore memory usage unavailable; using Windows counters.");
                return fallback;
            }
            long total = 0;
            for (uint physical = 0; physical < count; physical++)
            {
                var status = Query<MemoryInput, MemoryOutput>(2, new() { Physical = physical, Type = type }, out var memory);
                if (status < 0 || memory.Resident > (ulong)(long.MaxValue - total))
                {
                    errors.Add($"DXCore memory query unavailable or invalid (0x{status:X8}); using Windows counters.");
                    return fallback;
                }
                total += (long)memory.Resident;
            }
            native = true;
            return total;
        }

        public void Dispose() => Marshal.Release(adapter);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EngineIndex { public uint Physical, Engine; }
    [StructLayout(LayoutKind.Sequential)]
    private struct EngineNameInput { public EngineIndex Index; public uint Length; public char* Name; }
    [StructLayout(LayoutKind.Sequential)]
    private struct EngineInput { public EngineIndex Index; public uint ProcessId; }
    [StructLayout(LayoutKind.Sequential)]
    private struct EngineOutput { public ulong Running; public byte ProcessQuerySucceeded; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryInput { public uint Physical, Type; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryOutput { public ulong Committed, Resident; }

    [LibraryImport("dxcore.dll")]
    private static partial int DXCoreCreateAdapterFactory(Guid* iid, out nint factory);
}
