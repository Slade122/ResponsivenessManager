using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.Json;
using ResponsivenessManager.Core.Hardware;
using ResponsivenessManager.Core.ResourceMonitor;
using Xunit.Abstractions;

namespace ResponsivenessManager.Tests;

public sealed class WindowsNetworkTests(ITestOutputHelper output)
{
    private static NetworkAdapterSample Adapter(ulong bytes = 0) => new(Guid.Parse("019A645D-23F0-4CBA-89A0-7F2FC448318C"),
        123, 7, "Ethernet", "Same adapter description", "Ethernet", true, false, true, "Up", 1_000_000_000, 1_000_000_000,
        1500, "Not reported", new(bytes, bytes, bytes, bytes, 0, 0, 0, 0));

    [Fact]
    public void NativeLayoutMatchesTheDocumented64BitInterfaceTable()
    {
        Assert.Equal(1352, Marshal.SizeOf<WindowsNetworkReader.InterfaceRow>());
        Assert.Equal(8, Marshal.OffsetOf<WindowsNetworkReader.InterfaceTable>("First").ToInt32());
        Assert.Equal(1208, Marshal.OffsetOf<WindowsNetworkReader.InterfaceRow>("InOctets").ToInt32());
        Assert.Equal(1280, Marshal.OffsetOf<WindowsNetworkReader.InterfaceRow>("OutOctets").ToInt32());
    }

    [Fact]
    public void RatesUseMeasuredTimeAndUnsignedDifferencesWithoutLosingLargeCounterPrecision()
    {
        var before = Adapter(ulong.MaxValue - 4096);
        var current = Adapter(ulong.MaxValue - 2048) with
        {
            Totals = Adapter(ulong.MaxValue - 2048).Totals with { ReceiveErrors = 6, SendDiscards = 8 },
        };
        var rates = WindowsNetworkMonitor.CalculateRates(before, current, 2)!;
        Assert.Equal(1024, rates.ReceiveBytes);
        Assert.Equal(1024, rates.SendPackets);
        Assert.Equal(3, rates.ReceiveErrors);
        Assert.Equal(4, rates.SendDiscards);
        Assert.Equal(0, WindowsNetworkMonitor.CalculateRates(current, current, 1)!.SendBytes);
    }

    [Fact]
    public void ResetsLinkTransitionsAndUnmeasuredIntervalsAreGapsNotSpikes()
    {
        var before = Adapter(1000);
        Assert.Null(WindowsNetworkMonitor.CalculateRates(before, Adapter(0), 1));
        Assert.Null(WindowsNetworkMonitor.CalculateRates(before, Adapter(2000), 0));
        Assert.Null(WindowsNetworkMonitor.CalculateRates(before, Adapter(2000), double.NaN));
        Assert.Null(WindowsNetworkMonitor.CalculateRates(before, Adapter(2000), 5));
        Assert.Null(WindowsNetworkMonitor.CalculateRates(before, Adapter(2000) with { State = "Disconnected", IsUp = false }, 1));
        Assert.Null(WindowsNetworkMonitor.CalculateRates(before, Adapter(2000) with { ReceiveLinkBitsPerSecond = 100_000_000 }, 1));
        Assert.Null(WindowsNetworkMonitor.CalculateRates(before, Adapter(2000) with { Totals = before.Totals with { SendErrors = 1 } },
            double.PositiveInfinity));
    }

