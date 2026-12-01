using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Analysis;
using ResponsivenessManager.Core.ResourceMonitor;

namespace ResponsivenessManager.Tests;

public class UiSnapshotInboxTests
{
    private static MonitorSnapshot Sample(int number, Severity severity = Severity.Good) =>
        new(DateTime.UnixEpoch.AddMilliseconds(number * 250),
            new TargetSummary(1, "app", true, null, null, null, null), null, number,
            [], [], [new HitchEvent(DateTime.UnixEpoch.AddMilliseconds(number * 250), 1, "app", number, 1, [])],
            0, new Verdict(severity, severity == Severity.Problem ? 1 : 0, $"v{number}", "", []),
            new CollectorStatus(false, false, null, 0, 0, 0, 0), MonotonicMilliseconds: number * 250)
        {
            Defender = new DefenderLiveEvidence(DateTime.UnixEpoch.AddMilliseconds(number * 250),
                "app", number, null, null, null, null, false, 1, false),
        };

    [Fact]
    public void CoalescedRenderStillObservesEveryVerdictGraphDefenderAndHitchInOrder()
    {
        var inbox = new UiSnapshotInbox(8);
        Assert.True(inbox.Post(Sample(1)));
        Assert.False(inbox.Post(Sample(2, Severity.Problem)));
        Assert.False(inbox.Post(Sample(3)));
        var batch = inbox.Take(8);
        var graph = new LiveGraphHistory();
        var verdict = new TargetVerdictDisplay();
        var defender = new List<double?>();
        var hitches = new List<double>();
        foreach (var sample in batch.Snapshots)
        {
            graph.Add(sample);
            verdict.Observe(sample);
            defender.Add(sample.Defender!.CpuPercent);
            hitches.AddRange(sample.NewHitches.Select(hitch => hitch.FrameMs));
        }
        var latest = batch.Snapshots[^1];
        Assert.Equal("v2", verdict.Update(latest)!.Verdict.Headline);
        Assert.Equal(new double?[] { 1, 2, 3 }, defender);
        Assert.Equal(new double[] { 1, 2, 3 }, hitches);
        Assert.Equal(new double?[] { 1, 2, 3 }, graph.Window(1000, TimeSpan.FromSeconds(2))
            .Select(point => LiveGraph.Value(point, "cpu")));
        Assert.Null(batch.Overflow);
        Assert.False(inbox.Finish());
    }

    [Fact]
    public void OverflowDropsOldestReportsExactLossAndCanMarkGraphGap()
    {
        var inbox = new UiSnapshotInbox(2);
        var graph = new LiveGraphHistory();
        graph.Add(Sample(1));
        Assert.True(inbox.Post(Sample(2)));
        Assert.False(inbox.Post(Sample(3)));
        Assert.False(inbox.Post(Sample(4)));
        var batch = inbox.Take(2);
        Assert.Equal(1, batch.Overflow!.Count);
        Assert.Equal(500, batch.Overflow.FirstMilliseconds);
        graph.AddGap(batch.Overflow.FirstMilliseconds, batch.Overflow.FirstTime);
        foreach (var sample in batch.Snapshots) graph.Add(sample);
        var points = graph.Window(1000, TimeSpan.FromSeconds(2));
        Assert.Equal(new double?[] { 1, null, 3, 4 }, points.Select(point => LiveGraph.Value(point, "cpu")));
        Assert.False(inbox.Finish());
    }

    [Fact]
    public void SustainedBacklogAccountsForEverySnapshotAcrossMultipleDrains()
    {
        var inbox = new UiSnapshotInbox(17);
        var observed = new List<int>();
        long lost = 0;
        void Drain()
        {
            var batch = inbox.Take(5);
            lost += batch.Overflow?.Count ?? 0;
            observed.AddRange(batch.Snapshots.Select(snapshot => (int)snapshot.MachineCpuPercent));
            inbox.Finish();
        }

        for (var i = 1; i <= 500; i++)
        {
            inbox.Post(Sample(i));
            if (i % 23 == 0) Drain();
        }
        do { Drain(); } while (observed.Count + lost < 500);
        Assert.True(lost > 0);
        Assert.Equal(500, observed.Count + lost);
        Assert.Equal(observed.Order(), observed);
        Assert.Equal(observed.Count, observed.Distinct().Count());
    }

