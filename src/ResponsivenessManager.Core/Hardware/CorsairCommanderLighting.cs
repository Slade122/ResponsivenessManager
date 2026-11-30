using Windows.Devices.HumanInterfaceDevice;
using Windows.Storage;
using Windows.Storage.Streams;

namespace ResponsivenessManager.Core.Hardware;

internal sealed class CorsairCommanderLighting : ICommanderLighting
{
    private readonly HidDevice device;
    private TaskCompletionSource<byte[]>? pending;
    private byte expectedOperation;
    private byte[]? originalPorts;
    private byte[]? lastFrame;
    private bool softwareModeRequested;
    private bool disposed;
    public string Firmware { get; private set; } = "";
    public int[] Counts { get; private set; } = [];
    public bool Active => softwareModeRequested && lastFrame is not null;
    public Dictionary<int, double> CoolingDuties { get; } = [];
    public (int Channel, int Rpm)[] Fans { get; private set; } = [];
    public double?[] Temperatures { get; private set; } = [];

    private CorsairCommanderLighting(HidDevice device)
    {
        this.device = device;
        device.InputReportReceived += ReportReceived;
    }

    public static async Task<CorsairCommanderLighting> OpenAsync(string id)
    {
        var device = await HidDevice.FromIdAsync(id, FileAccessMode.ReadWrite)
            ?? throw new IOException("Commander CORE HID is unavailable; close iCUE or another RGB controller.");
        var controller = new CorsairCommanderLighting(device);
        try
        {
            if (device.CreateOutputReport(0).Data.Length != 97)
                throw new NotSupportedException("Only the Commander CORE 97-byte HID protocol is supported.");
            var version = await controller.CommandAsync(2, 0x13, []);
            if (version[0] != 2) throw new NotSupportedException($"Commander CORE firmware family {version[0]} is not supported.");
            controller.Firmware = $"{version[0]}.{version[1]}.{version[2]}";
            return controller;
        }
        catch { await controller.DisposeAsync(); throw; }
    }

    private void ReportReceived(HidDevice sender, HidInputReportReceivedEventArgs args)
    {
        using var reader = DataReader.FromBuffer(args.Report.Data);
        var data = new byte[reader.UnconsumedBufferLength];
        reader.ReadBytes(data);
        if (data.Length == 97 && data[0] == 0 && data[1] == 0 && data[2] == expectedOperation)
            pending?.TrySetResult(data);
    }

    private async Task<byte[]> CommandAsync(byte operation, byte parameter, byte[] payload) =>
        await SendAsync(CorsairLightingProtocol.Command(operation, parameter, payload));

