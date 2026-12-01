using ResponsivenessManager.Core.Analysis;

namespace ResponsivenessManager.Tests;

public class VerdictBaselineTests
{
    [Theory]
    [InlineData(250)]
    [InlineData(500)]
    [InlineData(1000)]
    [InlineData(2000)]
    public void EarlierMinuteBaselineWorksAtEverySupportedInterval(int interval)
    {
        var baseline = new VerdictBaseline();
        double? result = null;
        for (var time = 1000; time <= 69000; time += interval)
            result = baseline.Observe(time, time >= 64000 ? 100 : 2);

        Assert.Equal(2, result);
    }

    [Fact]
    public void ComparesAgainstEarlierMinuteWithoutIncludingRecentSpike()
    {
        var baseline = new VerdictBaseline();
        for (var second = 1; second <= 65; second++)
            Assert.Null(baseline.Observe(second * 1000, second > 60 ? 100 : 2));
        Assert.Equal(2, baseline.Observe(66000, 100));
    }

    [Fact]
    public void MissingDataAndLongGapsInvalidateBaseline()
    {
        var baseline = new VerdictBaseline();
        for (var second = 1; second <= 66; second++) baseline.Observe(second * 1000, 2);
        Assert.Equal(2, baseline.Observe(67000, 2));
        Assert.Null(baseline.Observe(68000, null));
        Assert.Null(baseline.Observe(69000, 2));
        Assert.Null(baseline.Observe(73000, 2));
    }

    [Fact]
    public void DuplicateTimestampDoesNotCountAsAnotherObservation()
    {
        var baseline = new VerdictBaseline();
        for (var second = 1; second <= 65; second++)
        {
            baseline.Observe(second * 1000, 2);
            baseline.Observe(second * 1000, 200);
        }
        Assert.Equal(2, baseline.Observe(66000, 2));
    }

    [Fact]
    public void PerSecondMediansPreventFastRefreshFromDominatingBaseline()
    {
        var baseline = new VerdictBaseline();
        for (var time = 1000; time <= 66000; time += 250)
        {
            var value = time < 31000 ? 2 : 8;
            baseline.Observe(time, value);
        }
        Assert.InRange(baseline.Observe(66250, 8)!.Value, 4, 8);
    }
}
