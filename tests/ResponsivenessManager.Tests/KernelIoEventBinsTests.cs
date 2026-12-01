using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.ResourceMonitor;

namespace ResponsivenessManager.Tests;

public class KernelIoEventBinsTests
{
    private const long S = TimeSpan.TicksPerSecond;

    [Fact]
    public void DelayedOutOfOrderEventsUseCompletionSecondAndExistingIoShapes()
    {
        var bins = new KernelIoEventBins(0, 2 * S);
        var g = bins.Generation;
        Assert.Equal(KernelIoDelivery.Accepted, bins.AddDisk(1900 * S / 1000, g, 42, 30, 4, true, "file", 3, "High"));
        bins.AddNetwork(1100 * S / 1000, g, 42, 15, true, "1.2.3.4");
        bins.AddDisk(1200 * S / 1000, g, 42, 70, 2, false, "file", 3, "Low");
        bins.AddHardFault(1300 * S / 1000, g, 42, 200, 8);
        bins.AddNetwork(1400 * S / 1000, g, 42, 5, false, "1.2.3.4");
        bins.AddNetwork(1500 * S / 1000, g, 7, 9, false, null);
        bins.AddDisk(2 * S, g, 42, 12, 1, false, null, -1, null);

        bins.Observe(2 * S, g);
        Assert.Null(bins.TakeNext(3 * S - 1));
        var empty = bins.TakeNext(3 * S)!;
        Assert.Equal(0, empty.StartTicks);
        Assert.Empty(empty.Window.Disk);
        Assert.Null(bins.TakeNext(4 * S - 1));
        var snapshot = bins.TakeNext(4 * S)!;
        Assert.Equal(S, snapshot.StartTicks);
        Assert.Equal(2 * S, snapshot.EndTicks);
        Assert.Equal(6, snapshot.Window.EventCount);
        Assert.Equal(1, snapshot.Window.ElapsedSeconds);
        Assert.False(snapshot.IsPartial);
        var disk = snapshot.Window.Disk[42];
        Assert.Equal(2, disk.Count);
        Assert.Equal(100, disk.Bytes);
        Assert.Equal(30, disk.WriteBytes);
        Assert.Equal(3, disk.AverageMs);
        Assert.Equal(4, disk.LongestMs);
        var file = snapshot.Window.Files[(42, "file", 3)];
        Assert.Equal(70, file.ReadBytes);
        Assert.Equal(30, file.WriteBytes);
        Assert.Equal(2, file.Count);
        Assert.Equal(3, file.AverageMs);
        Assert.Equal("High", file.Priority); // latest event time, not latest arrival
        Assert.Equal(200, snapshot.Window.HardFaults[42].Bytes);
        Assert.Equal(8, snapshot.Window.HardFaults[42].LongestMs);
        Assert.Equal(15, snapshot.Window.Network[42].Received);
        Assert.Equal(5, snapshot.Window.Network[42].Sent);
        Assert.Equal(15, snapshot.Window.Endpoints[(42, "1.2.3.4")].Received);
        Assert.Equal(5, snapshot.Window.Endpoints[(42, "1.2.3.4")].Sent);
        Assert.Equal(9, snapshot.Window.Endpoints[(7, "")].Sent);
        Assert.Null(bins.TakeNext(5 * S)); // watermark has not crossed 3s
        bins.Observe(3 * S, g);
        Assert.Equal(12, bins.TakeNext(5 * S)!.Window.Files[(42, "(unnamed)", null)].ReadBytes);
    }

    [Fact]
    public void WatermarkIsMonotonicButDoesNotGuaranteeNoLateDelivery()
    {
        var bins = new KernelIoEventBins(0, 0);
        var g = bins.Generation;
        bins.Observe(2 * S, g);
        bins.Observe(S, g);
        Assert.Equal(2 * S, bins.TakeNext(2 * S)!.WatermarkTicks);
        Assert.Equal(KernelIoDelivery.Late, bins.AddHardFault(S - 1, g, 1, 5, 1));
        var next = bins.TakeNext(2 * S)!;
        Assert.Equal(1, next.LateSinceReset);
        Assert.Empty(next.Window.HardFaults);
        Assert.Null(bins.TakeNext(100 * S));
    }

