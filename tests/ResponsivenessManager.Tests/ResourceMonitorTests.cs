using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using ResponsivenessManager.Core.ResourceMonitor;

namespace ResponsivenessManager.Tests;

public sealed class ResourceMonitorTests
{
    [Fact]
    public void UnknownTcpStatesDiscloseIncompleteInventoryAndPreserveReadErrors()
    {
        string[] errors = ["IPv6 table read failed."];
        var established = new TcpConnectionRow(42, "127.0.0.1", 10000, "127.0.0.1", 10001, "Established", null, null);
        Assert.Same(errors, NetworkTableCollector.WithStateWarnings(errors, [established]));

        var unclassified = established with { RemoteAddress = "0.0.0.0", RemotePort = 0, State = NetworkTableCollector.StateText(0) };
        var warnings = NetworkTableCollector.WithStateWarnings(errors, [established, unclassified]);
        Assert.Equal(2, warnings.Count);
        Assert.Equal(errors[0], warnings[0]);
        Assert.Contains("listening-port inventories may be incomplete", warnings[1]);
        Assert.Equal("Unknown", unclassified.State);
    }

    [Fact]
    public void FailedNetworkTableIsReportedWithoutDiscardingOtherTables()
    {
        var read = 0;
        var errors = NetworkTableCollector.ReadTables(
        [
            ("TCP IPv4", () => read++),
            ("TCP IPv6", () => throw new System.ComponentModel.Win32Exception(5)),
            ("UDP IPv4", () => read++)
        ]);
        Assert.Equal(2, read);
        Assert.StartsWith("TCP IPv6:", Assert.Single(errors));
    }

    private static readonly long Second = TimeSpan.TicksPerSecond;

    private static (string, ActivityTotals) Item(string key, long first, long second = 0) => (key, new ActivityTotals(first, second, 0, 1, ""));

    [Fact]
    public void RollingActivitySumsInsideTheWindowAndEvictsOldBatches()
    {
        var activity = new RollingActivity<string>(TimeSpan.FromSeconds(60));
        activity.Add(0, 1, [Item("a", 100), Item("b", 10)]);
        activity.Add(30 * Second, 30, [Item("a", 50, 5)]);

        var rows = activity.Rows(30 * Second, (key, totals, seconds) => (key, totals, seconds)).ToDictionary(row => row.key);
        Assert.Equal(150, rows["a"].totals.First);
        Assert.Equal(5, rows["a"].totals.Second);
        Assert.Equal(2, rows["a"].totals.Count);
        Assert.Equal(31, rows["a"].seconds);

        activity.Add(60 * Second, 30, []);
        rows = activity.Rows(60 * Second, (key, totals, seconds) => (key, totals, seconds)).ToDictionary(row => row.key);
        Assert.False(rows.ContainsKey("b"));
        Assert.Equal(50, rows["a"].totals.First);
        Assert.Equal(1, rows["a"].totals.Count);
        Assert.Equal(60, rows["a"].seconds);
    }

    [Fact]
    public void RollingActivityExpiresEvenWhenNoMoreBatchesArrive()
    {
        var activity = new RollingActivity<string>(TimeSpan.FromSeconds(60));
        Assert.Equal(0, activity.Seconds(0));
        activity.Add(5 * Second, 0.25, [Item("a", 1)]);
        Assert.Equal(0.25, activity.Seconds(5 * Second));
        Assert.Empty(activity.Rows(500 * Second, (key, totals, seconds) => totals.First / seconds));
        Assert.Equal(0, activity.Seconds(500 * Second));
    }

