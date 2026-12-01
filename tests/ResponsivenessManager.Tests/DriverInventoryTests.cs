using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Analysis;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.ResourceMonitor;

namespace ResponsivenessManager.Tests;

public sealed class DriverInventoryTests
{
    private static LoadedDriverRecord Driver(string path = @"C:\Windows\System32\drivers\filter.sys") =>
        new("filter.sys", path, path, 4096, "Filter", "Vendor", "1.0", null);
    private static LoadedFilterRecord Filter(string? path = @"C:\Windows\System32\drivers\filter.sys", string name = "FilterService") =>
        new(new(name, "328010", 4, 0), path, null);
    private static DriverInventorySnapshot Inventory(IReadOnlyList<LoadedDriverRecord> drivers, params LoadedFilterRecord[] filters) =>
        new(1000, DateTime.Now, drivers, filters, null, null);
    private static readonly FilterRow Activity = new("FILTER.SYS", "Filter", "1.0", 12, 0.4, 3) { LongestProcessId = 42 };

    [Fact]
    public void FilterTimingRequiresUniqueNativeServicePathAndImageIdentity()
    {
        var inventory = Inventory([Driver()], Filter(@"c:\WINDOWS\System32\drivers\filter.sys"));
        var row = Assert.Single(DriverInventoryProjection.Filters(inventory, [Activity], true));
        Assert.Same(Activity, row.Activity);
        Assert.True(row.Observed);
        Assert.Equal(4, row.Instances);

        var differentPath = Inventory([Driver()], Filter(@"D:\Other\filter.sys"));
        var unmatched = DriverInventoryProjection.Filters(differentPath, [Activity], true);
        Assert.Equal(2, unmatched.Count);
        Assert.Null(unmatched.Single(row => row.Altitude is not null).Activity);
        Assert.Same(Activity, unmatched.Single(row => row.Altitude is null).Activity);
    }

    [Fact]
    public void LoadedFiltersRemainVisibleWithoutCallbacksOrTiming()
    {
        var inventory = Inventory([Driver()], Filter(), Filter(null, "Unmapped"));
        var idle = DriverInventoryProjection.Filters(inventory, [], true);
        Assert.Equal(2, idle.Count);
        Assert.False(idle.Single(row => row.Name == "FilterService").Observed);
        Assert.Null(idle.Single(row => row.Name == "Unmapped").Observed);
        var unavailable = DriverInventoryProjection.Filters(inventory, [Activity], false);
        Assert.Equal(2, unavailable.Count);
        Assert.All(unavailable, row => { Assert.Null(row.Activity); Assert.Null(row.Observed); });
    }

    [Fact]
    public void DuplicateImageNamesOrSharedFilterBinariesDoNotDuplicateTiming()
    {
        var duplicates = Inventory([Driver(), Driver(@"D:\Other\filter.sys")], Filter());
        var rows = DriverInventoryProjection.Filters(duplicates, [Activity], true);
        Assert.Null(rows.Single(row => row.Altitude is not null).Activity);
        Assert.Single(rows.Where(row => row.Activity is not null));
        var shared = Inventory([Driver()], Filter(), Filter(name: "OtherService"));
        rows = DriverInventoryProjection.Filters(shared, [Activity], true);
        Assert.Equal(3, rows.Count);
        Assert.Single(rows.Where(row => row.Activity is not null));
        Assert.All(rows.Where(row => row.Altitude is not null), row => Assert.Null(row.Observed));
    }

    [Fact]
    public void DuplicateActivityIdentitiesAreWithheldRatherThanReportedAsIdle()
    {
        var rows = DriverInventoryProjection.Filters(Inventory([Driver()], Filter()), [Activity, Activity], true);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => { Assert.Null(row.Activity); Assert.Null(row.Observed); });
    }

    [Theory]
    [InlineData(0x1000)]
    [InlineData(0x40000)]
    [InlineData(0x400000)]
    [InlineData(0x400)]
    public void MetadataNeverReadsOfflineRecalledOrReparseFiles(int attributes) =>
        Assert.False(DriverInventoryCollector.CanReadMetadata((FileAttributes)attributes));

    [Fact]
    public void NativePathsAreResolvedWithoutGuessingDevicePaths()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Assert.Equal(Path.Combine(windows, @"System32\drivers\filter.sys"),
            DriverInventoryCollector.NormalizePath(@"\SystemRoot\System32\drivers\filter.sys"));
        Assert.Null(DriverInventoryCollector.NormalizePath(@"\Device\HarddiskVolume99\filter.sys"));
        Assert.Null(DriverInventoryCollector.NormalizePath("filter.sys"));
    }

    [Fact]
    public void InterruptHistoryUsesMachineAverageAndPreservesLossGaps()
    {
        var snapshot = new MonitorSnapshot(DateTime.Now, null, null, 0, [],
            [new("driver.sys", "Driver", 20, 4, 10, 2, 1)], [], 0,
            new(default, 0, "", "", []), new(false, true, null, 0, 0, 0, 1), MonotonicMilliseconds: 1000)
        { CoreInterruptPercent = [10, 30], KernelDriverWindowEndTicks = 1 };
        var history = new DriverUsageHistory();
        history.Track(snapshot);
        Assert.Equal(20, history.History.Points[0].Values["Cpu"]);
        Assert.Equal(20, history.History.Points[0].Values["Dpc"]);
        Assert.Equal(4, history.History.Points[0].Values["Isr"]);
        history.Track(snapshot with { MonotonicMilliseconds = 2000, Status = snapshot.Status with { EventsLost = 1, NewEventsLost = 1 } });
        Assert.All(history.History.Points[1].Values.Values, value => Assert.Null(value));
        history.Track(snapshot with { MonotonicMilliseconds = 3000, Drivers = [], CoreInterruptPercent = [0, 0] });
        Assert.Equal(0, history.History.Points[2].Values["Cpu"]);
        Assert.Equal(0, history.History.Points[2].Values["Dpc"]);
        history.Track(snapshot with { MonotonicMilliseconds = 4000, KernelDriverWindowEndTicks = null, Drivers = [], CoreInterruptPercent = null });
        Assert.All(history.History.Points[3].Values.Values, value => Assert.Null(value));
    }
}
