using ResponsivenessManager.Services;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using ResponsivenessManager.Core.Startup;
using Windows.UI;

namespace ResponsivenessManager;

public sealed partial class MainWindow
{
    private readonly StartupRecordingController startupRecorder = new(AppContext.BaseDirectory);
    private readonly CancellationTokenSource startupShutdown = new();
    private StartupBootSnapshot startupBoots = new([], [], DateTime.MinValue);
    private StartupInventorySnapshot startupInventory = new([], [], DateTime.MinValue);
    private StartupCaptureResult[] startupCaptures = [];
    private StartupRun[] startupRuns = [];
    private StartupRecordingStatus? startupRecordingStatus;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? startupTimer;
    private string? startupSelectedRun, startupReadProblem;
    private bool startupBusy, startupLoaded;
    private StartupRun? SelectedStartup => startupRuns.FirstOrDefault(run => run.Id == startupSelectedRun);

    private void StartupVisibilityChanged(bool visible)
    {
        if (!visible) { startupTimer?.Stop(); return; }
        startupTimer ??= DispatcherQueue.CreateTimer();
        if (startupTimer.Interval != TimeSpan.FromSeconds(10))
        {
            startupTimer.Interval = TimeSpan.FromSeconds(10);
            startupTimer.Tick += async (_, _) =>
            {
                if (!paused && !closed && !minimized && currentTab == StartupTab && startupRecordingStatus?.CanCancel == true)
                    await RefreshStartupAsync(refreshInventory: false);
            };
        }
        startupTimer.Start();
        _ = RefreshStartupAsync(refreshInventory: !startupLoaded);
    }

    private void ShutDownStartup()
    {
        startupTimer?.Stop();
        startupShutdown.Cancel();
    }

    private async Task RefreshStartupAsync(bool refreshInventory = true)
    {
        if (startupBusy || closed) return;
        SetStartupBusy(true);
        startupReadProblem = null;
        try
        {
            var token = startupShutdown.Token;
            if (refreshInventory)
            {
                var data = await Task.Run(() => (Boots: StartupBootReader.Read(), Inventory: StartupInventoryReader.Read()), token);
                if (closed) return;
                startupBoots = data.Boots;
                startupInventory = data.Inventory;
                startupLoaded = true;
            }
            startupRecordingStatus = await Task.Run(startupRecorder.ReadStatus, token);
            var finished = false;
            var progress = new Progress<(StartupCaptureResult[] Results, int Done, int Total)>(update =>
            {
                if (finished || closed) return;
                startupCaptures = update.Results;
                RebuildStartupRuns();
                startupRecordingText.Text = update.Done < update.Total
                    ? $"Analyzing recordings {update.Done} of {update.Total}..." : "Finishing startup data...";
            });
            var captures = await startupRecorder.ReadResultsAsync(token, progress);
            finished = true;
            if (closed) return;
            if (startupSelectedRun == startupRuns.FirstOrDefault()?.Id &&
                captures.Any(capture => !startupCaptures.Any(previous => previous.Id == capture.Id)))
                startupSelectedRun = null;
            startupCaptures = captures;
            RebuildStartupRuns();
        }
        catch (OperationCanceledException) when (startupShutdown.IsCancellationRequested) { }
        catch (Exception exception)
        {
            Trace.WriteLine($"Startup refresh failed: {exception}");
            startupReadProblem = exception.Message;
            if (!closed) RebuildStartupRuns();
        }
        finally { if (!closed) SetStartupBusy(false); }
    }

    private void SetStartupBusy(bool busy)
    {
        startupBusy = busy;
        startupRefreshButton.IsEnabled = !busy;
        startupRecordButton.IsEnabled = !busy && startupReadProblem is null && startupRecordingStatus?.CanArm == true;
        startupCancelButton.IsEnabled = !busy && startupRecordingStatus?.CanCancel == true;
        startupCancelButton.Visibility = startupRecordingStatus?.CanCancel == true ? Visibility.Visible : Visibility.Collapsed;
        startupRecordingOptions.IsEnabled = startupRecordButton.IsEnabled;
        startupPostLogonWindow.IsEnabled = startupRecordButton.IsEnabled;
        startupDetailedWaits.IsEnabled = startupRecordButton.IsEnabled;
        startupRecordingText.Text = busy ? "Reading startup data..." : startupReadProblem is not null
            ? "Startup data error: " + startupReadProblem
            : startupRecordingStatus is { } status ? status.State switch
            {
                "Ready" => "Not recording",
                "Completed" => "Last recording saved",
                "Armed" => "Ready to record next boot",
                "Recording" => "Recording startup",
                "Preparing" => "Preparing recording",
                _ => $"{status.State}: {status.Detail}"
            }
            : "Recording status unavailable.";
        ToolTipService.SetToolTip(startupRecordingText, startupReadProblem ?? startupRecordingStatus?.Detail);
    }

    private void RebuildStartupRuns()
    {
        var records = new List<StartupRun>();
        foreach (var boot in startupBoots.Boots)
        {
            var captures = startupCaptures.Where(capture => capture.Boot?.Id == boot.Id).ToArray();
            if (captures.Length == 0) records.Add(new(boot.Id, RunLabel(boot, null), boot, null));
            else foreach (var capture in captures)
                records.Add(new(capture.Id, RunLabel(boot, capture), boot, capture));
        }
        foreach (var capture in startupCaptures.Where(capture => !records.Any(run => run.Capture?.Id == capture.Id)))
            records.Add(new(capture.Id, RunLabel(capture.Boot, capture), capture.Boot, capture));
        startupRuns = records.OrderByDescending(run => run.Boot?.BootStartUtc ?? run.Capture?.StartedUtc ?? run.Boot?.ReportedUtc).ToArray();
        if (!startupRuns.Any(run => run.Id == startupSelectedRun)) startupSelectedRun = startupRuns.FirstOrDefault()?.Id;
        startupRunPicker.Items.Clear();
        foreach (var run in startupRuns) startupRunPicker.Items.Add(new ComboBoxItem { Content = run.Label, Tag = run.Id });
        SelectStartupRunItem();
        ApplyStartupSelection();
    }

    private static string RunLabel(StartupBootRecord? boot, StartupCaptureResult? capture) =>
        $"{StartupDate(boot?.BootStartUtc ?? capture?.StartedUtc ?? boot?.ReportedUtc)} / " +
        (capture is null ? "Windows history" : capture.Partial || capture.EventsLost > 0 || capture.EvidenceTruncated
            ? "Incomplete recording" : "Recording");

