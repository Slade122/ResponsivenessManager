using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Analysis;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Hardware;
using ResponsivenessManager.Core.Recording;

namespace ResponsivenessManager.Tests;

public sealed class RecordingAccuracyTests
{
    private static readonly DateTime Start = new(2026, 1, 1);
    private static ProcessRow Process(double? seconds = 2, bool available = true) =>
        new(42, "worker.exe", 10, 20, null, false, 0, 3, null, null, 6, 1024, true,
            DiskReadMBps: 4, DiskWriteMBps: 2, NetworkReceiveMbps: 8, NetworkSendMbps: 4)
        {
            KernelSampleSeconds = seconds,
            KernelCountersAvailable = available,
            GpuAvailable = false,
        };

    private static RecordingFrame Frame(int second, ProcessRow? process = null) =>
        SessionRecorder.ToFrame(new(Start.AddSeconds(second), null, null, 10, process is null ? [] : [process],
            [], [], 0, new(Severity.Good, 0, "No observation", "", []), new(false, true, null, 0, 0, 0, 0),
            MonotonicMilliseconds: 1000 + second * 1000, SampleSeconds: 1));

    [Fact]
    public void ProcessRatesUseActualSampleDurationAndBinaryDiskUnits()
    {
        var metrics = RecordingMetrics.From([Frame(0, Process())]);
        var group = RecordingMetrics.ProcessGroupPrefix + "worker.exe";
        Assert.Equal(3 * 1_048_576.0, metrics.Single(metric => metric.Group == group && metric.Name == "Disk rate (avg)").Value);
        Assert.Equal(750_000.0, metrics.Single(metric => metric.Group == group && metric.Name == "Network rate (avg)").Value);
        Assert.Equal(3, metrics.Single(metric => metric.Group == group && metric.Name == "Hard faults (avg)").Value);
        Assert.Null(metrics.Single(metric => metric.Group == group && metric.Name == "Hard faults (avg)").HigherIsBetter);
        Assert.DoesNotContain(metrics, metric => metric.Group == group && metric.Name == "GPU (avg)");
    }

    [Fact]
    public void SystemPageInputsAreSeparatedFromLegacyMeasurements()
    {
        var frame = Frame(0);
        var native = frame with { Evidence = frame.Evidence! with
        {
            System = new OverlayTelemetry { Source = SystemTelemetryCollector.NativeSource, HardFaultsAvailable = true, HardFaultsPerSecond = 500 },
        }};
        var legacy = frame with { Evidence = frame.Evidence! with
        {
            System = new OverlayTelemetry { HardFaultsAvailable = true, HardFaultsPerSecond = 25 },
        }};

        var metric = RecordingMetrics.From([native]).Single(item => item.Name == "System page-ins (avg)");
        Assert.Equal(500, metric.Value);
        Assert.Null(metric.HigherIsBetter);
        Assert.DoesNotContain(RecordingMetrics.From([legacy]), item => item.Name == metric.Name);
        Assert.Contains(RecordingMetrics.From([legacy]), item => item.Name == "System page-ins / faults (legacy source) (avg)" && item.Value == 25);
    }

    [Fact]
    public void ForegroundHardFaultCountsAreNotGradedAsBetterOrWorse()
    {
        var frame = Frame(0) with { TargetHardFaultsPerSecond = 500 };
        var metric = RecordingMetrics.From([frame]).Single(item => item.Name == "Hard faults (foreground) (avg)");
        Assert.Null(metric.HigherIsBetter);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(0.0, true)]
    [InlineData(-1.0, true)]
    [InlineData(2.0, false)]
    public void UnavailableProcessCountersDoNotBecomeZeroRates(double? seconds, bool available)
    {
        var metrics = RecordingMetrics.From([Frame(0, Process(seconds, available))]);
        Assert.DoesNotContain(metrics, metric => metric.Group.StartsWith(RecordingMetrics.ProcessGroupPrefix) &&
            (metric.Name.StartsWith("Disk rate") || metric.Name.StartsWith("Network rate")));
    }

