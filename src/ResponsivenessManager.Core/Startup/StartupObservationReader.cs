using System.Text.Json;

namespace ResponsivenessManager.Core.Startup;

internal static class StartupObservationReader
{
    public static StartupCaptureResult Read(string directory, StartupCaptureResult capture)
    {
        var records = new List<StartupObservationRecord>();
        var warnings = new List<string>();
        foreach (var name in new[] { "memory", "usability" })
        {
            var path = Path.Combine(directory, name + ".jsonl");
            if (!File.Exists(path))
            {
                warnings.Add($"No {name} observation file was recorded; this evidence cannot be reconstructed.");
                continue;
            }
            if (!StartupInventoryReader.CanReadFile(File.GetAttributes(path)))
                throw new IOException("Observation file is offline, recalled or a reparse point.");
            if (new FileInfo(path).Length > 34L * 1024 * 1024)
                throw new InvalidDataException("Observation file exceeds its read bound.");
            using var reader = File.OpenText(path);
            var cleanEnd = false;
            while (reader.ReadLine() is { } line)
            {
                if (line.Length > 1024 * 1024 || records.Count >= 5000)
                    throw new InvalidDataException("Observation record limit exceeded.");
                try
                {
                    if (JsonSerializer.Deserialize<StartupObservationRecord>(line) is { } item)
                    {
                        records.Add(item);
                        cleanEnd |= item.CaptureId == capture.Id && item.Kind is ("collector-end" or "collector-limit");
                    }
                }
                catch (JsonException exception)
                {
                    warnings.Add($"An incomplete {name} observation record was rejected: {exception.Message}");
                    break;
                }
            }
            if (!cleanEnd) warnings.Add($"The {name} helper did not record a clean end; final samples and collection-overhead totals may be unavailable.");
        }
        foreach (var name in new[] { "memory-error.txt", "usability-error.txt" })
        {
            var path = Path.Combine(directory, name);
            if (File.Exists(path) && new FileInfo(path).Length < 64 * 1024 &&
                StartupInventoryReader.CanReadFile(File.GetAttributes(path)))
                warnings.Add($"Observation helper failure: {File.ReadAllText(path)}");
        }
        var result = Apply(capture, records);
        return result with { Warnings = result.Warnings.Concat(warnings).Distinct(StringComparer.Ordinal).ToArray() };
    }

    internal static StartupCaptureResult Apply(StartupCaptureResult capture, IEnumerable<StartupObservationRecord> records)
    {
        var memory = capture.Processes.ToDictionary(process => process.Id, _ => new List<StartupProcessMemorySample>());
        var byPid = capture.Processes.GroupBy(process => process.ProcessId)
            .ToDictionary(group => group.Key, group => group.ToArray());
        var system = new List<StartupSystemMemorySample>();
        var milestones = new List<StartupMilestone>();
        var shell = new List<StartupShellResponse>();
        var warnings = new HashSet<string>(capture.Warnings, StringComparer.Ordinal);
        var memoryCount = 0;
        foreach (var record in records)
        {
            var offset = (record.TimeUtc - capture.StartedUtc).TotalSeconds;
            if (record.CaptureId != capture.Id || record.BootRecordId <= 0 ||
                Math.Abs((record.BootUtc - capture.StartedUtc).TotalSeconds) > 5 ||
                capture.DurationSeconds is not { } duration || !double.IsFinite(offset) || offset < 0 || offset > duration)
            {
                warnings.Add("An observation with mismatched capture, boot clock or time coverage was rejected.");
                continue;
            }
            if (record.Kind == "memory")
            {
                system.Add(new(offset, record.AvailableBytes, record.PhysicalTotalBytes, record.CommitBytes,
                    record.CommitLimitBytes, record.CpuPercent, record.CollectionMilliseconds)
                    { DiskActivePercent = record.DiskActivePercent });
                foreach (var item in record.Processes)
                {
                    if (++memoryCount > 150_000) { warnings.Add("Process-memory analysis reached its sample limit."); break; }
                    if (!byPid.TryGetValue(item.ProcessId, out var processes)) continue;
                    var candidates = processes.Where(process =>
                        (process.PresentAtTraceStart ? item.CreatedUtc <= capture.StartedUtc :
                            Math.Abs((item.CreatedUtc - capture.StartedUtc).TotalSeconds - process.LaunchSeconds) <= 1) &&
                        process.LaunchSeconds <= offset && (process.ExitSeconds is null || process.ExitSeconds >= offset)).ToArray();
                    if (candidates.Length != 1) continue;
                    memory[candidates[0].Id].Add(new(offset, item.PrivateCommitBytes, item.WorkingSetBytes, item.PrivateWorkingSetBytes));
                }
                if (record.Detail is not null) warnings.Add(record.Detail);
            }
            else if (record.Kind == "collector-start")
                milestones.Add(new(record.Detail?.StartsWith("memory ", StringComparison.Ordinal) == true ? "Memory observations started" : "Shell observations started",
                    offset, "Bounded observation helper / correlated UTC", record.Detail ?? ""));
            else if (record.Kind == "collector-limit" || record.Kind == "collector-end")
                warnings.Add(record.Detail ?? "Observation helper ended.");
            else if (record.SessionId == capture.SessionId)
            {
                if (record.Kind == "shell-response")
                    shell.Add(new(offset, record.ResponseMilliseconds, record.Detail ?? ""));
                else if (record.Kind is "shell-responsive" or "user-usable")
                    milestones.Add(new(record.Kind == "user-usable" ? "User marked desktop usable" : "Shell probe responsive",
                        offset, "Owner-session observation / correlated UTC", record.Detail ?? ""));
            }
        }
        var fallbackSettled = capture is { SettledAfterSeconds: null, EventsLost: > 0, LogonOffsetSeconds: { } logon }
            ? FirstQuietPostLogonWindow(system, logon)
            : null;
        if (fallbackSettled is not null)
        {
            warnings.Remove(StartupCaptureAnalyzer.SettledTraceLossWarning);
            warnings.Add("Independent counters: 10 seconds below 10% CPU and busiest-disk activity after sign-in.\nStartup launches unverified.");
        }
        return capture with
        {
            SettledAfterSeconds = capture.SettledAfterSeconds ?? fallbackSettled,
            SettledFromResourceObservations = capture.SettledFromResourceObservations || fallbackSettled is not null,
            Processes = capture.Processes.Select(process => process with { Memory = memory[process.Id].OrderBy(item => item.OffsetSeconds).ToArray() }).ToArray(),
            SystemMemory = system.OrderBy(item => item.OffsetSeconds).ToArray(),
            Milestones = milestones.OrderBy(item => item.OffsetSeconds).ToArray(),
            ShellResponses = shell.OrderBy(item => item.OffsetSeconds).ToArray(),
            Warnings = warnings.ToArray()
        };
    }

    private static double? FirstQuietPostLogonWindow(List<StartupSystemMemorySample> samples, double logon)
    {
        double? quietStart = null;
        for (int index = 1; index < samples.Count; index++)
        {
            double previous = samples[index - 1].OffsetSeconds;
            var sample = samples[index];
            double interval = sample.OffsetSeconds - previous;
            if (previous < logon || interval is < 0.75 or > 1.25 ||
                sample.CpuPercent is not (>= 0 and < 10) || sample.DiskActivePercent is not (>= 0 and < 10))
            {
                quietStart = null;
                continue;
            }
            quietStart ??= previous;
            if (sample.OffsetSeconds - quietStart >= 10)
                return sample.OffsetSeconds;
        }
        return null;
    }
}
