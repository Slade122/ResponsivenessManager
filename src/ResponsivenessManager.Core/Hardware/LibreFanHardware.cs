using LibreHardwareMonitor.Hardware;

namespace ResponsivenessManager.Core.Hardware;

public sealed class LibreFanHardware : IFanHardware
{
    private readonly Computer computer = new()
    {
        IsMotherboardEnabled = true, IsGpuEnabled = true, IsCpuEnabled = true, IsControllerEnabled = true
    };
    private readonly Dictionary<string, ISensor> controls = [];
    private readonly Dictionary<string, IHardware> devices = [];
    private readonly Dictionary<string, Ownership> owned = [];
    public FanChannel[] Fans { get; private set; } = [];
    public FanTemperature[] Temperatures { get; private set; } = [];

    public LibreFanHardware()
    {
        try { computer.Open(); Refresh(); }
        catch { computer.Close(); throw; }
    }

    private static IEnumerable<IHardware> Descendants(IHardware hardware)
    {
        yield return hardware;
        foreach (var child in hardware.SubHardware.SelectMany(Descendants)) yield return child;
    }

    public void Refresh()
    {
        List<FanChannel> fans = [];
        List<FanTemperature> temperatures = [];
        controls.Clear();
        devices.Clear();
        var board = computer.Hardware.FirstOrDefault(device => device.HardwareType == HardwareType.Motherboard)?.Name;
        foreach (var device in computer.Hardware.SelectMany(Descendants))
        {
            device.Update();
            foreach (var sensor in device.Sensors)
            {
                var id = sensor.Identifier.ToString();
                if (sensor.SensorType == SensorType.Temperature)
                    temperatures.Add(new(id, $"{device.Name} / {sensor.Name}", Value(sensor) is > 0 and var temperature ? temperature : null));
                if (sensor.SensorType != SensorType.Control || sensor.Control is not { } control) continue;
                // Only expose explicitly fan-related controls; other controller outputs may drive lighting.
                var motherboard = device.HardwareType == HardwareType.SuperIO;
                var fan = device.Sensors.FirstOrDefault(candidate => candidate.SensorType == SensorType.Fan && candidate.Index == sensor.Index);
                if (!motherboard && fan is null && !sensor.Name.Contains("fan", StringComparison.OrdinalIgnoreCase)) continue;
                var name = sensor.Name;
                if (board == "ASUS ROG STRIX X870-A GAMING WIFI" && device.Identifier.ToString() == "/lpc/nct6701d/0" &&
                    sensor.Index is >= 0 and < 7)
                    name = new[] { "CHA_FAN1", "CPU_FAN", "CHA_FAN2", "CHA_FAN3", "CPU_OPT", "CHA_FAN4", "AIO_PUMP" }[sensor.Index];
                if (!float.IsFinite(control.MinSoftwareValue) || !float.IsFinite(control.MaxSoftwareValue) ||
                    control.MaxSoftwareValue < Math.Max(30, control.MinSoftwareValue)) continue;
                fans.Add(new(id, name, device.Name, motherboard, fan is null ? null : Value(fan),
                    Value(sensor), control.MinSoftwareValue, control.MaxSoftwareValue));
                controls.Add(id, sensor);
                devices.Add(id, device);
            }
        }
        Fans = fans.ToArray();
        Temperatures = temperatures.ToArray();
        foreach (var (id, ownership) in owned)
        {
            var measured = Fans.SingleOrDefault(fan => fan.Id == id)?.Duty;
            if (measured is { } duty && Math.Abs(duty - ownership.ExpectedDuty) <= 3)
                ownership.Mismatches = 0;
            else if (++ownership.Mismatches >= 3)
                throw new InvalidOperationException($"Requested fan duty was not observed on {id}; control will be released. Another controller or an unsupported hardware mapping may be responsible.");
        }
    }

    private static double? Value(ISensor sensor) =>
        sensor.Value is { } value && float.IsFinite(value) && value >= 0 ? value : null;

    public double? SafetyTemperature(string id)
    {
        if (!devices.TryGetValue(id, out var device)) return null;
        var sensors = device.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel
            ? device.Sensors
            : computer.Hardware.Where(hardware => hardware.HardwareType == HardwareType.Cpu).SelectMany(hardware => hardware.Sensors)
                .Concat(device.Sensors);
        var temperatures = sensors.Where(sensor => sensor.SensorType == SensorType.Temperature)
            .Select(Value).Where(value => value is > 0).Select(value => value!.Value).ToArray();
        return temperatures.Length > 0 ? temperatures.Max() : null;
    }

    public void Set(string id, double percent)
    {
        if (!controls.TryGetValue(id, out var sensor) || sensor.Control is null)
            throw new InvalidOperationException($"Fan control disappeared: {id}");
        if (!owned.TryGetValue(id, out var ownership))
        {
            ownership = new Ownership(sensor.Control);
            owned.Add(id, ownership);
        }
        ownership.ExpectedDuty = percent;
        sensor.Control.SetSoftware((float)percent);
    }

    public void Restore(string id)
    {
        if (!owned.TryGetValue(id, out var ownership)) return;
        ownership.Control.SetDefault();
        owned.Remove(id);
    }

    public void Dispose()
    {
        List<Exception> errors = [];
        foreach (var id in owned.Keys.ToArray())
        {
            try { Restore(id); }
            catch (Exception exception) { errors.Add(exception); }
        }
        computer.Close();
        if (errors.Count > 0) throw new AggregateException("Fan restoration failed.", errors);
    }

    private sealed class Ownership(IControl control)
    {
        internal IControl Control { get; } = control;
        internal double ExpectedDuty { get; set; }
        internal int Mismatches { get; set; }
    }
}
