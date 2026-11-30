using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Recording;

namespace ResponsivenessManager.Core.ResourceMonitor;

public enum CpuProcessMetric { Total, User, Kernel, Busy }

public static class CpuProcessUsage
{
    public static IReadOnlyList<ProcessRow> Top(IEnumerable<ProcessRow> processes, int count, CpuProcessMetric metric)
    {
        if (count < 1) throw new ArgumentOutOfRangeException(nameof(count));
        double? Value(ProcessRow process) => metric switch
        {
            CpuProcessMetric.User => process.UserCpuPercent,
            CpuProcessMetric.Kernel => process.KernelCpuPercent,
            CpuProcessMetric.Busy => process.BusyCpuPercent,
            _ => process.CpuPercent,
        };
        return processes.Where(process => Value(process) is >= 0 and var value && double.IsFinite(value))
            .OrderByDescending(Value).ThenBy(process => process.ProcessId).Take(count).ToArray();
    }

    public static IReadOnlyList<ProcessSample> Family(ProcessIdentity root, IReadOnlyList<ProcessSample> processes)
    {
        var byId = processes.ToDictionary(process => process.ProcessId);
        if (!byId.TryGetValue(root.ProcessId, out var selected) || selected.CreateTime != root.CreateTime) return [];
        var included = new HashSet<int> { root.ProcessId };
        var children = processes.ToLookup(process => process.ParentProcessId);
        var pending = new Queue<ProcessSample>();
        pending.Enqueue(selected);
        while (pending.TryDequeue(out var parent))
            foreach (var child in children[parent.ProcessId])
                if (child.CreateTime >= parent.CreateTime && included.Add(child.ProcessId)) pending.Enqueue(child);
        return processes.Where(process => included.Contains(process.ProcessId)).ToArray();
    }
}
