using System.Text;
using Windows.Devices.Enumeration;
using Windows.Devices.HumanInterfaceDevice;
using Windows.Devices.Lights;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.UI;

namespace ResponsivenessManager.Core.Hardware;

public sealed record LightingTarget(string Id, string Name, string Details, LedZone[] Zones, LedEffect[] Effects);
public sealed record LightingDiscovery(LightingTarget[] Targets, string[] Notices);

public sealed class NativeLighting(Func<string, Task<ICommanderLighting>>? openCommander = null) : IAsyncDisposable
{
    private readonly Dictionary<string, LampArray> lamps = [];
    private readonly Dictionary<string, AuraDevice> aura = [];
    private readonly Dictionary<string, ICommanderLighting> commanders = [];
    private MsiGpuLighting? msi;
    private CorsairRamLighting? ram;
    private LightingTarget[] targets = [];
    private const string MsiId = "msi:2684:51031462";
    private const string RamId = "corsair:dominator-titanium";
    private readonly SemaphoreSlim operations = new(1, 1);
    private bool disposed;
    public bool NeedsKeepAlive => commanders.Values.Any(controller => controller.Active);
    private static async Task<ICommanderLighting> OpenCommander(string id) => await CorsairCommanderLighting.OpenAsync(id);
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(10);

    /// <summary>One unresponsive device must not hold the lighting lock forever; a late device is released when it arrives.</summary>
    internal static async Task<T> Bounded<T>(Task<T> task, string what, TimeSpan? timeout = null)
    {
        var limit = timeout ?? StepTimeout;
        try { return await task.WaitAsync(limit); }
        catch (TimeoutException)
        {
            _ = ReleaseLate(task);
            throw new TimeoutException($"{what} did not respond within {limit.TotalSeconds:0} s.");
        }

        static async Task ReleaseLate(Task<T> late)
        {
            try
            {
                var value = await late;
                if (value is IAsyncDisposable asyncDisposable) await asyncDisposable.DisposeAsync();
                else if (value is IDisposable disposable) disposable.Dispose();
            }
            catch (Exception exception) { System.Diagnostics.Trace.WriteLine($"Late lighting device release failed: {exception.Message}"); }
        }
    }

    public async Task<LightingDiscovery> DiscoverAsync()
    {
        await operations.WaitAsync();
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var targets = new List<LightingTarget>();
            var notices = new List<string>();
            await ReleaseDevicesAsync();
            try
            {
                var devices = await Bounded(DeviceInformation.FindAllAsync(LampArray.GetDeviceSelector()).AsTask(), "Windows lighting discovery");
                foreach (var device in devices)
                {
                    try
                    {
                        var lamp = await Bounded(LampArray.FromIdAsync(device.Id).AsTask(), device.Name);
                        if (lamp is null || !lamp.IsConnected) throw new IOException("Windows lighting access unavailable.");
                        lamps.Add(device.Id, lamp);
                        targets.Add(new(device.Id, device.Name, $"Windows native lighting / {lamp.LampCount} LEDs. Windows controls lighting ownership.",
                            [new("All LEDs", 0, 0, 1)], [LedEffect.Off, LedEffect.Static]));
                    }
                    catch (Exception exception) { notices.Add($"{device.Name}: {exception.Message}"); }
                }
            }
            catch (Exception exception) { notices.Add($"Windows lighting discovery: {exception.Message}"); }

            try
            {
                var selector = HidDevice.GetDeviceSelector(0xFF72, 0x00A1, 0x0B05, 0x19AF);
                foreach (var device in await Bounded(DeviceInformation.FindAllAsync(selector).AsTask(), "ASUS HID discovery"))
                {
                    try
                    {
                        var controller = await Bounded(AuraDevice.OpenAsync(device.Id), "ASUS Aura");
                        aura.Add(device.Id, controller);
                        targets.Add(new(device.Id, "ASUS Aura motherboard", $"{controller.Firmware} / native HID. Settings last until another controller or firmware changes them.",
                            controller.Zones, [LedEffect.Off, LedEffect.Static, LedEffect.Breathing, LedEffect.Spectrum, LedEffect.Rainbow]));
                    }
                    catch (Exception exception) { notices.Add($"ASUS Aura: {exception.Message}"); }
                }
            }
            catch (Exception exception) { notices.Add($"ASUS HID discovery: {exception.Message}"); }
            try
            {
                var selector = HidDevice.GetDeviceSelector(0xFF42, 1, 0x1B1C, 0x0C1C);
                foreach (var device in await Bounded(DeviceInformation.FindAllAsync(selector).AsTask(), "Corsair HID discovery"))
                {
                    if (!device.Id.Contains("&MI_00", StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        var controller = await Bounded<ICommanderLighting>(openCommander is null
                            ? OpenCommander(device.Id) : openCommander(device.Id), "Commander CORE");
                        commanders.Add(device.Id, controller);
                        targets.Add(new(device.Id, "Corsair Commander CORE", $"Firmware {controller.Firmware} / Static or off / 10-second keepalive.\nRelease restores RGB control; cooling is unchanged.",
                            [new("All fan / pump LEDs", 0, 0, 1)], [LedEffect.Off, LedEffect.Static]));
                    }
                    catch (Exception exception) { notices.Add($"Commander CORE: {exception.Message}"); }
                }
            }
            catch (Exception exception) { notices.Add($"Corsair HID discovery: {exception.Message}"); }
            try
            {
                msi = await Bounded(Task.Run(MsiGpuLighting.Open), "MSI GPU lighting");
                if (msi is not null)
                    targets.Add(new(MsiId, "MSI RTX 4090 Gaming X Trio", "NVIDIA I2C / No flash saves or readback.\nEffects persist until another command or firmware change.",
                        [new("All GPU LEDs", 0, 0, 1)], [LedEffect.Off, LedEffect.Static, LedEffect.Rainbow]));
            }
            catch (Exception exception) { notices.Add($"MSI GPU lighting: {exception.Message}"); }
            try
            {
                ram = await Bounded(Task.Run(CorsairRamLighting.Open), "RAM lighting");
                if (ram is not null)
                    targets.Add(new(RamId, "Corsair Dominator Titanium RAM", "Native lighting through the installed PawnIO driver. SPD addresses and memory timings are never written.",
                        ram.Zones, [LedEffect.Off, LedEffect.Static, LedEffect.Breathing, LedEffect.Rainbow]));
            }
            catch (Exception exception) { notices.Add($"RAM lighting: {exception.Message}"); }
            this.targets = targets.ToArray();
            return new(this.targets, notices.ToArray());
        }
        finally { operations.Release(); }
    }

