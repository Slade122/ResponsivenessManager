using System.Runtime.InteropServices;
using ResponsivenessManager.Core.Hardware;
using ResponsivenessManager.Core.ResourceMonitor;

namespace ResponsivenessManager.Core.Collectors;

/// <summary>App-wide CPU measurement for totals, per-core readings and process rows.</summary>
public enum CpuMeasurement
{
    /// <summary>Windows % Processor Time: share of wall time not idle.</summary>
    Time,
    /// <summary>Windows % Processor Utility: frequency-scaled work relative to nominal clock, uncapped.</summary>
    Utility,
    /// <summary>ETW context switches: exact scheduler running time per logical processor.</summary>
    Etw,
    /// <summary>Busy time scaled by clock relative to the fastest clock observed this session; 100% is fully busy at that clock.</summary>
    Capacity,
}

public static class CpuMeasurements
{
    public static string Name(CpuMeasurement measurement) => measurement switch
    {
        CpuMeasurement.Time => "Busy",
        CpuMeasurement.Etw => "ETW",
        CpuMeasurement.Capacity => "Capacity",
        _ => "Utility",
    };

    public static string Describe(CpuMeasurement measurement) => measurement switch
    {
        CpuMeasurement.Time => "Busy: Windows non-idle time; clock speed excluded.",
        CpuMeasurement.Etw => "ETW: scheduled time; elevation required, ~2-second lag, no fallback.",
        CpuMeasurement.Capacity => "Capacity: busy time scaled to the fastest clock observed this session; full load may read below 100%.",
        _ => "Utility: busy time scaled to base clock; boost may exceed 100%.",
    };
}

/// <summary>Fastest % Processor Performance seen on any processor while it was doing real work. Never decreases.</summary>
public sealed class CpuClockPeak
{
    internal const double MinimumBusyPercent = 5, MaximumPerformancePercent = 400;
    private double peak;

    public double? PerformancePercent => peak > 0 ? peak : null;

    public void Observe(CpuPerformanceSnapshot snapshot)
    {
        foreach (var reading in snapshot.Processors)
            if (reading.BusyPercent >= MinimumBusyPercent && reading.PerformancePercent is > 0 and <= MaximumPerformancePercent and var performance &&
                double.IsFinite(performance) && performance > peak)
                peak = performance;
    }
}

public sealed record CpuProcessorReading(
    string Processor,
    double? LoadPercent,
    double? ActualMHz,
    double? PerformancePercent,
    double? LimitPercent,
    uint? LimitFlags)
{
    public string? ClockSource { get; init; }
    public double? UserPercent { get; init; }
    public double? PrivilegedPercent { get; init; }
    public double? DpcPercent { get; init; }
    public double? InterruptPercent { get; init; }
    /// <summary>% Processor Time: share of the interval this processor was not idle. Diagnostics use this; LoadPercent is the selected measurement.</summary>
    public double? BusyPercent { get; init; }

    /// <summary>Raw Windows % Processor Utility for this processor; exceeds 100 while boosting.</summary>
    public double? UtilityPercent { get; init; }

    /// <summary>ETW context-switch running time for this processor; null unless ETW measurement is selected and covered.</summary>
    public double? SchedulerPercent { get; init; }

    /// <summary>Selected measurement / busy-time factor for this processor, bounded; null when either side is unknown.</summary>
    public double? UtilityScale { get; init; }

    public string Boost => PerformancePercent switch
    {
        > 100 => "Above nominal",
        not null => "Not above nominal",
        _ => "Not exposed",
    };
}

public sealed record CpuPerformanceSnapshot(DateTime Time, IReadOnlyList<CpuProcessorReading> Processors, string? Error)
{
    public long MonotonicMilliseconds { get; init; } = Environment.TickCount64;

    /// <summary>Frequency-scaled machine work (% Processor Utility, uncapped), distinct from processor time.</summary>
    public double? UtilityPercent { get; init; }

    /// <summary>Machine busy time scaled to the fastest observed clock; null unless Capacity is selected and every processor reported.</summary>
    public double? CapacityPercent { get; init; }

    /// <summary>Mean % Processor Time across processors; null unless every processor reported.</summary>
    public double? BusyPercent { get; init; }

    /// <summary>Machine ETW context-switch running time; null unless ETW measurement is selected and covered.</summary>
    public double? SchedulerPercent { get; init; }

    /// <summary>Which measurement LoadPercent, user/kernel and <see cref="TotalPercent"/> carry.</summary>
    public CpuMeasurement Measurement { get; init; } = CpuMeasurement.Utility;

