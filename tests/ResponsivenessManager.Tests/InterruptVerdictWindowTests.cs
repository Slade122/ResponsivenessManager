using ResponsivenessManager.Core.Analysis;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core;

namespace ResponsivenessManager.Tests;

public class InterruptVerdictWindowTests
{
    private static CpuPerformanceSnapshot Sample(long time, params (string Name, double? Dpc, double? Isr)[] values) =>
        new(DateTime.UnixEpoch, values.Select(value => new CpuProcessorReading(value.Name, null, null, null, null, null)
        {
            DpcPercent = value.Dpc,
            InterruptPercent = value.Isr,
        }).ToArray(), null) { MonotonicMilliseconds = time };

    [Theory]
    [InlineData(250)]
    [InlineData(500)]
    [InlineData(1000)]
    [InlineData(2000)]
    public void ConstantInterruptActivityUsesFiveSecondsAtEverySupportedInterval(int interval)
    {
        var window = new InterruptVerdictWindow();
        window.Observe(Sample(0, ("0", 40, 10)));
        double? result = null;
        for (var time = interval; time < 5000 + interval; time += interval)
            result = window.Observe(Sample(time, ("0", 40, 10)));

        Assert.Equal(50, result);
    }

    [Fact]
    public void WeightsIntervalsPerProcessorAndClipsWindowEdge()
    {
        var window = new InterruptVerdictWindow();
        Assert.Null(window.Observe(Sample(0, ("0", 0, 0), ("1", 0, 0))));
        Assert.Null(window.Observe(Sample(1000, ("0", 100, 0), ("1", 0, 0))));
        Assert.Null(window.Observe(Sample(3000, ("0", 0, 0), ("1", 90, 10))));
        Assert.Equal(40, window.Observe(Sample(5000, ("0", 0, 0), ("1", 0, 0))));
        Assert.Equal(40, window.Observe(Sample(6000, ("0", 0, 0), ("1", 0, 0))));
        Assert.Equal(20, window.Observe(Sample(7000, ("0", 0, 0), ("1", 0, 0))));
    }

    [Fact]
    public void MissingCountersResetCoverageInsteadOfInventingZeros()
    {
        var window = new InterruptVerdictWindow();
        Assert.Null(window.Observe(Sample(0, ("0", 0, 0))));
        Assert.Null(window.Observe(Sample(2000, ("0", 40, 0))));
        Assert.Null(window.Observe(Sample(3000, ("0", null, 0))));
        Assert.Null(window.Observe(Sample(4000, ("0", 40, 0))));
        Assert.Null(window.Observe(Sample(6000, ("0", 40, 0))));
        Assert.Equal(40, window.Observe(Sample(9000, ("0", 40, 0))));
    }

    [Fact]
    public void ProcessorChangeAndLongGapRequireNewCoverage()
    {
        var window = new InterruptVerdictWindow();
        Assert.Null(window.Observe(Sample(0, ("0", 0, 0))));
        Assert.Null(window.Observe(Sample(2000, ("0", 50, 0))));
        Assert.Null(window.Observe(Sample(4000, ("1", 50, 0))));
        Assert.Null(window.Observe(Sample(8000, ("1", 50, 0))));
        Assert.Null(window.Observe(Sample(10000, ("1", 50, 0))));
        Assert.Equal(50, window.Observe(Sample(13000, ("1", 50, 0))));
    }

    [Fact]
    public void DuplicateAndInvalidProcessorReadingsResetCoverage()
    {
        var window = new InterruptVerdictWindow();
        Assert.Null(window.Observe(Sample(0, ("0", 0, 0))));
        Assert.Null(window.Observe(Sample(2000, ("0", 50, 0))));
        Assert.Null(window.Observe(Sample(3000, ("0", 50, 0), ("0", 50, 0))));
        Assert.Null(window.Observe(Sample(4000, ("0", double.NaN, 0))));
        Assert.Null(window.Observe(Sample(5000, ("0", 50, 0))));
        Assert.Null(window.Observe(Sample(7000, ("0", 50, 0))));
        Assert.Equal(50, window.Observe(Sample(10000, ("0", 50, 0))));
    }

    [Fact]
    public void BriefSpikeDoesNotBecomeSustainedInterruptFinding()
    {
        var window = new InterruptVerdictWindow();
        window.Observe(Sample(0, ("0", 0, 0)));
        double? average = null;
        for (var time = 250; time <= 5000; time += 250)
            average = window.Observe(Sample(time, ("0", time == 250 ? 80 : 0, 0)));

        Assert.Equal(4, average);
        var system = new OverlayTelemetry { MaxCoreDpcIsrAvailable = true, MaxCoreDpcIsrPercent = average!.Value };
        var verdict = VerdictEngine.Evaluate(new(null, null, system, 0, null, [], []) { InterruptWindowSeconds = 5 });
        Assert.DoesNotContain(verdict.Findings, finding => finding.Title.Contains("DPC/ISR kept"));
    }
}
