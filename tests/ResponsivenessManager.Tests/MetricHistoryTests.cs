using ResponsivenessManager.Core.ResourceMonitor;

namespace ResponsivenessManager.Tests;

public sealed class MetricHistoryTests
{
    [Fact]
    public void DuplicateUiRefreshDoesNotInventAnotherSample()
    {
        var history = new MetricHistory();
        history.Add(1000, DateTime.Now, new Dictionary<string, double?> { ["load"] = 20 });
        history.Add(1000, DateTime.Now.AddSeconds(1), new Dictionary<string, double?> { ["load"] = 99 });
        Assert.Equal(20d, Assert.Single(history.Points).Values["load"]);
    }

    [Fact]
    public void RetentionAndGapsUseMonotonicTimeNotWallClockOrSampleCount()
    {
        var history = new MetricHistory();
        var time = DateTime.Now;
        history.Add(1000, time, new Dictionary<string, double?> { ["load"] = 20 });
        history.Add(910_000, time.AddHours(-1), new Dictionary<string, double?> { ["load"] = 30 });
        Assert.Single(history.Points);
        Assert.Empty(history.Window(980_000, TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public void InvalidMeasurementsRemainMissingNotZero()
    {
        var history = new MetricHistory();
        history.Add(1, DateTime.Now, new Dictionary<string, double?>
        {
            ["missing"] = null, ["nan"] = double.NaN, ["negative"] = -1, ["zero"] = 0,
        });
        var point = Assert.Single(history.Points);
        Assert.Null(point.Values["missing"]);
        Assert.Null(point.Values["nan"]);
        Assert.Null(point.Values["negative"]);
        Assert.Equal(0d, point.Values["zero"]);
    }
}
