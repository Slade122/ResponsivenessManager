namespace ResponsivenessManager.Core.Startup;

public sealed record StartupBootBaseline(int Count, double? MainPathMilliseconds, double? PostBootMilliseconds);
public sealed record StartupProcessCosts(double? CpuMilliseconds, long? ReadBytes, long? WriteBytes);

public static class StartupHistory
{
    public static StartupProcessCosts ProcessCosts(StartupCaptureResult? capture)
    {
        var processes = capture?.Processes.Where(process => process.StartupEntryId is not null).ToArray() ?? [];
        if (processes.Length == 0) return new(null, null, null);
        return new(processes.All(process => process.CpuMilliseconds is not null) ? processes.Sum(process => process.CpuMilliseconds!.Value) : null,
            processes.All(process => process.ReadBytes is not null) ? processes.Sum(process => process.ReadBytes!.Value) : null,
            processes.All(process => process.WriteBytes is not null) ? processes.Sum(process => process.WriteBytes!.Value) : null);
    }

    public static (int Added, int Removed, int Changed)? ConfigurationChanges(StartupCaptureResult current, IEnumerable<StartupCaptureResult> history)
    {
        var kind = current.Boot?.BootKind ?? current.BootKind;
        if (kind is "Unknown" or "Resume" || current.Partial || current.EventsLost > 0 || current.UserSid is null) return null;
        var previous = history.Where(capture => capture.Id != current.Id && capture.StartedUtc < current.StartedUtc &&
            (capture.Boot?.BootKind ?? capture.BootKind) == kind && capture.UserSid == current.UserSid &&
            capture.CpuMethod == current.CpuMethod && capture.TimingOrigin == current.TimingOrigin &&
            !capture.Partial && capture.EventsLost == 0).OrderByDescending(capture => capture.StartedUtc).FirstOrDefault();
        if (previous is null) return null;
        var old = previous.Inventory.DistinctBy(entry => entry.Id).ToDictionary(entry => entry.Id);
        var next = current.Inventory.DistinctBy(entry => entry.Id).ToDictionary(entry => entry.Id);
        return (next.Keys.Count(key => !old.ContainsKey(key)), old.Keys.Count(key => !next.ContainsKey(key)),
            next.Count(pair => old.TryGetValue(pair.Key, out var entry) &&
                (pair.Value.Command != entry.Command || pair.Value.Enabled != entry.Enabled || pair.Value.Trigger != entry.Trigger)));
    }

    public static StartupBootBaseline Baseline(StartupBootRecord selected, IEnumerable<StartupBootRecord> history)
    {
        if (selected.BootKind is "Unknown" or "Resume") return new(0, null, null);
        var records = history.Where(boot => boot.Id != selected.Id && boot.BootKind == selected.BootKind &&
            (boot.BootStartUtc ?? boot.ReportedUtc) < (selected.BootStartUtc ?? selected.ReportedUtc))
            .OrderByDescending(boot => boot.BootStartUtc ?? boot.ReportedUtc).Take(5).ToArray();
        return new(records.Length, Median(records.Select(boot => boot.MainPathMilliseconds)),
            Median(records.Select(boot => boot.PostBootMilliseconds)));
    }

    private static double? Median(IEnumerable<double?> values)
    {
        var numbers = values.OfType<double>().Where(value => double.IsFinite(value) && value >= 0).Order().ToArray();
        if (numbers.Length == 0) return null;
        var middle = numbers.Length / 2;
        return numbers.Length % 2 == 0 ? (numbers[middle - 1] + numbers[middle]) / 2 : numbers[middle];
    }
}
