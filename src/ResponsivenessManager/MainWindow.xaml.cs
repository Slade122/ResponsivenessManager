using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Analysis;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Recording;
using ResponsivenessManager.Core.ResourceMonitor;
using ResponsivenessManager.Services;
using ResponsivenessManager.ViewModels;

namespace ResponsivenessManager;

public sealed partial class MainWindow : Window
{

    private readonly MonitorEngine engine = new();
    private readonly ObservableCollection<ProcessItem> processes = [];
    private readonly ObservableCollection<FindingItem> findings = [];
    private readonly ObservableCollection<RecordingItem> recordings = [];
    private readonly ObservableCollection<ComparisonItem> comparison = [];
    private readonly TargetVerdictDisplay targetVerdictDisplay = new();
    private readonly UiSnapshotInbox snapshotInbox = new(256);
    private readonly SnapshotPauseTimeline snapshotPauseTimeline = new();
    private long uiSnapshotLoss;
    private long uiSchedulingFailures;
    private AppSettings settings = AppSettings.Load();
    private SymbolSettings? symbolConfiguration;
    private readonly Dictionary<Button, string> headerLabels = [];
    private string sortColumn = "Cpu";
    private readonly Dictionary<int, ImpactScore> impacts = [];
    private List<Finding> shownFindings = [];
    private readonly Dictionary<int, ObservedStall> observedStalls = [];
    private bool sortDescending = true;
    private MonitorSnapshot? lastSnapshot;
    private bool lastSnapshotWasPaused;
    private bool closed;
    private bool paused;
    private bool minimized;
    private int snapshotsTaken;
    private int? selectedProcessId;
    private bool suppressSelection;
    private ProcessInspectorWindow? processInspector;
    private readonly Queue<(DateTime Time, long Milliseconds, IReadOnlyList<ProcessRow> Processes)> recentProcesses = new();

    /// <summary>Keeps references to the last minute of process lists so a new inspector opens with history.</summary>
    private void RecordRecentProcesses(MonitorSnapshot snapshot)
    {
        if (snapshot.MonotonicMilliseconds < 0 ||
            recentProcesses.Count > 0 && snapshot.MonotonicMilliseconds <= recentProcesses.Last().Milliseconds) return;
        recentProcesses.Enqueue((snapshot.Time, snapshot.MonotonicMilliseconds, snapshot.Processes));
        while (recentProcesses.Count > 256 ||
            recentProcesses.TryPeek(out var oldest) && snapshot.MonotonicMilliseconds - oldest.Milliseconds > 60_000)
            recentProcesses.Dequeue();
    }

    private InspectorSample[] RecentInspectorSamples(ProcessIdentity identity)
    {
        var samples = new List<InspectorSample>(recentProcesses.Count);
        foreach (var (time, milliseconds, processes) in recentProcesses)
        {
            foreach (var row in processes)
            {
                if (row.ProcessId != identity.ProcessId || row.CreateTime != identity.CreateTime) continue;
                samples.Add(new InspectorSample(time, milliseconds, row));
                break;
            }
        }
        return [.. samples];
    }

    private ProcessInspectorWindow? OpenProcessInspector(ProcessRow row)
    {
        if (row.CreateTime <= 0)
        {
            Notify("Process identity is unavailable.");
            return null;
        }
        processInspector?.Close();
        var identity = row.Identity ?? new ProcessIdentity(row.ProcessId, row.CreateTime, row.Name);
        var window = new ProcessInspectorWindow(identity, () =>
        {
            var snapshot = lastSnapshot;
            var sample = snapshot?.Processes.FirstOrDefault(candidate =>
                candidate.ProcessId == identity.ProcessId && candidate.CreateTime == identity.CreateTime);
            return snapshot is not null && sample is not null
                ? new InspectorSample(snapshot.Time, snapshot.MonotonicMilliseconds, sample) : null;
        }, () => Volatile.Read(ref symbolConfiguration), () => lastSnapshot?.Processes, RecentInspectorSamples(identity));
        window.SetSampleInterval(settings.SampleIntervalMilliseconds);
        processInspector = window;
        window.Closed += (_, _) => { if (ReferenceEquals(processInspector, window)) processInspector = null; };
        window.Activate();
        return window;
    }

    private void OpenProcessCapture(ProcessRow row, bool timeTravel)
    {
        var window = OpenProcessInspector(row);
        if (window?.Content is not FrameworkElement content) return;
        async void Run()
        {
            if (timeTravel) await window.ToggleTtdAsync();
            else await window.CreateDumpFromMenuAsync();
        }
        if (content.IsLoaded) Run();
        else
        {
            RoutedEventHandler? loaded = null;
            loaded = (_, _) => { content.Loaded -= loaded; Run(); };
            content.Loaded += loaded;
        }
    }

    private static void AddProcessCaptureMenu(MenuFlyout menu, ProcessRow row, Action<ProcessRow, bool> open)
    {
        if (row.CreateTime <= 0 || row.ProcessId <= 4 || row.ProcessId == Environment.ProcessId) return;
        var dump = new MenuFlyoutItem { Text = "Create dump" };
        dump.Click += (_, _) => open(row, false);
        menu.Items.Add(dump);
        var identity = row.Identity ?? new ProcessIdentity(row.ProcessId, row.CreateTime, row.Name);
        var trace = new MenuFlyoutItem { Text = TtdRecording.Find(identity) is null ? "Record TTD" : "Stop TTD" };
        trace.Click += (_, _) => open(row, true);
        menu.Items.Add(trace);
    }

