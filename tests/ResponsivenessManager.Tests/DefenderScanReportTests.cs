using System.Text.Json;
using ResponsivenessManager.Core.Analysis;

namespace ResponsivenessManager.Tests;

public sealed class DefenderScanReportTests
{
    [Fact]
    public void NativeRawDurationsAreHundredNanosecondsAndCostsAreRanked()
    {
        var report = DefenderScanReport.Parse(ReportJson());
        Assert.Equal(8.6048, report.TotalMs, 4);
        Assert.Equal(8.0463, report.MaximumMs, 4);
        Assert.Equal(4, report.SkippedCount);
        Assert.Equal(@"C:\slow.dat", report.Files[0].Path);
        Assert.Equal(8.0463, report.Files[0].TotalMs, 4);
        Assert.Equal(@"C:\app.exe", report.Processes[0].Path);
    }

    [Fact]
    public void ScanOverlapRequiresSameProcessAndActualTimeIntersection()
    {
        var report = DefenderScanReport.Parse(ReportJson());
        var scan = Assert.Single(report.LongestScans);
        HitchEvent Hitch(int id, DateTime end) => new(end, id, "app", 10, 1, []);
        Assert.Equal(1, report.CountOverlappingHitches(
        [
            Hitch(42, scan.End),
            Hitch(43, scan.End),
            Hitch(42, scan.Start),
            Hitch(42, scan.End.AddMilliseconds(10)),
        ]));
    }

    [Fact]
    public void AmsiEventsWithoutProcessIdsRemainUnattributed()
    {
        var json = ReportJson().Replace("\"ProcessId\":42,", "");
        var report = DefenderScanReport.Parse(json);
        var scan = Assert.Single(report.LongestScans);
        Assert.Null(scan.ProcessId);
        Assert.Equal(0, report.CountOverlappingHitches([new(scan.End, 42, "app", 10, 1, [])]));
        Assert.Equal(5, report.ScanCount);
    }

    [Fact]
    public void NoEventsAreValidButMissingOrInvalidEvidenceFailsExplicitly()
    {
        var empty = """
            {"Overview":{"StartTime":134382795280322698,"EndTime":134382795331905808,
            "RealTimeScans":0,"SkipScanCount":0,"RealTimeScansDuration":0,"MaxScanDuration":0},
            "TopFiles":null,"TopProcesses":[],"TopScans":[]}
            """;
        var report = DefenderScanReport.Parse(empty);
        Assert.Equal(0, report.ScanCount);
        Assert.Empty(report.Files);
        Assert.Throws<KeyNotFoundException>(() => DefenderScanReport.Parse("{}"));
        Assert.Throws<JsonException>(() => DefenderScanReport.Parse(empty.Replace("\"SkipScanCount\":0", "\"SkipScanCount\":1")));
        Assert.Throws<JsonException>(() => DefenderScanReport.Parse(empty.Replace("\"MaxScanDuration\":0", "\"MaxScanDuration\":-1")));
    }

    private static string ReportJson() => """
        {"Overview":{"StartTime":134382795280322698,"EndTime":134382795331905808,
        "RealTimeScans":5,"SkipScanCount":4,"RealTimeScansDuration":86048,"MaxScanDuration":80463},
        "TopFiles":[
        {"Path":"C:\\fast.dat","Count":1,"TotalDuration":1335,"MaxDuration":1335},
        {"Path":"C:\\slow.dat","Count":1,"TotalDuration":80463,"MaxDuration":80463}],
        "TopProcesses":[{"ProcessPath":"C:\\app.exe","Count":1,"TotalDuration":80463,"MaxDuration":80463}],
        "TopScans":[{"ProcessId":42,"StartTime":134382795297053019,"EndTime":134382795297133482}]}
        """;
}
