using System.Diagnostics;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;
using Microsoft.Diagnostics.Tracing.Session;
using ResponsivenessManager.Core.Recording;
using ResponsivenessManager.Core.Improvements;
using ResponsivenessManager.Core.Analysis;
using ResponsivenessManager.Core.ResourceMonitor;

namespace ResponsivenessManager.Core.Collectors;

public enum KernelEventKind
{
    Dpc,
    Isr,
    DiskIo,
    HardFault,
}

/// <summary>A kernel activity with a known start/end, kept briefly so hitches can be matched against it.</summary>
public readonly record struct TimedKernelEvent(KernelEventKind Kind, long StartTicks, long EndTicks, double DurationMs, ulong Routine, int ProcessId, int Cpu = -1);

public sealed class RoutineStats
{
    public int DpcCount { get; set; }
    public int IsrCount { get; set; }
    public double TotalMs { get; set; }
    public double LongestMs { get; set; }
    public long LongestEndTicks { get; set; }
    /// <summary>Logical processor and interrupted process (event-header context) of the longest routine.</summary>
    public int LongestCpu { get; set; } = -1;
    public int LongestProcessId { get; set; } = -1;
    /// <summary>Calls by duration: under 0.1, 0.1–0.5, 0.5–1, 1–2, 2–4 and 4+ ms.</summary>
    public int[] Buckets { get; } = new int[DurationBuckets.Count];
}

public static class DurationBuckets
{
    public const int Count = 6;
    public static readonly string[] Labels = ["<0.1", "0.1–0.5", "0.5–1", "1–2", "2–4", "4+"];

    public static int Of(double durationMs) => durationMs switch
    {
        < 0.1 => 0,
        < 0.5 => 1,
        < 1 => 2,
        < 2 => 3,
        < 4 => 4,
        _ => 5,
    };
}

public sealed class IoStats
{
    public int Count { get; set; }
    public double TotalMs { get; set; }
    public double LongestMs { get; set; }
    public long Bytes { get; set; }
    public long WriteBytes { get; set; }

    public double AverageMs => Count == 0 ? 0 : TotalMs / Count;
}

/// <summary>TCP/UDP payload bytes for one process in one window.</summary>
public sealed class NetworkBytes
{
    public long Received { get; set; }
    public long Sent { get; set; }
}

/// <summary>Disk I/O to one file by one process in one window (resmon "Disk Activity").</summary>
public sealed class FileIoStats
{
    public long ReadBytes { get; set; }
    public long WriteBytes { get; set; }
    public int Count { get; set; }
    public double TotalMs { get; set; }
    public string Priority { get; set; } = "";

    public double AverageMs => Count == 0 ? 0 : TotalMs / Count;
}

/// <summary>One file-system minifilter callback routine (pre- or post-operation) over one window.</summary>
public sealed class FilterRoutineStats
{
    public int Count { get; set; }
    public double TotalMs { get; set; }
    public double LongestMs { get; set; }
    public int LongestProcessId { get; set; } = -1;
    public double PostOperationMs { get; set; }
    /// <summary>Callbacks of at least 1 ms and at least 10 ms: the tail that stalls individual file operations.</summary>
    public int SlowCount { get; set; }
    public int VerySlowCount { get; set; }
}

/// <summary>Everything the kernel told us since the previous Drain.</summary>
public sealed class KernelWindow
{
    public Dictionary<ulong, RoutineStats> Routines { get; } = [];
    public Dictionary<ulong, FilterRoutineStats> FilterRoutines { get; } = [];
    /// <summary>True when minifilter tracing is available and has not reported loss.</summary>
    public bool FilterTracing { get; set; }
    public double FilterElapsedSeconds { get; set; }
    public Dictionary<int, IoStats> Disk { get; } = [];
    public Dictionary<int, IoStats> HardFaults { get; } = [];
    public Dictionary<int, int> Presents { get; } = [];
    public Dictionary<int, NetworkBytes> Network { get; } = [];
    public Dictionary<(int ProcessId, string File, int? DiskNumber), FileIoStats> Files { get; } = [];
    public Dictionary<(int ProcessId, string Address), NetworkBytes> Endpoints { get; } = [];
    public List<ProcessLaunchEvidence> Launches { get; } = [];
    public Dictionary<int, (long FirstTicks, int Devices, int Contexts)> GpuCreations { get; } = [];
    /// <summary>DPC + ISR milliseconds per logical processor, from exact event durations.</summary>
    public Dictionary<int, double> CoreInterruptMs { get; } = [];
    /// <summary>Ready waits in the most recent available delayed event-time second.</summary>
    public Dictionary<int, ReadyWaitStats> ReadyWait { get; set; } = [];
    public ReadyWaitStats MachineReadyWait { get; set; } = new();
    public bool ReadyWaitAvailable { get; set; }
    internal long ReadyWaitEndTicks { get; set; }
    public long EventCount { get; set; }
    /// <summary>Cumulative events lost by the kernel and graphics sessions since they started.</summary>
    public long EventsLost { get; set; }
    /// <summary>Events lost during this window only; null when the loss counters could not be read.</summary>
    public long? NewEventsLost { get; set; }
    public CombinedTraceLossWindow NetworkFlowTraceLoss { get; set; } = new(null, null);
    public double ElapsedSeconds { get; set; }
    public TraceHealth? TraceHealth { get; set; }
    public bool TraceStatusAvailable { get; set; } = true;
    // Independent of the arrival-time driver/filter/event-count interval above.
    internal IReadOnlyList<KernelIoSnapshot> IoSnapshots { get; set; } = [];
    internal IReadOnlyList<DriverFilterSecond> DriverSeconds { get; set; } = [];
    internal IReadOnlyList<DriverFilterSecond> FilterSeconds { get; set; } = [];
    /// <summary>Why delayed driver seconds are unavailable, including late or partial delivery.</summary>
    public string? DriverDeliveryIssue { get; internal set; }
    /// <summary>Why delayed filter seconds are unavailable, including late or partial delivery.</summary>
    public string? FilterDeliveryIssue { get; internal set; }
    /// <summary>Why delayed I/O windows were withheld or reset, if known.</summary>
    public string? IoDeliveryIssue { get; set; }
}

