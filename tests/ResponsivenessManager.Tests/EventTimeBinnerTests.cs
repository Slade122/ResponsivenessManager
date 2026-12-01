using ResponsivenessManager.Core.Collectors;

namespace ResponsivenessManager.Tests;

public sealed class EventTimeBinnerTests
{
    private const long Frequency = 10_000_000;

    private readonly record struct InterruptPayload(
        KernelEventKind Kind, ulong Routine, double DurationMs, int Cpu, int ProcessId);

    private static EventTimeBinner<InterruptPayload, KernelWindow> KernelBinner(
        int maxPending = 32, int maxSnapshots = 32) =>
        new(0, Frequency, maxPending, maxSnapshots, () => new KernelWindow(), AddInterrupt);

    private static void AddInterrupt(KernelWindow window, long eventTicks, InterruptPayload payload)
    {
        if (!window.Routines.TryGetValue(payload.Routine, out var stats))
            window.Routines[payload.Routine] = stats = new RoutineStats();

        if (payload.Kind == KernelEventKind.Dpc) stats.DpcCount++;
        else stats.IsrCount++;
        stats.TotalMs += payload.DurationMs;
        stats.Buckets[DurationBuckets.Of(payload.DurationMs)]++;
        if (payload.DurationMs > stats.LongestMs)
        {
            stats.LongestMs = payload.DurationMs;
            stats.LongestEndTicks = eventTicks;
            stats.LongestCpu = payload.Cpu;
            stats.LongestProcessId = payload.ProcessId;
        }

        window.CoreInterruptMs[payload.Cpu] =
            window.CoreInterruptMs.GetValueOrDefault(payload.Cpu) + payload.DurationMs;
    }

    [Fact]
    public void KernelEventsAreBinnedByEventTimeAndEmptySecondsAreEmittedAfterWatermark()
    {
        var binner = KernelBinner();

        // Arrival order differs from event-time order. Both events belong to the first second.
        Assert.Equal(EventTimeAddResult.Accepted, binner.Add(800_000, new(KernelEventKind.Isr, 0xA, 0.6, 1, 21)));
        Assert.Equal(EventTimeAddResult.Accepted, binner.Add(200_000, new(KernelEventKind.Dpc, 0xA, 0.2, 0, 22)));
        Assert.Equal(EventTimeAddResult.Accepted, binner.Add(
            Frequency + 400_000, new(KernelEventKind.Dpc, 0xB, 1.2, 1, 23)));

        var first = binner.AdvanceWatermark(Frequency);
        var firstWindow = Assert.Single(first.Snapshots);
        Assert.Equal((0, Frequency), (firstWindow.StartTicks, firstWindow.EndTicks));
        var routine = firstWindow.Data.Routines[0xA];
        Assert.Equal((1, 1), (routine.DpcCount, routine.IsrCount));
        Assert.Equal(0.8, routine.TotalMs, 8);
        Assert.Equal(0.6, routine.LongestMs, 8);
        Assert.Equal(800_000, routine.LongestEndTicks);
        Assert.Equal(1, routine.LongestCpu);
        Assert.Equal(21, routine.LongestProcessId);
        Assert.Equal(1, routine.Buckets[DurationBuckets.Of(0.2)]);
        Assert.Equal(1, routine.Buckets[DurationBuckets.Of(0.6)]);
        Assert.Equal(0.6, firstWindow.Data.CoreInterruptMs[1], 8);
        Assert.Equal(0.2, firstWindow.Data.CoreInterruptMs[0], 8);
        Assert.False(first.IsPartial);

        // The second interval has one event; the third interval is emitted as an empty snapshot.
        var delayed = binner.AdvanceWatermark(3 * Frequency);
        Assert.Equal(new long[] { Frequency, 2 * Frequency }, delayed.Snapshots.Select(s => s.StartTicks));
        Assert.Equal(1, delayed.Snapshots[0].Data.Routines[0xB].DpcCount);
        Assert.Equal(1.2, delayed.Snapshots[0].Data.Routines[0xB].TotalMs, 8);
        Assert.Empty(delayed.Snapshots[1].Data.Routines);
        Assert.Empty(delayed.Snapshots[1].Data.CoreInterruptMs);
        Assert.False(delayed.IsPartial);
    }