    /// <summary>Machine total in the selected measurement. ETW never falls back to another source.</summary>
    public double? TotalPercent => Measurement switch
    {
        CpuMeasurement.Time => BusyPercent,
        CpuMeasurement.Etw => SchedulerPercent,
        CpuMeasurement.Capacity => CapacityPercent,
        _ => UtilityPercent ?? BusyPercent,
    };

    /// <summary>Machine selected-measurement / busy-time factor, bounded; null when either side is unknown.</summary>
    public double? UtilityScale { get; init; }

    public CpuProcessorReading? BusiestProcessor => Processors.Where(processor => processor.LoadPercent is not null)
        .MaxBy(processor => processor.LoadPercent);
}

/// <summary>Read-only, per-logical-processor Windows counters shared by visible CPU views.</summary>
public sealed partial class CpuPerformanceCounters : IDisposable
{
    private const uint FormatDouble = 0x200 | 0x8000;
    private const uint FormatLarge = 0x400;
    private readonly List<ProcessorCounters> processors = [];
    private readonly HashSet<string> setupErrors = [];
    private nint query;
    private nint utility;
    private long lastCollectMilliseconds;
    private bool sampled;

    public static int ActiveProcessorCount => checked((int)GetActiveProcessorCount(ushort.MaxValue));

    public CpuPerformanceCounters()
    {
        var status = PdhOpenQueryW(null, 0, out query);
        if (status != 0)
        {
            setupErrors.Add($"CPU counters unavailable (PDH 0x{status:X8}).");
            return;
        }

        var identities = new List<(CpuLogicalProcessorId Processor, ushort? Node)>();
        var groups = GetActiveProcessorGroupCount();
        for (ushort group = 0; group < groups; group++)
        {
            var count = GetActiveProcessorCount(group);
            for (uint processor = 0; processor < count; processor++)
            {
                var number = new ProcessorNumber { Group = group, Number = checked((byte)processor) };
                identities.Add((new(group, number.Number), GetNumaProcessorNodeEx(ref number, out var node) && node != ushort.MaxValue ? node : null));
            }
        }
        var instances = CounterInstances(identities);
        foreach (var (processor, _) in identities)
        {
            var instance = instances.GetValueOrDefault(processor);
            if (instance is null) setupErrors.Add($"NUMA counter identity unavailable for Windows CPU {processor}.");
            processors.Add(new ProcessorCounters(processor.ToString(),
                Add(instance, "% Processor Time"), Add(instance, "Actual Frequency"),
                Add(instance, "% Processor Performance"), Add(instance, "% Performance Limit"),
                Add(instance, "Performance Limit Flags"), Add(instance, "% User Time"),
                Add(instance, "% Privileged Time"), Add(instance, "% DPC Time"), Add(instance, "% Interrupt Time"),
                Add(instance, "% Processor Utility")));
        }

        utility = Add("_Total", "% Processor Utility");

        if (processors.Count == 0)
        {
            setupErrors.Add("Windows returned no active logical processors.");
        }

        status = PdhCollectQueryData(query);
        if (status != 0)
        {
            setupErrors.Add($"CPU counter baseline unavailable (PDH 0x{status:X8}).");
        }
        lastCollectMilliseconds = Environment.TickCount64;
    }

    /// <summary>PDH uses NUMA-node-relative ordinals; returned samples retain Windows group/number identities.</summary>
    internal static IReadOnlyDictionary<CpuLogicalProcessorId, string> CounterInstances(
        IEnumerable<(CpuLogicalProcessorId Processor, ushort? Node)> identities)
    {
        var result = new Dictionary<CpuLogicalProcessorId, string>();
        var known = identities.ToArray();
        if (known.Any(identity => identity.Node is null)) return result;
        foreach (var node in known.GroupBy(identity => identity.Node!.Value))
        {
            var ordinal = 0;
            foreach (var identity in node.OrderBy(identity => identity.Processor.Group).ThenBy(identity => identity.Processor.Number))
                result.Add(identity.Processor, FormattableString.Invariant($"{node.Key},{ordinal++}"));
        }
        return result;
    }

    private nint Add(string? processor, string name)
    {
        if (processor is null) return 0;
        var status = PdhAddEnglishCounterW(query, $@"\Processor Information({processor})\{name}", 0, out var counter);
        if (status == 0)
        {
            return counter;
        }

        setupErrors.Add($"{name} not exposed (PDH 0x{status:X8}).");
        return 0;
    }

