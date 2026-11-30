using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Improvements;
using ResponsivenessManager.Core.Recording;
using Xunit.Abstractions;

namespace ResponsivenessManager.Tests;

[Collection("Native wait probes")]
public sealed class ControlledResponseTests(ITestOutputHelper output)
{
    [Fact]
    public async Task InterleavedCoreMonitoringReportsActualObserverCostWithoutClaimingAnOptimization()
    {
        NativeCollectorCollection.RequireUnusedRoutineSessions();
        await using var window = await ControlledWindow.StartAsync();
        using var process = Process.GetCurrentProcess();
        var results = new List<(bool Enabled, double Cpu, double Median, double P90, int Samples, int Processes)>();
        double MeasureResponse()
        {
            var response = WindowResponsivenessProbe.Measure(window.Handle, process.Id);
            Assert.True(response.Available, $"Interleaved native UI response unavailable: {response.Error}");
            Assert.False(response.Hung);
            return response.ResponseMs;
        }
        for (var index = 0; index < 50; index++)
        {
            MeasureResponse();
            process.Refresh();
            _ = process.TotalProcessorTime;
            await Task.Delay(100);
        }
        foreach (var enabled in new[] { false, true, true, false, false, true })
        {
            MonitorSnapshot? latest = null;
            using var engine = enabled ? new MonitorEngine() : null;
            if (engine is not null)
            {
                engine.SnapshotReady += snapshot => Volatile.Write(ref latest, snapshot);
                engine.Start();
            }
            await Task.Delay(2500);
            if (engine is not null)
            {
                var snapshot = Volatile.Read(ref latest);
                Assert.NotNull(snapshot);
                Assert.True(snapshot.Status.KernelTracing, snapshot.Status.KernelError);
            }
            var responses = new List<double>();
            process.Refresh();
            var cpu = process.TotalProcessorTime;
            var timer = Stopwatch.StartNew();
            for (var index = 0; index < 80; index++)
            {
                var due = TimeSpan.FromMilliseconds((index + 1) * 100) - timer.Elapsed;
                if (due > TimeSpan.Zero) await Task.Delay(due);
                responses.Add(MeasureResponse());
            }
            process.Refresh();
            var cpuPercent = (process.TotalProcessorTime - cpu).TotalMilliseconds / timer.Elapsed.TotalMilliseconds * 100;
            var ordered = responses.Order().ToArray();
            var last = Volatile.Read(ref latest);
            if (enabled)
            {
                Assert.NotNull(last);
                Assert.True(last.Status.KernelTracing, last.Status.KernelError);
                Assert.Equal(0, last.Status.EventsLost);
            }
            results.Add((enabled, cpuPercent, ordered[ordered.Length / 2],
                ordered[(int)Math.Ceiling(ordered.Length * 0.9) - 1], responses.Count, last?.Processes.Count ?? 0));
            output.WriteLine($"Core monitoring {(enabled ? "on" : "off")}: {timer.Elapsed.TotalSeconds:0.00}s, " +
                $"{cpuPercent:0.00}% of one CPU core, native UI median {ordered[ordered.Length / 2]:0.00} ms, " +
                $"p90 {ordered[(int)Math.Ceiling(ordered.Length * 0.9) - 1]:0.00} ms, " +
                $"{responses.Count} response probes, {last?.Processes.Count ?? 0} collected processes, " +
                $"events lost {last?.Status.EventsLost.ToString() ?? "not collected"}.");
        }
        Assert.Equal(3, results.Count(result => result.Enabled));
        Assert.Equal(3, results.Count(result => !result.Enabled));
        var off = results.Where(result => !result.Enabled).ToArray();
        var on = results.Where(result => result.Enabled).ToArray();
        output.WriteLine($"Interleaved off/on/on/off/off/on: average one-core CPU {off.Average(result => result.Cpu):0.00}% off -> " +
            $"{on.Average(result => result.Cpu):0.00}% on; mean block UI median {off.Average(result => result.Median):0.00} -> " +
            $"{on.Average(result => result.Median):0.00} ms; mean block p90 {off.Average(result => result.P90):0.00} -> " +
            $"{on.Average(result => result.P90):0.00} ms. " +
            "Actual core collectors against one hidden native test window, with the machine's complete observed process population. " +
            "Fifty preliminary native response probes, two-and-a-half-second per-block startup exclusion and eight-second blocks; UI/recording and diagnostic trace cost are not included. " +
            "Same-process measurement includes the fixture/test host and runtime activity; changing system load remains uncontrolled. " +
            "This is observer-cost characterization, not before/after code optimization, broad workload certification or a statistical causal estimate.");
    }

