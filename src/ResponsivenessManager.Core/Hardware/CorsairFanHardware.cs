using System.Security.Cryptography;
using System.Text;
using Windows.Devices.Enumeration;
using Windows.Devices.HumanInterfaceDevice;

namespace ResponsivenessManager.Core.Hardware;

public sealed class CorsairFanHardware : IFanHardware
{
    private LibreFanHardware? native;
    private readonly Dictionary<string, CorsairCommanderLighting> commanders = [];
    private readonly Dictionary<string, (CorsairCommanderLighting Device, int Channel)> channels = [];
    public FanChannel[] Fans { get; private set; } = [];
    public FanTemperature[] Temperatures { get; private set; } = [];
    public string[] Notices { get; private set; } = [];

    public bool CoolingEnabled => native is not null;

    public CorsairFanHardware(bool coolingEnabled = true)
    {
        try
        {
            if (coolingEnabled) native = new LibreFanHardware();
            var notices = new List<string>();
            var selector = HidDevice.GetDeviceSelector(0xFF42, 1, 0x1B1C, 0x0C1C);
            var devices = DeviceInformation.FindAllAsync(selector).AsTask().GetAwaiter().GetResult();
            foreach (var device in devices)
            {
                if (!device.Id.Contains("&MI_00", StringComparison.OrdinalIgnoreCase)) continue;
                try { commanders.Add(device.Id, CorsairCommanderLighting.OpenAsync(device.Id).GetAwaiter().GetResult()); }
                catch (Exception exception) { notices.Add($"Corsair Commander CORE: {exception.Message}"); }
            }
            Notices = notices.ToArray();
            if (coolingEnabled) Refresh();
        }
        catch { Dispose(); throw; }
    }

    private static string Prefix(string id) =>
        "/corsair/commander-core/" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..16];

    internal void SetCoolingEnabled(bool enabled)
    {
        if (enabled)
        {
            if (native is not null) return;
            native = new LibreFanHardware();
            try { Refresh(); }
            catch { SetCoolingEnabled(false); throw; }
        }
        else
        {
            native?.Dispose();
            native = null;
            channels.Clear();
            Fans = [];
            Temperatures = [];
        }
    }

    public void Refresh()
    {
        if (native is null) throw new InvalidOperationException("Fan control is disabled.");
        native.Refresh();
        var fans = native.Fans.ToList();
        var temperatures = native.Temperatures.ToList();
        channels.Clear();
        foreach (var (id, controller) in commanders)
        {
            controller.RefreshCoolingAsync().GetAwaiter().GetResult();
            var prefix = Prefix(id);
            foreach (var (channel, rpm) in controller.Fans)
            {
                var fanId = $"{prefix}/fan/{channel}";
                fans.Add(new(fanId, channel == 0 ? "Pump" : $"Fan {channel}", "Corsair Commander CORE", false,
                    rpm, controller.CoolingDuties.TryGetValue(channel, out var duty) ? duty : null,
                    channel == 0 ? 50 : 30, 100, SafetyLimit: 60, DutyMeasured: false));
                channels.Add(fanId, (controller, channel));
            }
            for (var index = 0; index < controller.Temperatures.Length; index++)
                temperatures.Add(new($"{prefix}/temperature/{index}", $"Corsair Commander CORE / {(index == 0 ? "Coolant" : $"Temperature {index}")}",
                    controller.Temperatures[index]));
        }
        Fans = fans.ToArray();
        Temperatures = temperatures.ToArray();
    }

    public double? SafetyTemperature(string id) => channels.TryGetValue(id, out var channel)
        ? channel.Device.Temperatures.FirstOrDefault() : native?.SafetyTemperature(id);

    public void Set(string id, double percent)
    {
        if (channels.TryGetValue(id, out var channel)) channel.Device.SetCoolingAsync(channel.Channel, percent).GetAwaiter().GetResult();
        else if (native is not null) native.Set(id, percent);
        else throw new InvalidOperationException("Fan control is disabled.");
    }

    public void Restore(string id)
    {
        // Retain controller references even if the latest connection table lost a channel.
        foreach (var (deviceId, controller) in commanders)
            for (var channel = 0; channel < 7; channel++)
                if (id == $"{Prefix(deviceId)}/fan/{channel}")
                {
                    controller.RestoreCoolingAsync(channel).GetAwaiter().GetResult();
                    return;
                }
        if (native is null) throw new InvalidOperationException("Fan control is disabled.");
        native.Restore(id);
    }

    public CommanderLightingStatus Lighting(string action, CommanderLightingRequest request)
    {
        if (!commanders.TryGetValue(request.DeviceId, out var controller))
            throw new IOException("Commander CORE is unavailable in the shared hardware controller.");
        switch (action)
        {
            case "LightingOpen": break;
            case "LightingApply":
                controller.ApplyAsync(request.Effect, request.Red, request.Green, request.Blue, request.Brightness).GetAwaiter().GetResult();
                break;
            case "LightingKeepAlive": controller.KeepAliveAsync().GetAwaiter().GetResult(); break;
            case "LightingRelease": controller.ReleaseLightingAsync().GetAwaiter().GetResult(); break;
            default: throw new ArgumentException("Unknown Commander CORE lighting request.");
        }
        return new(controller.Firmware, controller.Active);
    }

    public void Dispose()
    {
        var failures = new List<Exception>();
        foreach (var controller in commanders.Values)
        {
            try { controller.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            catch (Exception exception) { failures.Add(exception); }
        }
        try { native?.Dispose(); }
        catch (Exception exception) { failures.Add(exception); }
        if (failures.Count > 0) throw new AggregateException("Cooling restoration failed.", failures);
    }
}
