using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using ResponsivenessManager.Core.Collectors;

namespace ResponsivenessManager.Core.Recording;

[JsonConverter(typeof(ProcessIdentityJsonConverter))]
public sealed record ProcessIdentity(int ProcessId, long CreateTime, string Name);

/// <summary>Interns identities on load: saved incidents repeat the same few hundred identities in every frame.</summary>
internal sealed class ProcessIdentityJsonConverter : JsonConverter<ProcessIdentity>
{
    private const int MaximumInterned = 8192;
    private static readonly ConcurrentDictionary<ProcessIdentity, ProcessIdentity> interned = new();

    public override ProcessIdentity Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject) throw new JsonException("Expected a process identity object.");
        int processId = 0; long createTime = 0; string? name = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) throw new JsonException("Expected a property name.");
            var property = reader.GetString();
            reader.Read();
            if (string.Equals(property, nameof(ProcessIdentity.ProcessId), StringComparison.OrdinalIgnoreCase)) processId = reader.GetInt32();
            else if (string.Equals(property, nameof(ProcessIdentity.CreateTime), StringComparison.OrdinalIgnoreCase)) createTime = reader.GetInt64();
            else if (string.Equals(property, nameof(ProcessIdentity.Name), StringComparison.OrdinalIgnoreCase)) name = reader.TokenType == JsonTokenType.Null ? null : reader.GetString();
            else reader.Skip();
        }

        var identity = new ProcessIdentity(processId, createTime, name!);
        if (interned.TryGetValue(identity, out var existing)) return existing;
        if (interned.Count >= MaximumInterned) interned.Clear();
        return interned.GetOrAdd(identity, identity);
    }

    public override void Write(Utf8JsonWriter writer, ProcessIdentity value, JsonSerializerOptions options)
    {
        string Key(string name) => options.PropertyNamingPolicy?.ConvertName(name) ?? name;
        writer.WriteStartObject();
        writer.WriteNumber(Key(nameof(ProcessIdentity.ProcessId)), value.ProcessId);
        writer.WriteNumber(Key(nameof(ProcessIdentity.CreateTime)), value.CreateTime);
        if (value.Name is null) writer.WriteNull(Key(nameof(ProcessIdentity.Name)));
        else writer.WriteString(Key(nameof(ProcessIdentity.Name)), value.Name);
        writer.WriteEndObject();
    }
}

public sealed record ProcessEvidence(
    ProcessIdentity Identity,
    double CpuPercent,
    double BusiestThreadPercent,
    int BusiestThreadId,
    double GpuPercent,
    string? GpuEngine,
    long DedicatedAllocationAccountingBytes,
    long WorkingSetBytes,
    long PrivateBytes,
    double HardFaultsPerSecond,
    double? HardFaultWaitMs,
    double DiskReadMBps,
    double DiskWriteMBps,
    double? DiskLatencyMs,
    double ReceiveMbps,
    double SendMbps,
    double? UiResponseMs,
    bool Hung)
{
    public UiProbeIdentity? UiProbe { get; init; }
    /// <summary>Busy time beside the utility CpuPercent; null in recordings made before utility.</summary>
    public double? BusyCpuPercent { get; init; }
    public double? KernelSampleSeconds { get; init; }
    public bool? KernelCountersAvailable { get; init; }
    public bool? GpuAvailable { get; init; }
    public bool? GpuMemoryAvailable { get; init; }
    public int? GpuAdapterIndex { get; init; }
    public ulong? GpuAdapterLuid { get; init; }
    public IReadOnlyList<Collectors.GpuProcessMemory>? GpuMemoryAllocations { get; init; }
}

