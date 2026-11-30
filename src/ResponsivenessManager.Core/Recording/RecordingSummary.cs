namespace ResponsivenessManager.Core.Recording;

public sealed record RecordingSummary(
    string Path,
    string Name,
    DateTime Start,
    TimeSpan Duration,
    string? Target,
    double? AverageFps,
    double? AverageOnePercentLowFps,
    double? AverageLatencyMs,
    double? P95LatencyMs,
    int Hitches,
    double HitchesPerMinute,
    double? AverageWakeMs,
    double? WorstDriverMs,
    string? WorstDriver,
    double ProblemSecondsPercent,
    IReadOnlyList<(string Cause, int Count)> HitchCauses)
{
    public int InvalidRows { get; init; }
    public int DiagnosticRows { get; init; }
    /// <summary>Every frame recorded CPU as utility; false when any frame used the older busy-time meaning.</summary>
    public bool CpuUtility { get; init; }
    /// <summary>CPU measurement shared by every frame, or "Mixed".</summary>
    public string CpuMethod { get; init; } = "Busy";
    public IReadOnlyList<RecordingMetric> Metrics { get; init; } = [];

    public static RecordingSummary? Load(string path)
    {
        var frames = new List<RecordingFrame>();
        var invalidRows = 0;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var reader = new StreamReader(stream))
        {
            while (reader.ReadLine() is { } line)
            {
                if (SessionRecorder.ParseLine(line) is { } frame)
                {
                    frames.Add(frame);
                }
                else
                {
                    invalidRows++;
                }
            }
        }

        if (invalidRows > 0)
        {
            System.Diagnostics.Trace.WriteLine($"Recording {path}: {invalidRows} invalid or incomplete rows.");
        }

        return frames.Count == 0 ? null : Summarize(path, frames) with { InvalidRows = invalidRows };
    }

    public static RecordingSummary Summarize(string path, IReadOnlyList<RecordingFrame> frames)
    {
        ArgumentOutOfRangeException.ThrowIfZero(frames.Count);
        var duration = ObservationDuration(frames);
        var latencies = frames.Select(frame => frame.LatencyMs).Where(Valid).Select(value => value!.Value).Order().ToList();
        var hitches = frames.Sum(frame => frame.NewHitches);
        var worstDriver = frames.Where(frame => Valid(frame.TopDriverLongestMs)).MaxBy(frame => frame.TopDriverLongestMs);
        return new RecordingSummary(
            path,
            System.IO.Path.GetFileNameWithoutExtension(path),
            frames[0].Time,
            duration,
            frames.Select(frame => frame.Target).Where(target => target is not null).GroupBy(target => target).MaxBy(group => group.Count())?.Key,
            Average(frames.Select(frame => frame.Fps)),
            Average(frames.Select(frame => frame.OnePercentLowFps)),
            latencies.Count == 0 ? null : latencies.Average(),
            latencies.Count == 0 ? null : latencies[(int)Math.Min(latencies.Count - 1, Math.Ceiling(latencies.Count * 0.95) - 1)],
            hitches,
            hitches / Math.Max(1.0 / 60, duration.TotalMinutes),
            Average(frames.Select(frame => frame.WakeLatencyMs)),
            worstDriver?.TopDriverLongestMs,
            worstDriver?.TopDriver,
            frames.Count(frame => frame.VerdictSeverity >= Severity.Warning) * 100.0 / frames.Count,
            frames.SelectMany(frame => frame.HitchCauses).GroupBy(cause => cause).Select(group => (group.Key, group.Count())).OrderByDescending(pair => pair.Item2).ToList())
        {
            DiagnosticRows = frames.Count(frame => frame.Evidence?.DiagnosticCollectionActive == true),
            CpuUtility = frames.All(frame => frame.CpuUtility),
            CpuMethod = frames.Select(frame => frame.CpuMethod ?? (frame.CpuUtility ? "Utility" : "Busy")).Distinct().ToArray() is [var method] ? method : "Mixed",
            Metrics = RecordingMetrics.From(frames),
        };
    }

    private static double? Average(IEnumerable<double?> values)
    {
        var present = values.Where(Valid).Select(value => value!.Value).ToList();
        return present.Count == 0 ? null : present.Average();
    }

    private static bool Valid(double? value) => value is { } number && double.IsFinite(number) && number >= 0;

    internal static TimeSpan ObservationDuration(IReadOnlyList<RecordingFrame> frames)
    {
        var first = frames[0];
        var last = frames[^1];
        var interval = first.Evidence?.SampleSeconds is { } seconds && double.IsFinite(seconds) && seconds > 0
            ? seconds : 1;
        var elapsed = first.Evidence is { MonotonicMilliseconds: > 0 } start &&
            last.Evidence is { } end && end.MonotonicMilliseconds >= start.MonotonicMilliseconds
                ? (end.MonotonicMilliseconds - start.MonotonicMilliseconds) / 1000.0
                : Math.Max(0, (last.Time - first.Time).TotalSeconds);
        return TimeSpan.FromSeconds(elapsed + interval);
    }
}