    [Fact]
    public void SummaryUsesMonotonicDurationAcrossWallClockChanges()
    {
        var first = Frame(0);
        var last = Frame(10) with { Time = Start.AddHours(-1) };
        var summary = RecordingSummary.Summarize("sample", [first, last]);
        Assert.Equal(TimeSpan.FromSeconds(11), summary.Duration);
    }

    [Fact]
    public void GatewaySummaryIgnoresStaleAndDuplicateProbeResults()
    {
        var probe = new GatewayPingSample(Start, "192.0.2.1", 0, "Reply") { ProbeTimeMs = 0.5 };
        var frames = new[]
        {
            Frame(0) with { GatewayPing = probe },
            Frame(1) with { GatewayPing = probe },
            Frame(2) with { GatewayPing = probe with { Time = Start.AddSeconds(2), ProbeTimeMs = 1.5 } },
            Frame(10) with { GatewayPing = probe with { ProbeTimeMs = 100 } },
        };
        var metric = RecordingMetrics.From(frames).Single(metric => metric.Name == "Gateway probe elapsed time (avg)");
        Assert.Equal(1, metric.Value);
    }

    [Fact]
    public void GpuDeviceCreationRateDoesNotDependOnSampleGrouping()
    {
        var first = Frame(0);
        var last = Frame(59);
        var combined = first with { Evidence = first.Evidence! with
        {
            GpuCreations = [new(Start, 42, "worker.exe", 4, 10)],
        }};
        var splitFirst = first with { Evidence = first.Evidence! with
        {
            GpuCreations = [new(Start, 42, "worker.exe", 2, 5)],
        }};
        var splitLast = last with { Evidence = last.Evidence! with
        {
            GpuCreations = [new(Start.AddSeconds(59), 42, "worker.exe", 2, 5)],
        }};

        static double Rate(RecordingFrame[] frames) => RecordingMetrics.From(frames)
            .Single(metric => metric.Name == "GPU device creations per minute").Value;
        Assert.Equal(4, Rate([combined, last]));
        Assert.Equal(4, Rate([splitFirst, splitLast]));
    }

    [Fact]
    public void RepeatedKernelWindowIsCountedOnceWithoutDiscardingCpuSamples()
    {
        var first = Frame(0, Process(1)) with { TopDriverLongestMs = 2 };
        first = first with { Evidence = first.Evidence! with
        {
            KernelEventWindowEndTicks = 10,
            KernelDriverWindowEndTicks = 10,
            KernelSampleSeconds = 1,
            InterruptDrivers = [new("example.sys", 8, 0, 20, 2, Start)],
        }};
        var repeated = first with { MachineCpuPercent = 90 };
        var next = Frame(1, Process(1) with { DiskReadMBps = 0, DiskWriteMBps = 0 }) with
        {
            TopDriverLongestMs = 4,
        };
        next = next with { Evidence = next.Evidence! with
        {
            KernelEventWindowEndTicks = 20,
            KernelDriverWindowEndTicks = 20,
            KernelSampleSeconds = 1,
            InterruptDrivers = [new("example.sys", 4, 0, 10, 4, Start)],
        }};

        var metrics = RecordingMetrics.From([first, repeated, repeated, repeated, next]);
        Assert.Equal(3 * 1_048_576.0, metrics.Single(item => item.Group == "Process: worker.exe" && item.Name == "Disk rate (avg)").Value);
        Assert.Equal(2, metrics.Single(item => item.Group == "Driver: example.sys" && item.Name == "Samples among longest").Value);
        Assert.Equal(58, metrics.Single(item => item.Name == "Total CPU (avg)").Value);
    }

