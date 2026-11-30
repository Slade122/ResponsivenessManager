using System.Text.Json;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Improvements;
using ResponsivenessManager.Core.Recording;

namespace ResponsivenessManager.Tests;

public sealed class EventLogEvidenceTests
{
    private static readonly long Ms = TimeSpan.TicksPerMillisecond;
    private static readonly DateTime Started = new(2026, 1, 1, 12, 0, 0);
    private static readonly ProcessIdentity Subject = new(101, Started.AddMinutes(-1).ToFileTime(), "unrecognized-app.exe");
    private static readonly EventThreadIdentity Thread = new(Subject, 201, Subject.CreateTime + 1);
    private static readonly UiProbeIdentity Probe = new(300, 201);
    private static long At(int milliseconds) => (1000L + milliseconds) * Ms;

    [Theory]
    [InlineData(long.MinValue)]
    [InlineData(-1L)]
    [InlineData(0L)]
    [InlineData(1L)]
    [InlineData(9_999_999L)]
    [InlineData(10_000_001L)]
    [InlineData(long.MaxValue)]
    public void EventClockPreservesExactTicksWithoutIntermediateOverflow(long counter)
    {
        var expected = (long)((Int128)counter * TimeSpan.TicksPerSecond / System.Diagnostics.Stopwatch.Frequency);
        Assert.Equal(expected, EventClock.FromCounter(counter));
    }

    [Fact]
    public async Task UnselectedSwitchStillPublishesDeliveryCoverageToTheReader()
    {
        var history = new RollingEventHistory();
        history.Track([Thread], At(0));
        history.Switch(0, Thread.ThreadId, At(1), SchedulerState.Ready, 0, 0);
        history.Switch(Thread.ThreadId, 0, At(10), SchedulerState.Waiting, 5, 0);
        Assert.False(history.Capture(Thread, ResponseWindowKind.UiMessage, At(1), At(20), true, Probe, 0).Complete);

        await Task.Run(() => history.Switch(301, 302, At(30), SchedulerState.Unknown, 0, 0));

        var captured = history.Capture(Thread, ResponseWindowKind.UiMessage, At(1), At(20), true, Probe, 0);
        Assert.True(captured.Complete, captured.Coverage);
        Assert.Equal(2, captured.Scheduler.Count);
    }

    private static ResponseEventWindow Window(SchedulerState state = SchedulerState.Ready) =>
        new(Thread, ResponseWindowKind.UiMessage, At(10), At(110), true, Probe, true, "Measured scheduler coverage.",
            [new(At(10), At(110), state, null, 0)], []);

    [Fact]
    public void PreIncidentTransitionsAreClippedToTheActualResponseWindow()
    {
        var history = new RollingEventHistory();
        history.Track([Thread], At(0));
        history.Switch(0, 201, At(1), SchedulerState.Ready, 0, 2);
        history.Switch(201, 0, At(10), SchedulerState.Ready, 0, 2);
        history.Switch(0, 201, At(90), SchedulerState.Ready, 0, 2);
        history.Switch(201, 0, At(120), SchedulerState.Waiting, 5, 2);
        var window = history.Capture(Thread, ResponseWindowKind.UiMessage, At(10), At(110), true, Probe, 0);
        Assert.True(window.Complete, window.Coverage);
        Assert.Equal(2, window.Scheduler.Count);
        Assert.Equal(80 * Ms, window.Scheduler.Single(interval => interval.State == SchedulerState.Ready).End -
            window.Scheduler.Single(interval => interval.State == SchedulerState.Ready).Start);
        var log = new EventLogEvidence(0, 0, 0, [window]);
        Assert.True(log.IsValid());
    }

    [Fact]
    public void RingCapsAndWindowBudgetsAreExplicit()
    {
        var history = new RollingEventHistory();
        history.Track([Thread], At(0));
        for (var index = 1; index <= RollingEventHistory.MaximumEvents; index++)
        {
            history.Switch(0, 201, At(index * 2), SchedulerState.Ready, 0, 0);
            history.Switch(201, 0, At(index * 2 + 1), SchedulerState.Ready, 0, 0);
            history.AddIo(201, At(index * 2), At(index * 2 + 1), false);
        }
        Assert.InRange(history.RetainedCount, 0, RollingEventHistory.MaximumEvents);
        Assert.True(history.Dropped > 0);
        Assert.False(history.Capture(Thread, ResponseWindowKind.UiMessage, At(1), At(100), true, Probe, 0).Complete);
        Assert.False(history.Capture(Thread, ResponseWindowKind.UiMessage, At(64500), At(65536), true, Probe, 0).Complete);
    }

