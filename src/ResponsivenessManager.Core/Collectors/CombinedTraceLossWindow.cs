namespace ResponsivenessManager.Core.Collectors;

/// <summary>
/// Changes in the combined kernel/Present counters between collection polls, not loss attributable
/// to network traffic or to a particular delayed event-time window. Null means unknown.
/// Zero means no new loss reported, not proof that the observed traffic is complete.
/// </summary>
public sealed record CombinedTraceLossWindow(long? NewEventsLost, long? NewRealTimeBuffersLost);

internal sealed class CombinedTraceLossTracker
{
    private TraceHealth? previous;

    internal CombinedTraceLossWindow Observe(TraceHealth? health)
    {
        var before = previous;
        var current = health is { KernelConsumerAlive: true, PresentConsumerAlive: true,
            Kernel.Error: null, Present.Error: null } ? health : null;
        previous = current;
        if (current is null || before is null)
            return new(null, null);

        return new(
            SumDelta(before.Kernel.EventsLost, current.Kernel.EventsLost,
                before.Present.EventsLost, current.Present.EventsLost),
            SumDelta(before.Kernel.RealTimeBuffersLost, current.Kernel.RealTimeBuffersLost,
                before.Present.RealTimeBuffersLost, current.Present.RealTimeBuffersLost));
    }

    // A decrease can mean reset, replacement or wrap. Rebaseline rather than guessing.
    private static long? SumDelta(uint kernelBefore, uint kernelNow, uint presentBefore, uint presentNow) =>
        kernelNow < kernelBefore || presentNow < presentBefore ? null :
            (long)kernelNow - kernelBefore + presentNow - presentBefore;
}
