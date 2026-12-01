using System.IO.Pipes;
using System.Text.Json;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Analysis;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Hardware;

namespace ResponsivenessManager.Tests;

public sealed class SystemTelemetryPublisherTests
{
    [Fact]
    public void ListenerShutdownDoesNotCaptureTheWindowSynchronizationContext()
    {
        var original = SynchronizationContext.Current;
        var context = new CountingContext();
        SystemTelemetryPublisher publisher;
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            publisher = new($"ResponsivenessManager.Tests.{Guid.NewGuid():N}");
        }
        finally { SynchronizationContext.SetSynchronizationContext(original); }
        publisher.Dispose();
        Assert.Equal(0, context.Posts);
    }

    private sealed class CountingContext : SynchronizationContext
    {
        internal int Posts;
        public override void Post(SendOrPostCallback callback, object? state)
        {
            Interlocked.Increment(ref Posts);
            ThreadPool.QueueUserWorkItem(_ => callback(state));
        }
    }

    [Fact]
    public void ExportPreservesSampleTimeAndDoesNotInventUnsupportedMeasurements()
    {
        var source = new OverlayTelemetry { SnapshotUptimeMs = 123, CpuLoadAvailable = true, CpuLoadPercent = 0 };
        var export = SystemTelemetryPublisher.Project(Snapshot(source));
        Assert.Equal(1, export.ProtocolVersion);
        Assert.Equal(123UL, export.SnapshotUptimeMs);
        Assert.True(export.CpuLoadAvailable);
        Assert.Equal(0, export.CpuLoadPercent);
        Assert.False(export.FpsAvailable);
        Assert.False(export.LatencyAvailable);
        Assert.False(export.UiResponseAvailable);
        Assert.False(export.GpuTemperatureAvailable);
    }

    [Fact]
    public void ExportUsesExactTargetGpuWithoutMixingAdaptersOrPowerUnits()
    {
        var selected = new WindowsGpuSample(new(2, "AMD GPU", 8L << 30, 0, "AMD", null), 0,
            new Dictionary<string, double?> { ["phys_0_eng_0_engtype_3D"] = 0 }, 0, 0)
        {
            Sensors =
            [
                new("GPU Core", "Temperature", 55, "C"),
                new("GPU 3D / 0", "Clock", 1500, "MHz"),
                new("GPU Power (% of limit)", "Load", 20, "%"),
            ],
        };
        var other = selected with { Adapter = selected.Adapter with { Luid = 1, Name = "NVIDIA GPU" }, LoadPercent = 99 };
        var row = Row() with { GpuAdapterLuid = 2 };
        var snapshot = Snapshot(new()) with { Target = Target(), Processes = [row], GpuAdapters = [other, selected] };
        var export = SystemTelemetryPublisher.Project(snapshot);
        Assert.Equal("AMD GPU", export.GpuAdapterName);
        Assert.True(export.GpuLoadAvailable);
        Assert.Equal(0, export.GpuLoadPercent);
        Assert.Equal(55, export.GpuTemperatureCelsius);
        Assert.Equal(1500, export.GpuClockMHz);
        Assert.Equal(20, export.GpuPowerPercent);
        var unknown = SystemTelemetryPublisher.Project(snapshot with { Processes = [row with { GpuAdapterLuid = null }] });
        Assert.False(unknown.GpuLoadAvailable);
        Assert.Null(unknown.GpuAdapterName);
    }

    [Fact]
    public void ExportRequiresFreshLosslessFramesAndMatchingUiIdentity()
    {
        var source = new OverlayTelemetry { FrameProcessId = 42, FrameSampleAgeMs = 100, SnapshotUptimeMs = 123 };
        var snapshot = Snapshot(source) with
        {
            Target = Target() with { Frames = new(100, 70, 10, 30, 1, 100) },
            Processes = [Row() with { UiProbe = new(1234, 10) }],
            Status = new(false, true, null, 0, 0, 0, 0)
            {
                TraceHealth = new(new(0, 0, 0, 0, null), new(0, 0, 0, 0, null), 0, 0, 0, true, true),
            },
        };
        var export = SystemTelemetryPublisher.Project(snapshot);
        Assert.True(export.FpsAvailable);
        Assert.Equal(100, export.Fps);
        Assert.True(export.UiResponseAvailable);
        Assert.Equal(0, export.UiResponseMs);
        Assert.Equal(1234UL, export.UiWindowHandle);
        Assert.False(export.LatencyAvailable);
        Assert.False(SystemTelemetryPublisher.Project(snapshot with { System = source with { FrameSampleAgeMs = 3000 } }).FpsAvailable);
        Assert.False(SystemTelemetryPublisher.Project(snapshot with { Processes = [Row()] }).UiResponseAvailable);
        var lost = snapshot.Status.TraceHealth!;
        Assert.False(SystemTelemetryPublisher.Project(snapshot with
        {
            Status = snapshot.Status with { TraceHealth = lost with { Present = lost.Present with { EventsLost = 1 } } },
        }).FpsAvailable);
    }

    [Fact]
    public async Task PipeExportsVersionedCamelCaseDataAndReconnectsWithoutACollector()
    {
        var name = $"ResponsivenessManager.Tests.{Guid.NewGuid():N}";
        using var publisher = new SystemTelemetryPublisher(name);
        publisher.Publish(Snapshot(new() { SnapshotUptimeMs = 123, MemoryAvailable = true, MemoryUsedGB = 12 }));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await using (var client = new NamedPipeClientStream(".", name, PipeDirection.In, PipeOptions.Asynchronous))
        {
            await client.ConnectAsync(timeout.Token);
            using var reader = new StreamReader(client);
            using var json = JsonDocument.Parse((await reader.ReadLineAsync(timeout.Token))!);
            Assert.Equal(1, json.RootElement.GetProperty("protocolVersion").GetInt32());
            Assert.Equal("Responsiveness Manager native collectors", json.RootElement.GetProperty("source").GetString());
            Assert.True(json.RootElement.GetProperty("memoryAvailable").GetBoolean());
            Assert.Equal(12, json.RootElement.GetProperty("memoryUsedGB").GetDouble());
        }
        publisher.Publish(Snapshot(new() { SnapshotUptimeMs = 124 }));
        while (publisher.Connected) await Task.Delay(25, timeout.Token);
        await using var reconnected = new NamedPipeClientStream(".", name, PipeDirection.In, PipeOptions.Asynchronous);
        await reconnected.ConnectAsync(timeout.Token);
        using var nextReader = new StreamReader(reconnected);
        using var next = JsonDocument.Parse((await nextReader.ReadLineAsync(timeout.Token))!);
        Assert.Equal(124UL, next.RootElement.GetProperty("snapshotUptimeMs").GetUInt64());
    }

    [Fact]
    public async Task PipeExportsOverlayContractWithNumericGpuIdentity()
    {
        var name = $"ResponsivenessManager.Tests.{Guid.NewGuid():N}";
        using var publisher = new SystemTelemetryPublisher(name);
        var gpu = new WindowsGpuSample(new(2, "GPU", 8L << 30, 0, "AMD", null), 0,
            new Dictionary<string, double?>(), 0, 0);
        var snapshot = Snapshot(new() { SnapshotUptimeMs = 9000, MemoryAvailable = true, MemoryUsedGB = 12 })
            with { GpuAdapters = [gpu] };
        publisher.Publish(snapshot);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await using var client = new NamedPipeClientStream(".", name, PipeDirection.In, PipeOptions.Asynchronous);
        await client.ConnectAsync(timeout.Token);
        using var reader = new StreamReader(client);
        var line = (await reader.ReadLineAsync(timeout.Token))!;
        using var json = JsonDocument.Parse(line);
        Assert.Equal(2UL, json.RootElement.GetProperty("gpuAdapterLuid").GetUInt64());
        var path = Environment.GetEnvironmentVariable("FRAMEOVERLAY_CONTRACT_FIXTURE");
        if (!string.IsNullOrEmpty(path)) await File.WriteAllTextAsync(path, line, timeout.Token);
    }

    [Fact]
    public async Task NonReadingClientCannotBlockPublishingOrShutdown()
    {
        var name = $"ResponsivenessManager.Tests.{Guid.NewGuid():N}";
        using var publisher = new SystemTelemetryPublisher(name);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await using var client = new NamedPipeClientStream(".", name, PipeDirection.In, PipeOptions.Asynchronous);
        await client.ConnectAsync(timeout.Token);
        while (!publisher.Connected) await Task.Delay(25, timeout.Token);
        publisher.Publish(Snapshot(new() { CpuSensorStatus = new string('x', 100000) }));
        while (publisher.Connected) await Task.Delay(25, timeout.Token);
        Assert.False(publisher.Connected);
        publisher.Publish(Snapshot(new() { SnapshotUptimeMs = 456 }));
        await using var next = new NamedPipeClientStream(".", name, PipeDirection.In, PipeOptions.Asynchronous);
        await next.ConnectAsync(timeout.Token);
        using var reader = new StreamReader(next);
        using var json = JsonDocument.Parse((await reader.ReadLineAsync(timeout.Token))!);
        Assert.Equal(456UL, json.RootElement.GetProperty("snapshotUptimeMs").GetUInt64());
    }

    [Fact]
    public async Task MultipleDisplaysReceiveTheSameSnapshotIndependently()
    {
        var name = $"ResponsivenessManager.Tests.{Guid.NewGuid():N}";
        using var publisher = new SystemTelemetryPublisher(name);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var first = new NamedPipeClientStream(".", name, PipeDirection.In, PipeOptions.Asynchronous);
        await using var second = new NamedPipeClientStream(".", name, PipeDirection.In, PipeOptions.Asynchronous);
        await Task.WhenAll(first.ConnectAsync(timeout.Token), second.ConnectAsync(timeout.Token));
        publisher.Publish(Snapshot(new() { SnapshotUptimeMs = 789 }));
        using var firstReader = new StreamReader(first);
        using var secondReader = new StreamReader(second);
        var lines = await Task.WhenAll(firstReader.ReadLineAsync(timeout.Token).AsTask(), secondReader.ReadLineAsync(timeout.Token).AsTask());
        Assert.NotNull(lines[0]);
        Assert.Equal(lines[0], lines[1]);
    }

    private static ProcessRow Row() => new(42, "target", 0, 0, 0, false, 0, 0, null, null, 0, 0, true);
    private static TargetSummary Target() => new(42, "target", true, null, null, null, null);
    private static MonitorSnapshot Snapshot(OverlayTelemetry source) =>
        new(DateTime.Now, null, source, 0, [], [], [], 0, new(Severity.Good, 0, "", "", []),
            new(false, false, null, 0, 0, 0, 0));
}
