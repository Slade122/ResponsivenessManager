using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Analysis;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Improvements;
using ResponsivenessManager.Core.Recording;

namespace ResponsivenessManager.Tests;

public sealed class HistoricalFrameEvidenceTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Local);
    private static readonly long Ms = TimeSpan.TicksPerMillisecond;
    private static readonly ProcessIdentity Subject = new(101, Start.AddMinutes(-1).ToFileTime(), "previously-unseen-ui.exe");

    private static MonitorSnapshot Snapshot(int second = 0, int frameCount = 1, int overlapCount = 3, int processes = 1)
    {
        var end = Start.AddSeconds(second).AddMilliseconds(-2000).Ticks;
        var hitches = Enumerable.Range(0, frameCount).Select(index =>
        {
            var frameEnd = end - index * 100 * Ms;
            var events = Enumerable.Range(0, overlapCount).Select(number =>
                new TimedKernelEvent((KernelEventKind)(number % 4), frameEnd - 40 * Ms, frameEnd - 10 * Ms, 30, 100, 101)).ToArray();
            return HitchCorrelator.Correlate(new(frameEnd - 50 * Ms, frameEnd, 50, 8), 101, Subject.Name,
                events, _ => new(new string('x', 250) + ".sys", "Fixture driver"), null);
        }).ToArray();
        var rows = Enumerable.Range(0, processes).Select(index => new ProcessRow(101 + index, $"fixture-{index}.exe",
            index % 8, index % 11, 1, false, 0, index % 5, null, null, 0, 1_000_000, index == 0,
            CreateTime: Subject.CreateTime)).ToArray();
        rows[0] = rows[0] with { Name = Subject.Name };
        return new(Start.AddSeconds(second), null, null, 10, rows, [], hitches, frameCount,
            new(Severity.Good, 0, "fixture", "", []), new(false, true, null, 0, 0, 1, 100),
            101, 1000L + second * 1000L, 1);
    }

    [Fact]
    public void NativeIntervalIntersectionSurvivesRecordingPersistence()
    {
        var frame = SessionRecorder.ToFrame(Snapshot());
        var history = frame.Evidence!.FrameHistory!;
        Assert.True(history.IsValid());
        var measured = Assert.Single(history.Frames);
        Assert.Equal(Subject, measured.Subject);
        Assert.Equal(3, measured.TotalKernelOverlaps);
        Assert.All(measured.KernelOverlaps, overlap => Assert.Equal(30, overlap.OverlapMs));
        Assert.Contains(measured.KernelOverlaps, overlap => overlap.Kind == KernelEventKind.DiskIo && overlap.ProcessId == 101);

        var json = JsonSerializer.Serialize(frame, RecordingJsonContext.Default.RecordingFrame);
        var parsed = SessionRecorder.ParseLine(json)!;
        Assert.Equal(measured, Assert.Single(parsed.Evidence!.FrameHistory!.Frames) with { KernelOverlaps = measured.KernelOverlaps });
        Assert.Equal(measured.KernelOverlaps, parsed.Evidence.FrameHistory.Frames[0].KernelOverlaps);
    }

    [Fact]
    public void UnrelatedIoAndNonoverlappingEventsAreNotAttachedToTheFrame()
    {
        var end = Start.Ticks;
        var hitch = HitchCorrelator.Correlate(new(end - 50 * Ms, end, 50, 8), 101, Subject.Name,
        [
            new(KernelEventKind.HardFault, end - 40 * Ms, end - 10 * Ms, 30, 0, 999),
            new(KernelEventKind.DiskIo, end - 40 * Ms, end - 10 * Ms, 30, 0, 999),
            new(KernelEventKind.Dpc, end + 1, end + Ms, 1, 100, -1),
        ], _ => new("fixture.sys", "Fixture"), null);
        Assert.Empty(hitch.KernelOverlaps);
        Assert.Equal(0, hitch.TotalKernelOverlaps);
    }

    [Fact]
    public void ExactOverlapDoesNotReuseTheCorrelatorsWeightedDiskScore()
    {
        var snapshot = Snapshot(overlapCount: 4);
        var hitch = Assert.Single(snapshot.NewHitches);
        Assert.Equal(15, Assert.Single(hitch.Causes, cause => cause.Kind == CauseKind.Disk).Ms);
        Assert.Equal(30, Assert.Single(hitch.KernelOverlaps, overlap => overlap.Kind == KernelEventKind.DiskIo).OverlapMs);
    }

    [Fact]
    public void EventsCrossingFrameBoundariesRetainFullIntervalsAndOnlyIntersectionDuration()
    {
        var end = Start.Ticks;
        var hitch = HitchCorrelator.Correlate(new(end - 50 * Ms, end, 50, 8), 101, Subject.Name,
            [new(KernelEventKind.HardFault, end - 100 * Ms, end - 20 * Ms, 80, 0, 101)], _ => new("", ""), null);
        var overlap = Assert.Single(hitch.KernelOverlaps);
        Assert.Equal(end - 100 * Ms, overlap.StartTicks);
        Assert.Equal(30, overlap.OverlapMs);
    }

    [Fact]
    public void BudgetsRetainLongestFramesAndOverlapsWithVisibleOmissions()
    {
        var snapshot = Snapshot(frameCount: 20, overlapCount: 100);
        var frame = SessionRecorder.ToFrame(snapshot);
        var history = frame.Evidence!.FrameHistory!;
        Assert.Equal(20, history.ObservedFrames);
        Assert.Equal(8, history.Frames.Count);
        Assert.All(history.Frames, item =>
        {
            Assert.Equal(100, item.TotalKernelOverlaps);
            Assert.Equal(8, item.KernelOverlaps.Count);
        });
    }

    [Fact]
    public void FramesFromBeforeTheCurrentProcessLifetimeAreNotReattributedAfterPidReuse()
    {
        var snapshot = Snapshot();
        var reused = snapshot with { Processes = [snapshot.Processes[0] with { CreateTime = Start.ToFileTime() }] };
        var history = FrameHistoryEvidence.From(reused);
        Assert.Empty(history.Frames);
        Assert.Equal(1, history.ObservedFrames);
    }

    [Fact]
    public void GenuineLegacyEvidenceDoesNotInventHistoricalEvents()
    {
        var frame = SessionRecorder.ToFrame(Snapshot());
        var json = JsonNode.Parse(JsonSerializer.Serialize(frame, RecordingJsonContext.Default.RecordingFrame))!;
        json["evidence"]!.AsObject().Remove("frameHistory");
        Assert.Null(SessionRecorder.ParseLine(json.ToJsonString())!.Evidence!.FrameHistory);
    }

    [Theory]
    [InlineData("count")]
    [InlineData("duration")]
    [InlineData("owner")]
    [InlineData("intersection")]
    public void MalformedHistoricalEventsAreRejectedNotDisplayed(string invalid)
    {
        var frame = SessionRecorder.ToFrame(Snapshot());
        var history = frame.Evidence!.FrameHistory!;
        var recorded = history.Frames[0];
        var overlap = recorded.KernelOverlaps[0];
        history = invalid switch
        {
            "count" => history with { ObservedFrames = 0 },
            "duration" => history with { Frames = [recorded with { FrameMs = 1000 }] },
            "owner" => history with { Frames = [recorded with
            {
                KernelOverlaps = [new(KernelEventKind.DiskIo, overlap.StartTicks, overlap.EndTicks, overlap.OverlapMs, 999, null)],
            }] },
            _ => history with { Frames = [recorded with { KernelOverlaps = [overlap with { OverlapMs = 999 }] }] },
        };
        Assert.False(history.IsValid());
        frame = frame with { Evidence = frame.Evidence with { FrameHistory = history } };
        Assert.Null(SessionRecorder.ParseLine(JsonSerializer.Serialize(frame, RecordingJsonContext.Default.RecordingFrame)));
    }

}