    [Fact]
    public void ProcessFirstSeenInLaterCopyOfWindowStillHasIoRecorded()
    {
        var empty = Frame(0);
        empty = empty with { Evidence = empty.Evidence! with { KernelEventWindowEndTicks = 10 } };
        var present = Frame(1, Process(1));
        present = present with { Evidence = present.Evidence! with { KernelEventWindowEndTicks = 10 } };

        var metrics = RecordingMetrics.From([empty, present]);
        Assert.Equal(6 * 1_048_576.0, metrics.Single(item => item.Group == "Process: worker.exe" && item.Name == "Disk rate (avg)").Value);
    }

    [Fact]
    public void DriverCountsUseTheirOwnDurationWhenIoWindowDiffers()
    {
        var frame = Frame(0);
        frame = frame with { Evidence = frame.Evidence! with
        {
            KernelSampleSeconds = 1,
            KernelDriverSampleSeconds = 0.25,
            InterruptDrivers = [new("example.sys", 8, 0, 20, 1, Start)],
        }};

        var metrics = RecordingMetrics.From([frame]);
        Assert.Equal(32, metrics.Single(item => item.Group == "Driver: example.sys" && item.Name == "DPCs (avg)").Value);
    }

    [Fact]
    public void FilterSummaryDeduplicatesItsOwnWindowsIndependently()
    {
        var first = Frame(0);
        first = first with { Evidence = first.Evidence! with
        {
            FilterWindowEndTicks = 10,
            FileSystemFilters = [new FilterRow("filter.sys", "", null, 2, 1, 1)],
        }};
        var next = first with { Evidence = first.Evidence! with
        {
            FilterWindowEndTicks = 20,
            FileSystemFilters = [new FilterRow("filter.sys", "", null, 4, 1, 1)],
        }};

        var metrics = RecordingMetrics.From([first, first, first, first, next]);
        Assert.Equal(3, metrics.Single(item => item.Group == "Filter: filter.sys" && item.Name == "Callbacks (avg)").Value);
    }

    [Fact]
    public void RecordingMetricsKeepGpuTelemetrySeparatePerAdapter()
    {
        var frame = Frame(0);
        frame = frame with
        {
            Evidence = frame.Evidence! with
            {
                GpuStates =
                [
                    Gpu(0, "RTX A", 30, 65),
                    Gpu(1, "RTX B", 80, 90),
                ],
            },
        };

        var metrics = RecordingMetrics.From([frame]);

        Assert.Equal(30, metrics.Single(metric => metric.Group == "GPU 0: RTX A" && metric.Name == "Load (avg)").Value);
        Assert.Equal(80, metrics.Single(metric => metric.Group == "GPU 1: RTX B" && metric.Name == "Load (avg)").Value);
        Assert.Equal(90, metrics.Single(metric => metric.Group == "GPU 1: RTX B" && metric.Name == "Temperature (peak)").Value);
        Assert.DoesNotContain(metrics, metric => metric.Group == "GPU");
    }

    private static NvmlGpuSample Gpu(int index, string name, double load, double temperature) =>
        new(Start, index, name, $"00000000:0{index + 1}:00.0", 0, 2000, 1000, 100, 200, temperature,
            load, 20, 0, 4, 16, 4, 16, 0, 30, 4L << 30, 12L << 30);

    [Fact]
    public void DriverCountsUseDrainDurationAndCumulativeLossIsNotSummed()
    {
        var first = Frame(0);
        first = first with
        {
            Evidence = first.Evidence! with
            {
                EventsLost = 3,
                KernelSampleSeconds = 2,
                InterruptDrivers = [new("example.sys", 8, 0, 20, 1, Start)],
            },
        };
        var next = first with { Time = Start.AddSeconds(1) };
        var metrics = RecordingMetrics.From([first, next]);
        Assert.Equal(3, metrics.Single(metric => metric.Name == "Session event-loss counter (peak)").Value);
        Assert.Equal(4, metrics.Single(metric => metric.Group == "Driver: example.sys" && metric.Name == "DPCs (avg)").Value);
        Assert.Equal(1, metrics.Single(metric => metric.Group == "Driver: example.sys" && metric.Name == "Aggregate interrupt time (avg)").Value * CpuShare.Processors, 9);
    }

