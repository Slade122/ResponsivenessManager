namespace ResponsivenessManager.Core;

/// <summary>Serializes target requests with sampler acknowledgements, including repeated requests for the same PID.</summary>
public sealed class TargetSelection
{
    public sealed record Request(long Version, int? ProcessId);

    private readonly object gate = new();
    private Request current = new(0, null);

    public Request Capture()
    {
        lock (gate) return current;
    }

    public Request Set(int? processId)
    {
        if (processId <= 0) throw new ArgumentOutOfRangeException(nameof(processId));
        lock (gate) return current = new Request(checked(current.Version + 1), processId);
    }

    /// <summary>Clear only the exact request sampled, not a later request for the same PID.</summary>
    public Request ClearExited(Request sampled)
    {
        lock (gate)
        {
            if (ReferenceEquals(current, sampled) && sampled.ProcessId is not null)
                return current = new Request(sampled.Version, null);
            return sampled;
        }
    }

    public static bool Matches(long requestedVersion, long snapshotVersion) => requestedVersion == snapshotVersion;
}
