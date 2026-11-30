using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using ResponsivenessManager.Core.Hardware;

namespace ResponsivenessManager.Core.Collectors;

/// <summary>Exports existing measurements to a display-only, same-user overlay. Never collects data.</summary>
internal sealed class SystemTelemetryPublisher : IDisposable
{
    internal const string PipeName = "ResponsivenessManager.Telemetry";
    private readonly List<NamedPipeServerStream> pipes = [];
    private readonly CancellationTokenSource cancellation = new();
    private readonly Task loop;
    private byte[]? latest;
    private string? error;

    internal SystemTelemetryPublisher(string pipeName = PipeName)
    {
        try
        {
            for (var index = 0; index < 8; index++)
                pipes.Add(new(pipeName, PipeDirection.Out, 8, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly |
                    (index == 0 ? PipeOptions.FirstPipeInstance : PipeOptions.None), 0, 16384));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            foreach (var pipe in pipes) pipe.Dispose();
            throw;
        }
        loop = Task.WhenAll(pipes.Select(RunAsync));
    }

    internal bool Connected => pipes.Any(pipe => pipe.IsConnected);
    internal string? Error => Volatile.Read(ref error);

    internal void Publish(MonitorSnapshot snapshot)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(Project(snapshot), OverlayJsonContext.Default.OverlayTelemetry);
        Array.Resize(ref data, data.Length + 1);
        data[^1] = (byte)'\n';
        Volatile.Write(ref latest, data);
    }

    private async Task RunAsync(NamedPipeServerStream pipe)
    {
        var token = cancellation.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                try
                {
                    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
                    byte[]? sent = null;
                    while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                    {
                        var data = Volatile.Read(ref latest);
                        if (data is null || ReferenceEquals(data, sent)) continue;
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                        timeout.CancelAfter(TimeSpan.FromSeconds(1));
                        await pipe.WriteAsync(data, timeout.Token).ConfigureAwait(false);
                        sent = data;
                    }
                }
                catch (Exception exception) when (exception is IOException ||
                    exception is OperationCanceledException && !token.IsCancellationRequested)
                {
                    Trace.WriteLine($"Overlay telemetry client disconnected or timed out: {exception.Message}");
                }
                finally
                {
                    if (!token.IsCancellationRequested) pipe.Disconnect();
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (token.IsCancellationRequested) { }
        catch (IOException exception)
        {
            Volatile.Write(ref error, exception.Message);
            Trace.WriteLine($"Overlay telemetry listener failed: {exception}");
        }
    }

    internal static OverlayTelemetry Project(MonitorSnapshot snapshot)
    {
        static double? Valid(double? value) => value is { } number && double.IsFinite(number) && number >= 0 ? number : null;
        var source = snapshot.System ?? new();
        var target = snapshot.Target;
        var row = target is null ? null : snapshot.Processes.FirstOrDefault(process => process.ProcessId == target.ProcessId && process.IsTarget);
        source = ProjectGpu(snapshot, source, row);
        var frames = source.FrameProcessId == target?.ProcessId && source.HasFreshFrameTiming &&
            snapshot.Status.TraceHealth is { PresentConsumerAlive: true, Present.Error: null, Present.EventsLost: 0, Present.RealTimeBuffersLost: 0 }
            ? target.Frames : null;
        var ui = Valid(row?.UiResponseMs);
        return source with
        {
            ProtocolVersion = 1,
            Source = SystemTelemetryCollector.NativeSource,
            UiProcessId = row is not null ? (uint)row.ProcessId : 0,
            UiWindowHandle = row?.UiProbe is { } probe ? unchecked((ulong)probe.WindowHandle) : 0,
            UiIdentityAvailable = row?.UiProbe is { IsValid: true },
            UiResponseAvailable = ui.HasValue && row?.UiProbe is { IsValid: true } && row.Hung == false,
            UiResponseMs = ui ?? 0,
            UiHung = row?.Hung == true,
            FpsAvailable = frames is not null,
            Fps = frames?.Fps ?? 0,
            OnePercentLowAvailable = frames is not null,
            OnePercentLowFps = frames?.OnePercentLowFps ?? 0,
            WorstFrameAvailable = frames is not null,
            WorstFrameMs = frames?.WorstMs ?? 0,
            HitchesAvailable = frames is not null,
            Hitches10s = frames?.Hitches ?? 0,
            FrameMetricsStatus = frames is not null ? "DXGI Present pacing, not displayed frames or input-to-photon latency."
                : "Waiting for a fresh, lossless selected-app DXGI Present stream.",
        };
    }

    internal static OverlayTelemetry ProjectGpu(MonitorSnapshot snapshot, OverlayTelemetry source, ProcessRow? row)
    {
        static double? Valid(double? value) => value is { } number && double.IsFinite(number) && number >= 0 ? number : null;
        var adapter = SelectGpu(snapshot, row);
        var vendor = adapter is null ? null : HardwareModelBuilder.MatchGpuSample(adapter.Adapter, snapshot.GpuStates,
            snapshot.GpuAdapters.Count(gpu => gpu.Adapter.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)));
        double? Sensor(string name, string kind) => Valid(adapter?.Sensors.FirstOrDefault(sensor => sensor.Name == name && sensor.Kind == kind)?.Value);
        var temperature = Sensor("GPU Core", "Temperature") ?? Valid(vendor?.TemperatureCelsius);
        var engineClock = adapter?.BusiestEngine is { } engine ? Sensor($"GPU {WindowsGpuSample.EngineLabel(engine.Key)}", "Clock") : null;
        var clock = engineClock ?? Sensor("GPU Core", "Clock") ?? Valid(vendor?.GraphicsClockMHz);
        var power = Sensor("GPU Power (% of limit)", "Load") ??
            (Valid(vendor?.PowerWatts) is { } watts && Valid(vendor?.PowerLimitWatts) is > 0 and var limit ? watts * 100 / limit : null);
        var fan = Sensor("GPU Fan", "Fan");
        return source with
        {
            GpuAdapterName = adapter?.Adapter.Name,
            GpuAdapterLuid = adapter?.Adapter.Luid,
            GpuSensorStatus = adapter?.SensorStatus ?? "GPU identity unavailable; readings withheld.",
            GpuLoadAvailable = Valid(adapter?.LoadPercent).HasValue,
            GpuLoadPercent = Valid(adapter?.LoadPercent) ?? 0,
            GpuTemperatureAvailable = temperature.HasValue,
            GpuTemperatureCelsius = temperature ?? 0,
            GpuClockAvailable = clock.HasValue,
            GpuClockMHz = clock ?? 0,
            GpuPowerAvailable = power.HasValue,
            GpuPowerPercent = power ?? 0,
            GpuFanAvailable = fan.HasValue,
            GpuFanRpm = fan ?? 0,
            VramUsedAvailable = adapter?.DedicatedUsedBytes is >= 0 && adapter.Adapter.DedicatedCapacityBytes > 0,
            VramUsedMB = adapter?.DedicatedUsedBytes is >= 0 and var used ? used / 1048576.0 : 0,
            VramTotalMB = adapter is not null ? adapter.Adapter.DedicatedCapacityBytes / 1048576.0 : 0,
        };
    }

    internal static WindowsGpuSample? SelectGpu(MonitorSnapshot snapshot, ProcessRow? row) =>
        row?.GpuAdapterLuid is { } luid
            ? snapshot.GpuAdapters.FirstOrDefault(gpu => gpu.Adapter.Luid == luid)
            : snapshot.GpuAdapters.Count == 1 ? snapshot.GpuAdapters[0] : null;

    public void Dispose()
    {
        cancellation.Cancel();
        foreach (var pipe in pipes) pipe.Dispose();
        loop.GetAwaiter().GetResult();
        cancellation.Dispose();
    }
}
