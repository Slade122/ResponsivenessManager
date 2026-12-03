using ResponsivenessManager.Core.Analysis;
using ResponsivenessManager.Core.Collectors;
using System.Text.Json.Serialization;

namespace ResponsivenessManager.Core;

public sealed record ProcessRow(
    int ProcessId,
    string Name,
    double CpuPercent,
    double BusiestThreadPercent,
    double? UiResponseMs,
    bool Hung,
    double PresentsPerSecond,
    double HardFaultsPerSecond,
    double? HardFaultWaitMs,
    double? DiskLatencyMs,
    double DiskMBps,
    long WorkingSetBytes,
    bool IsTarget,
    int ThreadCount = 0,
    double ContextSwitchesPerSecond = 0,
    int HandleCount = 0,
    long PrivateBytes = 0,
    double DiskReadMBps = 0,
    double DiskWriteMBps = 0,
    double NetworkReceiveMbps = 0,
    double NetworkSendMbps = 0,
    double GpuPercent = 0,
    string? GpuEngine = null,
    long GpuDedicatedBytes = 0,
    int BusiestThreadId = 0,
    long CreateTime = 0)
{
    public UiProbeIdentity? UiProbe { get; init; }
    [JsonIgnore]
    public double? UserCpuPercent { get; init; }
    [JsonIgnore]
    public double? KernelCpuPercent { get; init; }
    /// <summary>Share of machine time running (scheduler time). CpuPercent is utility; diagnostics use this.</summary>
    public double? BusyCpuPercent { get; init; }
    public double? KernelSampleSeconds { get; init; }
    public bool? KernelCountersAvailable { get; init; }
    public bool? GpuAvailable { get; init; }
    public bool? GpuMemoryAvailable { get; init; }
    public int? GpuAdapterIndex { get; init; }
    public ulong? GpuAdapterLuid { get; init; }
    [JsonIgnore]
    public IReadOnlyDictionary<ulong, double?>? GpuAdapterEnginePeaks { get; init; }
    public IReadOnlyList<Collectors.GpuProcessMemory> GpuMemoryAllocations { get; init; } = [];
    [JsonIgnore]
    public long PrivateWorkingSetBytes { get; init; }
    [JsonIgnore]
    public int ParentProcessId { get; init; }
    [JsonIgnore]
    public int? SessionId { get; init; }
    [JsonIgnore]
    public bool Suspended { get; init; }
    /// <summary>User + kernel CPU time since the process started, in 100 ns ticks.</summary>
    [JsonIgnore]
    public long CpuTime { get; init; }
    /// <summary>Share of the whole CPU averaged over the last minute (or since the process was first seen).</summary>
    [JsonIgnore]
    public double CpuMinuteAverage { get; init; }
    [JsonIgnore]
    public Recording.ProcessIdentity? Identity { get; init; }
    /// <summary>Estimated p99 ready-to-running wait over a delayed event-time second; null without sufficient observations.</summary>
    public double? CpuWaitP99Ms { get; init; }
    /// <summary>Longest observed ready-to-running wait in the same delayed event-time second.</summary>
    public double? CpuWaitLongestMs { get; init; }
    [JsonIgnore]
    public double? DiskReadRateMBps => Rate(DiskReadMBps);
    [JsonIgnore]
    public double? DiskWriteRateMBps => Rate(DiskWriteMBps);
    [JsonIgnore]
    public double? NetworkReceiveRateMbps => Rate(NetworkReceiveMbps);
    [JsonIgnore]
    public double? NetworkSendRateMbps => Rate(NetworkSendMbps);
    private double? Rate(double total) => KernelCountersAvailable == true &&
        KernelSampleSeconds is { } seconds && seconds > 0 && double.IsFinite(seconds) && double.IsFinite(total) && total >= 0
            ? total / seconds : null;
}

public sealed record TargetSummary(int ProcessId, string Name, bool Pinned, FrameStats? Frames, double? LatencyMs, string? LatencySource, string? Bound)
{
    public ulong? PresentSwapChain { get; init; }
}

public sealed record CollectorStatus(
    bool OverlayConnected,
    bool KernelTracing,
    string? KernelError,
    double EventsPerSecond,
    long EventsLost,
    double SelfCpuPercent,
    int DriverModules)
{
    public Collectors.TraceHealth? TraceHealth { get; init; }
    public bool SystemTelemetryAvailable { get; init; }
    public string? TelemetryExportError { get; init; }
    /// <summary>Events lost in this sample only (null when unknown); <see cref="EventsLost"/> is the session total.</summary>
    public long? NewEventsLost { get; init; } = 0;
    /// <summary>Kernel evidence for this sample is complete; earlier loss does not affect later samples.</summary>
    public bool KernelSampleComplete => KernelTracing && NewEventsLost == 0;
}

public sealed record Finding(Severity Severity, double Level, string Title, string Detail)
{
    /// <summary>Logged earlier, not happening now; listed but never the headline.</summary>
    public bool History { get; init; }
}

public sealed record Verdict(Severity Severity, double Level, string Headline, string Detail, IReadOnlyList<Finding> Findings);

