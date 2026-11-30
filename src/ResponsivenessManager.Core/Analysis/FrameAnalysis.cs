namespace ResponsivenessManager.Core.Analysis;

public sealed record FrameStats(double Fps, double OnePercentLowFps, double MedianMs, double WorstMs, int Hitches, int Frames, bool Continuous = true)
{
    /// <summary>Over-threshold gaps without steady frames on both sides; likely on-demand redraw pauses, not stalls.</summary>
    public int UnconfirmedGaps { get; init; }
}

public readonly record struct FrameHitch(long StartTicks, long EndTicks, double FrameMs, double TypicalMs);

/// <summary>Wall-tick span where gaps cannot be scored (window hidden, present events lost).</summary>
public readonly record struct UnscorableSpan(long StartTicks, long EndTicks);

/// <summary>Frame pacing from exact present timestamps; same hitch and 1% low rules as FrameOverlay.</summary>
public static class FrameAnalysis
{
    public const int MinimumFrames = 20;

    // Below 20 FPS an app is redrawing on demand (terminals, editors), not animating; its gaps are idle time, not hitches.
    public const double ContinuousMedianMs = 50;
    public const double ContinuousCoverage = 0.5;
    public static readonly long WindowTicks = TimeSpan.FromSeconds(10).Ticks;

    public static double HitchThresholdMs(double medianMs) => Math.Max(20, Math.Max(medianMs * 2, medianMs + 8));

    public const double ProminentHitchMilliseconds = 250;

    public static bool IsProminentHitch(double frameMs) =>
        double.IsFinite(frameMs) && frameMs >= ProminentHitchMilliseconds;

    // A stall interrupts steady animation; on-demand presenters (mstsc, editors) draw short bursts then idle.
    // Measured on mstsc: bursts of 8-35 frames (0.2-0.8 s) end in gaps. Real animation runs for seconds.
    public const int SteadyRunFrames = 30;
    public static readonly long SteadyRunTicks = TimeSpan.FromSeconds(1).Ticks;
    public const int ResumeFrames = 3;

    public static FrameStats? Compute(IReadOnlyList<long> presents, long nowTicks, IReadOnlyList<UnscorableSpan>? unscorable = null)
    {
        var intervals = Intervals(presents, nowTicks - WindowTicks, nowTicks);
        if (intervals.Count < MinimumFrames)
        {
            return null;
        }

        intervals.Sort();
        var middle = intervals.Count / 2;
        var median = intervals.Count % 2 == 0 ? (intervals[middle - 1] + intervals[middle]) / 2 : intervals[middle];
        var worstCount = Math.Max(1, intervals.Count / 100);
        var worstMean = intervals.Skip(intervals.Count - worstCount).Average();
        var span = intervals.Sum();
        var continuous = median <= ContinuousMedianMs && intervals.Count * median >= span * ContinuousCoverage;
        var hitches = 0;
        var unconfirmed = 0;
        if (continuous)
        {
            var from = nowTicks - WindowTicks;
            Classify(presents, from, nowTicks, median, unscorable, (index, confirmed) =>
            {
                if (presents[index - 1] < from) return;
                if (confirmed) hitches++;
                else unconfirmed++;
            });
        }

        return new FrameStats(intervals.Count * 1000 / span, 1000 / worstMean, median, intervals[^1], hitches, intervals.Count, continuous)
        {
            UnconfirmedGaps = unconfirmed,
        };
    }

    /// <summary>Confirmed stalls that ended in (afterTicks, throughTicks].</summary>
    public static List<FrameHitch> FindHitches(IReadOnlyList<long> presents, long afterTicks, long throughTicks, double medianMs) =>
        FindHitches(presents, afterTicks, throughTicks, medianMs, null, out _);

    /// <summary>Confirmed stalls that ended in (afterTicks, throughTicks]; gaps without steady frames on both sides are only counted.</summary>
    public static List<FrameHitch> FindHitches(IReadOnlyList<long> presents, long afterTicks, long throughTicks, double medianMs,
        IReadOnlyList<UnscorableSpan>? unscorable, out int unconfirmed)
    {
        var hitches = new List<FrameHitch>();
        var unconfirmedCount = 0;
        Classify(presents, afterTicks, throughTicks, medianMs, unscorable, (index, confirmed) =>
        {
            if (!confirmed)
            {
                unconfirmedCount++;
                return;
            }

            var start = presents[index - 1];
            var end = presents[index];
            hitches.Add(new FrameHitch(start, end, (end - start) / (double)TimeSpan.TicksPerMillisecond, medianMs));
        });
        unconfirmed = unconfirmedCount;
        return hitches;
    }

    private static void Classify(IReadOnlyList<long> presents, long afterTicks, long throughTicks, double medianMs,
        IReadOnlyList<UnscorableSpan>? unscorable, Action<int, bool> found)
    {
        var thresholdTicks = (long)(HitchThresholdMs(medianMs) * TimeSpan.TicksPerMillisecond);
        for (var index = 1; index < presents.Count; index++)
        {
            var end = presents[index];
            var start = presents[index - 1];
            if (end <= afterTicks || end > throughTicks || end - start <= thresholdTicks)
            {
                continue;
            }

            if (unscorable is not null && unscorable.Any(span => span.StartTicks < end && span.EndTicks > start))
            {
                continue;
            }

            found(index, SteadyBefore(presents, index - 1, thresholdTicks) && ResumesAfter(presents, index, thresholdTicks));
        }
    }

    private static bool SteadyBefore(IReadOnlyList<long> presents, int lastIndex, long thresholdTicks)
    {
        var frames = 0;
        for (var index = lastIndex; index > 0; index--)
        {
            var interval = presents[index] - presents[index - 1];
            if (interval <= 0 || interval > thresholdTicks)
            {
                return false;
            }

            if (++frames >= SteadyRunFrames && presents[lastIndex] - presents[index - 1] >= SteadyRunTicks)
            {
                return true;
            }
        }

        return false;
    }

    private static bool ResumesAfter(IReadOnlyList<long> presents, int firstIndex, long thresholdTicks)
    {
        if (firstIndex + ResumeFrames >= presents.Count)
        {
            return false;
        }

        for (var index = firstIndex + 1; index <= firstIndex + ResumeFrames; index++)
        {
            var interval = presents[index] - presents[index - 1];
            if (interval <= 0 || interval > thresholdTicks)
            {
                return false;
            }
        }

        return true;
    }

    private static List<double> Intervals(IReadOnlyList<long> presents, long fromTicks, long toTicks)
    {
        var intervals = new List<double>(presents.Count);
        for (var index = 1; index < presents.Count; index++)
        {
            if (presents[index] > fromTicks && presents[index] <= toTicks && presents[index - 1] >= fromTicks &&
                presents[index] > presents[index - 1])
            {
                intervals.Add((presents[index] - presents[index - 1]) / (double)TimeSpan.TicksPerMillisecond);
            }
        }

        return intervals;
    }
}