    [Fact]
    public void CapacityAndFutureRejectionsAreVisibleAndCannotCreateUnboundedBins()
    {
        var bins = new KernelIoEventBins(0, 0, retainedSeconds: 2, keysPerSecond: 2);
        var g = bins.Generation;
        Assert.Equal(KernelIoDelivery.Accepted, bins.AddNetwork(0, g, 1, 10, true, "a"));
        for (var i = 0; i < 10_000; i++)
            Assert.Equal(KernelIoDelivery.Accepted, bins.AddNetwork(1, g, 1, 1, true, "a"));
        // A new endpoint cannot be partially added to the existing process total.
        Assert.Equal(KernelIoDelivery.WindowFull, bins.AddNetwork(1, g, 1, 20, true, "b"));
        Assert.Equal(KernelIoDelivery.WindowFull, bins.AddNetwork(1, g, 2, 20, true, "b"));
        Assert.Equal(KernelIoDelivery.BeyondRetention, bins.AddHardFault(2 * S, g, 1, 4, 1));
        Assert.Equal(KernelIoDelivery.BeyondRetention, bins.AddHardFault(long.MaxValue, g, 1, 4, 1));
        bins.Observe(3 * S, g);
        var first = bins.TakeNext(3 * S)!;
        Assert.True(first.IsPartial);
        Assert.Equal(2, first.DroppedInWindow);
        Assert.Equal(2, first.BeyondRetentionSinceReset);
        Assert.Single(first.Window.Network);
        Assert.Equal(10_010, first.Window.Network[1].Received);
        Assert.Single(first.Window.Endpoints);
        Assert.True(bins.TakeNext(3 * S)!.IsPartial);
        Assert.True(bins.TakeNext(3 * S)!.IsPartial); // rejected future event cannot be called complete
    }

    [Fact]
    public void ResetSkipsPartialSecondAndRejectsOldCallbacksAndWatermarks()
    {
        var bins = new KernelIoEventBins(0, 0);
        var old = bins.Generation;
        bins.AddNetwork(2 * S, old, 1, 10, true, "a");
        bins.Observe(10 * S, old);
        var current = bins.Reset(S + 1);
        Assert.NotEqual(old, current);
        Assert.Equal(KernelIoDelivery.StaleGeneration, bins.AddNetwork(2 * S, old, 1, 3, true, "a"));
        Assert.False(bins.Observe(100 * S, old));
        Assert.Equal(KernelIoDelivery.BeforeCapture, bins.AddHardFault(2 * S - 1, current, 1, 1, 1));
        Assert.Null(bins.TakeNext(100 * S));
        bins.Observe(3 * S, current);
        var snapshot = bins.TakeNext(3 * S)!;
        Assert.Equal(2 * S, snapshot.StartTicks);
        Assert.Empty(snapshot.Window.Network);
        Assert.Equal(0, snapshot.LateSinceReset);
        Assert.Equal(0, snapshot.BeyondRetentionSinceReset);
    }

    [Fact]
    public void EqualTimestampOrderAndFloatingPointSumsAreArrivalIndependent()
    {
        static KernelWindow Capture(bool reverse)
        {
            var bins = new KernelIoEventBins(0, 0);
            var g = bins.Generation;
            var events = new[] { (1e11, "Low"), (0.00001, "High"), (0.00001, "Normal") };
            foreach (var e in reverse ? events.Reverse() : events)
                bins.AddDisk(1, g, 1, 1, e.Item1, false, "f", 0, e.Item2);
            bins.Observe(S, g);
            return bins.TakeNext(S)!.Window;
        }
        var a = Capture(false);
        var b = Capture(true);
        Assert.Equal(a.Disk[1].TotalMs, b.Disk[1].TotalMs);
        Assert.Equal(a.Files[(1, "f", 0)].Priority, b.Files[(1, "f", 0)].Priority);
        Assert.Equal("Normal", a.Files[(1, "f", 0)].Priority);
    }