public sealed record MonitorSnapshot(
    DateTime Time,
    TargetSummary? Target,
    OverlayTelemetry? System,
    double MachineCpuPercent,
    IReadOnlyList<ProcessRow> Processes,
    IReadOnlyList<DriverRow> Drivers,
    IReadOnlyList<HitchEvent> NewHitches,
    int HitchesLast10Seconds,
    Verdict Verdict,
    CollectorStatus Status,
    int ForegroundProcessId = 0,
    long MonotonicMilliseconds = 0,
    double SampleSeconds = 0)
{
    /// <summary>Target request captured before this sample; used to discard queued obsolete target displays.</summary>
    [JsonIgnore]
    public long TargetRequestVersion { get; init; }

    /// <summary>Machine busy time (non-idle share); MachineCpuPercent is utility. Null when no busy-time source reported.</summary>
    public double? MachineBusyPercent { get; init; }
    /// <summary>True when MachineCpuPercent came from % Processor Utility; false when it fell back to busy time.</summary>
    public bool CpuUtility { get; init; }
    /// <summary>CPU measurement name for MachineCpuPercent: Busy, Utility or ETW.</summary>
    public string? CpuMethod { get; init; }
    [JsonIgnore]
    public Collectors.CpuPerformanceSnapshot? CpuCounters { get; init; }
    [JsonIgnore]
    public Hardware.HardwareCounterSample? HardwareCounters { get; init; }
    public bool DiagnosticCollectionActive { get; init; }
    [JsonIgnore]
    public ResourceMonitor.CpuApplicationFrame? CpuApplication { get; init; }
    public GatewayPingSample? GatewayPing { get; init; }
    public Recording.EventLogEvidence? EventLog { get; init; }
    public HardwareErrorSummary? HardwareErrors { get; init; }
    [JsonIgnore]
    public GpuDriverEventSummary? GpuDriverEvents { get; init; }
    [JsonIgnore]
    public SystemEventSummary? SystemEvents { get; init; }
    public IReadOnlyList<Recording.ProcessLaunchEvidence> Launches { get; init; } = [];
    public IReadOnlyList<Recording.GpuCreationEvidence> GpuCreations { get; init; } = [];
    public IReadOnlyList<Recording.InterruptDriverEvidence> InterruptDrivers { get; init; } = [];
    /// <summary>End of the delayed one-second kernel event-time window, in monotonic ticks.</summary>
    public long? KernelEventWindowEndTicks { get; init; }
    public double? KernelDriverSampleSeconds { get; init; }
    public long? KernelDriverWindowEndTicks { get; init; }
    public long? FilterWindowEndTicks { get; init; }
    /// <summary>File-system minifilters over the recent 10 s, most slow callbacks first; empty without filter tracing.</summary>
    public IReadOnlyList<FilterRow> FileSystemFilters { get; init; } = [];
    public bool FilterTracing { get; init; }
    public DefenderDriverInventorySnapshot? DefenderDriverInventory { get; init; }
    public IReadOnlyList<Recording.InterruptDriverEvidence> DefenderInterruptDrivers { get; init; } = [];
    public DefenderLiveEvidence? Defender { get; init; }
    /// <summary>Legacy exact kernel interrupt reading; unavailable when event arrival windows cannot establish event-time coverage.</summary>
    public double? KernelMaxCoreInterruptPercent { get; init; }
    /// <summary>Frame gaps this second without steady frames on both sides; counted, not listed as hitches.</summary>
    public int NewUnconfirmedHitchGaps { get; init; }
    /// <summary>Machine-wide ready-to-running thread waits this second; null without lossless kernel tracing.</summary>
    public CpuWaitSummary? CpuWait { get; init; }
    /// <summary>DPC + ISR share of each logical processor over the last 10 s; null without kernel tracing.</summary>
    [JsonIgnore]
    public IReadOnlyList<double>? CoreInterruptPercent { get; init; }
    /// <summary>Hidden-stall probe: interruptions of a real-time thread not explained by same-CPU DPC/ISR.</summary>
    public CpuGapStats? CpuGaps { get; init; }
    /// <summary>NVML state of the first NVIDIA GPU (P-state, clocks, power, throttle reasons, PCIe).</summary>
    public Hardware.NvmlGpuSample? GpuState { get; init; }
    /// <summary>NVML state for every detected NVIDIA GPU.</summary>
    public IReadOnlyList<Hardware.NvmlGpuSample> GpuStates { get; init; } = [];
    public IReadOnlyList<Hardware.WindowsGpuSample> GpuAdapters { get; init; } = [];
    /// <summary>NVML P-state / memory-clock transitions since the previous tick.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<Hardware.GpuStateChange>? GpuStateChanges { get; init; }
    /// <summary>Unexplained probe gaps classified this tick (they started ~2-3 s earlier).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<Collectors.CpuGap>? NewHiddenStalls { get; init; }
    public int? GpuStateChangesLastMinute { get; init; }
    public long? GpuPcieReplaysSinceStart { get; init; }
    [JsonIgnore]
    public IReadOnlyDictionary<int, int> GpuStateChangesLastMinuteByIndex { get; init; } = new Dictionary<int, int>();
    [JsonIgnore]
    public IReadOnlyDictionary<int, long> GpuPcieReplaysSinceStartByIndex { get; init; } = new Dictionary<int, long>();
    [JsonIgnore]
    public IReadOnlyList<ResourceMonitor.FileActivityRow> FileActivity { get; init; } = [];
    [JsonIgnore]
    public IReadOnlyList<ResourceMonitor.EndpointActivityRow> NetworkActivity { get; init; } = [];
}
