using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ResponsivenessManager.Core.Collectors;

public sealed record ProcessSample(
    int ProcessId,
    string Name,
    double CpuPercent,
    double BusiestThreadPercent,
    int BusiestThreadId,
    double HardFaultsPerSecond,
    double ContextSwitchesPerSecond,
    long WorkingSetBytes,
    int ThreadCount,
    int HandleCount,
    long PrivateBytes,
    long CreateTime = 0,
    long PrivateWorkingSetBytes = 0,
    int ParentProcessId = 0,
    bool Suspended = false,
    long CpuTime = 0,
    Recording.ProcessIdentity? Identity = null)
{
    public int SessionId { get; init; }
    public double? UserCpuPercent { get; init; }
    public double? KernelCpuPercent { get; init; }
    /// <summary>Share of machine time this process was running (cycle- or tick-based). CpuPercent may be rescaled to utility; this never is.</summary>
    public double? BusyCpuPercent { get; init; }
}

/// <summary>
/// Per-process and per-thread CPU from one NtQuerySystemInformation(SystemProcessInformation) call.
/// CpuPercent is a share of the whole machine, from cycle counts when available: user/kernel times advance
/// only on the ~15.6 ms clock tick, so a steady 60 ms/s thread reads anywhere from 15 to 94 ms per second.
/// BusiestThreadPercent stays tick-based (per-thread cycles need a handle per thread); BusiestThreadPercent is a share of one logical processor,
/// which is what exposes a single saturated main/render thread.
/// Cycles count TSC ticks while running, so they measure time precisely (not frequency-weighted work).
/// CpuPercent is busy time here; MonitorEngine.ToUtility rescales it to % Processor Utility for display. BusyCpuPercent keeps the time value.
/// </summary>
public sealed unsafe class ProcessSampler : IDisposable
{
    // SYSTEM_PROCESS_INFORMATION / SYSTEM_THREAD_INFORMATION layout on 64-bit Windows (x64 and ARM64).
    private const int ProcessHeaderSize = 0x100;
    private const int ThreadEntrySize = 0x50;

    private readonly Dictionary<int, ProcessState> states = [];
    private readonly List<(int ThreadId, int ProcessId, long CreateTime)> threadOwners = [];
    private const ushort AllProcessorGroups = 0xFFFF;
    private static readonly int systemProcessorCount = GetSystemProcessorCount();
    private nint buffer;
    private uint capacity = 2 * 1024 * 1024;
    private long lastTimestamp;
    private int generation;
    private readonly ulong[] processorCycles = new ulong[Math.Max(64, systemProcessorCount)];
    private ulong lastInterruptCycles;
    private ulong lastIdleCycles;
    private long lastQueryFileTime;
    private double? cyclesPerProcessorSecond;

    /// <summary>Machine busy share (non-idle cycles / all cycles) from the last <see cref="Sample"/>; null when cycles were unavailable.</summary>
    public double? BusyPercent { get; private set; }

    public static int ActiveProcessorCount => systemProcessorCount;

    /// <summary>Thread ownership from the most recent <see cref="Sample"/>; replaced by the next call.</summary>
    public IReadOnlyList<(int ThreadId, int ProcessId, long CreateTime)> ThreadOwners => threadOwners;

    public ProcessSampler()
    {
        if (IntPtr.Size != 8)
        {
            throw new PlatformNotSupportedException("ProcessSampler requires a 64-bit process.");
        }

        buffer = (nint)NativeMemory.Alloc(capacity);
    }

