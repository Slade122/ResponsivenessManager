namespace ResponsivenessManager.Core.Analysis;

/// <summary>0..100: how much this process is hurting responsiveness right now, scored by its worst symptom, with reasons.</summary>
public readonly record struct ImpactScore(double Score, string Reasons)
{
    public static readonly ImpactScore None = new(0, "");
}

/// <summary>
/// Ranks processes by their worst current symptom instead of raw usage. Ambiguous signals (a busy thread, high CPU,
/// disk latency) are discounted against direct ones (hung window, slow UI probe, hard faults). Not a cause; a place to look.
/// </summary>
public static class ResponsivenessImpact
{
    public const double DisplayFloor = 5;
        public static readonly TimeSpan StallFade = TimeSpan.FromMinutes(2);
        public static readonly TimeSpan StallLeadWindow = TimeSpan.FromSeconds(1);

        /// <param name="stalls">Timing-only interrupt associations, retained for caller compatibility but excluded from impact scoring.</param>
        public static ImpactScore For(ProcessRow row, IReadOnlyDictionary<int, ObservedStall>? stalls = null, DateTime now = default)
    {
        List<(double Level, string Reason)>? parts = null;
        if (row.Hung)
        {
            (parts ??= []).Add((1, "Window is not responding"));
        }
        else if (row.UiResponseMs is { } ui && Heat.UiResponse.Level(ui) is var uiLevel && uiLevel * 100 >= DisplayFloor)
        {
            (parts ??= []).Add((uiLevel, $"UI probe took {ui:0} ms"));
        }

        var faultLevel = Heat.ProcessHardFaults.Level(row.HardFaultsPerSecond);
        if (faultLevel * 100 >= DisplayFloor)
        {
            (parts ??= []).Add((faultLevel, $"{row.HardFaultsPerSecond:0} hard faults/s (including mapped-file loads)"));
        }
        var threadLevel = Heat.CoreLoad.Level(row.BusiestThreadPercent) * 0.6;
        if (threadLevel * 100 >= DisplayFloor)
        {
            (parts ??= []).Add((threadLevel, $"one thread is using {CpuShare.Format(row.BusiestThreadPercent)} CPU"));
        }
        var cpuLevel = Heat.ProcessCpu.Level(row.CpuPercent) * 0.6;
        if (cpuLevel * 100 >= DisplayFloor)
        {
            (parts ??= []).Add((cpuLevel, $"using {row.CpuPercent:0}% of the whole CPU"));
        }
        if (row.DiskLatencyMs is { } latency && Heat.DiskLatency.Level(latency) * 0.7 is var diskLevel && diskLevel * 100 >= DisplayFloor)
        {
            (parts ??= []).Add((diskLevel, $"recent disk requests average {latency:0} ms (delayed estimate)"));
        }

        if (parts is null) return ImpactScore.None;
        var active = parts.OrderByDescending(part => part.Level).ToArray();
        return new(Math.Round(active[0].Level * 100), string.Join("\n", active.Select(part => $"{part.Level * 100,3:0}  {part.Reason}")));
    }
}

/// <summary>A stall this session saw, and the process whose activity came right before it. Timing, not proof.</summary>
public sealed record ObservedStall(DateTime At, string ProcessName, string Lead, double LeadMs, string Driver, double LongestMs);
