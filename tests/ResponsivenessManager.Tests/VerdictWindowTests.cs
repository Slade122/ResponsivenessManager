using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Analysis;

namespace ResponsivenessManager.Tests;

public class VerdictWindowTests
{
    private static Verdict Verdict(Severity severity, double level, string title) => new(severity, level, title, "", []);

    [Fact]
    public void RetainsWorstObservationForFiveSecondsAndThenExpiresIt()
    {
        var window = new VerdictWindow();
        var time = DateTime.UnixEpoch;
        window.Observe(1000, time, 1, 10, Verdict(Severity.Warning, 0.7, "warning"));
        window.Observe(1250, time.AddMilliseconds(250), 1, 10, Verdict(Severity.Good, 0, "good"));
        window.Observe(5999, time.AddMilliseconds(4999), 1, 10, Verdict(Severity.Notice, 0.45, "notice"));
        Assert.Equal("warning", window.Worst()!.Verdict.Headline);
        Assert.Equal(time, window.Worst()!.Time);
        window.Observe(6000, time.AddSeconds(5), 1, 10, Verdict(Severity.Good, 0, "good"));
        Assert.Equal("notice", window.Worst()!.Verdict.Headline);
    }

    [Fact]
    public void ChoosesMostRecentWhenSeverityAndLevelTie()
    {
        var window = new VerdictWindow();
        window.Observe(1, DateTime.UnixEpoch, 1, 10, Verdict(Severity.Warning, 0.7, "old"));
        window.Observe(2, DateTime.UnixEpoch, 1, 10, Verdict(Severity.Warning, 0.7, "new"));
        Assert.Equal("new", window.Worst()!.Verdict.Headline);
    }

    [Fact]
    public void TargetChangeAndClockResetDiscardOldEvidence()
    {
        var window = new VerdictWindow();
        window.Observe(1000, DateTime.UnixEpoch, 1, 10, Verdict(Severity.Problem, 1, "old"));
        window.Observe(1250, DateTime.UnixEpoch, 1, 11, Verdict(Severity.Good, 0, "new process"));
        Assert.Equal("new process", window.Worst()!.Verdict.Headline);
        window.Observe(1500, DateTime.UnixEpoch, 2, 20, Verdict(Severity.Warning, 0.7, "other"));
        Assert.Equal("other", window.Worst()!.Verdict.Headline);
        window.Observe(100, DateTime.UnixEpoch, 2, 20, Verdict(Severity.Good, 0, "reset"));
        Assert.Equal("reset", window.Worst()!.Verdict.Headline);
    }

    [Fact]
    public void DuplicateTimestampDoesNotReplaceEvidence()
    {
        var window = new VerdictWindow();
        window.Observe(1000, DateTime.UnixEpoch, 1, 10, Verdict(Severity.Good, 0, "first"));
        window.Observe(1000, DateTime.UnixEpoch, 1, 10, Verdict(Severity.Problem, 1, "duplicate"));
        Assert.Equal("first", window.Worst()!.Verdict.Headline);
    }
}