    public CpuPerformanceSnapshot Sample()
    {
        var errors = new HashSet<string>(setupErrors);
        if (query == 0)
        {
            return ReportedClockSnapshot(errors);
        }

        if (sampled)
        {
            long remaining;
            while ((remaining = MinimumIntervalMilliseconds - (Environment.TickCount64 - lastCollectMilliseconds)) > 0)
                Thread.Sleep((int)remaining);
        }
        var status = PdhCollectQueryData(query);
        var collected = Environment.TickCount64;
        // Rate counters over a few milliseconds (first sample after creation) read as 0 or 100; report them as unknown.
        var settled = collected - lastCollectMilliseconds >= MinimumIntervalMilliseconds;
        lastCollectMilliseconds = collected;
        sampled = true;
        if (status != 0)
        {
            errors.Add($"CPU sample unavailable (PDH 0x{status:X8}).");
            return ReportedClockSnapshot(errors);
        }

        double? Read(nint counter, string name)
        {
            if (counter == 0)
            {
                return null;
            }

            var result = PdhGetFormattedCounterValue(counter, FormatDouble, out _, out var value);
            if (ValidCounterDouble(result, value.Status, value.Double) is { } reading)
            {
                return reading;
            }

            errors.Add($"{name} unavailable in this sample (PDH 0x{(result != 0 ? result : value.Status):X8}).");
            return null;
        }

        double? Rate(nint counter, string name) => settled ? Read(counter, name) : null;

        uint? Flags(nint counter)
        {
            if (counter == 0)
            {
                return null;
            }

            var result = PdhGetFormattedCounterValue(counter, FormatLarge, out _, out var value);
            if (result == 0 && value.Status is 0 or 1 && value.Large is >= 0 and <= uint.MaxValue)
            {
                return (uint)value.Large;
            }

            errors.Add($"Performance Limit Flags unavailable in this sample (PDH 0x{(result != 0 ? result : value.Status):X8}).");
            return null;
        }

        var busyTimes = new List<double>(processors.Count);
        var raw = processors.Select(processor => (
            Processor: processor,
            Time: Rate(processor.Load, "Processor load") is { } busy ? Math.Clamp(busy, 0, 100) : (double?)null,
            Utility: Rate(processor.Utility, "Processor utility"),
            User: Clamped(Rate(processor.User, "User time")),
            Kernel: Clamped(Rate(processor.Privileged, "Kernel time")))).ToList();
        var machineUserShare = UserShare(raw.Sum(item => item.User ?? 0), raw.Sum(item => item.Kernel ?? 0));
        var readings = raw.Select(item =>
        {
            var (processor, time, utility, rawUser, rawKernel) = item;
            if (time is { } observed) busyTimes.Add(observed);
            var (load, scale) = UtilityLoad(time, utility);
            var (user, kernel) = SplitLoad(load, rawUser, rawKernel, machineUserShare);
            return new CpuProcessorReading(
                processor.Instance,
                load,
                Read(processor.Frequency, "Actual Frequency"),
                Read(processor.Performance, "Processor performance"),
                Read(processor.Limit, "Performance limit"),
                Flags(processor.Flags))
            {
                ClockSource = "Windows PDH Actual Frequency (reported, not active/effective)",
                BusyPercent = time,
                UtilityPercent = utility is { } work ? Math.Max(0, work) : null,
                UtilityScale = scale,
                UserPercent = user,
                PrivilegedPercent = kernel,
                // Interrupt and DPC time is stolen wall time (LatencyMon semantics) and matches kernel-trace values; never rescaled.
                DpcPercent = Clamped(Rate(processor.Dpc, "DPC time")),
                InterruptPercent = Clamped(Rate(processor.Interrupt, "Interrupt time")),
            };
        }).ToList();
        if (readings.Any(reading => reading.ActualMHz is null or <= 0))
        {
            var reported = ReadPowerInformationClocks();
            for (var index = 0; index < readings.Count; index++)
                if (readings[index].ActualMHz is null or <= 0 && reported.TryGetValue(readings[index].Processor, out var frequency))
                    readings[index] = readings[index] with { ActualMHz = frequency, ClockSource = "Windows processor power information (reported, not active/effective)" };
        }
        double? machineBusy = busyTimes.Count == processors.Count && busyTimes.Count > 0 ? busyTimes.Average() : null;
        var machineUtility = Rate(utility, "Machine processor utility");
        var (_, machineScale) = UtilityLoad(machineBusy, machineUtility);
        return new(DateTime.Now, readings, errors.Count == 0 ? null : string.Join(" ", errors))
        {
            MonotonicMilliseconds = collected,
            UtilityPercent = machineUtility is { } work ? Math.Max(0, work) : null,
            BusyPercent = machineBusy,
            UtilityScale = machineScale,
        };
    }

