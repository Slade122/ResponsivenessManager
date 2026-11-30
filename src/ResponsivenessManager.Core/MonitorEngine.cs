using System.Diagnostics;
using ResponsivenessManager.Core.Analysis;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Recording;
using ResponsivenessManager.Core.ResourceMonitor;

namespace ResponsivenessManager.Core;

/// <summary>
/// Owns every collector and produces one <see cref="MonitorSnapshot"/> per second on a dedicated thread.
/// The target is the pinned process, otherwise the last foreground app that is not this one.
/// </summary>
public sealed class MonitorEngine : IDisposable
{
    // ETW delivers events up to ~1 s late; frames are only analysed once their kernel events have arrived.
    private static readonly long AnalysisLagTicks = TimeSpan.FromSeconds(2).Ticks;
    private static readonly TimeSpan RecentHitchWindow = TimeSpan.FromSeconds(10);

    private readonly int selfProcessId = Environment.ProcessId;
    private readonly SystemTelemetryCollector systemTelemetry = new();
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
    private readonly DriverAggregator driverAggregator = new();
    private readonly FilterAggregator filterAggregator = new();
    private readonly DefenderDriverInventory defenderDrivers = new();
    // Filter rows span 10 s, so their busiest process may already have exited; keep names of recently seen PIDs.
    private readonly Dictionary<int, (string Name, long SeenTicks)> recentProcessNames = [];
    private static readonly long RecentProcessNameTicks = TimeSpan.FromSeconds(15).Ticks;
    private readonly LatencyObservationTracker latencyObservations = new();
    private readonly ResourceMonitor.RollingActivity<(int, string, int?)> fileActivity = new(TimeSpan.FromMinutes(1));
    private Dictionary<int, string> fileDiskIdentities = [];
    private readonly ResourceMonitor.RollingActivity<(int, string)> endpointActivity = new(TimeSpan.FromMinutes(1));
    private readonly Queue<SecondContext> contexts = new();
    private readonly Dictionary<(int ProcessId, long CreateTime), Queue<(long Ticks, double CpuTicks)>> cpuHistory = [];
    private readonly List<HitchEvent> recentHitches = [];
    private readonly Lock workerExitGate = new();
    private bool workerExited, disposeOnWorkerExit;
    private readonly Queue<(Dictionary<int, double> CoreMs, double Seconds)> coreInterruptWindows = new();
    private readonly CancellationTokenSource cancellation = new();
    private readonly object recorderGate = new();
    private Thread? thread;
    private int lastForegroundProcessId;
    private int analysedTargetProcessId;
    private long analysedTargetCreateTime;
    private ulong? analysedTargetSwapChain;
    private long analysedThroughTicks;
    private const int PendingHitchTicks = 3;
    private readonly List<(HitchEvent Hitch, (int ThreadId, long Start, long End)? Key, int Age)> pendingHitches = [];
    private readonly List<UnscorableSpan> unscorableSpans = [];
    private long previousFrameCheckTicks;
    private long previousSampleTimestamp;
    private long previousDiagnosticGeneration = DiagnosticActivity.Generation;
    private readonly object cpuApplicationGate = new();
    private ProcessIdentity? cpuApplicationTarget;
    private string? cpuApplicationError;
    private int cpuMeasurement = (int)CpuMeasurement.Utility;
    private ResourceMonitor.CpuSchedulerFrame? cpuSchedulerFrame;
    private string? cpuSchedulerError, cpuSchedulerHealthError;

