namespace ResponsivenessManager.Core.Recording;

/// <summary>A kernel ProcessStart delivered during one sample. Time is the event time, not the delivery time.</summary>
public sealed record ProcessLaunchEvidence(DateTime Time, int ProcessId, int ParentProcessId, string Name);

/// <summary>DxgKrnl device/context creations by one process delivered during one sample; Time is the first creation.</summary>
public sealed record GpuCreationEvidence(DateTime Time, int ProcessId, string Name, int Devices, int Contexts);

/// <summary>A DPC/ISR-free interruption of the real-time probe thread: firmware, hypervisor or higher-priority work.</summary>
public sealed record HiddenStallEvidence(DateTime Time, int Cpu, double DurationUs);

/// <summary>NVML GPU state at the end of one sample, plus P-state / memory-clock transitions during it.</summary>
public sealed record GpuStateEvidence(int? PerformanceState, double? GraphicsClockMHz, double? MemoryClockMHz, double? PowerWatts,
    double? TemperatureCelsius, double? UtilizationPercent, IReadOnlyList<string> Limiters, long? PcieReplays)
{
    public IReadOnlyList<GpuTransitionEvidence> Transitions { get; init; } = [];
    public double? MemoryControllerPercent { get; init; }
    public double? PcieInBytesPerSecond { get; init; }
    public double? PcieOutBytesPerSecond { get; init; }
    /// <summary>Busier PCIe direction as a share of the current link's one-direction capacity.</summary>
    public double? PcieLinkUsePercent { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string Text => string.Join(", ", new[]
    {
        PerformanceState is { } state ? $"P{state}" : null,
        GraphicsClockMHz is { } core ? $"{core:0} MHz core" : null,
        MemoryClockMHz is { } memory ? $"{memory:0} MHz memory" : null,
        PowerWatts is { } watts ? $"{watts:0} W" : null,
        TemperatureCelsius is { } celsius ? $"{celsius:0} °C" : null,
        UtilizationPercent is { } load ? $"{load:0}% load" : null,
        PcieLinkUsePercent is { } link ? $"PCIe {link:0}% used" : null,
        Limiters.Count > 0 ? "limited by " + string.Join("/", Limiters) : null,
    }.OfType<string>());
}

public sealed record GpuTransitionEvidence(DateTime Time, int? FromState, int? ToState, double? FromMemoryClockMHz, double? ToMemoryClockMHz)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string Text => FromState != ToState
        ? $"GPU P{FromState?.ToString() ?? "?"} → P{ToState?.ToString() ?? "?"}" + (FromMemoryClockMHz != ToMemoryClockMHz ? $" (memory {FromMemoryClockMHz:0} → {ToMemoryClockMHz:0} MHz)" : "")
        : $"GPU memory clock {FromMemoryClockMHz:0} → {ToMemoryClockMHz:0} MHz";
}

/// <summary>One driver's DPC/ISR totals for one sample; LongestAt is when its longest routine ended.</summary>
public sealed record InterruptDriverEvidence(string Driver, int Dpcs, int Isrs, double TotalMs, double LongestMs, DateTime? LongestAt)
{
    public string? Version { get; init; }
    /// <summary>Logical processor the longest routine ran on.</summary>
    public int? Cpu { get; init; }
    /// <summary>Process whose thread was running on that processor when the routine fired (0 = idle); not proof of responsiveness impact.</summary>
    public int? InterruptedProcessId { get; init; }
    public string? InterruptedProcess { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string? VictimText => InterruptedProcessId switch
    {
        null => null,
        0 => $"CPU {Cpu} was idle",
        var id => $"interrupted {InterruptedProcess ?? "process"} ({id}) on CPU {Cpu}",
    };
}