public sealed record TraceHealth(TraceSessionStatistics Kernel, TraceSessionStatistics Present,
    long? NewKernelEventsLost, long? NewPresentEventsLost, double? LastSchedulerEventAgeMilliseconds,
    bool KernelConsumerAlive, bool PresentConsumerAlive)
{
    public TraceSessionStatistics? Filter { get; init; }
    public long? NewFilterEventsLost { get; init; }
    public bool FilterConsumerAlive { get; init; }
    public string? FilterError { get; init; }
    public bool FilterAttributionIncomplete { get; init; }
    public bool FilterSharedWithKernel { get; init; }
}

/// <summary>
/// Real-time ETW: kernel DPC/ISR (per driver routine), disk I/O and hard faults (per process, with latency),
/// plus DXGI Present_Start call timestamps per process. These are not proof that a frame was displayed,
/// and only one selected swap chain per process is retained. Requires elevation.
/// </summary>
public sealed class KernelTraceCollector : IDisposable
{
    public const string KernelSessionName = "ResponsivenessManager-Kernel";
    public const string PresentSessionName = "ResponsivenessManager-Present";

    private static readonly Guid DxgiProvider = new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
    private const int PresentStartEventId = 42;
    private const ulong DxgiAnalyticKeyword = 0x8000000000000000UL;
    private static readonly Guid DxgKrnlProvider = new("802EC45A-1E99-4B83-9920-87C98277BA9D");
    // LongHaul keyword carries adapter/device/context lifecycle; the ID filter drops its per-vblank events in ETW.
    private const ulong DxgKrnlLongHaulKeyword = 0x800;
    private const int GpuDeviceStartEventId = 27;
    private const int GpuContextStartEventId = 30;
    private const int MaximumLaunchesPerWindow = 256;

    // DPC/ISR are ~10k/s; only the long ones can plausibly stall a frame, so only those are kept for correlation.
    private const double KeepInterruptMs = 0.05;
    private const double KeepDiskMs = 1.0;
    private static readonly long RetainTicks = TimeSpan.FromSeconds(15).Ticks;
    public static long PresentRetainTicks => RetainTicks;

    private readonly object gate = new();
    private readonly Queue<TimedKernelEvent> timedEvents = new();
    private readonly Dictionary<int, Queue<(long WallTicks, long EventTicks, int ThreadId)>> presentTimes = [];
    private readonly PresentStreamSelector presentStreams = new(RetainTicks);
    private readonly RollingEventHistory eventHistory = new();
    private readonly Dictionary<int, (long Time, int ProcessId, int ThreadId)> runningContexts = [];
    private readonly ReadyWaitTracker readyWaits = new();
    private readonly ReadyWaitCapture readyWaitCapture = new(EventClock.Now);
    private readonly KernelIoEventBins ioBins = new(EventClock.Now, 2 * TimeSpan.TicksPerSecond);
    private readonly DriverFilterCaptureCoordinator driverFilterCapture = new();
    private bool ioHealthy;
    private CpuApplicationCapture? cpuApplication;
    private CpuSchedulerCapture? cpuScheduler;
    /// <summary>Machine-wide ETW running time; attached only while the ETW CPU measurement is selected.</summary>
    public CpuSchedulerCapture? CpuScheduler
    {
        get => Volatile.Read(ref cpuScheduler);
        set => Volatile.Write(ref cpuScheduler, value);
    }
    public CpuApplicationCapture? CpuApplication
    {
        get => Volatile.Read(ref cpuApplication);
        set => Volatile.Write(ref cpuApplication, value);
    }
    private sealed record PendingWindow(EventThreadIdentity Thread, ResponseWindowKind Kind, long Start, long End,
        bool Answered, UiProbeIdentity? UiProbe);
    private readonly Queue<PendingWindow> pendingWindows = [];
    private int omittedWindows;
    private KernelWindow window = new();
    private bool filterTracing;
    private bool filterSharedWithKernel;
    private string? filterError;
    private bool filterAttributionIncomplete;
    // Filter-thread only: pre-operation inits waiting for their completion.
    private readonly Dictionary<MinifilterEvents.CallbackKey, int> pendingFilterInits = [];
    private long pendingFilterGeneration = -1;
    private TraceEventSession? kernelSession;
    private TraceEventSession? presentSession;
    private FilterTraceSession? filterSession;
    private Thread? kernelThread;
    private Thread? presentThread;
    private Thread? filterThread;
    private long lastDrainTimestamp;
    private uint? previousKernelLoss;
    private uint? previousPresentLoss;
    private uint? previousFilterLoss;
    private long? previousTotalLoss;
    private CombinedTraceLossTracker networkFlowLoss = new();

    public bool Running { get; private set; }

    /// <summary>Recent VSync/flip/Present events, saved alongside stall traces.</summary>

    public string? Error { get; private set; }