    [Fact]
    public void UnobservedStartAndUnfinalizedDeliveryAreNotFilledWithInventedStates()
    {
        var history = new RollingEventHistory();
        history.Track([Thread], At(20));
        history.Switch(0, 201, At(30), SchedulerState.Ready, 0, 0);
        Assert.False(history.Capture(Thread, ResponseWindowKind.UiMessage, At(10), At(110), true, Probe, 0).Complete);
        history.Switch(0, 0, At(120), SchedulerState.Ready, 0, 0);
        Assert.False(history.Capture(Thread, ResponseWindowKind.UiMessage, At(10), At(110), true, Probe, 0).Complete);
    }

    [Fact]
    public void ReusedThreadIdDoesNotCarryAnOldThreadStateIntoTheNewLifetime()
    {
        var history = new RollingEventHistory();
        history.Track([Thread], At(0));
        history.Switch(0, 201, At(1), SchedulerState.Ready, 0, 0);
        history.EndThread(201, At(5));
        var reused = Thread with { ThreadCreated = Thread.ThreadCreated + 1 };
        history.Track([reused], At(6));
        history.Switch(0, 201, At(90), SchedulerState.Ready, 0, 0);
        history.Switch(201, 0, At(120), SchedulerState.Waiting, 5, 0);
        var window = history.Capture(reused, ResponseWindowKind.UiMessage, At(10), At(110), true, Probe, 0);
        Assert.False(window.Complete);
        Assert.All(window.Scheduler, interval => Assert.True(interval.Start >= At(90)));
    }

    [Fact]
    public void DelayedLifecycleEventsFromBeforeRegistrationCannotRemoveTheNewVerifiedThread()
    {
        var history = new RollingEventHistory();
        history.Track([Thread], At(20));
        history.EndThread(201, At(10));
        Assert.Equal(Thread, history.Identity(201));
        history.EndThread(201, At(30));
        Assert.Null(history.Identity(201));
    }

    [Fact]
    public void UnrelatedThreadIoCannotBeAttachedToTheMeasuredThread()
    {
        var history = new RollingEventHistory();
        history.Track([Thread, Thread with { ThreadId = 202 }], At(0));
        history.AddIo(202, At(10), At(110), false);
        var window = history.Capture(Thread, ResponseWindowKind.UiMessage, At(10), At(110), true, Probe, 0);
        Assert.Empty(window.Io);
    }

    [Fact]
    public void WakeSourceIsLifetimeVerifiedAndItsPriorTimelineIsFollowedWithoutCallingItTheLockOwner()
    {
        var source = Thread with { ThreadId = 202, ThreadCreated = Thread.ThreadCreated + 1 };
        var history = new RollingEventHistory();
        history.Track([Thread, source], At(0));
        history.Switch(0, 201, At(1), SchedulerState.Ready, 0, 0);
        history.Switch(0, 202, At(2), SchedulerState.Ready, 0, 1);
        history.Switch(201, 0, At(10), SchedulerState.Waiting, 37, 0);
        history.Ready(201, At(100), Subject.ProcessId, 202, source.ThreadCreated + 1);
        history.Switch(0, 201, At(101), SchedulerState.Ready, 0, 0);
        history.Switch(201, 0, At(120), SchedulerState.Waiting, 37, 0);
        var window = history.Capture(Thread, ResponseWindowKind.UiMessage, At(10), At(110), true, Probe, 0,
            verifiedSources: [source]);
        var log = new EventLogEvidence(0, 0, 0, [window]);
        Assert.True(log.IsValid());
        var dependency = Assert.Single(window.WakeDependencies!);
        Assert.Equal(source, dependency.Wake.Source);
        Assert.True(dependency.Complete);
        Assert.All(dependency.Scheduler, interval => Assert.Equal(SchedulerState.Running, interval.State));
    }

    [Fact]
    public void WakeOutsideTheResponseAndDuplicateReadyBoostsCannotInventDependencies()
    {
        var source = Thread with { ThreadId = 202 };
        var history = new RollingEventHistory();
        history.Track([Thread, source], At(0));
        history.Switch(0, 201, At(1), SchedulerState.Ready, 0, 0);
        history.Switch(201, 0, At(10), SchedulerState.Waiting, 37, 0);
        history.Ready(201, At(120), Subject.ProcessId, 202, source.ThreadCreated + 1);
        history.Ready(201, At(121), 999, 999, source.ThreadCreated + 1);
        history.Switch(0, 201, At(122), SchedulerState.Ready, 0, 0);
        var inside = history.Capture(Thread, ResponseWindowKind.UiMessage, At(10), At(110), true, Probe, 0,
            verifiedSources: [source]);
        Assert.All(inside.Scheduler, interval => Assert.Null(interval.Wake));
        Assert.Empty(inside.WakeDependencies!);
        var whole = history.Capture(Thread, ResponseWindowKind.UiMessage, At(10), At(122), true, Probe, 0,
            verifiedSources: [source]);
        Assert.Equal(202, Assert.Single(whole.Scheduler, interval => interval.Wake is not null).Wake!.ThreadId);
    }

