using ResponsivenessManager.Core.Analysis;

namespace ResponsivenessManager.Core.Recording;

public sealed record FramePacingEvidence(double MeanIntervalMs, double SlowestOnePercentMeanMs, int Intervals)
{
    public bool IsValid() => Intervals >= FrameAnalysis.MinimumFrames &&
        double.IsFinite(MeanIntervalMs) && MeanIntervalMs > 0 &&
        double.IsFinite(SlowestOnePercentMeanMs) && SlowestOnePercentMeanMs >= MeanIntervalMs;

    public static FramePacingEvidence? From(FrameStats? stats)
    {
        if (stats is null) return null;
        var value = new FramePacingEvidence(1000 / stats.Fps, 1000 / stats.OnePercentLowFps, stats.Frames);
        if (!value.IsValid()) throw new InvalidDataException("Frame statistics cannot produce valid pacing evidence.");
        return value;
    }
}
