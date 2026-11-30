using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Hardware;

namespace ResponsivenessManager.Core.ResourceMonitor;

public sealed record CpuUsageFrame(long Milliseconds, IReadOnlyDictionary<CpuLogicalProcessorId, CpuProcessorReading> Processors, string? Status)
{
    /// <summary>Machine % Processor Utility (_Total), uncapped.</summary>
    public double? UtilityPercent { get; init; }
    /// <summary>Machine busy time (mean % Processor Time); null unless every processor reported.</summary>
    public double? BusyPercent { get; init; }
    /// <summary>Machine ETW scheduler running time; null unless every processor was covered.</summary>
    public double? SchedulerPercent { get; init; }
    /// <summary>Machine busy time scaled to the fastest observed clock; null unless Capacity is selected and every processor reported.</summary>
    public double? CapacityPercent { get; init; }
    public CpuMeasurement Measurement { get; init; } = CpuMeasurement.Utility;
    /// <summary>Machine total in the selected measurement.</summary>
    public double? TotalPercent => Measurement switch
    {
        CpuMeasurement.Time => BusyPercent,
        CpuMeasurement.Etw => SchedulerPercent,
        CpuMeasurement.Capacity => CapacityPercent,
        _ => UtilityPercent ?? BusyPercent,
    };
}

public sealed class CpuUsageHistory
{
    public const long DurationMilliseconds = 60_000;
    private readonly Queue<CpuUsageFrame> frames = [];
    private string? generation;
    private CpuMeasurement? measurement;
    private int processorCount;
    public CpuUsageFrame? Latest { get; private set; }
    public int Count => frames.Count;

    /// <summary>Shared chart maximum: 100%, or the highest retained load rounded up to 25% when uncapped utility exceeds it.</summary>
    public double Scale
    {
        get
        {
            var highest = 100d;
            foreach (var frame in frames)
            {
                if (frame.TotalPercent > highest) highest = frame.TotalPercent.Value;
                foreach (var reading in frame.Processors.Values)
                    if (reading.LoadPercent > highest) highest = reading.LoadPercent.Value;
            }
            return Math.Ceiling(highest / 25) * 25;
        }
    }

    public void Add(CpuTopology topology, CpuPerformanceSnapshot snapshot)
    {
        if (generation != topology.Signature || measurement != snapshot.Measurement)
        {
            frames.Clear();
            Latest = null;
            generation = topology.Signature;
            measurement = snapshot.Measurement;
        }
        var now = snapshot.MonotonicMilliseconds;
        if (Latest is { } latest && now <= latest.Milliseconds) return;
        var known = topology.Cores.SelectMany(core => core.Processors).ToHashSet();
        processorCount = known.Count;
        var readings = new Dictionary<CpuLogicalProcessorId, CpuProcessorReading>();
        var duplicates = new HashSet<CpuLogicalProcessorId>();
        var unmatched = 0;
        foreach (var reading in snapshot.Processors)
        {
            if (!CpuLogicalProcessorId.TryParse(reading.Processor, out var id) || !known.Contains(id))
            {
                unmatched++;
                continue;
            }
            if (readings.ContainsKey(id)) duplicates.Add(id);
            readings[id] = reading with
            {
                LoadPercent = Valid(reading.LoadPercent, CpuPerformanceCounters.MaximumLoadPercent),
                ActualMHz = Valid(reading.ActualMHz),
                PerformancePercent = Valid(reading.PerformancePercent),
                UserPercent = Valid(reading.UserPercent, CpuPerformanceCounters.MaximumLoadPercent),
                PrivilegedPercent = Valid(reading.PrivilegedPercent, CpuPerformanceCounters.MaximumLoadPercent),
                DpcPercent = Valid(reading.DpcPercent, 100),
                InterruptPercent = Valid(reading.InterruptPercent, 100),
            };
        }
        foreach (var duplicate in duplicates) readings.Remove(duplicate);
        var status = string.Join(" ", new[]
        {
            snapshot.Error,
            unmatched > 0 ? $"{unmatched} processor readings have no verified topology match; rescan topology." : null,
            duplicates.Count > 0 ? "Duplicate processor identities were excluded." : null,
        }.Where(message => !string.IsNullOrWhiteSpace(message)));
        Latest = new(now, readings, status.Length > 0 ? status : null)
        {
            UtilityPercent = Valid(snapshot.UtilityPercent, CpuPerformanceCounters.MaximumLoadPercent),
            BusyPercent = Valid(snapshot.BusyPercent, 100),
            SchedulerPercent = Valid(snapshot.SchedulerPercent, 100),
            CapacityPercent = Valid(snapshot.CapacityPercent, 100),
            Measurement = snapshot.Measurement,
        };
        frames.Enqueue(Latest);
        while (frames.TryPeek(out var oldest) && now - oldest.Milliseconds > DurationMilliseconds) frames.Dequeue();
        while (frames.Count > 121) frames.Dequeue();
    }

    public IReadOnlyList<(long Timestamp, double? Value)> Values(CpuLogicalProcessorId id, long end, CpuUsageMetric metric = CpuUsageMetric.Total) =>
        frames.Where(frame => frame.Milliseconds >= end - DurationMilliseconds && frame.Milliseconds <= end)
            .Select(frame => (frame.Milliseconds, Value(frame.Processors.GetValueOrDefault(id), metric))).ToArray();

