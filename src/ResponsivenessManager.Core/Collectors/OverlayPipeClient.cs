using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ResponsivenessManager.Core.Collectors;

/// <summary>Machine telemetry. The legacy type name is retained for recording and pipe compatibility.</summary>
public sealed record OverlayTelemetry
{
    public int ProtocolVersion { get; init; }
    public string? Source { get; init; }
    public string? GpuAdapterName { get; init; }
    public ulong? GpuAdapterLuid { get; init; }
    public string? GpuSensorStatus { get; init; }
    public double? NetworkDirectionCapacityBytesPerSecond { get; init; }
    public ulong SnapshotUptimeMs { get; init; }
    public double CpuLoadPercent { get; init; }
    public bool CpuLoadAvailable { get; init; }
    public double CpuClockMHz { get; init; }
    public bool CpuClockAvailable { get; init; }
    public double GpuLoadPercent { get; init; }
    public bool GpuLoadAvailable { get; init; }
    public double GpuTemperatureCelsius { get; init; }
    public bool GpuTemperatureAvailable { get; init; }
    public double GpuClockMHz { get; init; }
    public bool GpuClockAvailable { get; init; }
    public double GpuPowerPercent { get; init; }
    public bool GpuPowerAvailable { get; init; }
    public double GpuFanRpm { get; init; }
    public bool GpuFanAvailable { get; init; }
    public double VramUsedMB { get; init; }
    public double VramTotalMB { get; init; }
    public bool VramUsedAvailable { get; init; }
    public double MemoryUsedGB { get; init; }
    public double MemoryTotalGB { get; init; }
    public bool MemoryAvailable { get; init; }
    public double DiskReadLatencyMs { get; init; }
    public bool DiskReadLatencyAvailable { get; init; }
    public double DiskWriteLatencyMs { get; init; }
    public bool DiskWriteLatencyAvailable { get; init; }
    public double MaxCoreLoadPercent { get; init; }
    public bool MaxCoreLoadAvailable { get; init; }
    public double MaxCoreDpcIsrPercent { get; init; }
    public bool MaxCoreDpcIsrAvailable { get; init; }
    public double CpuPerformanceLimitPercent { get; init; }
    public bool CpuPerformanceLimitAvailable { get; init; }
    public double HardFaultsPerSecond { get; init; }
    public bool HardFaultsAvailable { get; init; }
    public double CommitPercent { get; init; }
    public bool CommitPercentAvailable { get; init; }
    public double WakeLatencyMs { get; init; }
    public bool WakeLatencyAvailable { get; init; }
    public uint UiProcessId { get; init; }
    public ulong UiWindowHandle { get; init; }
    public bool UiIdentityAvailable { get; init; }
    public double UiResponseMs { get; init; }
    public bool UiResponseAvailable { get; init; }
    public bool UiHung { get; init; }
    public double PeerJitterMs { get; init; }
    public bool PeerJitterAvailable { get; init; }
    public double PeerLossPercent { get; init; }
    public bool PeerLossAvailable { get; init; }
    public double PeerRttMs { get; init; }
    public bool PeerRttAvailable { get; init; }
    public string? PeerRttSource { get; init; }
    public string? PeerRttStatus { get; init; }
    public string? NetworkFlowPeer { get; init; }
    public uint NetworkFlowProcessId { get; init; }
    public double NetworkFlowReceiveMbps { get; init; }
    public double NetworkFlowTransmitMbps { get; init; }
    public bool NetworkFlowAvailable { get; init; }
    public string? NetworkFlowStatus { get; init; }
    public double? NetworkFlowWindowSeconds { get; init; }
    /// <summary>Legacy cumulative total; native values combine kernel and Present losses, not network-specific losses.</summary>
    public ulong NetworkFlowLostEvents { get; init; }
    /// <summary>Native counter-poll loss status. Absent in older native recordings and legacy overlay payloads.</summary>
    public CombinedTraceLossWindow? NetworkFlowTraceLoss { get; init; }
    public double Fps { get; init; }
    public bool FpsAvailable { get; init; }
    public double OnePercentLowFps { get; init; }
    public bool OnePercentLowAvailable { get; init; }
    public double WorstFrameMs { get; init; }
    public bool WorstFrameAvailable { get; init; }
    public int Hitches10s { get; init; }
    public bool HitchesAvailable { get; init; }
    public string? FrameMetricsStatus { get; init; }
    public double CpuBusyMs { get; init; }
    public bool CpuBusyAvailable { get; init; }
    public double GpuBusyMs { get; init; }
    public bool GpuBusyAvailable { get; init; }
    public string? Bound { get; init; }
    public double LatencyMs { get; init; }
    public bool LatencyAvailable { get; init; }
    public string? LatencySource { get; init; }
    public double LatencyAgeMs { get; init; }
    public ulong FrameSwapChain { get; init; }
    public string? FramePacingSource { get; init; }
    public double FrameSampleAgeMs { get; init; }
    public ulong LatencyCaptureQpc { get; init; }
    public double TransportAgeMs { get; set; }
    [JsonIgnore]
    public bool HasFreshFrameTiming => double.IsFinite(FrameSampleAgeMs) && FrameSampleAgeMs >= 0 &&
        double.IsFinite(TransportAgeMs) && TransportAgeMs >= 0 && FrameSampleAgeMs + TransportAgeMs < 3000;
    [JsonIgnore]
    public bool HasFreshLatency => LatencyAvailable && double.IsFinite(LatencyMs) && LatencyMs >= 0 &&
        HasFreshLatencyTiming;
    [JsonIgnore]
    public bool HasFreshLatencyTiming =>
        double.IsFinite(LatencyAgeMs) && LatencyAgeMs >= 0 && HasFreshFrameTiming &&
        (LatencyCaptureQpc == 0
            ? LatencyAgeMs + TransportAgeMs < 1000 && FrameSampleAgeMs + TransportAgeMs < 1000
            : LatencyAgeMs + TransportAgeMs < 3000 && LatencyAgeMs >= FrameSampleAgeMs &&
              LatencyAgeMs - FrameSampleAgeMs < 1000);
    internal OverlayTelemetry WithTransportAge(double age)
    {
        var copy = (OverlayTelemetry)MemberwiseClone();
        copy.TransportAgeMs = age;
        return copy;
    }
    public uint FrameProcessId { get; init; }
    public double CpuTemperatureCelsius { get; init; }
    public bool CpuTemperatureAvailable { get; init; }
    public string? CpuTemperatureSource { get; init; }
    public double CpuCcdTemperatureMaxCelsius { get; init; }
    public bool CpuCcdTemperatureAvailable { get; init; }
    public double CpuThermalLimitCelsius { get; init; }
    public bool CpuThermalLimitAvailable { get; init; }
    public double CpuPackagePowerWatts { get; init; }
    public bool CpuPackagePowerAvailable { get; init; }
    public string? CpuPackagePowerSource { get; init; }
    public double CpuPptWatts { get; init; }
    public double CpuPptLimitWatts { get; init; }
    public double CpuTdcAmps { get; init; }
    public double CpuTdcLimitAmps { get; init; }
    public double CpuEdcAmps { get; init; }
    public double CpuEdcLimitAmps { get; init; }
    public bool CpuPowerLimitsAvailable { get; init; }
    public string? CpuPowerLimitSource { get; init; }
    public uint CpuPerformanceLimitFlags { get; init; }
    public bool CpuPerformanceLimitFlagsAvailable { get; init; }
    public string? CpuSensorStatus { get; init; }
    public bool CpuCoreClocksAvailable { get; init; }
    public double CpuCoreBaseMHz { get; init; }
    public double[]? CpuCoreActiveMHz { get; init; }
    public double[]? CpuCoreEffectiveMHz { get; init; }
    public double[]? CpuCoreBusyPercent { get; init; }
    public double CpuMaxActiveCoreMHz { get; init; }
    public int CpuBusiestCore { get; init; } = -1;
    public double CpuBusiestCoreActiveMHz { get; init; }
    public double CpuBusiestCoreBusyPercent { get; init; }
    public string? CpuCoreClockStatus { get; init; }
    public string? BoardSensorChip { get; init; }
    public string? BoardName { get; init; }
    public double BoardMotherboardTemperatureCelsius { get; init; }
    public bool BoardMotherboardTemperatureAvailable { get; init; }
    public double BoardCpuSocketTemperatureCelsius { get; init; }
    public bool BoardCpuSocketTemperatureAvailable { get; init; }
    public BoardFanReading[]? BoardFans { get; init; }
    public string[]? BoardStoppedFans { get; init; }
    public BoardVoltageReading[]? BoardVoltages { get; init; }
    public string? BoardSensorStatus { get; init; }

