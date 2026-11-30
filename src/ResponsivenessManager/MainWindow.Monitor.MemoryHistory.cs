using ResponsivenessManager.Services;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using ResponsivenessManager.Controls;
using ResponsivenessManager.Core.ResourceMonitor;
using ResponsivenessManager.ViewModels;
using Windows.UI;

namespace ResponsivenessManager;

public sealed partial class MainWindow
{
    private readonly MemoryUsageHistory memoryUsageHistory = new();
    private readonly List<(string Key, string? Capacity, string Title, ResourceHistoryVisual Plot, TextBlock Reading, TextBlock Axis)> memoryHistoryPlots = [];
    private long memoryHistoryRendered = -2, memoryHistoryDrawEnd;
    private int memoryHistoryRenderedMinutes;

    private FrameworkElement BuildMemoryUsageHistory()
    {
        var body = new StackPanel { Spacing = 10 };
        var toolbar = new Grid { ColumnSpacing = 12 };
        toolbar.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        toolbar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var title = MemoryText("Memory history", 14);
        title.FontWeight = FontWeights.SemiBold;
        title.VerticalAlignment = VerticalAlignment.Center;
        toolbar.Children.Add(title);
        var range = new ComboBox { Width = 140 };
        foreach (var minutes in new[] { 1, 5, 15 })
            range.Items.Add(new ComboBoxItem { Content = minutes == 1 ? "1 minute" : $"{minutes} minutes", Tag = minutes });
        range.SelectedIndex = settings.MemoryHistoryMinutes switch { 5 => 1, 15 => 2, _ => 0 };
        AutomationProperties.SetAutomationId(range, "MemoryHistoryRange");
        AutomationProperties.SetName(range, "Memory history");
        ToolTipService.SetToolTip(range,
            "Windows memory counter history, retained for 15 minutes while resource counters are active. " +
            "Gaps mean missing samples or paused/inactive collection. History starts with this session.");
        range.SelectionChanged += (_, _) =>
        {
            if (range.SelectedItem is not ComboBoxItem { Tag: int minutes }) return;
            settings.MemoryHistoryMinutes = minutes;
            RenderMemoryUsageHistory(rangeChanged: true);
            if (!settings.TrySave(out var error)) Notify($"Could not save memory history: {error}");
        };
        Grid.SetColumn(range, 1);
        toolbar.Children.Add(range);
        body.Children.Add(toolbar);
        var plots = new Grid { ColumnSpacing = 24, RowSpacing = 14 };
        void Add(string key, string? capacity, string label, Color accent, string help)
        {
            var group = new StackPanel { Spacing = 5 };
            var heading = MemoryText(label, 12);
            heading.Foreground = HeatBrushes.Label;
            var reading = MemoryText("--", 18);
            AutomationProperties.SetAutomationId(reading, "MemoryHistory" + key + "Reading");
            var plot = new ResourceHistoryVisual(accent, inspect: true)
            {
                Height = 140,
                InspectionLabel = label,
                FormatValue = value => key is MemoryUsageHistory.Faults or MemoryUsageHistory.PageFaults ? $"{value:0.#}/s" : Size((long)value),
            };
            AutomationProperties.SetAutomationId(plot, "MemoryHistory" + key + "Plot");
            AutomationProperties.SetName(plot, label + " history");
            AutomationProperties.SetHelpText(plot, help);
            var axis = MemoryText("", 11);
            axis.Foreground = HeatBrushes.Label;
            AutomationProperties.SetAutomationId(axis, "MemoryHistory" + key + "Axis");
            ToolTipService.SetToolTip(heading, help);
            group.Children.Add(heading);
            group.Children.Add(reading);
            group.Children.Add(plot);
            group.Children.Add(axis);
            memoryHistoryPlots.Add((key, capacity, label, plot, reading, axis));
            plots.Children.Add(group);
        }
        Add(MemoryUsageHistory.Physical, MemoryUsageHistory.PhysicalCapacity, "Physical RAM in use",
            ThemePalette.SeriesPurple2, "Windows physical RAM in use; excludes reusable standby/free RAM and hardware-reserved RAM.");
        Add(MemoryUsageHistory.Commit, MemoryUsageHistory.CommitCapacity, "Committed memory",
            ThemePalette.SeriesCyan5, "Virtual backing promised by Windows, not physical RAM usage. Scale includes the commit limit seen in the selected window.");
        Add(MemoryUsageHistory.PageFaults, null, "Page faults/s",
            ThemePalette.SeriesIndigo2, @"System-wide \Memory\Page Faults/sec, including faults resolved without disk access and hard faults. High counts alone do not establish memory pressure.");
        Add(MemoryUsageHistory.Faults, null, "Hard faults/s",
            ThemePalette.SeriesTeal1, "Disk-backed page faults summed across sampled processes, not hardware errors or memory bandwidth. Short-lived processes can be missed.");
        var columns = 0;
        void Arrange()
        {
            var count = plots.ActualWidth >= 1400 ? 4 : plots.ActualWidth >= 650 ? 2 : 1;
            if (columns == count) return;
            columns = count;
            plots.ColumnDefinitions.Clear();
            plots.RowDefinitions.Clear();
            for (var index = 0; index < count; index++)
                plots.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            for (var index = 0; index < (plots.Children.Count + count - 1) / count; index++)
                plots.RowDefinitions.Add(new() { Height = GridLength.Auto });
            for (var index = 0; index < plots.Children.Count; index++)
            {
                Grid.SetColumn((FrameworkElement)plots.Children[index], index % count);
                Grid.SetRow((FrameworkElement)plots.Children[index], index / count);
            }
        }
        plots.SizeChanged += (_, _) => Arrange();
        Arrange();
        body.Children.Add(plots);
        var note = MemoryText("Page faults: system-wide. Hard faults: sampled processes requiring disk access.", 12);
        note.Foreground = HeatBrushes.Label;
        AutomationProperties.SetAutomationId(note, "MemoryFaultsExplanation");
        body.Children.Add(note);
        return body;
    }

