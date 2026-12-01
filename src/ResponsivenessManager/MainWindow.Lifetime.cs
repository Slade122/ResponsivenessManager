using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.ResourceMonitor;

namespace ResponsivenessManager;

public sealed partial class MainWindow
{
    private readonly CancellationTokenSource investigationShutdown = new();
    private bool stoppingInvestigations;
    private bool stoppingTtd;

    private async Task StartMonitoringAsync()
    {
        var recovery = await Task.Run(SchedulerTraceRecovery.Recover);
        if (closed) return;
        var schedulerRecoveryError = recovery.Errors.Count == 0 ? null : string.Join("\n", recovery.Errors);
        ApplyCpuMeasurement();
        ApplySampleInterval();
        engine.Start();
        if (schedulerRecoveryError is not null) Notify(schedulerRecoveryError);
        else if (recovery.StoppedSessions > 0)
            Notify($"Stopped {recovery.StoppedSessions} interrupted scheduler investigation(s) left by an earlier app lifetime. No setting or user task changed.");
    }

    private async void CloseInvestigationAsync(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowClosingEventArgs args)
    {
        if (TtdRecording.Active.Count > 0)
        {
            args.Cancel = true;
            if (stoppingTtd) return;
            stoppingTtd = true;
            try
            {
                foreach (var recording in TtdRecording.Active) await recording.StopAsync();
                Close();
            }
            catch (Exception exception) { Notify($"Could not stop TTD: {exception.Message}"); }
            finally { stoppingTtd = false; }
            return;
        }
        if (lighting is not null)
        {
            args.Cancel = true;
            if (lightingClosing) return;
            lightingClosing = true;
            try { if (await StopLightingAsync()) Close(); }
            finally { lightingClosing = false; }
            return;
        }
        if (fanClient is not null && !fanShutdownComplete)
        {
            args.Cancel = true;
            if (fanClosing) return;
            fanClosing = true;
            try { if (await StopFanControlsAsync()) Close(); }
            finally { fanClosing = false; }
            return;
        }
        if (!overlayTransitionInProgress && defenderRecordingTask is not { IsCompleted: false }) return;
        args.Cancel = true;
        if (stoppingInvestigations) return;
        stoppingInvestigations = true;
        investigationShutdown.Cancel();
        try
        {
            while (overlayTransitionInProgress) await Task.Delay(50);
            if (defenderRecordingTask is not null) await defenderRecordingTask;
        }
        finally { Close(); }
    }
}