    public IReadOnlyList<ProcessSample> Sample()
    {
        ObjectDisposedException.ThrowIf(buffer == 0, this);
        var previousQueryFileTime = lastQueryFileTime;
        lastQueryFileTime = DateTime.UtcNow.ToFileTimeUtc();
        Query();
        var now = Stopwatch.GetTimestamp();
        var elapsedTicks = lastTimestamp == 0 ? 0 : (now - lastTimestamp) * (double)TimeSpan.TicksPerSecond / Stopwatch.Frequency;
        var elapsedSeconds = elapsedTicks / TimeSpan.TicksPerSecond;
        lastTimestamp = now;
        var interruptCycles = InterruptCycles();
        // Every cycle lands in a process (Idle included) or an interrupt; summing the deltas gives the machine total.
        var cycleTotal = interruptCycles is { } interrupts && lastInterruptCycles > 0 && interrupts >= lastInterruptCycles
            ? interrupts - lastInterruptCycles : (ulong?)null;
        lastInterruptCycles = interruptCycles ?? 0;
        ulong idleDelta = 0;
        var replaced = false;
        var cycleDeltas = new List<(int Index, ulong Delta)>(states.Count);
        generation++;
        threadOwners.Clear();

        var results = new List<ProcessSample>(states.Count);
        var entry = (byte*)buffer;
        while (true)
        {
            var next = *(uint*)entry;
            var threadCount = (int)*(uint*)(entry + 0x04);
            var hardFaults = *(uint*)(entry + 0x10);
            var cycleTime = *(ulong*)(entry + 0x18);
            var createTime = *(long*)(entry + 0x20);
            var userTime = *(long*)(entry + 0x28);
            var kernelTime = *(long*)(entry + 0x30);
            var nameBytes = *(ushort*)(entry + 0x38);
            var namePointer = *(char**)(entry + 0x40);
            var processId = (int)*(nint*)(entry + 0x50);
            var workingSet = (long)*(nuint*)(entry + 0x90);
            var handleCount = (int)*(uint*)(entry + 0x60);
            var sessionId = (int)*(uint*)(entry + 0x64);
            var privateBytes = (long)*(nuint*)(entry + 0xC8);
            var privateWorkingSet = *(long*)(entry + 0x08);
            var parentProcessId = (int)*(nint*)(entry + 0x58);
            var suspendedThreads = 0;

            if (processId == 0)
            {
                if (cycleTotal is not null && lastIdleCycles > 0 && cycleTime >= lastIdleCycles)
                {
                    idleDelta = cycleTime - lastIdleCycles;
                    cycleTotal += idleDelta;
                }
                else cycleTotal = null;
                lastIdleCycles = cycleTime;
            }
            else
            {
                if (!states.TryGetValue(processId, out var state) || state.CreateTime != createTime)
                {
                    // A reused PID: the previous owner exited and took its last partial interval with it.
                    if (state is not null) replaced = true;
                    state = new ProcessState(createTime, nameBytes > 0 ? new string(namePointer, 0, nameBytes / 2) : "System");
                    states[processId] = state;
                    // Started after the previous snapshot: every counter began at zero inside this interval.
                    if (previousQueryFileTime > 0 && createTime > previousQueryFileTime) state.HasBaseline = true;
                }

                state.Generation = generation;
                var cpuTime = userTime + kernelTime;
                double busiestTicks = 0;
                var busiestThreadId = 0;
                long contextSwitchDelta = 0;
                var threads = entry + ProcessHeaderSize;
                for (var index = 0; index < threadCount; index++)
                {
                    var thread = threads + index * ThreadEntrySize;
                    var threadTime = *(long*)thread + *(long*)(thread + 0x08);
                    var threadCreateTime = *(long*)(thread + 0x10);
                    var threadId = (int)*(nint*)(thread + 0x30);
                    var switches = *(uint*)(thread + 0x40);
                    threadOwners.Add((threadId, processId, threadCreateTime));
                    // ThreadState 5 = Waiting, WaitReason 5 = Suspended.
                    if (*(uint*)(thread + 0x44) == 5 && *(uint*)(thread + 0x48) == 5)
                    {
                        suspendedThreads++;
                    }
                    if (state.HasBaseline)
                    {
                        // A thread unseen last sample was created since, so all of its time falls in this interval.
                        var previous = state.Threads.GetValueOrDefault(threadId);
                        var (delta, switchesDelta) = ThreadDeltas(threadTime, switches, threadCreateTime, previous);
                        if (delta > busiestTicks)
                        {
                            busiestTicks = delta;
                            busiestThreadId = threadId;
                        }

                        contextSwitchDelta += switchesDelta;
                    }

                    state.Threads[threadId] = new ThreadState(threadTime, switches, threadCreateTime, generation);
                }

                if (state.Threads.Count > threadCount)
                {
                    foreach (var stale in state.Threads.Where(pair => pair.Value.Generation != generation).Select(pair => pair.Key).ToList())
                    {
                        state.Threads.Remove(stale);
                    }
                }

                if (state.HasBaseline && elapsedTicks > 0)
                {
                    if (cycleTime >= state.CycleTime)
                    {
                        cycleDeltas.Add((results.Count, cycleTime - state.CycleTime));
                        cycleTotal += cycleTime - state.CycleTime;
                    }
                    results.Add(new ProcessSample(
                        processId,
                        state.Name,
                        CpuPercent(Math.Max(0, cpuTime - state.CpuTime), elapsedTicks, systemProcessorCount),
                        Math.Min(100, busiestTicks / elapsedTicks * 100),
                        busiestThreadId,
                        Math.Max(0, (double)(hardFaults - state.HardFaults)) / elapsedSeconds,
                        contextSwitchDelta / elapsedSeconds,
                        workingSet,
                        threadCount,
                        handleCount,
                        privateBytes,
                        createTime,
                        privateWorkingSet,
                        parentProcessId,
                        threadCount > 0 && suspendedThreads == threadCount,
                        cpuTime,
                        state.Identity ??= new(processId, createTime, state.Name))
                    {
                        SessionId = sessionId,
                        UserCpuPercent = CpuComponent(userTime, state.UserTime, elapsedTicks, systemProcessorCount),
                        KernelCpuPercent = CpuComponent(kernelTime, state.KernelTime, elapsedTicks, systemProcessorCount),
                        BusyCpuPercent = CpuPercent(Math.Max(0, cpuTime - state.CpuTime), elapsedTicks, systemProcessorCount),
                    });
                }

                state.CpuTime = cpuTime;
                state.CycleTime = cycleTime;
                state.UserTime = userTime;
                state.KernelTime = kernelTime;
                state.HardFaults = hardFaults;
                state.HasBaseline = true;
            }

            if (next == 0)
            {
                break;
            }

            entry += next;
        }

        var exited = replaced;
        foreach (var stale in states.Where(pair => pair.Value.Generation != generation).Select(pair => pair.Key).ToList())
        {
            states.Remove(stale);
            exited = true;
        }

        BusyPercent = null;
        if (cycleTotal is > 0 and var observed && elapsedSeconds > 0)
        {
            var (total, calibration) = CycleTotal(observed, elapsedSeconds * systemProcessorCount, cyclesPerProcessorSecond, exited);
            cyclesPerProcessorSecond = calibration;
            BusyPercent = Math.Clamp((total - idleDelta) / total * 100, 0, 100);
            foreach (var (index, delta) in cycleDeltas)
            {
                var sample = results[index];
                var precise = Math.Min(100, delta / (double)total * 100);
                var (user, kernel) = SplitByTime(precise, sample.UserCpuPercent, sample.KernelCpuPercent);
                results[index] = sample with { CpuPercent = precise, UserCpuPercent = user, KernelCpuPercent = kernel, BusyCpuPercent = precise };
            }
        }

        return results;
    }