    private double? MemoryHardFaultRate(long milliseconds) => lastSnapshot is { } snapshot
        ? MemoryUsageHistory.HardFaultRate(milliseconds, snapshot.MonotonicMilliseconds, snapshot.Processes.Select(process => process.HardFaultsPerSecond))
        : null;

    private void ObserveMemoryUsage(SystemCounters? counters, long milliseconds, DateTime time)
    {
        if (paused) return;
        memoryUsageHistory.Add(milliseconds, time, counters?.Memory, MemoryHardFaultRate(milliseconds), counters?.PageFaultsPerSecond);
    }

    /// <summary>Keeps memory history recording when the page collectors are not running (other pages, other tabs, minimized).</summary>
    private void SampleMemoryWhenCollectorIdle()
    {
        if (closed || paused || monitorTask is { IsCompleted: false } ||
            Environment.TickCount64 - memoryUsageHistory.LatestMilliseconds < 1500) return;
        systemCounters ??= new SystemCountersCollector(collectStorage: false, collectNetwork: false);
        var counters = systemCounters;
        monitorTask = Task.Run(() =>
        {
            SystemCounters? sample = null;
            try { sample = counters.Sample(); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                System.Diagnostics.Trace.WriteLine($"Background memory sample failed: {exception.Message}");
            }
            var milliseconds = Environment.TickCount64;
            var time = DateTime.Now;
            DispatcherQueue.TryEnqueue(() => { if (!closed) ObserveMemoryUsage(sample, milliseconds, time); });
        });
    }

    private void RenderMemoryUsageHistory(bool rangeChanged = false)
    {
        if (closed || minimized || dialogOpen || (paused && !rangeChanged) ||
            currentTab != MonitorTab || !Showing(MemoryPage, 0)) return;
        var minutes = settings.MemoryHistoryMinutes;
        if (!rangeChanged && memoryHistoryRendered == memoryUsageHistory.LatestMilliseconds && memoryHistoryRenderedMinutes == minutes) return;
        var end = paused && memoryHistoryDrawEnd > 0 ? memoryHistoryDrawEnd : Environment.TickCount64;
        var points = memoryUsageHistory.Window(end, minutes);
        foreach (var (key, capacity, title, plot, reading, axis) in memoryHistoryPlots)
        {
            var values = points.Select(point => (point.MonotonicMilliseconds, point.Values.GetValueOrDefault(key))).ToArray();
            var valid = values.Where(point => point.Item2.HasValue).Select(point => point.Item2!.Value).ToArray();
            var reference = capacity is null ? 1000 : points.Select(point => point.Values.GetValueOrDefault(capacity))
                .OfType<double>().DefaultIfEmpty(1).Max();
            var maximum = GraphScale.Maximum(valid, reference);
            string Quantity(double value) => key is MemoryUsageHistory.Faults or MemoryUsageHistory.PageFaults ? $"{value:0.#}/s" : Size((long)value);
            var current = values.Length > 0 && end - values[^1].MonotonicMilliseconds <= 3000 ? values[^1].Item2 : null;
            reading.Text = current is { } value ? Quantity(value) : "--";
            var duration = minutes == 1 ? "1 minute" : $"{minutes} minutes";
            axis.Text = valid.Length == 0 ? $"{duration} | No samples" : $"{duration} to now  |  0 - {Quantity(maximum)}";
            plot.Update(values, end, maximum, minutes * 60);
            AutomationProperties.SetName(plot, $"{title}: {reading.Text}; {minutes} minute history");
            AutomationProperties.SetHelpText(plot,
                $"{valid.Length} measured samples in the selected window. Scale 0 to {Quantity(maximum)}. " +
                "Missing samples and sampling gaps are not zero. History starts with this session." +
                (key == MemoryUsageHistory.PageFaults
                    ? @" System-wide \Memory\Page Faults/sec includes soft and hard faults; most faults do not require disk access."
                    : key == MemoryUsageHistory.Faults
                        ? " Hard faults are summed across sampled processes; short-lived processes can be missed. Includes program/file loads, not just paging-file reads."
                        : ""));
        }
        memoryHistoryRendered = memoryUsageHistory.LatestMilliseconds;
        memoryHistoryRenderedMinutes = minutes;
        memoryHistoryDrawEnd = end;
    }
}