    [Fact]
    public void WakeDependenciesShareTheExistingIntervalBudgetAndCannotHideLostEvents()
    {
        var source = Thread with { ThreadId = 202 };
        var history = new RollingEventHistory();
        history.Track([Thread, source], At(0));
        history.Switch(0, 201, At(1), SchedulerState.Ready, 0, 0);
        history.Switch(0, 202, At(2), SchedulerState.Ready, 0, 1);
        history.Switch(201, 0, At(10), SchedulerState.Waiting, 37, 0);
        history.Ready(201, At(100), 101, 202, source.ThreadCreated + 1);
        history.Switch(0, 201, At(101), SchedulerState.Ready, 0, 0);
        history.Switch(201, 0, At(120), SchedulerState.Waiting, 37, 0);
        var window = history.Capture(Thread, ResponseWindowKind.UiMessage, At(10), At(110), true, Probe, 0,
            intervalBudget: 3, verifiedSources: [source]);
        Assert.Equal(3, window.Scheduler.Count);
        var dependency = Assert.Single(window.WakeDependencies!);
        Assert.False(dependency.Complete);
        Assert.Empty(dependency.Scheduler);
        var lossy = history.Capture(Thread, ResponseWindowKind.UiMessage, At(10), At(110), true, Probe, 1,
            verifiedSources: [source]);
        Assert.False(Assert.Single(lossy.WakeDependencies!).Complete);
    }

    [Fact]
    public void WakersAreSelectedInsideMeasuredWindowsNotFromLongIdleWaits()
    {
        var history = new RollingEventHistory();
        history.Track([Thread], At(0));
        history.Switch(0, 201, At(1), SchedulerState.Ready, 0, 0);
        history.Switch(201, 0, At(2), SchedulerState.Waiting, 0, 0);
        history.Ready(201, At(1000), 101, 300, Thread.ThreadCreated + 1);
        history.Switch(0, 201, At(1001), SchedulerState.Ready, 0, 0);
        history.Switch(201, 0, At(1010), SchedulerState.Waiting, 0, 0);
        history.Ready(201, At(1050), 101, 202, Thread.ThreadCreated + 1);
        var wakers = history.RecentWakers(Subject, At(1060), [(201, At(1000), At(1060))]);
        Assert.Equal(202, Assert.Single(wakers).ThreadId);
    }

    [Fact]
    public void WakeContextOmissionsAreExplicitAndDependencyMetadataCannotExpandTheSampleBudget()
    {
        var history = new RollingEventHistory();
        history.Track([Thread], At(0));
        history.Switch(0, 201, At(1), SchedulerState.Ready, 0, 0);
        history.Switch(201, 0, At(10), SchedulerState.Waiting, 0, 0);
        history.Ready(201, At(100), 101, 202, Thread.ThreadCreated + 1);
        history.Switch(0, 201, At(101), SchedulerState.Ready, 0, 0);
        var window = history.Capture(Thread, ResponseWindowKind.UiMessage, At(10), At(101), true, Probe, 0,
            wakeBudget: 0);
        Assert.Equal(1, window.OmittedWakeContexts);
        Assert.All(window.Scheduler, interval => Assert.Null(interval.Wake));
        Assert.True(new EventLogEvidence(0, 0, 0, [window]).IsValid());
        var wake = new LoggedWake(At(100), Thread.ThreadCreated + 1, 101, 202, null);
        var malformed = Window(SchedulerState.Waiting) with
        {
            Scheduler = [new(At(10), At(100), SchedulerState.Waiting, null, 0) { Wake = wake }],
            WakeDependencies = [new(null!, At(10), At(100), false, [])],
        };
        Assert.False(new EventLogEvidence(0, 0, 0, [malformed]).IsValid());
    }

    [Theory]
    [InlineData("overlap")]
    [InlineData("null")]
    [InlineData("range")]
    [InlineData("excess")]
    [InlineData("thread")]
    public void MalformedEventEvidenceIsFailsValidation(string reason)
    {
        var window = Window();
        window = reason switch
        {
            "overlap" => window with { Scheduler = [window.Scheduler[0], window.Scheduler[0]] },
            "null" => window with { Scheduler = null! },
            "range" => window with { Scheduler = [new(At(0), At(200), SchedulerState.Ready, null, 0)] },
            "thread" => window with { UiProbe = Probe with { ThreadId = 999 } },
            _ => window with { Scheduler = Enumerable.Repeat(window.Scheduler[0], EventLogEvidence.MaximumIntervals + 1).ToArray() },
        };
        Assert.False(new EventLogEvidence(0, 0, 0, [window]).IsValid());
    }
}
