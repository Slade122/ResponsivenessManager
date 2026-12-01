using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.ResourceMonitor;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Hardware;

namespace ResponsivenessManager.Tests;

public sealed class LiveGraphTests
{
    [Fact]
    public void GpuGraphUsesTheTargetAdapterAndWithholdsAmbiguousIdentity()
    {
        var first = Gpu(1, 25);
        var second = Gpu(2, 0) with { Sensors = [new("GPU Core", "Temperature", 55, "C")] };
        var history = new LiveGraphHistory();
        var snapshot = GraphSnapshot(1000, [first, second], 2);
        history.Add(snapshot);
        var point = Assert.Single(history.Window(1000, TimeSpan.FromMinutes(1)));
        Assert.Equal(0, point.Values["gpu"]);
        Assert.Equal(55, point.Values["gpu-temperature"]);
        Assert.Equal(1, point.Values["vram"]);
        Assert.Equal(12, point.Values["memory"]);

        Assert.True(history.Add(GraphSnapshot(2000, [first, second], null)));
        var points = history.Window(2000, TimeSpan.FromMinutes(1));
        Assert.All(points, entry => Assert.Null(entry.Values["gpu"]));
        Assert.All(points, entry => Assert.Null(entry.Values["gpu-temperature"]));
        Assert.All(points, entry => Assert.Null(entry.Values["vram"]));
        Assert.All(points, entry => Assert.Equal(12, entry.Values["memory"]));
    }

    [Fact]
    public void GpuGraphDoesNotMixAdapterHistoryAndPreservesUnavailableSamples()
    {
        var first = Gpu(1, 25);
        var second = Gpu(2, 75);
        var history = new LiveGraphHistory();
        history.Add(GraphSnapshot(1000, [first, second], 1));
        history.Add(GraphSnapshot(2000, [first with { LoadPercent = null }, second], 1));
        Assert.False(history.Add(GraphSnapshot(1500, [first, second], 2)));
        var before = history.Window(2000, TimeSpan.FromMinutes(1));
        Assert.Equal(25, before[0].Values["gpu"]);
        Assert.Null(before[1].Values["gpu"]);

        Assert.True(history.Add(GraphSnapshot(3000, [first, second], 2)));
        var after = history.Window(3000, TimeSpan.FromMinutes(1));
        Assert.Null(after[0].Values["gpu"]);
        Assert.Null(after[1].Values["gpu"]);
        Assert.Equal(75, after[2].Values["gpu"]);
        Assert.All(after, entry => Assert.Equal(12, entry.Values["memory"]));
    }

    [Fact]
    public void GpuGraphUsesSoleAdapterWithoutTargetAndDoesNotInventInvalidValues()
    {
        var history = new LiveGraphHistory();
        history.Add(GraphSnapshot(1000, [Gpu(1, double.NaN)], null));
        var point = Assert.Single(history.Window(1000, TimeSpan.FromMinutes(1)));
        Assert.Null(point.Values["gpu"]);
        Assert.Null(point.Values["gpu-temperature"]);
        Assert.Equal(1, point.Values["vram"]);
    }

    private static WindowsGpuSample Gpu(ulong luid, double? load) =>
        new(new(luid, $"GPU {luid}", 8L << 30, 0, "AMD", null), load,
            new Dictionary<string, double?>(), 1L << 30, 0);

    private static MonitorSnapshot GraphSnapshot(long milliseconds, IReadOnlyList<WindowsGpuSample> adapters, ulong? luid) =>
        new(DateTime.UnixEpoch.AddMilliseconds(milliseconds), new(42, "target", true, null, null, null, null),
            new OverlayTelemetry { MemoryAvailable = true, MemoryUsedGB = 12 }, 0,
            [new ProcessRow(42, "target", 0, 0, 0, false, 0, 0, null, null, 0, 0, true) { GpuAdapterLuid = luid }],
            [], [], 0, new(Severity.Good, 0, "", "", []), new(false, false, null, 0, 0, 0, 0),
            MonotonicMilliseconds: milliseconds) { GpuAdapters = adapters };

