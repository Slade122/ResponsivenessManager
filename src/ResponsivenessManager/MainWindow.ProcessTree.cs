using Microsoft.UI.Xaml;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Analysis;
using ResponsivenessManager.Core.ResourceMonitor;
using ResponsivenessManager.ViewModels;

namespace ResponsivenessManager;

public sealed partial class MainWindow
{
    private readonly HashSet<string> expandedProcessTree = [];
    private readonly HashSet<string> collapsedProcessSessions = [];

    private void ProcessTreeToggle_Click(object sender, RoutedEventArgs e)
    {
        RefreshProcesses();
        UpdateProcessCommands();
    }

    private void ApplyProcessTree(IReadOnlyList<ProcessRow> rows, string filter, bool showAll, bool pinned)
    {
        var sessions = ProcessTree.Build(rows);
        expandedProcessTree.IntersectWith(rows.Select(ProcessTree.ProcessKey));
        collapsedProcessSessions.IntersectWith(sessions.Select(ProcessTree.SessionKey));
        Func<ProcessRow, bool>? matches = filter.Length > 0 ? row => MatchesFilter(row, filter) :
            showAll ? null : row => IsInteresting(row) || impacts.GetValueOrDefault(row.ProcessId).Score >= ResponsivenessImpact.DisplayFloor;
        var visible = ProcessTree.Flatten(sessions, SortTreeNodes, expandedProcessTree, collapsedProcessSessions,
            matches, forceExpand: filter.Length > 0);

        var selectedGroupKey = selectedProcessId is null && ProcessList.SelectedItem is ProcessItem { Row: null } selected
            ? selected.TreeKey : null;
        suppressSelection = true;
        try
        {
            Resize(processes, visible.Count, () => new ProcessItem());
            var selectedIndex = -1;
            for (var index = 0; index < visible.Count; index++)
            {
                var item = visible[index];
                processes[index].UpdateTree(item.Key, item.Label, item.Depth, item.HasChildren, item.Expanded, item.Totals,
                    item.Process, pinned, item.Process is { } row ? impacts.GetValueOrDefault(row.ProcessId) : default, item.Detail);
                if (item.Process is { } processRow) processes[index].UpdateGpuMemory(processRow, processGpuMemoryAdapters);
                if (item.Process is { } process && process.ProcessId == selectedProcessId) selectedIndex = index;
                else if (item.Process is null && item.Key == selectedGroupKey) selectedIndex = index;
            }
            if (ProcessList.SelectedIndex != selectedIndex) ProcessList.SelectedIndex = selectedIndex;
        }
        finally { suppressSelection = false; }
        var matchingCount = rows.Count(row => filter.Length > 0 ? MatchesFilter(row, filter) :
            showAll || IsInteresting(row) || impacts.GetValueOrDefault(row.ProcessId).Score >= ResponsivenessImpact.DisplayFloor);
        UpdateProcessStatus(matchingCount, rows.Count, filter);
        if (visible.Count > 0)
            ProcessCountText.Text += " · group rows show totals";
        QueueColumnFit(processColumns);
        UpdateProcessCommands();
    }

    private IEnumerable<ProcessTreeNode> SortTreeNodes(IReadOnlyList<ProcessTreeNode> nodes)
    {
        var byId = nodes.ToDictionary(node => node.Row.ProcessId);
        var totals = nodes.ToDictionary(node => node.Row.ProcessId, node => node.Totals);
        var groups = nodes.Where(node => node.Children.Count > 0).Select(node => node.Row.ProcessId).ToHashSet();
        return Sort(nodes.Select(node => node.Row), totals, groups).Select(row => byId[row.ProcessId]);
    }

    private void ProcessTreeExpand_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ProcessItem item } || item.TreeKey.Length == 0) return;
        var set = item.TreeKey.StartsWith("session:", StringComparison.Ordinal) ? collapsedProcessSessions : expandedProcessTree;
        if (!set.Add(item.TreeKey)) set.Remove(item.TreeKey);
        RefreshProcesses();
    }
}