    public double? Total(CpuUsageMetric metric = CpuUsageMetric.Total) => Latest is { } frame ? Aggregate(frame, metric) : null;

    public IReadOnlyList<(long Timestamp, double? Value)> TotalValues(long end, CpuUsageMetric metric = CpuUsageMetric.Total) =>
        frames.Where(frame => frame.Milliseconds >= end - DurationMilliseconds && frame.Milliseconds <= end)
            .Select(frame => (frame.Milliseconds, Aggregate(frame, metric))).ToArray();

    private double? Aggregate(CpuUsageFrame frame, CpuUsageMetric metric)
    {
        if (processorCount == 0) return null;
        if (frame.TotalPercent is not { } machine)
            return frame.Measurement is CpuMeasurement.Etw or CpuMeasurement.Capacity && metric == CpuUsageMetric.Total ? null : Mean(frame, metric);
        if (metric == CpuUsageMetric.Total) return machine;
        return Split(frame, metric) is { } part && Mean(frame, metric) is not null ? part : null;
    }

    /// <summary>
    /// User or kernel rescaled so user + kernel equals the _Total headline. Part and load come from the same processors,
    /// so missing split counters cannot shrink the parts against a full-coverage load.
    /// </summary>
    public static double? Split(CpuUsageFrame? frame, CpuUsageMetric metric)
    {
        if (frame is null || metric == CpuUsageMetric.Total) return null;
        double part = 0, load = 0;
        var known = 0;
        foreach (var reading in frame.Processors.Values)
        {
            if (Value(reading, metric) is not { } value || reading.LoadPercent is not { } total) continue;
            part += value;
            load += total;
            known++;
        }
        if (known == 0) return null;
        if (frame.TotalPercent is not { } machine) return part / known;
        return load > 0 ? part / load * machine : machine > 0 ? null : 0;
    }

    private double? Mean(CpuUsageFrame frame, CpuUsageMetric metric)
    {
        // Average the processors that reported; a minority of failed counters does not erase the machine total.
        var sum = 0d;
        var known = 0;
        foreach (var reading in frame.Processors.Values)
        {
            if (Value(reading, metric) is not { } value) continue;
            sum += value;
            known++;
        }
        return known * 2 >= processorCount ? sum / known : null;
    }

    private static double? Value(CpuProcessorReading? reading, CpuUsageMetric metric) => metric switch
    {
        CpuUsageMetric.User => reading?.UserPercent,
        CpuUsageMetric.Kernel => reading?.PrivilegedPercent,
        _ => reading?.LoadPercent,
    };

    private static double? Valid(double? value, double maximum = double.MaxValue) =>
        value is >= 0 && double.IsFinite(value.Value) && value <= maximum ? value : null;
}

public enum CpuUsageMetric { Total, User, Kernel }

public enum CpuTopologyGrouping { Hardware, Numa, Cache, Package, Total }

public sealed record CpuCoreGroup(string Id, string Title, IReadOnlyList<CpuCore> Cores);

public static class CpuTopologyGroups
{
    public static IReadOnlyList<CpuCoreGroup> Build(CpuTopology topology, CpuTopologyGrouping grouping)
    {
        var classes = topology.Cores.Select(core => (core.CoreType, core.EfficiencyClass)).Distinct().Count();
        var useCcd = topology.Cores.Any(core => core.CcdId.HasValue);
        var useNuma = topology.Cores.Select(core => core.NumaNode).OfType<int>().Distinct().Count() > 1;
        string Package(CpuCore core) => core.PackageId is { } package ? $"Package {package}" : "Package unknown";
        string Cache(CpuCore core) => core.CacheId is { } cache
            ? $"L3 group {cache}" + (core.CacheBytes is > 0 ? $" / {ByteUnits.Size(core.CacheBytes.Value)}" : "")
            : "L3 grouping unavailable";
        string Numa(CpuCore core) => core.NumaNode is { } node ? $"NUMA {node}" : "NUMA unknown";
        string Class(CpuCore core) => (core.CoreType ?? "Core type unverified") +
            (core.EfficiencyClass is { } efficiency ? $" / class {efficiency}" : "");
        string Label(CpuCore core) => grouping switch
        {
            CpuTopologyGrouping.Total => "Total",
            CpuTopologyGrouping.Numa => $"{Package(core)} / {Numa(core)}",
            CpuTopologyGrouping.Cache => $"{Package(core)} / {Cache(core)}",
            CpuTopologyGrouping.Package => Package(core),
            _ when useCcd => $"{Package(core)} / " + (core.CcdId is { } ccd ? $"CCD {ccd}" : Cache(core)),
            _ when classes > 1 => $"{Package(core)} / {Class(core)}",
            _ when useNuma => $"{Package(core)} / {Numa(core)}",
            _ => $"{Package(core)} / {Cache(core)}",
        };
        return topology.Cores.GroupBy(Label).Select(group =>
            new CpuCoreGroup($"{grouping}:{group.Key}", group.Key, group.OrderBy(core => core.Index).ToArray()))
            .OrderBy(group => group.Cores[0].Index).ToArray();
    }
}
