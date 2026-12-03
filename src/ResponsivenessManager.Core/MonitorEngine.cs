using System.Diagnostics;
using ResponsivenessManager.Core.Analysis;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Recording;
using ResponsivenessManager.Core.ResourceMonitor;

namespace ResponsivenessManager.Core;

/// <summary>
/// Owns the live collectors and produces <see cref="MonitorSnapshot"/> values on a dedicated thread.
/// The target is the pinned process, otherwise the last foreground app that is not this one.
/// </summary>
public sealed class MonitorEngine : IDisposable
{
    // ETW delivers events up to ~1 s late; frames are only analysed once their kernel events have arrived.
    private static readonly long AnalysisLagTicks = TimeSpan.FromSeconds(2).Ticks;
    private static readonly TimeSpan RecentHitchWindow = TimeSpan.FromSeconds(10);

    private readonly int selfProcessId = Environment.ProcessId;
    private readonly SystemTelemetryCollector systemTelemetry = new();
    private readonly InterruptVerdictWindow interruptVerdictWindow = new();
    private readonly VerdictBaseline uiVerdictBaseline = new();
    private readonly VerdictBaseline targetWaitVerdictBaseline = new();
    private readonly VerdictBaseline systemWaitVerdictBaseline = new();
    private readonly VerdictBaseline latencyVerdictBaseline = new();
    private (int ProcessId, long CreateTime) verdictBaselineTarget;
    private (int ProcessId, long CreateTime, ulong SwapChain, string? Source) latencyBaselineIdentity;
    private SystemTelemetryPublisher? telemetryPublisher;
    private string? telemetryExportError;
    private readonly GatewayPingCollector gatewayPing = new();
    private readonly HardwareErrorCollector hardwareErrors = new();
    private readonly GpuDriverEventCollector gpuDriverEvents = new();
    private readonly SystemEventLogCollector systemEvents = new();
    private readonly Hardware.NvmlGpuMonitor nvml = new();
    private readonly CpuGapProbe gapProbe = new();
    private readonly CpuGapTracker gapTracker = new();
    private DateTime lastGpuChangeCheck;
    private readonly KernelTraceCollector kernel = new();
    private readonly ProcessSampler sampler = new();
    private readonly GpuProcessCounters gpu = new();
    private readonly DriverResolver drivers = new();
    private readonly DelayedDriverFilterRollup driverFilterRollup = new();
    private readonly DefenderDriverInventory defenderDrivers = new();
    // Filter rows span 10 s, so their busiest process may already have exited; keep names of recently seen PIDs.
    private readonly Dictionary<int, (string Name, long SeenTicks)> recentProcessNames = [];
    private static readonly long RecentProcessNameTicks = TimeSpan.FromSeconds(15).Ticks;
    private readonly LatencyObservationTracker latencyObservations = new();
    private readonly ResourceMonitor.RollingActivity<(int, string, int?)> fileActivity = new(TimeSpan.FromMinutes(1));
    private Dictionary<int, string> fileDiskIdentities = [];
    private readonly ResourceMonitor.RollingActivity<(int, string)> endpointActivity = new(TimeSpan.FromMinutes(1));
    private readonly Dictionary<int, (long CreateTime, long FirstSeen, long LastSeen)> ioProcessIdentities = [];
    private KernelIoSnapshot? latestIoSnapshot;
    private long? lastIoActivityEnd;
    private long? lastIoActivityGeneration;
    private bool ioContinuityBroken = true;
    private readonly Queue<SecondContext> contexts = new();
    private readonly Dictionary<(int ProcessId, long CreateTime), Queue<(long Ticks, double CpuTicks)>> cpuHistory = [];
    private readonly List<HitchEvent> recentHitches = [];
    private (int ProcessId, long CreateTime) hitchTarget;
    private readonly Lock workerExitGate = new();
    private bool workerExited, disposeOnWorkerExit;
    private readonly CancellationTokenSource cancellation = new();
    private readonly object recorderGate = new();
    private Thread? thread;
    private int lastForegroundProcessId;
    private int analysedTargetProcessId;
    private long analysedTargetCreateTime;
    private ulong? analysedTargetSwapChain;
    private long analysedThroughTicks;
    private const long PendingHitchMilliseconds = 2000;
    private readonly List<(HitchEvent Hitch, (int ThreadId, long Start, long End)? Key, long Started)> pendingHitches = [];
    private readonly List<UnscorableSpan> unscorableSpans = [];
    private long previousFrameCheckTicks;
    private long previousSampleTimestamp;
    private long previousDiagnosticGeneration = DiagnosticActivity.Generation;
    private readonly object cpuApplicationGate = new();
    private ProcessIdentity? cpuApplicationTarget;
    private string? cpuApplicationError;
    private int cpuMeasurement = (int)CpuMeasurement.Utility;
    private int sampleIntervalMilliseconds = 1000;
    private ResourceMonitor.CpuSchedulerFrame? cpuSchedulerFrame;
    private string? cpuSchedulerError, cpuSchedulerHealthError;

    /// <summary>App-wide CPU measurement; set from the UI thread, applied on the next tick.</summary>
    public CpuMeasurement CpuMeasurement
    {
        get => (CpuMeasurement)Volatile.Read(ref cpuMeasurement);
        set => Volatile.Write(ref cpuMeasurement, (int)value);
    }

    public int SampleIntervalMilliseconds
    {
        get => Volatile.Read(ref sampleIntervalMilliseconds);
        set
        {
            if (value is not (250 or 500 or 1000 or 2000))
                throw new ArgumentOutOfRangeException(nameof(value));
            Volatile.Write(ref sampleIntervalMilliseconds, value);
        }
    }

    public ProcessIdentity? CpuApplicationTarget
    {
        get { lock (cpuApplicationGate) return cpuApplicationTarget; }
        set
        {
            lock (cpuApplicationGate)
            {
                if (cpuApplicationTarget == value) return;
                cpuApplicationTarget = value;
                cpuApplicationError = null;
                kernel.CpuApplication = null;
            }
        }
    }

    public event Action<MonitorSnapshot>? SnapshotReady;
    public event Action<string>? RecordingFailed;

    public SessionRecorder Recorder { get; } = new();

    /// <summary>Last ~2 minutes of VSync/flip/Present events, saved beside stall traces.</summary>

    private readonly TargetSelection targetSelection = new();

    /// <summary>Set from the UI thread, read and cleared by the sampling tick.</summary>
    public int? PinnedProcessId
    {
        get => targetSelection.Capture().ProcessId;
        set => SetPinnedProcess(value);
    }

    public long SetPinnedProcess(int? processId) => targetSelection.Set(processId).Version;
    /// <summary>Excludes companion diagnostic work and its settling window from baselines and comparisons.</summary>
    public static IDisposable BeginDiagnosticActivity() => DiagnosticActivity.Enter();

