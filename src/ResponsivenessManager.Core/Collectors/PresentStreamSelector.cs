namespace ResponsivenessManager.Core.Collectors;

internal enum PresentStreamDecision
{
    Ignored,
    Selected,
    Started,
    Switched,
}

/// <summary>Tracks the first observed swap chain per process and only changes streams after 15 seconds of inactivity.</summary>
internal sealed class PresentStreamSelector(long inactivityTicks)
{
    private sealed record Stream(ulong SwapChain, long LastEventTicks);
    private readonly Dictionary<int, Stream> streams = [];

    public PresentStreamDecision Observe(int processId, ulong swapChain, long eventTicks)
    {
        if (processId <= 0 || swapChain == 0)
        {
            return PresentStreamDecision.Ignored;
        }

        if (!streams.TryGetValue(processId, out var current))
        {
            streams[processId] = new(swapChain, eventTicks);
            return PresentStreamDecision.Started;
        }

        if (eventTicks < current.LastEventTicks)
        {
            return PresentStreamDecision.Ignored;
        }

        if (swapChain == current.SwapChain)
        {
            streams[processId] = current with { LastEventTicks = eventTicks };
            return PresentStreamDecision.Selected;
        }

        if (eventTicks - current.LastEventTicks <= inactivityTicks)
        {
            return PresentStreamDecision.Ignored;
        }

        streams[processId] = new(swapChain, eventTicks);
        return PresentStreamDecision.Switched;
    }

    public ulong? Selected(int processId) =>
        streams.TryGetValue(processId, out var stream) ? stream.SwapChain : null;

    public void Reset(int processId) => streams.Remove(processId);
}
