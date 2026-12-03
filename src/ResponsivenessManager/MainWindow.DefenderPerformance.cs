using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Analysis;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Services;
using ResponsivenessManager.ViewModels;

namespace ResponsivenessManager;

public sealed partial class MainWindow
{
    private readonly Queue<DefenderLiveEvidence> defenderHistory = new();
    private DefenderCaptureEvidence defenderCaptureEvidence = new();
    private Task? defenderRecordingTask;
    private CancellationTokenSource? defenderRecordingCancellation;
    private bool defenderRecordingActive;
    private DateTime defenderLastObservedTime = DateTime.MinValue;
    private string? defenderRecordingDirectory;

    private void ObserveDefenderPerformance(MonitorSnapshot snapshot, bool samplePaused)
    {
        var evidence = snapshot.Defender ?? DefenderPerformance.Observe(snapshot);
        defenderHistory.Enqueue(evidence);
        while (defenderHistory.Count > 256 ||
            defenderHistory.TryPeek(out var oldest) && snapshot.Time - oldest.Time > TimeSpan.FromSeconds(60))
            defenderHistory.Dequeue();
        if (defenderRecordingActive)
            defenderCaptureEvidence.Add(snapshot, evidence);

        if (!paused && !samplePaused) defenderDisplayedSnapshot = snapshot;
        defenderLastObservedTime = snapshot.Time;
    }

    private void RefreshDefenderView()
    {
        RenderDefenderLists();
        RenderDefenderCosts();
        RenderDefenderLive();
    }

    private void RenderDefenderLive()
    {
        if (closed || minimized || dialogOpen || currentTab != DefenderTab || defenderDisplayedSnapshot is not { } snapshot) return;
        var fresh = paused || Environment.TickCount64 - snapshot.MonotonicMilliseconds is >= -3500 and <= 3500;
        var evidence = snapshot.Defender ?? DefenderPerformance.Observe(snapshot);
        if (defenderView == DefenderPage.Activity)
        {
            DefenderCpuText.Text = fresh ? DefenderValue(evidence.CpuPercent, "%") : "--";
            DefenderIoText.Text = fresh && evidence.ReadMBps is { } read && evidence.WriteMBps is { } write
                ? $"{read:0.00} / {write:0.00} MB/s" : "--";
            DefenderNetworkText.Text = fresh && evidence.ReceiveMbps is { } receive && evidence.SendMbps is { } send
                ? $"{receive:0.00} / {send:0.00} Mbps" : "--";
            DefenderInterruptText.Text = fresh ? DefenderCpu(evidence.InterruptMsPerSecond) : "--";
            DefenderFilterText.Text = fresh ? DefenderValue(evidence.LongestFilterMs, " ms") : "--";
            var rows = fresh ? evidence.Processes : [];
            var matches = rows.Where(row => defenderProcesses.MatchesSearch(row, defenderProcessSearch.Text.Trim())).ToArray();
            defenderProcesses.EmptyMessage = !fresh ? "Process readings are stale." : defenderProcessSearch.Text.Trim().Length > 0
                ? "No matching processes." : "No known security processes observed.";
            defenderProcesses.SetRows(matches);
            defenderProcessSection.SetSummary($"{matches.Length:N0} of {rows.Count:N0} observed processes");
        }
        else if (defenderView == DefenderPage.Components)
        {
            var rows = fresh ? evidence.Drivers : [];
            var matches = rows.Where(row => defenderComponents.MatchesSearch(row, defenderComponentSearch.Text.Trim())).ToArray();
            defenderComponents.EmptyMessage = !fresh ? "Component readings are stale." : "No matching components.";
            defenderComponents.SetRows(matches);
            defenderComponentSection.SetSummary($"{matches.Length:N0} of {rows.Count:N0} known drivers");
        }
        DefenderTargetText.Text = fresh && evidence.TargetName is null ? "No target selected."
            : fresh ? DefenderPerformance.DescribeTarget(snapshot, evidence) : "Target readings are stale.";
        IEnumerable<DefenderLiveEvidence> history = paused ? defenderFrozenHistory : defenderHistory;
        var recent = history.Where(item => item.Coincided && evidence.Time - item.Time >= TimeSpan.Zero &&
            evidence.Time - item.Time <= TimeSpan.FromMinutes(1)).ToArray();
        DefenderOverlapText.Text = !fresh ? "Overlap readings are stale." : recent.Length == 0
            ? "No overlap observed in the last minute · coverage unverified."
            : $"{recent.Length} overlapping samples in the last minute · not causation.";
        ToolTipService.SetToolTip(DefenderOverlapText, "Missing data can hide activity or hitches. Overlap does not prove cause.");
        DefenderLiveStatus.Text = $"Sample {evidence.Time:T} | Known components only" +
            (uiSnapshotLoss > 0 ? $"\nUI history incomplete: {uiSnapshotLoss:N0} sample(s) lost." : "") +
            (uiSchedulingFailures > 0 ? $"\nUI refresh delayed by {uiSchedulingFailures:N0} scheduling failure(s)." : "") +
            (evidence.DriverInventory?.Error is { } error ? $"\nDriver inventory: {error}" : "") +
            (evidence.DriverInventory?.FilterStackError is { } filterError ? $"\nFilter inventory: {filterError}" : "") +
            (recent.Length == 0 ? "" : "\n" + string.Join("\n", recent.TakeLast(3).Select(item =>
                $"{item.Time:T} · {item.TargetName}: {item.TargetHitches} hitches" +
                (item.TargetHung ? ", not responding" : "") +
                (item.DiagnosticCollectionActive ? " (diagnostic recording active)" : ""))));
    }

