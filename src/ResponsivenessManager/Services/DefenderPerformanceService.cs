using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using Microsoft.Diagnostics.Tracing;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Analysis;

namespace ResponsivenessManager.Services;

internal sealed record DefenderRecordingResult(DefenderScanReport Report, string Directory, int EventsLost);

internal static class DefenderPerformanceService
{
    private static readonly string SystemDirectory = Environment.GetFolderPath(Environment.SpecialFolder.System);

    public static async Task<DefenderRecordingResult> RecordAsync(
        int seconds, IProgress<string> progress, CancellationToken cancellationToken)
    {
        if (seconds is < 1 or > 120) throw new ArgumentOutOfRangeException(nameof(seconds));
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new InvalidOperationException("Run Responsiveness Manager as administrator to record Defender scans.");
        var profile = Path.Combine(AppContext.BaseDirectory, "Services", "DefenderScans.wprp");
        if (!File.Exists(profile)) throw new FileNotFoundException("Defender recording profile is missing.", profile);

        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ResponsivenessManager", "DefenderRecordings", $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var trace = Path.Combine(directory, "scans.etl");
        var instance = $"RM-Defender-{Guid.NewGuid():N}";
        var wpr = Path.Combine(SystemDirectory, "wpr.exe");
        var recordingAttempted = false;
        var stopped = false;
        using var diagnostic = MonitorEngine.BeginDiagnosticActivity();
        try
        {
            progress.Report("Starting...");
            recordingAttempted = true;
            await RunAsync(wpr, ["-start", $"{profile}!Defender", "-filemode", "-instancename", instance],
                TimeSpan.FromSeconds(30), cancellationToken);
            for (var remaining = seconds; remaining > 0; remaining--)
            {
                progress.Report($"Recording: {remaining}s left. Repeat the slow action.");
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            }

            progress.Report("Saving...");
            await RunAsync(wpr, ["-stop", trace, "-instancename", instance], TimeSpan.FromSeconds(60), cancellationToken);
            stopped = true;
            if (!File.Exists(trace) || new FileInfo(trace).Length == 0)
                throw new IOException("Defender recording finished without a trace file.");
            progress.Report("Analyzing...");
            var encodedPath = Convert.ToBase64String(Encoding.UTF8.GetBytes(trace));
            var script = $$"""
                $ErrorActionPreference = 'Stop'
                $ProgressPreference = 'SilentlyContinue'
                [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
                $path = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{{encodedPath}}'))
                Get-MpPerformanceReport -Path $path -TopFiles 20 -TopProcesses 20 -TopScans 100 -Overview -Raw |
                    ConvertTo-Json -Depth 12 -Compress
                """;
            var raw = await RunAsync(Path.Combine(SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                ["-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script))],
                TimeSpan.FromMinutes(2), cancellationToken);
            await File.WriteAllTextAsync(Path.Combine(directory, "report.json"), raw, cancellationToken);
            var report = DefenderScanReport.Parse(raw);
            var eventsLost = await Task.Run(() =>
            {
                using var source = new ETWTraceEventSource(trace);
                using var registration = cancellationToken.Register(() => source.StopProcessing());
                source.Process();
                cancellationToken.ThrowIfCancellationRequested();
                return source.EventsLost;
            }, cancellationToken);
            return new(report, directory, eventsLost);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new InvalidOperationException($"{exception.Message}\nRecording location: {directory}", exception);
        }
        finally
        {
            if (recordingAttempted && !stopped)
            {
                // Only cancel this recording's unique WPR instance, never another recorder.
                await RunAsync(wpr, ["-cancel", "-instancename", instance],
                    TimeSpan.FromSeconds(30), CancellationToken.None, allowNotRecording: true);
            }
        }
    }

    private static async Task<string> RunAsync(string executable, string[] arguments, TimeSpan timeout,
        CancellationToken cancellationToken, bool allowNotRecording = false)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {Path.GetFileName(executable)}.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(deadline.Token);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            if (cancellationToken.IsCancellationRequested) throw;
            throw new InvalidOperationException($"{Path.GetFileName(executable)} exceeded its {timeout.TotalSeconds:0}s time limit.");
        }

        var text = await output;
        var errors = await error;
        const uint NotRecording = 0xc5583000;
        if (process.ExitCode != 0 && !(allowNotRecording && unchecked((uint)process.ExitCode) == NotRecording))
            throw new InvalidOperationException($"{Path.GetFileName(executable)} failed (0x{process.ExitCode:X8}): " +
                (string.IsNullOrWhiteSpace(errors) ? text.Trim() : errors.Trim()));
        return text;
    }
}