public sealed record ComparisonRow(string Metric, string Before, string After, string Change, bool? Improved)
{
    public const string SummaryGroup = "Summary";
    public string Group { get; init; } = SummaryGroup;
    /// <summary>Changed by at least 10%, or present in only one recording.</summary>
    public bool Notable { get; init; }
}

public static class RecordingComparison
{
    public static IReadOnlyList<ComparisonRow> Compare(RecordingSummary before, RecordingSummary after)
    {
        ComparisonRow[] rows =
        [
            Row("Average frame / Present rate (/s)", before.AverageFps, after.AverageFps, "0", higherIsBetter: null),
            Row("1% low rate (/s)", before.AverageOnePercentLowFps, after.AverageOnePercentLowFps, "0", higherIsBetter: null),
            Row("Average latency (ms)", before.AverageLatencyMs, after.AverageLatencyMs, "0.0", higherIsBetter: false),
            Row("95th % latency (ms)", before.P95LatencyMs, after.P95LatencyMs, "0.0", higherIsBetter: false),
            Row("Hitches per minute", before.HitchesPerMinute, after.HitchesPerMinute, "0.0", higherIsBetter: false),
            Row("Wake delay (ms)", before.AverageWakeMs, after.AverageWakeMs, "0.00", higherIsBetter: false),
            Row("Longest driver interrupt (ms)", before.WorstDriverMs, after.WorstDriverMs, "0.00", higherIsBetter: false),
            Row("Samples with warnings (%)", before.ProblemSecondsPercent, after.ProblemSecondsPercent, "0", higherIsBetter: false),
        ];
        var all = rows.Concat(Details(before, after));
        if (before.CpuMethod != after.CpuMethod || before.CpuMethod == "Mixed")
        {
            all = new[] { new ComparisonRow("CPU method", before.CpuMethod, after.CpuMethod, "Changed; CPU rows not graded.", null) { Group = "CPU", Notable = true } }
                .Concat(all.Select(row => IsUtilityMetric(row.Metric) ? row with { Change = "--", Improved = null, Notable = false } : row));
        }
        if (before.DiagnosticRows == 0 && after.DiagnosticRows == 0) return all.ToArray();
        return new[] { new ComparisonRow("Samples with extra diagnostics running", before.DiagnosticRows.ToString(), after.DiagnosticRows.ToString(),
            "Extra tracing may affect measurements; differences are not graded.", null) }
            .Concat(all.Select(row => row with { Improved = null })).ToArray();
    }

    private static readonly HashSet<string> UtilityMetrics = ["Total CPU", "Busiest core", "CPU", "Process CPU"];

    /// <summary>Metric names carry a statistic suffix, e.g. "Total CPU (95th %)".</summary>
    private static bool IsUtilityMetric(string metric)
    {
        var suffix = metric.IndexOf(" (", StringComparison.Ordinal);
        return UtilityMetrics.Contains(suffix < 0 ? metric : metric[..suffix]);
    }

    private static readonly string[] GroupOrder =
        ["Frames & latency", "Responsiveness", "CPU", "GPU", "Memory", "Disk", "Network", "Kernel & drivers", "Driver: ", "Filter: ", "Board", RecordingMetrics.ProcessGroupPrefix];