    private void RenderDefenderCosts()
    {
        var rows = defenderScanCosts.Where(row => defenderCosts.MatchesSearch(row, defenderCostSearch.Text.Trim())).ToArray();
        defenderCosts.EmptyMessage = defenderScanCosts.Count == 0 ? "Record 30 seconds to see scan hotspots." : "No matching hotspots.";
        defenderCosts.SetRows(rows);
        defenderCostSection.SetSummary($"{rows.Length:N0} of {defenderScanCosts.Count:N0} ranked paths");
    }

    private async void RecordDefenderPerformance_Click(object sender, RoutedEventArgs e)
    {
        if (defenderRecordingTask is { IsCompleted: false } || stoppingInvestigations) return;
        defenderRecordingTask = RecordDefenderPerformanceAsync();
        await defenderRecordingTask;
    }

    private async Task RecordDefenderPerformanceAsync()
    {
        defenderCaptureEvidence = new();
        defenderRecordingCancellation = CancellationTokenSource.CreateLinkedTokenSource(investigationShutdown.Token);
        defenderRecordingActive = true;
        DefenderRecordButton.IsEnabled = false;
        DefenderCancelButton.IsEnabled = true;
        var progress = new Progress<string>(message =>
        {
            if (!closed && defenderRecordingActive) DefenderRecordingStatus.Text = message;
        });
        try
        {
            var result = await DefenderPerformanceService.RecordAsync(30, progress, defenderRecordingCancellation.Token);
            // Let the ordered UI consumer catch up past the trace interval and the normal
            // delayed hitch-analysis window before freezing the context file.
            var drainUntil = Environment.TickCount64 + 15_000;
            while (!closed && !DefenderCaptureEvidence.ReachedWatermark(defenderLastObservedTime, result.Report.End) && Environment.TickCount64 < drainUntil)
                await Task.Delay(100, defenderRecordingCancellation.Token);
            var uiDrainComplete = DefenderCaptureEvidence.ReachedWatermark(defenderLastObservedTime, result.Report.End);
            defenderRecordingActive = false;
            var report = result.Report;
            var samples = defenderCaptureEvidence.Samples(report.Start, report.End);
            var hitches = defenderCaptureEvidence.Hitches(report.Start, report.End);
            var context = new
            {
                Scope = "Antimalware engine scan events plus known Defender process, file-filter and DPC/ISR samples; not complete WFP/AMSI/behavior cost.",
                result.EventsLost,
                SampleLimitReached = defenderCaptureEvidence.SampleLimitReached,
                HitchLimitReached = defenderCaptureEvidence.HitchLimitReached,
                UiSamplesLost = defenderCaptureEvidence.UiSamplesLost,
                UiDrainComplete = uiDrainComplete,
                HitchCoverageVerified = false,
                UiEvidenceLimitation = "Late hitch delivery beyond the UI drain watermark may be absent.",
                Samples = samples,
                TargetHitches = hitches,
            };
            await File.WriteAllTextAsync(Path.Combine(result.Directory, "responsiveness.json"),
                JsonSerializer.Serialize(context), investigationShutdown.Token);
            if (closed) return;
            defenderRecordingDirectory = result.Directory;
            defenderScanCosts = report.Files.Select(item => new DefenderScanCostRow("File", item))
                .Concat(report.Processes.Select(item => new DefenderScanCostRow("App", item))).ToArray();
            RenderDefenderCosts();
            DefenderReportPanel.Visibility = Visibility.Visible;
            DefenderOpenReportButton.IsEnabled = true;
            var overlap = report.CountOverlappingHitches(hitches);
            DefenderRecordingStatus.Text = "Saved. Protection unchanged.";
            var coverage = $"Trace events lost: {result.EventsLost}. " +
                (result.EventsLost > 0 ? "Evidence is incomplete; absence cannot rule out impact. " : "") +
                (defenderCaptureEvidence.UiSamplesLost > 0 ? $"UI queue lost {defenderCaptureEvidence.UiSamplesLost} samples; responsiveness evidence is partial. " : "") +
                (!uiDrainComplete ? "UI did not reach the post-capture watermark; responsiveness evidence is partial. " : "") +
                (defenderCaptureEvidence.SampleLimitReached ? "Sample retention limit reached; responsiveness samples may be partial. " : "") +
                (defenderCaptureEvidence.HitchLimitReached ? "Target hitch retention limit reached; overlap counts are partial. " : "") +
                "Hitches delivered after the UI drain watermark may be absent. ";
            DefenderReportStatus.Text = report.ScanCount == 0
                ? "No scan events captured."
                : $"{report.ScanCount} events | {report.TotalMs:0.00} ms total | {report.MaximumMs:0.00} ms longest\n" +
                    $"{overlap}/{hitches.Length} target hitches overlapped scans.";
            ToolTipService.SetToolTip(DefenderReportStatus, "Overlap does not prove cause.");
            DefenderReportStatus.Text += "\nHitch coverage unverified; late events may be missing.";
            if (result.EventsLost > 0 || defenderCaptureEvidence.UiSamplesLost > 0 || !uiDrainComplete || defenderCaptureEvidence.SampleLimitReached || defenderCaptureEvidence.HitchLimitReached)
                DefenderReportStatus.Text += "\nPartial evidence - see details.";
            DefenderReportDetails.Text = "Antimalware engine events only; not all protection work.\n" +
                "Component activity: responsiveness.json.\n" +
                coverage + (report.ScanCount == 0
                ? "\nNo scan events captured; impact remains unknown."
                : $"\nSkipped checks: {report.SkippedCount}.\n" +
                    $"Overlap checked against {report.LongestScans.Count} longest events; {report.LongestScans.Count(scan => scan.ProcessId is null)} lack a PID.\n" +
                    "Durations can overlap; they are not CPU usage or app wait.\n" +
                    "Overlap and rank alone do not justify exclusions.");
            DefenderReportLocation.Text = $"Saved locally: {result.Directory}";
        }
        catch (OperationCanceledException)
        {
            if (!closed) DefenderRecordingStatus.Text = "Canceled. Trace stopped.";
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or
            IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException)
        {
            if (!closed) DefenderRecordingStatus.Text = $"Defender diagnosis failed: {exception.Message}";
        }
        finally
        {
            defenderRecordingActive = false;
            defenderRecordingCancellation.Dispose();
            defenderRecordingCancellation = null;
            if (!closed)
            {
                DefenderRecordButton.IsEnabled = true;
                DefenderCancelButton.IsEnabled = false;
            }
        }
    }

    private void CancelDefenderPerformance_Click(object sender, RoutedEventArgs e)
    {
        DefenderCancelButton.IsEnabled = false;
        DefenderRecordingStatus.Text = "Stopping...";
        defenderRecordingCancellation?.Cancel();
    }

    private async void OpenDefenderReport_Click(object sender, RoutedEventArgs e)
    {
        if (defenderRecordingDirectory is not { } directory) return;
        try
        {
            var folder = await Windows.Storage.StorageFolder.GetFolderFromPathAsync(directory);
            if (!await Windows.System.Launcher.LaunchFolderAsync(folder))
                throw new InvalidOperationException("Windows could not open the recording folder.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            DefenderRecordingStatus.Text = $"Could not open recording: {exception.Message}";
        }
    }
}
