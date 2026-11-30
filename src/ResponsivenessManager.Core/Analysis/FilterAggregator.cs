using ResponsivenessManager.Core.Collectors;

namespace ResponsivenessManager.Core.Analysis;

/// <summary>
/// A file-system minifilter (antivirus, cloud sync, virtualization, ...) over the recent window. Durations are the
/// callbacks' own wall time; they add to the latency of the file operations they intercept but are not necessarily CPU.
/// </summary>
public sealed record FilterRow(string FileName, string Description, string? Version, double CallbacksPerSecond, double AverageMs,
    double LongestMs)
{
    /// <summary>Share of this filter's time spent after the operation completed; the rest blocked the operation before it ran.</summary>
    public double PostOperationPercent { get; init; }
    /// <summary>Callbacks per second taking at least 1 ms and at least 10 ms.</summary>
    public double SlowPerSecond { get; init; }
    public double VerySlowPerSecond { get; init; }
    /// <summary>Process that issued the I/O behind the longest pre-operation callback; -1 when unknown or post-operation.</summary>
    public int LongestProcessId { get; init; } = -1;
    public string? LongestProcess { get; init; }
}

/// <summary>Rolls per-routine minifilter callback timing up to filter drivers over the last ten seconds.</summary>
public sealed class FilterAggregator(int windowSeconds = 10)
{
    private readonly Queue<(Dictionary<string, Accumulator> Drivers, double Seconds)> windows = new();

    public void Clear() => windows.Clear();

    public IReadOnlyList<FilterRow> Add(IReadOnlyDictionary<ulong, FilterRoutineStats> routines, Func<ulong, DriverInfo> resolve, double elapsedSeconds)
    {
        if (!double.IsFinite(elapsedSeconds) || elapsedSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(elapsedSeconds), "Filter rates require a positive measured interval.");
        var second = new Dictionary<string, Accumulator>(StringComparer.OrdinalIgnoreCase);
        foreach (var (routine, stats) in routines)
        {
            var info = resolve(routine);
            if (!second.TryGetValue(info.FileName, out var accumulator))
            {
                accumulator = new Accumulator(info);
                second[info.FileName] = accumulator;
            }

            accumulator.Count += stats.Count;
            accumulator.TotalMs += stats.TotalMs;
            if (stats.LongestMs > accumulator.LongestMs)
            {
                accumulator.LongestMs = stats.LongestMs;
                accumulator.LongestProcessId = stats.LongestProcessId;
            }
            accumulator.PostOperationMs += stats.PostOperationMs;
            accumulator.SlowCount += stats.SlowCount;
            accumulator.VerySlowCount += stats.VerySlowCount;
        }

        windows.Enqueue((second, elapsedSeconds));
        var duration = windows.Sum(window => window.Seconds);
        while (windows.Count > 1 && duration - windows.Peek().Seconds >= windowSeconds)
        {
            duration -= windows.Dequeue().Seconds;
        }

        var combined = new Dictionary<string, Accumulator>(StringComparer.OrdinalIgnoreCase);
        foreach (var (drivers, _) in windows)
        {
            foreach (var driver in drivers.Values)
            {
                if (!combined.TryGetValue(driver.Info.FileName, out var accumulator))
                {
                    accumulator = new Accumulator(driver.Info) { LongestMs = driver.LongestMs, LongestProcessId = driver.LongestProcessId };
                    combined.Add(driver.Info.FileName, accumulator);
                }
                else if (driver.LongestMs.CompareTo(accumulator.LongestMs) > 0)
                {
                    accumulator.LongestMs = driver.LongestMs;
                    accumulator.LongestProcessId = driver.LongestProcessId;
                }
                accumulator.PostOperationMs += driver.PostOperationMs;
                accumulator.SlowCount += driver.SlowCount;
                accumulator.VerySlowCount += driver.VerySlowCount;
                accumulator.Count = checked(accumulator.Count + driver.Count);
                accumulator.TotalMs += driver.TotalMs;
            }
        }

        var rows = new List<FilterRow>(combined.Count);
        foreach (var driver in combined.Values)
        {
            var info = driver.Info;
            rows.Add(new FilterRow(info.FileName, info.Description, info.Version, driver.Count / duration,
                driver.Count > 0 ? driver.TotalMs / driver.Count : 0, driver.LongestMs)
            {
                PostOperationPercent = driver.TotalMs > 0 ? driver.PostOperationMs * 100 / driver.TotalMs : 0,
                SlowPerSecond = driver.SlowCount / duration,
                VerySlowPerSecond = driver.VerySlowCount / duration,
                LongestProcessId = driver.LongestProcessId,
            });
        }
        return rows.OrderByDescending(row => row.SlowPerSecond)
            .ThenByDescending(row => row.LongestMs)
            .ThenByDescending(row => row.CallbacksPerSecond)
            .ThenBy(row => row.FileName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private sealed class Accumulator(DriverInfo info)
    {
        public DriverInfo Info { get; } = info;
        public int Count { get; set; }
        public double TotalMs { get; set; }
        public double LongestMs { get; set; }
        public int LongestProcessId { get; set; } = -1;
        public double PostOperationMs { get; set; }
        public int SlowCount { get; set; }
        public int VerySlowCount { get; set; }
    }
}