    [Fact]
    public void ActivityRatesUseMeasuredDurationIncludingQuietIntervals()
    {
        var activity = new RollingActivity<string>(TimeSpan.FromSeconds(60));
        activity.Add(2 * Second, 2, [Item("a", 100)]);
        Assert.Equal(50, Assert.Single(activity.Rows(2 * Second, (_, total, seconds) => total.First / seconds)));
        activity.Add(5 * Second, 3, []);
        Assert.Equal(20, Assert.Single(activity.Rows(5 * Second, (_, total, seconds) => total.First / seconds)));
        activity.Clear();
        Assert.Empty(activity.Rows(5 * Second, (_, total, seconds) => total.First / seconds));
        activity.Add(6 * Second, 0.5, [Item("a", 100)]);
        Assert.Equal(200, Assert.Single(activity.Rows(6 * Second, (_, total, seconds) => total.First / seconds)));
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void ActivityRejectsUnknownOrInvalidCollectionDuration(double seconds)
    {
        var activity = new RollingActivity<string>(TimeSpan.FromSeconds(60));
        Assert.Throws<ArgumentOutOfRangeException>(() => activity.Add(0, seconds, [Item("a", 1)]));
    }

    [Fact]
    public void MemoryCompositionMatchesResourceMonitorBar()
    {
        const long gb = 1L << 30;
        var memory = Assert.IsType<MemoryComposition>(MemoryComposition.From(installed: 96 * gb, total: 95 * gb, modified: 1 * gb, standby: 60 * gb, free: 4 * gb, commit: 40 * gb, commitLimit: 110 * gb));
        Assert.Equal(1 * gb, memory.HardwareReservedBytes);
        Assert.Equal(30 * gb, memory.InUseBytes);
        Assert.Equal(64 * gb, memory.AvailableBytes);
        Assert.Equal(61 * gb, memory.CachedBytes);

        var odd = MemoryComposition.From(installed: 0, total: 8 * gb, modified: 3 * gb, standby: 4 * gb, free: 2 * gb, commit: 0, commitLimit: 0);
        Assert.Null(odd);
    }

    [Theory]
    [InlineData(null, 20L, 10L)]
    [InlineData(0L, null, 10L)]
    [InlineData(0L, 20L, null)]
    [InlineData(-1L, 20L, 10L)]
    [InlineData(0L, 90L, 20L)]
    [InlineData(long.MaxValue, long.MaxValue, 0L)]
    public void MissingOrInconsistentMemoryComponentsAreUnavailable(long? modified, long? standby, long? free) =>
        Assert.Null(MemoryComposition.From(100, 100, modified, standby, free, 10, 200));

    [Fact]
    public void ValidZeroMemoryComponentsRemainAvailable()
    {
        var memory = Assert.IsType<MemoryComposition>(MemoryComposition.From(100, 100, 0, 0, 0, 10, 200));
        Assert.Equal(100, memory.InUseBytes);
        Assert.Equal(0, memory.AvailableBytes);
    }

    [Theory]
    [InlineData(0U, 0U, 0L, 0L)]
    [InlineData(0U, 1U, 42L, 42L)]
    [InlineData(1U, 0U, 42L, null)]
    [InlineData(0U, 2U, 42L, null)]
    [InlineData(0U, 0U, -1L, null)]
    public void FailedMemoryCounterReadDoesNotBecomeAZero(uint result, uint status, long reading, long? expected) =>
        Assert.Equal(expected, SystemCountersCollector.LargeValue(result, status, reading));

    [Theory]
    [InlineData(@"C:\Windows\system32\svchost.exe -k netsvcs -p", "netsvcs")]
    [InlineData(@"C:\Windows\System32\svchost.exe -K LocalServiceNetworkRestricted", "LocalServiceNetworkRestricted")]
    [InlineData(@"C:\Program Files\App\service.exe", "")]
    [InlineData(@"svchost.exe -k", "")]
    public void ServiceGroupComesFromTheDashKArgument(string commandLine, string expected) =>
        Assert.Equal(expected, ServiceCollector.GroupFromCommandLine(commandLine));

    [Fact]
    public void ServiceStatesUseResourceMonitorWording()
    {
        Assert.Equal("Running", ServiceCollector.StateText(4));
        Assert.Equal("Stopped", ServiceCollector.StateText(1));
        Assert.Equal("Unknown", ServiceCollector.StateText(99));
    }

    [Fact]
    public void NetworkHelpersDecodeTablesCorrectly()
    {
        Assert.Equal(443, NetworkTableCollector.Port(0xBB01));
        Assert.Equal(3389, NetworkTableCollector.Port(0x3D0D));
        Assert.Equal("Established", NetworkTableCollector.StateText(5));
        Assert.Null(NetworkTableCollector.LossPercent(3, 0));
        Assert.Equal(1.5, NetworkTableCollector.LossPercent(3, 200));
        Assert.Equal(100, NetworkTableCollector.LossPercent(10, 5));
        Assert.Equal("Allowed, restricted", NetworkTableCollector.FirewallText(true, true));
        Assert.Equal("Allowed, not restricted", NetworkTableCollector.FirewallText(true, false));
        Assert.Equal("Not allowed", NetworkTableCollector.FirewallText(false, true));
    }

    [Theory]
    [InlineData("0.0.0.0", null)]
    [InlineData("::", null)]
    [InlineData("127.0.0.1", "127.0.0.1")]
    [InlineData("::1", "::1")]
    public void FirewallChecksUseTheListenerAddressOrAllInterfacesForWildcard(string address, string? expected) =>
        Assert.Equal(expected, NetworkTableCollector.FirewallAddress(address));

    [Fact]
    public void FirewallCacheSeparatesAddressesAndRefreshesExpiredEstimates()
    {
        var collector = new NetworkTableCollector();
        var loopback = new ListeningPortRow(1, "127.0.0.1", 443, "TCP", "");
        var other = loopback with { Address = "192.0.2.1" };
        var calls = 0;
        string Query(ListeningPortRow row, string _) => $"{row.Address}:{++calls}";

        Assert.Equal("127.0.0.1:1", collector.FirewallStatus(loopback, "app.exe", 100, Query));
        Assert.Equal("127.0.0.1:1", collector.FirewallStatus(loopback, "app.exe", 30_099, Query));
        Assert.Equal("192.0.2.1:2", collector.FirewallStatus(other, "app.exe", 30_099, Query));
        Assert.Equal("127.0.0.1:3", collector.FirewallStatus(loopback, "app.exe", 30_100, Query));
    }

    [Fact]
    public void RegistryHandleNamesUseHiveAbbreviations()
    {
        const string user = @"\REGISTRY\USER\S-1-5-21-1";
        Assert.Equal(@"HKCU\Software\Test", HandleCollector.FriendlyName("Key", user + @"\Software\Test", user));
        Assert.Equal(@"HKLM\SOFTWARE\Microsoft", HandleCollector.FriendlyName("Key", @"\REGISTRY\MACHINE\SOFTWARE\Microsoft", user));
        Assert.Equal(@"HKU\.DEFAULT", HandleCollector.FriendlyName("Key", @"\REGISTRY\USER\.DEFAULT", null));
        Assert.Equal(@"\REGISTRY\MACHINE\X", HandleCollector.FriendlyName("File", @"\REGISTRY\MACHINE\X", null));
    }

    [Fact]
    public void ProcessTreeListsDescendantsDeepestFirstAndSurvivesCycles()
    {
        var parents = new Dictionary<int, int> { [2] = 1, [3] = 2, [4] = 1, [5] = 9, [6] = 6, [7] = 8, [8] = 7 };
        var tree = ProcessDetails.Tree(1, parents);
        Assert.Equal(4, tree.Count);
        Assert.Equal(1, tree[^1]);
        Assert.True(tree.IndexOf(3) < tree.IndexOf(2));
        Assert.DoesNotContain(5, tree);
        Assert.Equal([6], ProcessDetails.Tree(6, parents));
        Assert.Equal(2, ProcessDetails.Tree(7, parents).Count);
    }

    [Fact]
    public void LiveServicesIncludeRunningRpc()
    {
        var services = ServiceCollector.Collect();
        var rpc = Assert.Single(services, row => row.Name.Equals("RpcSs", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("Running", rpc.Status);
        Assert.True(rpc.ProcessId > 0);
        Assert.Equal("rpcss", rpc.Group, ignoreCase: true);
    }

    [Fact]
    public void LiveTcpTablesSeeOwnLoopbackConnection()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var client = new TcpClient();
        client.Connect(IPAddress.Loopback, port);
        using var server = listener.AcceptTcpClient();
        var processId = Environment.ProcessId;

        var collector = new NetworkTableCollector();
        var (connections, listening) = collector.Collect(_ => Environment.ProcessPath);
        if (!listening.Any(row => row.ProcessId == processId && row.Port == port && row.Protocol.StartsWith("TCP", StringComparison.Ordinal)))
        {
            Assert.Contains(connections, row => row.ProcessId == processId && row.LocalPort == port && row.State == "Unknown");
            Assert.Contains(collector.LastReadErrors, warning => warning.Contains("inventories may be incomplete", StringComparison.Ordinal));
        }
        Assert.Contains(connections, row => row.ProcessId == processId && row.RemotePort == port && row.RemoteAddress == "127.0.0.1");
        Assert.Contains(connections, row => row.ProcessId == processId && row.LocalPort == port);
    }

    [Fact]
    public void LiveHandlesIncludeChildWorkingDirectory()
    {
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"rm-handle-{Guid.NewGuid():N}")).FullName;
        using var child = Process.Start(new ProcessStartInfo("cmd.exe") { WorkingDirectory = directory, RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            using var collector = new HandleCollector();
            IReadOnlyList<HandleRow> handles = [];
            for (var attempt = 0; attempt < 20 && !handles.Any(row => row.Type == "File" && row.Name.Equals(directory, StringComparison.OrdinalIgnoreCase)); attempt++)
            {
                Thread.Sleep(100);
                handles = collector.Collect(new HashSet<int> { child.Id }, null, 50_000);
            }

            Assert.Contains(handles, row => row.ProcessId == child.Id && row.Type == "File" && row.Name.Equals(directory, StringComparison.OrdinalIgnoreCase));
            Assert.Empty(collector.Collect(new HashSet<int>(), null));
        }
        finally
        {
            child.Kill();
            child.WaitForExit();
            Directory.Delete(directory);
        }
    }

    [Fact]
    public void LiveMemoryCountersAddUp()
    {
        using var collector = new SystemCountersCollector();
        collector.Sample();
        Thread.Sleep(1100);
        var counters = collector.Sample();
        var pageFaults = Assert.IsType<double>(counters.PageFaultsPerSecond);
        Assert.True(double.IsFinite(pageFaults) && pageFaults >= 0);
        var memory = Assert.IsType<MemoryComposition>(counters.Memory);
        Assert.True(memory.TotalBytes > 0);
        Assert.True(memory.InstalledBytes >= memory.TotalBytes);
        Assert.Equal(memory.TotalBytes, memory.InUseBytes + memory.ModifiedBytes + memory.StandbyBytes + memory.FreeBytes);
        Assert.InRange(memory.CommitBytes, 1, memory.CommitLimitBytes);
        Assert.NotEmpty(counters.Storage);
        Assert.All(counters.Storage, row => Assert.InRange(row.ActiveTimePercent ?? 0, 0, 100));
    }

    [Fact]
    public void LiveModulesListOwnRuntime()
    {
        var modules = ProcessDetails.Modules([Environment.ProcessId]);
        Assert.Contains(modules, row => row.Name.Equals("ntdll.dll", StringComparison.OrdinalIgnoreCase) && row.Path.Length > 0);
        Assert.All(modules, row => Assert.Equal(Environment.ProcessId, row.ProcessId));
    }

    [Fact]
    public void LiveModuleSearchMatchesLoaderListAndFilters()
    {
        using var current = Process.GetCurrentProcess();
        var before = Snapshot();
        var all = ProcessDetails.Modules([Environment.ProcessId]).Select(row => CanonicalPath(row.Path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var after = Snapshot();
        before.IntersectWith(after);
        Assert.NotEmpty(before);
        Assert.All(before, path => Assert.Contains(path, all));

        var hits = ProcessDetails.Modules([Environment.ProcessId], "NTDLL");
        Assert.Single(hits);
        Assert.EndsWith("ntdll.dll", hits[0].Path, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(ProcessDetails.Modules([Environment.ProcessId], "no-such-module-xyz"));

        HashSet<string> Snapshot()
        {
            current.Refresh();
            return current.Modules.Cast<ProcessModule>().Select(module => CanonicalPath(module.FileName))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        static string CanonicalPath(string path) =>
            path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + path[8..] :
            path.Length >= 7 && path.StartsWith(@"\\?\", StringComparison.Ordinal) &&
            char.IsAsciiLetter(path[4]) && path[5] == ':' && path[6] == '\\' ? path[4..] : path;
    }
}
