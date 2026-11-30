using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.PawnIo;

namespace ResponsivenessManager.Core.Collectors;

/// <summary>Optional Intel/AMD package sensors, isolated from the one-second Windows counters.</summary>
internal sealed partial class CpuSensorMonitor : IDisposable
{
    private readonly CancellationTokenSource cancellation = new();
    private readonly Task worker;
    private OverlayTelemetry? latest;

    internal CpuSensorMonitor() => worker = Task.Run(RunAsync);

    internal OverlayTelemetry Latest
    {
        get
        {
            var reading = Volatile.Read(ref latest);
            return reading is not null && Environment.TickCount64 - (long)reading.SnapshotUptimeMs is >= 0 and < 6000
                ? reading : new()
                {
                    CpuSensorStatus = reading?.CpuSensorStatus ??
                    "CPU package sensors unavailable or stale. Driver support, Hyper-V/VBS and virtual machines can restrict access."
                };
        }
    }

    private async Task RunAsync()
    {
        var computer = new Computer { IsCpuEnabled = true };
        try
        {
            if (DriverProblem() is { } problem)
            {
                Trace.WriteLine(problem);
                Volatile.Write(ref latest, new() { CpuSensorStatus = problem });
                return;
            }
            computer.Open();
            while (!cancellation.IsCancellationRequested)
            {
                var packages = new List<(double? Temperature, string? Source, double? Power)>();
                foreach (var device in computer.Hardware)
                {
                    device.Update();
                    var values = device.Sensors.Where(sensor => sensor.Value is { } value && float.IsFinite(value))
                        .Select(sensor => (sensor.Name, Type: sensor.SensorType.ToString(), Value: (double)sensor.Value!.Value)).ToArray();
                    packages.Add(Package(values, lowLevelAccess: true));
                }
                var temperatures = packages.Where(package => package.Temperature.HasValue).ToArray();
                var hottest = temperatures.Length > 0 ? temperatures.MaxBy(package => package.Temperature) : default;
                var powers = packages.Select(package => package.Power).ToArray();
                Volatile.Write(ref latest, new()
                {
                    SnapshotUptimeMs = (ulong)Environment.TickCount64,
                    CpuTemperatureAvailable = temperatures.Length > 0,
                    CpuTemperatureCelsius = hottest.Temperature ?? 0,
                    CpuTemperatureSource = temperatures.Length > 0 ? $"LibreHardwareMonitor / {hottest.Source} (hottest package)" : null,
                    CpuPackagePowerAvailable = powers.Length > 0 && powers.All(power => power.HasValue),
                    CpuPackagePowerWatts = powers.Where(power => power.HasValue).Sum(power => power!.Value),
                    CpuSensorStatus = temperatures.Length > 0 ? "App-owned package sensors; driver/platform dependent."
                        : "Package temperature not exposed. Check driver availability; Hyper-V/VBS and virtual machines can restrict access.",
                });
                await Task.Delay(TimeSpan.FromSeconds(2), cancellation.Token);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException or
            System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException or NotSupportedException)
        {
            Trace.WriteLine($"Native CPU sensors unavailable: {exception}");
            Volatile.Write(ref latest, new()
            {
                SnapshotUptimeMs = (ulong)Environment.TickCount64,
                CpuSensorStatus = $"CPU sensor provider unavailable: {exception.Message}",
            });
        }
        finally
        {
            computer.Close();
        }
    }

    private static string? DriverProblem()
    {
        if (!PawnIo.IsInstalled)
            return "CPU sensors unavailable: install PawnIO. Windows CPU readings remain available.";
        using var handle = CreateFileW(@"\\?\GLOBALROOT\Device\PawnIO", 0xC0000000, 3, 0, 3, 0x80, 0);
        return handle.IsInvalid ? $"CPU sensor driver cannot be opened (Windows error {Marshal.GetLastWin32Error()}). No driver was installed or reconfigured." : null;
    }

    internal static (double? Temperature, string? Source, double? Power) Package(
        IEnumerable<(string Name, string Type, double Value)> sensors, bool lowLevelAccess = true)
    {
        if (!lowLevelAccess) return default;
        var values = sensors.Where(sensor => double.IsFinite(sensor.Value) && sensor.Value >= 0).ToArray();
        var temperatures = values.Where(sensor => sensor.Type == "Temperature" &&
            sensor.Name is "CPU Package" or "Core (Tctl/Tdie)" or "Core (Tdie)").ToArray();
        var temperature = temperatures.Length > 0 ? temperatures.MaxBy(sensor => sensor.Value) : default;
        var powers = values.Where(sensor => sensor.Type == "Power" && sensor.Value > 0 && sensor.Name is "CPU Package" or "Package").ToArray();
        return (temperatures.Length > 0 ? temperature.Value : null, temperatures.Length > 0 ? temperature.Name : null,
            powers.Length == 1 ? powers[0].Value : null);
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFileW(string path, uint access, uint share, nint security,
        uint disposition, uint attributes, nint template);

    public void Dispose()
    {
        cancellation.Cancel();
        _ = worker.ContinueWith(_ => cancellation.Dispose(), TaskScheduler.Default);
    }
}