    public MainWindow()
    {
        symbolConfiguration = settings.Symbols;
        InitializeComponent();
        InitializeUpdates();
        SettingsMenuItem.KeyboardAccelerators.Add(new KeyboardAccelerator
        {
            Modifiers = Windows.System.VirtualKeyModifiers.Control,
            Key = (Windows.System.VirtualKey)188
        });
        BuildSettingsPage();
        ProcessList.ItemsSource = processes;
        FindingsList.ItemsSource = findings;
        RecordingList.ItemsSource = recordings;
        ComparisonList.ItemsSource = comparison;
        BuildResourceStrip();
        BuildTabs();
        BuildColumnSizers();
        BuildMonitor();
        BuildDefender();
        BuildStartup();
        BuildHardware();
        BuildEvents();
        BuildGraphs();
        SetUpTitleBar();
        Root.ActualThemeChanged += (_, _) => { if (settings.Theme == "Windows") ApplyAppTheme(); };
        RestoreSettings();
        if (settings.Symbols?.Validate() is { } symbolError)
            Notify("Invalid symbol settings; downloads disabled: " + symbolError);

        engine.SnapshotReady += QueueSnapshot;
        engine.RecordingFailed += error => DispatcherQueue.TryEnqueue(() =>
        {
            if (closed) return;
            SetRecording(false);
            Notify($"Recording stopped: {error}");
        });
        TtdRecording.Finished += TtdFinished;
        AppWindow.Closing += CloseInvestigationAsync;
        Closed += (_, _) =>
        {
            closed = true;
            snapshotInbox.Close();
            OverlayController.Quit();
            TtdRecording.Finished -= TtdFinished;
            processInspector?.Close();
            investigationShutdown.Cancel();
            ShutDownStartup();
            SaveSettings();
            ShutDownMonitor();
            ShutDownHardware();
            engine.Dispose();
        };
        _ = StartMonitoringAsync();
        _ = RefreshDefenderExclusionsAsync();
        LoadHardwareInventory();
        if (settings.StartOverlay && OverlayController.State == OverlayState.NotRunning)
            StartOverlay(prompt: false);
    }

    private void TtdFinished(TtdRecording recording, Exception? error) => DispatcherQueue.TryEnqueue(() =>
    {
        if (!closed) Notify(error is null ? $"TTD trace saved: {recording.Path}" : $"TTD failed: {error.Message}");
    });