    /// <summary>C0 share above which a core is treated as saturated by its workload.</summary>
    public const double SaturatedCoreBusyPercent = 90;

    /// <summary>
    /// Active clock of the busiest core when it is saturated, from APERF/MPERF. A saturated
    /// core normally boosts above base; running below base points at a firmware/platform limit.
    /// </summary>
    [JsonIgnore]
    public double? SaturatedCoreActiveMHz =>
        CpuCoreClocksAvailable && CpuBusiestCoreBusyPercent >= SaturatedCoreBusyPercent && CpuBusiestCoreActiveMHz > 0
            ? CpuBusiestCoreActiveMHz : null;

    /// <summary>ATX ±5% rail tolerance plus 2% board-sensor error before a rail is reported.</summary>
    public const double RailToleranceFraction = 0.07;

    /// <summary>Main PSU rails measured outside tolerance: name, measured volts, nominal volts.</summary>
    [JsonIgnore]
    public IReadOnlyList<(string Name, double Volts, double Nominal)> BoardRailsOutOfTolerance =>
        (BoardVoltages ?? []).Select(rail => (rail.Name, rail.Volts, Nominal: rail.Name switch
        { "+12V" => 12.0, "+5V" => 5.0, "+3.3V" => 3.3, _ => 0 }))
            .Where(rail => rail.Nominal > 0 && Math.Abs(rail.Volts - rail.Nominal) > rail.Nominal * RailToleranceFraction)
            .ToArray();