    internal const double CycleShortfallTolerance = 0.98;

    /// <summary>
    /// Exited processes (including ones that started and exited between samples) take their cycles with them, so the observed
    /// total can only undercount. The reference cycle rate is steady, so a calibrated floor restores the missing busy cycles.
    /// Short intervals never pull the calibration down; only clean, full-looking intervals update it.
    /// </summary>
    internal static (double Total, double? Calibration) CycleTotal(double observed, double processorSeconds, double? calibrated, bool exited)
    {
        var rate = observed / processorSeconds;
        if (calibrated is not { } known) return (observed, exited ? null : rate);
        var shortfall = exited || rate < known * CycleShortfallTolerance;
        return shortfall ? (Math.Max(observed, known * processorSeconds), known) : (observed, known * 0.8 + rate * 0.2);
    }

    /// <summary>Tick-based user/kernel times only give the ratio; the cycle total sets the size. No ticks in the interval: ratio unknown.</summary>
    internal static (double? User, double? Kernel) SplitByTime(double total, double? user, double? kernel)
    {
        if (user is not { } u || kernel is not { } k) return (null, null);
        var sum = u + k;
        if (sum <= 0) return total <= 0 ? (0, 0) : (null, null);
        return (total * u / sum, total * k / sum);
    }

    /// <summary>Cycles spent in interrupts and DPCs on every logical processor, across all processor groups.</summary>
    private ulong? InterruptCycles()
    {
        ulong total = 0;
        var groups = GetActiveProcessorGroupCount();
        fixed (ulong* cycles = processorCycles)
        {
            for (ushort group = 0; group < groups; group++)
            {
                var count = GetActiveProcessorCount(group);
                if (count == 0 || count > processorCycles.Length) return null;
                var status = NativeMethods.NtQuerySystemInformationEx(NativeMethods.SystemProcessorCycleTimeInformation,
                    &group, sizeof(ushort), cycles, count * sizeof(ulong), out _);
                if (status != 0) return null;
                for (var index = 0; index < count; index++) total += cycles[index];
            }
        }
        return total;
    }

