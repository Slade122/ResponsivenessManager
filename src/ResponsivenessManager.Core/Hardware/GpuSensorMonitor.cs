using System.Diagnostics;
using System.Runtime.InteropServices;
using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.Hardware.Gpu;

namespace ResponsivenessManager.Core.Hardware;

internal sealed class GpuSensorMonitor : IDisposable
{
    // LHM's GPU update (NVAPI/ADL plus D3D adapter queries) costs ~20 ms CPU; secondary sensors don't need 1 Hz.
    private static readonly long RefreshTicks = 2 * Stopwatch.Frequency;
    private readonly Computer computer = new() { IsGpuEnabled = true };
    private readonly Action openComputer;
    private readonly Dictionary<IHardware, (long Time, GpuSensorReading[] Sensors)> cache = [];
    private readonly Dictionary<IHardware, string?> deviceIds = [];
    private bool opened;
    private long retryAt;
    private string? initializationError;

    internal GpuSensorMonitor(Action? open = null) => openComputer = open ?? computer.Open;

    internal IReadOnlyList<WindowsGpuSample> Sample(IReadOnlyList<WindowsGpuSample> adapters)
    {
        if (adapters.Count == 0) return adapters;
        if (!opened && Environment.TickCount64 >= retryAt)
        {
            try
            {
                openComputer();
                opened = true;
                initializationError = null;
            }
            catch (Exception exception) when (exception is InvalidOperationException or COMException or
                System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or
                DllNotFoundException or EntryPointNotFoundException or NotSupportedException or TypeInitializationException)
            {
                Trace.WriteLine($"Optional GPU sensor initialization failed: {exception}");
                initializationError = $"Optional sensor provider unavailable: {exception.Message}";
                retryAt = Environment.TickCount64 + 30000;
            }
        }
        if (!opened)
            return adapters.Select(adapter => adapter with { SensorStatus = $"{adapter.SensorStatus} {initializationError ?? "Optional sensor provider unavailable."}" }).ToArray();
        var result = new List<WindowsGpuSample>(adapters.Count);
        foreach (var adapter in adapters)
        {
            var matches = computer.Hardware.Where(hardware => Matches(DeviceId(hardware), adapter.Adapter)).ToArray();
            if (matches.Length != 1)
            {
                result.Add(adapter with
                {
                    SensorStatus = adapter.SensorStatus + " " + (matches.Length == 0
                        ? "No sensor provider matched this adapter's PCI identity." : "Ambiguous sensor identity; readings withheld."),
                });
                continue;
            }
            var device = matches[0];
            try
            {
                var now = Stopwatch.GetTimestamp();
                if (!cache.TryGetValue(device, out var cached) || now - cached.Time >= RefreshTicks)
                {
                    device.Update();
                    cached = (now, device.Sensors.Where(sensor => !sensor.Name.StartsWith("D3D ", StringComparison.Ordinal))
                        .Select(sensor => Reading(sensor))
                        .Where(sensor => sensor is not null)
                        .Select(sensor => sensor!).ToArray());
                    cache[device] = cached;
                }
                result.Add(adapter with
                {
                    Sensors = Merge(adapter.Sensors, cached.Sensors),
                    SensorStatus = $"{adapter.SensorStatus} LibreHardwareMonitor supplements: {device.HardwareType}, PCI device matched.",
                });
            }
            catch (Exception exception) when (exception is InvalidOperationException or COMException or System.ComponentModel.Win32Exception)
            {
                Trace.WriteLine($"GPU sensors failed for {adapter.Adapter.Name}: {exception}");
                result.Add(adapter with { SensorStatus = $"{adapter.SensorStatus} Optional sensor read failed: {exception.Message}" });
            }
        }
        return result;
    }

    internal static IReadOnlyList<GpuSensorReading> Merge(IReadOnlyList<GpuSensorReading> native, IReadOnlyList<GpuSensorReading> optional)
    {
        var supplied = native.Where(sensor => sensor.Value.HasValue).Select(sensor => (sensor.Name, sensor.Kind)).ToHashSet();
        return native.Concat(optional.Where(sensor => !supplied.Contains((sensor.Name, sensor.Kind)))).ToArray();
    }

    private string? DeviceId(IHardware hardware)
    {
        if (deviceIds.TryGetValue(hardware, out var id)) return id;
        id = (hardware as GenericGpu)?.DeviceId;
        deviceIds[hardware] = id;
        DisableD3DStatistics(hardware);
        return id;
    }

    // LHM re-walks every D3D node and segment on each Update to build "D3D *" sensors we discard; DXCore/PDH supply them.
    // DeviceId is derived from the same field, so it is captured before the field is cleared.
    private static void DisableD3DStatistics(IHardware hardware)
    {
        for (var type = hardware.GetType(); type is not null && type != typeof(object); type = type.BaseType)
        {
            if (type.GetField("_d3dDeviceId", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic) is not { } field) continue;
            try { field.SetValue(hardware, null); }
            catch (Exception exception) when (exception is FieldAccessException or ArgumentException)
            {
                Trace.WriteLine($"LHM D3D statistics could not be disabled for {hardware.Name}: {exception.Message}");
            }
            return;
        }
    }

    private static bool Matches(string? deviceId, WindowsGpuAdapter adapter) =>
        // DeviceId identifies the PCI device without relying on enumeration order.
        adapter.InstanceId is not null && deviceId is not null &&
        string.Equals(adapter.InstanceId, deviceId, StringComparison.OrdinalIgnoreCase);

    private static GpuSensorReading? Reading(ISensor sensor)
    {
        var unit = sensor.SensorType switch
        {
            SensorType.Temperature => "C",
            SensorType.Clock => "MHz",
            SensorType.Power => "W",
            SensorType.Voltage => "V",
            SensorType.Fan => "RPM",
            SensorType.Control or SensorType.Load => "%",
            SensorType.Throughput => "B/s",
            _ => null,
        };
        if (unit is null) return null;
        double? value = sensor.Value is { } measured && float.IsFinite(measured) && measured >= 0 ? measured : null;
        return new(sensor.Name, sensor.SensorType.ToString(), value, unit) { Source = "LibreHardwareMonitor" };
    }

    public void Dispose()
    {
        computer.Close();
        cache.Clear();
        opened = false;
    }
}
