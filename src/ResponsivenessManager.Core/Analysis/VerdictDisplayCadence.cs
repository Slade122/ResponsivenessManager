namespace ResponsivenessManager.Core.Analysis;

/// <summary>Limits changes to the displayed verdict without changing recorded evidence.</summary>
public sealed class VerdictDisplayCadence
{
    private const long IntervalMilliseconds = 2000;
    private long? lastUpdate;
    private (int? ProcessId, long? CreateTime) target;
    private bool hung;

    public bool ShouldUpdate(long milliseconds, int? processId, long? createTime, bool isHung)
    {
        var currentTarget = (processId, createTime);
        if (lastUpdate is null || currentTarget != target || (isHung && !hung) ||
            milliseconds < lastUpdate || milliseconds - lastUpdate >= IntervalMilliseconds)
        {
            lastUpdate = milliseconds;
            target = currentTarget;
            hung = isHung;
            return true;
        }

        hung = isHung;
        return false;
    }
}