    private void SelectStartupRunItem()
    {
        startupRunPicker.SelectedItem = startupRunPicker.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => item.Tag is string id && id == startupSelectedRun);
    }

    private void ApplyStartupSelection()
    {
        var run = SelectedStartup;
        var boot = run?.Boot;
        var capture = run?.Capture;
        var summary = StartupSummary.Create(boot, capture, startupBoots.Warnings.Length > 0);
        RenderStartupOverviewTimeline(StartupOverviewTimeline.Create(boot, capture));
        RenderStartupOverviewRecording(capture);
        startupOverviewTime.Text = summary.Time;
        ToolTipService.SetToolTip(startupOverviewTime, summary.TimeExplanation);
        startupOverviewComparison.Text = StartupHistoryPresentation.OverviewComparison(boot, startupBoots.Boots);
        startupOverviewSignInWait.Visibility = boot?.SignInWaitMilliseconds is { } wait && double.IsFinite(wait) && wait >= 0
            ? Visibility.Visible : Visibility.Collapsed;
        startupOverviewSignInWait.Text = $"Sign-in wait: {StartupHeadlineDuration(boot?.SignInWaitMilliseconds)} · separate";
        startupOverviewFindings.Text = boot is null ? "Windows report unavailable." :
            boot.Diagnostics.Length == 0 ? "No Windows-flagged items." :
            $"{boot.Diagnostics.Length:N0} Windows-flagged item{(boot.Diagnostics.Length == 1 ? "" : "s")}";
        ToolTipService.SetToolTip(startupOverviewFindings, summary.Findings);
        startupOverviewFlaggedList.Children.Clear();
        foreach (var diagnostic in (boot?.Diagnostics ?? []).Take(8))
        {
            var row = new Grid { ColumnSpacing = 8, Padding = new Thickness(0, 7, 0, 7),
                BorderBrush = (Brush)Application.Current.Resources["GridLineBrush"], BorderThickness = new Thickness(0, 0, 0, 1) };
            row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var name = new StackPanel { Spacing = 2 };
            name.Children.Add(StartupText(diagnostic.FriendlyName));
            name.Children.Add(StartupCaption(diagnostic.Category));
            row.Children.Add(name);
            var extraTime = StartupText(StartupDuration(diagnostic.DegradationMilliseconds));
            extraTime.Foreground = ThemePalette.Brush(StartupAccent);
            extraTime.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(extraTime, 1);
            row.Children.Add(extraTime);
            var button = new Button { Content = row, Style = (Style)Application.Current.Resources["TabButtonStyle"],
                HorizontalContentAlignment = HorizontalAlignment.Stretch, HorizontalAlignment = HorizontalAlignment.Stretch };
            ToolTipService.SetToolTip(button, "Windows-reported extra time. Select for the report.");
            button.Click += async (_, _) => await ShowDefenderDetailsAsync(diagnostic.FriendlyName, StartupDiagnosticDetails(diagnostic));
            startupOverviewFlaggedList.Children.Add(button);
        }
        startupOverviewReportsAction.Visibility = boot?.Diagnostics.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        startupOverviewAppsAction.Visibility = capture is null ? Visibility.Collapsed : Visibility.Visible;
        startupOverviewCoverage.Text = run is null ? "No startup selected" : StartupCoverageLabel(capture);
        if (startupBoots.Warnings.Length > 0 || boot?.Warnings.Length > 0)
            startupOverviewCoverage.Text += " · Windows data incomplete";
        if (capture?.Warnings.Length > 0)
            startupOverviewCoverage.Text += " · Recording warnings";
        ToolTipService.SetToolTip(startupOverviewCoverage, summary.Coverage);
        if (startupAppScopeRunId != run?.Id)
        {
            startupAppScopeRunId = run?.Id;
            startupAppScope.SelectedIndex = (int)StartupSummary.InitialAppScope(boot, capture);
        }
        startupMainPath.Text = StartupHeadlineDuration(boot?.MainPathMilliseconds);
        startupPostBoot.Text = StartupHeadlineDuration(boot?.PostBootMilliseconds);
        startupSignInWait.Text = StartupHeadlineDuration(boot?.SignInWaitMilliseconds);
        startupSettled.Text = capture switch
        {
            { SettledFromResourceObservations: true } => $"{StartupClock(capture.SettledAfterSeconds)} (CPU/disk counters)",
            { SettledAfterSeconds: null, EventsLost: > 0 } => "Unavailable (trace loss)",
            _ => StartupClock(capture?.SettledAfterSeconds),
        };
        startupCoverage.Text = capture is null
            ? "Historical summary / per-app timing not recorded."
            : $"{StartupCoverageLabel(capture)} / {capture.DurationSeconds:0.0} s recorded / " +
              $"{capture.Processes.Length:N0} process lifetimes / {capture.EventsLost:N0} lost events";
        if (startupBoots.Warnings.Length > 0 || boot?.Warnings.Length > 0)
            startupCoverage.Text += " / Boot source incomplete";
        startupPhaseBar.Children.Clear();
        startupPhaseBar.ColumnDefinitions.Clear();
        var traced = capture?.BootPhases ?? [];
        startupPhaseHeading.Text = traced.Length > 0 ? "Recorded boot phases" : "Windows-reported phases";
        startupWindowsToggle.IsChecked = traced.Length == 0;
        var tail = traced.LastOrDefault(phase => phase.OpenEnded);
        var scaled = traced.Where(phase => phase != tail).ToArray();
        startupPhaseTail.Visibility = tail is null ? Visibility.Collapsed : Visibility.Visible;
        startupPhaseTailText.Text = tail is null ? "" : $"{StartupPhaseShortName(tail)} at least {StartupHeadlineDuration((tail.EndSeconds - tail.StartSeconds) * 1000)}, end not recorded";
        if (scaled.Length > 0)
        {
            foreach (var phase in scaled)
            {
                var index = startupPhaseBar.ColumnDefinitions.Count;
                startupPhaseBar.ColumnDefinitions.Add(new() { Width = new GridLength(Math.Max(0.001, phase.EndSeconds - phase.StartSeconds), GridUnitType.Star) });
                var bar = new Button
                {
                    Content = StartupPhaseSegment(phase), Style = (Style)Application.Current.Resources["FlatButtonStyle"],
                    Padding = new Thickness(0), MinWidth = 0, MinHeight = 0, CornerRadius = new CornerRadius(2),
                    HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch
                };
                AutomationProperties.SetName(bar, $"Zoom to {phase.Name}, {StartupPhaseLength(phase)}");
                ToolTipService.SetToolTip(bar, StartupPhaseSummary(phase));
                bar.Click += (_, _) => FocusStartupPhase(phase);
                Grid.SetColumn(bar, index);
                startupPhaseBar.Children.Add(bar);
            }
        }
        else if (boot?.MainPathMilliseconds is { } main && boot.PostBootMilliseconds is { } post && main + post > 0)
        {
            foreach (var (value, color) in new[] { (main, StartupAccent), (post, ThemePalette.SeriesTeal1) })
            {
                var index = startupPhaseBar.ColumnDefinitions.Count;
                startupPhaseBar.ColumnDefinitions.Add(new() { Width = new GridLength(value, GridUnitType.Star) });
                var bar = new Border { Background = ThemePalette.Brush(color), CornerRadius = new CornerRadius(2) };
                Grid.SetColumn(bar, index);
                startupPhaseBar.Children.Add(bar);
            }
        }
        RenderStartupPhaseList(capture);
        startupPhaseBarText.Text = traced.Length > 0
            ? string.Join(" / ", traced.Select(phase => $"{StartupPhaseShortName(phase)} {StartupPhaseLength(phase)}"))
            : $"Main path {StartupDuration(boot?.MainPathMilliseconds)} / " +
              $"Post-boot {StartupDuration(boot?.PostBootMilliseconds)} / Windows total {StartupDuration(boot?.BootMilliseconds)}";
        RenderStartupTimeline(boot);
        startupOrigin.Text = capture is null ? "Windows history · No process recording"
            : $"Timing origin: {capture.TimingOrigin}. " +
              (capture.LogonOffsetSeconds is { } logon ? $"Interactive logon: {StartupOffset(logon)} / session {capture.SessionId}. " : "") +
              $"CPU: {capture.CpuMethod}.";
        var samples = capture?.Samples ?? [];
        var duration = Math.Max(1, capture?.DurationSeconds ?? samples.Select(sample => sample.OffsetSeconds).DefaultIfEmpty(0).Max());
        var end = (long)Math.Ceiling(duration * 1000);
        startupCpuPlot.Update(samples.Select(sample => ((long)(sample.OffsetSeconds * 1000), sample.CpuPercent)).ToArray(), end, 100, duration);
        startupDiskPlot.Update(samples.Select(sample => ((long)(sample.OffsetSeconds * 1000), sample.DiskActivePercent)).ToArray(), end, 100, duration);
        startupGraphAxis.Text = capture is null ? "Activity unavailable."
            : $"Trace +0 s to +{duration:0.0} s";
        ToolTipService.SetToolTip(startupGraphAxis, "Gaps mean unavailable samples.");
        RenderStartupLifetimes(capture);
        var baseline = boot is null ? null : StartupHistory.Baseline(boot, startupBoots.Boots);
        startupBaseline.Text = baseline is null || baseline.Count == 0 ? "No earlier matching boot type for comparison."
            : $"Earlier {boot!.BootKind} median / up to {baseline.Count} boots: main path {StartupDuration(baseline.MainPathMilliseconds)}, " +
              $"post-boot {StartupDuration(baseline.PostBootMilliseconds)}.";
        ToolTipService.SetToolTip(startupBaseline, "Sign-in waiting is separate.");
        if (capture is not null && StartupHistory.ConfigurationChanges(capture, startupCaptures) is { } changes)
            startupBaseline.Text += $"\nRecorded inventory changes: {changes.Added} added / {changes.Removed} removed / {changes.Changed} changed.";
        ApplyStartupPhases();
        ApplyStartupApps();
        ApplyStartupHistory();
        ApplyStartupComparison();
        RenderStartupAdvanced(boot, capture);
        RenderSharedStartupTimeline();
    }

    private void ApplyStartupComparison()
    {
        var current = SelectedStartup?.Capture;
        var comparison = current is null ? null : StartupCaptureComparer.Compare(current, startupCaptures,
            startupComparisonWindow.SelectedIndex switch { 0 => 60, 1 => 120, _ => 1200 });
        startupComparison.SetRows(comparison?.Entries ?? []);
        if (comparison is null)
        {
            startupComparisonSummary.Text = "No earlier recording with matching boot type, owner and verified sign-in coverage.";
            return;
        }
        var previous = startupCaptures.First(capture => capture.Id == comparison.PreviousId);
        startupComparisonSummary.Text = $"Selected {StartupDate(current!.StartedUtc)} vs {StartupDate(previous.StartedUtc)} | " +
            $"{comparison.CurrentWindow.EndSeconds - comparison.CurrentWindow.StartSeconds:0} s after sign-in." +
            (current.Partial || previous.Partial ? "\nPartial recordings: missing values are unknown, not zero." : "");
        ToolTipService.SetToolTip(startupComparisonSummary,
            $"Trace intervals: selected {StartupOffset(comparison.CurrentWindow.StartSeconds)} to {StartupOffset(comparison.CurrentWindow.EndSeconds)} / " +
            $"previous {StartupOffset(comparison.PreviousWindow.StartSeconds)} to {StartupOffset(comparison.PreviousWindow.EndSeconds)}. " +
            "\nComplete 5-second buckets from sign-in; costs are not elapsed delay.");
    }

    private void RenderStartupTimeline(StartupBootRecord? boot)
    {
        startupBootTimelineRows.Children.Clear();
        startupBootTimelineRows.ColumnDefinitions.Clear();
        startupBootTimelineRows.RowDefinitions.Clear();
        var total = boot?.BootMilliseconds;
        if (boot is null || total is not > 0 || boot.Timeline.Length == 0)
        {
            startupTimelineAxis.Text = "";
            startupBootTimelineRows.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var message = StartupText(boot is null
                ? "Select a boot with Windows-reported timing data."
                : "This Windows report has no usable phase offsets.", size: 11);
            Grid.SetRow(message, 0);
            startupBootTimelineRows.Children.Add(message);
            return;
        }

        startupTimelineAxis.Text = $"Windows offset +0 s to +{StartupDuration(total)} / overlapping intervals are shown separately";
        startupBootTimelineRows.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(176) });
        startupBootTimelineRows.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        startupBootTimelineRows.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });
        for (var index = 0; index < boot.Timeline.Length; index++)
        {
            var segment = boot.Timeline[index];
            var start = Math.Clamp(segment.StartMilliseconds / total.Value, 0, 1);
            var end = Math.Clamp((segment.StartMilliseconds + segment.DurationMilliseconds) / total.Value, start, 1);
            if (end <= start) continue;

            startupBootTimelineRows.RowDefinitions.Add(new RowDefinition { Height = new GridLength(18) });
            var row = startupBootTimelineRows.RowDefinitions.Count - 1;
            var label = StartupText(segment.Name, size: 11);
            label.TextWrapping = TextWrapping.NoWrap;
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            Grid.SetRow(label, row);
            startupBootTimelineRows.Children.Add(label);

            var lane = new Grid { Margin = new Thickness(8, 4, 0, 4) };
            lane.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(start, GridUnitType.Star) });
            lane.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.0001, end - start), GridUnitType.Star) });
            lane.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0, 1 - end), GridUnitType.Star) });
            var track = new Border
            {
                Background = ThemePalette.Brush(ThemePalette.WithAlpha(StartupAccent, 30)),
                CornerRadius = new CornerRadius(2)
            };
            Grid.SetColumnSpan(track, 3);
            lane.Children.Add(track);
            var bar = new Border
            {
                Background = ThemePalette.Brush(segment.Name switch
                {
                    "Boot PnP" => StartupAccent,
                    "System PnP" => ThemePalette.SeriesTeal1,
                    "Session initialization" => ThemePalette.SeriesOrange4,
                    "Winlogon to main-path complete" => ThemePalette.SeriesPurple2,
                    _ => ThemePalette.SeriesTeal1
                }),
                CornerRadius = new CornerRadius(2)
            };
            Grid.SetColumn(bar, 1);
            lane.Children.Add(bar);
            var detail = $"{segment.Name}: {StartupDuration(segment.DurationMilliseconds)} from " +
                $"+{StartupDuration(segment.StartMilliseconds)}. Windows Event 100 reported interval; gaps are unclassified.";
            ToolTipService.SetToolTip(lane, detail);
            AutomationProperties.SetName(lane, detail);
            Grid.SetRow(lane, row);
            Grid.SetColumn(lane, 1);
            startupBootTimelineRows.Children.Add(lane);
            var durationLabel = StartupText(StartupDuration(segment.DurationMilliseconds), size: 11);
            durationLabel.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetRow(durationLabel, row);
            Grid.SetColumn(durationLabel, 2);
            startupBootTimelineRows.Children.Add(durationLabel);
        }
    }

    private void ApplyStartupPhases()
    {
        var boot = SelectedStartup?.Boot;
        var rows = new List<StartupPhaseRow>();
        var windowsRows = startupWindowsToggle.IsChecked == true || SelectedStartup?.Capture?.BootPhases is not { Length: > 0 };
        if (boot is not null && windowsRows)
        {
            rows.Add(new("main", "Main path", boot.MainPathMilliseconds, null, "Windows-reported phase",
                "Diagnostics-Performance event 100 / MainPathBootTime. Not a power-button-to-desktop wall-clock measurement."));
            rows.Add(new("post", "Post-boot", boot.PostBootMilliseconds, null, "Windows-reported phase",
                "Diagnostics-Performance event 100 / BootPostBootTime. Kept separate from this app's custom settling rule; does not establish all apps are ready."));
            rows.Add(new("wait", "Sign-in wait", boot.SignInWaitMilliseconds, null, "Reported user-logon wait",
                "Diagnostics-Performance event 100 / UserLogonWaitDuration. Not added to Windows startup or used to explain every unmeasured gap."));
            rows.AddRange(boot.Phases.Select(phase => new StartupPhaseRow(phase.Field, phase.Name, phase.Milliseconds, null,
                "Initialization / may overlap", $"Diagnostics-Performance event 100 / {phase.Field}. Duration only: no reliable position in a continuous timeline. Do not sum these nested/overlapping durations.")));
        }
        if (boot is not null)
        {
            rows.AddRange(boot.Diagnostics.Select(item => new StartupPhaseRow(
                "diagnostic:" + item.Id, item.FriendlyName == item.Name ? item.Name : $"{item.FriendlyName} ({item.Name})",
                item.TotalMilliseconds, item.DegradationMilliseconds, $"Windows slow {item.Category.ToLowerInvariant()}",
                StartupDiagnosticDetails(item))));
        }
        var query = startupPhaseSearch.Text.Trim();
        var matches = rows.Where(row => query.Length == 0 || startupPhases.MatchesSearch(row, query)).ToArray();
        startupPhases.EmptyMessage = query.Length > 0 ? "No matching phases or delays." : "Windows boot-phase details unavailable.";
        startupPhases.SetRows(matches);
        startupPhaseSummary.Text = windowsRows
            ? $"{matches.Length:N0} of {rows.Count:N0} Windows-reported rows | {boot?.Diagnostics.Length ?? 0:N0} slow items"
            : $"{matches.Length:N0} of {rows.Count:N0} slow items reported by Windows";
        ToolTipService.SetToolTip(startupPhaseSummary, "Durations may overlap; do not add them.");
    }

    private void RenderStartupOverviewTimeline(StartupOverviewTimeline timeline)
    {
        startupOverviewTimelineDescription.Text = timeline.Stages.Length == 0 ? timeline.Description :
            SelectedStartup?.Capture?.BootPhases.Length > 0 ? "Recorded phases · trace time" : "Windows-reported phases";
        ToolTipService.SetToolTip(startupOverviewTimelineDescription, timeline.Description);
        startupOverviewTimelineBar.Children.Clear();
        startupOverviewTimelineBar.ColumnDefinitions.Clear();
        startupOverviewTimelineStages.Children.Clear();
        startupOverviewTimelineAxis.Children.Clear();
        startupOverviewTimelineAxis.ColumnDefinitions.Clear();
        startupOverviewTimelineBar.Visibility = timeline.Stages.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (timeline.Stages.Length > 0)
        {
            var total = timeline.Stages.Sum(stage => stage.Seconds);
            for (var index = 0; index < 4; index++)
                startupOverviewTimelineAxis.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            for (var tick = 0; tick < 5; tick++)
            {
                var label = StartupCaption($"{total * tick / 4:0.#} s");
                label.HorizontalAlignment = tick == 4 ? HorizontalAlignment.Right : HorizontalAlignment.Left;
                Grid.SetColumn(label, Math.Min(tick, 3));
                startupOverviewTimelineAxis.Children.Add(label);
            }
        }
        foreach (var stage in timeline.Stages)
        {
            var color = ThemePalette.Brush(StartupPhaseColor(stage.Key));
            var index = startupOverviewTimelineBar.ColumnDefinitions.Count;
            startupOverviewTimelineBar.ColumnDefinitions.Add(new() { Width = new GridLength(stage.Seconds, GridUnitType.Star) });
            var segment = new Border { Background = color, CornerRadius = new CornerRadius(3) };
            AutomationProperties.SetName(segment, $"{stage.Name}: {stage.Duration}. {stage.Note}");
            Grid.SetColumn(segment, index);
            startupOverviewTimelineBar.Children.Add(segment);

            var text = new StackPanel { Spacing = 2, Width = 140 };
            var label = StartupText(stage.Name, size: 11);
            label.MaxLines = 2;
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            label.Foreground = color;
            text.Children.Add(label);
            text.Children.Add(StartupCaption(stage.Duration));
            ToolTipService.SetToolTip(text, $"{stage.Name}: {stage.Duration}. {stage.Note}");
            startupOverviewTimelineStages.Children.Add(text);
        }
    }

    private void RenderStartupOverviewRecording(StartupCaptureResult? capture)
    {
        var recording = StartupOverviewRecording.Create(capture);
        startupOverviewProcesses.Children.Clear();
        startupOverviewProcessesAction.Visibility = recording is null ? Visibility.Collapsed : Visibility.Visible;
        if (recording is null)
        {
            startupOverviewRecordingSummary.Text = "No process recording for this startup.";
            startupOverviewProcessesDescription.Visibility = Visibility.Collapsed;
            return;
        }

        startupOverviewProcessesDescription.Visibility = Visibility.Visible;
        startupOverviewRecordingSummary.Text =
            $"{recording.MatchedEntries:N0} startup entries matched / {recording.MatchedProcesses:N0} matched process lifetimes / " +
            $"{recording.ObservedLaunches:N0} observed launches of {recording.ProcessCount:N0} recorded process lifetimes";
        startupOverviewProcessesDescription.Text = recording.LargestMemorySamples.Length == 0
            ? "No private RAM samples were available for recorded processes."
            : "Largest sampled private RAM per process";
        ToolTipService.SetToolTip(startupOverviewProcessesDescription,
            "Samples may miss the true peak. Memory use is not a measure of startup delay.");
        var maximumMemory = recording.LargestMemorySamples.FirstOrDefault()?.SampledPrivateBytes ?? 0;
        foreach (var item in recording.LargestMemorySamples)
        {
            var process = item.Process;
            var name = System.IO.Path.GetFileName(process.Image);
            if (string.IsNullOrWhiteSpace(name)) name = $"PID {process.ProcessId}";
            var row = new Grid { ColumnSpacing = 8, RowSpacing = 3, Padding = new Thickness(0, 5, 0, 5),
                BorderBrush = (Brush)Application.Current.Resources["GridLineBrush"],
                BorderThickness = new Thickness(0, 0, 0, 1) };
            row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.RowDefinitions.Add(new() { Height = GridLength.Auto });
            row.RowDefinitions.Add(new() { Height = GridLength.Auto });
            row.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var title = StartupText($"{name}  ·  PID {process.ProcessId}", size: 12);
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            row.Children.Add(title);
            var value = StartupText(StartupBytes(item.SampledPrivateBytes), size: 12);
            value.Foreground = ThemePalette.Brush(StartupAccent);
            Grid.SetColumn(value, 1);
            row.Children.Add(value);
            var launch = StartupCaption(process.PresentAtTraceStart ? "Already running at trace start" :
                double.IsFinite(process.LaunchSeconds) && process.LaunchSeconds >= 0
                    ? $"Observed launch {StartupOffset(process.LaunchSeconds)} from trace start"
                    : "Launch time unavailable");
            Grid.SetRow(launch, 1);
            Grid.SetColumnSpan(launch, 2);
            row.Children.Add(launch);
            var bar = new ProgressBar { Minimum = 0, Maximum = 100,
                Value = maximumMemory > 0 ? 100d * item.SampledPrivateBytes / maximumMemory : 0,
                Height = 4, HorizontalAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(bar, $"{name}: sampled private RAM {StartupBytes(item.SampledPrivateBytes)}");
            Grid.SetRow(bar, 2);
            Grid.SetColumnSpan(bar, 2);
            row.Children.Add(bar);
            startupOverviewProcesses.Children.Add(row);
        }
    }

    private static Color StartupPhaseColor(string key) => key switch
    {
        "kernel" => StartupAccent,
        "session" => ThemePalette.SeriesOrange4,
        "winlogon" => ThemePalette.SeriesPurple2,
        "credentials" => ThemePalette.SeriesNeutral2,
        "logon" => ThemePalette.SeriesGold1,
        "explorer" => ThemePalette.SeriesTeal1,
        _ => ThemePalette.SeriesCyan3
    };

    private static string StartupPhaseShortName(StartupBootPhase phase) => phase.Key switch
    {
        "kernel" => "Starting",
        "session" => "Preparing",
        "winlogon" => phase.WaitMerged ? "Sign-in screen" : "Sign-in prep",
        "credentials" => "Waiting for you",
        "logon" => "Signing in",
        "explorer" => phase.Name.Contains("background", StringComparison.Ordinal) ? "Desktop + background" : "Desktop",
        _ => "Background"
    };

    private static string StartupPhaseLength(StartupBootPhase phase) =>
        (phase.OpenEnded ? "≥" : phase.EndEstimated ? "~" : "") + StartupHeadlineDuration((phase.EndSeconds - phase.StartSeconds) * 1000);

    private static string StartupPhaseNotes(StartupBootPhase phase) =>
        (phase.UserWait ? "\nWaiting for you to sign in. Not a Windows delay." : "") +
        (phase.WaitMerged ? "\nIncludes time at the sign-in screen; waiting time not separated." : "") +
        (phase.EndEstimated ? "\nEnd is estimated from low activity." : "") +
        (phase.OpenEnded ? "\nRecording stopped before this phase ended." : "");

    private static string StartupPhaseSummary(StartupBootPhase phase) =>
        $"{phase.Name}: {StartupPhaseLength(phase)}\nCPU {StartupPercent(phase.CpuPercent)} / disk busy {StartupPercent(phase.DiskActivePercent)}" +
        (phase.TopProcesses.Length > 0 ? $"\nTop: {string.Join(", ", phase.TopProcesses.Take(3).Select(item => item.Name))}" : "") +
        StartupPhaseNotes(phase) + (phase.Detail.Length > 0 ? "\n" + phase.Detail : "");

    private static FrameworkElement StartupPhaseSegment(StartupBootPhase phase)
    {
        var color = StartupPhaseColor(phase.Key);
        var segment = new Grid { CornerRadius = new CornerRadius(2), Background = ThemePalette.Brush(phase.UserWait ? ThemePalette.WithAlpha(color, 70) : color) };
        if (phase.UserWait)
        {
            var hatch = new Canvas { IsHitTestVisible = false };
            hatch.SizeChanged += (_, args) =>
            {
                hatch.Children.Clear();
                var (width, height) = (args.NewSize.Width, args.NewSize.Height);
                hatch.Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, width, height) };
                for (var x = -height; x < width; x += 6)
                    hatch.Children.Add(new Microsoft.UI.Xaml.Shapes.Line { X1 = x, Y1 = height, X2 = x + height, Y2 = 0, StrokeThickness = 1.5, Stroke = ThemePalette.Brush(color) });
            };
            segment.Children.Add(hatch);
        }
        var tip = StartupPhaseSummary(phase);
        ToolTipService.SetToolTip(segment, tip);
        AutomationProperties.SetName(segment, tip);
        return segment;
    }

    private void RenderStartupPhaseList(StartupCaptureResult? capture)
    {
        startupPhaseList.Children.Clear();
        if (capture is null) return;
        foreach (var phase in capture.BootPhases)
        {
            var header = new Grid { ColumnSpacing = 8 };
            header.ColumnDefinitions.Add(new() { Width = new GridLength(10) });
            header.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new() { Width = new GridLength(70) });
            var swatch = StartupPhaseSegment(phase);
            swatch.Height = 10;
            swatch.VerticalAlignment = VerticalAlignment.Center;
            header.Children.Add(swatch);
            var name = StartupText(phase.Name + (phase.UserWait ? " (not a Windows delay)" : ""), size: 12);
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            Grid.SetColumn(name, 1);
            header.Children.Add(name);
            var length = StartupText(StartupPhaseLength(phase), size: 12);
            length.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetColumn(length, 2);
            header.Children.Add(length);
            var launches = phase.Steps.Count(step => step.IsExplorerLaunch);
            var drivers = phase.Steps.Count(step => step.IsDriverMapping);
            var counts = $"{phase.Steps.Length:N0} steps";
            if (launches > 0) counts += $" / {launches:N0} Explorer launches";
            if (drivers > 0) counts += $" / {drivers:N0} drivers";
            var usage = new StackPanel { Spacing = 2 };
            usage.Children.Add(StartupCaption($"CPU {StartupPercent(phase.CpuPercent)} / disk busy {StartupPercent(phase.DiskActivePercent)}"));
            usage.Children.Add(StartupCaption(counts));
            var zoom = new Button
            {
                Content = Controls.ActivityReadings.Row(header, usage), Style = (Style)Application.Current.Resources["FlatButtonStyle"],
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(6, 3, 6, 3), CornerRadius = new CornerRadius(4)
            };
            AutomationProperties.SetAutomationId(zoom, "StartupPhase_" + phase.Key);
            AutomationProperties.SetName(zoom, $"{phase.Name} {StartupPhaseLength(phase)}, {phase.Steps.Length:N0} steps");
            ToolTipService.SetToolTip(zoom, "Zoom to phase on the timeline.");
            AutomationProperties.SetHelpText(zoom, "Open the focused phase timeline.");
            zoom.Click += (_, _) => FocusStartupPhase(phase);
            startupPhaseList.Children.Add(zoom);
        }
    }

    private static string StartupPercent(double? value) =>
        value is { } percent && double.IsFinite(percent) ? $"{percent:0}%" : "--";

    private static string StartupPhaseDetail(StartupBootPhase phase)
    {
        var text = new System.Text.StringBuilder()
            .AppendLine($"{StartupOffset(phase.StartSeconds)} to {StartupOffset(phase.EndSeconds)} ({StartupPhaseLength(phase)})")
            .AppendLine($"Starts: {phase.StartEvidence}")
            .AppendLine($"Ends: {phase.EndEvidence}")
            .AppendLine($"CPU {StartupPercent(phase.CpuPercent)} / disk busy {StartupPercent(phase.DiskActivePercent)} / memory read from disk {(phase.HardFaultBytes is { } faults ? ResponsivenessManager.Core.ByteUnits.Size(faults) : "--")}");
        if (StartupPhaseNotes(phase) is { Length: > 0 } notes) text.AppendLine(notes.TrimStart());
        if (phase.TopProcesses.Length > 0)
        {
            text.AppendLine().AppendLine("Top processes (CPU / read / write)");
            foreach (var item in phase.TopProcesses)
                text.AppendLine($"  {item.Name}: {StartupHeadlineDuration(item.CpuMilliseconds)} / " +
                    $"{(item.ReadBytes is { } read ? ResponsivenessManager.Core.ByteUnits.Size(read) : "--")} / {(item.WriteBytes is { } write ? ResponsivenessManager.Core.ByteUnits.Size(write) : "--")}");
        }
        var longest = StartupTimeline.LongestPhaseSteps(phase.Steps, 5).ToArray();
        if (longest.Length > 0)
        {
            text.AppendLine().AppendLine("Longest timed steps");
            foreach (var step in longest)
                text.AppendLine($"  {step.Name}: {StartupDuration((step.EndSeconds - step.StartSeconds) * 1000)}");
        }
        if (phase.Steps.Length == 0) text.AppendLine().AppendLine("No detailed steps were recorded in this phase.");
        return text.ToString().TrimEnd();
    }

    private static string StartupPhaseStepDetail(StartupPhaseStep step)
    {
        var elapsed = (step.EndSeconds - step.StartSeconds) * 1000;
        var timing = elapsed > 0
            ? $"+{step.StartSeconds:0.000} to +{step.EndSeconds:0.000} s ({elapsed:0.###} ms in this phase)"
            : $"+{step.StartSeconds:0.000} s (no measured span)";
        var original = step.OriginalStartSeconds is not null || step.OriginalEndSeconds is not null
            ? $"\nFull span: +{step.OriginalStartSeconds ?? step.StartSeconds:0.000} to +{step.OriginalEndSeconds ?? step.EndSeconds:0.000} s"
            : "";
        var pid = step.ReportedLaunchPid is { } reported ? $" / reported PID {reported}" : "";
        return $"{step.Name}\n{step.Source}{pid}\n{timing}{original}" +
            (step.IsExplorerLaunch ? "\nShell launch work, not app readiness." : "");
    }

    private static string StartupDiagnosticDetails(StartupBootDiagnostic diagnostic) =>
        $"Windows Diagnostics-Performance event {diagnostic.EventId}: {diagnostic.Category}\n" +
        $"Total startup time: {StartupDuration(diagnostic.TotalMilliseconds)}\n" +
        $"Windows-attributed degradation: {StartupDuration(diagnostic.DegradationMilliseconds)}\n" +
        $"Start: {StartupDate(diagnostic.StartUtc)}\nPath: {diagnostic.Path ?? "--"}\nVersion: {diagnostic.Version ?? "--"}\n\n" +
        "Windows-selected slow items; estimated degradation, not verified cause.\nCPU, disk and full lifetimes are unavailable.";

    private void RenderStartupActivity()
    {
        startupActivityRows.Children.Clear();
        startupActivityRows.RowDefinitions.Clear();
        startupActivityRows.ColumnDefinitions.Clear();
        var capture = SelectedStartup?.Capture;
        var scope = startupAppScope.SelectedIndex;
        var completion = capture is null ? null : StartupCompletionAnalyzer.Build(capture);
        startupLastLaunch.Text = StartupOffset(completion?.LastMatchedLaunchSeconds);
        startupLastActivity.Text = StartupOffset(completion?.LastMatchedActivityBucketEndSeconds);
        if (completion?.LastMatchedActivityBucketEndSeconds is { } lastWork &&
            capture?.DurationSeconds is { } recordedDuration && lastWork >= recordedDuration)
            startupLastActivity.Text += " (capture end)";
        startupUnclosed.Text = completion?.LastMatchedLaunchSeconds is null ? "--" : completion.ProcessesWithoutObservedExit.ToString("N0");
        startupActivityBack.Visibility = scope == 0 && startupActivityFocus is not null ? Visibility.Visible : Visibility.Collapsed;
        startupActivityPrevious.IsEnabled = startupActivityNext.IsEnabled = false;
        startupActivityEarlier.IsEnabled = startupActivityLater.IsEnabled = false;
        if (capture is null || scope is not (0 or 1))
        {
            startupActivitySummary.Text = capture is null
                ? "No process recording for this boot."
                : "No activity for this view.";
            return;
        }
        var duration = capture.DurationSeconds ?? 0;
        var limit = startupActivityWindow.SelectedIndex switch { 0 => 60d, 1 => 120d, _ => duration };
        startupActivityStart = startupActivityWindow.SelectedIndex == 2 ? 0 :
            Math.Clamp(startupActivityStart, 0, Math.Max(0, Math.Ceiling(duration / 5) * 5 - 5));
        var startOffset = startupActivityStart;
        var window = Math.Min(duration, startOffset + limit);
        startupActivityEarlier.IsEnabled = startOffset > 0;
        startupActivityLater.IsEnabled = window < duration;
        if (window <= 0)
        {
            startupActivitySummary.Text = "The recorded activity window is unavailable.";
            return;
        }
        var metric = startupActivityMetric.SelectedIndex;
        var all = StartupActivityOverview.Build(capture, matchedOnly: scope == 0);
        StartupActivityGroup? focused = null;
        if (scope == 0 && startupActivityFocus is not null)
        {
            focused = all.FirstOrDefault(group => group.Id == startupActivityFocus);
            if (focused is not null)
            {
                var ids = focused.Processes.Select(process => process.Id).ToHashSet(StringComparer.Ordinal);
                all = StartupActivityOverview.Build(capture, matchedOnly: false).Where(group => ids.Contains(group.Id)).ToArray();
            }
        }
        var points = all.ToDictionary(group => group.Id,
            group => StartupActivityChart.Points(group, (StartupActivityMetric)metric), StringComparer.Ordinal);
        var ranked = all.OrderByDescending(group => metric == 4
                ? points[group.Id].Where(item => item.Offset >= startOffset && item.Offset < window)
                    .Select(item => item.Value).Max() ?? 0
                : points[group.Id].Where(item => item.Offset >= startOffset && item.Offset < window)
                    .Select(item => item.Value).Where(value => value is not null).Sum(value => value!.Value))
            .ThenBy(group => group.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        startupActivityPage = Math.Clamp(startupActivityPage, 0, Math.Max(0, (ranked.Length - 1) / 10));
        var groups = ranked.Skip(startupActivityPage * 10).Take(10).ToArray();
        startupActivityPrevious.IsEnabled = startupActivityPage > 0;
        startupActivityNext.IsEnabled = (startupActivityPage + 1) * 10 < ranked.Length;
        if (groups.Length == 0)
        {
            startupActivitySummary.Text = "No matching recorded processes for this view.";
            return;
        }
        var maximum = ranked.SelectMany(group => points[group.Id])
            .Where(item => item.Offset >= startOffset && item.Offset < window)
            .Select(item => item.Value).Where(value => value is > 0).Select(value => value!.Value).DefaultIfEmpty(0).Max();
        var metricName = metric switch { 1 => "disk reads", 2 => "disk writes", 3 => "process launches", 4 => "largest sampled per-process private RAM", _ => "sampled CPU work" };
        startupActivitySummary.Text = (focused is null ? "" : $"{focused.Name} / ") +
            $"{startupActivityPage * 10 + 1}-{startupActivityPage * 10 + groups.Length} of {all.Length} / +{startOffset:0.#} to +{window:0.#} s / {metricName} per 5 s" +
            (capture.LogonOffsetSeconds is { } signIn && signIn >= startOffset && signIn <= window ? $" / sign-in +{signIn:0.0} s" : "");
        ToolTipService.SetToolTip(startupActivitySummary,
            "Brighter blocks indicate more activity. Blank or unavailable does not establish app readiness.");
        startupActivityRows.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });
        startupActivityRows.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var bucketCount = (int)Math.Ceiling((window - startOffset) / StartupCaptureAnalyzer.ActivityBucketSeconds);
        for (var index = 0; index < groups.Length; index++)
        {
            var group = groups[index];
            startupActivityRows.RowDefinitions.Add(new RowDefinition { Height = new GridLength(29) });
            var label = DefenderButton(group.Name, $"StartupActivityGroup{index}", async (_, _) =>
            {
                if (scope == 0 && focused is null)
                {
                    startupActivityFocus = group.Id;
                    startupActivityPage = 0;
                    RenderStartupActivity();
                    return;
                }
                var detail = new StringBuilder($"{group.Name} / {group.Processes.Length} recorded process lifetimes\n" +
                    $"CPU: {StartupDuration(group.CpuMilliseconds)} / read: {(group.ReadBytes is { } read ? Size(read) : "--")} / " +
                    $"write: {(group.WriteBytes is { } write ? Size(write) : "--")}\n\n");
                foreach (var process in group.Processes.OrderBy(process => process.LaunchSeconds))
                    detail.AppendLine($"{process.Image} / PID {process.ProcessId} / " +
                        $"{(process.PresentAtTraceStart ? "present at trace start" : $"launch {StartupOffset(process.LaunchSeconds)}")} / " +
                        $"{process.Attribution}");
                detail.AppendLine("\nThese are recorded process costs, not time blocked or proof of readiness. " +
                    "Command matches and descendants are candidate attribution, not proven trigger causation.");
                await ShowDefenderDetailsAsync(group.Name, detail.ToString());
            });
            label.HorizontalAlignment = HorizontalAlignment.Stretch;
            ToolTipService.SetToolTip(label, $"{group.Name} / {group.Processes.Length} process lifetimes / " +
                (scope == 0 && focused is null ? "select to expand processes" : "select for details"));
            Grid.SetRow(label, index);
            startupActivityRows.Children.Add(label);
            var lane = new Grid { Margin = new Thickness(8, 4, 0, 4), ColumnSpacing = 1 };
            for (var bucket = 0; bucket < bucketCount; bucket++)
                lane.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(
                    Math.Min(StartupCaptureAnalyzer.ActivityBucketSeconds,
                        window - startOffset - bucket * StartupCaptureAnalyzer.ActivityBucketSeconds), GridUnitType.Star) });
            var track = new Border
            {
                Background = ThemePalette.Brush(ThemePalette.WithAlpha(StartupAccent, 25)),
                CornerRadius = new CornerRadius(2)
            };
            Grid.SetColumnSpan(track, bucketCount);
            lane.Children.Add(track);
            foreach (var item in points[group.Id].Where(item => item.Offset >= startOffset && item.Offset < window))
            {
                var value = item.Value;
                if (value is not > 0 || maximum <= 0) continue;
                var bucket = (int)((item.Offset - startOffset) / StartupCaptureAnalyzer.ActivityBucketSeconds);
                if (bucket < 0 || bucket >= bucketCount) continue;
                var bar = new Border
                {
                    Background = ThemePalette.Brush(StartupAccent),
                    Opacity = Math.Clamp(Math.Sqrt(value.Value / maximum), 0.18, 1),
                    CornerRadius = new CornerRadius(1)
                };
                var text = metric == 0 ? StartupDuration(value) : metric == 3 ? value.Value.ToString("N0") : Size((long)value.Value);
                var detail = $"{group.Name}: {metricName} {text} from {StartupOffset(item.Offset)} " +
                    $"to {StartupOffset(Math.Min(window, item.Offset + StartupCaptureAnalyzer.ActivityBucketSeconds))}.";
                ToolTipService.SetToolTip(bar, detail);
                AutomationProperties.SetName(bar, detail);
                Grid.SetColumn(bar, bucket);
                lane.Children.Add(bar);
            }
            if (capture.LogonOffsetSeconds is { } logon && logon >= startOffset && logon < window)
            {
                var marker = new Grid { IsHitTestVisible = false };
                marker.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(logon - startOffset, GridUnitType.Star) });
                marker.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(window - logon, GridUnitType.Star) });
                var line = new Border { Width = 2, Background = ThemePalette.Brush(ThemePalette.SeriesOrange4), HorizontalAlignment = HorizontalAlignment.Left };
                Grid.SetColumn(line, 1);
                marker.Children.Add(line);
                Grid.SetColumnSpan(marker, bucketCount);
                lane.Children.Add(marker);
            }
            Grid.SetRow(lane, index);
            Grid.SetColumn(lane, 1);
            startupActivityRows.Children.Add(lane);
        }
    }

    private void ClearStartupAppFilters()
    {
        startupTimelineFocus = null;
        startupSelectedInterval = startupTimelineDomain = null;
        startupFocusedPhaseKey = null;
        startupInspectedPhaseStep = null;
        startupAppSearch.Text = "";
        RenderSharedStartupTimeline();
    }

    private void ApplyStartupApps()
    {
        var capture = SelectedStartup?.Capture;
        var diagnostics = SelectedStartup?.Boot?.Diagnostics ?? [];
        var rows = new List<StartupAppRow>();
        var scope = startupAppScope?.SelectedIndex ?? 0;
        var inventory = scope == 4 ? startupInventory.Entries : capture?.Inventory ?? [];
        inventory = inventory.Where(entry => !entry.IsService).ToArray();
        var visibleProcesses = capture?.Processes.Where(process => StartupFocusMatches(process) &&
            (startupSelectedInterval is null || startupSelectedInterval.Overlaps(
                process.LaunchSeconds, process.ExitSeconds ?? capture.DurationSeconds ?? 0))).ToArray() ?? [];
        if (capture is not null && scope == 0)
        {
            foreach (var item in StartupAppGrouping.Build(capture, visibleProcesses, startupSelectedInterval))
            {
                var group = item.Group;
                var entry = inventory.FirstOrDefault(entry => entry.Id == group.Id);
                var source = entry?.Source ?? "Startup entry";
                var observation = $"{group.Processes.Length:N0} recorded process lifetime" +
                    (group.Processes.Length == 1 ? "" : "s") + " matched";
                rows.Add(new("entry-group:" + group.Id, group.Name, source, item.FirstLaunch,
                    item.CpuMilliseconds, item.ReadBytes, item.WriteBytes, null, null, observation,
                    $"{group.Name}\nSource: {source}\nConfigured trigger: {entry?.Trigger ?? "--"}\n\n" +
                    $"{observation}. A match is a candidate attribution, not proof this entry caused a delay.\n" +
                    "CPU and disk totals cover the recorded processes; unknown values remain unavailable. " +
                    "RAM is the largest sample for one process, not a sum or an exact app peak.",
                    entry?.Trigger ?? "Unproven", item.LargestSampledPrivateBytes, Group: group));
            }
        }
        if (capture is not null && scope == 1)
        {
            foreach (var process in visibleProcesses)
            {
                var interval = startupSelectedInterval is { } selection ? StartupTimeline.Costs(capture, process, selection) : null;
                var entry = inventory.FirstOrDefault(entry => entry.Id == process.StartupEntryId);
                var name = System.IO.Path.GetFileName(process.Image);
                if (string.IsNullOrEmpty(name)) name = $"PID {process.ProcessId}";
                var observation = process.StartupEntryId is not null
                    ? "Observed; matched to an entry" : "Observed; no startup match";
                if (process.PresentAtTraceStart) observation += " (already running)";
                rows.Add(new("process:" + process.Id, name, entry?.Source ?? "Other recorded process",
                    process.PresentAtTraceStart ? null : process.LaunchSeconds,
                    interval is null ? process.CpuMilliseconds : interval.CpuMilliseconds,
                    interval is null ? process.ReadBytes : interval.ReadBytes, interval is null ? process.WriteBytes : interval.WriteBytes,
                    interval is null ? process.DiskRequests : null, interval is null ? process.LongestDiskServiceMilliseconds : null, observation,
                    $"{process.Image}\nPID {process.ProcessId} / session {process.SessionId}\n{process.CommandLine}\n\n" +
                    $"Source: {entry?.Source ?? "Not attributed"}\nStartup entry: {entry?.Name ?? "--"}\n" +
                    $"Configured trigger: {entry?.Trigger ?? "--"}\n{entry?.Details}\nAttribution: {process.Attribution}\n" +
                    $"Entry trigger: {process.StartupTriggerKind ?? "Unproven"} / {StartupOffset(process.StartupTriggerSeconds)}. " +
                    "Task trigger evidence is inherited by descendants; it is not their direct process-start event.\n" +
                    $"Launch: {(process.PresentAtTraceStart ? "Before observed recording" : StartupOffset(process.LaunchSeconds))}\n" +
                    $"Exit: {StartupOffset(process.ExitSeconds)}\nCPU: {StartupDuration(process.CpuMilliseconds)} ({capture.CpuMethod})\n" +
                    $"Disk read / write: {(process.ReadBytes is { } read ? Size(read) : "--")} / {(process.WriteBytes is { } write ? Size(write) : "--")}\n\n" +
                    $"Attributed disk requests: {process.DiskRequests?.ToString("N0") ?? "--"} / longest ETW disk service: {StartupDiskService(process.LongestDiskServiceMilliseconds)}\n\n" +
                    $"Timing origin: {capture.TimingOrigin}. Costs cover the recorded window, not the process's entire lifetime. " +
                    "Disk time is not app wait. Command matches are candidates; app readiness is unmeasured.",
                    process.StartupTriggerKind ?? "Unproven",
                    interval is null
                        ? process.Memory.Select(sample => sample.PrivateWorkingSetBytes).Max()
                        : interval.PeakPrivateWorkingSetBytes,
                    process));
            }
        }
        foreach (var diagnostic in scope == 2 ? diagnostics.Where(item => item.Category != "Service") : [])
        {
            var itemName = diagnostic.FriendlyName == diagnostic.Name
                ? diagnostic.Name : $"{diagnostic.FriendlyName} ({diagnostic.Name})";
            rows.Add(new("diagnostic:" + diagnostic.Id, itemName, $"Windows {diagnostic.Category}",
                null, null, null, null, null, null,
                $"Windows flagged; extra {StartupDuration(diagnostic.DegradationMilliseconds)}",
                StartupDiagnosticDetails(diagnostic)));
        }
        foreach (var entry in inventory.Where(entry =>
            scope is 3 or 4 &&
            (scope == 4 || capture is not null && !capture.Processes.Any(process => process.StartupEntryId == entry.Id))))
        {
            var state = scope == 4 ? entry.Enabled switch
            {
                true => "Enabled; not measured",
                false => "Disabled; not measured",
                _ => "State unknown; not measured"
            } : "Not matched; may have run";
            rows.Add(new("entry:" + entry.Id, entry.Name, entry.Source, null, null, null, null, null, null, state,
                $"{entry.Name}\n{entry.Source}\n{entry.Command}\n\nTrigger: {entry.Trigger}\n" +
                $"Enabled: {(entry.Enabled is { } enabled ? enabled ? "Yes" : "No" : "Unknown")}\n{entry.Details}\n\n" +
                (capture is null || scope == 4 ? "Current configuration, not a reconstruction of entries configured during the selected historical boot."
                    : "Configuration at recording setup; unmatched entries may still have run."),
                entry.Trigger + " (configured)"));
        }
        var query = startupAppSearch.Text.Trim();
        var matches = rows.Where(row => query.Length == 0 || startupApps.MatchesSearch(row, query)).ToArray();
        startupApps.EmptyMessage = query.Length > 0 ? "No matching startup apps." : scope switch
        {
            0 => capture is null ? "No recording for this startup. Record the next startup to see observed app activity." : "No startup process matches were observed.",
            1 => capture is null ? "No recording for this startup." : "No recorded processes are available.",
            2 => "Windows did not report any selected slow items for this boot.",
            3 => capture is null ? "No recording for this startup." : "No unmatched configured entries.",
            _ => "No currently configured startup apps were found."
        };
        startupApps.SetRows(matches);
        startupAppsClearFocus.Visibility = startupTimelineFocus is null ? Visibility.Collapsed : Visibility.Visible;
        startupAppSummary.Text = $"{matches.Length:N0} of {rows.Count:N0} items" +
            (startupTimelineFocus is not null ? " | App filter active" : "") +
            (startupSelectedInterval is { } selected ? $" | Selected time {StartupTimelineTime(selected.StartSeconds)} - {StartupTimelineTime(selected.EndSeconds)}" : "") +
            (scope == 4 && startupInventory.Warnings.Length > 0 ? " | Current inventory incomplete; see Advanced > Measurement details" : "");
        RenderStartupActivity();
    }

    private void ApplyStartupHistory()
    {
        var comparable = StartupHistoryPresentation.EarlierComparable(SelectedStartup?.Boot, startupBoots.Boots);
        startupHistoryReferenceUpdating = true;
        try
        {
            startupHistoryReference.Items.Clear();
            foreach (var boot in comparable)
                startupHistoryReference.Items.Add(new ComboBoxItem { Tag = boot.Id,
                    Content = $"{StartupDate(boot.BootStartUtc ?? boot.ReportedUtc)} · {boot.BootKind}" });
            if (!comparable.Any(boot => boot.Id == startupHistoryReferenceId))
                startupHistoryReferenceId = comparable.FirstOrDefault()?.Id;
            startupHistoryReference.SelectedItem = startupHistoryReference.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(item => item.Tag as string == startupHistoryReferenceId);
            startupHistoryReference.IsEnabled = comparable.Length > 0;
        }
        finally { startupHistoryReferenceUpdating = false; }
        RenderStartupHistoryComparison();
        var query = startupHistorySearch.Text.Trim();
        var matches = startupRuns.Where(run => query.Length == 0 || startupHistory.MatchesSearch(run, query)).ToArray();
        startupHistory.EmptyMessage = query.Length > 0 ? "No matching boot history." : "No Windows boot records or startup recordings available.";
        startupHistory.SetRows(matches);
        startupHistory.SetSelected(startupSelectedRun is { } id ? new[] { id } : Array.Empty<string>());
        startupHistorySummary.Text = $"{matches.Length:N0} of {startupRuns.Length:N0} records";
    }

    private void RenderStartupHistoryComparison()
    {
        var selected = SelectedStartup?.Boot;
        var previous = StartupHistoryPresentation.EarlierComparable(selected, startupBoots.Boots)
            .FirstOrDefault(boot => boot.Id == startupHistoryReferenceId);
        startupHistorySelected.Text = selected is null ? "--" :
            $"{StartupDate(selected.BootStartUtc ?? selected.ReportedUtc)}\n{selected.BootKind}";
        startupHistoryPrevious.Text = previous is null ? "--" :
            $"{StartupDate(previous.BootStartUtc ?? previous.ReportedUtc)}\n{previous.BootKind}";
        double?[] timings = [selected?.MainPathMilliseconds, previous?.MainPathMilliseconds,
            selected?.PostBootMilliseconds, previous?.PostBootMilliseconds,
            selected?.SignInWaitMilliseconds, previous?.SignInWaitMilliseconds];
        var fractions = StartupHistoryPresentation.BarFractions(timings);
        for (var index = 0; index < timings.Length; index++)
        {
            startupHistoryBars[index].Visibility = fractions[index] is null ? Visibility.Collapsed : Visibility.Visible;
            startupHistoryBars[index].Value = fractions[index] ?? 0;
            startupHistoryBarValues[index].Text = fractions[index] is null ? "Unavailable" : StartupHeadlineDuration(timings[index]);
        }
        startupHistoryDifference.Text = previous is null
            ? "No comparable earlier startup."
            : StartupHistoryPresentation.Difference(selected, previous);
        ToolTipService.SetToolTip(startupHistoryDifference, "Sign-in wait is measured separately; app readiness is not measured.");
    }

    private string StartupMeasurementDetails()
    {
        var run = SelectedStartup;
        var text = new StringBuilder(
            "Phases: Windows Diagnostics-Performance; transition: Kernel-Boot.\n" +
            "Process activity: WPR recording.\n" +
            "Gaps, firmware time and app readiness: unmeasured.\n" +
            "Settled: observed low activity, not app readiness.\n" +
            "Inventory: read-only configuration, not verified execution.\n\n");
        if (run?.Boot is { } boot)
            text.AppendLine($"Report: {StartupDate(boot.ReportedUtc)}\nBoot start: {StartupDate(boot.BootStartUtc)}\n" +
                $"Reported boot end: {StartupDate(boot.BootEndUtc)}\nWindows total: {StartupDuration(boot.BootMilliseconds)}\n" +
                $"System / user boot instance: {boot.SystemBootInstance?.ToString() ?? "--"} / {boot.UserBootInstance?.ToString() ?? "--"}\n" +
                $"Windows-reported startup app count: {boot.StartupAppCount?.ToString() ?? "--"} (not a complete autostart inventory).\n");
        if (run?.Capture is { } capture)
            text.AppendLine($"Recording: {capture.Id}\n{capture.StartedUtc:O} to {capture.EndedUtc:O}\n" +
                $"Origin: {capture.TimingOrigin}\nCPU method: {capture.CpuMethod}\nLost events: {capture.EventsLost:N0}\n" +
                $"Stop: {capture.StopReason}\nPartial: {capture.Partial}\n");
        text.AppendLine($"Current configuration read: {StartupDate(startupInventory.ReadUtc == DateTime.MinValue ? null : startupInventory.ReadUtc)}");
        foreach (var warning in startupBoots.Warnings.Concat(startupInventory.Warnings)
            .Concat(run?.Boot?.Warnings ?? []).Concat(run?.Capture?.Warnings ?? []))
            text.AppendLine("\n" + warning);
        if (startupReadProblem is not null) text.AppendLine("\nError: " + startupReadProblem);
        if (startupRecordingStatus is { } status) text.AppendLine($"\nRecording: {status.State}\n{status.Detail}");
        return text.ToString();
    }

    private async Task ArmStartupAsync()
    {
        if (startupBusy || startupRecordingStatus?.CanArm != true) return;
        var postLogonSeconds = startupPostLogonWindow.SelectedIndex switch
        {
            0 => 300, 1 => 600, 2 => 900,
            _ => 0
        };
        if (postLogonSeconds == 0) { Notify("Select a post-sign-in recording duration."); return; }
        var dialog = NewDialog("Record next startup?");
        var detailedWaits = startupDetailedWaits.IsChecked == true;
        dialog.Content = new TextBlock
        {
            Text = "Saves process names, command lines, CPU, disk, memory and shell response locally.\n" +
                "Adds diagnostic overhead and temporary hidden tasks; startup entries stay unchanged.\n" +
                (detailedWaits ? "Detailed waits add overhead and may shorten coverage.\n" : "") +
                "Kernel trace and analysis files have no size limit and can use substantial disk space.\n" +
                $"Stops {postLogonSeconds / 60} minutes after verified sign-in, 20 minutes after boot, or if the auxiliary event trace nears its limit.\n" +
                "Restart Windows yourself when ready.",
            TextWrapping = TextWrapping.Wrap, MaxWidth = 540,
        };
        dialog.PrimaryButtonText = "Record next startup";
        dialog.CloseButtonText = "Cancel";
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;
        SetStartupBusy(true);
        startupRecordingText.Text = "Preparing next startup recording...";
        try
        {
            startupInventory = await Task.Run(StartupInventoryReader.Read, startupShutdown.Token);
            startupRecordingStatus = await startupRecorder.ArmAsync(startupInventory.Entries, startupShutdown.Token, postLogonSeconds, detailedWaits);
            startupReadProblem = null;
        }
        catch (OperationCanceledException) when (startupShutdown.IsCancellationRequested) { }
        catch (Exception exception)
        {
            Trace.WriteLine($"Startup arming failed: {exception}");
            startupReadProblem = exception.Message;
            Notify("Startup recording was not armed: " + exception.Message);
        }
        finally { if (!closed) SetStartupBusy(false); }
    }

    private async Task CancelStartupAsync()
    {
        if (startupBusy || startupRecordingStatus?.CanCancel != true) return;
        var dialog = NewDialog("Cancel startup recording?");
        dialog.Content = "Removes only this app's pending boot recording and hidden cleanup task. Other recordings are left alone.";
        dialog.PrimaryButtonText = "Cancel recording";
        dialog.CloseButtonText = "Keep recording";
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;
        SetStartupBusy(true);
        startupRecordingText.Text = "Removing startup recording...";
        try
        {
            await startupRecorder.CancelAsync(startupShutdown.Token);
            startupRecordingStatus = await Task.Run(startupRecorder.ReadStatus, startupShutdown.Token);
            startupReadProblem = null;
        }
        catch (OperationCanceledException) when (startupShutdown.IsCancellationRequested) { }
        catch (Exception exception)
        {
            Trace.WriteLine($"Startup recording cancellation failed: {exception}");
            startupReadProblem = exception.Message;
            Notify("Startup recording cleanup failed: " + exception.Message);
        }
        finally { if (!closed) SetStartupBusy(false); }
    }

    private static string StartupDuration(double? milliseconds) =>
        milliseconds is { } value && double.IsFinite(value) && value >= 0 ? $"{value / 1000:0.000} s" : "--";
    private static string StartupHeadlineDuration(double? milliseconds) =>
        milliseconds is { } value && double.IsFinite(value) && value >= 0 ? $"{value / 1000:0.0} s" : "--";
    private static string StartupDiskService(double? milliseconds) =>
        milliseconds is { } value && double.IsFinite(value) && value >= 0 ? $"{value:0.0} ms" : "--";
    private static string StartupOffset(double? seconds) =>
        seconds is { } value && double.IsFinite(value) && value >= 0 ? $"+{value:0.000} s" : "--";
    private static string StartupDate(DateTime? time) =>
        time?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "--";
    private static string StartupCoverageLabel(StartupCaptureResult? capture) => StartupSummary.CoverageLabel(capture);
}
