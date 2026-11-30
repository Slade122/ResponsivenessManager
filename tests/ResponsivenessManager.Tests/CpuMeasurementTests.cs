using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Hardware;
using ResponsivenessManager.Core.ResourceMonitor;

namespace ResponsivenessManager.Tests;

public sealed class CpuMeasurementTests
{
    private const long Second = TimeSpan.TicksPerSecond;

    private static CpuPerformanceSnapshot Sample() => new(DateTime.UnixEpoch, new[]
    {
        new CpuProcessorReading("0,0", 90, null, null, null, null) { BusyPercent = 60, UtilityPercent = 90, UserPercent = 45, PrivilegedPercent = 15 },
        new CpuProcessorReading("0,1", 30, null, null, null, null) { BusyPercent = 20, UtilityPercent = 30, UserPercent = 0, PrivilegedPercent = 0 },
    }, null) { UtilityPercent = 60, BusyPercent = 40 };

    [Fact]
    public void TimeUsesBusyTimeAndKeepsUserKernelRatio()
    {
        var measured = CpuPerformanceCounters.Measure(Sample(), CpuMeasurement.Time);
        Assert.Equal(40, measured.TotalPercent);
        Assert.Equal(60, measured.Processors[0].LoadPercent);
        Assert.Equal(45, measured.Processors[0].UserPercent!.Value, 6);
        Assert.Equal(15, measured.Processors[0].PrivilegedPercent!.Value, 6);
        Assert.Equal(90, measured.Processors[0].UtilityPercent);
    }

    [Fact]
    public void EtwUsesSchedulerTimeAndNeverFallsBack()
    {
        var frame = new CpuSchedulerFrame(new Dictionary<CpuLogicalProcessorId, double?>
        {
            [new(0, 0)] = 70, [new(0, 1)] = 10,
        }, 40, null);
        var measured = CpuPerformanceCounters.Measure(Sample(), CpuMeasurement.Etw, frame);
        Assert.Equal(40, measured.TotalPercent);
        Assert.Equal(70, measured.Processors[0].LoadPercent);
        Assert.Null(measured.Error);

        var missing = CpuPerformanceCounters.Measure(Sample(), CpuMeasurement.Etw,
            new(new Dictionary<CpuLogicalProcessorId, double?>(), null, "Access is denied."));
        Assert.Null(missing.TotalPercent);
        Assert.All(missing.Processors, reading => Assert.Null(reading.LoadPercent));
        Assert.Contains("Access is denied.", missing.Error);
    }

    [Fact]
    public void CapacityScalesBusyTimeByFastestObservedClock()
    {
        var sample = new CpuPerformanceSnapshot(DateTime.UnixEpoch, new[]
        {
            new CpuProcessorReading("0,0", 120, null, 120, null, null) { BusyPercent = 80, UtilityPercent = 96 },
            new CpuProcessorReading("0,1", 30, null, 90, null, null) { BusyPercent = 40, UtilityPercent = 36 },
        }, null) { BusyPercent = 60, UtilityPercent = 66 };
        var peak = new CpuClockPeak();
        Assert.Null(peak.PerformancePercent);
        peak.Observe(sample);
        Assert.Equal(120, peak.PerformancePercent);

        var measured = CpuPerformanceCounters.Measure(sample, CpuMeasurement.Capacity, peakPerformance: peak.PerformancePercent);
        Assert.Equal(80, measured.Processors[0].LoadPercent!.Value, 6);
        Assert.Equal(30, measured.Processors[1].LoadPercent!.Value, 6);
        Assert.Equal(55, measured.TotalPercent!.Value, 6);
        Assert.All(measured.Processors, reading => Assert.True(reading.LoadPercent <= reading.BusyPercent));
        Assert.Null(measured.Error);

        var unknown = CpuPerformanceCounters.Measure(sample, CpuMeasurement.Capacity);
        Assert.Null(unknown.TotalPercent);
        Assert.Contains("Capacity", unknown.Error);
    }

    [Fact]
    public void ClockPeakIgnoresIdleAndImplausibleSamples()
    {
        var peak = new CpuClockPeak();
        peak.Observe(new(DateTime.UnixEpoch, new[]
        {
            new CpuProcessorReading("0,0", 1, null, 150, null, null) { BusyPercent = 2 },
            new CpuProcessorReading("0,1", 50, null, 900, null, null) { BusyPercent = 50 },
        }, null));
        Assert.Null(peak.PerformancePercent);
        peak.Observe(new(DateTime.UnixEpoch, new[] { new CpuProcessorReading("0,0", 50, null, 110, null, null) { BusyPercent = 50 } }, null));
        peak.Observe(new(DateTime.UnixEpoch, new[] { new CpuProcessorReading("0,0", 50, null, 100, null, null) { BusyPercent = 50 } }, null));
        Assert.Equal(110, peak.PerformancePercent);
    }

    [Fact]
    public void UtilityIsNotCappedAtOneHundred()
    {
        var (load, scale) = CpuPerformanceCounters.UtilityLoad(90, 120);
        Assert.Equal(120, load);
        Assert.Equal(120d / 90, scale!.Value, 6);
    }

    [Fact]
    public void SchedulerCaptureBinsRunningTimePerProcessor()
    {
        CpuLogicalProcessorId[] processors = [new(0, 0), new(0, 1)];
        var capture = new CpuSchedulerCapture(processors, 10 * Second);
        capture.Switch(0, 42, 10 * Second);
        capture.Switch(1, 0, 10 * Second);
        capture.Switch(0, 0, 10 * Second + Second / 4);
        capture.Switch(1, 7, 10 * Second + Second / 2);
        capture.Switch(0, 0, 13 * Second);
        capture.Switch(1, 7, 13 * Second);

        var frame = capture.Snapshot(13 * Second);
        Assert.NotNull(frame);
        Assert.Equal(25, frame.Processors[processors[0]]!.Value, 6);
        Assert.Equal(50, frame.Processors[processors[1]]!.Value, 6);
        Assert.Equal(37.5, frame.Total!.Value, 6);
        Assert.Null(capture.Snapshot(13 * Second));

        var unavailable = capture.Snapshot(14 * Second, "scheduler events were lost.");
        Assert.Null(unavailable!.Total);
        Assert.Equal("scheduler events were lost.", unavailable.Status);
    }

    [Fact]
    public void SchedulerCaptureReportsUnknownUntilEveryProcessorIsCovered()
    {
        CpuLogicalProcessorId[] processors = [new(0, 0), new(0, 1)];
        var capture = new CpuSchedulerCapture(processors, 10 * Second);
        capture.Switch(0, 42, 10 * Second);
        capture.Switch(0, 0, 13 * Second);
        var frame = capture.Snapshot(13 * Second)!;
        Assert.Equal(100, frame.Processors[processors[0]]!.Value, 6);
        Assert.Null(frame.Processors[processors[1]]);
        Assert.Null(frame.Total);
    }
}
