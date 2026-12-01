namespace ResponsivenessManager.Core.Analysis;

/// <summary>UI-thread state for a verdict display awaiting a particular target request.</summary>
public sealed class TargetVerdictDisplay
{
    private VerdictWindow window = new();
    private VerdictDisplayCadence cadence = new();
    private long requestVersion;

    public void Request(long version)
    {
        requestVersion = version;
        window = new();
        cadence = new();
    }

    public bool Accepts(MonitorSnapshot snapshot) => TargetSelection.Matches(requestVersion, snapshot.TargetRequestVersion);

    public void Observe(MonitorSnapshot snapshot)
    {
        if (!Accepts(snapshot)) return;
        var target = snapshot.Processes.FirstOrDefault(row => row.IsTarget);
        window.Observe(snapshot.MonotonicMilliseconds, snapshot.Time, snapshot.Target?.ProcessId,
            target?.CreateTime, snapshot.Verdict);
    }

    public VerdictObservation? Update(MonitorSnapshot snapshot)
    {
        if (!Accepts(snapshot)) return null;
        Observe(snapshot);
        var target = snapshot.Processes.FirstOrDefault(row => row.IsTarget);
        return cadence.ShouldUpdate(snapshot.MonotonicMilliseconds, snapshot.Target?.ProcessId,
            target?.CreateTime, target?.Hung == true) ? window.Worst() : null;
    }
}
