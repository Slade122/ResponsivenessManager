using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ResponsivenessManager.Core.Recording;

/// <summary>One sample of a recording. Nullable values were unavailable in that interval.</summary>
public sealed record RecordingFrame(
    DateTime Time,
    string? Target,
    double? Fps,
    double? OnePercentLowFps,
    double? LatencyMs,
    int NewHitches,
    double MachineCpuPercent,
    double? GpuLoadPercent,
    double? WakeLatencyMs,
    double? MaxCoreDpcIsrPercent,
    string? TopDriver,
    double? TopDriverLongestMs,
    double? TargetUiMs,
    double? TargetHardFaultsPerSecond,
    string Verdict,
    Severity VerdictSeverity,
    List<string> HitchCauses,
    int SchemaVersion = 1,
    RecordingEvidence? Evidence = null)
{
    public Collectors.GatewayPingSample? GatewayPing { get; init; }
    /// <summary>CPU percentages are % Processor Utility (Task Manager). Older recordings used busy time.</summary>
    public bool CpuUtility { get; init; }
    /// <summary>CPU measurement name (Busy, Utility or ETW); null in older recordings, which use CpuUtility.</summary>
    public string? CpuMethod { get; init; }
    /// <summary>Machine busy time (non-idle share) beside the utility CPU column; null in older recordings.</summary>
    public double? BusyCpu { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(RecordingFrame))]
internal sealed partial class RecordingJsonContext : JsonSerializerContext;

/// <summary>Appends one JSON line per sample to %LOCALAPPDATA%\ResponsivenessManager\Recordings.</summary>
public sealed class SessionRecorder : IDisposable
{
    private StreamWriter? writer;

    public static string DefaultDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ResponsivenessManager", "Recordings");

    public string Directory { get; }

    public string? CurrentPath { get; private set; }

    public bool IsRecording => writer is not null;

    public SessionRecorder(string? directory = null)
    {
        Directory = directory ?? DefaultDirectory;
    }

    public string Start(string? target)
    {
        Stop();
        System.IO.Directory.CreateDirectory(Directory);
        var safeTarget = string.Concat((target ?? "system").Where(character => char.IsLetterOrDigit(character) || character is '-' or '_'));
        var path = Path.Combine(Directory, $"{DateTime.Now:yyyyMMdd-HHmmss}-{safeTarget}-{Guid.NewGuid():N}.jsonl");
        writer = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read), new UTF8Encoding(false)) { AutoFlush = true };
        CurrentPath = path;
        return CurrentPath;
    }

    public void Write(MonitorSnapshot snapshot)
    {
        if (writer is null)
        {
            return;
        }

        writer.WriteLine(JsonSerializer.Serialize(ToFrame(snapshot), RecordingJsonContext.Default.RecordingFrame));
    }

    public static RecordingFrame ToFrame(MonitorSnapshot snapshot)
    {
        var system = snapshot.System;
        var target = snapshot.Target;
        var row = snapshot.Processes.FirstOrDefault(process => process.IsTarget);
        var driver = snapshot.Drivers.FirstOrDefault();
        var gpuStates = snapshot.GpuStates.Count > 0 ? snapshot.GpuStates : snapshot.GpuState is { } gpu ? [gpu] : [];
        var targetGpu = row?.GpuAdapterIndex is { } adapterIndex
            ? gpuStates.FirstOrDefault(sample => sample.Index == adapterIndex)
            : snapshot.GpuAdapters.Count <= 1 && gpuStates.Count == 1 ? gpuStates[0] : null;
        var windowsGpu = row?.GpuAdapterLuid is { } luid
            ? snapshot.GpuAdapters.FirstOrDefault(sample => sample.Adapter.Luid == luid)
            : snapshot.GpuAdapters.Count == 1 ? snapshot.GpuAdapters[0] : null;
        var gpuLoad = windowsGpu?.LoadPercent ?? targetGpu?.UtilizationPercent ??
            (snapshot.GpuAdapters.Count == 0 && gpuStates.Count == 0 && system is { GpuLoadAvailable: true } ? system.GpuLoadPercent : (double?)null);
        return new RecordingFrame(
            snapshot.Time,
            target?.Name,
            target?.Frames?.Fps,
            target?.Frames?.OnePercentLowFps,
            target?.LatencyMs,
            snapshot.NewHitches.Count,
            snapshot.MachineCpuPercent,
            gpuLoad,
            system is { WakeLatencyAvailable: true } ? system.WakeLatencyMs : null,
            system is { MaxCoreDpcIsrAvailable: true } ? system.MaxCoreDpcIsrPercent : null,
            driver?.FileName,
            driver?.LongestRecentMs,
            row?.UiResponseMs,
            row?.HardFaultsPerSecond,
            snapshot.Verdict.Headline,
            snapshot.Verdict.Severity,
            snapshot.NewHitches.Select(hitch => hitch.Primary.Kind.ToString()).ToList())
        {
            SchemaVersion = 2,
            Evidence = RecordingEvidence.From(snapshot),
            GatewayPing = snapshot.GatewayPing,
            CpuUtility = snapshot.CpuUtility,
            CpuMethod = snapshot.CpuMethod,
            BusyCpu = snapshot.MachineBusyPercent,
        };
    }

    public void Stop()
    {
        var previous = writer;
        writer = null;
        CurrentPath = null;
        previous?.Dispose();
    }

    public void Dispose() => Stop();

    internal static RecordingFrame? ParseLine(string line)
    {
        try
        {
            var frame = JsonSerializer.Deserialize(line, RecordingJsonContext.Default.RecordingFrame);
            return frame is not null && frame.Time != default && frame.HitchCauses is not null &&
                frame.Verdict is not null && frame.SchemaVersion is 1 or 2 &&
                (frame.SchemaVersion != 2 || frame.Evidence is not null) &&
                (frame.Evidence?.FrameHistory is not { } history || history.IsValid())
                && (frame.Evidence?.EventLog is not { } eventLog || eventLog.IsValid())
                && (frame.Evidence?.FramePacing is not { } pacing || pacing.IsValid())
                ? frame
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