    [Fact]
    public void SchedulingTokenSurvivesPublishDuringDrainAndRearmsAfterEmpty()
    {
        var inbox = new UiSnapshotInbox(4);
        Assert.True(inbox.Post(Sample(1)));
        Assert.Single(inbox.Take(1).Snapshots);
        Assert.False(inbox.Post(Sample(2)));
        Assert.True(inbox.Finish());
        Assert.Single(inbox.Take(1).Snapshots);
        Assert.False(inbox.Finish());
        Assert.True(inbox.Post(Sample(3)));
        inbox.Close();
        Assert.False(inbox.Post(Sample(4)));
        Assert.False(inbox.Finish());
    }

    [Fact]
    public void FailedEnqueueRearmsOnNextPublishAndReportsRecoveryWithoutLosingEvidence()
    {
        var inbox = new UiSnapshotInbox(4);
        Assert.True(inbox.Post(Sample(1)));
        Assert.False(inbox.Post(Sample(2))); // Published while the first attempt was pending.
        Assert.False(inbox.TrySchedule(() => false, out var error));
        Assert.Null(error);
        Assert.True(inbox.Post(Sample(3)));
        Assert.True(inbox.TrySchedule(() => true, out error));
        Assert.Null(error);
        var batch = inbox.Take(4);
        Assert.Equal(new double[] { 1, 2, 3 }, batch.Snapshots.Select(snapshot => snapshot.MachineCpuPercent));
        Assert.Equal(1, batch.SchedulingFailures);
        Assert.Null(batch.Overflow);
        Assert.False(inbox.Finish());
        Assert.True(inbox.Post(Sample(4)));
        Assert.Equal(0, inbox.Take(4).SchedulingFailures);
        Assert.False(inbox.Finish());
    }

    [Fact]
    public void RepeatedEnqueueExceptionsPreserveOverflowAccountingAndShutdownStaysClosed()
    {
        var inbox = new UiSnapshotInbox(2);
        Assert.True(inbox.Post(Sample(1)));
        Assert.False(inbox.TrySchedule(() => throw new InvalidOperationException("dispatcher unavailable"), out var error));
        Assert.IsType<InvalidOperationException>(error);
        Assert.True(inbox.Post(Sample(2)));
        Assert.False(inbox.TrySchedule(() => false, out _));
        Assert.True(inbox.Post(Sample(3)));
        Assert.True(inbox.TrySchedule(() => true, out _));
        var batch = inbox.Take(2);
        Assert.Equal(2, batch.SchedulingFailures);
        Assert.Equal(1, batch.Overflow!.Count);
        Assert.Equal(new double[] { 2, 3 }, batch.Snapshots.Select(snapshot => snapshot.MachineCpuPercent));
        Assert.False(inbox.Finish());

        Assert.True(inbox.Post(Sample(4)));
        inbox.Close();
        Assert.False(inbox.TrySchedule(() => false, out _));
        Assert.False(inbox.Post(Sample(5)));
        Assert.Empty(inbox.Take(2).Snapshots);
        Assert.Equal(0, inbox.Take(2).SchedulingFailures);
        Assert.False(inbox.Finish());
    }

    [Fact]
    public async Task PublishRacingFailedEnqueueStillAllowsOneLaterRetry()
    {
        for (var i = 0; i < 100; i++)
        {
            var inbox = new UiSnapshotInbox(4);
            Assert.True(inbox.Post(Sample(1)));
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var post = Task.Run(async () => { await start.Task; return inbox.Post(Sample(2)); });
            var fail = Task.Run(async () => { await start.Task; return inbox.TrySchedule(() => false, out _); });
            start.SetResult();
            var results = await Task.WhenAll(post, fail);
            var nextSchedules = inbox.Post(Sample(3));
            Assert.NotEqual(results[0], nextSchedules);
            Assert.True(inbox.TrySchedule(() => true, out _));
            var batch = inbox.Take(4);
            Assert.Equal(3, batch.Snapshots.Count);
            Assert.Equal(1, batch.SchedulingFailures);
            Assert.False(inbox.Finish());
        }
    }