    /// <summary>App-wide CPU measurement; set from the UI thread, applied on the next tick.</summary>
    public CpuMeasurement CpuMeasurement
    {
        get => (CpuMeasurement)Volatile.Read(ref cpuMeasurement);
        set => Volatile.Write(ref cpuMeasurement, (int)value);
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

    private int pinnedProcessId;

    /// <summary>Set from the UI thread, read and cleared by the sampling tick.</summary>
    public int? PinnedProcessId
    {
        get => Volatile.Read(ref pinnedProcessId) is var id and not 0 ? id : null;
        set => Volatile.Write(ref pinnedProcessId, value ?? 0);
    }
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
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            sampler.Sample();
            // Primes the PDH baseline so the first real tick measures a full interval.
            systemTelemetry.Sample();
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
                if (!timer.WaitForNextTickAsync(cancellation.Token).AsTask().GetAwaiter().GetResult())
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

    private MonitorSnapshot Tick()
    {
        var diagnosticTimestamp = Stopwatch.GetTimestamp();
        var now = DateTime.Now;
        var timestamp = Environment.TickCount64;
        var sampleSeconds = previousSampleTimestamp == 0 ? 0 : (timestamp - previousSampleTimestamp) / 1000.0;
        previousSampleTimestamp = timestamp;
        // Sampled back to back so the utility factor covers the same interval as the process deltas.
        var samples = sampler.Sample();
        var measurement = CpuMeasurement;
        var system = systemTelemetry.Sample(measurement, CpuSchedulerFrame(measurement));
        var cpuCounters = systemTelemetry.Cpu;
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
        var pinnedId = PinnedProcessId;
        if (pinnedId is { } pinned && !byId.ContainsKey(pinned))
        {
            // Only clear the pin that exited; a new pin set by the UI meanwhile must survive.
            Interlocked.CompareExchange(ref pinnedProcessId, 0, pinned);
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
        var activityTimestamp = timestamp * TimeSpan.TicksPerMillisecond;
        if (kernelAvailable && window.NewEventsLost == 0 && double.IsFinite(window.ElapsedSeconds) && window.ElapsedSeconds > 0)
        {
            fileActivity.Add(activityTimestamp, window.ElapsedSeconds, window.Files.Select(pair => (((int, string, int?))pair.Key,
                new ResourceMonitor.ActivityTotals(pair.Value.ReadBytes, pair.Value.WriteBytes, pair.Value.TotalMs, pair.Value.Count, pair.Value.Priority))));
            endpointActivity.Add(activityTimestamp, window.ElapsedSeconds, window.Endpoints.Select(pair => (((int, string))pair.Key,
                new ResourceMonitor.ActivityTotals(pair.Value.Sent, pair.Value.Received, 0, 1, ""))));
        }
        else
        {
            fileActivity.Clear();
            endpointActivity.Clear();
        }
        var fileDisks = systemTelemetry.Hardware.Storage.Disks.ToDictionary(disk => disk.Number, disk => disk.Key);
        if (fileDiskIdentities.Any(pair => !fileDisks.TryGetValue(pair.Key, out var identity) || identity != pair.Value))
            fileActivity.Clear();
        fileDiskIdentities = fileDisks;
        var selectedPeer = kernelAvailable && window.ElapsedSeconds > 0 && window.NewEventsLost == 0
            ? window.Endpoints.Where(pair => pair.Key.Item1 == targetId)
                .OrderByDescending(pair => (double)pair.Value.Sent + pair.Value.Received).FirstOrDefault()
            : default;
        var peerObserved = selectedPeer.Key.Item2 is not null;
        system = system with
        {
            NetworkFlowAvailable = peerObserved,
            NetworkFlowProcessId = targetId > 0 ? (uint)targetId : 0,
            NetworkFlowPeer = selectedPeer.Key.Item2,
            NetworkFlowReceiveMbps = peerObserved ? selectedPeer.Value.Received / window.ElapsedSeconds / 125000 : 0,
            NetworkFlowTransmitMbps = peerObserved ? selectedPeer.Value.Sent / window.ElapsedSeconds / 125000 : 0,
            NetworkFlowWindowSeconds = window.ElapsedSeconds > 0 ? window.ElapsedSeconds : null,
            NetworkFlowLostEvents = (ulong)Math.Max(0, window.EventsLost),
            NetworkFlowStatus = !kernelAvailable ? kernel.Error ?? "Native kernel network tracing unavailable."
                : window.NewEventsLost != 0 ? "Native kernel events were lost; flow readings withheld."
                : peerObserved ? "Native ETW: busiest remote endpoint for the selected app."
                : "Waiting for foreground-app network traffic",
            PeerRttStatus = "Selected-peer RTT is not measured by the interface or kernel byte counters.",
        };

        var driverRows = kernelAvailable && window.ElapsedSeconds > 0
            ? driverAggregator.Add(window.Routines, drivers.Resolve, window.ElapsedSeconds) : [];
        IReadOnlyList<Recording.InterruptDriverEvidence> interruptDrivers = driverRows.Count > 0
            ? driverAggregator.LastSecond.Select(driver => driver.InterruptedProcessId is > 0 and var id
                ? driver with { InterruptedProcess = id == 4 ? "System" : byId.GetValueOrDefault(id)?.Name } : driver).ToArray()
            : [];
        RememberProcessNames(samples.Select(sample => (sample.ProcessId, sample.Name))
            .Concat(window.Launches.Select(launch => (launch.ProcessId, launch.Name))), now.Ticks);
        if (!window.FilterTracing || window.FilterElapsedSeconds <= 0) filterAggregator.Clear();
        var filterRows = window.FilterTracing && window.FilterElapsedSeconds > 0
            ? filterAggregator.Add(window.FilterRoutines, drivers.Resolve, window.FilterElapsedSeconds)
                .Select(row => row with
                {
                    LongestProcess = row.LongestProcessId > 0 ? RecentProcessName(row.LongestProcessId) : null,
                })
                .ToArray()
            : [];
        double? kernelCoreInterrupt = kernelAvailable && window.ElapsedSeconds > 0 && window.NewEventsLost == 0
            ? Math.Clamp((window.CoreInterruptMs.Count == 0 ? 0 : window.CoreInterruptMs.Values.Max()) / (window.ElapsedSeconds * 10), 0, 100)
            : null;
        var machineCpu = system.CpuLoadAvailable ? system.CpuLoadPercent : samples.Sum(sample => sample.CpuPercent);
        // Saturation and contention are scheduler-time questions; boost or throttling must not move them.
        var diagnosticCpu = machineBusy ?? samples.Sum(sample => sample.BusyCpuPercent ?? sample.CpuPercent);
        var coreInterrupt = kernelAvailable && window.ElapsedSeconds > 0 && window.NewEventsLost == 0 ? CoreInterruptPercent(window) : null;
        if (coreInterrupt is null) coreInterruptWindows.Clear();
        var topOther = samples.Where(sample => sample.ProcessId != targetId && sample.ProcessId != 4).MaxBy(sample => sample.BusyCpuPercent ?? sample.CpuPercent);
        var gpuUsage = gpu.Sample();
        var targetGpuIndex = NvmlIndex(gpuUsage.GetValueOrDefault(targetId).AdapterLuid);
        var readyWaitValid = kernelAvailable && window.NewEventsLost == 0 && window.ElapsedSeconds > 0 && double.IsFinite(window.ElapsedSeconds);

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
            TargetCpuWaitLongestMs = readyWaitValid && targetId > 0
                ? window.ReadyWait.GetValueOrDefault(targetId)?.LongestMs ?? 0 : null,
            TargetProcessId = targetId,
        });
        while (contexts.Count > 20)
        {
            contexts.Dequeue();
        }

        RecordUnscorable(targetId, health, now.Ticks);
        var (frames, newHitches, newUnconfirmed) = AnalyseFrames(targetId, targetSample?.Name, targetSample?.CreateTime ?? 0, now.Ticks, targetGpuIndex);
        recentHitches.AddRange(newHitches);
        recentHitches.RemoveAll(hitch => now - hitch.Time > RecentHitchWindow);

        var presentRates = kernel.PresentRates(now.Ticks);
        var cpuWait = readyWaitValid
            ? CpuWaitSummary.From(window.MachineReadyWait, window.ReadyWait, window.ElapsedSeconds,
                id => id == 4 ? "System" : byId.GetValueOrDefault(id)?.Name)
            : null;
        var rows = new List<ProcessRow>(samples.Count);
        var seen = new HashSet<(int, long)>();
        foreach (var sample in samples)
        {
            responses.TryGetValue(sample.ProcessId, out var response);
            window.Disk.TryGetValue(sample.ProcessId, out var disk);
            window.HardFaults.TryGetValue(sample.ProcessId, out var faults);
            window.Network.TryGetValue(sample.ProcessId, out var network);
            var readyWait = readyWaitValid ? window.ReadyWait.GetValueOrDefault(sample.ProcessId) : null;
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
                KernelSampleSeconds = window.ElapsedSeconds,
                KernelCountersAvailable = kernelAvailable && window.NewEventsLost == 0,
                GpuAvailable = gpuSample.EngineAvailable,
                GpuMemoryAvailable = gpuSample.DedicatedMemoryAvailable,
                GpuAdapterIndex = NvmlIndex(gpuSample.AdapterLuid),
                GpuAdapterLuid = gpuSample.AdapterLuid,
                GpuAdapterEnginePeaks = gpuSample.AdapterEnginePeaks,
                GpuMemoryAllocations = gpuSample.MemoryAllocations ?? [],
                PrivateWorkingSetBytes = sample.PrivateWorkingSetBytes,
                ParentProcessId = sample.ParentProcessId,
                Suspended = sample.Suspended,
                CpuTime = sample.CpuTime,
                CpuMinuteAverage = MinuteAverage(sample, now.Ticks, seen),
                Identity = sample.Identity,
                CpuWaitP99Ms = readyWaitValid ? readyWait?.PercentileMs(99) ?? 0 : null,
                CpuWaitLongestMs = readyWaitValid ? readyWait?.LongestMs ?? 0 : null,
            });
        }

        foreach (var stale in cpuHistory.Keys.Where(key => !seen.Contains(key)).ToArray())
        {
            cpuHistory.Remove(stale);
        }

        TargetSummary? target = null;
        if (targetSample is not null)
        {
            var overlayMatches = system is not null && system.FrameProcessId == targetId;
            var freshLatency = overlayMatches && latencyObservations.Observe(system!);
            target = new TargetSummary(
                targetId,
                targetSample.Name,
                pinnedId.HasValue,
                frames,
                freshLatency ? system!.LatencyMs : null,
                freshLatency ? system!.LatencySource : null,
                overlayMatches && system!.HasFreshFrameTiming && !string.IsNullOrEmpty(system.Bound) ? system.Bound : null)
            { PresentSwapChain = kernel.PresentSwapChain(targetId) };
        }

        var targetRow = rows.FirstOrDefault(row => row.IsTarget);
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
        var verdict = VerdictEngine.Evaluate(new VerdictInput(target, targetRow, system, diagnosticCpu, topOtherRow, driverRows, recentHitches)
        {
            HardwareErrors = hardwareErrorSummary,
            SystemEvents = systemEventSummary,
            KernelMaxCoreInterruptPercent = kernelCoreInterrupt,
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
            GatewayPing = gatewayPing.Latest,
            GpuDriverEvents = gpuDriverEvents.Snapshot(),
            SystemEvents = systemEventSummary,
            Launches = window.Launches,
            GpuCreations = window.GpuCreations.Select(pair => new Recording.GpuCreationEvidence(new DateTime(pair.Value.FirstTicks, DateTimeKind.Local), pair.Key,
                byId.GetValueOrDefault(pair.Key)?.Name ?? window.Launches.LastOrDefault(launch => launch.ProcessId == pair.Key)?.Name ?? $"PID {pair.Key}",
                pair.Value.Devices, pair.Value.Contexts)).ToArray(),
            InterruptDrivers = interruptDrivers,
            FileSystemFilters = filterRows,
            FilterTracing = window.FilterTracing,
            DefenderDriverInventory = defenderDrivers.Snapshot(),
            DefenderInterruptDrivers = kernelAvailable && window.ElapsedSeconds > 0 ? driverAggregator.DefenderLastSecond : [],
            KernelMaxCoreInterruptPercent = kernelCoreInterrupt,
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

    /// <summary>DPC + ISR share of each logical processor over the last 10 s, indexed by processor number.</summary>
    private double[] CoreInterruptPercent(KernelWindow window)
    {
        coreInterruptWindows.Enqueue((new Dictionary<int, double>(window.CoreInterruptMs), window.ElapsedSeconds));
        var seconds = coreInterruptWindows.Sum(item => item.Seconds);
        while (coreInterruptWindows.Count > 1 && seconds - coreInterruptWindows.Peek().Seconds >= 10)
        {
            seconds -= coreInterruptWindows.Dequeue().Seconds;
        }

        var result = new double[ProcessSampler.ActiveProcessorCount];
        foreach (var (coreMs, _) in coreInterruptWindows)
        {
            foreach (var (core, ms) in coreMs)
            {
                if (core >= 0 && core < result.Length)
                {
                    result[core] += ms;
                }
            }
        }

        for (var core = 0; core < result.Length; core++)
        {
            result[core] = Math.Clamp(result[core] / (seconds * 10), 0, 100);
        }

        return result;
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

    private readonly Queue<(long Milliseconds, double? Machine, Dictionary<Hardware.CpuLogicalProcessorId, (double? Scale, double? Load)> Processors)> utilityScales = new();

    private void RememberUtilityScales(CpuPerformanceSnapshot? cpu)
    {
        if (cpu is null) return;
        var processors = new Dictionary<Hardware.CpuLogicalProcessorId, (double?, double?)>(cpu.Processors.Count);
        foreach (var reading in cpu.Processors)
            if (Hardware.CpuLogicalProcessorId.TryParse(reading.Processor, out var id)) processors[id] = (reading.UtilityScale, reading.LoadPercent);
        utilityScales.Enqueue((cpu.MonotonicMilliseconds, cpu.UtilityScale, processors));
        while (utilityScales.Count > 8) utilityScales.Dequeue();
    }

    /// <summary>The overlay reports a scheduler bin ~2 s old; use the PDH interval that ended closest to that bin.</summary>
    private (double? Machine, Dictionary<Hardware.CpuLogicalProcessorId, (double? Scale, double? Load)> Processors)? UtilityScalesAt(long milliseconds)
    {
        var best = utilityScales.Where(entry => Math.Abs(entry.Milliseconds - milliseconds) <= 600)
            .OrderBy(entry => Math.Abs(entry.Milliseconds - milliseconds)).FirstOrDefault();
        return best.Processors is null ? null : (best.Machine, best.Processors);
    }

    /// <summary>Scheduler residency mapped to utility, never above that processor's displayed load. Unknown factor: unknown value.</summary>
    internal static ResourceMonitor.CpuApplicationFrame ToUtility(ResourceMonitor.CpuApplicationFrame frame,
        (double? Machine, Dictionary<Hardware.CpuLogicalProcessorId, (double? Scale, double? Load)> Processors)? scales)
    {
        if (scales is not { } known) return frame with { Processors = frame.Processors.ToDictionary(pair => pair.Key, _ => (double?)null), Total = null };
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
    /// shows where that thread's time went. Unmatched hitches publish unchanged after a few ticks.
    /// </summary>
    private List<HitchEvent> FinalizeHitches(List<HitchEvent> newHitches, Dictionary<long, (int ThreadId, long Start, long End)> hitchWindows,
        Recording.EventLogEvidence? eventLog, bool eventsLost)
    {
        foreach (var hitch in newHitches)
        {
            pendingHitches.Add((hitch, hitchWindows.TryGetValue(hitch.Time.Ticks, out var key) ? key : null, 0));
        }

        var published = new List<HitchEvent>();
        for (var index = 0; index < pendingHitches.Count; index++)
        {
            var (hitch, key, age) = pendingHitches[index];
            var captured = key is { } wanted && eventLog is not null
                ? eventLog.Windows.FirstOrDefault(item => item.Kind == Recording.ResponseWindowKind.PresentInterval &&
                    item.Thread.ThreadId == wanted.ThreadId && item.Start == wanted.Start && item.End == wanted.End)
                : null;
            if (captured is not null)
            {
                published.Add(HitchCorrelator.WithRenderThread(hitch, captured, eventsLost));
            }
            else if (key is null || age + 1 >= PendingHitchTicks)
            {
                published.Add(hitch);
            }
            else
            {
                pendingHitches[index] = (hitch, key, age + 1);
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
