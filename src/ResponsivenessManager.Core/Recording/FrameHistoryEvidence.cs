using ResponsivenessManager.Core.Analysis;
using ResponsivenessManager.Core.Collectors;

namespace ResponsivenessManager.Core.Recording;

public sealed record RecordedFrameEvent(ProcessIdentity Subject, long StartTicks, long EndTicks, double FrameMs,
    double TypicalMs, int TotalKernelOverlaps, IReadOnlyList<KernelOverlapEvidence> KernelOverlaps)
{
    /// <summary>Primary cause kind and text at capture; absent in recordings made before causes were saved.</summary>
    public CauseKind? PrimaryKind { get; init; }
    public string? PrimaryText { get; init; }
    public bool PrimaryExact { get; init; }
}

/// <summary>Bounded existing DXGI/kernel evidence; overlap is not a measured dependency or a cause.</summary>
public sealed record FrameHistoryEvidence(int ObservedFrames, IReadOnlyList<RecordedFrameEvent> Frames)
{
    public const int MaximumFrames = 8;
    public const int MaximumCauseText = 512;

    public static FrameHistoryEvidence From(MonitorSnapshot snapshot)
    {
        var frames = new List<RecordedFrameEvent>(MaximumFrames);
        foreach (var hitch in snapshot.NewHitches.OrderByDescending(hitch => hitch.FrameMs))
        {
            var subject = snapshot.Processes.FirstOrDefault(process => process.ProcessId == hitch.ProcessId);
            if (subject is not { CreateTime: > 0 }) continue;
            var start = hitch.Time.AddMilliseconds(-hitch.FrameMs);
            if (start.ToUniversalTime() < DateTime.FromFileTimeUtc(subject.CreateTime)) continue;
            frames.Add(new(RecordingEvidence.Identity(subject), start.Ticks, hitch.Time.Ticks, hitch.FrameMs, hitch.TypicalMs,
                hitch.TotalKernelOverlaps, hitch.KernelOverlaps.Take(HitchCorrelator.MaximumRetainedOverlaps).ToArray())
            {
                PrimaryKind = hitch.Primary.Kind,
                PrimaryText = hitch.Primary.Text.Length <= MaximumCauseText ? hitch.Primary.Text : hitch.Primary.Text[..MaximumCauseText],
                PrimaryExact = hitch.Primary.Exact,
            });
            if (frames.Count == MaximumFrames) break;
        }
        return new(snapshot.NewHitches.Count, frames);
    }

    public bool IsValid() => ObservedFrames >= 0 && Frames is not null && Frames.Count <= MaximumFrames &&
        ObservedFrames >= Frames.Count && Frames.All(frame => frame is not null &&
            frame.Subject is { ProcessId: > 0, CreateTime: > 0 } &&
            (frame.PrimaryKind is null || Enum.IsDefined(frame.PrimaryKind.Value)) &&
            frame.PrimaryText is null or { Length: <= MaximumCauseText } &&
            frame.StartTicks > 0 && frame.EndTicks > frame.StartTicks && frame.EndTicks <= DateTime.MaxValue.Ticks &&
            double.IsFinite(frame.FrameMs) && frame.FrameMs > 0 && double.IsFinite(frame.TypicalMs) && frame.TypicalMs >= 0 &&
            Math.Abs((frame.EndTicks - frame.StartTicks) / (double)TimeSpan.TicksPerMillisecond - frame.FrameMs) < 0.001 &&
            frame.KernelOverlaps is not null && frame.KernelOverlaps.Count <= HitchCorrelator.MaximumRetainedOverlaps &&
            frame.TotalKernelOverlaps >= frame.KernelOverlaps.Count &&
            frame.KernelOverlaps.All(overlap => overlap is not null && Enum.IsDefined(overlap.Kind) &&
                overlap.StartTicks > 0 && overlap.EndTicks > overlap.StartTicks && overlap.EndTicks <= DateTime.MaxValue.Ticks &&
                double.IsFinite(overlap.OverlapMs) && overlap.OverlapMs > 0 &&
                Math.Abs((Math.Min(frame.EndTicks, overlap.EndTicks) - Math.Max(frame.StartTicks, overlap.StartTicks)) /
                    (double)TimeSpan.TicksPerMillisecond - overlap.OverlapMs) < 0.001 &&
                (overlap.Kind is KernelEventKind.Dpc or KernelEventKind.Isr
                    ? !string.IsNullOrWhiteSpace(overlap.DriverFile) && overlap.DriverFile.Length <= 260
                    : overlap.ProcessId == frame.Subject.ProcessId && overlap.DriverFile is null)));
}
