using ResponsivenessManager.Core.Collectors;

namespace ResponsivenessManager.Core.Analysis;

public sealed record DriverRow(string FileName, string Description, double DpcPerSecond, double IsrPerSecond, double CorePercent, double LongestMs, double LongestRecentMs)
{
    /// <summary>Calls since the app started, by <see cref="DurationBuckets"/>.</summary>
    public IReadOnlyList<long> LifetimeBuckets { get; init; } = [];
    public double WorstEverMs { get; init; }
    public DateTime? WorstEverTime { get; init; }
    public long LifetimeCalls => LifetimeBuckets.Sum();
    /// <summary>Calls since start at or above 1 ms.</summary>
    public long LifetimeLongCalls => LifetimeBuckets.Skip(3).Sum();
}

/// <summary>Rolls per-second DPC/ISR routine stats up to drivers over the last ten seconds, plus totals since start.</summary>
public sealed class DriverAggregator(int windowSeconds = 10)
{
    private readonly Queue<(Dictionary<string, Accumulator> Routines, double Seconds)> windows = new();
    private readonly Dictionary<string, (long[] Buckets, double WorstMs, long WorstTicks)> lifetime = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Drivers from the most recent Add, longest single DPC/ISR first.</summary>
    public IReadOnlyList<Recording.InterruptDriverEvidence> LastSecond { get; private set; } = [];
    public IReadOnlyList<Recording.InterruptDriverEvidence> DefenderLastSecond { get; private set; } = [];

    /// <summary>Discards discontinuous rolling evidence, preserving explicitly lifetime totals.</summary>
    public void ClearRolling()
    {
        windows.Clear();
        LastSecond = [];
        DefenderLastSecond = [];
    }

    public IReadOnlyList<DriverRow> Add(IReadOnlyDictionary<ulong, RoutineStats> routines, Func<ulong, DriverInfo> resolve,
        double elapsedSeconds = 1)
    {
        if (!double.IsFinite(elapsedSeconds) || elapsedSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(elapsedSeconds), "Driver rates require a positive measured interval.");
        var second = new Dictionary<string, Accumulator>();
        foreach (var (routine, stats) in routines)
        {
            var info = resolve(routine);
            if (!second.TryGetValue(info.FileName, out var accumulator))
            {
                accumulator = new Accumulator(info);
                second[info.FileName] = accumulator;
            }

            accumulator.Dpc += stats.DpcCount;
            accumulator.Isr += stats.IsrCount;
            accumulator.TotalMs += stats.TotalMs;
            if (!lifetime.TryGetValue(info.FileName, out var total))
            {
                total = (new long[DurationBuckets.Count], 0, 0);
            }
            for (var bucket = 0; bucket < DurationBuckets.Count; bucket++)
            {
                total.Buckets[bucket] += stats.Buckets[bucket];
            }
            if (stats.LongestMs > total.WorstMs)
            {
                total = (total.Buckets, stats.LongestMs, stats.LongestEndTicks);
            }
            lifetime[info.FileName] = total;
            if (stats.LongestMs > accumulator.LongestMs)
            {
                accumulator.LongestMs = stats.LongestMs;
                accumulator.LongestEndTicks = stats.LongestEndTicks;
                accumulator.LongestCpu = stats.LongestCpu;
                accumulator.LongestProcessId = stats.LongestProcessId;
            }
        }

        var current = second.Values.OrderByDescending(item => item.LongestMs)
            .Select(item => new Recording.InterruptDriverEvidence(item.Info.FileName, item.Dpc, item.Isr,
                Math.Round(item.TotalMs, 3), Math.Round(item.LongestMs, 3),
                item.LongestEndTicks > 0 ? new DateTime(item.LongestEndTicks, DateTimeKind.Local) : null) { Version = item.Info.Version,
                    Cpu = item.LongestCpu >= 0 ? item.LongestCpu : null,
                    InterruptedProcessId = item.LongestProcessId >= 0 ? item.LongestProcessId : null })
            .ToArray();
        LastSecond = current.Take(4).ToArray();
        DefenderLastSecond = current.Where(driver => DefenderComponents.Driver(driver.Driver) is not null).ToArray();

        windows.Enqueue((second, elapsedSeconds));
        var duration = windows.Sum(window => window.Seconds);
        while (windows.Count > 1 && duration - windows.Peek().Seconds >= windowSeconds)
        {
            duration -= windows.Dequeue().Seconds;
        }

        return windows
            .SelectMany(window => window.Routines.Values)
            .GroupBy(item => item.Info.FileName)
            .Select(group =>
            {
                var info = group.First().Info;
                var total = lifetime.GetValueOrDefault(info.FileName);
                return new DriverRow(
                    info.FileName,
                    info.Description,
                    group.Sum(item => item.Dpc) / duration,
                    group.Sum(item => item.Isr) / duration,
                    group.Sum(item => item.TotalMs) / (duration * 10),
                    group.Max(item => item.LongestMs),
                    second.TryGetValue(info.FileName, out var recent) ? recent.LongestMs : 0)
                {
                    LifetimeBuckets = total.Buckets is null ? [] : [.. total.Buckets],
                    WorstEverMs = total.WorstMs,
                    WorstEverTime = total.WorstTicks > 0 ? new DateTime(total.WorstTicks, DateTimeKind.Local) : null,
                };
            })
            .OrderByDescending(row => Heat.DpcLongestMs.Level(row.LongestMs) + Heat.DpcCorePercent.Level(row.CorePercent))
            .ThenByDescending(row => row.CorePercent)
            .ToList();
    }

    private sealed class Accumulator(DriverInfo info)
    {
        public DriverInfo Info { get; } = info;
        public int Dpc { get; set; }
        public int Isr { get; set; }
        public double TotalMs { get; set; }
        public double LongestMs { get; set; }
        public long LongestEndTicks { get; set; }
        public int LongestCpu { get; set; } = -1;
        public int LongestProcessId { get; set; } = -1;
    }
}