    [Fact]
    public async Task RollingEventLogDistinguishesNativeRunningAndWaitingInsideActualProbeWindows()
    {
        NativeCollectorCollection.RequireUnusedRoutineSessions();
        using var process = Process.GetCurrentProcess();
        var subject = new ProcessIdentity(process.Id, process.StartTime.ToFileTime(), process.ProcessName + ".exe");
        await using var window = await ControlledWindow.StartAsync();
        using var collector = new KernelTraceCollector();
        collector.Start();
        Assert.True(collector.Running, collector.Error);
        var captured = new List<ResponseEventWindow>();
        async Task Sample()
        {
            var response = WindowResponsivenessProbe.Measure(window.Handle, process.Id);
            Assert.True(response.Available);
            var row = new ProcessRow(process.Id, subject.Name, 0, 0, response.ResponseMs, response.Hung,
                0, 0, null, null, 0, 1000, true, CreateTime: subject.CreateTime) { UiProbe = response.UiProbe };
            var log = collector.CaptureEventLog([row], new Dictionary<int, WindowResponse> { [process.Id] = response },
                [], collector.Drain().EventsLost);
            Assert.True(log.IsValid());
            captured.AddRange(log.Windows);
            await Task.Delay(1000);
        }
        window.DelayMilliseconds = 100;
        for (var index = 0; index < 5; index++) await Sample();
        // A 100 ms busy check can exceed the bounded scheduler-interval budget on a busy machine.
        window.DelayMilliseconds = 20;
        window.CpuWork = true;
        for (var index = 0; index < 5; index++) await Sample();
        var valid = captured.Where(item => item.Complete).ToArray();
        output.WriteLine($"Native event windows: {captured.Count}, covered: {valid.Length}");
        foreach (var item in captured)
            output.WriteLine($"Actual check {(item.End - item.Start) / 10000.0:0.00} ms; " +
                string.Join(", ", item.Scheduler.GroupBy(interval => interval.State)
                    .Select(group => $"{group.Key} {group.Sum(interval => interval.End - interval.Start) / 10000.0:0.00} ms")) +
                $"; {item.Coverage}");
        Assert.Contains(valid, item => item.Scheduler.Where(interval => interval.State == SchedulerState.Waiting)
            .Sum(interval => interval.End - interval.Start) > (item.End - item.Start) * 0.7);
        Assert.Contains(valid, item => item.Scheduler.Where(interval => interval.State == SchedulerState.Running)
            .Sum(interval => interval.End - interval.Start) > (item.End - item.Start) * 0.7);
        Assert.All(valid, item => Assert.Equal(subject, item.Thread.Subject));
        output.WriteLine("Owned fixture verifies scheduler-state attribution only; this is not a real-app performance improvement.");
    }

