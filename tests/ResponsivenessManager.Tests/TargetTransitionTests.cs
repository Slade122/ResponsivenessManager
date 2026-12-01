using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Analysis;

namespace ResponsivenessManager.Tests;

public class TargetTransitionTests
{
    private static MonitorSnapshot Snapshot(long version, long time, int? target, Severity severity, string headline) =>
        new(DateTime.UnixEpoch.AddMilliseconds(time),
            target is int id ? new TargetSummary(id, $"process {id}", true, null, null, null, null) : null,
            null, 0, [], [], [], 0, new Verdict(severity, 0, headline, "", []),
            new CollectorStatus(false, false, null, 0, 0, 0, 0), MonotonicMilliseconds: time)
        { TargetRequestVersion = version };

    [Fact]
    public void VerdictDisplayRejectsQueuedSnapshotsAndResetsHistoryAndCadenceOnRepeatedPin()
    {
        var display = new TargetVerdictDisplay();
        var old = Snapshot(0, 1000, 1, Severity.Problem, "old");
        Assert.Equal("old", display.Update(old)!.Verdict.Headline);
        display.Request(1);
        display.Observe(old);
        Assert.Null(display.Update(old));
        var current = Snapshot(1, 1250, 1, Severity.Good, "current");
        Assert.Equal("current", display.Update(current)!.Verdict.Headline);
        display.Request(2);
        Assert.Null(display.Update(current));
        var next = Snapshot(2, 1500, 1, Severity.Good, "repeated");
        Assert.Equal("repeated", display.Update(next)!.Verdict.Headline);
    }

    [Fact]
    public void VerdictDisplayAllowsAcknowledgedFallbackAfterExitAndRejectsFrozenSnapshotOnResume()
    {
        var display = new TargetVerdictDisplay();
        var frozen = Snapshot(0, 1000, 1, Severity.Problem, "frozen");
        display.Update(frozen);
        display.Request(1);
        Assert.False(display.Accepts(frozen));
        Assert.Null(display.Update(frozen));
        var fallback = Snapshot(1, 2000, null, Severity.Good, "fallback");
        Assert.Equal("fallback", display.Update(fallback)!.Verdict.Headline);
    }

    [Fact]
    public void QueuedSnapshotsCannotAcknowledgeRapidOrRepeatedRequests()
    {
        var selection = new TargetSelection();
        var foreground = selection.Capture();
        var first = selection.Set(10);
        var second = selection.Set(20);
        var repeated = selection.Set(20);
        var unpin = selection.Set(null);

        foreach (var old in new[] { foreground, first, second, repeated })
            Assert.False(TargetSelection.Matches(unpin.Version, old.Version));
        Assert.True(TargetSelection.Matches(unpin.Version, selection.Capture().Version));
        Assert.Null(selection.Capture().ProcessId);
    }

    [Fact]
    public void ExitedPinFallsBackWithoutAcknowledgingAnOlderRequest()
    {
        var selection = new TargetSelection();
        var pin = selection.Set(10);
        var fallback = selection.ClearExited(pin);
        Assert.Null(fallback.ProcessId);
        Assert.True(TargetSelection.Matches(pin.Version, fallback.Version));
        Assert.Null(selection.Capture().ProcessId);

        var old = selection.Set(10);
        var newer = selection.Set(10);
        Assert.Same(old, selection.ClearExited(old));
        Assert.Same(newer, selection.Capture());
        Assert.False(TargetSelection.Matches(newer.Version, old.Version));
    }

    [Fact]
    public void ExitedOldPinCannotCancelUnpinOrDifferentPin()
    {
        var selection = new TargetSelection();
        var old = selection.Set(1);
        var unpin = selection.Set(null);
        selection.ClearExited(old);
        Assert.Same(unpin, selection.Capture());
        var next = selection.Set(2);
        selection.ClearExited(old);
        Assert.Same(next, selection.Capture());
    }

    [Fact]
    public void ConcurrentRepeatedRequestsHaveDistinctVersionsAndOldExitCannotClearLatest()
    {
        var selection = new TargetSelection();
        var requests = new TargetSelection.Request[128];
        Parallel.For(0, requests.Length, i => requests[i] = selection.Set(7));
        var latest = selection.Capture();
        Assert.Equal(requests.Length, requests.Select(request => request.Version).Distinct().Count());
        foreach (var old in requests.Where(request => !ReferenceEquals(request, latest)))
            selection.ClearExited(old);
        Assert.Same(latest, selection.Capture());
    }

    [Fact]
    public void PausedLatestSnapshotIsUsableOnlyAfterItAcknowledgesRequest()
    {
        var selection = new TargetSelection();
        var frozen = selection.Capture();
        var pin = selection.Set(5);
        // On resume, lastSnapshot may still be the frozen or an already queued sample.
        Assert.False(TargetSelection.Matches(pin.Version, frozen.Version));
        var sampledWhilePaused = selection.Capture();
        Assert.True(TargetSelection.Matches(pin.Version, sampledWhilePaused.Version));
        var unpin = selection.Set(null);
        Assert.False(TargetSelection.Matches(unpin.Version, sampledWhilePaused.Version));
    }

    [Fact]
    public void MissingOrReusedTargetClearsHitchesEvenWithoutFrameAnalysis()
    {
        (int ProcessId, long CreateTime) previous = (1, 10);
        List<HitchEvent> hitches = [new(DateTime.UnixEpoch, 1, "old", 100, 10, [])];
        MonitorEngine.ResetHitchesOnTargetChange(ref previous, (1, 10), hitches);
        Assert.Single(hitches);
        MonitorEngine.ResetHitchesOnTargetChange(ref previous, (0, 0), hitches);
        Assert.Empty(hitches);
        hitches.Add(new(DateTime.UnixEpoch, 1, "old", 100, 10, []));
        previous = (1, 10);
        MonitorEngine.ResetHitchesOnTargetChange(ref previous, (1, 11), hitches);
        Assert.Empty(hitches);
    }

    [Fact]
    public void InvalidPinsAreRejectedWithoutChangingRequest()
    {
        var selection = new TargetSelection();
        var before = selection.Capture();
        Assert.Throws<ArgumentOutOfRangeException>(() => selection.Set(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => selection.Set(-1));
        Assert.Same(before, selection.Capture());
    }
}