    internal static double CpuPercent(long cpuTimeDelta, double elapsedTicks, int processorCount) =>
        Math.Max(0, cpuTimeDelta) / (elapsedTicks * processorCount) * 100;

    internal static double? CpuComponent(long current, long previous, double elapsedTicks, int processorCount) =>
        previous >= 0 && current >= previous && elapsedTicks > 0 && double.IsFinite(elapsedTicks) && processorCount > 0
            ? CpuPercent(current - previous, elapsedTicks, processorCount) : null;

    internal static (long CpuTicks, long ContextSwitches) ThreadDeltas(
        long time, uint switches, long createTime, ThreadState previous)
    {
        // Windows can reuse a TID between snapshots, even within the same process lifetime.
        if (previous.CreateTime != createTime)
            return (Math.Max(0, time), switches);
        return (Math.Max(0, time - previous.Time), unchecked(switches - previous.ContextSwitches));
    }

    private static int GetSystemProcessorCount()
    {
        var count = GetActiveProcessorCount(AllProcessorGroups);
        return count is > 0 and <= int.MaxValue
            ? (int)count
            : throw new InvalidOperationException("Windows did not report an active logical processor count.");
    }

    private void Query()
    {
        while (true)
        {
            var status = NativeMethods.NtQuerySystemInformation(NativeMethods.SystemProcessInformation, (void*)buffer, capacity, out var needed);
            if (status == 0)
            {
                return;
            }

            if (status != NativeMethods.StatusInfoLengthMismatch)
            {
                throw new InvalidOperationException($"NtQuerySystemInformation(SystemProcessInformation) failed: 0x{status:X8}");
            }

            capacity = Math.Max(capacity * 2, needed + 256 * 1024);
            NativeMemory.Free((void*)buffer);
            buffer = (nint)NativeMemory.Alloc(capacity);
        }
    }

    public void Dispose()
    {
        if (buffer != 0)
        {
            NativeMemory.Free((void*)buffer);
            buffer = 0;
        }
    }

    internal readonly record struct ThreadState(long Time, uint ContextSwitches, long CreateTime, int Generation);

    private sealed class ProcessState(long createTime, string name)
    {
        public long CreateTime { get; } = createTime;
        public string Name { get; } = name;
        // One identity per process lifetime: recordings keep many seconds of per-process identities.
        public Recording.ProcessIdentity? Identity { get; set; }
        public Dictionary<int, ThreadState> Threads { get; } = [];
        public long CpuTime { get; set; }
        public ulong CycleTime { get; set; }
        public long UserTime { get; set; }
        public long KernelTime { get; set; }
        public uint HardFaults { get; set; }
        public bool HasBaseline { get; set; }
        public int Generation { get; set; }
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetActiveProcessorCount(ushort groupNumber);

    [DllImport("kernel32.dll")]
    private static extern ushort GetActiveProcessorGroupCount();
}
