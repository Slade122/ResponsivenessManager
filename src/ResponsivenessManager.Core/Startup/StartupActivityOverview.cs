namespace ResponsivenessManager.Core.Startup;

public sealed record StartupActivityGroup(
    string Id,
    string Name,
    StartupProcessObservation[] Processes,
    StartupProcessActivity[] Activity,
    double? CpuMilliseconds,
    long? ReadBytes,
    long? WriteBytes);

public static class StartupActivityOverview
{
    public static StartupActivityGroup[] Build(StartupCaptureResult capture, bool matchedOnly)
    {
        ArgumentNullException.ThrowIfNull(capture);
        var entries = capture.Inventory.ToDictionary(entry => entry.Id, StringComparer.Ordinal);
        return capture.Processes
            .Where(process => !matchedOnly || process.StartupEntryId is { } entryId &&
                (!entries.TryGetValue(entryId, out var entry) || !entry.IsService))
            .GroupBy(process => matchedOnly ? process.StartupEntryId! : process.Id, StringComparer.Ordinal)
            .Select(group =>
            {
                var processes = group.ToArray();
                var first = processes[0];
                var name = matchedOnly && entries.TryGetValue(group.Key, out var entry)
                    ? entry.Name : Path.GetFileName(first.Image);
                if (string.IsNullOrWhiteSpace(name)) name = $"PID {first.ProcessId}";
                var activity = processes.SelectMany(process => process.Activity)
                    .GroupBy(item => item.OffsetSeconds)
                    .OrderBy(item => item.Key)
                    .Select(items =>
                    {
                        var values = items.ToArray();
                        return new StartupProcessActivity(items.Key,
                            processes.All(process => process.CpuMilliseconds is not null) &&
                                values.All(value => value.CpuMilliseconds is not null)
                                    ? values.Sum(value => value.CpuMilliseconds!.Value) : null,
                            processes.All(process => process.ReadBytes is not null) &&
                                values.All(value => value.ReadBytes is not null)
                                    ? SumBytes(values.Select(value => value.ReadBytes!.Value)) : null,
                            processes.All(process => process.WriteBytes is not null) &&
                                values.All(value => value.WriteBytes is not null)
                                    ? SumBytes(values.Select(value => value.WriteBytes!.Value)) : null);
                    }).ToArray();
                return new StartupActivityGroup(group.Key, name, processes, activity,
                    processes.All(process => process.CpuMilliseconds is not null)
                        ? processes.Sum(process => process.CpuMilliseconds!.Value) : null,
                    processes.All(process => process.ReadBytes is not null)
                        ? SumBytes(processes.Select(process => process.ReadBytes!.Value)) : null,
                    processes.All(process => process.WriteBytes is not null)
                        ? SumBytes(processes.Select(process => process.WriteBytes!.Value)) : null);
            })
            .OrderByDescending(group => group.CpuMilliseconds)
            .ThenBy(group => group.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static long SumBytes(IEnumerable<long> values)
    {
        var total = 0L;
        foreach (var value in values)
            total = value > long.MaxValue - total ? long.MaxValue : total + value;
        return total;
    }
}
