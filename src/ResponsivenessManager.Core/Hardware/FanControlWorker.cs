using System.Collections.Concurrent;
using System.Diagnostics;
using System.Management;
using System.Text.Json;

namespace ResponsivenessManager.Core.Hardware;

public static class FanControlWorker
{
    public static void Run(int parentId, long parentStartTicks, bool coolingEnabled = true)
    {
        Console.InputEncoding = new System.Text.UTF8Encoding(false);
        Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        using var parent = Process.GetProcessById(parentId);
        if (parent.StartTime.ToUniversalTime().Ticks != parentStartTicks)
            throw new InvalidOperationException("Fan controller parent identity changed.");
        using var mutex = new Mutex(false, @"Global\ResponsivenessManager.FanControl");
        var acquired = false;
        try { acquired = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired) throw new InvalidOperationException("Another Responsiveness Manager fan controller owns the hardware.");
        try { RunOwned(parent, coolingEnabled); }
        finally { mutex.ReleaseMutex(); }
    }

    private static void RunOwned(Process parent, bool coolingEnabled)
    {
        using var hardware = new CorsairFanHardware(coolingEnabled);
        var session = new FanControlSession(hardware);
        var commands = new ConcurrentQueue<FanControlRequest>();
        var inputClosed = 0;
        string? inputError = null;
        var heartbeat = Stopwatch.StartNew();
        var asusPaused = false;
        var telemetryVisible = coolingEnabled;
        _ = Task.Run(() =>
        {
            try
            {
                while (Console.ReadLine() is { } line)
                {
                    if (line.Length > 8192 || commands.Count >= 64) throw new InvalidDataException("Fan command limit exceeded.");
                    commands.Enqueue(JsonSerializer.Deserialize<FanControlRequest>(line)
                        ?? throw new InvalidDataException("Empty fan command."));
                }
            }
            catch (Exception exception) { inputError = exception.Message; }
            finally { Volatile.Write(ref inputClosed, 1); }
        });
        void Publish(string? error = null, int requestId = 0, CommanderLightingStatus? lighting = null)
        {
            Console.WriteLine(JsonSerializer.Serialize(new FanControlState(hardware.Fans, hardware.Temperatures,
                session.Rules.ToDictionary(), error, requestId, session.Notices.Concat(hardware.Notices).ToArray(),
                asusPaused, lighting, telemetryVisible, hardware.CoolingEnabled)));
            Console.Out.Flush();
        }
        void ResumeAsus()
        {
            if (!asusPaused || session.Rules.Keys.Any(id => hardware.Fans.Any(fan => fan.Id == id && fan.Motherboard))) return;
            SetAsusService(true);
            asusPaused = false;
        }
        try
        {
            Publish();
            var sampleClock = Stopwatch.StartNew();
            var exit = false;
            while (!exit && !parent.HasExited && Volatile.Read(ref inputClosed) == 0)
            {
                while (commands.TryDequeue(out var command))
                {
                    if (command.Action == "Heartbeat") { heartbeat.Restart(); continue; }
                    try
                    {
                        if (command.Action.StartsWith("Lighting", StringComparison.Ordinal))
                        {
                            var lighting = hardware.Lighting(command.Action, command.Lighting ??
                                throw new ArgumentException("Missing Commander CORE lighting request."));
                            Publish(requestId: command.RequestId, lighting: lighting);
                            continue;
                        }
                        switch (command.Action)
                        {
                            case "SetCoolingEnabled":
                                if (!command.CoolingEnabled)
                                {
                                    session.ReleaseAll();
                                    ResumeAsus();
                                }
                                hardware.SetCoolingEnabled(command.CoolingEnabled);
                                if (!command.CoolingEnabled) telemetryVisible = false;
                                Publish(requestId: command.RequestId);
                                continue;
                            case "SetTelemetryVisible":
                                if (command.TelemetryVisible && !hardware.CoolingEnabled)
                                    throw new InvalidOperationException("Fan control is disabled.");
                                telemetryVisible = command.TelemetryVisible;
                                if (!telemetryVisible && session.Rules.Count == 0)
                                {
                                    Publish(requestId: command.RequestId);
                                    continue;
                                }
                                break;
                            case "Apply":
                                if (!hardware.CoolingEnabled) throw new InvalidOperationException("Fan control is disabled.");
                                if (heartbeat.Elapsed > TimeSpan.FromSeconds(5))
                                    throw new InvalidOperationException("The UI heartbeat is stale; no control was applied.");
                                hardware.Refresh();
                                var fan = hardware.Fans.SingleOrDefault(fan => fan.Id == command.Id)
                                    ?? throw new ArgumentException("Select an available fan.");
                                var rule = command.Rule ?? throw new ArgumentException("Choose a fan rule.");
                                FanControlSession.Validate(rule, fan, hardware.Temperatures);
                                foreach (var name in new[] { "FanControl", "ArgusMonitor", "MSIAfterburner", "SpeedFan", "iCUE", "Corsair.Service" })
                                {
                                    var processes = Process.GetProcessesByName(name);
                                    var running = processes.Length > 0;
                                    foreach (var process in processes) process.Dispose();
                                    if (running) throw new InvalidOperationException($"Close {name} before taking fan control; two controllers must not compete.");
                                }
                                if (fan.Motherboard && AsusServiceRunning())
                                {
                                    if (!command.TakeOverAsus)
                                        throw new InvalidOperationException("ASUS fan service owns the motherboard fans. Confirm the temporary takeover first.");
                                    // Retain restoration responsibility even if stopping the service times out.
                                    asusPaused = true;
                                    SetAsusService(false);
                                }
                                try { session.Apply(fan.Id, rule); }
                                catch
                                {
                                    session.Release(fan.Id);
                                    ResumeAsus();
                                    throw;
                                }
                                break;
                            case "Release":
                                if (!hardware.CoolingEnabled) throw new InvalidOperationException("Fan control is disabled.");
                                session.Release(command.Id ?? throw new ArgumentException("Select a fan."));
                                ResumeAsus();
                                break;
                            case "ReleaseAll":
                                if (!hardware.CoolingEnabled) throw new InvalidOperationException("Fan control is disabled.");
                                session.ReleaseAll();
                                ResumeAsus();
                                break;
                            case "Shutdown":
                                session.ReleaseAll();
                                ResumeAsus();
                                exit = true;
                                Publish(requestId: command.RequestId);
                                continue;
                            default: throw new ArgumentException("Unknown fan-control request.");
                        }
                        hardware.Refresh();
                        Publish(requestId: command.RequestId);
                    }
                    catch (Exception exception)
                    {
                        Publish(exception.Message, command.RequestId);
                    }
                }
                if (heartbeat.Elapsed > TimeSpan.FromSeconds(5))
                {
                    session.ReleaseAll();
                    ResumeAsus();
                    Publish("UI heartbeat expired; original fan control restored. Reopen fan controls before applying another rule.");
                    break;
                }
                if (sampleClock.Elapsed >= TimeSpan.FromSeconds(1))
                {
                    // Service restoration must continue even without active rules or visible telemetry.
                    if (session.RefreshForMonitoring(telemetryVisible && hardware.CoolingEnabled) || asusPaused)
                    {
                        if (session.Rules.Keys.Any(id => hardware.Fans.Any(fan => fan.Id == id && fan.Motherboard)) &&
                            AsusServiceRunning())
                        {
                            foreach (var id in session.Rules.Keys.Where(id => hardware.Fans.Any(fan => fan.Id == id && fan.Motherboard)).ToArray())
                                session.Release(id);
                            ResumeAsus();
                            Publish("ASUS fan service restarted; motherboard controls were released to prevent competing writers.");
                        }
                        session.Tick();
                        ResumeAsus();
                        Publish();
                    }
                    sampleClock.Restart();
                }
                Thread.Sleep(100);
            }
            if (inputError is not null) throw new InvalidDataException(inputError);
        }
        finally
        {
            try { session.ReleaseAll(); }
            finally
            {
                if (asusPaused) SetAsusService(true);
            }
        }
    }

    private static bool AsusServiceRunning()
    {
        using var query = new ManagementObjectSearcher("SELECT State FROM Win32_Service WHERE Name='AsusFanControlService'");
        using var services = query.Get();
        foreach (ManagementObject service in services)
        {
            using (service) return (string?)service["State"] != "Stopped";
        }
        return false;
    }

    private static void SetAsusService(bool running)
    {
        using var service = new ManagementObject("Win32_Service.Name='AsusFanControlService'");
        var result = Convert.ToUInt32(service.InvokeMethod(running ? "StartService" : "StopService", null));
        if (result != 0 && result != (running ? 10u : 6u))
            throw new InvalidOperationException($"ASUS fan service {(running ? "start" : "stop")} failed (WMI {result}).");
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(10))
        {
            service.Get();
            if ((string?)service["State"] == (running ? "Running" : "Stopped")) return;
            Thread.Sleep(100);
        }
        throw new TimeoutException("ASUS fan service did not reach the requested state. Inspect it before applying another rule.");
    }
}
