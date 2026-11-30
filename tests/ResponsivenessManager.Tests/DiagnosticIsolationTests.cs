using System.Diagnostics;
using System.Text.Json;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Improvements;
using ResponsivenessManager.Core.Recording;

namespace ResponsivenessManager.Tests;

[Collection("Native wait probes")]
public sealed class DiagnosticIsolationTests
{
    private static readonly ProcessIdentity Subject = new(701, 70101, "unknown-ui.exe");

    private static MonitorSnapshot Snapshot(int second, double response = 1) => new(new DateTime(2026, 1, 1).AddSeconds(second),
        null, null, 1, [new(701, Subject.Name, 1, 1, response, false, 0, 0, null, null, 0, 1000, true, CreateTime: 70101)],
        [], [], 0, new(Severity.Good, 0, "diagnostic isolation fixture", "", []),
        new(false, false, null, 0, 0, 0, 0), 701, (second + 1) * 1000L, 1);

    private static RecordingFrame Frame(int second, double response = 1, bool diagnostic = false) =>
        SessionRecorder.ToFrame(Snapshot(second, response) with { DiagnosticCollectionActive = diagnostic });

    [Fact]
    public void BriefCollectionsBetweenTicksAndTenSecondRollingWashoutRemainMarked()
    {
        var previous = DiagnosticActivity.Generation;
        var scope = DiagnosticActivity.Enter();
        Assert.True(DiagnosticActivity.Since(ref previous));
        scope.Dispose();
        scope.Dispose();
        var endedBy = Stopwatch.GetTimestamp();
        Assert.True(DiagnosticActivity.Since(ref previous, endedBy));
        Assert.True(DiagnosticActivity.Since(ref previous, endedBy + 9 * Stopwatch.Frequency));
        Assert.False(DiagnosticActivity.Since(ref previous, endedBy + 11 * Stopwatch.Frequency));
        var beforeBrief = previous;
        using (DiagnosticActivity.Enter()) { }
        Assert.True(DiagnosticActivity.Since(ref beforeBrief, Stopwatch.GetTimestamp() + 11 * Stopwatch.Frequency));
        Assert.False(DiagnosticActivity.Since(ref beforeBrief, Stopwatch.GetTimestamp() + 11 * Stopwatch.Frequency));
    }

    [Fact]
    public void CompanionDiagnosticWorkUsesTheSameIsolationAndWashout()
    {
        var previous = DiagnosticActivity.Generation;
        using (MonitorEngine.BeginDiagnosticActivity())
        {
            Assert.True(DiagnosticActivity.Since(ref previous));
            Assert.True(DiagnosticActivity.Since(ref previous, Stopwatch.GetTimestamp() + 11 * Stopwatch.Frequency));
        }
        var endedBy = Stopwatch.GetTimestamp();
        Assert.True(DiagnosticActivity.Since(ref previous, endedBy));
        Assert.True(DiagnosticActivity.Since(ref previous, endedBy + 9 * Stopwatch.Frequency));
        Assert.False(DiagnosticActivity.Since(ref previous, endedBy + 11 * Stopwatch.Frequency));
    }

    [Fact]
    public void NestedCollectionsStayActiveUntilEveryScopeEnds()
    {
        var previous = DiagnosticActivity.Generation;
        var outer = DiagnosticActivity.Enter();
        var inner = DiagnosticActivity.Enter();
        outer.Dispose();
        Assert.True(DiagnosticActivity.Since(ref previous, Stopwatch.GetTimestamp() + 11 * Stopwatch.Frequency));
        inner.Dispose();
        Assert.True(DiagnosticActivity.Since(ref previous));
        Assert.False(DiagnosticActivity.Since(ref previous, Stopwatch.GetTimestamp() + 11 * Stopwatch.Frequency));
    }

    [Fact]
    public void NativeSnapshotProvenanceSurvivesRecordingSerialization()
    {
        var frame = Frame(1, diagnostic: true);
        Assert.True(frame.Evidence!.DiagnosticCollectionActive);
        var json = JsonSerializer.Serialize(frame, RecordingJsonContext.Default.RecordingFrame);
        Assert.True(SessionRecorder.ParseLine(json)!.Evidence!.DiagnosticCollectionActive);
        var legacy = System.Text.Json.Nodes.JsonNode.Parse(json)!;
        legacy["evidence"]!.AsObject().Remove("diagnosticCollectionActive");
        Assert.False(SessionRecorder.ParseLine(legacy.ToJsonString())!.Evidence!.DiagnosticCollectionActive);
        Assert.False(Frame(2).Evidence!.DiagnosticCollectionActive);
    }

    [Fact]
    public void RawRecordingStatisticsRemainVisibleButInstrumentedComparisonsCannotTurnGreen()
    {
        var before = RecordingSummary.Summarize("before.jsonl", [Frame(1) with { Fps = 30 }]);
        var after = RecordingSummary.Summarize("after.jsonl", [Frame(2, diagnostic: true) with { Fps = 60 }]);
        Assert.Equal(1, after.DiagnosticRows);
        Assert.Equal(60, after.AverageFps);
        var comparison = RecordingComparison.Compare(before, after);
        Assert.Contains(comparison, row => row.Metric == "Samples with extra diagnostics running" &&
            row.Change.Contains("not graded"));
        Assert.All(comparison, row => Assert.Null(row.Improved));
        var unchanged = RecordingComparison.Compare(before, before);
        Assert.Equal(8, unchanged.Count(row => row.Group == ComparisonRow.SummaryGroup));
    }

    [Fact]
    public void ComparingBusyTimeWithUtilityRecordingsFlagsTheMethodAndDoesNotGradeCpu()
    {
        var before = RecordingSummary.Summarize("before.jsonl", Enumerable.Range(1, 10).Select(second => Frame(second) with { MachineCpuPercent = 10, CpuUtility = false }).ToArray());
        var after = RecordingSummary.Summarize("after.jsonl", Enumerable.Range(1, 10).Select(second => Frame(second) with { MachineCpuPercent = 50, CpuUtility = true }).ToArray());
        Assert.True(after.CpuUtility);
        var comparison = RecordingComparison.Compare(before, after);
        Assert.Contains(comparison, row => row.Metric == "CPU method" && row.Before == "Busy" && row.After == "Utility");
        var total = Assert.Single(comparison, row => row.Metric == "Total CPU (avg)");
        Assert.Equal((null, "--"), (total.Improved, total.Change));
        Assert.NotNull(Assert.Single(RecordingComparison.Compare(after, after with { Metrics = before.Metrics }), row => row.Metric == "Total CPU (avg)").Improved);
    }
}