    private void FitToDisplay()
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var monitor = MonitorFromWindow(hwnd, 2);
        var scale = GetDpiForMonitor(monitor, 0, out var dpiX, out _) == 0 ? dpiX / 96.0 : GetDpiForWindow(hwnd) / 96.0;
        var work = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Primary).WorkArea;
        var width = Math.Min((int)(1600 * scale), work.Width);
        var height = Math.Min((int)(900 * scale), work.Height);
        AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(work.X + (work.Width - width) / 2, work.Y + (work.Height - height) / 2, width, height));
    }

    /// <summary>Renders the window to a PNG; set RM_DEBUG_SNAPSHOT to a file path (used for headless verification).</summary>
    private async Task SaveSnapshotAsync(string path)
    {
        var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
        await bitmap.RenderAsync(Content);
        var pixels = await bitmap.GetPixelsAsync();
        using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
            (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(pixels));
        await encoder.FlushAsync();
        stream.Seek(0);
        await using var file = File.Create(path);
        await System.IO.WindowsRuntimeStreamExtensions.AsStreamForRead(stream).CopyToAsync(file);
    }

    private void QueueSnapshot(MonitorSnapshot snapshot)
    {
        if (snapshotInbox.Post(snapshot)) ScheduleSnapshotDrain();
    }

    private void ScheduleSnapshotDrain()
    {
        if (snapshotInbox.TrySchedule(() => DispatcherQueue.TryEnqueue(DrainSnapshots), out var error)) return;
        if (error is not null) Trace.WriteLine($"UI snapshot scheduling failed: {error}");
        Trace.WriteLine("UI snapshot scheduling failed; pending samples are retained for the next publish.");
    }

    private void DrainSnapshots()
    {
        if (closed) return;
        UiSnapshotInbox.Batch? batch = null;
        var completed = 0;
        var overflowRecorded = false;
        try
        {
            batch = snapshotInbox.Take(16);
            uiSchedulingFailures += batch.SchedulingFailures;
            if (batch.Overflow is { } loss)
            {
                RecordUiSnapshotLoss(loss.Count);
                overflowRecorded = true;
                graphHistory.AddGap(loss.FirstMilliseconds, loss.FirstTime);
                foreach (var instrument in resourceInstruments) instrument.AddGap(loss.FirstMilliseconds, loss.FirstTime);
            }

            var redrawGraph = false;
            MonitorSnapshot? latest = null;
            for (var index = 0; index < batch.Snapshots.Count; index++)
            {
                var snapshot = batch.Snapshots[index];
                try
                {
                    if (!snapshotPauseTimeline.TryClassify(snapshot.MonotonicMilliseconds, out var samplePaused))
                    {
                        // Pause boundaries could no longer be reconstructed; do not pretend
                        // this sample belongs to an active display interval.
                        RecordUiSnapshotLoss(1);
                        foreach (var instrument in resourceInstruments)
                            instrument.AddGap(snapshot.MonotonicMilliseconds, snapshot.Time);
                        samplePaused = true;
                    }
                    lastSnapshot = latest = snapshot;
                    lastSnapshotWasPaused = samplePaused;
                    RecordRecentProcesses(snapshot);
                    redrawGraph |= ObserveGraphs(snapshot);
                    ObserveDefenderPerformance(snapshot, samplePaused);
                    TrackAverageCpu(snapshot);
                    if (!samplePaused)
                    {
                        ObserveVerdict(snapshot);
                        ApplyResources(snapshot, render: !paused && index == batch.Snapshots.Count - 1);
                    }
                }
                catch (Exception exception)
                {
                    Trace.WriteLine($"UI snapshot observation failed: {exception}");
                    RecordUiSnapshotLoss(1);
                    graphHistory.AddGap(snapshot.MonotonicMilliseconds, snapshot.Time);
                    foreach (var instrument in resourceInstruments)
                        instrument.AddGap(snapshot.MonotonicMilliseconds, snapshot.Time);
                }
                finally { completed = index + 1; }
            }

            if (latest is not null)
            {
                try { RenderLatestSnapshot(latest, redrawGraph, lastSnapshotWasPaused); }
                catch (Exception exception)
                {
                    Trace.WriteLine($"UI snapshot rendering failed: {exception}");
                    RecordUiSnapshotLoss(1);
                }
            }
        }
        catch (Exception exception)
        {
            Trace.WriteLine($"UI snapshot drain failed: {exception}");
            if (batch is not null)
            {
                if (!overflowRecorded && batch.Overflow is { } loss) RecordUiSnapshotLoss(loss.Count);
                RecordUiSnapshotLoss(batch.Snapshots.Count - completed);
                if (completed < batch.Snapshots.Count)
                {
                    var firstMissing = batch.Snapshots[completed];
                    try
                    {
                        graphHistory.AddGap(firstMissing.MonotonicMilliseconds, firstMissing.Time);
                        foreach (var instrument in resourceInstruments)
                            instrument.AddGap(firstMissing.MonotonicMilliseconds, firstMissing.Time);
                    }
                    catch (Exception gapError) { Trace.WriteLine($"UI history gap could not be marked: {gapError}"); }
                }
            }
        }
        finally
        {
            if (snapshotInbox.Finish()) ScheduleSnapshotDrain();
        }
    }

    private void RecordUiSnapshotLoss(long count)
    {
        uiSnapshotLoss += count;
        if (defenderRecordingActive) defenderCaptureEvidence.NoteLoss(count);
    }

    private void RenderLatestSnapshot(MonitorSnapshot snapshot, bool redrawGraph, bool samplePaused)
    {
        if (Environment.GetEnvironmentVariable("RM_DEBUG_SNAPSHOT") is { Length: > 0 } snapshotPath)
        {
            // Every 4 s: switch tab, then save it 2 s later.
            var tab = ++snapshotsTaken / 4 % TabCount;
            if (snapshotsTaken % 4 == 2)
            {
                SelectTab(tab);
            }
            else if (snapshotsTaken % 4 == 0)
            {
                _ = SaveSnapshotAsync(string.Format(snapshotPath, (tab + TabCount - 1) % TabCount));
            }
        }

        if (!paused)
        {
            if (!minimized)
            {
                if (!samplePaused) ApplyVerdict(snapshot);
                ApplyVisibleTables(snapshot);
                ApplyMonitor(snapshot);
                if (redrawGraph && currentTab == GraphsTab) RenderGraphs();
            }
        }

        RenderDefenderLive();
        ApplyHardware(snapshot);
        ApplyEvents(snapshot);
        if (!minimized)
        {
            ApplyStatus(snapshot);
        }
    }

    private const int ProcessesTab = 0;
    /// <summary>Retired top-level tab; its tables live in Monitor › Drivers. Saved settings and Ctrl+4 still map here.</summary>
    private const int DriversTab = 3;

    /// <summary>Hidden tables are rebuilt when their tab is shown instead of every second.</summary>
    private void ApplyVisibleTables(MonitorSnapshot snapshot)
    {
        if (currentTab == ProcessesTab)
        {
            ApplyProcesses(snapshot);
        }
        else if (currentTab == MonitorTab && monitorPage == DriversPage)
        {
            ApplyDrivers(snapshot);
        }
    }

    private void ObserveVerdict(MonitorSnapshot snapshot)
    {
        targetVerdictDisplay.Observe(snapshot);
    }

    private void ApplyVerdict(MonitorSnapshot snapshot)
    {
        if (!targetVerdictDisplay.Accepts(snapshot)) return;
        if (targetVerdictDisplay.Update(snapshot) is { } observation)
        {
            RenderVerdict(observation, snapshot.Time);
        }

        var target = snapshot.Target;
        TargetName.Text = target?.Name ?? "No target";
        TargetTag.Text = target is null ? "" : target.Pinned ? "Pinned" : "Foreground";
        UnpinButton.Visibility = target?.Pinned == true ? Visibility.Visible : Visibility.Collapsed;

        var frames = target?.Frames;
        SetMetric(FpsText, frames is null ? null : $"{frames.Fps:0}", null);
        SetMetric(LowText, frames is null ? null : $"{frames.OnePercentLowFps:0}", null);
        SetMetric(LatencyText, target?.LatencyMs is { } latency ? $"{latency:0.0}" : null, HeatBrushes.For(Heat.Latency, target?.LatencyMs));
        ToolTipService.SetToolTip(LatencyText, target?.LatencySource is { } source
            ? $"{source} (ms), measured by FrameOverlay"
            : "Unavailable: no current supported latency measurement for this target.");
    }

    private void RenderVerdict(VerdictObservation observation, DateTime windowEnd)
    {
        var verdict = observation.Verdict;
        VerdictAccent.Background = HeatBrushes.ForLevel(verdict.Level);
        VerdictHeadline.Text = verdict.Headline;
        VerdictUpdated.Text = $"Worst observed in up to 5 s ending {windowEnd:T} · observed {observation.Time:T}";
        VerdictDetail.Text = verdict.Detail;
        VerdictDetail.Visibility = string.IsNullOrEmpty(verdict.Detail) ? Visibility.Collapsed : Visibility.Visible;

        // Live findings first, then standing hardware problems, then logged history.
        var hardware = (latestHardware ?? []).SelectMany(component => component.Observations
                .Where(observation => observation.Severity >= Severity.Warning)
                .Select(observation => new Finding(observation.Severity, Heat.LevelOf(observation.Severity), observation.Text, $"{component.Category}: see the Hardware page.") { History = true }))
            .Take(3);
        var shown = verdict.Findings.Where(f => !f.History).Concat(hardware).Concat(verdict.Findings.Where(f => f.History))
            .Where(f => f.Title != verdict.Headline && f.Title != verdict.Detail).Take(5).ToList();
        if (shown.Count != shownFindings.Count || !shown.Select(Key).SequenceEqual(shownFindings.Select(Key)))
        {
            shownFindings = shown;
            findings.Clear();
            foreach (var finding in shown)
            {
                findings.Add(new FindingItem(finding));
            }
        }

        static (string, string, double) Key(Finding finding) => (finding.Title, finding.Detail, finding.Level);

        VerdictExplanation.Visibility = !settings.VerdictEnabled || (string.IsNullOrEmpty(verdict.Detail) && shown.Count == 0)
            ? Visibility.Collapsed : Visibility.Visible;
    }

    private static void SetMetric(TextBlock block, string? text, Microsoft.UI.Xaml.Media.Brush? brush)
    {
        block.Text = text ?? "--";
        block.FontSize = text is null ? 12 : 20;
        block.Foreground = text is null ? HeatBrushes.Stale : brush ?? HeatBrushes.Neutral;
    }

    private void VerdictDetails_Click(object sender, RoutedEventArgs e)
    {
        var expanded = VerdictDetailsToggle.IsChecked == true;
        VerdictExplanationContent.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        VerdictDetailsChevron.Glyph = expanded ? "\uE70E" : "\uE70D";
    }

    private void DetailView_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ReferenceEquals(sender, HardwareView))
            HardwareSidebarColumn.Width = new GridLength(Math.Clamp(e.NewSize.Width * 0.28, 240, 460));
        else
            RecordingSidebarColumn.Width = new GridLength(Math.Clamp(e.NewSize.Width * 0.28, 240, 380));
    }

    private void VerdictPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var stacked = e.NewSize.Width < 900;
        VerdictTextColumn.Width = new GridLength(1, GridUnitType.Star);
        VerdictMetricsColumn.Width = stacked ? new GridLength(0) : GridLength.Auto;
        Grid.SetRow(VerdictMetrics, stacked ? 1 : 0);
        Grid.SetColumn(VerdictMetrics, stacked ? 1 : 2);
        VerdictMetrics.HorizontalAlignment = stacked ? HorizontalAlignment.Left : HorizontalAlignment.Right;
    }

    private void ApplyProcesses(MonitorSnapshot snapshot)
    {
        UpdateGpuMemoryHeaders(snapshot);
        var targetCurrent = targetVerdictDisplay.Accepts(snapshot);
        var pinned = targetCurrent && snapshot.Target?.Pinned == true;
        var filter = FilterBox.Text.Trim();
        var showAll = ShowAllBox.IsChecked == true;

        impacts.Clear();
        foreach (var row in snapshot.Processes)
            impacts[row.ProcessId] = ResponsivenessImpact.For(row, observedStalls, snapshot.Time);
        var displayRows = targetCurrent ? snapshot.Processes : snapshot.Processes.Select(row => row with { IsTarget = false });
        if (ProcessTreeToggle.IsChecked == true)
        {
            ApplyProcessTree(displayRows.ToArray(), filter, showAll, pinned);
            return;
        }
        var rows = Sort(displayRows.Where(row => filter.Length > 0 ? MatchesFilter(row, filter) :
            showAll || IsInteresting(row) || impacts[row.ProcessId].Score >= ResponsivenessImpact.DisplayFloor));

        suppressSelection = true;
        try
        {
            Resize(processes, rows.Count, () => new ProcessItem());
            var selectedIndex = -1;
            for (var i = 0; i < rows.Count; i++)
            {
                processes[i].Update(rows[i], pinned, impacts.GetValueOrDefault(rows[i].ProcessId));
                processes[i].UpdateGpuMemory(rows[i], processGpuMemoryAdapters);
                if (rows[i].ProcessId == selectedProcessId)
                {
                    selectedIndex = i;
                }
            }

            // Slots are reused across re-sorts, so the selection follows the process, not the slot.
            if (ProcessList.SelectedIndex != selectedIndex)
            {
                ProcessList.SelectedIndex = selectedIndex;
            }
        }
        finally
        {
            suppressSelection = false;
        }

        UpdateProcessStatus(rows.Count, snapshot.Processes.Count, filter);
        QueueColumnFit(processColumns);
    }

    private void UpdateProcessStatus(int visible, int total, string filter)
    {
        ProcessCountText.Text = visible == total ? $"{total} processes" : $"{visible} of {total} processes";
        ProcessEmptyText.Visibility = visible == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (visible == 0)
            ProcessEmptyText.Text = total == 0 ? "No process data is available."
                : filter.Length > 0 ? "No processes match this search."
                : "No active processes to show. Turn on All processes to see everything.";
    }

    private static bool MatchesFilter(ProcessRow row, string filter) =>
        row.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) || row.ProcessId.ToString().StartsWith(filter, StringComparison.Ordinal);

    private static bool IsInteresting(ProcessRow row) =>
        row.IsTarget || row.Hung || row.CpuPercent >= 0.05 || row.CpuMinuteAverage >= 0.05 || row.PresentsPerSecond > 0 || row.HardFaultsPerSecond >= 1 ||
        row.DiskLatencyMs is not null || row.DiskReadRateMBps + row.DiskWriteRateMBps >= 0.05 || row.UiResponseMs is not null || row.GpuPercent >= 0.5 ||
        row.NetworkReceiveRateMbps >= 0.01 || row.NetworkSendRateMbps >= 0.01;

    private List<ProcessRow> Sort(IEnumerable<ProcessRow> rows, IReadOnlyDictionary<int, ProcessTreeTotals>? totals = null,
        IReadOnlySet<int>? groups = null)
    {
        Func<ProcessRow, double> key = sortColumn switch
        {
            "Thread" => row => row.BusiestThreadPercent,
            "Threads" => row => row.ThreadCount,
            "Switches" => row => row.ContextSwitchesPerSecond,
            "CpuTime" => row => row.CpuTime,
            "CpuMinute" => row => row.CpuMinuteAverage,
            "CpuWait" => row => row.CpuWaitP99Ms ?? -1,
            "Impact" => row => impacts.GetValueOrDefault(row.ProcessId).Score,
            "Input" => row => row.Hung ? double.MaxValue : row.UiResponseMs ?? -1,
            "Frames" => row => row.PresentsPerSecond,
            "Gpu" => row => row.GpuPercent,
            "Busy" => row => row.BusyCpuPercent ?? -1,
            "Vram" => row => row.GpuDedicatedBytes,
            "Memory" => row => row.WorkingSetBytes,
            "Private" => row => row.PrivateBytes,
            "Faults" => row => row.HardFaultsPerSecond,
            "Handles" => row => row.HandleCount,
            "Read" => row => row.DiskReadRateMBps ?? -1,
            "Write" => row => row.DiskWriteRateMBps ?? -1,
            "Disk" => row => row.DiskLatencyMs ?? -1,
            "Down" => row => row.NetworkReceiveRateMbps ?? -1,
            "Up" => row => row.NetworkSendRateMbps ?? -1,
            _ => row => row.CpuPercent,
        };

        if (totals is not null)
            key = sortColumn switch
            {
                "Memory" => row => totals[row.ProcessId].WorkingSetBytes,
                "Private" => row => totals[row.ProcessId].PrivateBytes,
                "Read" => row => totals[row.ProcessId].ReadMBps ?? -1,
                "Write" => row => totals[row.ProcessId].WriteMBps ?? -1,
                "Down" => row => totals[row.ProcessId].ReceiveMbps ?? -1,
                "Up" => row => totals[row.ProcessId].SendMbps ?? -1,
                "Cpu" => row => totals[row.ProcessId].CpuPercent,
                _ => key,
            };

        if (sortColumn.StartsWith("GpuMemory:", StringComparison.Ordinal))
        {
            var id = sortColumn["GpuMemory:".Length..];
            ulong? luid = ulong.TryParse(id, out var parsed) ? parsed : null;
            key = row => row.GpuMemoryAllocations.FirstOrDefault(memory => memory.AdapterLuid == luid)?.DedicatedBytes ?? -1;
        }
        if (groups is not null && sortColumn is not ("Name" or "Cpu" or "Memory" or "Private" or "Read" or "Write" or "Down" or "Up"))
        {
            var processKey = key;
            key = row => groups.Contains(row.ProcessId) ? -1 : processKey(row);
        }
        var ordered = rows.OrderByDescending(row => row.IsTarget);
        ordered = sortColumn == "Name"
            ? sortDescending
                ? ordered.ThenByDescending(row => row.Name, StringComparer.OrdinalIgnoreCase)
                : ordered.ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
            : sortDescending ? ordered.ThenByDescending(key) : ordered.ThenBy(key);
        return [.. ordered.ThenBy(row => row.ProcessId)];
    }

    /// <summary>Grows or shrinks a slot list at the end so existing containers are reused, never moved.</summary>
    private static void Resize<T>(ObservableCollection<T> slots, int count, Func<T> create)
    {
        while (slots.Count > count)
        {
            slots.RemoveAt(slots.Count - 1);
        }

        while (slots.Count < count)
        {
            slots.Add(create());
        }
    }

    private void ApplyStatus(MonitorSnapshot snapshot)
    {
        var status = snapshot.Status;
        var kernel = status.KernelTracing
            ? $"Kernel tracing on{(status.EventsLost > 0 ? $" · {status.EventsLost:#,0} events dropped since start" : "")}"
            : $"Kernel trace unavailable{(status.KernelError is { } error ? $" ({error})" : "")}";
        if (status.TraceHealth is { } health)
        {
            if (health.NewKernelEventsLost is > 0 || health.NewPresentEventsLost is > 0)
                kernel += $" · new loss: kernel {health.NewKernelEventsLost?.ToString("N0") ?? "unknown"}, graphics {health.NewPresentEventsLost?.ToString("N0") ?? "unknown"}";
            if (health.FilterSharedWithKernel)
                kernel += " · minifilter shares kernel trace";
            else if (health.Filter is { } filterLoss && (filterLoss.EventsLost > 0 || filterLoss.RealTimeBuffersLost > 0))
                kernel += $" · minifilter: {filterLoss.EventsLost:N0} events, {filterLoss.RealTimeBuffersLost:N0} buffers dropped";
            else if (health.FilterAttributionIncomplete)
                kernel += " · minifilter attribution incomplete";
            else if (health.FilterError is not null || health.Filter is null || health.Filter.Error is not null || !health.FilterConsumerAlive)
                kernel += " · minifilter unavailable";
            if (health.LastSchedulerEventAgeMilliseconds is > 5000 and var age)
                kernel += $" · last scheduler event {age / 1000:F1}s ago";
            static string Session(string name, Core.Collectors.TraceSessionStatistics stats, bool alive) =>
                stats.Error is { } error ? $"{name}: status unavailable (Windows error {error})" :
                $"{name}: {stats.EventsLost:N0} events lost since session start, {stats.FreeBuffers:N0}/{stats.BufferCount:N0} buffers free, " +
                $"{stats.RealTimeBuffersLost:N0} real-time buffers lost since session start; consumer {(alive ? "running" : "stopped")}";
            ToolTipService.SetToolTip(StatusText, Session("Kernel", health.Kernel, health.KernelConsumerAlive) + "\n" +
                Session("Graphics", health.Present, health.PresentConsumerAlive) + "\n" +
                (health.Filter is { } filter ? Session("Minifilter", filter, health.FilterConsumerAlive) :
                    $"Minifilter: unavailable ({health.FilterError ?? "session not started"})") + "\n" +
                (health.FilterSharedWithKernel ? $"Separate minifilter session unavailable: {health.FilterError}\n" : "") +
                (health.FilterAttributionIncomplete ? "Minifilter attribution exceeded its pending-event budget.\n" : "") +
                (health.LastSchedulerEventAgeMilliseconds is { } schedulerAge ? $"Last processed scheduler event: {schedulerAge:F0} ms ago." :
                    "Scheduler delivery age unavailable."));
        }
        else ToolTipService.SetToolTip(StatusText, null);
        var overlay = status.SystemTelemetryAvailable ? "Native system collection" : "System collection unavailable";
        if (status.TelemetryExportError is { } exportError) overlay += $" · Overlay export unavailable: {exportError}";
        var recording = engine.Recorder.IsRecording ? $"   ·   Recording {Path.GetFileName(engine.Recorder.CurrentPath)}" : "";
        var pausedText = paused ? "PAUSED (Ctrl+P)   ·   " : "";
        var uiLoss = uiSnapshotLoss > 0 ? $"UI history incomplete: {uiSnapshotLoss:N0} sample(s) lost   ·   " : "";
        var uiDelay = uiSchedulingFailures > 0 ? $"UI refresh delayed: {uiSchedulingFailures:N0} scheduling failure(s)   ·   " : "";
        StatusText.Text = $"{NoticePrefix}{uiLoss}{uiDelay}{pausedText}{kernel}   ·   {overlay}   ·   This app {status.SelfCpuPercent:0.0}% CPU{recording}";
        RefreshOverlayState();
    }

    private void SortHeader_Click(object sender, RoutedEventArgs e)
    {
        var column = (string)((Button)sender).Tag;
        sortDescending = column == sortColumn ? !sortDescending : column != "Name";
        sortColumn = column;
        UpdateSortArrows();
        if (lastSnapshot is not null)
        {
            ApplyProcesses(lastSnapshot);
        }
    }

    private void UpdateSortArrows()
    {
        foreach (var button in ProcessHeader.Children.OfType<Button>()
                     .Append(ProcessNameHeader).Concat(GpuMemoryHeaders.Children.OfType<Button>()))
        {
            if (!headerLabels.TryGetValue(button, out var label))
            {
                label = button.Content as string ?? "";
                headerLabels[button] = label;
            }

            var sorted = (string)button.Tag == sortColumn;
            button.Content = sorted ? $"{label} {(sortDescending ? "\u25BE" : "\u25B4")}" : label;
            button.Foreground = sorted ? HeatBrushes.Neutral : HeatBrushes.Label;
            button.FontWeight = sorted ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(button,
                sorted ? $"Sorted {(sortDescending ? "descending" : "ascending")}. Activate to reverse."
                    : "Activate to sort this column.");
        }
    }

    private void ProcessList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        for (var element = e.OriginalSource as DependencyObject; element is not null && element != ProcessList;
             element = VisualTreeHelper.GetParent(element))
            if (element is Button) return;

        if ((e.OriginalSource as FrameworkElement)?.DataContext is ProcessItem { Row: not null } item)
        {
            Pin(item);
        }
    }

    private void Pin(ProcessItem item)
    {
        targetVerdictDisplay.Request(engine.SetPinnedProcess(item.ProcessId));
        ShowTargetPending(item.Name, pinned: true);
    }

    private void UnpinButton_Click(object sender, RoutedEventArgs e) => Unpin();

    private void Unpin()
    {
        targetVerdictDisplay.Request(engine.SetPinnedProcess(null));
        ShowTargetPending("Waiting for foreground target", pinned: false);
    }

    private void ShowTargetPending(string name, bool pinned)
    {
        TargetName.Text = name;
        TargetTag.Text = pinned ? "Pinned" : "Foreground";
        UnpinButton.Visibility = pinned ? Visibility.Visible : Visibility.Collapsed;
        VerdictAccent.Background = HeatBrushes.Stale;
        VerdictHeadline.Text = "Waiting for target sample";
        VerdictUpdated.Text = paused ? "Resume to update target readings." : "";
        VerdictDetail.Text = "";
        VerdictDetail.Visibility = Visibility.Collapsed;
        VerdictExplanation.Visibility = Visibility.Collapsed;
        shownFindings.Clear();
        findings.Clear();
        SetMetric(FpsText, null, null);
        SetMetric(LowText, null, null);
        SetMetric(LatencyText, null, null);
        ToolTipService.SetToolTip(LatencyText, "Waiting for a current target sample.");
        if (lastSnapshot is { } snapshot) ApplyProcesses(snapshot);
    }

    private void RecordButton_Click(object sender, RoutedEventArgs e) => SetRecording(RecordButton.IsChecked == true);

    private void SetRecording(bool record)
    {
        if (record != engine.Recorder.IsRecording)
        {
            try
            {
                if (record)
                {
                    engine.StartRecording(lastSnapshot?.Target?.Name);
                }
                else
                {
                    engine.StopRecording();
                    if (RecordingsView.Visibility == Visibility.Visible)
                    {
                        LoadRecordings();
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Trace.WriteLine($"Recording operation failed: {exception}");
                Notify($"Recording operation failed: {exception.Message}");
            }
        }

        record = engine.Recorder.IsRecording;
        RecordButton.IsChecked = record;
        RecordText.Text = record ? "Stop" : "Record";
        RecordMenuItem.Text = record ? "Stop recording" : "Start recording";
    }

    private void LoadRecordings()
    {
        recordings.Clear();
        comparison.Clear();
        var directory = engine.Recorder.Directory;
        if (!Directory.Exists(directory))
        {
            return;
        }

        foreach (var path in Directory.EnumerateFiles(directory, "*.jsonl").OrderByDescending(path => path))
        {
            if (path == engine.Recorder.CurrentPath)
            {
                continue;
            }

            try
            {
                if (RecordingSummary.Load(path) is { } summary)
                {
                    recordings.Add(new RecordingItem(summary));
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Trace.WriteLine($"Recording could not be read: {path}: {exception}");
                Notify($"Could not read recording {Path.GetFileName(path)}: {exception.Message}");
            }
        }
    }

    private IReadOnlyList<ComparisonRow> comparisonRows = [];

    private void NotableOnly_Click(object sender, RoutedEventArgs e) => ShowComparisonRows();

    private void ShowComparisonRows()
    {
        comparison.Clear();
        var notableOnly = NotableOnlyCheck.IsChecked == true;
        var shown = comparisonRows.Where(row => !notableOnly || row.Notable || row.Group == ComparisonRow.SummaryGroup).ToArray();
        string? group = null;
        foreach (var row in shown)
        {
            if (row.Group != group)
            {
                group = row.Group;
                comparison.Add(ComparisonItem.Header(group));
            }

            comparison.Add(new ComparisonItem(row));
        }

        ComparisonCount.Text = $"{shown.Length} of {comparisonRows.Count} statistics";
        for (var column = 0; column < ComparisonHeader.ColumnDefinitions.Count; column++)
        {
            if (comparisonColumns.IsAutomatic(column))
            {
                comparisonColumns.OfferContentWidth(column, MeasureComparisonColumn(column));
            }
        }
        QueueColumnFit(comparisonColumns);
    }

    private void RecordingList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        comparison.Clear();
        var selected = RecordingList.SelectedItems.Cast<RecordingItem>().OrderBy(item => item.Summary.Start).ToList();
        UpdateRecordingDetails(selected);
        NotableOnlyCheck.IsEnabled = selected.Count == 2;
        RecordingEmptyText.Visibility = selected.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (selected.Count == 1)
        {
            var summary = selected[0].Summary;
            CompareTitle.Text = selected[0].Title;
            BeforeHeader.Text = "";
            AfterHeader.Text = "Value";
            comparisonRows = RecordingComparison.Compare(summary, summary).Select(row => row with { Before = "", Change = "", Improved = null, Notable = true }).ToArray();
            ShowComparisonRows();
        }
        else if (selected.Count == 2)
        {
            CompareTitle.Text = $"{selected[0].Title}  →  {selected[1].Title}";
            BeforeHeader.Text = "Before";
            AfterHeader.Text = "After";
            comparisonRows = RecordingComparison.Compare(selected[0].Summary, selected[1].Summary);
            ShowComparisonRows();
        }
        else
        {
            comparisonRows = [];
            ComparisonCount.Text = "";
            CompareTitle.Text = selected.Count == 0
                ? "Select a recording"
                : "Select one recording for its summary, or two to compare.";
        }
    }

    private void UpdateRecordingDetails(IReadOnlyList<RecordingItem> selected)
    {
        if (selected.Count is 0 or > 2)
        {
            RecordingReadings.Children.Clear();
            RecordingEvidence.Visibility = Visibility.Collapsed;
            ToolTipService.SetToolTip(ComparisonTable, null);
            return;
        }

        RecordingReadings.Children.Clear();
        RecordingEvidence.Visibility = Visibility.Visible;
        foreach (var item in selected)
        {
            var evidence = new TextBlock
            {
                Text = $"{item.Subtitle}\n{Causes(item.Summary)}",
                TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontSize = Services.Ui.FontSize(12)
            };
            ToolTipService.SetToolTip(evidence, item.Summary.Path);
            var capture = new StackPanel { Spacing = 6 };
            capture.Children.Add(new TextBlock { Text = item.Title, TextWrapping = TextWrapping.Wrap, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            var actions = new Controls.WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 6 };
            actions.Children.Add(DefenderButton("Show file", "ShowRecordingFile", (_, _) =>
            {
                try
                {
                    if (!File.Exists(item.Summary.Path)) throw new FileNotFoundException("The selected recording is no longer available.");
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.Summary.Path}\"") { UseShellExecute = true });
                }
                catch (Exception exception) when (exception is IOException or System.ComponentModel.Win32Exception)
                {
                    Notify($"Could not show recording: {exception.Message}");
                }
            }));
            actions.Children.Add(DefenderButton("Export copy...", "ExportRecording", async (_, _) => await ExportRecordingAsync(item)));
            capture.Children.Add(actions);
            RecordingReadings.Children.Add(Controls.ActivityReadings.Row(capture, evidence));
        }
        ToolTipService.SetToolTip(ComparisonTable, selected.Count == 2
            ? "Descriptive differences only. Workload, sampling coverage and normal variation can differ; colors do not establish a tuning benefit."
            : null);
    }

    private async Task ExportRecordingAsync(RecordingItem item)
    {
        var picker = new Windows.Storage.Pickers.FileSavePicker { SuggestedFileName = Path.GetFileNameWithoutExtension(item.Summary.Path) };
        picker.FileTypeChoices.Add("JSON Lines recording", [".jsonl"]);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WindowHandle);
        try
        {
            if (await picker.PickSaveFileAsync() is not { } destination) return;
            if (string.Equals(destination.Path, item.Summary.Path, StringComparison.OrdinalIgnoreCase))
            {
                Notify("Choose a different file for the recording copy.");
                return;
            }
            File.Copy(item.Summary.Path, destination.Path, overwrite: true);
            Notify("Recording copy exported.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            Notify($"Could not export recording: {exception.Message}");
        }
    }

    private static string Causes(RecordingSummary summary) =>
        summary.HitchCauses.Count == 0
            ? summary.Hitches == 0 ? "No hitches in valid samples." : $"{summary.Hitches} hitches recorded; cause data unavailable."
            : string.Join(", ", summary.HitchCauses.Select(cause => $"{cause.Cause} {cause.Count}"));

    private void OpenRecordings_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(engine.Recorder.Directory);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{engine.Recorder.Directory}\"") { UseShellExecute = true });
    }

    private void DeleteRecordings_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in RecordingList.SelectedItems.Cast<RecordingItem>().ToList())
        {
            try
            {
                File.Delete(item.Summary.Path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Trace.WriteLine($"Recording could not be deleted: {item.Summary.Path}: {exception}");
                Notify($"Could not delete recording: {exception.Message}");
            }
        }

        LoadRecordings();
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);
}
