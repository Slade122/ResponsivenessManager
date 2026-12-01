namespace ResponsivenessManager.Core.Collectors;

/// <summary>Serializes capture, health boundaries and generation-checked ETW callback delivery.</summary>
internal sealed class DriverFilterCaptureCoordinator
{
    private const long Second = TimeSpan.TicksPerSecond;
    private const long Delay = 2 * Second;
    private readonly object gate = new();
    private readonly DriverFilterEventTimeCapture capture = new(0, Second, 32, 16, 8192, 1024);
    private readonly StreamState kernel = new(), filter = new();

    private sealed class StreamState
    {
        public long Generation;
        public bool Healthy;
        public long First;
        public long? Progress;
        public long Invalid;
        public long KeyLimit;
    }

    internal readonly record struct Delivery(IReadOnlyList<DriverFilterSecond> Kernel, string? KernelIssue,
        IReadOnlyList<DriverFilterSecond> Filter, string? FilterIssue);

    public long KernelGeneration { get { lock (gate) return kernel.Generation; } }
    public long FilterGeneration { get { lock (gate) return filter.Generation; } }

    public void ObserveKernel(long ticks, long generation)
    {
        lock (gate)
            if (Current(kernel, ticks, generation))
                kernel.Progress = Math.Max(kernel.Progress ?? ticks, ticks);
    }

    public void AddInterrupt(long ticks, long generation, InterruptCompletion completion)
    {
        lock (gate)
        {
            if (!Current(kernel, ticks, generation)) return;
            try
            {
                var result = capture.AddInterrupt(ticks, completion);
                RecordKeyLimit(kernel, result);
            }
            catch (ArgumentOutOfRangeException) { kernel.Invalid++; }
            kernel.Progress = Math.Max(kernel.Progress ?? ticks, ticks);
        }
    }

    public void AddFilter(long ticks, long generation, FilterCompletion? completion)
    {
        lock (gate)
        {
            if (!Current(filter, ticks, generation)) return;
            if (completion is { } value)
            {
                try
                {
                    var result = capture.AddFilter(ticks, value);
                    RecordKeyLimit(filter, result);
                }
                catch (ArgumentOutOfRangeException) { filter.Invalid++; }
            }
            // This is the filter consumer's own observed event, not kernel or wall-clock progress.
            filter.Progress = Math.Max(filter.Progress ?? ticks, ticks);
        }
    }

    public Delivery Finish(long now, bool kernelHealthy, bool filterHealthy)
    {
        lock (gate)
        {
            var (ks, ki) = FinishStream(kernel, now, kernelHealthy, false);
            var (fs, fi) = FinishStream(filter, now, filterHealthy, true);
            return new(ks, ki, fs, fi);
        }
    }

    private (IReadOnlyList<DriverFilterSecond>, string?) FinishStream(StreamState state, long now, bool healthy, bool isFilter)
    {
        if (!healthy)
        {
            if (state.Healthy) Reset(state, now, isFilter);
            state.Healthy = false;
            return ([], "Trace health or loss status unavailable.");
        }
        if (!state.Healthy)
        {
            Reset(state, now, isFilter);
            state.Healthy = true;
            return ([], "Waiting for a full healthy event-time second.");
        }

        var current = isFilter ? capture.FilterWatermarkTicks : capture.KernelWatermarkTicks;
        var desired = state.Progress is long progress ? Math.Max(current, Math.Min(progress, Math.Max(0, now - Delay))) : current;
        if (isFilter && state.Progress is long observed)
            capture.ObserveFilterProgress(observed);
        var result = isFilter ? capture.AdvanceFilter(desired) : capture.AdvanceKernel(desired);
        if (state.Invalid != 0 || state.KeyLimit != 0 || result.IsPartial)
        {
            var issue = $"Event-time delivery incomplete (late {result.LateEvents}, rejected {result.CapacityRejectedEvents}, omitted {result.OmittedWindows}, key limit {state.KeyLimit}, invalid {state.Invalid}).";
            Reset(state, now, isFilter);
            return ([], issue);
        }
        return (result.Seconds, null);
    }

    private void Reset(StreamState state, long now, bool isFilter)
    {
        var watermark = isFilter ? capture.FilterWatermarkTicks : capture.KernelWatermarkTicks;
        now = Math.Max(now, watermark);
        if (isFilter)
        {
            capture.ResetFilter(now);
            capture.AdvanceFilter(now); // consume reset diagnostic, reported by the caller's issue
        }
        else
        {
            capture.ResetKernel(now);
            capture.AdvanceKernel(now);
        }
        state.Generation++;
        state.First = checked((now / Second + (now % Second == 0 ? 0 : 1)) * Second);
        state.Progress = null;
        state.Invalid = state.KeyLimit = 0;
    }

    private static bool Current(StreamState state, long ticks, long generation) =>
        state.Healthy && generation == state.Generation && ticks >= state.First;

    private static void RecordKeyLimit(StreamState state, DriverFilterAddResult result)
    {
        if (result.RoutineLimitExceeded || result.CoreLimitExceeded) state.KeyLimit++;
    }
}
