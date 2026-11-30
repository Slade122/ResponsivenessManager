using System.Diagnostics;
using ResponsivenessManager.Core.Recording;
using ResponsivenessManager.Core.ResourceMonitor;

namespace ResponsivenessManager.Tests;

public sealed class InspectorActionsTests
{
    [Fact]
    public async Task ThreadActionsValidateIdentityAndLeaveChildResponsive()
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true
        };
        start.Environment.Clear();
        start.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        using var child = Process.Start(start)!;
        try
        {
            var identity = new ProcessIdentity(child.Id, child.StartTime.ToFileTime(), child.ProcessName);
            using var thread = child.Threads.Cast<ProcessThread>().First();
            var created = thread.StartTime.ToFileTime();
            Assert.Throws<InvalidOperationException>(() => InspectorActions.Thread(identity with { CreateTime = identity.CreateTime + 1 },
                thread.Id, created, InspectorThreadAction.Suspend));
            Assert.Throws<InvalidOperationException>(() => InspectorActions.Service(identity with { CreateTime = identity.CreateTime + 1 },
                "isolated-test-service", InspectorServiceAction.Stop));
            Assert.Throws<InvalidOperationException>(() => InspectorActions.SetPrivilege(identity with { CreateTime = identity.CreateTime + 1 },
                "SeChangeNotifyPrivilege", false));
            Assert.Throws<InvalidOperationException>(() => InspectorActions.Thread(identity,
                thread.Id, created + 1, InspectorThreadAction.Suspend));
            InspectorActions.Thread(identity, thread.Id, created, InspectorThreadAction.BelowNormalPriority);
            InspectorActions.Thread(identity, thread.Id, created, InspectorThreadAction.Suspend);
            InspectorActions.Thread(identity, thread.Id, created, InspectorThreadAction.Resume);
            await child.StandardInput.WriteLineAsync("exit 37");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await child.WaitForExitAsync(timeout.Token);
            Assert.Equal(37, child.ExitCode);
        }

        finally
        {
            if (!child.HasExited) child.Kill();
        }
    }

    [Fact]
    public async Task PrivilegeActionsModifyOnlyTheIsolatedChildToken()
    {
        using var child = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true
        })!;
        try
        {
            var identity = new ProcessIdentity(child.Id, child.StartTime.ToFileTime(), child.ProcessName);
            string State() => ProcessInspector.Collect(identity, "Security", null, null, CancellationToken.None).Rows
                .Single(row => row.Item == "Privilege" && row.Value == "SeChangeNotifyPrivilege").Detail;
            Assert.Equal("Enabled", State());
            InspectorActions.SetPrivilege(identity, "SeChangeNotifyPrivilege", false);
            Assert.Equal("Disabled", State());
            Assert.Throws<InvalidOperationException>(() => InspectorActions.SetPrivilege(identity, "SeChangeNotifyPrivilege", false));
            InspectorActions.SetPrivilege(identity, "SeChangeNotifyPrivilege", true);
            Assert.Equal("Enabled", State());
            await child.StandardInput.WriteLineAsync("exit 37");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await child.WaitForExitAsync(timeout.Token);
            Assert.Equal(37, child.ExitCode);
        }
        finally
        {
            if (!child.HasExited) child.Kill();
        }
    }

    [Fact]
    public void ThreadOperationsRejectSelf()
    {
        using var self = Process.GetCurrentProcess();
        var identity = new ProcessIdentity(self.Id, self.StartTime.ToFileTime(), self.ProcessName);
        Assert.Throws<InvalidOperationException>(() =>
            InspectorActions.Thread(identity, 0, 0, InspectorThreadAction.Suspend));
    }

    [Fact]
    public void ServiceOperationsRejectSelfAndInvalidNames()
    {
        using var self = Process.GetCurrentProcess();
        var identity = new ProcessIdentity(self.Id, self.StartTime.ToFileTime(), self.ProcessName);
        Assert.Throws<InvalidOperationException>(() => InspectorActions.Service(identity, "service", InspectorServiceAction.Stop));
        Assert.Throws<ArgumentException>(() => InspectorActions.Service(identity with { ProcessId = int.MaxValue },
            "bad\0name", InspectorServiceAction.Stop));
    }

    [Fact]
    public void WindowOperationsRejectStaleProcess()
    {
        using var self = Process.GetCurrentProcess();
        var identity = new ProcessIdentity(self.Id, self.StartTime.ToFileTime() + 1, self.ProcessName);
        Assert.Throws<InvalidOperationException>(() =>
            InspectorActions.Window(identity, 0, 0, "", "", InspectorWindowAction.Show));
    }
}