    [Theory]
    [InlineData(1, 61)]
    [InlineData(5, 301)]
    [InlineData(15, 901)]
    public void OverviewRangesUseRetainedSamplesAndBoundTheVisualEnvelope(int minutes, int expected)
    {
        var history = new MetricHistory();
        for (var index = 0; index <= 920; index++)
            history.Add(index * 1000L, DateTime.UnixEpoch.AddSeconds(index),
                new Dictionary<string, double?> { ["cpu"] = index == 899 ? 100 : 10 });
        var window = history.Window(920_000, TimeSpan.FromMinutes(minutes));
        Assert.Equal(expected, window.Count);
        var envelope = LiveGraph.Envelope(window.Select(point => (point.MonotonicMilliseconds, point.Values["cpu"])).ToArray(),
            920_000, TimeSpan.FromMinutes(minutes), 48);
        Assert.InRange(envelope.Count, 1, 48 * 4);
        Assert.Contains(envelope, point => point.Value == 100);
        Assert.Equal(window[0].MonotonicMilliseconds, envelope[0].Timestamp);
        Assert.Equal(920_000, envelope[^1].Timestamp);
        Assert.True(envelope.Zip(envelope.Skip(1)).All(pair => pair.First.Timestamp < pair.Second.Timestamp));
    }

    [Fact]
    public void ScrollingDoesNotResampleUnchangedInteriorHistory()
    {
        var samples = Enumerable.Range(0, 62)
            .Select(index => (Timestamp: index * 1000L, Value: (double?)((index * index * 17 + index * 7) % 101))).ToArray();
        var before = LiveGraph.Envelope(samples, 60_000, TimeSpan.FromMinutes(1), 8);
        var after = LiveGraph.Envelope(samples, 61_000, TimeSpan.FromMinutes(1), 8);
        Assert.Equal(before.Where(point => point.Timestamp is >= 10_000 and <= 50_000),
            after.Where(point => point.Timestamp is >= 10_000 and <= 50_000));
    }

    [Fact]
    public void OverviewEnvelopeDoesNotBridgeMissingOrInvalidSamples()
    {
        (long Timestamp, double? Value)[] samples =
        [
            (1000, 10), (2000, null), (3000, 30),
            (4000, double.NaN), (5000, 20), (10_000, 40), (11_000, 0)
        ];
        var envelope = LiveGraph.Envelope(samples, 11_000, TimeSpan.FromSeconds(12), 12);
        Assert.Contains(envelope, point => point.Timestamp == 2000 && point.Value is null);
        Assert.Contains(envelope, point => point.Timestamp == 4000 && point.Value is null);
        Assert.Contains(envelope, point => point.Timestamp > 5000 && point.Timestamp < 10_000 && point.Value is null);
        Assert.Contains(envelope, point => point.Timestamp == 10_000 && point.Value == 40);
        Assert.Equal((11_000L, (double?)0), envelope[^1]);
    }

    [Fact]
    public void ZoomAnchorsTheTimeUnderThePointerAndFreezes()
    {
        var viewport = new GraphViewport();
        viewport.Resume(200_000);
        var time = viewport.StartMilliseconds + viewport.DurationMilliseconds * 0.25;
        viewport.Zoom(0.5, 0.25, 0, 200_000);
        Assert.False(viewport.Following);
        Assert.Equal(30_000, viewport.DurationMilliseconds);
        Assert.Equal(time, viewport.StartMilliseconds + viewport.DurationMilliseconds * 0.25);
        var frozen = viewport.EndMilliseconds;
        viewport.Update(0, 210_000);
        Assert.Equal(frozen, viewport.EndMilliseconds);
    }

    [Fact]
    public void PanningAndZoomingCannotEscapeRetainedHistory()
    {
        var viewport = new GraphViewport();
        viewport.Resume(1_000_000);
        viewport.Pan(-2_000_000, 100_000, 1_000_000);
        Assert.Equal(100_000, viewport.StartMilliseconds);
        viewport.Pan(2_000_000, 100_000, 1_000_000);
        Assert.Equal(1_000_000, viewport.EndMilliseconds);
        viewport.Zoom(0.00001, 0.5, 100_000, 1_000_000);
        Assert.Equal(10_000, viewport.DurationMilliseconds);
        viewport.Zoom(10_000, 0.5, 100_000, 1_000_000);
        Assert.Equal(MetricHistory.RetentionMilliseconds, viewport.DurationMilliseconds);
        viewport.Resume(1_010_000);
        Assert.True(viewport.Following);
        Assert.Equal(1_010_000, viewport.EndMilliseconds);
    }