    [Fact]
    public void EventsBeforeWatermarkAreAcceptedWhileTheirWindowRemainsOpen()
    {
        var binner = KernelBinner();
        Assert.Equal(EventTimeAddResult.Accepted,
            binner.Add(8_000_000, new(KernelEventKind.Dpc, 1, 0.2, 0, 1)));
        Assert.Empty(binner.AdvanceWatermark(9_000_000).Snapshots);
        Assert.Equal(EventTimeAddResult.Accepted,
            binner.Add(2_000_000, new(KernelEventKind.Isr, 1, 0.6, 0, 2)));

        var result = binner.AdvanceWatermark(Frequency);
        var stats = Assert.Single(result.Snapshots).Data.Routines[1];
        Assert.Equal((1, 1), (stats.DpcCount, stats.IsrCount));
        Assert.Equal(0.8, stats.TotalMs, 8);
        Assert.False(result.IsPartial);
        Assert.Equal(EventTimeAddResult.Late,
            binner.Add(2_000_000, new(KernelEventKind.Isr, 1, 0.6, 0, 2)));
    }

    [Fact]
    public void FilterCallbacksUseTheirOwnWatermarkAndKeepExistingFilterWindowStatistics()
    {
        var kernel = KernelBinner();
        var filter = new EventTimeBinner<MinifilterEvents.Completion, KernelWindow>(
            0, Frequency, 8, 8, () => new KernelWindow(),
            (window, _, completion) => MinifilterEvents.Add(window, completion));

        Assert.Equal(EventTimeAddResult.Accepted,
            filter.Add(700_000, new(0xF1, 2.5, -1, PostOperation: true)));
        Assert.Equal(2, kernel.AdvanceWatermark(2 * Frequency).Snapshots.Count);
        Assert.Empty(filter.AdvanceWatermark(Frequency - 1).Snapshots);

        var completed = filter.AdvanceWatermark(Frequency);
        var snapshot = Assert.Single(completed.Snapshots);
        var stats = snapshot.Data.FilterRoutines[0xF1];
        Assert.Equal(1, stats.Count);
        Assert.Equal(2.5, stats.TotalMs);
        Assert.Equal(2.5, stats.PostOperationMs);
        Assert.Equal(1, stats.SlowCount);
        Assert.Equal(0, stats.VerySlowCount);
        Assert.Equal(2.5, stats.LongestMs);
        Assert.Equal(-1, stats.LongestProcessId);
        Assert.False(completed.IsPartial);
    }

    [Fact]
    public void LateCapacityRejectedAndOmittedWindowsAreExplicitlyReported()
    {
        var binner = KernelBinner(maxPending: 1, maxSnapshots: 2);

        Assert.Equal(EventTimeAddResult.Accepted,
            binner.Add(2 * Frequency, new(KernelEventKind.Dpc, 1, 1, 0, 1)));
        Assert.Equal(EventTimeAddResult.CapacityExceeded,
            binner.Add(100, new(KernelEventKind.Isr, 2, 1, 0, 1)));

        var jump = binner.AdvanceWatermark(5 * Frequency);
        Assert.Equal(new long[] { 3 * Frequency, 4 * Frequency }, jump.Snapshots.Select(s => s.StartTicks));
        Assert.Equal(3, jump.OmittedWindows);
        Assert.Equal(1, jump.CapacityRejectedEvents);
        Assert.True(jump.IsPartial);

        Assert.Equal(EventTimeAddResult.Late,
            binner.Add(2 * Frequency, new(KernelEventKind.Dpc, 1, 4, 0, 1)));
        var late = binner.AdvanceWatermark(5 * Frequency);
        Assert.Empty(late.Snapshots);
        Assert.Equal(1, late.LateEvents);
        Assert.True(late.IsPartial);
    }

    [Fact]
    public void TraceHealthResetDropsBufferedDataSkipsThePartialSecondAndMarksNextAdvancePartial()
    {
        var binner = KernelBinner();
        Assert.Equal(EventTimeAddResult.Accepted,
            binner.Add(100, new(KernelEventKind.Dpc, 1, 1, 0, 1)));

        var reset = binner.ResetForTraceHealth(Frequency + Frequency / 2);
        Assert.Equal(1, reset.DroppedPendingWindows);
        Assert.Equal(2, reset.SkippedWindows);
        Assert.Equal(EventTimeAddResult.Late,
            binner.Add(Frequency + 1, new(KernelEventKind.Isr, 2, 1, 0, 1)));
        Assert.Equal(EventTimeAddResult.Accepted,
            binner.Add(2 * Frequency, new(KernelEventKind.Isr, 3, 0.4, 2, 4)));

        var afterReset = binner.AdvanceWatermark(4 * Frequency);
        Assert.Equal(new long[] { 2 * Frequency, 3 * Frequency }, afterReset.Snapshots.Select(s => s.StartTicks));
        Assert.True(afterReset.TraceHealthReset);
        Assert.Equal(1, afterReset.LateEvents);
        Assert.True(afterReset.IsPartial);
        Assert.Equal(1, afterReset.Snapshots[0].Data.Routines[3].IsrCount);
        Assert.Empty(afterReset.Snapshots[1].Data.Routines);

        Assert.False(binner.AdvanceWatermark(5 * Frequency).IsPartial);
    }
}