    public async Task ApplyAsync(string id, LedZone zone, LedEffect effect, Color color, int brightness)
    {
        await operations.WaitAsync();
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (brightness is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(brightness));
            EnsureNoCompetingController();
            await ApplyCoreAsync(id, zone, effect, color, brightness);
        }
        finally { operations.Release(); }
    }

    public async Task ApplySynchronizedAsync(LedEffect effect, Color color, int brightness)
    {
        await operations.WaitAsync();
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            EnsureNoCompetingController();
            await LightingSynchronization.ApplyAsync(targets, effect, brightness,
                (target, zone) => ApplyCoreAsync(target.Id, zone, effect, color, brightness));
        }
        finally { operations.Release(); }
    }

    private async Task ApplyCoreAsync(string id, LedZone zone, LedEffect effect, Color color, int brightness)
    {
            if (id == RamId && ram is not null)
            {
                await Task.Run(() => ram.Apply(zone, effect, color.R, color.G, color.B, brightness));
                return;
            }
            if (commanders.TryGetValue(id, out var commander))
            {
                if (zone != new LedZone("All fan / pump LEDs", 0, 0, 1)) throw new ArgumentException("Unknown Commander CORE lighting zone.");
                await commander.ApplyAsync(effect, color.R, color.G, color.B, brightness);
                return;
            }
            if (id == MsiId && msi is not null)
            {
                if (zone != new LedZone("All GPU LEDs", 0, 0, 1)) throw new ArgumentException("Unknown MSI GPU lighting zone.");
                await Task.Run(() => msi.Apply(effect, color.R, color.G, color.B, brightness));
                return;
            }
            if (aura.TryGetValue(id, out var controller))
            {
                if (!controller.Zones.Contains(zone)) throw new ArgumentException("Unknown ASUS lighting zone.");
                foreach (var report in AuraLightingProtocol.BuildEffect(zone, effect, color.R, color.G, color.B, brightness))
                    await controller.SendAsync(report);
                return;
            }
            if (!lamps.TryGetValue(id, out var lamp)) throw new InvalidOperationException("Lighting device is no longer available. Refresh devices.");
            if (effect is not (LedEffect.Off or LedEffect.Static)) throw new NotSupportedException("Windows native lighting supports static color and off here.");
            if (!lamp.IsConnected || !lamp.IsAvailable)
                throw new InvalidOperationException("Windows has not granted lighting ownership. Check Dynamic Lighting settings and foreground priority.");
            lamp.IsEnabled = true;
            lamp.BrightnessLevel = brightness / 100.0;
            lamp.SetColor(effect == LedEffect.Off ? Color.FromArgb(255, 0, 0, 0) : color);
    }

    public async Task KeepAliveAsync()
    {
        await operations.WaitAsync();
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            EnsureNoCompetingController();
            foreach (var controller in commanders.Values) await controller.KeepAliveAsync();
        }
        finally { operations.Release(); }
    }

    private static void EnsureNoCompetingController()
    {
        foreach (var name in new[] { "iCUE", "Corsair.Service", "OpenRGB", "SignalRgb", "LEDKeeper2", "LightingService", "MysticLight" })
        {
            var processes = System.Diagnostics.Process.GetProcessesByName(name);
            var running = processes.Length > 0;
            foreach (var process in processes) process.Dispose();
            if (running) throw new InvalidOperationException($"Close {name} before taking lighting control; two controllers must not compete.");
        }
    }

    private async Task ReleaseDevicesAsync()
    {
        var failures = new List<Exception>();
        foreach (var pair in lamps.ToArray())
        {
            try { pair.Value.IsEnabled = false; lamps.Remove(pair.Key); }
            catch (Exception exception) { failures.Add(exception); }
        }
        foreach (var pair in aura.ToArray())
        {
            try { pair.Value.Dispose(); aura.Remove(pair.Key); }
            catch (Exception exception) { failures.Add(exception); }
        }
        foreach (var pair in commanders.ToArray())
        {
            try { await pair.Value.DisposeAsync(); commanders.Remove(pair.Key); }
            catch (Exception exception) { failures.Add(exception); }
        }
        if (msi is not null)
        {
            try { await Task.Run(msi.Dispose); msi = null; }
            catch (Exception exception) { failures.Add(exception); }
        }
        if (ram is not null)
        {
            try { await Task.Run(ram.Dispose); ram = null; }
            catch (Exception exception) { failures.Add(exception); }
        }
        if (failures.Count > 0) throw new AggregateException("Lighting restoration failed; ownership retained for retry.", failures);
        targets = [];
    }

    public async ValueTask DisposeAsync()
    {
        await operations.WaitAsync();
        try
        {
            if (disposed) return;
            await ReleaseDevicesAsync();
            disposed = true;
        }
        finally { operations.Release(); }
    }

    private sealed class AuraDevice : IDisposable
    {
        private readonly HidDevice device;
        private TaskCompletionSource<byte[]>? pending;
        private byte expectedResponse;
        public string Firmware { get; private set; } = "";
        public LedZone[] Zones { get; private set; } = [];

        private AuraDevice(HidDevice device)
        {
            this.device = device;
            device.InputReportReceived += ReportReceived;
        }

        public static async Task<AuraDevice> OpenAsync(string id)
        {
            var hid = await HidDevice.FromIdAsync(id, FileAccessMode.ReadWrite)
                ?? throw new IOException("Cannot open ASUS lighting HID; check permissions or another RGB controller.");
            var controller = new AuraDevice(hid);
            try
            {
                var version = await controller.QueryAsync(0x82, 0x02);
                controller.Firmware = Encoding.ASCII.GetString(version, 2, 16).TrimEnd('\0', ' ');
                controller.Zones = AuraLightingProtocol.ParseConfiguration(await controller.QueryAsync(0xB0, 0x30), controller.Firmware);
                return controller;
            }
            catch { controller.Dispose(); throw; }
        }

        private void ReportReceived(HidDevice sender, HidInputReportReceivedEventArgs args)
        {
            using var reader = DataReader.FromBuffer(args.Report.Data);
            var data = new byte[reader.UnconsumedBufferLength];
            reader.ReadBytes(data);
            if (data.Length >= 2 && data[0] == 0xEC && data[1] == expectedResponse)
                pending?.TrySetResult(data);
        }

        private async Task<byte[]> QueryAsync(byte command, byte response)
        {
            expectedResponse = response;
            var completion = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            pending = completion;
            try
            {
                var request = new byte[65];
                request[0] = 0xEC;
                request[1] = command;
                await SendAsync(request);
                var data = await completion.Task.WaitAsync(TimeSpan.FromSeconds(3));
                if (data.Length != 65) throw new InvalidDataException("Unexpected ASUS HID report length.");
                return data;
            }
            finally { pending = null; }
        }

        public async Task SendAsync(byte[] data)
        {
            var report = device.CreateOutputReport(0xEC);
            if (report.Data.Length != 65 || data.Length != 65)
                throw new NotSupportedException("Unexpected ASUS HID output layout; no command sent.");
            using var writer = new DataWriter();
            writer.WriteBytes(data);
            report.Data = writer.DetachBuffer();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            uint written;
            try { written = await device.SendOutputReportAsync(report).AsTask(timeout.Token); }
            catch (OperationCanceledException exception) { throw new TimeoutException("ASUS HID write timed out; inspect the LEDs before retrying.", exception); }
            if (written != data.Length) throw new IOException($"Incomplete ASUS HID write ({written}/{data.Length} bytes).");
        }

        public void Dispose()
        {
            device.InputReportReceived -= ReportReceived;
            device.Dispose();
        }
    }
}