public sealed record RecordingEvidence(
    ProcessIdentity? TargetIdentity,
    int ForegroundProcessId,
    long MonotonicMilliseconds,
    double SampleSeconds,
    string FrameSource,
    string? LatencySource,
    string? Bound,
    bool KernelTracing,
    long EventsLost,
    bool ProcessSnapshotComplete,
    int ProcessCount,
    IReadOnlyList<ProcessEvidence> Processes,
    OverlayTelemetry? System,
    double? RollingMedianFrameMs,
    double? RollingWorstFrameMs,
    IReadOnlyList<string> Limitations)
{
    public IReadOnlyList<ProcessIdentity> ProcessIdentities { get; init; } = [];
    public FrameHistoryEvidence? FrameHistory { get; init; }
    public FramePacingEvidence? FramePacing { get; init; }
    public bool DiagnosticCollectionActive { get; init; }
    public EventLogEvidence? EventLog { get; init; }
    public double? KernelSampleSeconds { get; init; }
    /// <summary>End of the event-time kernel window; null in older recordings.</summary>
    public long? KernelEventWindowEndTicks { get; init; }
    public double? KernelDriverSampleSeconds { get; init; }
    public long? KernelDriverWindowEndTicks { get; init; }
    public long? FilterWindowEndTicks { get; init; }
    public Collectors.TraceHealth? TraceHealth { get; init; }
    public IReadOnlyList<ProcessLaunchEvidence>? Launches { get; init; }
    public IReadOnlyList<GpuCreationEvidence>? GpuCreations { get; init; }
    public IReadOnlyList<InterruptDriverEvidence>? InterruptDrivers { get; init; }
    public double? KernelMaxCoreInterruptPercent { get; init; }
    /// <summary>Busiest file-system minifilters (10 s rolling); null when filter tracing was unavailable.</summary>
    public IReadOnlyList<Analysis.FilterRow>? FileSystemFilters { get; init; }
    public Analysis.DefenderLiveEvidence? Defender { get; init; }
    /// <summary>NVML state matched to the target process's GPU engine, or the sole adapter when unambiguous.</summary>
    public GpuStateEvidence? GpuState { get; init; }
    /// <summary>Per-adapter NVML telemetry. Empty on systems without NVML support.</summary>
    public IReadOnlyList<Hardware.NvmlGpuSample>? GpuStates { get; init; }
    public IReadOnlyList<Hardware.WindowsGpuSample>? GpuAdapters { get; init; }
    /// <summary>Per-adapter NVML clock changes during this sample.</summary>
    public IReadOnlyList<Hardware.GpuStateChange>? GpuStateChanges { get; init; }
    /// <summary>Probe gaps classified during this sample; times are ~2-3 s before the sample. Null when the probe was off.</summary>
    public IReadOnlyList<HiddenStallEvidence>? HiddenStalls { get; init; }

    public static ProcessIdentity Identity(ProcessRow row) =>
        row.Identity is { } cached && cached.ProcessId == row.ProcessId && cached.CreateTime == row.CreateTime && cached.Name == row.Name
            ? cached : new(row.ProcessId, row.CreateTime, row.Name);

    public static RecordingEvidence From(MonitorSnapshot snapshot)
    {
        var target = snapshot.Processes.FirstOrDefault(process => process.IsTarget);
        var gpuStates = snapshot.GpuStates.Count > 0
            ? snapshot.GpuStates
            : snapshot.GpuState is { } singleGpu ? [singleGpu] : [];
        var targetGpuIndex = target?.GpuAdapterIndex;
        var targetGpu = targetGpuIndex is { } adapterIndex
            ? gpuStates.FirstOrDefault(gpu => gpu.Index == adapterIndex)
            : snapshot.GpuAdapters.Count <= 1 && gpuStates.Count == 1 ? gpuStates[0] : null;
        var targetGpuChanges = snapshot.GpuStateChanges?.Where(change => targetGpuIndex is { } targetIndex
            ? change.Index == targetIndex
            : snapshot.GpuAdapters.Count <= 1 && gpuStates.Count == 1 && change.Index == gpuStates[0].Index).ToArray() ?? [];
        var selected = snapshot.Processes.Where(process => process.IsTarget)
            .Concat(snapshot.Processes.OrderByDescending(process => process.CpuPercent).Take(8))
            .Concat(snapshot.Processes.OrderByDescending(process => process.GpuPercent).Take(8))
            .Concat(snapshot.Processes.OrderByDescending(process => process.UiResponseMs).Take(12))
            .Concat(snapshot.Processes.OrderByDescending(process => process.HardFaultsPerSecond).Take(8))
            .Concat(snapshot.Processes.OrderByDescending(process => process.DiskMBps).Take(8))
            .Concat(snapshot.Processes.OrderByDescending(process => process.NetworkReceiveMbps + process.NetworkSendMbps).Take(8))
            .Concat(snapshot.Processes.OrderByDescending(process => process.WorkingSetBytes).Take(8))
            .DistinctBy(process => process.ProcessId)
            .Take(64)
            .Select(process => new ProcessEvidence(
                Identity(process), process.CpuPercent, process.BusiestThreadPercent, process.BusiestThreadId,
                process.GpuPercent, process.GpuEngine, process.GpuDedicatedBytes,
                process.WorkingSetBytes, process.PrivateBytes, process.HardFaultsPerSecond, process.HardFaultWaitMs,
                process.DiskReadMBps, process.DiskWriteMBps, process.DiskLatencyMs,
                process.NetworkReceiveMbps, process.NetworkSendMbps, process.UiResponseMs, process.Hung)
                {
                    UiProbe = process.UiProbe,
                    BusyCpuPercent = process.BusyCpuPercent,
                    KernelSampleSeconds = process.KernelSampleSeconds,
                    KernelCountersAvailable = process.KernelCountersAvailable,
                    GpuAvailable = process.GpuAvailable,
                    GpuMemoryAvailable = process.GpuMemoryAvailable,
                    GpuAdapterIndex = process.GpuAdapterIndex,
                    GpuAdapterLuid = process.GpuAdapterLuid,
                    GpuMemoryAllocations = process.GpuMemoryAllocations.Count > 0 ? process.GpuMemoryAllocations : null,
                })
            .ToArray();
        return new RecordingEvidence(
            target is null ? null : Identity(target),
            snapshot.ForegroundProcessId, snapshot.MonotonicMilliseconds, snapshot.SampleSeconds,
            snapshot.Target is { PresentSwapChain: > 0 } selectedTarget
                ? $"DXGI Present_Start (10 s rolling, swap chain 0x{selectedTarget.PresentSwapChain:X})"
                : "DXGI Present_Start (10 s rolling)", snapshot.Target?.LatencySource, snapshot.Target?.Bound,
            snapshot.Status.KernelTracing, snapshot.Status.EventsLost,
            true, snapshot.Processes.Count, selected,
            snapshot.System, snapshot.Target?.Frames?.MedianMs, snapshot.Target?.Frames?.WorstMs,
            [
                "GPU allocation accounting is not physical VRAM residency; counter values may be inflated.",
                "GPU/process I/O coverage flags and collection duration are included in new records; legacy records may lack them.",
                "Kernel event-time windows are delayed; events delivered after the window can make estimates incomplete.",
                "Kernel and graphics event loss is separate from minifilter and overlay TCP/IP loss. PresentMon internal loss is not established.",
                "Frame summaries overlap across seconds; they are not independent samples.",
                "Legacy overlay records lack frame/latency age and swap-chain metadata; their freshness and stream isolation cannot be established retrospectively.",
                "Resource deviations and concurrent activity do not establish causes.",
                "UI response covers one selected window per process, not all windows. HWND/thread locators are local context, not durable lifetime identifiers.",
            ])
        {
            TraceHealth = snapshot.Status.TraceHealth,
            ProcessIdentities = snapshot.Processes.Select(Identity).ToArray(),
            FrameHistory = FrameHistoryEvidence.From(snapshot),
            FramePacing = FramePacingEvidence.From(snapshot.Target?.Frames),
            DiagnosticCollectionActive = snapshot.DiagnosticCollectionActive,
            EventLog = snapshot.EventLog,
            KernelSampleSeconds = snapshot.Processes.FirstOrDefault()?.KernelSampleSeconds,
            KernelEventWindowEndTicks = snapshot.KernelEventWindowEndTicks,
            KernelDriverSampleSeconds = snapshot.KernelDriverSampleSeconds,
            KernelDriverWindowEndTicks = snapshot.KernelDriverWindowEndTicks,
            FilterWindowEndTicks = snapshot.FilterWindowEndTicks,
            Launches = snapshot.Status.KernelTracing ? snapshot.Launches : null,
            GpuCreations = snapshot.Status.KernelTracing ? snapshot.GpuCreations : null,
            InterruptDrivers = snapshot.Status.KernelTracing ? snapshot.InterruptDrivers : null,
            KernelMaxCoreInterruptPercent = snapshot.Status.KernelTracing ? snapshot.KernelMaxCoreInterruptPercent : null,
            FileSystemFilters = snapshot.FilterTracing ? snapshot.FileSystemFilters.Take(6).ToArray() : null,
            Defender = snapshot.Defender ?? Analysis.DefenderPerformance.Observe(snapshot),
            GpuState = targetGpu is { } gpu
                ? new GpuStateEvidence(gpu.PerformanceState, gpu.GraphicsClockMHz, gpu.MemoryClockMHz, gpu.PowerWatts, gpu.TemperatureCelsius,
                    gpu.UtilizationPercent, gpu.Throttled ? gpu.Reasons : [], gpu.PcieReplays)
                {
                    Transitions = targetGpuChanges.Select(change => new GpuTransitionEvidence(change.Time, change.FromState, change.ToState,
                        change.FromMemoryClockMHz, change.ToMemoryClockMHz)).ToArray(),
                    MemoryControllerPercent = gpu.MemoryUtilizationPercent,
                    PcieInBytesPerSecond = gpu.PcieReceiveBytesPerSecond,
                    PcieOutBytesPerSecond = gpu.PcieTransmitBytesPerSecond,
                    PcieLinkUsePercent = gpu.PcieLinkUsePercent,
                }
                : null,
            GpuStates = gpuStates.Count > 0 ? gpuStates.ToArray() : null,
            GpuAdapters = snapshot.GpuAdapters.Count > 0 ? snapshot.GpuAdapters.ToArray() : null,
            GpuStateChanges = targetGpuChanges,
            HiddenStalls = snapshot.NewHiddenStalls?.Select(gap => new HiddenStallEvidence(new DateTime(gap.StartTicks, DateTimeKind.Local), gap.Cpu,
                Math.Round(gap.DurationUs, 1))).ToArray(),
        };
    }
}

/// <summary>A bounded recent context, not an unbounded process or event archive.</summary>
public sealed class EvidenceHistory
{
    public const int MaximumSamples = 180;
    private readonly Queue<RecordingFrame> frames = [];

    public IReadOnlyList<RecordingFrame> Frames => frames.ToArray();

    public void Add(RecordingFrame frame)
    {
        frames.Enqueue(frame);
        while (frames.Count > MaximumSamples ||
            frames.Count > 1 && frame.Evidence is { } current && frames.Peek().Evidence is { } oldest &&
            current.MonotonicMilliseconds - oldest.MonotonicMilliseconds > 180_000)
        {
            frames.Dequeue();
        }
    }
}
