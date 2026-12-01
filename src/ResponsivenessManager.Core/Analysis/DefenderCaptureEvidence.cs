namespace ResponsivenessManager.Core.Analysis;

/// <summary>Bounded UI-side evidence, filtered by event time when a capture finishes.</summary>
public sealed class DefenderCaptureEvidence
{
    private readonly List<DefenderLiveEvidence> samples = [];
    private readonly List<HitchEvent> hitches = [];
    public long UiSamplesLost { get; private set; }
    public bool SampleLimitReached { get; private set; }
    public bool HitchLimitReached { get; private set; }

    public void Add(MonitorSnapshot snapshot, DefenderLiveEvidence evidence)
    {
        if (samples.Count < 720) samples.Add(evidence);
        else SampleLimitReached = true;
        // A hitch can be published after its original target is no longer selected.
        foreach (var hitch in snapshot.NewHitches)
        {
            if (hitches.Count < 2000) hitches.Add(hitch);
            else HitchLimitReached = true;
        }
    }

    public void NoteLoss(long count) => UiSamplesLost += count;
    public DefenderLiveEvidence[] Samples(DateTime start, DateTime end) =>
        samples.Where(sample => sample.Time >= start && sample.Time <= end).ToArray();
    public HitchEvent[] Hitches(DateTime start, DateTime end) =>
        hitches.Where(hitch => hitch.Time >= start && hitch.Time <= end).ToArray();

    // This is a practical grace period, not a proof that every hitch has been published.
    public static bool ReachedWatermark(DateTime observed, DateTime end) => observed >= end.AddSeconds(6);
}