    private static unsafe Dictionary<string, double> ReadPowerInformationClocks()
    {
        var result = new Dictionary<string, double>();
        // The power API has no processor-group identity. Never flatten a multi-group system into this array.
        if (GetActiveProcessorGroupCount() != 1) return result;
        var count = ActiveProcessorCount;
        if (count is <= 0 or > 64) return result;
        var values = new ProcessorPowerInformation[count];
        fixed (ProcessorPowerInformation* buffer = values)
        {
            var status = CallNtPowerInformation(11, null, 0, buffer, (uint)(sizeof(ProcessorPowerInformation) * count));
            if (status != 0)
            {
                System.Diagnostics.Trace.WriteLine($"Windows reported CPU clocks unavailable (0x{status:X8}).");
                return result;
            }
        }
        for (var index = 0; index < count; index++)
            if (values[index].Number == index && values[index].CurrentMHz > 0)
                result[$"0,{index}"] = values[index].CurrentMHz;
        return result;
    }

    private static CpuPerformanceSnapshot ReportedClockSnapshot(IEnumerable<string> errors) =>
        new(DateTime.Now, ReadPowerInformationClocks().Select(pair =>
            new CpuProcessorReading(pair.Key, null, pair.Value, null, null, null)
            { ClockSource = "Windows processor power information (reported, not active/effective)" }).ToArray(),
            string.Join(" ", errors));

    /// <summary>
    /// Re-expresses a Windows sample in the selected measurement: Utility leaves it unchanged, Time uses % Processor Time,
    /// ETW uses context-switch running time, Capacity scales busy time by clock relative to <paramref name="peakPerformance"/>.
    /// User/kernel keep the Windows time ratio and are resized to the new load.
    /// </summary>
    public static CpuPerformanceSnapshot Measure(CpuPerformanceSnapshot snapshot, CpuMeasurement measurement,
        CpuSchedulerFrame? scheduler = null, double? peakPerformance = null)
    {
        if (measurement == CpuMeasurement.Utility) return snapshot with { Measurement = measurement };
        var machineUserShare = UserShare(snapshot.Processors.Sum(reading => reading.UserPercent ?? 0),
            snapshot.Processors.Sum(reading => reading.PrivilegedPercent ?? 0));
        var peak = peakPerformance is > 0 and var known && double.IsFinite(known) ? known : (double?)null;
        var readings = snapshot.Processors.Select(reading =>
        {
            double? scheduled = null;
            if (measurement == CpuMeasurement.Etw && scheduler is not null &&
                CpuLogicalProcessorId.TryParse(reading.Processor, out var id) &&
                scheduler.Processors.GetValueOrDefault(id) is { } value && double.IsFinite(value))
                scheduled = Math.Clamp(value, 0, 100);
            double? clockShare = measurement == CpuMeasurement.Capacity && peak is { } fastest &&
                reading.PerformancePercent is > 0 and var performance && double.IsFinite(performance)
                ? Math.Min(1, performance / fastest) : null;
            var load = measurement switch
            {
                CpuMeasurement.Time => reading.BusyPercent,
                CpuMeasurement.Capacity => reading.BusyPercent is { } busy && clockShare is { } share ? Math.Clamp(busy * share, 0, 100) : null,
                _ => scheduled,
            };
            var (user, kernel) = SplitLoad(load, reading.UserPercent, reading.PrivilegedPercent, machineUserShare);
            return reading with
            {
                LoadPercent = load,
                UserPercent = user,
                PrivilegedPercent = kernel,
                SchedulerPercent = scheduled,
                UtilityScale = measurement == CpuMeasurement.Capacity ? clockShare : load.HasValue ? 1 : null,
            };
        }).ToArray();
        var machine = measurement == CpuMeasurement.Etw
            ? scheduler?.Total is { } total && double.IsFinite(total) ? Math.Clamp(total, 0, 100) : (double?)null
            : null;
        double? capacity = measurement == CpuMeasurement.Capacity && readings.Length > 0 && readings.All(reading => reading.LoadPercent.HasValue)
            ? readings.Average(reading => reading.LoadPercent!.Value) : null;
        var error = measurement == CpuMeasurement.Etw && (scheduler is null || scheduler.Status is not null)
            ? "ETW scheduler time: " + (scheduler?.Status ?? "waiting for kernel trace.")
            : measurement == CpuMeasurement.Capacity && capacity is null
                ? "Capacity: Windows did not report processor performance for every processor." : null;
        var measured = snapshot with
        {
            Processors = readings,
            Measurement = measurement,
            SchedulerPercent = machine,
            CapacityPercent = capacity,
            Error = string.Join(" ", new[] { snapshot.Error, error }.Where(message => !string.IsNullOrWhiteSpace(message))) is { Length: > 0 } joined ? joined : null,
        };
        var machineScale = measurement == CpuMeasurement.Capacity
            ? capacity is { } work && snapshot.BusyPercent is > 0 and var machineBusy ? Math.Min(1, work / machineBusy) : null
            : measured.TotalPercent.HasValue ? 1 : (double?)null;
        return measured with { UtilityScale = machineScale };
    }

