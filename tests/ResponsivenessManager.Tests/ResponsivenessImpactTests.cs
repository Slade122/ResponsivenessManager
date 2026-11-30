using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Analysis;

namespace ResponsivenessManager.Tests;

public sealed class ResponsivenessImpactTests
{
    private static ProcessRow Row(string name = "app.exe", double cpu = 0, double thread = 0, double? ui = null, bool hung = false,
        double faults = 0, double? disk = null) =>
        new(1, name, cpu, thread, ui, hung, 0, faults, null, disk, 0, 0, false);

    [Fact]
    public void IdleProcessHasNoImpact() => Assert.Equal(ImpactScore.None, ResponsivenessImpact.For(Row(cpu: 1, thread: 5, ui: 2)));

    [Fact]
    public void ScoreIsWorstSymptomAndDirectSymptomsOutrankBusyThreads()
    {
        Assert.Equal(100, ResponsivenessImpact.For(Row(hung: true, thread: 100)).Score);
        var slowUi = ResponsivenessImpact.For(Row(ui: 200));
        var busy = ResponsivenessImpact.For(Row(thread: 100));
        Assert.Equal(100, slowUi.Score);
        Assert.Equal(60, busy.Score);
        Assert.StartsWith("100  UI probe took 200 ms", slowUi.Reasons);
    }

    [Fact]
    public void ReasonsIncludeOnlyReportableSymptomsAndKeepEqualScoreOrder()
    {
        var impact = ResponsivenessImpact.For(Row(cpu: 1, thread: 100, ui: 200, faults: 500, disk: 1));
        var reasons = impact.Reasons.Split('\n');
        Assert.Equal(3, reasons.Length);
        Assert.StartsWith("100  UI probe", reasons[0]);
        Assert.Contains("500 hard faults/s", reasons[1]);
        Assert.Contains("one thread", reasons[2]);
        Assert.DoesNotContain("whole CPU", impact.Reasons);
        Assert.DoesNotContain("disk requests", impact.Reasons);
    }

    [Fact]
    public void ReportingFloorRemainsInclusiveAndInvalidValuesAreExcluded()
    {
        Assert.Equal(ImpactScore.None, ResponsivenessImpact.For(Row(ui: 28.999)));
        Assert.Equal(5, ResponsivenessImpact.For(Row(ui: 29)).Score);
        var impact = ResponsivenessImpact.For(Row(ui: double.NaN, cpu: double.NaN, faults: double.NaN, thread: 100));
        Assert.Equal(60, impact.Score);
        Assert.DoesNotContain("NaN", impact.Reasons);
    }

    [Fact]
    public void InterruptTimingAssociationDoesNotCreateOrInflateResponsivenessImpact()
    {
        var at = new DateTime(2026, 1, 1, 12, 0, 0);
        var stalls = new Dictionary<int, ObservedStall> { [1] = new(at, "msedge.exe", "Created GPU work", 40, "nvlddmkm.sys", 1.49) };
        Assert.Equal(ImpactScore.None, ResponsivenessImpact.For(Row("msedge.exe"), stalls, at));
        Assert.Equal(ImpactScore.None, ResponsivenessImpact.For(Row("msedge.exe"), stalls, at.AddMinutes(1)));
        Assert.Equal(ImpactScore.None, ResponsivenessImpact.For(Row("msedge.exe"), stalls, at.AddMinutes(2)));
        Assert.Equal(ImpactScore.None, ResponsivenessImpact.For(Row("other.exe"), stalls, at));

        var measured = Row("msedge.exe", ui: 200);
        Assert.Equal(ResponsivenessImpact.For(measured), ResponsivenessImpact.For(measured, stalls, at));
        var busy = Row("msedge.exe", thread: 100);
        Assert.Equal(ResponsivenessImpact.For(busy), ResponsivenessImpact.For(busy, stalls, at));
    }
}