    [Fact]
    public void SameDescriptionsAndReusedIndicesNeverJoinDifferentInterfaces()
    {
        var monitor = new WindowsNetworkMonitor();
        var a = Adapter(100);
        var b = Adapter(1000) with { Id = Guid.NewGuid(), Luid = 456, Index = 8 };
        Assert.All(monitor.Project(1000, [a, b]).Adapters, adapter => Assert.Null(adapter.Rates));
        var next = monitor.Project(2000, [a with { Name = "Renamed", Totals = Adapter(200).Totals }, b with { Totals = Adapter(1400).Totals }]);
        Assert.Equal(100, next.Adapters[0].Rates!.ReceiveBytes);
        Assert.Equal(400, next.Adapters[1].Rates!.ReceiveBytes);
        var replacement = a with { Id = Guid.NewGuid(), Luid = 789 };
        Assert.Null(Assert.Single(monitor.Project(3000, [replacement]).Adapters).Rates);
        Assert.Null(Assert.Single(monitor.Project(8000, [replacement]).Adapters).Rates);
    }

    [Fact]
    public void UnknownCapacityAndInvalidUtilizationDoNotInventLinkUsage()
    {
        Assert.Equal(10, NetworkUsageHistory.LinkUsage(12_500_000, 1_000_000_000));
        Assert.Equal(0, NetworkUsageHistory.LinkUsage(0, 1_000_000_000));
        Assert.Null(NetworkUsageHistory.LinkUsage(100, null));
        Assert.Null(NetworkUsageHistory.LinkUsage(100, 0));
        Assert.Null(NetworkUsageHistory.LinkUsage(double.NaN, 1_000_000_000));
        Assert.Null(NetworkUsageHistory.LinkUsage(1_000_000_000, 1_000_000_000));
    }

    [Fact]
    public void FilterLayersDoNotBecomeDuplicateUsageInterfaces()
    {
        var monitor = new WindowsNetworkMonitor();
        var physical = Adapter();
        var filter = physical with { Luid = 999, IsHardware = false, IsFilter = true };
        Assert.Equal(physical.Key, Assert.Single(monitor.Project(1000, [physical, filter]).Adapters).Key);
    }

    [Fact]
    public void HistoryKeepsRealIdleZeroAndDoesNotBridgeRemovedOrStaleInterfaces()
    {
        var history = new NetworkUsageHistory();
        var adapter = Adapter() with { Rates = new(0, 1024, 0, 1, 0, 0, 0, 0) };
        history.Track(1000, DateTime.Now, new(1000, [adapter], null));
        history.Track(2000, DateTime.Now, new(2000, [], null));
        history.Track(6000, DateTime.Now, new(1000, [adapter], null));
        var points = history.Get(adapter.Key)!.Points;
        Assert.Equal(0, points[0].Values["Receive"]);
        Assert.Equal(1024, points[0].Values["Send"]);
        Assert.Null(points[1].Values["Receive"]);
        Assert.Null(points[2].Values["Send"]);
    }

    [Fact]
    public async Task NativeInterfacesMatchWindowsManagedIdentityAndProvideConfigurationWithoutTrafficProbes()
    {
        if (!OperatingSystem.IsWindows()) return;
        var native = WindowsNetworkReader.Read();
        var managed = NetworkInterface.GetAllNetworkInterfaces();
        Assert.NotEmpty(native);
        Assert.Equal(native.Count, native.Select(adapter => adapter.Key).Distinct().Count());
        foreach (var adapter in managed)
        {
            if (!Guid.TryParse(adapter.Id, out var id)) continue;
            var actual = Assert.Single(native.Where(item => item.Id == id));
            Assert.Equal(adapter.Name, actual.Name);
            Assert.Equal(adapter.Description, actual.Description);
        }
        var monitor = new WindowsNetworkMonitor();
        var first = monitor.Sample();
        Assert.All(first.Adapters, adapter => Assert.Null(adapter.Rates));
        WindowsNetworkSample sample = first;
        for (var index = 0; index < 40; index++)
        {
            await Task.Delay(50);
            sample = monitor.Sample();
            if (sample.Adapters.Any(adapter => adapter.Configuration is not null)) break;
        }
        Assert.Contains(sample.Adapters, adapter => adapter.Configuration is not null);
        Assert.Contains(sample.Adapters, adapter => adapter.Rates is not null);
        output.WriteLine(JsonSerializer.Serialize(sample));
    }
}
