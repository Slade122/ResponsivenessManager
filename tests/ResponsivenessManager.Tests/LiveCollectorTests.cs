using System.Diagnostics;
using Microsoft.Diagnostics.Tracing.Session;
using ResponsivenessManager.Core.Collectors;

namespace ResponsivenessManager.Tests;

/// <summary>Exercises the native collectors against the live machine.</summary>
[Collection("Native wait probes")]
public class LiveCollectorTests
{
    [Fact]
    public void ProcessSamplerFindsSpinningThread()
    {
        using var sampler = new ProcessSampler();
        sampler.Sample();
        using var stop = new CancellationTokenSource();
        var spinner = new Thread(() =>
        {
            while (!stop.IsCancellationRequested)
            {
            }
        });
        spinner.Start();
        Thread.Sleep(1000);
        var samples = sampler.Sample();
        stop.Cancel();
        spinner.Join();

        var self = samples.Single(sample => sample.ProcessId == Environment.ProcessId);
        using var process = Process.GetCurrentProcess();
        Assert.Equal(process.ProcessName + ".exe", self.Name, ignoreCase: true);
        Assert.InRange(self.BusiestThreadPercent, 70, 100);
        Assert.True(self.BusiestThreadId > 0);
        Assert.InRange(self.CpuPercent * Environment.ProcessorCount, 70, 400);
        Assert.InRange(self.ThreadCount, process.Threads.Count - 10, process.Threads.Count + 10);
        Assert.InRange(self.WorkingSetBytes, process.WorkingSet64 / 2, process.WorkingSet64 * 2);
        Assert.InRange(self.HandleCount, process.HandleCount / 2, process.HandleCount * 2);
        Assert.InRange(self.PrivateBytes, process.PrivateMemorySize64 / 2, process.PrivateMemorySize64 * 2);
        Assert.InRange(samples.Sum(sample => sample.CpuPercent), 0, 101);
        Assert.NotNull(self.UserCpuPercent);
        Assert.NotNull(self.KernelCpuPercent);
        Assert.Equal(self.CpuPercent, self.UserCpuPercent!.Value + self.KernelCpuPercent!.Value, 8);
        var processTime = process.TotalProcessorTime.Ticks;
        Assert.InRange(self.CpuTime, processTime / 2, processTime * 2);
    }

    [Theory]
    [InlineData("pid_1234_luid_0x00000000_0x0000D1F3_phys_0_eng_0_engtype_3D", 1234, "3D")]
    [InlineData("pid_88_luid_0x00000000_0x0000D1F3_phys_0_eng_12_engtype_VideoDecode", 88, "VideoDecode")]
    [InlineData("pid_77_luid_0x00000000_0x0000D1F3_phys_0", 77, null)]
    public void GpuCounterInstanceNamesParse(string instance, int pid, string? engine)
    {
        Assert.Equal(pid, GpuProcessCounters.ParsePid(instance));
        Assert.Equal(engine, GpuProcessCounters.EngineType(instance));
    }

    [Theory]
    [InlineData("pid_1234_luid_0x0_0xD1F3_phys_0_eng_0_engtype_3D", 0)]
    [InlineData("pid_1234_luid_0x0_0xD1F3_phys_12_eng_0_engtype_3D", 12)]
    [InlineData("pid_1234_luid_0x0_0xD1F3_eng_0_engtype_3D", null)]
    public void GpuCounterInstanceNamesParsePhysicalAdapter(string instance, int? adapterIndex) =>
        Assert.Equal(adapterIndex, GpuProcessCounters.PhysicalIndex(instance));

    [Theory]
    [InlineData("_Total")]
    [InlineData("pid_0_luid_0x0")]
    [InlineData("pid_x_luid")]
    public void GpuCounterIgnoresNonProcessInstances(string instance) => Assert.Null(GpuProcessCounters.ParsePid(instance));

    [Fact]
    public void GpuCountersSampleLiveMachine()
    {
        using var counters = new GpuProcessCounters();
        Assert.True(counters.Available);
        Thread.Sleep(500);
        var usage = counters.Sample();
        Assert.All(usage.Values, value => Assert.InRange(value.EnginePercent, 0, 1000));
        Assert.Contains(usage, pair => pair.Value.DedicatedBytes > 0);
    }