    /// <summary>Every metric either recording has, grouped; within the process groups the biggest relative change comes first.</summary>
    private static IEnumerable<ComparisonRow> Details(RecordingSummary before, RecordingSummary after)
    {
        var old = before.Metrics.GroupBy(metric => (metric.Group, metric.Name)).ToDictionary(group => group.Key, group => group.First());
        var current = after.Metrics.GroupBy(metric => (metric.Group, metric.Name)).ToDictionary(group => group.Key, group => group.First());
        var groups = before.Metrics.Select(metric => (metric.Group, metric.Name))
            .Concat(after.Metrics.Select(metric => (metric.Group, metric.Name))).Distinct().GroupBy(key => key.Group);
        static int Rank(string group)
        {
            var index = Array.FindIndex(GroupOrder, prefix => prefix.EndsWith(' ') ? group.StartsWith(prefix, StringComparison.Ordinal) : group == prefix);
            return index < 0 ? GroupOrder.Length : index;
        }

        double Change(IEnumerable<(string Group, string Name)> group) => group
            .Select(key => old.TryGetValue(key, out var a) && current.TryGetValue(key, out var b)
                ? Math.Abs(b.Value - a.Value) / Math.Max(Math.Abs(a.Value), 1e-9)
                : 1)
            .DefaultIfEmpty(0).Max();

        var order = groups.OrderBy(group => Rank(group.Key))
            .ThenByDescending(group => Rank(group.Key) >= GroupOrder.Length - 3 ? Change(group) : 0)
            .ThenBy(group => group.Key, StringComparer.OrdinalIgnoreCase);
        foreach (var group in order)
        {
            foreach (var key in group)
            {
                yield return MetricRow(old.GetValueOrDefault(key), current.GetValueOrDefault(key));
            }
        }
    }

    private static ComparisonRow MetricRow(RecordingMetric? before, RecordingMetric? after)
    {
        var sample = (after ?? before)!;
        var beforeText = before?.Text ?? "--";
        var afterText = after?.Text ?? "--";
        if (before is null || after is null)
        {
            return new ComparisonRow(sample.Name, beforeText, afterText, before is null ? "new" : "gone", null)
                { Group = sample.Group, Notable = true };
        }

        if (beforeText == afterText)
        {
            return new ComparisonRow(sample.Name, beforeText, afterText, "same", null) { Group = sample.Group };
        }

        var delta = after.Value - before.Value;
        var relative = before.Value == 0 ? (delta == 0 ? 0 : double.PositiveInfinity) : delta / Math.Abs(before.Value);
        var percent = double.IsFinite(relative) && before.Value != 0 ? $" ({relative * 100:+0;-0;0}%)" : "";
        var deltaText = sample.IsData
            ? (delta >= 0 ? "+" : "") + ByteUnits.Size(delta) + sample.Unit
            : (delta >= 0 ? "+" : "") + ByteUnits.Quantity(delta, sample.Unit, sample.Format);
        // Suppress color for small deltas; this display threshold is not a statistical significance test.
        bool? improved = sample.HigherIsBetter is not { } higher || Math.Abs(relative) < 0.02 ? null : higher ? delta > 0 : delta < 0;
        return new ComparisonRow(sample.Name, beforeText, afterText, deltaText + percent, improved)
            { Group = sample.Group, Notable = Math.Abs(relative) >= 0.1 };
    }

    private static ComparisonRow Row(string metric, double? before, double? after, string format, bool? higherIsBetter)
    {
        string Text(double? value) => value?.ToString(format) ?? "--";
        if (before is not { } a || after is not { } b)
        {
            return new ComparisonRow(metric, Text(before), Text(after), "--", null);
        }

        var delta = b - a;
        var percent = a == 0 ? "" : $" ({delta / Math.Abs(a) * 100:+0;-0;0}%)";
        bool? improved = Math.Abs(delta) < 1e-9 || higherIsBetter is null ? null : higherIsBetter.Value ? delta > 0 : delta < 0;
        return new ComparisonRow(metric, Text(a), Text(b), $"{delta.ToString("+" + format + ";-" + format + ";" + format)}{percent}", improved);
    }
}