    [Fact]
    public void SummaryDoesNotAverageInvalidMeasurements()
    {
        var summary = RecordingSummary.Summarize("sample",
            [Frame(0) with { Fps = double.NaN, LatencyMs = -1 }, Frame(1) with { Fps = 60, LatencyMs = 2 }]);
        Assert.Equal(60, summary.AverageFps);
        Assert.Equal(2, summary.AverageLatencyMs);
    }

    [Fact]
    public void DetailedFrameStatisticsRejectNegativeMeasurements()
    {
        var invalid = Frame(0) with { Fps = -10, OnePercentLowFps = -5, LatencyMs = -1 };
        var valid = Frame(1) with { Fps = 60, OnePercentLowFps = 45, LatencyMs = 2 };
        var metrics = RecordingMetrics.From([invalid, valid]);

        Assert.Equal(60, metrics.Single(metric => metric.Name == "Frame / Present rate (/s) (lowest)").Value);
        Assert.Equal(45, metrics.Single(metric => metric.Name == "1% low rate (/s) (lowest)").Value);
        Assert.Equal(2, metrics.Single(metric => metric.Name == "Latency (peak)").Value);
        Assert.DoesNotContain(RecordingMetrics.From([invalid]), metric =>
            metric.Group == "Frames & latency" && (metric.Name.StartsWith("Frame / Present rate") ||
                metric.Name.StartsWith("1% low rate") || metric.Name.StartsWith("Latency")));
    }

    [Fact]
    public void FrameRateComparisonsAreNotGradedAsBetterOrWorse()
    {
        var before = RecordingSummary.Summarize("before", [Frame(0) with { Fps = 30, OnePercentLowFps = 20 }]);
        var after = RecordingSummary.Summarize("after", [Frame(1) with { Fps = 60, OnePercentLowFps = 40 }]);

        var rows = RecordingComparison.Compare(before, after);

        var rates = rows.Where(row => row.Metric.Contains("rate (/s)", StringComparison.Ordinal)).ToArray();
        Assert.Equal(4, rates.Length);
        Assert.All(rates, row => Assert.Null(row.Improved));
        Assert.All(rates, row => Assert.NotEqual("--", row.Change));
    }

    [Fact]
    public void ComparisonKeepsChangedProcessGroupsOrderedAndIncludesNewAndMissingMetrics()
    {
        var before = RecordingSummary.Summarize("before", [Frame(0)]) with
        {
            Metrics =
            [
                new("Process: small", "CPU", 10),
                new("CPU", "Load", 50),
                new("Process: large", "CPU", 10),
                new("Process: removed", "Memory", 100),
            ],
        };
        var after = before with
        {
            Metrics =
            [
                new("Process: small", "CPU", 11),
                new("Process: large", "CPU", 30),
                new("CPU", "Load", 50),
                new("Process: new", "Memory", 100),
            ],
        };

        var details = RecordingComparison.Compare(before, after)
            .Where(row => row.Group != ComparisonRow.SummaryGroup).ToArray();

        Assert.Equal(["CPU", "Process: large", "Process: new", "Process: removed", "Process: small"],
            details.Select(row => row.Group));
        Assert.Equal("same", details[0].Change);
        Assert.Equal("new", details.Single(row => row.Group == "Process: new").Change);
        Assert.Equal("gone", details.Single(row => row.Group == "Process: removed").Change);
        Assert.All(details.Where(row => row.Group is "Process: new" or "Process: removed"),
            row => Assert.True(row.Notable));
    }

    [Fact]
    public void RapidRecordingRestartsPreserveBothFiles()
    {
        var directory = Path.Combine(Path.GetTempPath(), "rm-recording-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var recorder = new SessionRecorder(directory);
            var first = recorder.Start("worker");
            recorder.Stop();
            var second = recorder.Start("worker");
            recorder.Stop();
            Assert.NotEqual(first, second);
            Assert.True(File.Exists(first));
            Assert.True(File.Exists(second));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