    /// <summary>AMD SMU reports 1000 W/A when PBO uses motherboard limits: no practical firmware cap.</summary>
    public const double BoardUnlimitedPowerLimit = 999;

    /// <summary>Degrees below the firmware thermal limit, or null when either value is missing.</summary>
    [JsonIgnore]
    public double? CpuThermalHeadroomCelsius =>
        CpuTemperatureAvailable && CpuThermalLimitAvailable && CpuThermalLimitCelsius > 0
            ? CpuThermalLimitCelsius - CpuTemperatureCelsius : null;

    /// <summary>True when firmware power limits were read and every one is board-unlimited.</summary>
    [JsonIgnore]
    public bool CpuPowerLimitsBoardUnlimited => CpuPowerLimitsAvailable && CpuPowerLimitUse is null;

    /// <summary>Highest PPT/TDC/EDC use against a real (not board-unlimited) firmware limit.</summary>
    [JsonIgnore]
    public (string Name, double Percent)? CpuPowerLimitUse
    {
        get
        {
            if (!CpuPowerLimitsAvailable)
                return null;
            (string Name, double Percent)? highest = null;
            foreach (var (name, value, limit) in new[] { ("PPT", CpuPptWatts, CpuPptLimitWatts), ("TDC", CpuTdcAmps, CpuTdcLimitAmps), ("EDC", CpuEdcAmps, CpuEdcLimitAmps) })
            {
                if (limit <= 0 || limit >= BoardUnlimitedPowerLimit || !double.IsFinite(value))
                    continue;
                var percent = value / limit * 100;
                if (highest is null || percent > highest.Value.Percent)
                    highest = (name, percent);
            }
            return highest;
        }
    }
    public double NetworkReceiveMbps { get; init; }
    public double NetworkTransmitMbps { get; init; }
    public bool NetworkAvailable { get; init; }
    public double DiskReadMBps { get; init; }
    public double DiskWriteMBps { get; init; }
    public bool DiskAvailable { get; init; }
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(OverlayTelemetry))]
internal sealed partial class OverlayJsonContext : JsonSerializerContext;

