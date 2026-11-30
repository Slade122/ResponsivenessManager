using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ResponsivenessManager.Core.Collectors;

public readonly record struct CpuGap(int Cpu, long StartTicks, double DurationUs);

public sealed record CpuGapSummary(int Gaps, int ExplainedByInterrupts, int Unexplained,
    double WorstUnexplainedUs, double UnexplainedPerMinute, double ObservedMs,
    IReadOnlyDictionary<int, int> UnexplainedByCpu, IReadOnlyList<CpuGap> WorstUnexplained);

/// <summary>
/// Samples interruptions of a pinned TIME_CRITICAL thread without changing system timer resolution.
/// Unexplained gaps are not proof of firmware/hypervisor activity: higher-priority real-time threads,
/// managed-runtime suspension and unrecorded/expired interrupts can also interrupt the probe.
/// CPU numbers are group-major (the sum of preceding groups' active processors plus group-local index).
/// Default exposure is approximately 1% of one core, not continuous coverage of every processor.
/// </summary>
public sealed class CpuGapProbe : IDisposable
{
    private const int MaximumGaps = 10000;
    private static readonly long RetentionTicks = TimeSpan.FromSeconds(60).Ticks;
    private readonly object lifecycle = new();
    private readonly object historyGate = new();
    private readonly ManualResetEvent stopping = new(false);
    private readonly CpuGap[] history = new CpuGap[MaximumGaps];
    private readonly Queue<SpinWindow> observations = new();
    private readonly int intervalMs;
    private readonly int burstMs;
    private readonly double gapThresholdUs;
    private Thread? thread;
    private int historyStart;
    private int historyCount;
    private bool disposed;
    private volatile bool running;

    public CpuGapProbe(int intervalMs = 200, int burstMs = 2, double gapThresholdUs = 50)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(burstMs, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(intervalMs, (long)burstMs + 1);
        if (!double.IsFinite(gapThresholdUs) || gapThresholdUs <= 0)
            throw new ArgumentOutOfRangeException(nameof(gapThresholdUs));
        this.intervalMs = intervalMs;
        this.burstMs = burstMs;
        this.gapThresholdUs = gapThresholdUs;
    }

    public bool Running => running;