    [Fact]
    public void KernelTraceAttributesLoopbackTrafficToProcess()
    {
        if (TraceEventSession.IsElevated() != true)
        {
            return;
        }

        NativeCollectorCollection.RequireUnusedRoutineSessions();
        using var collector = new KernelTraceCollector();
        collector.Start();
        Assert.True(collector.Running, collector.Error);
        Thread.Sleep(1500);
        collector.Drain();

        const int Payload = 4 * 1024 * 1024;
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var server = Task.Run(() =>
        {
            using var accepted = listener.AcceptTcpClient();
            using var stream = accepted.GetStream();
            var buffer = new byte[64 * 1024];
            var total = 0;
            while (total < Payload)
            {
                total += stream.Read(buffer);
            }
        });
        using (var client = new System.Net.Sockets.TcpClient())
        {
            client.Connect(System.Net.IPAddress.Loopback, ((System.Net.IPEndPoint)listener.LocalEndpoint).Port);
            client.GetStream().Write(new byte[Payload]);
        }

        server.Wait();
        listener.Stop();
        Thread.Sleep(2500);
        var window = collector.Drain();
        Assert.True(window.Network.TryGetValue(Environment.ProcessId, out var self), "no network events for this process");
        Assert.True(Math.Abs(self.Sent - Payload) < Payload * 0.1 && Math.Abs(self.Received - Payload) < Payload * 0.1, $"sent {self.Sent:N0}, received {self.Received:N0}, expected {Payload:N0}");
    }

    [Fact]
    public void WindowProbeMeasuresExplorer()
    {
        var responses = WindowResponsivenessProbe.Probe(Environment.ProcessId);
        Assert.NotEmpty(responses);
        var explorer = Process.GetProcessesByName("explorer").Select(process => process.Id).FirstOrDefault(responses.ContainsKey);
        Assert.NotEqual(0, explorer);
        Assert.True(responses[explorer].Available);
        Assert.False(responses[explorer].Hung);
        Assert.InRange(responses[explorer].ResponseMs, 0, 500);
    }

    [Fact]
    public void ProbeSelectsOneWindowPerUiThreadAndReportsTheSlowest()
    {
        var selected = WindowResponsivenessProbe.SelectPerThread([
            (10, 1, 100, true), (11, 1, 100, false), (12, 1, 100, false), (20, 2, 100, true),
            .. Enumerable.Range(0, 12).Select(index => ((nint)(30 + index), (uint)(30 + index), 200, false)),
        ]);
        Assert.Equal([(11, 100), (20, 100)], selected.Where(item => item.ProcessId == 100));
        Assert.Equal(WindowResponsivenessProbe.MaxThreadsPerProcess, selected.Count(item => item.ProcessId == 200));

        var hung = new WindowResponse(100, 500, true);
        Assert.Same(hung, WindowResponsivenessProbe.Worst([new(100, 3, false), hung, new(100, 0, false, Available: false)]));
        Assert.Equal(40, WindowResponsivenessProbe.Worst([new(100, 3, false), new(100, 40, false)]).ResponseMs);
        Assert.False(WindowResponsivenessProbe.Worst([new(100, 0, false, Available: false)]).Available);
    }

    [Fact]
    public void InvalidWindowProbeIsUnavailableNotFastOrHung()
    {
        var response = WindowResponsivenessProbe.Measure(new nint(-1), Environment.ProcessId);
        Assert.False(response.Available);
        Assert.False(response.Hung);
        Assert.NotNull(response.Error);
    }

    [Fact]
    public void DriverResolverMapsKernel()
    {
        if (TraceEventSession.IsElevated() != true)
        {
            return;
        }

        var resolver = new DriverResolver();
        resolver.Reload();
        Assert.True(resolver.ModuleCount > 50);
    }

    [Fact]
    public void KernelTraceResolvesInterruptRoutinesToDrivers()
    {
        if (TraceEventSession.IsElevated() != true)
        {
            return;
        }

        NativeCollectorCollection.RequireUnusedRoutineSessions();
        using var collector = new KernelTraceCollector();
        collector.Start();
        Assert.True(collector.Running, collector.Error);
        Thread.Sleep(3000);
        var window = collector.Drain();
        Assert.True(window.EventCount > 100);
        Assert.NotEmpty(window.Routines);

        var resolver = new DriverResolver();
        resolver.Reload();
        var total = window.Routines.Values.Sum(stats => stats.DpcCount + stats.IsrCount);
        var unknown = window.Routines.Where(pair => resolver.Resolve(pair.Key).FileName == "unknown").Sum(pair => pair.Value.DpcCount + pair.Value.IsrCount);
        Assert.True(unknown < total * 0.02, $"{unknown}/{total} interrupts unresolved");
        Assert.Contains(window.Routines.Keys, routine => resolver.Resolve(routine).FileName.Equals("ntoskrnl.exe", StringComparison.OrdinalIgnoreCase));
    }
}