/// <summary>One Super I/O fan header; 0 RPM means stopped or not connected.</summary>
public sealed record BoardFanReading(string Name, double Rpm);

/// <summary>One board voltage rail after the board's divider is applied.</summary>
public sealed record BoardVoltageReading(string Name, double Volts);

/// <summary>Reads FrameOverlay's telemetry pipe; reconnects forever. Latest is null when the overlay is not running.</summary>
public sealed class OverlayPipeClient : IDisposable
{
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern ulong GetTickCount64();

    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(3);
    private readonly CancellationTokenSource cancellation = new();
    private readonly Task loop;
    private sealed record ReceivedTelemetry(OverlayTelemetry Value, long Timestamp);
    private ReceivedTelemetry? latest;

    public OverlayPipeClient(string pipeName = "FrameOverlay")
    {
        loop = Task.Run(() => RunAsync(pipeName, cancellation.Token));
    }

    public OverlayTelemetry? Latest
    {
        get
        {
            var value = Volatile.Read(ref latest);
            var age = value is null ? TimeSpan.MaxValue : TimeSpan.FromMilliseconds(Environment.TickCount64 - value.Timestamp);
            if (value is null || age < TimeSpan.Zero || age >= StaleAfter)
                return null;
            var transportAge = value.Value.SnapshotUptimeMs == 0 ? age.TotalMilliseconds :
                (double)GetTickCount64() - value.Value.SnapshotUptimeMs;
            return transportAge is >= 0 and < 3000 ? value.Value.WithTransportAge(transportAge) : null;
        }

    }

    public static OverlayTelemetry? Parse(string line)
    {
        try
        {
            return JsonSerializer.Deserialize(line, OverlayJsonContext.Default.OverlayTelemetry);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task RunAsync(string pipeName, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.In, PipeOptions.Asynchronous);
                await pipe.ConnectAsync(2000, token).ConfigureAwait(false);
                using var reader = new StreamReader(pipe);
                while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { } line)
                {
                    if (Parse(line) is { } telemetry)
                    {
                        var now = Environment.TickCount64;
                        // Match the producer's native boot clock, including sleep, across runtime versions.
                        if (!IsFreshMessage(telemetry, checked((long)GetTickCount64())))
                        {
                            Trace.WriteLine("FrameOverlay telemetry withheld: queued message timestamp is stale or in the future.");
                            Volatile.Write(ref latest, null);
                            continue;
                        }
                        Volatile.Write(ref latest, new ReceivedTelemetry(telemetry, now));
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is IOException or TimeoutException or UnauthorizedAccessException or OperationCanceledException)
            {
            }

            try
            {
                await Task.Delay(1000, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    internal static bool IsFreshMessage(OverlayTelemetry telemetry, long now) =>
        telemetry.SnapshotUptimeMs == 0 || now >= 0 && telemetry.SnapshotUptimeMs <= (ulong)now &&
        (ulong)now - telemetry.SnapshotUptimeMs < (ulong)StaleAfter.TotalMilliseconds;

    public void Dispose()
    {
        cancellation.Cancel();
        try
        {
            loop.Wait(2000);
        }
        catch (AggregateException)
        {
        }

        cancellation.Dispose();
    }
}

internal sealed class LatencyObservationTracker
{
    private (uint Process, ulong SwapChain, string? Source, ulong Capture) previous;

    public bool Observe(OverlayTelemetry telemetry)
    {
        if (!telemetry.HasFreshLatency)
            return false;
        if (telemetry.LatencyCaptureQpc == 0)
            return true;
        var identity = (telemetry.FrameProcessId, telemetry.FrameSwapChain, telemetry.LatencySource, telemetry.LatencyCaptureQpc);
        if (identity == previous)
            return false;
        previous = identity;
        return true;
    }
}