    [Fact]
    public async Task NativeWakeContextFollowsTheActualSignallingWorkerRatherThanTheBusiestThread()
    {
        NativeCollectorCollection.RequireUnusedRoutineSessions();
        using var process = Process.GetCurrentProcess();
        var subject = new ProcessIdentity(process.Id, process.StartTime.ToFileTime(), process.ProcessName + ".exe");
        await using var window = await ControlledWindow.StartAsync();
        window.DependencyWait = true;
        using var stop = new CancellationTokenSource();
        var workerId = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            workerId.SetResult((int)GetCurrentThreadId());
            while (!stop.IsCancellationRequested)
                if (window.DependencyEntered.WaitOne(50))
                {
                    Thread.Sleep(40);
                    window.DependencyReleased.Set();
                }
        }) { IsBackground = true, Name = "Owned signal dependency fixture" };
        worker.Start();
        var sourceId = await workerId.Task;
        var captured = new List<ResponseEventWindow>();
        try
        {
            using var collector = new KernelTraceCollector();
            collector.Start();
            Assert.True(collector.Running, collector.Error);
            for (var index = 0; index < 9; index++)
            {
                var response = WindowResponsivenessProbe.Measure(window.Handle, process.Id);
                Assert.True(response.Available);
                var row = new ProcessRow(process.Id, subject.Name, 0, 0, response.ResponseMs, response.Hung,
                    0, 0, null, null, 0, 1000, true, CreateTime: subject.CreateTime) { UiProbe = response.UiProbe };
                var log = collector.CaptureEventLog([row], new Dictionary<int, WindowResponse> { [process.Id] = response },
                    [], collector.Drain().EventsLost);
                Assert.True(log.IsValid());
                captured.AddRange(log.Windows);
                await Task.Delay(1000);
            }
            var wakes = captured.SelectMany(item => item.Scheduler).Where(interval => interval.Wake is not null).ToArray();
            foreach (var item in captured)
                output.WriteLine($"Native wake window: {item.Complete}, {item.Scheduler.Count} intervals, " +
                    $"{item.Scheduler.Count(interval => interval.State == SchedulerState.Waiting)} waits; {item.Coverage}");
            foreach (var wake in wakes.Take(12))
                output.WriteLine($"Measured wake source PID {wake.Wake!.ProcessId}, thread {wake.Wake.ThreadId}; " +
                    $"verified {wake.Wake.Source is not null}; expected worker {sourceId}");
            foreach (var dependency in captured.SelectMany(item => item.WakeDependencies ?? []))
                output.WriteLine($"Followed thread {dependency.Wake.ThreadId}: complete={dependency.Complete}; " +
                    $"wait {(dependency.WaitEnd - dependency.WaitStart) / 10000.0:0.00} ms; " +
                    string.Join(", ", dependency.Scheduler.GroupBy(interval => interval.State).Select(group =>
                        $"{group.Key} {group.Sum(interval => interval.End - interval.Start) / 10000.0:0.00} ms")));
            Assert.Contains(wakes, interval => interval.Wake?.Source is { } source &&
                source.ThreadId == sourceId && source.Subject == subject);
            Assert.Contains(captured.SelectMany(item => item.WakeDependencies ?? []),
                dependency => dependency.Wake.Source?.ThreadId == sourceId && dependency.Complete);
            output.WriteLine("Owned fixture verifies the actual signalling thread and preceding scheduler coverage, not a real-app performance gain.");
        }
        finally
        {
            stop.Cancel();
            window.DependencyReleased.Set();
            Assert.True(await Task.Run(() => worker.Join(TimeSpan.FromSeconds(5))));
        }
    }

    private sealed class ControlledWindow : IAsyncDisposable
    {
        private readonly TaskCompletionSource<nint> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Thread thread;
        private readonly WindowProcedure procedure;
        private readonly nint affinity;
        public nint Handle { get; private set; }
        public volatile int DelayMilliseconds = 2;
        public volatile bool CpuWork;
        public volatile bool DependencyWait;
        public AutoResetEvent DependencyEntered { get; } = new(false);
        public AutoResetEvent DependencyReleased { get; } = new(false);

        private ControlledWindow(nint affinity)
        {
            this.affinity = affinity;
            procedure = Dispatch;
            thread = new Thread(Run) { IsBackground = true, Name = "Isolated response fixture" };
        }

        public static async Task<ControlledWindow> StartAsync(nint affinity = 0)
        {
            var window = new ControlledWindow(affinity);
            window.thread.Start();
            window.Handle = await window.ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            return window;
        }

        private void Run()
        {
            var name = "RmResponseTest-" + Guid.NewGuid().ToString("N");
            var instance = GetModuleHandle(null);
            var windowClass = new WindowClass { Procedure = procedure, Instance = instance, ClassName = name };
            var registered = false;
            try
            {
                if (affinity != 0 && SetThreadAffinityMask(GetCurrentThread(), affinity) == 0)
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                if (RegisterClass(ref windowClass) == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
                registered = true;
                var handle = CreateWindowEx(0, name, "Isolated responsiveness fixture", 0, 0, 0, 1, 1, 0, 0, instance, 0);
                if (handle == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
                ready.SetResult(handle);
                int status;
                while ((status = GetMessage(out var message, 0, 0, 0)) > 0) DispatchMessage(ref message);
                if (status < 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
            catch (Win32Exception exception)
            {
                ready.TrySetException(exception);
                Trace.WriteLine($"Isolated UI fixture failed: {exception}");
            }
            finally
            {
                if (registered) UnregisterClass(name, instance);
            }
        }

        private nint Dispatch(nint window, uint message, nuint wParam, nint lParam)
        {
            if (message == 0)
            {
                if (DependencyWait)
                {
                    DependencyEntered.Set();
                    DependencyReleased.WaitOne(400);
                    return 0;
                }
                var duration = DelayMilliseconds;
                if (CpuWork)
                {
                    var start = Stopwatch.GetTimestamp();
                    while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < duration) Thread.SpinWait(32);
                }
                else Thread.Sleep(duration);
                return 0;
            }
            if (message == 0x0010) { DestroyWindow(window); return 0; }
            if (message == 0x0002) { PostQuitMessage(0); return 0; }
            return DefWindowProc(window, message, wParam, lParam);
        }

        public async ValueTask DisposeAsync()
        {
            if (!PostMessage(Handle, 0x0010, 0, 0)) throw new Win32Exception(Marshal.GetLastPInvokeError());
            Assert.True(await Task.Run(() => thread.Join(TimeSpan.FromSeconds(5))), "Isolated UI thread did not shut down.");
            DependencyEntered.Dispose();
            DependencyReleased.Dispose();
            GC.KeepAlive(procedure);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint WindowProcedure(nint window, uint message, nuint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        public uint Style;
        public WindowProcedure Procedure;
        public int ClassExtra, WindowExtra;
        public nint Instance, Icon, Cursor, Background;
        public string? MenuName;
        public string ClassName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Window;
        public uint Id;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public int X, Y;
        public uint Private;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? name);
    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentThread();
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint SetThreadAffinityMask(nint thread, nint mask);
    [DllImport("user32.dll", EntryPoint = "RegisterClassW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClass(ref WindowClass windowClass);
    [DllImport("user32.dll", EntryPoint = "UnregisterClassW", CharSet = CharSet.Unicode)]
    private static extern bool UnregisterClass(string name, nint instance);
    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(uint extended, string className, string title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll", EntryPoint = "GetMessageW", SetLastError = true)]
    private static extern int GetMessage(out Message message, nint window, uint first, uint last);
    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static extern nint DispatchMessage(ref Message message);
    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
    private static extern nint DefWindowProc(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
    private static extern bool PostMessage(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int exitCode);
}
