namespace ResponsivenessManager.Core.ResourceMonitor;

public sealed record ProcessTreeTotals(double CpuPercent, long WorkingSetBytes, long PrivateBytes,
    double? ReadMBps, double? WriteMBps, double? ReceiveMbps, double? SendMbps, int Count)
{
    public static ProcessTreeTotals For(ProcessRow row) => new(row.CpuPercent, row.WorkingSetBytes, row.PrivateBytes,
        row.DiskReadRateMBps, row.DiskWriteRateMBps, row.NetworkReceiveRateMbps, row.NetworkSendRateMbps, 1);

    public ProcessTreeTotals Add(ProcessTreeTotals other) => new(CpuPercent + other.CpuPercent,
        WorkingSetBytes + other.WorkingSetBytes, PrivateBytes + other.PrivateBytes,
        AddAvailable(ReadMBps, other.ReadMBps), AddAvailable(WriteMBps, other.WriteMBps),
        AddAvailable(ReceiveMbps, other.ReceiveMbps), AddAvailable(SendMbps, other.SendMbps), Count + other.Count);

    private static double? AddAvailable(double? left, double? right) =>
        left is { } a && right is { } b ? a + b : null;
}

public sealed class ProcessTreeNode(ProcessRow row)
{
    public ProcessRow Row { get; } = row;
    public List<ProcessTreeNode> Children { get; } = [];
    public ProcessTreeTotals Totals { get; internal set; } = ProcessTreeTotals.For(row);
}

public sealed record ProcessTreeSession(int? SessionId, IReadOnlyList<ProcessTreeNode> Roots, ProcessTreeTotals Totals);

public sealed record ProcessTreeDisplayRow(string Key, string Label, string? Detail, int Depth, bool HasChildren, bool Expanded,
    ProcessTreeTotals Totals, ProcessRow? Process);

public static class ProcessTree
{
    public static string ProcessKey(ProcessRow row) => $"process:{row.ProcessId}:{row.CreateTime}";
    public static string SessionKey(ProcessTreeSession session) => $"session:{session.SessionId?.ToString() ?? "unknown"}";

    public static IReadOnlyList<ProcessTreeDisplayRow> Flatten(IReadOnlyList<ProcessTreeSession> sessions,
        Func<IReadOnlyList<ProcessTreeNode>, IEnumerable<ProcessTreeNode>> sort,
        IReadOnlySet<string> expanded, IReadOnlySet<string> collapsedSessions,
        Func<ProcessRow, bool>? matches = null, bool forceExpand = false)
    {
        var visible = new List<ProcessTreeDisplayRow>();
        foreach (var session in sessions)
        {
            var included = new HashSet<int>();
            if (matches is not null)
            {
                var pending = new Stack<(ProcessTreeNode Node, bool Visited)>();
                foreach (var root in session.Roots) pending.Push((root, false));
                while (pending.TryPop(out var entry))
                {
                    if (!entry.Visited)
                    {
                        pending.Push((entry.Node, true));
                        foreach (var child in entry.Node.Children) pending.Push((child, false));
                    }
                    else if (matches(entry.Node.Row) || entry.Node.Children.Any(child => included.Contains(child.Row.ProcessId)))
                        included.Add(entry.Node.Row.ProcessId);
                }
                if (included.Count == 0) continue;
            }

            var sessionKey = SessionKey(session);
            var sessionExpanded = forceExpand || !collapsedSessions.Contains(sessionKey);
            visible.Add(new(sessionKey, session.SessionId is { } id ? $"Session {id}" : "Unknown session", null,
                0, !forceExpand, sessionExpanded, session.Totals, null));
            if (!sessionExpanded) continue;
            var stack = new Stack<(ProcessTreeNode Node, int Depth)>();
            foreach (var root in sort(session.Roots).Reverse()) stack.Push((root, 1));
            while (stack.TryPop(out var entry))
            {
                var node = entry.Node;
                if (matches is not null && !included.Contains(node.Row.ProcessId)) continue;
                var key = ProcessKey(node.Row);
                if (node.Children.Count == 0)
                {
                    visible.Add(new(key, node.Row.Name, null, entry.Depth, false, false,
                        ProcessTreeTotals.For(node.Row), node.Row));
                    continue;
                }

                var groupExpanded = forceExpand || expanded.Contains(key);
                visible.Add(new(key, node.Row.Name,
                    $"{node.Row.ProcessId} · {node.Totals.Count:N0} processes", entry.Depth,
                    !forceExpand, groupExpanded, node.Totals, null));
                if (!groupExpanded) continue;
                visible.Add(new("self:" + key, node.Row.Name, null, entry.Depth + 1, false, false,
                    ProcessTreeTotals.For(node.Row), node.Row));
                foreach (var child in sort(node.Children).Reverse()) stack.Push((child, entry.Depth + 1));
            }
        }
        return visible;
    }

    public static IReadOnlyList<ProcessTreeSession> Build(IReadOnlyList<ProcessRow> rows)
    {
        var result = new List<ProcessTreeSession>();
        foreach (var group in rows.GroupBy(row => row.SessionId).OrderBy(group => group.Key))
        {
            var nodes = group.ToDictionary(row => row.ProcessId, row => new ProcessTreeNode(row));
            var roots = new List<ProcessTreeNode>();
            foreach (var node in nodes.Values)
            {
                var row = node.Row;
                if (row.ParentProcessId != row.ProcessId && row.CreateTime > 0 &&
                    nodes.TryGetValue(row.ParentProcessId, out var parent) &&
                    parent.Row.CreateTime > 0 && parent.Row.CreateTime < row.CreateTime)
                    parent.Children.Add(node);
                else
                    roots.Add(node);
            }

            var ordered = nodes.Values.OrderByDescending(node => node.Row.CreateTime).ToArray();
            foreach (var node in ordered)
                foreach (var child in node.Children)
                    node.Totals = node.Totals.Add(child.Totals);

            var totals = new ProcessTreeTotals(0, 0, 0, 0, 0, 0, 0, 0);
            foreach (var root in roots) totals = totals.Add(root.Totals);
            result.Add(new(group.Key, roots, totals));
        }
        return result;
    }
}
