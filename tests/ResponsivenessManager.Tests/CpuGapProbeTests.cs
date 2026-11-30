using System.Diagnostics;
using ResponsivenessManager.Core.Collectors;
using Xunit.Abstractions;

namespace ResponsivenessManager.Tests;

public sealed class CpuGapProbeTests(ITestOutputHelper output)
{
    private static readonly long Start = new DateTime(2026, 1, 1, 12, 0, 0).Ticks;

    private static TimedKernelEvent Interrupt(int cpu, double startUs, double endUs, KernelEventKind kind = KernelEventKind.Dpc) =>
        new(kind, Start + (long)(startUs * 10), Start + (long)(endUs * 10), (endUs - startUs) / 1000, 0, 0, cpu);

    [Theory]
    [InlineData(KernelEventKind.Dpc)]
    [InlineData(KernelEventKind.Isr)]
    public void SameCpuInterruptExplainsGap(KernelEventKind kind)
    {
        var summary = CpuGapProbe.Classify([new(2, Start, 100)], [Interrupt(2, 0, 100, kind)]);
        Assert.Equal(1, summary.Gaps);
        Assert.Equal(1, summary.ExplainedByInterrupts);
        Assert.Equal(0, summary.Unexplained);
        Assert.Empty(summary.WorstUnexplained);
    }

    [Fact]
    public void NoInterruptLeavesGapUnexplained()
    {
        var summary = CpuGapProbe.Classify([new(2, Start, 100)], []);
        Assert.Equal(1, summary.Unexplained);
        Assert.Equal(100, summary.WorstUnexplainedUs);
        Assert.Equal(1, summary.UnexplainedByCpu[2]);
        Assert.Single(summary.WorstUnexplained);
        Assert.Equal(0, summary.ObservedMs);
    }

    [Fact]
    public void DifferentCpuAndNonInterruptEventsCannotExplainGap()
    {
        var summary = CpuGapProbe.Classify([new(2, Start, 100)],
            [Interrupt(1, 0, 100), Interrupt(2, 0, 100, KernelEventKind.DiskIo)]);
        Assert.Equal(1, summary.Unexplained);
    }

    [Theory]
    [InlineData(0, 29, false)]
    [InlineData(0, 30, true)]
    [InlineData(70, 100, true)]
    [InlineData(101, 110, false)]
    public void PartialOverlapUsesHalfGapThresholdWithEdgeSlack(double startUs, double endUs, bool explained)
    {
        var summary = CpuGapProbe.Classify([new(2, Start, 100)], [Interrupt(2, startUs, endUs)]);
        Assert.Equal(explained ? 1 : 0, summary.ExplainedByInterrupts);
    }

    [Fact]
    public void OverlappingInterruptsAreNotDoubleCountedButDisjointCoverageIsCombined()
    {
        CpuGap[] gaps = [new(2, Start, 200)];
        var duplicates = CpuGapProbe.Classify(gaps, [Interrupt(2, 20, 40), Interrupt(2, 20, 40)]);
        Assert.Equal(1, duplicates.Unexplained);
        var combined = CpuGapProbe.Classify(gaps, [Interrupt(2, 20, 40), Interrupt(2, 150, 170)]);
        Assert.Equal(1, combined.ExplainedByInterrupts);
    }

    [Fact]
    public void WorstUnexplainedIsLimitedAndSorted()
    {
        var gaps = Enumerable.Range(1, 15).Select(index => new CpuGap(index % 2, Start, index * 100)).ToArray();
        var summary = CpuGapProbe.Classify(gaps, []);
        Assert.Equal(10, summary.WorstUnexplained.Count);
        Assert.Equal(1500, summary.WorstUnexplained[0].DurationUs);
        Assert.Equal(600, summary.WorstUnexplained[^1].DurationUs);
        Assert.Equal(15, summary.UnexplainedByCpu.Values.Sum());
    }

    [Fact]
    public void LiveProbeRecordsExposureAndSupportsRestart()
    {
        using var probe = new CpuGapProbe();
        var start = DateTime.Now.Ticks;
        probe.Start();
        Assert.True(probe.Running);
        probe.Start();
        Thread.Sleep(2000);
        probe.Stop();
        Assert.False(probe.Running);
        var end = DateTime.Now.Ticks;
        var observed = probe.ObservedMsBetween(start, end);
        Assert.True(observed > 0);
        var summary = CpuGapProbe.Classify(probe.GapsBetween(start, end), []);
        Assert.Equal(observed, summary.ObservedMs, 3);
        Assert.Equal(0, probe.ObservedMsBetween(end, start));
        probe.Start();
        Assert.True(probe.Running);
        probe.Stop();
        probe.Stop();
        probe.Dispose();
        probe.Dispose();
        Assert.Throws<ObjectDisposedException>(probe.Start);
    }

    [Fact]
    public void MeasureLiveOverheadAndRawGapsWhenRequested()
    {
        if (Environment.GetEnvironmentVariable("RM_MEASURE_CPU_GAPS") != "1") return;
        using var probe = new CpuGapProbe();
        probe.Start();
        Thread.Sleep(1000);
        probe.Stop();
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        var baselineCpuStart = process.TotalProcessorTime;
        var baselineWall = Stopwatch.StartNew();
        Thread.Sleep(30000);
        process.Refresh();
        var baselineCpu = (process.TotalProcessorTime - baselineCpuStart).TotalMilliseconds;
        var baselineSeconds = baselineWall.Elapsed.TotalSeconds;
        var start = DateTime.Now.Ticks;
        probe.Start();
        process.Refresh();
        var runningCpuStart = process.TotalProcessorTime;
        var runningWall = Stopwatch.StartNew();
        Thread.Sleep(30000);
        process.Refresh();
        var runningCpu = (process.TotalProcessorTime - runningCpuStart).TotalMilliseconds;
        var runningSeconds = runningWall.Elapsed.TotalSeconds;
        Thread.Sleep(30000);
        probe.Stop();
        Assert.False(probe.Running);
        var end = DateTime.Now.Ticks;
        var gaps = probe.GapsBetween(start, end);
        var baselinePercent = baselineCpu / (baselineSeconds * 10);
        var runningPercent = runningCpu / (runningSeconds * 10);
        output.WriteLine($"CPU baseline30s={baselineCpu:F3}ms ({baselinePercent:F3}% one core), probe30s={runningCpu:F3}ms ({runningPercent:F3}%), incremental={runningPercent - baselinePercent:F3}% one core");
        output.WriteLine($"LIVE wall={(end - start) / (double)TimeSpan.TicksPerSecond:F3}s observed={probe.ObservedMsBetween(start, end):F3}ms gaps={gaps.Count} worst={(gaps.Count == 0 ? 0 : gaps.Max(gap => gap.DurationUs)):F3}us");
        for (var cpu = 0; cpu < Environment.ProcessorCount; cpu++)
        {
            var cpuGaps = gaps.Where(gap => gap.Cpu == cpu).ToArray();
            output.WriteLine($"CPU {cpu}: gaps={cpuGaps.Length}, worst={(cpuGaps.Length == 0 ? 0 : cpuGaps.Max(gap => gap.DurationUs)):F3}us");
        }
        Assert.True(probe.ObservedMsBetween(start, end) > 0);
        Assert.True(runningPercent - baselinePercent <= 1.5, $"Incremental one-core overhead {runningPercent - baselinePercent:F3}% exceeds 1.5%.");
    }
}