    [Fact]
    public async Task ConcurrentPublishAndFinishAlwaysLeaveOneScheduledDrain()
    {
        for (var i = 0; i < 100; i++)
        {
            var inbox = new UiSnapshotInbox(2);
            Assert.True(inbox.Post(Sample(1)));
            inbox.Take(1);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var post = Task.Run(async () => { await start.Task; return inbox.Post(Sample(2)); });
            var finish = Task.Run(async () => { await start.Task; return inbox.Finish(); });
            start.SetResult();
            var schedules = await Task.WhenAll(post, finish);
            Assert.Single(schedules, scheduled => scheduled);
            Assert.Single(inbox.Take(1).Snapshots);
            Assert.False(inbox.Finish());
        }
    }

    [Fact]
    public void PauseClassificationUsesSampleTimeNotDelayedDelivery()
    {
        var timeline = new SnapshotPauseTimeline();
        timeline.Change(1000, true);
        timeline.Change(2000, false);
        Assert.True(timeline.TryClassify(900, out var before));
        Assert.False(before);
        Assert.True(timeline.TryClassify(1500, out var during));
        Assert.True(during);
        Assert.True(timeline.TryClassify(2000, out var after));
        Assert.False(after);
        Assert.False(timeline.TryClassify(1500, out _));
    }

    [Fact]
    public void ExcessPauseTransitionsAreExplicitlyUnclassifiable()
    {
        var timeline = new SnapshotPauseTimeline();
        for (var i = 0; i < 520; i++) timeline.Change(i + 1, i % 2 == 0);
        Assert.False(timeline.TryClassify(4, out _));
        Assert.True(timeline.TryClassify(520, out var paused));
        Assert.False(paused);
    }

    [Fact]
    public void TargetRequestsRejectOldQueuedVerdictsEvenWhenOtherEvidenceIsObserved()
    {
        var display = new TargetVerdictDisplay();
        var graph = new LiveGraphHistory();
        var old = Sample(1, Severity.Problem);
        var current = Sample(2) with { TargetRequestVersion = 1 };
        display.Request(1);
        graph.Add(old);
        display.Observe(old);
        Assert.Null(display.Update(old));
        graph.Add(current);
        Assert.Equal("v2", display.Update(current)!.Verdict.Headline);
        Assert.Equal(2, graph.Window(1000, TimeSpan.FromSeconds(2)).Count);
    }

    [Fact]
    public void CaptureFiltersEventTimesButKeepsDelayedHitchFromPreviousTarget()
    {
        var buffer = new DefenderCaptureEvidence();
        var start = DateTime.UnixEpoch.AddMilliseconds(500);
        var end = DateTime.UnixEpoch.AddMilliseconds(750);
        var before = Sample(1);
        var during = Sample(2);
        var late = Sample(4) with
        {
            Target = new TargetSummary(2, "new", true, null, null, null, null),
            NewHitches = [new HitchEvent(end, 1, "old", 123, 10, [])],
        };
        foreach (var snapshot in new[] { before, during, late })
            buffer.Add(snapshot, snapshot.Defender!);
        buffer.NoteLoss(2);
        Assert.Single(buffer.Samples(start, end));
        Assert.Contains(buffer.Hitches(start, end), hitch => hitch.FrameMs == 123 && hitch.ProcessId == 1);
        Assert.Equal(2, buffer.UiSamplesLost);
        Assert.False(DefenderCaptureEvidence.ReachedWatermark(end.AddSeconds(5), end));
        Assert.True(DefenderCaptureEvidence.ReachedWatermark(end.AddSeconds(6), end));
    }

    [Fact]
    public void CaptureRetentionOverflowIsReportedOnlyWhenEvidenceWasActuallyDropped()
    {
        var buffer = new DefenderCaptureEvidence();
        var sample = Sample(1);
        for (var i = 0; i < 720; i++) buffer.Add(sample, sample.Defender!);
        Assert.False(buffer.SampleLimitReached);
        buffer.Add(sample, sample.Defender!);
        Assert.True(buffer.SampleLimitReached);
        for (var i = 0; i < 1280; i++) buffer.Add(sample, sample.Defender!);
        Assert.True(buffer.HitchLimitReached);
    }
}