    [Fact]
    public void ValidatesInputsAndRetainedKeySize()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new KernelIoEventBins(0, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new KernelIoEventBins(0, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new KernelIoEventBins(0, 0, keysPerSecond: 0));
        var bins = new KernelIoEventBins(0, 0);
        var g = bins.Generation;
        Assert.Throws<ArgumentOutOfRangeException>(() => bins.AddHardFault(0, g, 1, -1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => bins.AddHardFault(0, g, 1, 1, double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => bins.AddHardFault(0, g, 1, 1, double.MaxValue));
        Assert.Throws<ArgumentOutOfRangeException>(() => bins.AddNetwork(0, g, 1, (long)uint.MaxValue + 1, true, ""));
        Assert.Throws<ArgumentOutOfRangeException>(() => bins.AddNetwork(0, g, 1, 1, true, new string('x', 4097)));
        Assert.Throws<ArgumentOutOfRangeException>(() => bins.Observe(-1, g));
    }

    [Fact]
    public void CollectorPublishesEachDelayedSecondOnceAndPreservesArrivalCounts()
    {
        using var collector = new KernelTraceCollector();
        collector.FinishIoWindows(new KernelWindow(), 0, true);
        collector.OnNetwork(42, 100, null, null, true, S + 1);
        collector.OnNetwork(42, 50, null, null, false, 2 * S);
        var first = new KernelWindow();
        collector.FinishIoWindows(first, 4 * S, true);
        Assert.Equal(2, first.IoSnapshots.Count);
        Assert.Equal(100, first.IoSnapshots[1].Window.Network[42].Received);
        Assert.Equal(S, first.IoSnapshots[1].StartTicks);
        var repeated = new KernelWindow();
        collector.FinishIoWindows(repeated, 4 * S, true);
        Assert.Empty(repeated.IoSnapshots);
        var raw = collector.Drain();
        Assert.Equal(2, raw.EventCount);
        Assert.Equal(100, raw.Network[42].Received);
        Assert.Equal(50, raw.Network[42].Sent);
    }

    [Fact]
    public void CollectorDiscardsLateAndUnhealthyEpochs()
    {
        using var collector = new KernelTraceCollector();
        collector.FinishIoWindows(new KernelWindow(), 0, true);
        collector.OnNetwork(1, 1, null, null, true, 2 * S);
        collector.FinishIoWindows(new KernelWindow(), 4 * S, true);
        collector.OnNetwork(1, 1, null, null, true, S);
        var late = new KernelWindow();
        collector.FinishIoWindows(late, 4 * S, true);
        Assert.Contains("late 1", late.IoDeliveryIssue);
        Assert.Empty(late.IoSnapshots);
        collector.OnNetwork(1, 8, null, null, true, 5 * S);
        collector.FinishIoWindows(new KernelWindow(), 5 * S, false);
        collector.OnNetwork(1, 9, null, null, true, 6 * S);
        collector.FinishIoWindows(new KernelWindow(), 6 * S, true);
        collector.OnNetwork(1, 10, null, null, true, 7 * S);
        var recovered = new KernelWindow();
        collector.FinishIoWindows(recovered, 10 * S, true);
        Assert.Empty(Assert.Single(recovered.IoSnapshots).Window.Network);
        collector.OnNetwork(1, 11, null, null, true, 8 * S);
        var after = new KernelWindow();
        collector.FinishIoWindows(after, 11 * S, true);
        Assert.Equal(10, Assert.Single(after.IoSnapshots).Window.Network[1].Received);
    }

    [Fact]
    public void RollingActivityConsumesEmittedSecondsOnceIncludingEmptyWindows()
    {
        var bins = new KernelIoEventBins(0, 0);
        var g = bins.Generation;
        bins.AddDisk(1, g, 42, 100, 2, false, "f", 0, "Normal");
        bins.AddNetwork(1, g, 42, 50, true, "peer");
        bins.AddNetwork(1, g, 7, 99, true, "other");
        bins.Observe(2 * S, g);
        var snapshots = new[] { bins.TakeNext(2 * S)!, bins.TakeNext(2 * S)! };
        var files = new RollingActivity<(int, string, int?)>(TimeSpan.FromMinutes(1));
        var endpoints = new RollingActivity<(int, string)>(TimeSpan.FromMinutes(1));
        MonitorEngine.AddIoActivity(files, endpoints, snapshots, (id, _) => id == 42);
        MonitorEngine.AddIoActivity(files, endpoints, [], (id, _) => id == 42);
        Assert.Equal(2, files.Seconds(2 * S));
        Assert.Equal(2, endpoints.Seconds(2 * S));
        var file = Assert.Single(files.Rows(2 * S, (key, totals, seconds) => (key, totals, seconds)));
        Assert.Equal(100, file.totals.First);
        Assert.Equal(2, file.seconds);
        var endpoint = Assert.Single(endpoints.Rows(2 * S, (key, totals, seconds) => (key, totals, seconds)));
        Assert.Equal(50, endpoint.totals.Second);
        Assert.Equal(2, endpoint.seconds);
    }
}
