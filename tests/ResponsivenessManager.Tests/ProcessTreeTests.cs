using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.ResourceMonitor;

namespace ResponsivenessManager.Tests;

public sealed class ProcessTreeTests
{
    [Fact]
    public void SamplerReportsTheCurrentProcessSession()
    {
        using var sampler = new ProcessSampler();
        _ = sampler.Sample();
        Thread.Sleep(30);
        var current = Assert.Single(sampler.Sample(), sample => sample.ProcessId == Environment.ProcessId);
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        Assert.Equal(process.SessionId, current.SessionId);
    }

    [Fact]
    public void RollsDescendantsIntoParentsAndSessions()
    {
        var sessions = ProcessTree.Build([
            Row(3, 2, 30, 1, 3), Row(1, 0, 10, 1, 1), Row(2, 1, 20, 1, 2),
            Row(4, 1, 40, 2, 4)
        ]);
        var first = Assert.Single(sessions, session => session.SessionId == 1);
        var root = Assert.Single(first.Roots);
        Assert.Equal(6, root.Totals.CpuPercent);
        Assert.Equal(600, root.Totals.PrivateBytes);
        Assert.Equal(3, root.Totals.Count);
        Assert.Equal(5, Assert.Single(root.Children).Totals.CpuPercent);
        Assert.Equal(4, Assert.Single(Assert.Single(sessions, session => session.SessionId == 2).Roots).Row.ProcessId);
    }

    [Fact]
    public void ReusedOrUnknownParentIdentityIsNotAttached()
    {
        var session = Assert.Single(ProcessTree.Build([
            Row(1, 2, 30, 1, 1), Row(2, 1, 20, 1, 1), Row(3, 2, 0, 1, 1)
        ]));
        Assert.Equal(2, session.Roots.Count);
        Assert.Single(Assert.Single(session.Roots, root => root.Row.ProcessId == 2).Children);
        Assert.Equal(3, session.Totals.Count);
    }

    [Fact]
    public void MissingRatesStayUnavailableForEntireSubtree()
    {
        var root = Assert.Single(Assert.Single(ProcessTree.Build([
            Row(1, 0, 10, 1, 1) with { KernelCountersAvailable = true, KernelSampleSeconds = 1, DiskReadMBps = 3 },
            Row(2, 1, 20, 1, 1)
        ])).Roots);
        Assert.Null(root.Totals.ReadMBps);
    }

    [Fact]
    public void ExpandedGroupSeparatesTotalFromParentAndChildProcesses()
    {
        var parent = Row(1, 0, 10, 1, 1) with
        {
            KernelCountersAvailable = true, KernelSampleSeconds = 1, DiskReadMBps = 3
        };
        var child = Row(2, 1, 20, 1, 2) with
        {
            KernelCountersAvailable = true, KernelSampleSeconds = 1, DiskReadMBps = 5
        };
        var display = ProcessTree.Flatten(ProcessTree.Build([parent, child]), nodes => nodes,
            new HashSet<string> { ProcessTree.ProcessKey(parent) }, new HashSet<string>());

        Assert.Equal(4, display.Count);
        Assert.Null(display[1].Process);
        Assert.Equal(parent.Name, display[1].Label);
        Assert.Equal("1 · 2 processes", display[1].Detail);
        Assert.Equal(3, display[1].Totals.CpuPercent);
        Assert.Equal(8, display[1].Totals.ReadMBps);
        Assert.Equal(parent, display[2].Process);
        Assert.Equal(1, display[2].Totals.CpuPercent);
        Assert.Equal(3, display[2].Totals.ReadMBps);
        Assert.Equal(child, display[3].Process);
        Assert.Equal(2, display[3].Totals.CpuPercent);
    }

    [Fact]
    public void SearchExpandsAncestorsButGroupTotalsIncludeHiddenSiblings()
    {
        var parent = Row(1, 0, 10, 1, 1);
        var child = Row(2, 1, 20, 1, 2);
        var sibling = Row(3, 1, 30, 1, 3);
        var display = ProcessTree.Flatten(ProcessTree.Build([parent, child, sibling]), nodes => nodes,
            new HashSet<string>(), new HashSet<string> { "session:1" },
            row => row.ProcessId == child.ProcessId, forceExpand: true);

        Assert.Equal(4, display.Count);
        Assert.Null(display[1].Process);
        Assert.Equal(6, display[1].Totals.CpuPercent);
        Assert.Equal(3, display[1].Totals.Count);
        Assert.Equal(parent, display[2].Process);
        Assert.Equal(child, display[3].Process);
        Assert.False(display[1].HasChildren);
        Assert.DoesNotContain(display, item => item.Process?.ProcessId == sibling.ProcessId);
    }

    [Fact]
    public void CollapsedGroupsHideProcessesAndRespectSiblingSort()
    {
        var parent = Row(1, 0, 10, 1, 1);
        var child = Row(2, 1, 20, 1, 2);
        var otherRoot = Row(3, 0, 30, 1, 9);
        var sessions = ProcessTree.Build([parent, child, otherRoot]);
        var display = ProcessTree.Flatten(sessions, nodes => nodes.OrderByDescending(node => node.Totals.CpuPercent),
            new HashSet<string>(), new HashSet<string>());
        Assert.Equal(otherRoot, display[1].Process);
        Assert.Null(display[2].Process);
        Assert.False(display[2].Expanded);
        Assert.Equal(3, display.Count);

        var collapsedSession = ProcessTree.Flatten(sessions, nodes => nodes, new HashSet<string>(), new HashSet<string> { "session:1" });
        Assert.Single(collapsedSession);
    }

    private static ProcessRow Row(int id, int parent, long created, int session, double cpu) =>
        new(id, $"Process{id}", cpu, 0, null, false, 0, 0, null, null, 0, (long)(cpu * 200), false,
            PrivateBytes: (long)(cpu * 100), CreateTime: created)
        { ParentProcessId = parent, SessionId = session };
}