    internal const long MinimumIntervalMilliseconds = 250;
    internal const double MinimumUtilityScale = 0.25, MaximumUtilityScale = 3;
    /// <summary>Upper sanity bound for a load in any measurement; uncapped utility can exceed 100 while boosting.</summary>
    public const double MaximumLoadPercent = 100 * MaximumUtilityScale;

    /// <summary>
    /// Maps processor busy time to frequency-scaled % Processor Utility, uncapped.
    /// Without utility the load falls back to busy time. The factor is null when either side is unknown or busy time is zero.
    /// </summary>
    internal static (double? Load, double? Scale) UtilityLoad(double? busyTime, double? utility)
    {
        if (utility is not { } work) return (busyTime, null);
        var load = Math.Max(0, work);
        return (load, busyTime is > 0 and var time ? Math.Clamp(load / time, MinimumUtilityScale, MaximumUtilityScale) : null);
    }

    /// <summary>User/kernel time only gives the ratio; the load sets the size, so the parts always add up to it.</summary>
    /// <remarks>
    /// User/kernel time is charged per clock tick, so a lightly loaded processor often reports 0 + 0 while its utility is
    /// non-zero. That sample borrows the machine-wide user share instead of leaving a gap.
    /// </remarks>
    internal static (double? User, double? Kernel) SplitLoad(double? load, double? user, double? kernel, double? fallbackUserShare = null)
    {
        if (load is not { } total || user is not { } u || kernel is not { } k) return (null, null);
        if (total <= 0) return (0, 0);
        if (UserShare(u, k) is not { } share)
        {
            if (fallbackUserShare is not { } machine) return (null, null);
            share = machine;
        }
        return (total * share, total * (1 - share));
    }

    private static double? UserShare(double user, double kernel) => user + kernel > 0 ? user / (user + kernel) : null;

    private static double? Clamped(double? value) => value is { } number ? Math.Clamp(number, 0, 100) : null;

    internal static double? ValidCounterDouble(uint result, uint status, double value) =>
        result == 0 && status is 0 or 1 && double.IsFinite(value) && value >= 0 ? value : null;

    public void Dispose()
    {
        if (query != 0)
        {
            PdhCloseQuery(query);
            query = 0;
        }
    }

    private sealed record ProcessorCounters(string Instance, nint Load, nint Frequency, nint Performance, nint Limit, nint Flags,
        nint User, nint Privileged, nint Dpc, nint Interrupt, nint Utility);

    [StructLayout(LayoutKind.Explicit)]
    private struct CounterValue
    {
        [FieldOffset(0)] public uint Status;
        [FieldOffset(8)] public double Double;
        [FieldOffset(8)] public long Large;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessorPowerInformation
    {
        public uint Number, MaxMHz, CurrentMHz, MHzLimit, MaxIdleState, CurrentIdleState;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessorNumber
    {
        public ushort Group;
        public byte Number, Reserved;
    }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNumaProcessorNodeEx(ref ProcessorNumber processor, out ushort node);

    [LibraryImport("powrprof.dll")]
    private static unsafe partial uint CallNtPowerInformation(uint level, void* input, uint inputSize, ProcessorPowerInformation* output, uint outputSize);

    [LibraryImport("pdh.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint PdhOpenQueryW(string? dataSource, nint userData, out nint query);

    [LibraryImport("pdh.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint PdhAddEnglishCounterW(nint query, string path, nint userData, out nint counter);

    [LibraryImport("pdh.dll")]
    private static partial uint PdhCollectQueryData(nint query);

    [LibraryImport("pdh.dll")]
    private static partial uint PdhGetFormattedCounterValue(nint counter, uint format, out uint type, out CounterValue value);

    [LibraryImport("pdh.dll")]
    private static partial uint PdhCloseQuery(nint query);

    [LibraryImport("kernel32.dll")]
    private static partial ushort GetActiveProcessorGroupCount();

    [LibraryImport("kernel32.dll")]
    private static partial uint GetActiveProcessorCount(ushort group);
}