    private async Task<byte[]> SendAsync(byte[] data)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        expectedOperation = data[2];
        var completion = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending = completion;
        try
        {
            var report = device.CreateOutputReport(0);
            using var writer = new DataWriter();
            writer.WriteBytes(data);
            report.Data = writer.DetachBuffer();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var written = await device.SendOutputReportAsync(report).AsTask(timeout.Token);
            if (written != 97) throw new IOException("Incomplete Commander CORE HID write.");
            return CorsairLightingProtocol.Response(await completion.Task.WaitAsync(TimeSpan.FromSeconds(3)), data[2]);
        }
        finally { pending = null; }
    }

    private async Task<byte[]> ReadEndpointAsync(byte endpoint, ushort type)
    {
        await CommandAsync(0x0D, 0, [endpoint, 0]);
        try
        {
            var data = await CommandAsync(8, 0, [1]);
            if (data[0] != (byte)type || data[1] != (byte)(type >> 8))
                throw new InvalidDataException($"Commander CORE endpoint {endpoint:X2} returned the wrong data type.");
            return data[2..];
        }
        finally { await CommandAsync(5, 1, []); }
    }

    private async Task WriteEndpointAsync(byte endpoint, ushort type, byte[] payload)
    {
        var packets = CorsairLightingProtocol.WritePackets(endpoint, type, payload);
        try { foreach (var packet in packets) await SendAsync(packet); }
        catch
        {
            await CommandAsync(5, 1, []);
            throw;
        }
    }

    public async Task ApplyAsync(LedEffect effect, byte red, byte green, byte blue, int brightness)
    {
        if (effect is not (LedEffect.Static or LedEffect.Off)) throw new NotSupportedException("Commander CORE supports static/off here; no software animation loop.");
        if (brightness is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(brightness));
        if (!softwareModeRequested)
        {
            softwareModeRequested = true;
            await CommandAsync(1, 3, [0, 2]);
        }
        if (originalPorts is null)
        {
            var ports = await ReadEndpointAsync(0x1E, 0x000D);
            if (ports.Length < 15 || ports[0] != 7) throw new InvalidDataException("Unrecognized Commander CORE RGB port configuration.");
            originalPorts = ports[..15];
            // RGB port types only (not cooling endpoints 60/61/62).
            var softwarePorts = new byte[] { 7, 1, 8, 1, 6, 1, 6, 1, 6, 1, 6, 1, 6, 1, 6 };
            await WriteEndpointAsync(0x1E, 0x000D, softwarePorts);
        }
        await CommandAsync(1, 3, [0, 2]);
        Counts = CorsairLightingProtocol.LedCounts(await ReadEndpointAsync(0x20, 0x000F));
        var frame = CorsairLightingProtocol.SolidFrame(Counts, red, green, blue, effect == LedEffect.Off ? 0 : brightness);
        await WriteEndpointAsync(0x22, 0x0012, frame);
        lastFrame = frame;
    }

    public async Task KeepAliveAsync()
    {
        if (lastFrame is not null) await WriteEndpointAsync(0x22, 0x0012, lastFrame);
    }

    private async Task WakeAsync()
    {
        if (softwareModeRequested) return;
        softwareModeRequested = true;
        await CommandAsync(1, 3, [0, 2]);
    }

    private async Task SleepIfUnusedAsync()
    {
        if (!softwareModeRequested || lastFrame is not null || CoolingDuties.Count > 0) return;
        await CommandAsync(1, 3, [0, 1]);
        softwareModeRequested = false;
    }

    public async Task RefreshCoolingAsync()
    {
        await WakeAsync();
        try
        {
            Fans = CorsairCoolingProtocol.Fans(await ReadEndpointAsync(0x1A, 9), await ReadEndpointAsync(0x17, 6));
            Temperatures = CorsairCoolingProtocol.Temperatures(await ReadEndpointAsync(0x21, 0x10));
        }
        finally { await SleepIfUnusedAsync(); }
    }

    private async Task WriteCoolingAsync(IReadOnlyDictionary<int, double> duties)
    {
        try
        {
            foreach (var packet in CorsairCoolingProtocol.WritePackets(duties)) await SendAsync(packet);
        }
        catch
        {
            await CommandAsync(5, 1, []);
            throw;
        }
    }

    public async Task SetCoolingAsync(int channel, double duty)
    {
        if (!Fans.Any(fan => fan.Channel == channel)) throw new IOException("Commander CORE cooling channel disconnected.");
        var update = new Dictionary<int, double> { [channel] = duty };
        CorsairCoolingProtocol.SoftwareDuty(update);
        if (CoolingDuties.TryGetValue(channel, out var previous) && previous == Math.Round(duty)) return;
        CoolingDuties[channel] = Math.Round(duty);
        await WakeAsync();
        await WriteCoolingAsync(update);
    }

    public async Task RestoreCoolingAsync(int channel)
    {
        if (!CoolingDuties.ContainsKey(channel)) return;
        var remaining = CoolingDuties.Where(pair => pair.Key != channel).ToDictionary();
        // Hardware mode clears software PWM overrides without changing stored cooling profiles.
        await CommandAsync(1, 3, [0, 1]);
        softwareModeRequested = false;
        if (remaining.Count > 0 || lastFrame is not null)
        {
            await WakeAsync();
            if (remaining.Count > 0) await WriteCoolingAsync(remaining);
            if (lastFrame is not null) await WriteEndpointAsync(0x22, 0x0012, lastFrame);
        }
        CoolingDuties.Remove(channel);
    }

    public async Task ReleaseLightingAsync()
    {
        if (disposed) return;
        if (originalPorts is not null)
        {
            await WriteEndpointAsync(0x1E, 0x000D, originalPorts);
            if (!(await ReadEndpointAsync(0x1E, 0x000D)).AsSpan(0, 15).SequenceEqual(originalPorts))
                throw new IOException("Commander CORE RGB port restoration could not be verified.");
            originalPorts = null;
        }
        lastFrame = null;
        await SleepIfUnusedAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        foreach (var channel in CoolingDuties.Keys.ToArray()) await RestoreCoolingAsync(channel);
        await ReleaseLightingAsync();
        device.InputReportReceived -= ReportReceived;
        device.Dispose();
        disposed = true;
    }
}