    public void Start()
    {
        try
        {
            filterTracing = false;
            filterSharedWithKernel = false;
            filterError = null;
            filterAttributionIncomplete = false;
            previousKernelLoss = previousPresentLoss = previousFilterLoss = null;
            previousTotalLoss = null;
            networkFlowLoss = new();
            if (TraceEventSession.IsElevated() != true)
            {
                Error = "Kernel tracing needs administrator rights.";
                return;
            }

            kernelSession = new TraceEventSession(KernelSessionName) { BufferSizeMB = 128, StopOnDispose = true };
            kernelSession.EnableKernelProvider(
                KernelTraceEventParser.Keywords.DeferedProcedureCalls |
                KernelTraceEventParser.Keywords.Interrupt |
                KernelTraceEventParser.Keywords.DiskIO |
                KernelTraceEventParser.Keywords.DiskFileIO |
                KernelTraceEventParser.Keywords.MemoryHardFaults |
                KernelTraceEventParser.Keywords.NetworkTCPIP |
                KernelTraceEventParser.Keywords.Process |
                KernelTraceEventParser.Keywords.Thread |
                KernelTraceEventParser.Keywords.ContextSwitch |
                KernelTraceEventParser.Keywords.Dispatcher);
            var kernel = kernelSession.Source.Kernel;
            var readyGeneration = readyWaitCapture.Generation;
            long EnsureReadyGeneration()
            {
                var generation = readyWaitCapture.Generation;
                if (readyGeneration != generation)
                {
                    readyWaits.Clear();
                    readyGeneration = generation;
                }
                return generation;
            }
            kernel.ThreadCSwitch += data =>
            {
                var ioGeneration = ioBins.Generation;
                var driverGeneration = driverFilterCapture.KernelGeneration;
                var time = EventTimestamp(data);
                CpuScheduler?.Switch(data.ProcessorNumber, data.NewThreadID, time);
                CpuApplication?.Switch(data.ProcessorNumber, data.OldThreadID, data.NewProcessID, data.NewThreadID,
                    time, data.TimeStamp.ToFileTime());
                runningContexts[data.ProcessorNumber] = (time, data.NewProcessID, data.NewThreadID);
                var generation = EnsureReadyGeneration();
                readyWaits.SwitchOut(data.OldThreadID, (int)data.OldThreadState is 1 or 7, time);
                if (data.NewProcessID > 0 && readyWaits.SwitchIn(data.NewThreadID, time) is { } waitMs)
                    readyWaitCapture.Add(data.NewProcessID, time, waitMs, generation);
                readyWaitCapture.Observe(time, generation);
                eventHistory.Switch(data.OldThreadID, data.NewThreadID, time, (int)data.OldThreadState switch
                {
                    1 or 3 => SchedulerState.Ready,
                    5 => SchedulerState.Waiting,
                    _ => SchedulerState.Unknown,
                }, (int)data.OldThreadWaitReason, data.ProcessorNumber);
                ioBins.Observe(time, ioGeneration);
                driverFilterCapture.ObserveKernel(time, driverGeneration);
            };
            kernel.DispatcherReadyThread += data =>
            {
                EnsureReadyGeneration();
                readyWaits.Ready(data.AwakenedThreadID, EventTimestamp(data));
                // Tens of thousands of wakes per second system-wide; only selected threads are recorded.
                if (!eventHistory.IsSelected(data.AwakenedThreadID))
                {
                    return;
                }

                var time = EventTimestamp(data);
                var processId = data.ProcessID;
                var threadId = data.ThreadID;
                // Kernel ReadyThread headers can omit the executing thread. Use the preceding switch on this CPU,
                // not the awakened thread; this remains execution context, not ownership or DPC causality.
                if ((threadId <= 0 || processId <= 0) && runningContexts.TryGetValue(data.ProcessorNumber, out var context) &&
                    context.Time <= time)
                {
                    processId = context.ProcessId;
                    threadId = context.ThreadId;
                }
                eventHistory.Ready(data.AwakenedThreadID, time, processId, threadId, data.TimeStamp.ToFileTime());
            };
            kernel.ThreadStop += data =>
            {
                readyWaits.Forget(data.ThreadID);
                CpuApplication?.ThreadStopped(data.ThreadID, data.TimeStamp.ToFileTime());
                eventHistory.EndThread(data.ThreadID, EventTimestamp(data));
            };
            kernel.ThreadStart += data =>
            {
                CpuApplication?.ThreadStarted(data.ThreadID, data.ProcessID, data.TimeStamp.ToFileTime());
                eventHistory.EndThread(data.ThreadID, EventTimestamp(data));
            };
            kernel.ProcessStart += data =>
            {
                ResetPresentStream(data.ProcessID);
                CpuApplication?.ProcessStarted(data.ProcessID, data.ParentID, data.TimeStamp.ToFileTime());
                OnLaunch(data.TimeStamp, data.ProcessID, data.ParentID, data.ImageFileName);
            };
            kernel.ProcessStop += data =>
            {
                CpuApplication?.ProcessStopped(data.ProcessID, data.TimeStamp.ToFileTime());
                ResetPresentStream(data.ProcessID);
            };
            kernel.PerfInfoDPC += OnDpc;
            kernel.PerfInfoTimerDPC += OnDpc;
            kernel.PerfInfoThreadedDPC += OnDpc;
            kernel.PerfInfoISR += OnIsr;
            kernel.DiskIORead += data => OnDisk(data, write: false);
            kernel.DiskIOWrite += data => OnDisk(data, write: true);
            kernel.MemoryHardFault += OnHardFault;
            kernel.TcpIpRecv += data => OnNetwork(data.ProcessID, data.size, data.saddr, data.daddr, true, EventTimestamp(data));
            kernel.TcpIpRecvIPV6 += data => OnNetwork(data.ProcessID, data.size, data.saddr, data.daddr, true, EventTimestamp(data));
            kernel.UdpIpRecv += data => OnNetwork(data.ProcessID, data.size, data.saddr, data.daddr, true, EventTimestamp(data));
            kernel.UdpIpRecvIPV6 += data => OnNetwork(data.ProcessID, data.size, data.saddr, data.daddr, true, EventTimestamp(data));
            kernel.TcpIpSend += data => OnNetwork(data.ProcessID, data.size, data.saddr, data.daddr, false, EventTimestamp(data));
            kernel.TcpIpSendIPV6 += data => OnNetwork(data.ProcessID, data.size, data.saddr, data.daddr, false, EventTimestamp(data));
            kernel.UdpIpSend += data => OnNetwork(data.ProcessID, data.size, data.saddr, data.daddr, false, EventTimestamp(data));
            kernel.UdpIpSendIPV6 += data => OnNetwork(data.ProcessID, data.size, data.saddr, data.daddr, false, EventTimestamp(data));

            presentSession = new TraceEventSession(PresentSessionName) { BufferSizeMB = 16, StopOnDispose = true };
            presentSession.EnableProvider(DxgiProvider, TraceEventLevel.Informational, DxgiAnalyticKeyword,
                new TraceEventProviderOptions { EventIDsToEnable = [PresentStartEventId] });
            presentSession.EnableProvider(DxgKrnlProvider, TraceEventLevel.Informational, DxgKrnlLongHaulKeyword,
                new TraceEventProviderOptions { EventIDsToEnable = [GpuDeviceStartEventId, GpuContextStartEventId] });
            // AllEvents delivers real-time manifest events undecoded; the registered parser resolves their payload fields.
            new RegisteredTraceEventParser(presentSession.Source).All += OnPresent;

            try
            {
                filterSession = FilterTraceSession.Start();
                _ = filterSession.Reader.Source.Kernel;
                filterSession.Reader.Source.UnhandledEvents += OnUnhandledKernelEvent;
                filterThread = StartProcessing(filterSession.Reader, "ETW minifilter");
                filterTracing = true;
            }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or
                System.Runtime.InteropServices.COMException or UnauthorizedAccessException or IOException or AggregateException)
            {
                filterError = exception.Message;
                Trace.WriteLine($"Separate minifilter trace unavailable: {exception}");
                try { filterSession?.Dispose(); }
                catch (System.ComponentModel.Win32Exception cleanupError)
                {
                    filterError += $" Cleanup failed: {cleanupError.Message}";
                    Trace.WriteLine($"Minifilter trace cleanup failed: {cleanupError}");
                }
                filterSession = null;
                kernelSession.Source.UnhandledEvents += OnUnhandledKernelEvent;
                filterSharedWithKernel = KernelGroupMask.TryAdd(KernelSessionName, MinifilterEvents.GroupMaskIndex,
                    MinifilterEvents.GroupMaskBits);
                filterTracing = filterSharedWithKernel;
                if (!filterTracing) filterError += " Shared minifilter tracing also failed.";
            }
            readyWaitCapture.Reset(EventClock.Now);
            ioBins.Reset(EventClock.Now);
            ioHealthy = false;
            kernelThread = StartProcessing(kernelSession, "ETW kernel");
            presentThread = StartProcessing(presentSession, "ETW present");
            Running = true;
            lastDrainTimestamp = Stopwatch.GetTimestamp();
            Error = null;
        }
        catch (Exception exception)
        {
            Error = exception is UnauthorizedAccessException && Environment.IsPrivilegedProcess
                ? "Kernel tracing unavailable: Windows denied access even though this app is elevated. Another driver, such as anti-cheat or security software, is likely blocking kernel tracing."
                : $"Kernel tracing unavailable: {exception.Message}";
            Dispose();
        }
    }

    /// <summary>Returns the aggregates collected since the previous call and starts a new window.</summary>
    public KernelWindow Drain()
    {
        KernelWindow drained;
        lock (gate)
        {
            var now = Stopwatch.GetTimestamp();
            drained = window;
            window = new KernelWindow();
            var previous = lastDrainTimestamp;
            lastDrainTimestamp = now;
            drained.ElapsedSeconds = DrainElapsedSeconds(previous, now);
        }
        if (kernelSession is null || presentSession is null)
        {
            drained.NetworkFlowTraceLoss = networkFlowLoss.Observe(null);
            FinishIoWindows(drained, EventClock.Now, false);
            FinishDriverFilterWindows(drained, EventClock.Now, false, false);
            return drained;
        }
        try
        {
            var kernelStats = TraceSessionStatisticsReader.Read(KernelSessionName);
            var presentStats = TraceSessionStatisticsReader.Read(PresentSessionName);
            var filterStats = filterSession is { } filter ? TraceSessionStatisticsReader.Read(filter.Name)
                : filterSharedWithKernel ? kernelStats : null;
            var watermark = eventHistory.Watermark;
            var age = watermark > 0 ? EventClock.Now - watermark : -1;
            drained.TraceHealth = new(kernelStats, presentStats,
                LossDelta(kernelStats, ref previousKernelLoss), LossDelta(presentStats, ref previousPresentLoss),
                age >= 0 ? age / (double)TimeSpan.TicksPerMillisecond : null,
                kernelThread?.IsAlive == true, presentThread?.IsAlive == true)
            {
                Filter = filterStats,
                NewFilterEventsLost = filterStats is null || filterSharedWithKernel ? null : LossDelta(filterStats, ref previousFilterLoss),
                FilterConsumerAlive = (filterSharedWithKernel ? kernelThread : filterThread)?.IsAlive == true,
                FilterError = filterError,
                FilterAttributionIncomplete = Volatile.Read(ref filterAttributionIncomplete),
                FilterSharedWithKernel = filterSharedWithKernel,
            };
            drained.FilterTracing = FilterIsReliable(filterTracing, filterStats, drained.TraceHealth.FilterConsumerAlive,
                drained.TraceHealth.FilterAttributionIncomplete);
            drained.TraceStatusAvailable = kernelStats.Error is null && presentStats.Error is null &&
                drained.TraceHealth.KernelConsumerAlive && drained.TraceHealth.PresentConsumerAlive;
            if (kernelStats.Error is null && presentStats.Error is null)
                drained.EventsLost = (long)kernelStats.EventsLost + presentStats.EventsLost;
            else
                drained.EventsLost = (long)unchecked((uint)(kernelSession?.EventsLost ?? 0)) +
                    unchecked((uint)(presentSession?.EventsLost ?? 0));
            drained.NewEventsLost = WindowLoss(drained.EventsLost, ref previousTotalLoss);
        }
        catch (Exception exception) when (exception is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            drained.TraceStatusAvailable = false;
            Trace.WriteLine($"Kernel trace loss status unavailable: {exception.Message}");
        }

        drained.NetworkFlowTraceLoss = networkFlowLoss.Observe(drained.TraceHealth);
        var readyNow = EventClock.Now;
        if (drained.TraceStatusAvailable && drained.NewEventsLost == 0 &&
            drained.TraceHealth is { KernelConsumerAlive: true, Kernel.Error: null, NewKernelEventsLost: 0,
                LastSchedulerEventAgeMilliseconds: <= 3500 })
        {
            if (readyWaitCapture.Snapshot(readyNow) is { } ready)
            {
                drained.ReadyWait = ready.Processes;
                drained.MachineReadyWait = ready.Machine;
                drained.ReadyWaitAvailable = true;
                drained.ReadyWaitEndTicks = ready.EndTicks;
            }
        }
        else readyWaitCapture.Reset(readyNow);

        FinishIoWindows(drained, readyNow);
        var kernelHealthy = drained.TraceHealth is { KernelConsumerAlive: true, Kernel.Error: null,
            Kernel.RealTimeBuffersLost: 0, NewKernelEventsLost: 0 };
        var filterHealthy = drained.FilterTracing && drained.TraceHealth is { } health &&
            (health.FilterSharedWithKernel ? kernelHealthy : health.NewFilterEventsLost == 0);
        FinishDriverFilterWindows(drained, readyNow, kernelHealthy, filterHealthy);
        return drained;
    }

    internal void FinishDriverFilterWindows(KernelWindow drained, long now, bool kernelHealthy, bool filterHealthy)
    {
        var delivery = driverFilterCapture.Finish(now, kernelHealthy, filterHealthy);
        drained.DriverSeconds = delivery.Kernel;
        drained.FilterSeconds = delivery.Filter;
        drained.DriverDeliveryIssue = delivery.KernelIssue;
        drained.FilterDeliveryIssue = delivery.FilterIssue;
    }

    internal void FinishIoWindows(KernelWindow drained, long now) =>
        FinishIoWindows(drained, now, drained.TraceStatusAvailable && drained.NewEventsLost == 0 &&
            drained.NetworkFlowTraceLoss is { NewEventsLost: 0, NewRealTimeBuffersLost: 0 } &&
            drained.TraceHealth is { KernelConsumerAlive: true, Kernel.Error: null, NewKernelEventsLost: 0 });

    internal void FinishIoWindows(KernelWindow drained, long now, bool healthy)
    {
        if (!healthy)
        {
            if (ioHealthy) ioBins.Reset(now);
            ioHealthy = false;
            drained.IoDeliveryIssue = "Kernel I/O trace health or loss status unavailable.";
            return;
        }
        if (!ioHealthy)
        {
            ioBins.Reset(now); // discard data collected during the unverified interval
            ioHealthy = true;
            drained.IoDeliveryIssue = "Waiting for a full healthy kernel I/O second.";
            return;
        }
        var status = ioBins.DeliveryStatus;
        if (status.Late != 0 || status.BeyondRetention != 0 || status.CapacityRejected != 0)
        {
            drained.IoDeliveryIssue = $"Kernel I/O delivery incomplete (late {status.Late}, beyond retention {status.BeyondRetention}, rejected {status.CapacityRejected}).";
            ioBins.Reset(now);
            return;
        }
        var snapshots = new List<KernelIoSnapshot>();
        while (snapshots.Count < 16 && ioBins.TakeNext(now) is { } snapshot)
        {
            if (snapshot.IsPartial || snapshot.LateSinceReset != 0)
            {
                drained.IoDeliveryIssue = "Kernel I/O delivery incomplete; buffered seconds discarded.";
                ioBins.Reset(now);
                return;
            }
            snapshots.Add(snapshot);
        }
        status = ioBins.DeliveryStatus;
        if (status.Late != 0 || status.BeyondRetention != 0 || status.CapacityRejected != 0)
        {
            drained.IoDeliveryIssue = $"Kernel I/O delivery incomplete (late {status.Late}, beyond retention {status.BeyondRetention}, rejected {status.CapacityRejected}).";
            ioBins.Reset(now);
            return;
        }
        drained.IoSnapshots = snapshots;
    }

    /// <summary>
    /// Loss within one window from the cumulative total. The first window counts any loss as unknown because it may
    /// predate the window; a falling total means the counters were reset or switched source.
    /// </summary>
    internal static long? WindowLoss(long total, ref long? previous)
    {
        var before = previous;
        previous = total;
        if (before is null) return total == 0 ? 0 : null;
        return total >= before ? total - before : null;
    }

    internal static long? LossDelta(TraceSessionStatistics statistics, ref uint? previous)
    {
        if (statistics.Error is not null) return null;
        var current = statistics.EventsLost;
        var delta = previous is { } before ? (long)unchecked(current - before) : (long?)null;
        previous = current;
        return delta;
    }

    internal static bool FilterIsReliable(bool enabled, TraceSessionStatistics? statistics, bool consumerAlive, bool attributionIncomplete) =>
        enabled && consumerAlive && !attributionIncomplete &&
        statistics is { Error: null, EventsLost: 0, RealTimeBuffersLost: 0 };

    internal static double DrainElapsedSeconds(long previousTimestamp, long currentTimestamp) =>
        previousTimestamp == 0 ? 0 : Stopwatch.GetElapsedTime(previousTimestamp, currentTimestamp).TotalSeconds;

    public List<TimedKernelEvent> EventsBetween(long startTicks, long endTicks)
    {
        var result = new List<TimedKernelEvent>();
        lock (gate)
        {
            foreach (var item in timedEvents)
            {
                if (item.EndTicks >= startTicks && item.StartTicks <= endTicks)
                {
                    result.Add(item);
                }
            }
        }

        return result;
    }

    public long[] PresentTimes(int processId)
    {
        lock (gate)
        {
            return presentTimes.TryGetValue(processId, out var times) ? times.Select(time => time.WallTicks).ToArray() : [];
        }
    }

    /// <summary>Returns the swap-chain pointer selected for this PID's present timeline, if any.</summary>
    public ulong? PresentSwapChain(int processId)
    {
        lock (gate)
        {
            return presentStreams.Selected(processId);
        }
    }

    /// <summary>
    /// Presents per second over [now−3 s, now−1 s]; ETW delivers in ~1 s bursts, so the newest second is incomplete.
    /// </summary>
    public Dictionary<int, double> PresentRates(long nowTicks)
    {
        var from = nowTicks - 3 * TimeSpan.TicksPerSecond;
        var to = nowTicks - TimeSpan.TicksPerSecond;
        var rates = new Dictionary<int, double>();
        lock (gate)
        {
            foreach (var (processId, times) in presentTimes)
            {
                var count = times.Count(time => time.WallTicks > from && time.WallTicks <= to);
                if (count > 0)
                {
                    rates[processId] = count / 2.0;
                }
            }
        }

        return rates;
    }

    private static Thread StartProcessing(TraceEventSession session, string name)
    {
        var thread = new Thread(() =>
        {
            try
            {
                session.Source.Process();
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                Trace.WriteLine($"{name} event consumer stopped: {exception}");
            }
        })
        {
            IsBackground = true,
            Name = name,
            Priority = ThreadPriority.AboveNormal,
        };
        thread.Start();
        return thread;
    }

    private void OnDpc(DPCTraceData data) => OnInterrupt(KernelEventKind.Dpc, data.Routine, data.ElapsedTimeMSec, data);

    private void OnIsr(ISRTraceData data) => OnInterrupt(KernelEventKind.Isr, data.Routine, data.ElapsedTimeMSec, data);

    private void OnInterrupt(KernelEventKind kind, ulong routine, double durationMs, TraceEvent data)
    {
        var generation = driverFilterCapture.KernelGeneration;
        var eventTicks = EventTimestamp(data);
        var processId = data.ProcessID >= 0 ? data.ProcessID
            : runningContexts.TryGetValue(data.ProcessorNumber, out var running) ? running.ProcessId : -1;
        TimedKernelEvent? timed = durationMs >= KeepInterruptMs ? Timed(kind, data, durationMs, routine, -1) : null;
        lock (gate)
        {
            window.EventCount++;
            if (timed is { } value)
            {
                Keep(value);
            }
        }
        driverFilterCapture.AddInterrupt(eventTicks, generation,
            new(kind, routine, durationMs, data.ProcessorNumber, processId, data.TimeStamp.Ticks));
    }

    internal void OnNetwork(int processId, int bytes, System.Net.IPAddress? source, System.Net.IPAddress? destination, bool received,
        long? eventTicks = null)
    {
        var generation = ioBins.Generation;
        var remote = received ? source : destination;
        var address = remote is null ? "" : AddressText(remote);
        lock (gate)
        {
            window.EventCount++;
            if (!window.Network.TryGetValue(processId, out var totals))
            {
                totals = new NetworkBytes();
                window.Network[processId] = totals;
            }

            if (!window.Endpoints.TryGetValue((processId, address), out var endpoint))
            {
                endpoint = new NetworkBytes();
                window.Endpoints[(processId, address)] = endpoint;
            }

            if (received)
            {
                totals.Received += bytes;
                endpoint.Received += bytes;
            }
            else
            {
                totals.Sent += bytes;
                endpoint.Sent += bytes;
            }
        }
        if (eventTicks is { } time)
        {
            try { ioBins.AddNetwork(time, generation, processId, bytes, received, address); }
            catch (ArgumentOutOfRangeException) { ioBins.RejectInvalid(generation); }
            if (time >= 0) ioBins.Observe(time, generation);
        }
    }

    internal static string AddressText(System.Net.IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4().ToString() : address.ToString();

    private void OnDisk(DiskIOTraceData data, bool write)
    {
        var generation = ioBins.Generation;
        var durationMs = data.ElapsedTimeMSec;
        var eventEnd = EventTimestamp(data);
        var priority = data.Priority switch
        {
            Microsoft.Diagnostics.Tracing.Parsers.Kernel.IOPriority.Verylow => "Very low",
            Microsoft.Diagnostics.Tracing.Parsers.Kernel.IOPriority.Low => "Low",
            Microsoft.Diagnostics.Tracing.Parsers.Kernel.IOPriority.Normal => "Normal",
            Microsoft.Diagnostics.Tracing.Parsers.Kernel.IOPriority.High => "High",
            Microsoft.Diagnostics.Tracing.Parsers.Kernel.IOPriority.Critical => "Critical",
            _ => "",
        };
        eventHistory.AddIo(data.ThreadID, eventEnd - (long)(durationMs * TimeSpan.TicksPerMillisecond), eventEnd, false);
        TimedKernelEvent? timed = durationMs >= KeepDiskMs ? Timed(KernelEventKind.DiskIo, data, durationMs, 0, data.ProcessID) : null;
        lock (gate)
        {
            window.EventCount++;
            Accumulate(window.Disk, data.ProcessID, durationMs, data.TransferSize);
            if (write)
            {
                window.Disk[data.ProcessID].WriteBytes += data.TransferSize;
            }

            var key = (data.ProcessID, string.IsNullOrEmpty(data.FileName) ? "(unnamed)" : data.FileName,
                data.DiskNumber >= 0 ? (int?)data.DiskNumber : null);
            if (!window.Files.TryGetValue(key, out var file))
            {
                file = new FileIoStats();
                window.Files[key] = file;
            }

            file.Count++;
            file.TotalMs += durationMs;
            if (priority.Length != 0) file.Priority = priority;
            if (write)
            {
                file.WriteBytes += data.TransferSize;
            }
            else
            {
                file.ReadBytes += data.TransferSize;
            }
            if (timed is { } value)
            {
                Keep(value);
            }
        }
        try { ioBins.AddDisk(eventEnd, generation, data.ProcessID, data.TransferSize, durationMs, write,
            data.FileName, data.DiskNumber, priority); }
        catch (ArgumentOutOfRangeException) { ioBins.RejectInvalid(generation); }
        if (eventEnd >= 0) ioBins.Observe(eventEnd, generation);
    }

    private unsafe void OnUnhandledKernelEvent(TraceEvent data)
    {
        if (data.TaskGuid != MinifilterEvents.FileIoTask || (int)data.Opcode is < 96 or > 99)
        {
            return;
        }
        var generation = driverFilterCapture.FilterGeneration;
        if (generation != pendingFilterGeneration)
        {
            pendingFilterInits.Clear();
            pendingFilterGeneration = generation;
        }
        if ((int)data.Opcode == MinifilterEvents.PreOperationInit && data.ProcessID > 0 &&
            data.EventDataLength >= 24 && pendingFilterInits.Count >= MinifilterEvents.MaxPending)
            Volatile.Write(ref filterAttributionIncomplete, true);

#pragma warning disable CS0618 // Raw QPC is required: completions carry the callback's start as a raw QPC value.
        var completion = MinifilterEvents.Read((int)data.Opcode, data.ProcessID, data.TimeStampQPC, Stopwatch.Frequency,
            new ReadOnlySpan<byte>((void*)data.DataStart, data.EventDataLength), pendingFilterInits);
#pragma warning restore CS0618
        if (completion is not null)
        {
            lock (gate) window.EventCount++;
        }
        driverFilterCapture.AddFilter(EventTimestamp(data), generation,
            completion is { } value ? new FilterCompletion(value.Routine, value.DurationMs, value.ProcessId, value.PostOperation) : null);
    }

    private void OnHardFault(MemoryHardFaultTraceData data)
    {
        var generation = ioBins.Generation;
        var durationMs = data.ElapsedTimeMSec;
        var eventEnd = EventTimestamp(data);
        eventHistory.AddIo(data.ThreadID, eventEnd - (long)(durationMs * TimeSpan.TicksPerMillisecond), eventEnd, true);
        var timed = Timed(KernelEventKind.HardFault, data, durationMs, 0, data.ProcessID);
        lock (gate)
        {
            window.EventCount++;
            Accumulate(window.HardFaults, data.ProcessID, durationMs, data.ByteCount);
            Keep(timed);
        }
        try { ioBins.AddHardFault(eventEnd, generation, data.ProcessID, data.ByteCount, durationMs); }
        catch (ArgumentOutOfRangeException) { ioBins.RejectInvalid(generation); }
        if (eventEnd >= 0) ioBins.Observe(eventEnd, generation);
    }

    private void OnLaunch(DateTime time, int processId, int parentProcessId, string? name)
    {
        lock (gate)
        {
            if (window.Launches.Count < MaximumLaunchesPerWindow)
            {
                window.Launches.Add(new ProcessLaunchEvidence(time, processId, parentProcessId, name ?? ""));
            }
        }
    }

    private void OnGpuCreation(TraceEvent data)
    {
        var device = (int)data.ID == GpuDeviceStartEventId;
        if (!device && (int)data.ID != GpuContextStartEventId)
        {
            return;
        }

        var ticks = data.TimeStamp.Ticks;
        lock (gate)
        {
            window.EventCount++;
            var current = window.GpuCreations.TryGetValue(data.ProcessID, out var value) ? value : (ticks, 0, 0);
            window.GpuCreations[data.ProcessID] = (Math.Min(current.Item1, ticks),
                current.Item2 + (device ? 1 : 0), current.Item3 + (device ? 0 : 1));
        }
    }

    private void OnPresent(TraceEvent data)
    {
        if (data.ProviderGuid == DxgKrnlProvider)
        {
            OnGpuCreation(data);
            return;
        }

        if ((int)data.ID != PresentStartEventId || data.ProviderGuid != DxgiProvider)
        {
            return;
        }

        var ticks = data.TimeStamp.Ticks;
        var processId = data.ProcessID;
        var hasSwapChain = TryParsePresentSwapChainPointer(data.PayloadByName("pIDXGISwapChain"), out var swapChain);
        lock (gate)
        {
            window.EventCount++;
            if (!hasSwapChain)
            {
                return;
            }

            var selection = presentStreams.Observe(processId, swapChain, ticks);
            if (selection == PresentStreamDecision.Ignored)
            {
                return;
            }

            if (selection == PresentStreamDecision.Switched)
            {
                presentTimes.Remove(processId);
                window.Presents.Remove(processId);
            }

            window.Presents[processId] = window.Presents.GetValueOrDefault(processId) + 1;
            if (!presentTimes.TryGetValue(processId, out var times))
            {
                times = new();
                presentTimes[processId] = times;
            }
            times.Enqueue((ticks, EventTimestamp(data), data.ThreadID));
            while (times.Count > 0 && ticks - times.Peek().WallTicks > RetainTicks)
            {
                times.Dequeue();
            }
        }
    }

    internal static bool TryParsePresentSwapChainPointer(object? value, out ulong swapChain)
    {
        swapChain = value switch
        {
            ulong pointer => pointer,
            uint pointer => pointer,
            long pointer => unchecked((ulong)pointer),
            int pointer => unchecked((uint)pointer),
            UIntPtr pointer => pointer.ToUInt64(),
            IntPtr pointer => unchecked((ulong)pointer.ToInt64()),
            _ => 0,
        };
        return swapChain != 0 && value is ulong or uint or long or int or UIntPtr or IntPtr;
    }

    private void ResetPresentStream(int processId)
    {
        lock (gate)
        {
            presentStreams.Reset(processId);
            presentTimes.Remove(processId);
            window.Presents.Remove(processId);
        }
    }

    /// <summary>Drops present history for processes that stopped presenting; call periodically.</summary>
    public void Prune()
    {
        var cutoff = DateTime.Now.Ticks - RetainTicks;
        lock (gate)
        {
            foreach (var processId in presentTimes.Where(pair => pair.Value.Count == 0 || pair.Value.Last().WallTicks < cutoff).Select(pair => pair.Key).ToList())
            {
                presentTimes.Remove(processId);
            }

            while (timedEvents.Count > 0 && timedEvents.Peek().EndTicks < cutoff)
            {
                timedEvents.Dequeue();
            }
        }
    }

    public EventLogEvidence CaptureEventLog(IReadOnlyList<ProcessRow> processes,
        IReadOnlyDictionary<int, WindowResponse> responses, IReadOnlyList<HitchEvent> hitches, long eventsLost,
        IDictionary<long, (int ThreadId, long Start, long End)>? hitchWindows = null)
    {
        var now = EventClock.Now;
        var verified = new List<EventThreadIdentity>();
        foreach (var process in processes.Where(process => responses.ContainsKey(process.ProcessId)))
        {
            if (responses[process.ProcessId].UiProbe is not { } probe) continue;
            var identity = RollingEventHistory.Verify(RecordingEvidence.Identity(process), probe.ThreadId);
            if (identity is null) continue;
            verified.Add(identity);
            var response = responses[process.ProcessId];
            if (response.Available && response.StartTimestamp > 0 && response.EndTimestamp > response.StartTimestamp)
                pendingWindows.Enqueue(new(identity, ResponseWindowKind.UiMessage, response.StartTimestamp,
                    response.EndTimestamp, !response.Hung, probe));
        }
        var target = processes.FirstOrDefault(process => process.IsTarget);
        if (target is { CreateTime: > 0 })
        {
            int[] renderThreads;
            lock (gate)
                renderThreads = presentTimes.TryGetValue(target.ProcessId, out var presents)
                    ? presents.Where(item => item.WallTicks > DateTime.Now.Ticks - TimeSpan.TicksPerSecond * 3)
                        .Select(item => item.ThreadId).Distinct().Take(8).ToArray() : [];
            foreach (var id in renderThreads)
                if (RollingEventHistory.Verify(RecordingEvidence.Identity(target), id) is { } identity)
                    verified.Add(identity);
            foreach (var hitch in hitches.Where(hitch => hitch.ProcessId == target.ProcessId))
            {
                (long WallTicks, long EventTicks, int ThreadId) end;
                (long WallTicks, long EventTicks, int ThreadId) start;
                lock (gate)
                {
                    if (!presentTimes.TryGetValue(target.ProcessId, out var times)) continue;
                    end = times.FirstOrDefault(item => item.WallTicks == hitch.Time.Ticks);
                    // FrameAnalysis derives the exact gap from adjacent Present timestamps.
                    var startWall = hitch.Time.Ticks - (long)Math.Round(hitch.FrameMs * TimeSpan.TicksPerMillisecond);
                    start = times.FirstOrDefault(item => Math.Abs(item.WallTicks - startWall) <= 1);
                }
                var identity = verified.FirstOrDefault(item => item.ThreadId == end.ThreadId);
                if (identity is null || start.ThreadId != end.ThreadId || start.EventTicks <= 0 || end.EventTicks <= start.EventTicks ||
                    end.EventTicks - start.EventTicks > TimeSpan.TicksPerSecond * 60)
                    continue;
                pendingWindows.Enqueue(new(identity, ResponseWindowKind.PresentInterval, start.EventTicks, end.EventTicks, true, null));
                hitchWindows?.TryAdd(hitch.Time.Ticks, (end.ThreadId, start.EventTicks, end.EventTicks));
            }
        }
        var verifiedSources = new List<EventThreadIdentity>();
        if (target is { CreateTime: > 0 })
            foreach (var wake in eventHistory.RecentWakers(RecordingEvidence.Identity(target), now,
                pendingWindows.Where(window => window.Thread.Subject == RecordingEvidence.Identity(target))
                    .Select(window => (window.Thread.ThreadId, window.Start, window.End)).ToArray()))
            {
                var owner = processes.FirstOrDefault(process => process.ProcessId == wake.ProcessId && process.CreateTime > 0);
                if (owner is null) continue;
                var source = RollingEventHistory.Verify(RecordingEvidence.Identity(owner), wake.ThreadId);
                if (source is null || source.ThreadCreated > wake.EventFileTime) continue;
                verifiedSources.Add(source);
            }
        // Preserve the selected app's UI/Present roots before bounded wakers and other visible apps.
        var targetIdentity = target is { CreateTime: > 0 } ? RecordingEvidence.Identity(target) : null;
        eventHistory.Track(verified.Where(identity => identity.Subject == targetIdentity)
            .Concat(verifiedSources).Concat(verified.Where(identity => identity.Subject != targetIdentity)).ToArray(), now);
        while (pendingWindows.Count > 128) { pendingWindows.Dequeue(); omittedWindows++; }
        var ready = new List<PendingWindow>();
        var waiting = pendingWindows.Count;
        for (var index = 0; index < waiting; index++)
        {
            var request = pendingWindows.Dequeue();
            if (request.End <= now - TimeSpan.TicksPerSecond * 2) ready.Add(request);
            else pendingWindows.Enqueue(request);
        }
        // Retain the longest measured windows first, not whichever callback happened to arrive first.
        var selected = ready.OrderByDescending(item => item.End - item.Start).Take(EventLogEvidence.MaximumWindows).ToArray();
        omittedWindows += Math.Max(0, ready.Count - selected.Length);
        var intervalBudget = EventLogEvidence.MaximumIntervals;
        var wakeBudget = EventLogEvidence.MaximumWakeContexts;
        var wakeDependencyBudget = EventLogEvidence.MaximumWakeDependencies;
        var windows = new List<ResponseEventWindow>();
        foreach (var item in selected)
        {
            var captured = eventHistory.Capture(item.Thread, item.Kind, item.Start, item.End,
                item.Answered, item.UiProbe, eventsLost, intervalBudget, verifiedSources, wakeBudget, wakeDependencyBudget);
            intervalBudget -= captured.Scheduler.Count + (captured.WakeDependencies?.Sum(dependency => dependency.Scheduler.Count) ?? 0);
            wakeBudget -= captured.Scheduler.Count(interval => interval.Wake is not null);
            wakeDependencyBudget -= captured.WakeDependencies?.Count ?? 0;
            windows.Add(captured);
        }
        var result = new EventLogEvidence(eventsLost, eventHistory.Dropped, omittedWindows, windows);
        omittedWindows = 0;
        return result;
    }

    private static TimedKernelEvent Timed(KernelEventKind kind, TraceEvent data, double durationMs, ulong routine, int processId)
    {
        var end = data.TimeStamp.Ticks;
        return new TimedKernelEvent(kind, end - (long)(durationMs * TimeSpan.TicksPerMillisecond), end, durationMs, routine, processId, data.ProcessorNumber);
    }

    private static long EventTimestamp(TraceEvent data)
    {
        // Absolute QPC aligns kernel/DXGI sessions with the WM_NULL probe without wall-clock conversion.
#pragma warning disable CS0618
        return EventClock.FromCounter(data.TimeStampQPC);
#pragma warning restore CS0618
    }

    private void Keep(TimedKernelEvent value)
    {
        timedEvents.Enqueue(value);
        while (timedEvents.Count > 200_000 || (timedEvents.Count > 0 && value.EndTicks - timedEvents.Peek().EndTicks > RetainTicks))
        {
            timedEvents.Dequeue();
        }
    }

    private static void Accumulate(Dictionary<int, IoStats> map, int processId, double durationMs, long bytes)
    {
        if (!map.TryGetValue(processId, out var stats))
        {
            stats = new IoStats();
            map[processId] = stats;
        }

        stats.Count++;
        stats.TotalMs += durationMs;
        stats.LongestMs = Math.Max(stats.LongestMs, durationMs);
        stats.Bytes += bytes;
    }

    public void Dispose()
    {
        Running = false;
        filterTracing = false;
        kernelSession?.Dispose();
        presentSession?.Dispose();
        try { filterSession?.Stop(); }
        catch (System.ComponentModel.Win32Exception exception)
        {
            filterError = exception.Message;
            Trace.WriteLine($"Minifilter trace cleanup failed: {exception}");
        }
        kernelThread?.Join(2000);
        presentThread?.Join(2000);
        filterThread?.Join(2000);
        try { filterSession?.Dispose(); }
        catch (System.ComponentModel.Win32Exception exception) { Trace.WriteLine($"Minifilter trace cleanup failed: {exception}"); }
        kernelSession = null;
        presentSession = null;
        filterSession = null;
    }
}
