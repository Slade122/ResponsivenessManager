namespace ResponsivenessManager.Core.Hardware;

public sealed record FanCurvePoint(double Celsius, double Percent);
public sealed record FanTemperature(string Id, string Name, double? Celsius);
public sealed record FanChannel(string Id, string Name, string Device, bool Motherboard,
    double? Rpm, double? Duty, double Minimum, double Maximum, double SafetyLimit = 85, bool DutyMeasured = true);
public sealed record FanRule(string Mode, double Percent = 100, string? TemperatureId = null,
    FanCurvePoint[]? Points = null);
public sealed record FanControlRequest(string Action, string? Id = null, FanRule? Rule = null,
    bool TakeOverAsus = false, int RequestId = 0, CommanderLightingRequest? Lighting = null,
    bool TelemetryVisible = true, bool CoolingEnabled = true);
public sealed record FanControlState(FanChannel[] Fans, FanTemperature[] Temperatures,
    Dictionary<string, FanRule> Rules, string? Error = null, int RequestId = 0,
    string[]? Notices = null, bool AsusPaused = false, CommanderLightingStatus? Lighting = null,
    bool TelemetryVisible = true, bool CoolingEnabled = true);

public interface IFanHardware : IDisposable
{
    FanChannel[] Fans { get; }
    FanTemperature[] Temperatures { get; }
    void Refresh();
    void Set(string id, double percent);
    void Restore(string id);
    double? SafetyTemperature(string id);
}

public sealed class FanControlSession(IFanHardware hardware)
{
    private readonly Dictionary<string, FanRule> rules = [];
    private readonly Dictionary<string, double> previous = [];
    public IReadOnlyDictionary<string, FanRule> Rules => rules;
    public List<string> Notices { get; } = [];

    public bool RefreshForMonitoring(bool telemetryVisible)
    {
        if (!telemetryVisible && rules.Count == 0) return false;
        hardware.Refresh();
        return true;
    }

    public static void Validate(FanRule rule, FanChannel fan, IReadOnlyList<FanTemperature> temperatures)
    {
        if (rule.Mode == "Manual")
        {
            if (!double.IsFinite(rule.Percent) || rule.Percent < Math.Max(30, fan.Minimum) || rule.Percent > fan.Maximum)
                throw new ArgumentException($"Speed must be between {Math.Max(30, fan.Minimum):0} and {fan.Maximum:0}%.");
            return;
        }
        if (rule.Mode != "Curve") throw new ArgumentException("Choose manual speed or a temperature curve.");
        if (!temperatures.Any(sensor => sensor.Id == rule.TemperatureId && sensor.Celsius.HasValue))
            throw new ArgumentException("The selected temperature is unavailable.");
        if (rule.Points is not { Length: >= 2 and <= 12 })
            throw new ArgumentException("A curve requires 2 to 12 points.");
        for (var index = 0; index < rule.Points.Length; index++)
        {
            var point = rule.Points[index];
            if (!double.IsFinite(point.Celsius) || point.Celsius < 0 || point.Celsius > 85 ||
                !double.IsFinite(point.Percent) || point.Percent < Math.Max(30, fan.Minimum) || point.Percent > fan.Maximum ||
                (index > 0 && (point.Celsius <= rule.Points[index - 1].Celsius || point.Percent < rule.Points[index - 1].Percent)))
                throw new ArgumentException("Curve temperatures must increase (0-85 C), with nondecreasing speeds inside the permitted range.");
        }
        if (rule.Points[^1].Percent != fan.Maximum)
            throw new ArgumentException($"The last curve point must reach {fan.Maximum:0}%.");
    }

    public static double Interpolate(IReadOnlyList<FanCurvePoint> points, double temperature)
    {
        if (!double.IsFinite(temperature)) throw new ArgumentException("Temperature is not finite.");
        if (temperature <= points[0].Celsius) return points[0].Percent;
        for (var index = 1; index < points.Count; index++)
        {
            if (temperature <= points[index].Celsius)
            {
                var before = points[index - 1];
                var after = points[index];
                return before.Percent + (after.Percent - before.Percent) *
                    (temperature - before.Celsius) / (after.Celsius - before.Celsius);
            }
        }
        return points[^1].Percent;
    }

    public void Apply(string id, FanRule rule)
    {
        var fan = hardware.Fans.SingleOrDefault(fan => fan.Id == id)
            ?? throw new ArgumentException("This fan control is no longer available.");
        Validate(rule, fan, hardware.Temperatures);
        if (hardware.SafetyTemperature(id) is not { } safety || !double.IsFinite(safety))
            throw new InvalidOperationException("The device's safety temperature is unavailable; automatic control was retained.");
        // Record ownership before a write: a driver can fail after changing the hardware.
        rules[id] = rule with { Points = rule.Points?.ToArray() };
        if (!previous.ContainsKey(id)) previous[id] = fan.Duty ?? fan.Maximum;
        Tick(allowDecrease: false);
    }

    public void Release(string id)
    {
        if (!rules.ContainsKey(id)) return;
        hardware.Restore(id);
        rules.Remove(id);
        previous.Remove(id);
    }

    public void ReleaseAll()
    {
        List<Exception> errors = [];
        foreach (var id in rules.Keys.ToArray())
        {
            try { Release(id); }
            catch (Exception exception) { errors.Add(exception); }
        }
        if (errors.Count > 0)
            throw new AggregateException("Some fan controls could not be restored. Keep the controller open and inspect cooling.", errors);
    }

    public void Tick(bool allowDecrease = true)
    {
        Notices.Clear();
        foreach (var (id, rule) in rules.ToArray())
        {
            var fan = hardware.Fans.SingleOrDefault(fan => fan.Id == id);
            var safety = hardware.SafetyTemperature(id);
            var source = rule.Mode == "Curve"
                ? hardware.Temperatures.SingleOrDefault(sensor => sensor.Id == rule.TemperatureId)?.Celsius : safety;
            if (fan is null || source is null || safety is null || !double.IsFinite(source.Value) || !double.IsFinite(safety.Value))
            {
                Release(id);
                Notices.Add($"{fan?.Name ?? id}: temperature/control unavailable; original automatic control restored.");
                continue;
            }
            var target = rule.Mode == "Manual" ? rule.Percent : Interpolate(rule.Points!, source.Value);
            if (safety >= fan.SafetyLimit || source >= 85)
            {
                target = fan.Maximum;
                Notices.Add($"{fan.Name}: temperature safety override; maximum cooling requested.");
            }
            target = Math.Clamp(target, Math.Max(30, fan.Minimum), fan.Maximum);
            // Increase immediately; slow reductions to avoid hunting around a curve point.
            if (previous.TryGetValue(id, out var last)) target = Math.Max(target, allowDecrease ? last - 2 : last);
            hardware.Set(id, target);
            previous[id] = target;
        }
    }
}
