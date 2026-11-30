using System.Text.Json;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Analysis;
using ResponsivenessManager.Core.Improvements;
using ResponsivenessManager.Core.Recording;

namespace ResponsivenessManager.Tests;

public sealed class FramePacingEvidenceTests
{
    private static readonly ProcessIdentity Subject = new(101, 10001, "unfamiliar-game.exe");
    private static readonly DateTime Started = new(2026, 1, 1);

    private static RecordingFrame Frame(int second, double mean = 6.25, double tail = 13, double median = 0.8)
    {
        var row = new ProcessRow(Subject.ProcessId, Subject.Name, 2, 20, 0.5, false,
            1000 / mean, 0, null, null, 0, 1000, true, CreateTime: Subject.CreateTime);
        var stats = new FrameStats(1000 / mean, 1000 / tail, median, tail + 1, 10, 1600);
        return SessionRecorder.ToFrame(new(Started.AddSeconds(second),
            new(Subject.ProcessId, Subject.Name, false, stats, null, null, null), null, 2, [row], [], [], 0,
            new(Severity.Good, 0, "fixture", "", []), new(false, true, null, 0, 0, 0, 0),
            Subject.ProcessId, (second + 1) * 1000, 1));
    }

    [Fact]
    public void NewPacingAndLegacyMedianRetainSeparateSourcesAcrossSerialization()
    {
        var frame = Frame(0);
        var serialized = JsonSerializer.Serialize(frame, RecordingJsonContext.Default.RecordingFrame);
        var restored = SessionRecorder.ParseLine(serialized)!;
        Assert.NotNull(restored);
        Assert.Equal(new FramePacingEvidence(6.25, 13, 1600), restored.Evidence!.FramePacing);
        var legacy = restored with { Evidence = restored.Evidence with { FramePacing = null } };
        var legacyRestored = SessionRecorder.ParseLine(JsonSerializer.Serialize(legacy, RecordingJsonContext.Default.RecordingFrame));
        Assert.NotNull(legacyRestored);
        Assert.Null(legacyRestored.Evidence!.FramePacing);
    }

    [Fact]
    public void InvalidSerializedPacingIsRejectedByRecordingReader()
    {
        var frame = Frame(0);
        frame = frame with { Evidence = frame.Evidence! with { FramePacing = new(6, 5, 1600) } };
        var serialized = JsonSerializer.Serialize(frame, RecordingJsonContext.Default.RecordingFrame);
        Assert.Null(SessionRecorder.ParseLine(serialized));
    }

    [Fact]
    public void PacingIsComputedFromExactIntervalDistributionNotItsMedian()
    {
        var ticks = Started.Ticks;
        var presents = new List<long> { ticks };
        for (var interval = 0; interval < 100; interval++)
        {
            ticks += (long)((interval < 51 ? 0.8 : 11.7) * TimeSpan.TicksPerMillisecond);
            presents.Add(ticks);
        }
        var stats = FrameAnalysis.Compute(presents, ticks)!;
        var pacing = FramePacingEvidence.From(stats)!;
        Assert.Equal(0.8, stats.MedianMs, 5);
        Assert.Equal(6.141, pacing.MeanIntervalMs, 5);
        Assert.Equal(11.7, pacing.SlowestOnePercentMeanMs, 5);
        Assert.Equal(100, pacing.Intervals);
    }

}