    [Fact]
    public void FrozenWindowMovesOnlyWhenRetainedHistoryExpires()
    {
        var viewport = new GraphViewport();
        viewport.Resume(1_000_000);
        viewport.Freeze();
        viewport.Update(900_000, 1_800_000);
        Assert.Equal(1_000_000, viewport.EndMilliseconds);
        viewport.Update(950_000, 1_850_000);
        Assert.Equal(950_000, viewport.StartMilliseconds);
        Assert.False(viewport.Following);
    }

    [Fact]
    public void HoverDoesNotBridgeMissingTimeAndScalingKeepsPeaks()
    {
        var metric = LiveGraph.Metrics.Single(metric => metric.Id == "cpu");
        MetricHistoryPoint[] points =
        [
            new(1000, DateTime.Now, new Dictionary<string, double?> { ["cpu"] = 20 }),
            new(10_000, DateTime.Now, new Dictionary<string, double?> { ["cpu"] = 140 }),
        ];
        Assert.Null(LiveGraph.Nearest(points, 5000));
        Assert.Same(points[0], LiveGraph.Nearest(points, 1300));
        Assert.Equal(200, LiveGraph.Maximum(points, [metric]), 5);
        Assert.Null(LiveGraph.Value(points[0], "unavailable"));
        Assert.Equal(100, LiveGraph.Maximum([], [metric]), 5);
        Assert.Equal(20, LiveGraph.Maximum([points[0]], [metric], fixedScale: false), 5);
    }

    [Fact]
    public void SampleInspectionKeepsZeroAndDoesNotSnapAcrossCollectionGaps()
    {
        (long Timestamp, double? Value)[] samples = [(1000, 0), (2000, null), (10_000, 75)];
        Assert.Equal((1000L, (double?)0), LiveGraph.NearestSample(samples, 1200));
        Assert.Equal((2000L, (double?)null), LiveGraph.NearestSample(samples, 2100));
        Assert.Null(LiveGraph.NearestSample(samples, 6000));
        Assert.Null(LiveGraph.NearestSample(samples, 11_501));
        Assert.Null(LiveGraph.NearestSample([], 1000));
        Assert.Null(LiveGraph.NearestSample(samples, double.NaN));
    }

    [Fact]
    public void ScalesUseZeroAndDoNotClipValuesAboveReference()
    {
        Assert.Equal(100, GraphScale.Maximum([1, 2], 100));
        Assert.Equal(200, GraphScale.Maximum([101], 100));
        Assert.Equal(0.5, GraphScale.Maximum([0.38, double.NaN, -2]));
        Assert.Equal(1, GraphScale.Maximum([]));
    }

    [Fact]
    public void DisabledOverlayMeasurementsAreNotInventedAsZero()
    {
        var snapshot = new MonitorSnapshot(DateTime.Now, null, null, 0, [], [], [], 0,
            new Verdict(Severity.Good, 0, "", "", []), new CollectorStatus(false, false, null, 0, 0, 0, 0)) with
        {
            System = new OverlayTelemetry { GpuLoadPercent = 90, MemoryUsedGB = 12 },
        };
        var values = LiveGraph.Read(snapshot);
        Assert.Null(values["gpu"]);
        Assert.Null(values["memory"]);
        snapshot = snapshot with
        {
            System = new OverlayTelemetry
            {
                GpuLoadAvailable = true,
                GpuLoadPercent = 0,
                MemoryAvailable = true,
                MemoryUsedGB = 12
            }
        };
        values = LiveGraph.Read(snapshot);
        Assert.Equal(0d, values["gpu"]);
        Assert.Equal(12d, values["memory"]);
    }

    [Fact]
    public void GatewayGraphUsesFreshProbeElapsedTimeInsteadOfRoundedWindowsRtt()
    {
        var now = DateTime.Now;
        var snapshot = new MonitorSnapshot(now, null, null, 0, [], [], [], 0,
            new Verdict(Severity.Good, 0, "", "", []), new CollectorStatus(false, false, null, 0, 0, 0, 0))
        {
            GatewayPing = new(now, "192.0.2.1", 0, "Reply") { ProbeTimeMs = 0.6 },
        };
        Assert.Equal(0.6, LiveGraph.Read(snapshot)["gateway"]);
        Assert.Null(LiveGraph.Read(snapshot with { Time = now.AddSeconds(5) })["gateway"]);
        Assert.Null(LiveGraph.Read(snapshot with { Time = now.AddSeconds(-1) })["gateway"]);
        Assert.Null(LiveGraph.Read(snapshot with { GatewayPing = snapshot.GatewayPing with { ProbeTimeMs = double.NaN } })["gateway"]);
    }
}
