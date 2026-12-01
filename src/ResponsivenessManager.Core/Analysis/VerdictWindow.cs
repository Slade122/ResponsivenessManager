namespace ResponsivenessManager.Core.Analysis;

public sealed record VerdictObservation(long Milliseconds, DateTime Time, Verdict Verdict);

/// <summary>Retains individual verdicts for the current target without combining unrelated evidence.</summary>
public sealed class VerdictWindow
{
    private const long WindowMilliseconds = 5000;
    private readonly Queue<VerdictObservation> observations = new();
    private (int? ProcessId, long? CreateTime) target;
    private long? lastTimestamp;

    public void Observe(long milliseconds, DateTime time, int? processId, long? createTime, Verdict verdict)
    {
        var currentTarget = (processId, createTime);
        if (lastTimestamp is null || currentTarget != target || milliseconds < lastTimestamp)
        {
            observations.Clear();
            target = currentTarget;
            lastTimestamp = null;
        }

        if (milliseconds == lastTimestamp) return;
        lastTimestamp = milliseconds;
        observations.Enqueue(new VerdictObservation(milliseconds, time, verdict));
        while (observations.TryPeek(out var oldest) && milliseconds - oldest.Milliseconds >= WindowMilliseconds)
            observations.Dequeue();
    }

    public VerdictObservation? Worst() => observations
        .OrderByDescending(observation => observation.Verdict.Severity)
        .ThenByDescending(observation => observation.Verdict.Level)
        .ThenByDescending(observation => observation.Milliseconds)
        .FirstOrDefault();
}
