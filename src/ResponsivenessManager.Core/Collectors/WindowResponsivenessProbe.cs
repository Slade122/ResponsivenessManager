using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ResponsivenessManager.Core.Collectors;

public sealed record WindowResponse(int ProcessId, double ResponseMs, bool Hung, bool Available = true, int? Error = null)
{
    public bool WindowsReportedHung { get; init; }
    public UiProbeIdentity? UiProbe { get; init; }
    public long StartTimestamp { get; init; }
    public long EndTimestamp { get; init; }
}

/// <summary>
/// Measures how long each process's UI threads take to process a WM_NULL, not end-to-end input latency.
/// Probes run in parallel so one hung thread cannot delay the others.
/// </summary>
public static unsafe class WindowResponsivenessProbe
{
    public const uint TimeoutMs = 500;

    public static int ForegroundProcessId()
    {
        var window = NativeMethods.GetForegroundWindow();
        if (window == 0)
        {
            return 0;
        }

        NativeMethods.GetWindowThreadProcessId(window, out var processId);
        return (int)processId;
    }

    /// <summary>Whether the process has a top-level window that is visible, not minimized and not cloaked (other desktop, suspended UWP).</summary>
    public static bool HasShownWindow(int processId)
    {
        var collected = new List<nint>(256);
        var handle = GCHandle.Alloc(collected);
        try
        {
            NativeMethods.EnumWindows(&Collect, GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }

        foreach (var window in collected)
        {
            if (NativeMethods.GetWindowThreadProcessId(window, out var owner) == 0 || owner != (uint)processId ||
                NativeMethods.IsWindowVisible(window) == 0 || NativeMethods.IsIconic(window) != 0)
            {
                continue;
            }

            if (NativeMethods.DwmGetWindowAttribute(window, NativeMethods.DwmwaCloaked, out var cloaked, sizeof(int)) == 0 && cloaked != 0)
            {
                continue;
            }

            return true;
        }

        return false;
    }

    /// <summary>Bounds probes for apps with many window threads (Explorer, browsers); one hung thread is enough to report.</summary>
    public const int MaxThreadsPerProcess = 8;

    /// <summary>Probes one visible window per UI thread and reports each process's least responsive thread.</summary>
    public static IReadOnlyDictionary<int, WindowResponse> Probe(int excludeProcessId)
    {
        var windows = UiThreadWindows(excludeProcessId);
        var results = new WindowResponse[windows.Count];
        Parallel.For(0, windows.Count, new ParallelOptions { MaxDegreeOfParallelism = 16 }, index =>
        {
            var (window, processId) = windows[index];
            results[index] = Measure(window, processId);
        });

        return results.GroupBy(result => result.ProcessId).ToDictionary(group => group.Key, group => Worst(group.ToArray()));
    }

    internal static WindowResponse Worst(IReadOnlyList<WindowResponse> threads)
    {
        var measured = threads.Where(result => result.Available).ToArray();
        return measured.Length == 0 ? threads[0]
            : measured.OrderByDescending(result => result.Hung).ThenByDescending(result => result.ResponseMs).First();
    }

    internal static WindowResponse Measure(nint window, int processId)
    {
        var thread = NativeMethods.GetWindowThreadProcessId(window, out var owner);
        if (owner != (uint)processId || thread == 0)
        {
            Trace.WriteLine($"UI response probe unavailable for PID {processId}: window was destroyed or changed owner.");
            return new WindowResponse(processId, 0, false, Available: false,
                Error: owner == 0 ? NativeMethods.ErrorInvalidWindowHandle : null);
        }
        var identity = new UiProbeIdentity(window.ToInt64(), (int)thread);
        var startTimestamp = 0L;
        var endTimestamp = 0L;
        WindowResponse Verify(WindowResponse response)
        {
            var currentThread = NativeMethods.GetWindowThreadProcessId(window, out var currentOwner);
            if (currentThread == thread && currentOwner == owner) return response with
            {
                UiProbe = identity, StartTimestamp = startTimestamp, EndTimestamp = endTimestamp,
            };
            Trace.WriteLine($"UI response probe unavailable for PID {processId}: window ownership changed during measurement.");
            return new(processId, 0, false, Available: false, Error: NativeMethods.ErrorInvalidWindowHandle);
        }

        if (NativeMethods.IsHungAppWindow(window) != 0)
        {
            return Verify(new WindowResponse(processId, TimeoutMs, true) { WindowsReportedHung = true });
        }

        var start = Stopwatch.GetTimestamp();
        startTimestamp = Recording.EventClock.FromCounter(start);
        var ok = NativeMethods.SendMessageTimeout(window, NativeMethods.WmNull, 0, 0, NativeMethods.SmtoAbortIfHung, TimeoutMs, out _);
        endTimestamp = Recording.EventClock.Now;
        var error = ok == 0 ? Marshal.GetLastPInvokeError() : 0;
        var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (ok == 0 && (error == NativeMethods.ErrorTimeout || error == 0 && elapsed >= TimeoutMs))
        {
            return Verify(new WindowResponse(processId, Math.Max(elapsed, TimeoutMs), true));
        }

        if (ok == 0)
        {
            Trace.WriteLine($"UI response probe unavailable for PID {processId}: Win32 error {error}.");
            return Verify(new WindowResponse(processId, 0, false, Available: false, Error: error));
        }

        return Verify(new WindowResponse(processId, elapsed, false));
    }

    private static List<(nint Window, int ProcessId)> UiThreadWindows(int excludeProcessId)
    {
        var collected = new List<nint>(256);
        var handle = GCHandle.Alloc(collected);
        try
        {
            NativeMethods.EnumWindows(&Collect, GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }

        var candidates = new List<(nint Window, uint Thread, int ProcessId, bool Owned)>();
        foreach (var window in collected)
        {
            if (NativeMethods.IsWindowVisible(window) == 0)
            {
                continue;
            }

            if (NativeMethods.DwmGetWindowAttribute(window, NativeMethods.DwmwaCloaked, out var cloaked, sizeof(int)) == 0 && cloaked != 0)
            {
                continue;
            }

            var thread = NativeMethods.GetWindowThreadProcessId(window, out var owner);
            if (thread != 0 && owner != 0 && owner != excludeProcessId)
            {
                candidates.Add((window, thread, (int)owner, NativeMethods.GetWindow(window, NativeMethods.GwOwner) != 0));
            }
        }

        return SelectPerThread(candidates);
    }

    /// <summary>
    /// One window per UI thread, in z-order, capped per process. Owned windows (dialogs, tool windows) count: a modal
    /// dialog's thread can hang while the main window's does not. A thread's unowned window wins over its owned ones.
    /// </summary>
    internal static List<(nint Window, int ProcessId)> SelectPerThread(IEnumerable<(nint Window, uint Thread, int ProcessId, bool Owned)> candidates)
    {
        var byThread = new Dictionary<uint, (nint Window, int ProcessId, bool Owned)>();
        var order = new List<uint>();
        var threadsPerProcess = new Dictionary<int, int>();
        foreach (var (window, thread, processId, owned) in candidates)
        {
            if (byThread.TryGetValue(thread, out var existing))
            {
                if (existing.Owned && !owned) byThread[thread] = (window, processId, false);
                continue;
            }

            if (threadsPerProcess.GetValueOrDefault(processId) >= MaxThreadsPerProcess)
            {
                continue;
            }

            threadsPerProcess[processId] = threadsPerProcess.GetValueOrDefault(processId) + 1;
            byThread[thread] = (window, processId, owned);
            order.Add(thread);
        }

        return order.Select(thread => (byThread[thread].Window, byThread[thread].ProcessId)).ToList();
    }

    [UnmanagedCallersOnly]
    private static int Collect(nint window, nint parameter)
    {
        ((List<nint>)GCHandle.FromIntPtr(parameter).Target!).Add(window);
        return 1;
    }
}