    public void Start()
    {
        try { telemetryPublisher = new(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            telemetryExportError = exception.Message;
            Trace.WriteLine($"Overlay telemetry export unavailable: {exception}");
        }
        drivers.Reload();
        kernel.Start();
        hardwareErrors.Start();
        gpuDriverEvents.Start();
        systemEvents.Start();
        nvml.Start();
        gatewayPing.Start();
        thread = new Thread(Run) { IsBackground = true, Name = "MonitorEngine" };
        thread.Start();
    }

    public string StartRecording(string? target)
    {
        lock (recorderGate)
        {
            return Recorder.Start(target);
        }
    }

    public Task RescanSystemEventsAsync() => systemEvents.RescanAsync();

    public void StopRecording()
    {
        lock (recorderGate)
        {
            Recorder.Stop();
        }
    }

    private void Run()
    {
        try
        {
            RunTicks();
        }
        finally
        {
            lock (workerExitGate)
            {
                workerExited = true;
                if (disposeOnWorkerExit) DisposeWorkerResources();
            }
        }
    }

    private void RunTicks()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(SampleIntervalMilliseconds));
        try
        {
            previousSampleTimestamp = Environment.TickCount64;
            sampler.Sample();
            // Primes the PDH baseline so the first real tick measures a full interval.
            systemTelemetry.Sample();
            interruptVerdictWindow.Observe(systemTelemetry.Cpu);
            kernel.Drain();
        }
        catch (Exception exception)
        {
            // The first tick re-primes the baseline; a failed bootstrap must not kill the worker.
            Trace.WriteLine($"MonitorEngine bootstrap sample failed: {exception}");
        }

        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                if (!WaitForNextSample(timer, SampleIntervalMilliseconds, cancellation.Token).AsTask().GetAwaiter().GetResult())
                {
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                var snapshot = Tick();
                telemetryPublisher?.Publish(snapshot);
                string? recordingError = null;
                lock (recorderGate)
                {
                    try
                    {
                        Recorder.Write(snapshot);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        Trace.WriteLine($"Recording stopped after write failure: {exception}");
                        recordingError = exception.Message;
                        try { Recorder.Stop(); }
                        catch (IOException closeError)
                        {
                            Trace.WriteLine($"Recording close also failed: {closeError}");
                            recordingError += $" Close failed: {closeError.Message}";
                        }
                    }
                }
                if (recordingError is not null) RecordingFailed?.Invoke(recordingError);
                SnapshotReady?.Invoke(snapshot);
            }
            catch (Exception exception)
            {
                Trace.WriteLine($"MonitorEngine tick failed: {exception}");
            }
        }
    }

    internal static ValueTask<bool> WaitForNextSample(PeriodicTimer timer, int milliseconds, CancellationToken cancellationToken)
    {
        var interval = TimeSpan.FromMilliseconds(milliseconds);
        if (timer.Period != interval) timer.Period = interval;
        return timer.WaitForNextTickAsync(cancellationToken);
    }

    private MonitorSnapshot Tick()
    {
        var targetRequest = targetSelection.Capture();
        var diagnosticTimestamp = Stopwatch.GetTimestamp();
        var gatewaySample = gatewayPing.Latest;
        var now = DateTime.Now;
        var timestamp = Environment.TickCount64;
        var sampleSeconds = previousSampleTimestamp == 0 ? 0 : (timestamp - previousSampleTimestamp) / 1000.0;
        previousSampleTimestamp = timestamp;
        // Sampled back to back so the utility factor covers the same interval as the process deltas.
        var samples = sampler.Sample();
        var measurement = CpuMeasurement;
        var system = systemTelemetry.Sample(measurement, CpuSchedulerFrame(measurement));
        var cpuCounters = systemTelemetry.Cpu;
        var verdictInterrupt = interruptVerdictWindow.Observe(cpuCounters);
        RememberUtilityScales(cpuCounters);
        var machineBusy = sampler.BusyPercent ?? cpuCounters?.BusyPercent;
        // Time and ETW keep process rows in busy time; Utility and Capacity rescale them to the clock-scaled headline.
        if (measurement == CpuMeasurement.Utility)
            samples = ToUtility(samples, ProcessUtilityScale(cpuCounters?.UtilityPercent, sampler.BusyPercent, cpuCounters?.UtilityScale));
        else if (measurement == CpuMeasurement.Capacity)
            samples = ToUtility(samples, cpuCounters?.UtilityScale);
        var applicationError = PrepareCpuApplication(samples, sampler.ThreadOwners);
        var foreground = WindowResponsivenessProbe.ForegroundProcessId();
        if (foreground != 0 && foreground != selfProcessId)
        {
            lastForegroundProcessId = foreground;
        }

        var byId = samples.ToDictionary(sample => sample.ProcessId);
        var pinnedId = targetRequest.ProcessId;
        if (pinnedId is { } pinned && !byId.ContainsKey(pinned))
        {
            targetRequest = targetSelection.ClearExited(targetRequest);
            // Even when superseded, this tick must not analyze a missing pinned process.
            pinnedId = null;
        }

        var targetId = pinnedId ?? lastForegroundProcessId;
        var targetSample = byId.GetValueOrDefault(targetId);
        var responses = WindowResponsivenessProbe.Probe(selfProcessId);
        var window = kernel.Drain();
        var kernelAvailable = kernel.Running && window.TraceStatusAvailable;
        var health = window.TraceHealth;
        cpuSchedulerHealthError = health is not { KernelConsumerAlive: true, Kernel.Error: null } ? "kernel trace health unavailable." :
            health.NewKernelEventsLost is > 0 ? "scheduler events were lost." :
            health.LastSchedulerEventAgeMilliseconds is null or > 3500 ? "scheduler events are stale." : null;
        var application = kernel.CpuApplication?.Snapshot(EventClock.Now,
            applicationError ?? (!kernel.Running ? kernel.Error ?? "App overlay requires administrator kernel tracing." :
            health is not { KernelConsumerAlive: true, Kernel.Error: null } ? "App overlay: kernel trace health unavailable." :
            health.NewKernelEventsLost is > 0 ? "App overlay gap: scheduler events were lost." :
            health.LastSchedulerEventAgeMilliseconds is null or > 3500 ? "App overlay: scheduler events are stale." : null),
            Environment.TickCount64) is { } frame ? ToUtility(frame, UtilityScalesAt(frame.Milliseconds)) :
            (applicationError is not null && CpuApplicationTarget is { } failedTarget
                ? new ResourceMonitor.CpuApplicationFrame(failedTarget, Environment.TickCount64, 0,
                    new Dictionary<Hardware.CpuLogicalProcessorId, double?>(), applicationError) : null);
        kernel.Prune();
        var activityTimestamp = EventClock.Now;
        var ioIdentityChanged = false;
        // PID alone is not a process identity. Require the current identity to have been
        // observed before the delayed second began; don't attach old PID traffic to a new process.
        foreach (var sample in samples)
        {
            if (sample.CreateTime <= 0) continue;
            if (!ioProcessIdentities.TryGetValue(sample.ProcessId, out var identity) || identity.CreateTime != sample.CreateTime)
            {
                if (identity.CreateTime != 0)
                {
                    fileActivity.Clear();
                    endpointActivity.Clear();
                    ioIdentityChanged = true;
                }
                ioProcessIdentities[sample.ProcessId] = (sample.CreateTime, activityTimestamp, activityTimestamp);
            }
            else ioProcessIdentities[sample.ProcessId] = (identity.CreateTime, identity.FirstSeen, activityTimestamp);
        }
        foreach (var id in ioProcessIdentities.Where(pair => activityTimestamp - pair.Value.LastSeen >= TimeSpan.TicksPerMinute)
                     .Select(pair => pair.Key).ToArray())
            ioProcessIdentities.Remove(id);
        bool KnownAt(int id, long start) => byId.TryGetValue(id, out var sample) && sample.CreateTime > 0 &&
            ioProcessIdentities.TryGetValue(id, out var identity) &&
            identity.CreateTime == sample.CreateTime && identity.FirstSeen <= start;
        var fileDisks = systemTelemetry.Hardware.Storage.Disks.ToDictionary(disk => disk.Number, disk => disk.Key);
        if (fileDiskIdentities.Any(pair => !fileDisks.TryGetValue(pair.Key, out var identity) || identity != pair.Value))
            fileActivity.Clear();
        fileDiskIdentities = fileDisks;
        var newIoSnapshots = kernelAvailable && window.IoDeliveryIssue is null
            ? window.IoSnapshots.Where(item => lastIoActivityEnd is null || item.EndTicks > lastIoActivityEnd.Value)
                .OrderBy(item => item.EndTicks).DistinctBy(item => item.EndTicks).ToArray()
            : [];
        var ioDiscontinuity = HasIoDiscontinuity(newIoSnapshots,
            ioContinuityBroken ? null : lastIoActivityEnd, ioContinuityBroken ? null : lastIoActivityGeneration);
        var ioInvalid = !kernelAvailable || window.IoDeliveryIssue is not null || ioIdentityChanged || ioDiscontinuity;
        if (ioInvalid)
        {
            fileActivity.Clear();
            endpointActivity.Clear();
            ioContinuityBroken = true;
        }
        else if (newIoSnapshots.Length != 0)
        {
            AddIoActivity(fileActivity, endpointActivity, newIoSnapshots, KnownAt);
            ioContinuityBroken = false;
        }
        // Even a discarded batch must not be replayed as new on a later refresh.
        if (newIoSnapshots.Length != 0)
        {
            lastIoActivityEnd = newIoSnapshots[^1].EndTicks;
            lastIoActivityGeneration = newIoSnapshots[^1].Generation;
        }
        // Don't present an overdue backlog as a current observation.
        latestIoSnapshot = SelectIoSnapshot(latestIoSnapshot, newIoSnapshots, activityTimestamp, ioInvalid);
        if (latestIoSnapshot is null)
        {
            // A stalled watermark must not leave the minute-long rolling rows looking live.
            ClearIoActivityWhenUnavailable(fileActivity, endpointActivity, latestIoSnapshot);
            ioContinuityBroken = true;
        }
        var ioSnapshot = latestIoSnapshot;
        var ioWindow = ioSnapshot?.Window;
        var selectedPeer = ioSnapshot is not null && KnownAt(targetId, ioSnapshot.StartTicks)
            ? ioWindow!.Endpoints.Where(pair => pair.Key.Item1 == targetId)
                .OrderByDescending(pair => (double)pair.Value.Sent + pair.Value.Received).FirstOrDefault()
            : default;
        var peerObserved = selectedPeer.Key.Item2 is not null;
        system = system with
        {
            NetworkFlowAvailable = peerObserved,
            NetworkFlowProcessId = targetId > 0 ? (uint)targetId : 0,
            NetworkFlowPeer = selectedPeer.Key.Item2,
            NetworkFlowReceiveMbps = peerObserved ? selectedPeer.Value.Received / 125000d : 0,
            NetworkFlowTransmitMbps = peerObserved ? selectedPeer.Value.Sent / 125000d : 0,
            NetworkFlowWindowSeconds = ioSnapshot is not null ? 1 : null,
            NetworkFlowLostEvents = (ulong)Math.Max(0, window.EventsLost),
            NetworkFlowTraceLoss = window.NetworkFlowTraceLoss,
            NetworkFlowStatus = !kernelAvailable ? kernel.Error ?? "Native kernel network tracing unavailable."
                : window.IoDeliveryIssue is { } issue ? issue
                : ioDiscontinuity ? "Kernel I/O event-time delivery incomplete; rolling activity reset."
                : peerObserved ? "Native ETW: busiest remote endpoint in a delayed one-second window."
                : latestIoSnapshot is null && lastIoActivityEnd is not null
                    ? "Kernel I/O event-time window is stale or unavailable; rolling activity reset."
                : "Waiting for a healthy delayed foreground-app network window.",
            PeerRttStatus = "Selected-peer RTT is not measured by the interface or kernel byte counters.",
        };

        driverFilterRollup.Update(activityTimestamp, kernel.Running && window.DriverDeliveryIssue is null,
            window.DriverSeconds, kernel.Running && window.FilterTracing && window.FilterDeliveryIssue is null,
            window.FilterSeconds, drivers.Resolve);
        var driverRows = driverFilterRollup.DriverRows;
        IReadOnlyList<Recording.InterruptDriverEvidence> interruptDrivers = driverRows.Count > 0
            ? driverFilterRollup.LastSecond.Select(driver => driver.InterruptedProcessId is > 0 and var id &&
                driverFilterRollup.DriverEnd is long end && KnownAt(id, end - TimeSpan.TicksPerSecond)
                ? driver with { InterruptedProcess = id == 4 ? "System" : byId.GetValueOrDefault(id)?.Name } : driver).ToArray()
            : [];
        RememberProcessNames(samples.Select(sample => (sample.ProcessId, sample.Name))
            .Concat(window.Launches.Select(launch => (launch.ProcessId, launch.Name))), now.Ticks);
        var filterRows = driverFilterRollup.FilterEnd is not null
            ? driverFilterRollup.FilterRows
                .Select(row => row with
                {
                    LongestProcess = row.LongestProcessId > 0 && driverFilterRollup.FilterEnd is long end &&
                        KnownAt(row.LongestProcessId, end - 10 * TimeSpan.TicksPerSecond)
                        ? RecentProcessName(row.LongestProcessId) : null,
                })
                .ToArray()
            : [];
        var machineCpu = system.CpuLoadAvailable ? system.CpuLoadPercent : samples.Sum(sample => sample.CpuPercent);
        // Saturation and contention are scheduler-time questions; boost or throttling must not move them.
        var diagnosticCpu = machineBusy ?? samples.Sum(sample => sample.BusyCpuPercent ?? sample.CpuPercent);
        var coreInterrupt = driverFilterRollup.CorePercent(ProcessSampler.ActiveProcessorCount);
        var topOther = samples.Where(sample => sample.ProcessId != targetId && sample.ProcessId != 4).MaxBy(sample => sample.BusyCpuPercent ?? sample.CpuPercent);
        var gpuUsage = gpu.Sample();
        var targetGpuIndex = NvmlIndex(gpuUsage.GetValueOrDefault(targetId).AdapterLuid);
        var readyWaitFrame = kernelAvailable && window.ReadyWaitAvailable
            ? new ReadyWaitFrame(window.MachineReadyWait, window.ReadyWait, window.ReadyWaitEndTicks) : null;

        contexts.Enqueue(new SecondContext(
            now.Ticks,
            targetSample?.BusiestThreadPercent ?? 0,
            diagnosticCpu,
            topOther?.Name,
            topOther?.BusyCpuPercent ?? topOther?.CpuPercent ?? 0,
            system is { WakeLatencyAvailable: true } ? system.WakeLatencyMs : null,
            system is { HasFreshFrameTiming: true } && system.FrameProcessId == targetId && system.Bound == "GPU")
        {
            GpuAdapterIndex = targetGpuIndex,
            GpuLimiters = nvml.Available && FindTargetGpu(targetGpuIndex) is { Throttled: true } gpuNow ? gpuNow.Reasons : null,
            // Delayed wait windows cannot be attributed to the current frame context.
            TargetProcessId = targetId,
        });
        while (contexts.Count > 1 && now.Ticks - contexts.Peek().Ticks > TimeSpan.FromSeconds(20).Ticks)
        {
            contexts.Dequeue();
        }

        RecordUnscorable(targetId, health, now.Ticks);
        ResetHitchesOnTargetChange(ref hitchTarget, (targetSample?.ProcessId ?? 0, targetSample?.CreateTime ?? 0), recentHitches);
        var (frames, newHitches, newUnconfirmed) = AnalyseFrames(targetId, targetSample?.Name, targetSample?.CreateTime ?? 0, now.Ticks, targetGpuIndex);
        recentHitches.AddRange(newHitches);
        recentHitches.RemoveAll(hitch => now - hitch.Time > RecentHitchWindow);

        var presentRates = kernel.PresentRates(now.Ticks);
        var cpuWait = readyWaitFrame is { } readyFrame
            ? CpuWaitSummary.From(readyFrame.Machine, readyFrame.Processes, 1,
                id => id == 4 ? "System" : byId.GetValueOrDefault(id)?.Name)
            : null;
        var rows = new List<ProcessRow>(samples.Count);
        var seen = new HashSet<(int, long)>();
        foreach (var sample in samples)
        {
            responses.TryGetValue(sample.ProcessId, out var response);
            var ioAvailable = ioSnapshot is not null && KnownAt(sample.ProcessId, ioSnapshot.StartTicks);
            var disk = ioAvailable ? ioWindow!.Disk.GetValueOrDefault(sample.ProcessId) : null;
            var faults = ioAvailable ? ioWindow!.HardFaults.GetValueOrDefault(sample.ProcessId) : null;
            var network = ioAvailable ? ioWindow!.Network.GetValueOrDefault(sample.ProcessId) : null;
            var readyWait = readyWaitFrame?.Processes.GetValueOrDefault(sample.ProcessId);
            var gpuSample = gpuUsage.GetValueOrDefault(sample.ProcessId);
            var diskWriteBytes = disk?.WriteBytes ?? 0;
            rows.Add(new ProcessRow(
                sample.ProcessId,
                sample.Name,
                sample.CpuPercent,
                sample.BusiestThreadPercent,
                response is { Available: true, Hung: false } ? response.ResponseMs : null,
                response?.Hung ?? false,
                presentRates.GetValueOrDefault(sample.ProcessId),
                sample.HardFaultsPerSecond,
                faults?.TotalMs,
                disk is { Count: >= 3 } ? disk.AverageMs : null,
                (disk?.Bytes ?? 0) / 1_048_576.0,
                sample.WorkingSetBytes,
                sample.ProcessId == targetId,
                sample.ThreadCount,
                sample.ContextSwitchesPerSecond,
                sample.HandleCount,
                sample.PrivateBytes,
                ((disk?.Bytes ?? 0) - diskWriteBytes) / 1_048_576.0,
                diskWriteBytes / 1_048_576.0,
                (network?.Received ?? 0) * 8 / 1_000_000.0,
                (network?.Sent ?? 0) * 8 / 1_000_000.0,
                Math.Min(100, gpuSample.EnginePercent),
                gpuSample.Engine is { } engine && gpu.AdapterSamples.FirstOrDefault(adapter => adapter.Adapter.Luid == gpuSample.AdapterLuid) is { } activeAdapter
                    ? $"{activeAdapter.Adapter.Name}: {engine}" : gpuSample.Engine,
                gpuSample.DedicatedBytes,
                sample.BusiestThreadId,
                sample.CreateTime)
            {
                UiProbe = response?.UiProbe,
                UserCpuPercent = sample.UserCpuPercent,
                KernelCpuPercent = sample.KernelCpuPercent,
                BusyCpuPercent = sample.BusyCpuPercent,
                KernelSampleSeconds = ioAvailable ? 1 : null,
                KernelCountersAvailable = ioAvailable,
                GpuAvailable = gpuSample.EngineAvailable,
                GpuMemoryAvailable = gpuSample.DedicatedMemoryAvailable,
                GpuAdapterIndex = NvmlIndex(gpuSample.AdapterLuid),
                GpuAdapterLuid = gpuSample.AdapterLuid,
                GpuAdapterEnginePeaks = gpuSample.AdapterEnginePeaks,
                GpuMemoryAllocations = gpuSample.MemoryAllocations ?? [],
                PrivateWorkingSetBytes = sample.PrivateWorkingSetBytes,
                ParentProcessId = sample.ParentProcessId,
                SessionId = sample.SessionId,
                Suspended = sample.Suspended,
                CpuTime = sample.CpuTime,
                CpuMinuteAverage = MinuteAverage(sample, now.Ticks, seen),
                Identity = sample.Identity,
                CpuWaitP99Ms = readyWait?.PercentileMs(99),
                CpuWaitLongestMs = readyWait is { Count: > 0 } ? readyWait.LongestMs : null,
            });
        }

        foreach (var stale in cpuHistory.Keys.Where(key => !seen.Contains(key)).ToArray())
        {
            cpuHistory.Remove(stale);
        }

        TargetSummary? target = null;
        if (targetSample is not null)
        {
            var overlayMatches = system.FrameProcessId == targetId;
            var freshLatency = overlayMatches && latencyObservations.Observe(system);
            target = new TargetSummary(
                targetId,
                targetSample.Name,
                pinnedId.HasValue,
                frames,
                freshLatency ? system.LatencyMs : null,
                freshLatency ? system.LatencySource : null,
                overlayMatches && system.HasFreshFrameTiming && !string.IsNullOrEmpty(system.Bound) ? system.Bound : null)
            { PresentSwapChain = kernel.PresentSwapChain(targetId) };
        }

        var targetRow = rows.FirstOrDefault(row => row.IsTarget);
        var baselineTarget = (targetRow?.ProcessId ?? 0, targetRow?.CreateTime ?? 0);
        if (baselineTarget != verdictBaselineTarget)
        {
            uiVerdictBaseline.Clear();
            targetWaitVerdictBaseline.Clear();
            verdictBaselineTarget = baselineTarget;
        }
        var targetResponse = responses.GetValueOrDefault(targetId);
        var uiBaseline = targetRow is { CreateTime: > 0 } && targetResponse is { Available: true, Hung: false, EndTimestamp: > 0 }
            ? uiVerdictBaseline.Observe(targetResponse.EndTimestamp / TimeSpan.TicksPerMillisecond, targetResponse.ResponseMs)
            : uiVerdictBaseline.Observe(0, null);
        var waitEnd = readyWaitFrame?.EndTicks ?? 0;
        var machineWaitBaseline = systemWaitVerdictBaseline.Observe(waitEnd / TimeSpan.TicksPerMillisecond, cpuWait?.P99Ms);
        var targetWait = readyWaitFrame?.Processes.GetValueOrDefault(targetId);
        var targetWaitBaseline = targetRow is { CreateTime: > 0 } && waitEnd > 0 &&
            KnownAt(targetId, waitEnd - TimeSpan.TicksPerSecond) && targetWait is { Count: >= CpuWaitSummary.MinimumWaitsToRank }
            ? targetWaitVerdictBaseline.Observe(waitEnd / TimeSpan.TicksPerMillisecond, targetWait.PercentileMs(99))
            : targetWaitVerdictBaseline.Observe(0, null);
        var latencyIdentity = (targetRow?.ProcessId ?? 0, targetRow?.CreateTime ?? 0, system.FrameSwapChain, system.LatencySource);
        if (latencyIdentity != latencyBaselineIdentity)
        {
            latencyVerdictBaseline.Clear();
            latencyBaselineIdentity = latencyIdentity;
        }
        double? latencyBaseline = null;
        if (targetRow is { CreateTime: > 0 } && target?.LatencyMs is { } latency &&
            !string.IsNullOrEmpty(system.LatencySource) && system.LatencyCaptureQpc is > 0 and <= long.MaxValue)
        {
            var latencyTime = EventClock.FromCounter((long)system.LatencyCaptureQpc);
            if (latencyTime > 0 && latencyTime <= EventClock.Now)
                latencyBaseline = latencyVerdictBaseline.Observe(latencyTime / TimeSpan.TicksPerMillisecond, latency);
            else latencyVerdictBaseline.Clear();
        }
        else if (targetRow is not { CreateTime: > 0 } || !system.HasFreshLatency ||
                 system.FrameProcessId != targetId || string.IsNullOrEmpty(system.LatencySource) || system.LatencyCaptureQpc == 0)
            latencyVerdictBaseline.Clear();
        var lastPresent = target is not null ? kernel.PresentTimes(target.ProcessId).LastOrDefault() : 0;
        system = system with
        {
            FrameProcessId = target is not null ? (uint)target.ProcessId : 0,
            FrameSwapChain = target?.PresentSwapChain ?? 0,
            FramePacingSource = "DXGI Present calls",
            FrameSampleAgeMs = lastPresent > 0 && lastPresent <= now.Ticks
                ? (now.Ticks - lastPresent) / (double)TimeSpan.TicksPerMillisecond : double.MaxValue,
        };
        var hardwareErrorSummary = hardwareErrors.Snapshot();
        var systemEventSummary = systemEvents.Snapshot();
        var topOtherRow = topOther is null ? null : rows.First(row => row.ProcessId == topOther.ProcessId);
        // ETW drain windows group arrivals, not event time; use the interval-based Windows counters instead.
        var verdictSystem = system with
        {
            MaxCoreDpcIsrAvailable = verdictInterrupt.HasValue,
            MaxCoreDpcIsrPercent = verdictInterrupt ?? 0,
        };
        var verdict = VerdictEngine.Evaluate(new VerdictInput(target, targetRow, verdictSystem, diagnosticCpu, topOtherRow, driverRows, recentHitches)
        {
            HardwareErrors = hardwareErrorSummary,
            SystemEvents = systemEventSummary,
            InterruptWindowSeconds = verdictInterrupt.HasValue ? 5 : null,
            UiResponseBaselineMs = uiBaseline,
            TargetCpuWaitBaselineMs = targetWaitBaseline,
            SystemCpuWaitBaselineMs = machineWaitBaseline,
            LatencyBaselineMs = latencyBaseline,
            GpuStates = nvml.Available ? nvml.Latest : [],
            GpuAdapters = gpu.AdapterSamples,
            CpuWait = cpuWait,
        });
        var self = byId.GetValueOrDefault(selfProcessId);
        var hitchWindows = new Dictionary<long, (int ThreadId, long Start, long End)>();
        var eventLog = kernelAvailable ? kernel.CaptureEventLog(rows, responses, newHitches, window.EventsLost, hitchWindows) : null;
        var publishedHitches = FinalizeHitches(newHitches, hitchWindows, eventLog, window.NewEventsLost != 0);

        var snapshot = new MonitorSnapshot(
            now,
            target,
            system,
            machineCpu,
            rows,
            driverRows,
            publishedHitches,
            recentHitches.Count,
            verdict,
            new CollectorStatus(
                telemetryPublisher?.Connected == true,
                kernelAvailable,
                kernel.Error ?? (kernel.Running && !window.TraceStatusAvailable ? "ETW consumer or loss counters unavailable." : null),
                window.ElapsedSeconds > 0 ? window.EventCount / window.ElapsedSeconds : 0,
                window.EventsLost,
                self is null ? 0 : CpuProcessUsage.Family(new(self.ProcessId, self.CreateTime, self.Name), samples).Sum(process => process.CpuPercent),
                drivers.ModuleCount)
            { TraceHealth = window.TraceHealth, SystemTelemetryAvailable = true, TelemetryExportError = telemetryExportError ?? telemetryPublisher?.Error, NewEventsLost = window.NewEventsLost },
            foreground,
            timestamp,
            sampleSeconds)
        {
            TargetRequestVersion = targetRequest.Version,
            CpuCounters = systemTelemetry.Cpu,
            MachineBusyPercent = machineBusy,
            CpuUtility = measurement == CpuMeasurement.Utility && cpuCounters?.UtilityPercent is not null,
            CpuMethod = !system.CpuLoadAvailable || (measurement == CpuMeasurement.Utility && cpuCounters?.UtilityPercent is null)
                ? "Busy" : CpuMeasurements.Name(measurement),
            HardwareCounters = systemTelemetry.Hardware,
            DiagnosticCollectionActive = DiagnosticActivity.Since(ref previousDiagnosticGeneration, diagnosticTimestamp),
            CpuApplication = application,
            EventLog = eventLog,
            NewUnconfirmedHitchGaps = newUnconfirmed,
            HardwareErrors = hardwareErrorSummary,
            GatewayPing = gatewaySample,
            GpuDriverEvents = gpuDriverEvents.Snapshot(),
            SystemEvents = systemEventSummary,
            Launches = window.Launches,
            GpuCreations = window.GpuCreations.Select(pair => new Recording.GpuCreationEvidence(new DateTime(pair.Value.FirstTicks, DateTimeKind.Local), pair.Key,
                byId.GetValueOrDefault(pair.Key)?.Name ?? window.Launches.LastOrDefault(launch => launch.ProcessId == pair.Key)?.Name ?? $"PID {pair.Key}",
                pair.Value.Devices, pair.Value.Contexts)).ToArray(),
            InterruptDrivers = interruptDrivers,
            KernelEventWindowEndTicks = ioSnapshot?.EndTicks,
            KernelDriverWindowEndTicks = driverFilterRollup.DriverEnd,
            FilterWindowEndTicks = driverFilterRollup.FilterEnd,
            KernelDriverSampleSeconds = driverFilterRollup.DriverEnd is not null ? 1 : null,
            FileSystemFilters = filterRows,
            FilterTracing = driverFilterRollup.FilterEnd is not null,
            DefenderDriverInventory = defenderDrivers.Snapshot(),
            DefenderInterruptDrivers = driverFilterRollup.DriverEnd is not null ? driverFilterRollup.DefenderLastSecond : [],
            CpuWait = cpuWait,
            CoreInterruptPercent = coreInterrupt,
            CpuGaps = kernelAvailable && gapProbe.Running ? gapTracker.Update(gapProbe, kernel.EventsBetween, now.Ticks) : null,
            NewHiddenStalls = kernelAvailable && gapProbe.Running ? gapTracker.LatestUnexplained : null,
            GpuState = nvml.Available ? nvml.Latest.FirstOrDefault() : null,
            GpuAdapters = gpu.AdapterSamples,
            GpuStates = nvml.Available ? nvml.Latest : [],
            GpuStateChanges = nvml.Available ? GpuChangesSinceLastTick(now) : null,
            GpuStateChangesLastMinute = nvml.Available ? nvml.ChangesInLast(TimeSpan.FromMinutes(1)) : null,
            GpuPcieReplaysSinceStart = nvml.Available ? nvml.ReplaysSinceStart(0) : null,
            GpuStateChangesLastMinuteByIndex = nvml.Available
                ? nvml.Latest.ToDictionary(sample => sample.Index, sample => nvml.ChangesInLast(TimeSpan.FromMinutes(1), sample.Index))
                : new Dictionary<int, int>(),
            GpuPcieReplaysSinceStartByIndex = nvml.Available
                ? nvml.Latest.ToDictionary(sample => sample.Index, sample => nvml.ReplaysSinceStart(sample.Index))
                : new Dictionary<int, long>(),
            FileActivity = fileActivity.Rows(activityTimestamp, (key, totals, seconds) =>
                new ResourceMonitor.FileActivityRow(key.Item1, key.Item2, totals.First / seconds, totals.Second / seconds, totals.Tag,
                    totals.Count == 0 ? 0 : totals.TotalMs / totals.Count) { DiskNumber = key.Item3 }),
            NetworkActivity = endpointActivity.Rows(activityTimestamp, (key, totals, seconds) =>
                new ResourceMonitor.EndpointActivityRow(key.Item1, key.Item2, totals.First / seconds, totals.Second / seconds)),
        };
        return snapshot with { Defender = DefenderPerformance.Observe(snapshot) };
    }

    internal static void ResetHitchesOnTargetChange(ref (int ProcessId, long CreateTime) previous,
        (int ProcessId, long CreateTime) current, List<HitchEvent> hitches)
    {
        if (previous == current) return;
        hitches.Clear();
        previous = current;
    }

    private string? PrepareCpuApplication(IReadOnlyList<ProcessSample> samples,
        IReadOnlyList<(int ThreadId, int ProcessId, long CreateTime)> threads)
    {
        lock (cpuApplicationGate)
        {
            if (cpuApplicationTarget is not { } target) return null;
            if (!samples.Any(process => process.ProcessId == target.ProcessId && process.CreateTime == target.CreateTime))
            {
                kernel.CpuApplication = null;
                return "Selected app exited or its PID was reused.";
            }
            if (cpuApplicationError is not null) return cpuApplicationError;
            try
            {
                var capture = kernel.CpuApplication ??= new(target, ResourceMonitor.CpuApplicationCapture.ProcessorMap(), EventClock.Now);
                capture.Observe(samples);
                capture.ObserveThreads(threads);
                return null;
            }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                Trace.WriteLine($"App CPU attribution unavailable: {exception}");
                return cpuApplicationError = "App CPU processor mapping unavailable: " + exception.Message;
            }
        }
    }

    /// <summary>
    /// ETW running time for the latest completed second. The capture is attached only in ETW mode, so other modes pay no
    /// per-switch cost. Failures produce an all-unknown frame with the reason, never another measurement.
    /// </summary>
    private ResourceMonitor.CpuSchedulerFrame? CpuSchedulerFrame(CpuMeasurement measurement)
    {
        if (measurement != CpuMeasurement.Etw)
        {
            kernel.CpuScheduler = null;
            cpuSchedulerFrame = null;
            cpuSchedulerError = null;
            return null;
        }
        static ResourceMonitor.CpuSchedulerFrame Unavailable(string reason) =>
            new(new Dictionary<Hardware.CpuLogicalProcessorId, double?>(), null, reason);
        if (!kernel.Running) return Unavailable(kernel.Error ?? "requires administrator kernel tracing.");
        if (cpuSchedulerError is not null) return Unavailable(cpuSchedulerError);
        ResourceMonitor.CpuSchedulerCapture capture;
        try
        {
            capture = kernel.CpuScheduler ??= new(ResourceMonitor.CpuApplicationCapture.ProcessorMap(), EventClock.Now);
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Trace.WriteLine($"ETW CPU measurement unavailable: {exception}");
            return Unavailable(cpuSchedulerError = exception.Message);
        }
        if (cpuSchedulerHealthError is { } healthError)
        {
            cpuSchedulerFrame = null;
            return capture.Snapshot(EventClock.Now, healthError);
        }
        if (capture.Snapshot(EventClock.Now) is { } frame) cpuSchedulerFrame = frame;
        return cpuSchedulerFrame ?? Unavailable("waiting for the first complete second.");
    }

    private IReadOnlyList<Hardware.GpuStateChange> GpuChangesSinceLastTick(DateTime now)
    {
        var from = lastGpuChangeCheck == default ? now.AddSeconds(-1) : lastGpuChangeCheck.AddTicks(1);
        lastGpuChangeCheck = now;
        return nvml.ChangesBetween(from, now);
    }

    internal static void AddIoActivity(ResourceMonitor.RollingActivity<(int, string, int?)> files,
        ResourceMonitor.RollingActivity<(int, string)> endpoints, IReadOnlyList<KernelIoSnapshot> snapshots,
        Func<int, long, bool> knownAt)
    {
        foreach (var io in snapshots)
        {
            files.Add(io.EndTicks, 1, io.Window.Files.Where(pair => knownAt(pair.Key.ProcessId, io.StartTicks))
                .Select(pair => (((int, string, int?))pair.Key,
                    new ResourceMonitor.ActivityTotals(pair.Value.ReadBytes, pair.Value.WriteBytes, pair.Value.TotalMs, pair.Value.Count, pair.Value.Priority))));
            endpoints.Add(io.EndTicks, 1, io.Window.Endpoints.Where(pair => knownAt(pair.Key.ProcessId, io.StartTicks))
                .Select(pair => (((int, string))pair.Key,
                    new ResourceMonitor.ActivityTotals(pair.Value.Sent, pair.Value.Received, 0, 1, ""))));
        }
    }

    internal static KernelIoSnapshot? SelectIoSnapshot(KernelIoSnapshot? previous,
        IReadOnlyList<KernelIoSnapshot> newSnapshots, long now, bool invalidate)
    {
        if (invalidate) return null;
        var latest = newSnapshots.LastOrDefault() ?? previous;
        return latest is not null && now >= latest.EndTicks && now - latest.EndTicks <= 5 * TimeSpan.TicksPerSecond
            ? latest : null;
    }

    internal static bool HasIoDiscontinuity(IReadOnlyList<KernelIoSnapshot> snapshots, long? previousEnd, long? previousGeneration)
    {
        foreach (var snapshot in snapshots)
        {
            if (snapshot.IsPartial || snapshot.LateSinceReset != 0 ||
                snapshot.EndTicks - snapshot.StartTicks != TimeSpan.TicksPerSecond ||
                snapshot.WatermarkTicks < snapshot.EndTicks ||
                (previousEnd is long end && snapshot.StartTicks != end) ||
                (previousGeneration is long generation && snapshot.Generation != generation))
                return true;
            previousEnd = snapshot.EndTicks;
            previousGeneration = snapshot.Generation;
        }
        return false;
    }

    internal static void ClearIoActivityWhenUnavailable(
        ResourceMonitor.RollingActivity<(int, string, int?)> files,
        ResourceMonitor.RollingActivity<(int, string)> endpoints, KernelIoSnapshot? snapshot)
    {
        if (snapshot is not null) return;
        files.Clear();
        endpoints.Clear();
    }

    private double MinuteAverage(ProcessSample sample, long nowTicks, HashSet<(int, long)> seen)
    {
        var key = (sample.ProcessId, sample.CreateTime);
        seen.Add(key);
        if (!cpuHistory.TryGetValue(key, out var history))
        {
            cpuHistory[key] = history = new Queue<(long, double)>();
            history.Enqueue((nowTicks, 0));
            return sample.CpuPercent;
        }

        // Integrates the utility-scaled percentage so the average matches the live column.
        var (lastTicks, lastCpu) = history.Last();
        history.Enqueue((nowTicks, lastCpu + sample.CpuPercent * Math.Max(0, nowTicks - lastTicks)));
        while (history.Count > 2 && nowTicks - history.Peek().Ticks > TimeSpan.TicksPerMinute)
        {
            history.Dequeue();
        }

        var (oldestTicks, oldestCpu) = history.Peek();
        return nowTicks > oldestTicks ? (history.Last().CpuTicks - oldestCpu) / (nowTicks - oldestTicks) : sample.CpuPercent;
    }

    /// <summary>
    /// Cycle shares of non-idle time times machine utility: the process column then adds up to the headline (less interrupts).
    /// Falls back to the PDH factor when cycles were unavailable.
    /// </summary>
    internal static double? ProcessUtilityScale(double? utility, double? cycleBusy, double? fallback) =>
        utility is { } work && cycleBusy is > 0 and var busy
            ? Math.Clamp(work / busy, CpuPerformanceCounters.MinimumUtilityScale, CpuPerformanceCounters.MaximumUtilityScale)
            : fallback;

    /// <summary>Maps busy-time process CPU onto % Processor Utility (Task Manager semantics). The busiest thread stays scheduler time.</summary>
    internal static IReadOnlyList<ProcessSample> ToUtility(IReadOnlyList<ProcessSample> samples, double? scale)
    {
        if (scale is not { } factor || factor == 1) return samples;
        static double? Part(double? value, double factor) => value is { } part ? Math.Min(100, part * factor) : null;
        var scaled = new ProcessSample[samples.Count];
        for (var index = 0; index < scaled.Length; index++)
        {
            var sample = samples[index];
            scaled[index] = sample with
            {
                CpuPercent = Math.Min(100, sample.CpuPercent * factor),
                UserCpuPercent = Part(sample.UserCpuPercent, factor),
                KernelCpuPercent = Part(sample.KernelCpuPercent, factor),
                BusyCpuPercent = sample.BusyCpuPercent ?? sample.CpuPercent,
            };
        }
        return scaled;
    }

    internal sealed record UtilityScaleSample(long Start, long End, double? Machine,
        Dictionary<Hardware.CpuLogicalProcessorId, (double? Scale, double? Load)> Processors);
    private readonly Queue<UtilityScaleSample> utilityScales = new();
    private long previousUtilityMilliseconds;
    private CpuMeasurement? previousUtilityMeasurement;

    private void RememberUtilityScales(CpuPerformanceSnapshot? cpu)
    {
        if (cpu is null)
        {
            previousUtilityMilliseconds = 0;
            return;
        }
        if (previousUtilityMeasurement != cpu.Measurement)
        {
            utilityScales.Clear();
            previousUtilityMilliseconds = 0;
            previousUtilityMeasurement = cpu.Measurement;
        }
        var processors = new Dictionary<Hardware.CpuLogicalProcessorId, (double?, double?)>(cpu.Processors.Count);
        foreach (var reading in cpu.Processors)
            if (Hardware.CpuLogicalProcessorId.TryParse(reading.Processor, out var id)) processors[id] = (reading.UtilityScale, reading.LoadPercent);
        if (previousUtilityMilliseconds > 0 && cpu.MonotonicMilliseconds > previousUtilityMilliseconds)
            utilityScales.Enqueue(new(previousUtilityMilliseconds, cpu.MonotonicMilliseconds, cpu.UtilityScale, processors));
        previousUtilityMilliseconds = cpu.MonotonicMilliseconds;
        while (utilityScales.Count > 1 && cpu.MonotonicMilliseconds - utilityScales.Peek().End > 8000)
            utilityScales.Dequeue();
    }

    private (double? Machine, Dictionary<Hardware.CpuLogicalProcessorId, (double? Scale, double? Load)> Processors)? UtilityScalesAt(long milliseconds) =>
        UtilityScalesForWindow(utilityScales, milliseconds);

    internal static (double? Machine, Dictionary<Hardware.CpuLogicalProcessorId, (double? Scale, double? Load)> Processors)?
        UtilityScalesForWindow(IEnumerable<UtilityScaleSample> samples, long end)
    {
        const long duration = 1000;
        var overlaps = samples.Select(sample => (Sample: sample,
            Weight: Math.Max(0, Math.Min(end, sample.End) - Math.Max(end - duration, sample.Start))))
            .Where(item => item.Weight > 0).ToArray();
        if (overlaps.Sum(item => item.Weight) < duration) return null;

        static double? Mean(IEnumerable<(double? Value, long Weight)> values)
        {
            var items = values.ToArray();
            return items.Sum(item => item.Value is not null ? item.Weight : 0) >= duration
                ? items.Sum(item => item.Value.GetValueOrDefault() * item.Weight) / duration : null;
        }

        var machine = Mean(overlaps.Select(item => (item.Sample.Machine, item.Weight)));
        var processors = new Dictionary<Hardware.CpuLogicalProcessorId, (double? Scale, double? Load)>();
        foreach (var id in overlaps.SelectMany(item => item.Sample.Processors.Keys).Distinct())
            processors[id] = (
                Mean(overlaps.Select(item => (item.Sample.Processors.GetValueOrDefault(id).Scale, item.Weight))),
                Mean(overlaps.Select(item => (item.Sample.Processors.GetValueOrDefault(id).Load, item.Weight))));
        return (machine, processors);
    }

    /// <summary>Scheduler residency mapped to utility, never above that processor's displayed load. Unknown factor: unknown value.</summary>
    internal static ResourceMonitor.CpuApplicationFrame ToUtility(ResourceMonitor.CpuApplicationFrame frame,
        (double? Machine, Dictionary<Hardware.CpuLogicalProcessorId, (double? Scale, double? Load)> Processors)? scales)
    {
        if (scales is not { } known) return frame with
        {
            Processors = frame.Processors.ToDictionary(pair => pair.Key, _ => (double?)null),
            Total = null,
            Status = frame.Status ?? "App overlay: waiting for matching CPU counter intervals.",
        };
        var processors = new Dictionary<Hardware.CpuLogicalProcessorId, double?>(frame.Processors.Count);
        foreach (var (id, value) in frame.Processors)
            processors[id] = value is { } residency && known.Processors.TryGetValue(id, out var factor) && factor.Scale is { } scale
                ? Math.Min(factor.Load ?? 100, residency * scale) : null;
        return frame with
        {
            Processors = processors,
            Total = frame.Total is { } total && known.Machine is { } machine ? Math.Min(CpuPerformanceCounters.MaximumLoadPercent, total * machine) : null,
        };
    }

    private void RememberProcessNames(IEnumerable<(int ProcessId, string Name)> seen, long nowTicks)
    {
        foreach (var (processId, name) in seen)
        {
            if (processId > 0 && !string.IsNullOrEmpty(name))
            {
                recentProcessNames[processId] = (name, nowTicks);
            }
        }

        foreach (var processId in recentProcessNames.Where(pair => nowTicks - pair.Value.SeenTicks > RecentProcessNameTicks).Select(pair => pair.Key).ToList())
        {
            recentProcessNames.Remove(processId);
        }
    }

    private string? RecentProcessName(int processId) =>
        processId == 4 ? "System" : recentProcessNames.TryGetValue(processId, out var known) ? known.Name : null;

    /// <summary>
    /// Holds each hitch until its render-thread window is cut from the event ring (normally the same tick), so the list
    /// shows where that thread's time went. Unmatched hitches publish unchanged after two seconds.
    /// </summary>
    private List<HitchEvent> FinalizeHitches(List<HitchEvent> newHitches, Dictionary<long, (int ThreadId, long Start, long End)> hitchWindows,
        Recording.EventLogEvidence? eventLog, bool eventsLost)
    {
        var now = Environment.TickCount64;
        foreach (var hitch in newHitches)
        {
            pendingHitches.Add((hitch, hitchWindows.TryGetValue(hitch.Time.Ticks, out var key) ? key : null, now));
        }

        var published = new List<HitchEvent>();
        for (var index = 0; index < pendingHitches.Count; index++)
        {
            var (hitch, key, started) = pendingHitches[index];
            var captured = key is { } wanted && eventLog is not null
                ? eventLog.Windows.FirstOrDefault(item => item.Kind == Recording.ResponseWindowKind.PresentInterval &&
                    item.Thread.ThreadId == wanted.ThreadId && item.Start == wanted.Start && item.End == wanted.End)
                : null;
            if (captured is not null)
            {
                published.Add(HitchCorrelator.WithRenderThread(hitch, captured, eventsLost));
            }
            else if (key is null || now - started >= PendingHitchMilliseconds)
            {
                published.Add(hitch);
            }
            else
            {
                continue;
            }

            pendingHitches.RemoveAt(index--);
        }

        return published;
    }

    /// <summary>Samples whose second overlaps the frame: from the first ending after its start through the first ending after its end.</summary>
    private List<SecondContext> HitchSeconds(int targetId, FrameHitch hitch)
    {
        var seconds = new List<SecondContext>();
        foreach (var second in contexts.Where(item => item.TargetProcessId == targetId && item.Ticks >= hitch.StartTicks).OrderBy(item => item.Ticks))
        {
            seconds.Add(second);
            if (second.Ticks >= hitch.EndTicks) break;
        }

        return seconds.Count > 0 && seconds[^1].Ticks >= hitch.EndTicks ? seconds : [];
    }

    private void RecordUnscorable(int targetId, TraceHealth? health, long nowTicks)
    {
        var start = previousFrameCheckTicks > 0 ? previousFrameCheckTicks : nowTicks - TimeSpan.TicksPerSecond;
        previousFrameCheckTicks = nowTicks;
        var presentsLost = health is not { PresentConsumerAlive: true } || health.NewPresentEventsLost is not 0;
        // A minimized, hidden or cloaked window stops presenting on purpose; that gap is not a stall.
        var hidden = targetId > 0 && !WindowResponsivenessProbe.HasShownWindow(targetId);
        if (presentsLost || hidden)
        {
            // Pad by a second: window state is sampled once per tick, so the real transition may sit either side.
            unscorableSpans.Add(new UnscorableSpan(start - TimeSpan.TicksPerSecond, nowTicks + TimeSpan.TicksPerSecond));
        }

        unscorableSpans.RemoveAll(span => span.EndTicks < nowTicks - KernelTraceCollector.PresentRetainTicks);
    }

    private (FrameStats? Frames, List<HitchEvent> Hitches, int Unconfirmed) AnalyseFrames(int targetId, string? targetName, long createTime, long nowTicks,
        int? targetGpuIndex)
    {
        var hitches = new List<HitchEvent>();
        if (targetId == 0 || targetName is null || createTime <= 0 || !kernel.Running)
        {
            return (null, hitches, 0);
        }

        var createdTicks = DateTime.FromFileTime(createTime).Ticks;
        var presents = kernel.PresentTimes(targetId).Where(time => time >= createdTicks).ToArray();
        var stats = FrameAnalysis.Compute(presents, nowTicks, unscorableSpans);
        var analyseThrough = nowTicks - AnalysisLagTicks;
        var swapChain = kernel.PresentSwapChain(targetId);
        if (analysedTargetProcessId != targetId || analysedTargetCreateTime != createTime || analysedTargetSwapChain != swapChain)
        {
            analysedTargetProcessId = targetId;
            analysedTargetCreateTime = createTime;
            analysedTargetSwapChain = swapChain;
            analysedThroughTicks = analyseThrough;
            recentHitches.Clear();
            return (stats, hitches, 0);
        }

        var unconfirmed = 0;
        if (stats is { Continuous: true })
        {
            foreach (var hitch in FrameAnalysis.FindHitches(presents, analysedThroughTicks, analyseThrough, stats.MedianMs, unscorableSpans, out unconfirmed))
            {
                var events = kernel.EventsBetween(hitch.StartTicks, hitch.EndTicks);
                var context = SecondContext.Merge(HitchSeconds(targetId, hitch));
                var probeGaps = gapProbe.Running ? gapProbe.GapsBetween(hitch.StartTicks, hitch.EndTicks) : [];
                var hidden = probeGaps.Count == 0 ? []
                    : CpuGapProbe.Classify(probeGaps, kernel.EventsBetween(hitch.StartTicks - TimeSpan.TicksPerMillisecond, hitch.EndTicks + TimeSpan.TicksPerMillisecond)).WorstUnexplained;
                var gpuChanges = nvml.Available
                    ? nvml.ChangesBetween(new DateTime(hitch.StartTicks - HitchCorrelator.GpuChangeLeadTicks, DateTimeKind.Local), new DateTime(hitch.EndTicks, DateTimeKind.Local))
                        .Where(change => targetGpuIndex is { } index
                            ? change.Index == index
                            : gpu.AdapterSamples.Count == 1 && nvml.Latest.Count == 1 && change.Index == nvml.Latest[0].Index)
                        .ToArray()
                    : [];
                hitches.Add(HitchCorrelator.Correlate(hitch, targetId, targetName, events, drivers.Resolve, context, hidden, gpuChanges));
            }
        }

        analysedThroughTicks = analyseThrough;
        return (stats, hitches, unconfirmed);
    }

    private Hardware.NvmlGpuSample? FindTargetGpu(int? adapterIndex)
    {
        if (adapterIndex is { } index) return nvml.Latest.FirstOrDefault(sample => sample.Index == index);
        return gpu.AdapterSamples.Count == 1 && nvml.Latest.Count == 1 ? nvml.Latest[0] : null;
    }

    private int? NvmlIndex(ulong? luid)
    {
        var adapter = gpu.AdapterSamples.FirstOrDefault(sample => sample.Adapter.Luid == luid)?.Adapter;
        return adapter is null ? null : Hardware.HardwareModelBuilder.MatchGpuSample(adapter, nvml.Latest,
            gpu.AdapterSamples.Count(sample => sample.Adapter.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)))?.Index;
    }

    public void Dispose()
    {
        cancellation.Cancel();
        // Stop ETW sessions regardless; they are system-wide and outlive the process otherwise.
        kernel.Dispose();
        if (thread is null || thread.Join(3000))
        {
            DisposeWorkerResources();
            return;
        }

        // The worker is stuck in a tick; it releases the native collectors it may still be touching when it exits.
        lock (workerExitGate)
        {
            if (workerExited) DisposeWorkerResources();
            else disposeOnWorkerExit = true;
        }
    }

    private void DisposeWorkerResources()
    {
        telemetryPublisher?.Dispose();
        systemTelemetry.Dispose();
        gatewayPing.Dispose();
        hardwareErrors.Dispose();
        gpuDriverEvents.Dispose();
        systemEvents.Dispose();
        gapProbe.Dispose();
        nvml.Dispose();
        sampler.Dispose();
        gpu.Dispose();
        Recorder.Dispose();
        cancellation.Dispose();
    }
}
