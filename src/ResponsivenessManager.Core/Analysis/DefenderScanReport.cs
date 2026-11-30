using System.Text.Json;

namespace ResponsivenessManager.Core.Analysis;

public sealed record DefenderScanCost(string Path, long Count, double TotalMs, double MaximumMs);
public sealed record DefenderScanInterval(int? ProcessId, DateTime Start, DateTime End);

public sealed record DefenderScanReport(
    long ScanCount,
    long SkippedCount,
    double TotalMs,
    double MaximumMs,
    IReadOnlyList<DefenderScanCost> Files,
    IReadOnlyList<DefenderScanCost> Processes,
    IReadOnlyList<DefenderScanInterval> LongestScans,
    DateTime Start,
    DateTime End)
{
    public static DefenderScanReport Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var overview = root.GetProperty("Overview");
        var count = Number(overview, "RealTimeScans");
        var skipped = Number(overview, "SkipScanCount");
        if (skipped > count) throw new JsonException("Skipped scan count exceeds the recorded scan count.");
        var reportStart = FileTime(overview, "StartTime");
        var reportEnd = FileTime(overview, "EndTime");
        if (reportEnd < reportStart) throw new JsonException("Defender recording end precedes its start.");

        return new(count, skipped, Milliseconds(overview, "RealTimeScansDuration"),
            Milliseconds(overview, "MaxScanDuration"),
            Costs("TopFiles", "Path"), Costs("TopProcesses", "ProcessPath"),
            Entries("TopScans").Select(scan =>
            {
                var start = FileTime(scan, "StartTime");
                var end = FileTime(scan, "EndTime");
                if (end < start) throw new JsonException("Defender scan end precedes its start.");
                var id = scan.TryGetProperty("ProcessId", out var processId) ? processId.GetInt32() : (int?)null;
                if (id < 0) throw new JsonException("Invalid Defender process ID.");
                return new DefenderScanInterval(id, start, end);
            }).ToArray(), reportStart, reportEnd);

        IEnumerable<JsonElement> Entries(string name)
        {
            var value = root.GetProperty(name);
            return value.ValueKind switch
            {
                JsonValueKind.Null => [],
                JsonValueKind.Array => value.EnumerateArray().ToArray(),
                _ => throw new JsonException($"Unexpected Defender report collection: {name}."),
            };
        }

        DefenderScanCost[] Costs(string name, string pathProperty) =>
            Entries(name).Select(item => new DefenderScanCost(
                item.GetProperty(pathProperty).GetString() ?? "(unattributed)",
                Number(item, "Count"), Milliseconds(item, "TotalDuration"), Milliseconds(item, "MaxDuration")))
                .OrderByDescending(item => item.TotalMs).ToArray();
    }

    public int CountOverlappingHitches(IEnumerable<HitchEvent> hitches) =>
        hitches.Count(hitch => double.IsFinite(hitch.FrameMs) && hitch.FrameMs > 0 &&
            LongestScans.Any(scan => scan.ProcessId == hitch.ProcessId &&
                scan.Start < hitch.Time && scan.End > hitch.Time.AddMilliseconds(-hitch.FrameMs)));

    // The native -Raw report uses 100 ns units, including durations, not microseconds.
    private static double Milliseconds(JsonElement element, string property) =>
        Number(element, property) / (double)TimeSpan.TicksPerMillisecond;

    private static long Number(JsonElement element, string property)
    {
        var value = element.GetProperty(property).GetInt64();
        return value >= 0 ? value : throw new JsonException($"Negative Defender report value: {property}.");
    }

    private static DateTime FileTime(JsonElement element, string property)
    {
        var value = Number(element, property);
        try { return DateTime.FromFileTime(value); }
        catch (ArgumentOutOfRangeException exception) { throw new JsonException("Invalid Defender scan timestamp.", exception); }
    }
}
