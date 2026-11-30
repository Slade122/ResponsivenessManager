namespace ResponsivenessManager.Core.ResourceMonitor;

public sealed class RecentResourceProcesses
{
    private const int Capacity = 512;
    private const long LifetimeMilliseconds = 60_000;
    private readonly LinkedList<(ProcessRow Process, long Seen)> recency = [];
    private readonly Dictionary<(int Pid, long Created), LinkedListNode<(ProcessRow Process, long Seen)>> entries = [];

    public void Observe(ProcessRow process, double usage, long milliseconds)
    {
        if (process.ProcessId <= 0 || process.CreateTime <= 0 || usage <= 0 || !double.IsFinite(usage)) return;
        var key = (process.ProcessId, process.CreateTime);
        if (entries.TryGetValue(key, out var node))
        {
            if (node.Value.Seen >= milliseconds) return;
            recency.Remove(node);
            node.Value = (process, milliseconds);
            recency.AddFirst(node);
        }
        else
        {
            entries.Add(key, recency.AddFirst((process, milliseconds)));
            if (entries.Count > Capacity) RemoveOldest();
        }
    }

    public IReadOnlyList<ProcessRow> Read(long milliseconds, IReadOnlyList<ProcessRow> active)
    {
        var activeKeys = active.Select(process => (process.ProcessId, process.CreateTime)).ToHashSet();
        return recency.Where(entry => entry.Seen <= milliseconds && milliseconds - entry.Seen < LifetimeMilliseconds &&
            !activeKeys.Contains((entry.Process.ProcessId, entry.Process.CreateTime)))
            .Select(entry => entry.Process).ToArray();
    }

    public bool Prune(long milliseconds)
    {
        while (recency.Last is { } last && milliseconds - last.Value.Seen >= LifetimeMilliseconds) RemoveOldest();
        return entries.Count > 0;
    }

    private void RemoveOldest()
    {
        var process = recency.Last!.Value.Process;
        entries.Remove((process.ProcessId, process.CreateTime));
        recency.RemoveLast();
    }
}