    public void Start()
    {
        lock (lifecycle)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (running) return;
            thread?.Join();
            stopping.Reset();
            using var started = new ManualResetEventSlim();
            Exception? startupError = null;
            thread = new Thread(() => Run(started, error => startupError = error))
            {
                IsBackground = true,
                Name = "CPU gap probe",
            };
            thread.Start();
            started.Wait();
            if (startupError is not null)
            {
                thread.Join();
                throw new InvalidOperationException("Unable to start the CPU gap probe.", startupError);
            }
        }
    }

    public void Stop()
    {
        lock (lifecycle) StopCore();
    }

    private void StopCore()
    {
        if (disposed) return;
        stopping.Set();
        thread?.Join();
        thread = null;
        running = false;
    }

    public IReadOnlyList<CpuGap> GapsBetween(long startTicks, long endTicks)
    {
        lock (historyGate)
        {
            var now = DateTime.Now.Ticks;
            Prune(now);
            startTicks = Math.Max(startTicks, now - RetentionTicks);
            endTicks = Math.Min(endTicks, now);
            var result = new List<CpuGap>();
            for (var index = 0; index < historyCount; index++)
            {
                var gap = history[(historyStart + index) % MaximumGaps];
                if (gap.StartTicks >= startTicks && gap.StartTicks <= endTicks) result.Add(gap);
            }
            var observed = ObservedCore(startTicks, endTicks);
            return new GapSnapshot(result.ToArray(), observed.Milliseconds, observed.WallMilliseconds);
        }
    }

    public double ObservedMsBetween(long startTicks, long endTicks)
    {
        lock (historyGate)
        {
            var now = DateTime.Now.Ticks;
            Prune(now);
            return ObservedCore(Math.Max(startTicks, now - RetentionTicks), Math.Min(endTicks, now)).Milliseconds;
        }
    }

    /// <summary>
    /// Interrupt coverage is the union of same-CPU DPC/ISR intervals, with 20 microseconds edge slack.
    /// Pass the original GapsBetween snapshot to preserve exposure and per-wall-minute rate metadata.
    /// Arbitrary lists have unknown exposure/rate, represented by zero (including an empty list).
    /// Interrupt history must cover the requested window; the collector normally retains only 15 seconds.
    /// </summary>
    public static CpuGapSummary Classify(IReadOnlyList<CpuGap> gaps, IReadOnlyList<TimedKernelEvent> interrupts)
    {
        ArgumentNullException.ThrowIfNull(gaps);
        ArgumentNullException.ThrowIfNull(interrupts);
        var intervalsByCpu = interrupts
            .Where(item => item.Kind is KernelEventKind.Dpc or KernelEventKind.Isr && item.EndTicks > item.StartTicks)
            .GroupBy(item => item.Cpu)
            .ToDictionary(group => group.Key, group => group.OrderBy(item => item.StartTicks).ToArray());
        var unexplained = new List<CpuGap>();
        foreach (var gap in gaps)
        {
            var durationTicks = gap.DurationUs * TimeSpan.TicksPerMicrosecond;
            double coveredTicks = 0;
            double coveredUntil = 0;
            if (intervalsByCpu.TryGetValue(gap.Cpu, out var intervals))
            {
                foreach (var interrupt in intervals)
                {
                    var start = Math.Max(0, interrupt.StartTicks - gap.StartTicks - 200);
                    var end = Math.Min(durationTicks, interrupt.EndTicks - gap.StartTicks + 200);
                    if (start >= durationTicks) break;
                    if (end <= coveredUntil) continue;
                    coveredTicks += Math.Max(0, end - Math.Max(start, coveredUntil));
                    coveredUntil = end;
                }
            }
            if (durationTicks <= 0 || coveredTicks < durationTicks * 0.5) unexplained.Add(gap);
        }
        var snapshot = gaps as GapSnapshot;
        return new(gaps.Count, gaps.Count - unexplained.Count, unexplained.Count,
            unexplained.Count == 0 ? 0 : unexplained.Max(gap => gap.DurationUs),
            snapshot is { WallMilliseconds: > 0 } ? unexplained.Count * 60000.0 / snapshot.WallMilliseconds : 0,
            snapshot?.ObservedMilliseconds ?? 0,
            unexplained.GroupBy(gap => gap.Cpu).ToDictionary(group => group.Key, group => group.Count()),
            unexplained.OrderByDescending(gap => gap.DurationUs).Take(10).ToArray());
    }

    private void Run(ManualResetEventSlim started, Action<Exception> startupFailed)
    {
        nint timer = 0;
        var startupComplete = false;
        try
        {
            timer = CreateWaitableTimerExW(0, null, 0x2, 0x00100002);
            if (timer == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            var handles = new[] { stopping.SafeWaitHandle.DangerousGetHandle(), timer };
            var processors = new List<(ushort Group, int Local, int Cpu)>();
            for (ushort group = 0; group < GetActiveProcessorGroupCount(); group++)
            {
                var count = GetActiveProcessorCount(group);
                if (count == uint.MaxValue || count == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
                for (var local = 0; local < count; local++) processors.Add((group, local, processors.Count));
            }
            if (processors.Count == 0) throw new InvalidOperationException("No active processors.");
            var nativeThread = GetCurrentThread();
            if (!SetThreadPriority(nativeThread, 15)) throw new Win32Exception(Marshal.GetLastWin32Error());
            var pending = new CpuGap[MaximumGaps];
            var nextProcessor = 0;
            while (true)
            {
                var cycleStart = Stopwatch.GetTimestamp();
                var processor = processors[nextProcessor];
                var affinity = new GroupAffinity { Mask = (nuint)1 << processor.Local, Group = processor.Group };
                if (!SetThreadGroupAffinity(nativeThread, in affinity, out _))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                if (!startupComplete)
                {
                    running = true;
                    startupComplete = true;
                    started.Set();
                }
                if (!Wait(timer, handles, 1)) break;
                RunBurst(processor.Cpu, pending);
                nextProcessor = (nextProcessor + 1) % processors.Count;
                var remainingMs = intervalMs - Stopwatch.GetElapsedTime(cycleStart).TotalMilliseconds;
                if (!Wait(timer, handles, Math.Max(1, remainingMs))) break;
            }
        }
        catch (Exception error)
        {
            if (!startupComplete) startupFailed(error);
        }
        finally
        {
            running = false;
            if (timer != 0) CloseHandle(timer);
            if (!startupComplete) started.Set();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void RunBurst(int cpu, CpuGap[] pending)
    {
        var localTicks = DateTime.Now.Ticks;
        var startQpc = Stopwatch.GetTimestamp();
        var endQpc = startQpc + (long)(burstMs * (double)Stopwatch.Frequency / 1000);
        var thresholdQpc = gapThresholdUs * Stopwatch.Frequency / 1000000;
        var ticksPerQpc = (double)TimeSpan.TicksPerSecond / Stopwatch.Frequency;
        var microsecondsPerQpc = 1000000.0 / Stopwatch.Frequency;
        var previousQpc = startQpc;
        var pendingCount = 0;
        long currentQpc;
        do
        {
            currentQpc = Stopwatch.GetTimestamp();
            var elapsed = currentQpc - previousQpc;
            if (elapsed >= thresholdQpc && pendingCount < pending.Length)
                pending[pendingCount++] = new(cpu, localTicks + (long)((previousQpc - startQpc) * ticksPerQpc),
                    elapsed * microsecondsPerQpc);
            previousQpc = currentQpc;
        } while (currentQpc < endQpc);
        var endTicks = localTicks + (long)((currentQpc - startQpc) * ticksPerQpc);
        lock (historyGate)
        {
            Prune(endTicks);
            for (var index = 0; index < pendingCount; index++)
            {
                if (historyCount == MaximumGaps)
                {
                    historyStart = (historyStart + 1) % MaximumGaps;
                    historyCount--;
                }
                history[(historyStart + historyCount++) % MaximumGaps] = pending[index];
            }
            observations.Enqueue(new(localTicks, endTicks));
        }
    }

    private static bool Wait(nint timer, nint[] handles, double milliseconds)
    {
        var dueTime = -(long)Math.Ceiling(milliseconds * TimeSpan.TicksPerMillisecond);
        if (!SetWaitableTimerEx(timer, in dueTime, 0, 0, 0, 0, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        var result = WaitForMultipleObjects(2, handles, false, uint.MaxValue);
        if (result > 1) throw new Win32Exception(Marshal.GetLastWin32Error());
        return result == 1;
    }

    private void Prune(long nowTicks)
    {
        var cutoff = nowTicks - RetentionTicks;
        while (historyCount > 0 && history[historyStart].StartTicks < cutoff)
        {
            historyStart = (historyStart + 1) % MaximumGaps;
            historyCount--;
        }
        while (observations.TryPeek(out var window) && window.EndTicks < cutoff) observations.Dequeue();
    }

    private (double Milliseconds, double WallMilliseconds) ObservedCore(long startTicks, long endTicks)
    {
        if (endTicks <= startTicks) return default;
        double ticks = 0;
        long first = long.MaxValue;
        long last = long.MinValue;
        foreach (var window in observations)
        {
            var start = Math.Max(startTicks, window.StartTicks);
            var end = Math.Min(endTicks, window.EndTicks);
            if (end <= start) continue;
            ticks += end - start;
            first = Math.Min(first, start);
            last = Math.Max(last, end);
        }
        return (ticks / TimeSpan.TicksPerMillisecond,
            last > first ? (last - first) / (double)TimeSpan.TicksPerMillisecond : 0);
    }

    public void Dispose()
    {
        lock (lifecycle)
        {
            if (disposed) return;
            StopCore();
            stopping.Dispose();
            disposed = true;
        }
    }

    private readonly record struct SpinWindow(long StartTicks, long EndTicks);

    private sealed class GapSnapshot(CpuGap[] gaps, double observedMilliseconds, double wallMilliseconds) : IReadOnlyList<CpuGap>
    {
        public double ObservedMilliseconds { get; } = observedMilliseconds;
        public double WallMilliseconds { get; } = wallMilliseconds;
        public int Count => gaps.Length;
        public CpuGap this[int index] => gaps[index];
        public IEnumerator<CpuGap> GetEnumerator() => ((IEnumerable<CpuGap>)gaps).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => gaps.GetEnumerator();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GroupAffinity
    {
        public nuint Mask;
        public ushort Group;
        public ushort Reserved0;
        public ushort Reserved1;
        public ushort Reserved2;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CreateWaitableTimerExW(nint attributes, string? name, uint flags, uint access);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimerEx(nint timer, in long dueTime, int period, nint completion, nint argument, nint wakeContext, uint tolerableDelay);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForMultipleObjects(uint count, nint[] handles, [MarshalAs(UnmanagedType.Bool)] bool waitAll, uint milliseconds);
    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentThread();
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadPriority(nint thread, int priority);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadGroupAffinity(nint thread, in GroupAffinity affinity, out GroupAffinity previousAffinity);
    [DllImport("kernel32.dll")]
    private static extern ushort GetActiveProcessorGroupCount();
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetActiveProcessorCount(ushort group);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);
}


