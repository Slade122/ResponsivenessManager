using ResponsivenessManager.Services;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using ResponsivenessManager.Controls;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Analysis;
using ResponsivenessManager.Core.ResourceMonitor;
using ResponsivenessManager.ViewModels;
using Windows.UI;

namespace ResponsivenessManager;

public sealed partial class MainWindow
{
    private readonly DriverInventoryCollector driverInventoryCollector = new();
    private readonly DriverUsageHistory driverUsageHistory = new();
    private long driverInventoryNextRead;
    private MonitorSnapshot? driverDisplayedSnapshot;
    private DriverInventorySnapshot driverFrozenInventory = DriverInventorySnapshot.Empty;
    private DataTable interruptActivity = null!, loadedDriverTable = null!, fileFilterTable = null!;
    private TextBox interruptSearch = null!, loadedDriverSearch = null!, fileFilterSearch = null!;
    private MonitorSection interruptSection = null!, loadedDriverSection = null!, fileFilterSection = null!;
    private readonly List<DriverPlot> driverPlots = [];
    private WrapPanel driverCoreStrip = null!;
    private TextBlock driverCoreSummary = null!;

    private sealed record DriverPlot(string Key, string? SecondKey, Func<double, string> Format,
        ResourceHistoryVisual First, ResourceHistoryVisual? Second, TextBlock Reading, TextBlock Axis);

    private FrameworkElement BuildDriverInterruptsView()
    {
        interruptActivity = new DataTable("monitor.interrupts",
        new TableColumn[]
        {
            TableColumn.Of<DriverRow>("Image", 190, row => row.FileName, alignRight: false),
            TableColumn.Of<DriverRow>("DPC/s", 90, row => $"{row.DpcPerSecond:0.#}", row => row.DpcPerSecond),
            TableColumn.Of<DriverRow>("ISR/s", 90, row => $"{row.IsrPerSecond:0.#}", row => row.IsrPerSecond),
            TableColumn.Of<DriverRow>("Time %", 90, row => CpuShare.Format(row.CorePercent), row => row.CorePercent,
                row => HeatBrushes.For(Heat.DpcCorePercent, row.CorePercent), toolTip: "DPC + ISR time as a share of the whole machine. 10-second rolling window."),
            TableColumn.Of<DriverRow>("Longest (10 s)", 120, row => $"{row.LongestMs:0.000} ms", row => row.LongestMs,
                row => HeatBrushes.For(Heat.DpcLongestMs, row.LongestMs)),
            TableColumn.Of<DriverRow>("Latest sample", 120, row => $"{row.LongestRecentMs:0.000} ms", row => row.LongestRecentMs,
                toolTip: "Longest routine in the latest measured collection interval, not an exact one-second window."),
            TableColumn.Of<DriverRow>("Session worst", 120, row => $"{row.WorstEverMs:0.000} ms", row => row.WorstEverMs),
            TableColumn.Of<DriverRow>("Session ≥1 ms", 120, row => $"{row.LifetimeLongCalls:N0}", row => row.LifetimeLongCalls),
            TableColumn.Of<DriverRow>("Description", ActivityReadings.WideWidth, row => row.Description, alignRight: false),
        }, row => ((DriverRow)row).FileName, 3, true, maximumRows: 10000, singleSelection: true);
        interruptActivity.RowToolTip = row => ((DriverRow)row).Description;
        interruptActivity.RowTapped += row => _ = ShowInterruptDetailsAsync((DriverRow)row);
        interruptSection = new("INTERRUPTS", MonitorPages[DriversPage].Accent, interruptActivity, 1);
        var table = BuildSearchableMonitorView(interruptActivity, interruptSection, "DriverInterrupts", "interrupts",
            "All CPUs · Recent 10 s", "Select a row for session timing. Duration alone does not identify a cause.", out interruptSearch);
        AutomationProperties.SetHelpText(interruptSearch, "Search observed driver images or displayed timing values. Charts remain system-wide.");
        var grid = new Grid();
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        var overview = new StackPanel { Padding = new Thickness(12, 14, 12, 0), Spacing = 10 };
        var toolbar = new Grid();
        toolbar.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        toolbar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var title = MemoryText("Interrupt activity", 14);
        title.FontWeight = FontWeights.SemiBold;
        toolbar.Children.Add(title);
        var range = new ComboBox { Width = 140 };
        foreach (var minutes in new[] { 1, 5, 15 })
            range.Items.Add(new ComboBoxItem { Content = minutes == 1 ? "1 minute" : $"{minutes} minutes", Tag = minutes });
        range.SelectedIndex = settings.DriverHistoryMinutes switch { 5 => 1, 15 => 2, _ => 0 };
        AutomationProperties.SetAutomationId(range, "DriverHistoryRange");
        AutomationProperties.SetName(range, "Interrupt history");
        range.SelectionChanged += (_, _) =>
        {
            if (range.SelectedItem is not ComboBoxItem { Tag: int minutes }) return;
            settings.DriverHistoryMinutes = minutes;
            if (lastSnapshot is { } snapshot) ApplyDrivers(snapshot);
            if (!settings.TrySave(out var error)) Notify($"Could not save interrupt history: {error}");
        };
        Grid.SetColumn(range, 1);
        toolbar.Children.Add(range);
        overview.Children.Add(toolbar);
        var charts = new Grid { ColumnSpacing = 24, RowSpacing = 10 };
        charts.Children.Add(BuildDriverPlot("Cpu", null, "Interrupt CPU · 10 s average", value => $"{value:0.00}%", "DriverCpu"));
        charts.Children.Add(BuildDriverPlot("Dpc", "Isr", "DPC / ISR · 10 s average", value => $"{value:0.#}/s", "DriverCalls"));
        ArrangeResourceColumns(charts, 2);
        overview.Children.Add(charts);
        driverCoreSummary = MemoryText("Per-CPU activity", 12);
        driverCoreSummary.Foreground = HeatBrushes.Label;
        AutomationProperties.SetAutomationId(driverCoreSummary, "DriverCoreSummary");
        overview.Children.Add(driverCoreSummary);
        driverCoreStrip = new WrapPanel { HorizontalSpacing = 5, VerticalSpacing = 5 };
        AutomationProperties.SetAutomationId(driverCoreStrip, "DriverCores");
        overview.Children.Add(driverCoreStrip);
        var overviewScroll = new ScrollViewer
        {
            Content = overview, MaxHeight = 280,
            HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        grid.SizeChanged += (_, _) => overviewScroll.MaxHeight = Math.Max(120, grid.ActualHeight * 0.5);
        grid.Children.Add(overviewScroll);
        Grid.SetRow(table, 1);
        grid.Children.Add(table);
        return grid;
    }

    private FrameworkElement BuildLoadedDriversView()
    {
        loadedDriverTable = new DataTable("monitor.loadedDrivers",
        new TableColumn[]
        {
            TableColumn.Of<LoadedDriverRecord>("Image", 200, row => row.FileName, alignRight: false),
            TableColumn.Of<LoadedDriverRecord>("Description", 0, row => row.Description ?? "--", alignRight: false),
            TableColumn.Of<LoadedDriverRecord>("Company", 200, row => row.Company ?? "--", alignRight: false),
            TableColumn.Of<LoadedDriverRecord>("Version", 160, row => row.Version ?? "--", alignRight: false),
            TableColumn.Of<LoadedDriverRecord>("Image size", 110, row => Size(row.ImageBytes), row => row.ImageBytes,
                toolTip: "Loaded image range size; not resident physical RAM or pool allocation."),
            TableColumn.Of<LoadedDriverRecord>("Path", ActivityReadings.WideWidth, row => row.Path ?? row.KernelPath, alignRight: false),
        }, row => ((LoadedDriverRecord)row).KernelPath, 0, false, maximumRows: 10000, singleSelection: true);
        loadedDriverTable.RowToolTip = row => DriverFileDetails((LoadedDriverRecord)row);
        loadedDriverTable.RowTapped += row => _ = ShowDriverTextAsync(((LoadedDriverRecord)row).FileName, DriverFileDetails((LoadedDriverRecord)row));
        loadedDriverSection = new("LOADED DRIVERS", MonitorPages[DriversPage].Accent, loadedDriverTable, 1);
        var view = BuildSearchableMonitorView(loadedDriverTable, loadedDriverSection, "LoadedDrivers", "loaded drivers",
            "Loaded kernel images · Refreshes every 30 s",
            "Native Windows loaded-module inventory, including kernel images. Select a row for its path and metadata source.", out loadedDriverSearch);
        AutomationProperties.SetHelpText(loadedDriverSearch, "Search image, description, company, version or path.");
        return view;
    }

    private FrameworkElement BuildFileSystemFiltersView()
    {
        fileFilterTable = new DataTable("monitor.fileFilters",
        new TableColumn[]
        {
            TableColumn.Of<FilterUsageRow>("Filter", 170, row => row.Name, alignRight: false),
            TableColumn.Of<FilterUsageRow>("Activity", 140, FilterActivityState, alignRight: false),
            TableColumn.Of<FilterUsageRow>("Altitude", 100, row => row.Altitude ?? "--",
                row => double.TryParse(row.Altitude, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : null,
                toolTip: "Filter Manager load-order altitude. Not a performance or risk score."),
            TableColumn.Of<FilterUsageRow>("Instances", 90, row => row.Instances?.ToString() ?? "--", row => row.Instances,
                toolTip: "Filter Manager instance count; not necessarily a count of distinct volumes."),
            TableColumn.Of<FilterUsageRow>("Calls/s", 100, row => FilterNumber(row.Activity?.CallbacksPerSecond), row => row.Activity?.CallbacksPerSecond),
            TableColumn.Of<FilterUsageRow>("Avg callback", 120, row => FilterTime(row.Activity?.AverageMs), row => row.Activity?.AverageMs),
            TableColumn.Of<FilterUsageRow>("Longest (10 s)", 130, row => FilterTime(row.Activity?.LongestMs), row => row.Activity?.LongestMs,
                row => HeatBrushes.For(Heat.DiskLatency, row.Activity?.LongestMs)),
            TableColumn.Of<FilterUsageRow>("Slow calls/s", 100, row => FilterNumber(row.Activity?.SlowPerSecond), row => row.Activity?.SlowPerSecond),
            TableColumn.Of<FilterUsageRow>("Longest issuer", 170, row => FilterIssuer(row.Activity), alignRight: false,
                toolTip: "I/O issuer of the longest pre-operation callback. Post-operation context is not charged to a process."),
            TableColumn.Of<FilterUsageRow>("Mapped image", ActivityReadings.WideWidth,
                row => row.Driver?.Path ?? row.Driver?.FileName ?? "Not mapped", alignRight: false),
        }, row => ((FilterUsageRow)row) is var filter ? $"{filter.Name}|{filter.Altitude}" : "", 6, true, maximumRows: 10000, singleSelection: true);
        fileFilterTable.RowToolTip = row => FilterDetails((FilterUsageRow)row);
        fileFilterTable.RowTapped += row => _ = ShowDriverTextAsync(((FilterUsageRow)row).Name, FilterDetails((FilterUsageRow)row));
        fileFilterSection = new("FILE-SYSTEM FILTERS", MonitorPages[DriversPage].Accent, fileFilterTable, 1);
        var view = BuildSearchableMonitorView(fileFilterTable, fileFilterSection, "FileFilters", "file-system filters",
            "Loaded minifilters · Activity over 10 s", "Native Filter Manager inventory plus existing ETW callback timing. Select a row for details.", out fileFilterSearch);
        AutomationProperties.SetHelpText(fileFilterSearch, "Search filter, image, company, path, altitude, instance count or observed activity.");
        return view;
    }

    private FrameworkElement BuildDriverPlot(string key, string? secondKey, string title, Func<double, string> format, string id)
    {
        var group = new StackPanel { Spacing = 4 };
        var label = MemoryText(title, 12);
        label.Foreground = HeatBrushes.Label;
        var reading = MemoryText("--", 18);
        var surface = new Grid { Height = 110 };
        var first = new ResourceHistoryVisual(MonitorPages[DriversPage].Accent, inspect: true) { InspectionLabel = title, FormatValue = format };
        surface.Children.Add(first);
        ResourceHistoryVisual? second = null;
        if (secondKey is not null)
        {
            second = new ResourceHistoryVisual(ThemePalette.SeriesTeal1, showGuides: false, fill: false);
            surface.Children.Add(second);
        }
        var axis = MemoryText("", 11);
        axis.Foreground = HeatBrushes.Label;
        AutomationProperties.SetAutomationId(surface, id + "Plot");
        AutomationProperties.SetAutomationId(reading, id + "Reading");
        AutomationProperties.SetAutomationId(axis, id + "Axis");
        group.Children.Add(label);
        group.Children.Add(reading);
        group.Children.Add(surface);
        group.Children.Add(axis);
        driverPlots.Add(new(key, secondKey, format, first, second, reading, axis));
        return group;
    }

    private void ApplyDrivers(MonitorSnapshot snapshot)
    {
        if (closed || minimized || dialogOpen || currentTab != MonitorTab || monitorPage != DriversPage) return;
        if (paused) snapshot = driverDisplayedSnapshot ?? snapshot;
        else driverDisplayedSnapshot = snapshot;
        var now = paused ? snapshot.MonotonicMilliseconds : Environment.TickCount64;
        var fresh = now - snapshot.MonotonicMilliseconds is >= -3500 and <= 3500;
        var interruptsAvailable = fresh && snapshot.Status.KernelSampleComplete && snapshot.KernelDriverWindowEndTicks is not null;
        var filtersAvailable = fresh && snapshot.FilterTracing;
        var inventory = paused ? driverFrozenInventory : monitorData.DriverInventory;
        var inventoryFresh = inventory.Milliseconds > 0 && now - inventory.Milliseconds is >= -3500 and <= 90_000;
        string? status;
        if (Showing(DriversPage, 0))
        {
            var rows = interruptsAvailable ? snapshot.Drivers : [];
            var query = interruptSearch.Text.Trim();
            var matches = rows.Where(row => query.Length == 0 || interruptActivity.MatchesSearch(row, query) ||
                row.Description.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
            interruptActivity.EmptyMessage = !interruptsAvailable ? "Interrupt timing unavailable."
                : query.Length > 0 ? "No matching drivers." : "No interrupt routines observed.";
            interruptActivity.SetRows(matches);
            interruptSection.SetSummary(query.Length == 0 ? $"{matches.Length:N0} active images" : $"{matches.Length:N0} of {rows.Count:N0} active images");
            ApplyDriverHistory(snapshot, interruptsAvailable);
            ApplyDriverCores(interruptsAvailable ? snapshot.CoreInterruptPercent : null);
            status = !fresh ? "Interrupt readings are stale." : !snapshot.Status.KernelTracing ? "Interrupt timing requires kernel tracing."
                : !snapshot.Status.KernelSampleComplete ? "Interrupt timing incomplete: trace events were lost."
                : snapshot.KernelDriverWindowEndTicks is null ? "Waiting for a healthy delayed interrupt window." : null;
        }
        else if (Showing(DriversPage, 1))
        {
            var rows = inventoryFresh ? inventory.Drivers : [];
            var query = loadedDriverSearch.Text.Trim();
            var matches = rows.Where(row => query.Length == 0 || loadedDriverTable.MatchesSearch(row, query) ||
                (row.Path ?? row.KernelPath).Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
            loadedDriverTable.EmptyMessage = !inventoryFresh ? "Waiting for loaded-driver inventory."
                : inventory.DriverError is not null ? "Loaded-driver inventory unavailable." : query.Length > 0 ? "No matching drivers." : "No loaded images reported.";
            loadedDriverTable.SetRows(matches);
            loadedDriverSection.SetSummary(query.Length == 0 ? $"{matches.Length:N0} loaded images" : $"{matches.Length:N0} of {rows.Count:N0} loaded images");
            status = inventoryFresh ? inventory.DriverError : inventory.Milliseconds > 0 ? "Driver inventory is stale." : "Reading loaded drivers.";
        }
        else
        {
            var rows = DriverInventoryProjection.Filters(inventoryFresh ? inventory : DriverInventorySnapshot.Empty,
                filtersAvailable ? snapshot.FileSystemFilters : [], filtersAvailable);
            var query = fileFilterSearch.Text.Trim();
            var matches = rows.Where(row => query.Length == 0 || fileFilterTable.MatchesSearch(row, query) ||
                (row.Driver?.FileName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (row.Driver?.Company?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (row.Driver?.Path?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)).ToArray();
            fileFilterTable.EmptyMessage = query.Length > 0 ? "No matching filters." : "No loaded filters reported.";
            fileFilterTable.SetRows(matches);
            fileFilterSection.SetSummary(query.Length > 0 ? $"{matches.Length:N0} of {rows.Count:N0} entries"
                : $"{(inventoryFresh && inventory.FilterError is null ? inventory.Filters.Count.ToString("N0") : "--")} loaded · " +
                  $"{rows.Count(row => row.Altitude is null):N0} observed-only");
            status = string.Join(" · ", new[]
            {
                !inventoryFresh ? "Filter inventory is unavailable or stale." : inventory.FilterError,
                !filtersAvailable ? "Callback timing unavailable." : null,
            }.Where(value => value is not null));
        }
        monitorCounterStatus.Text = status ?? "";
        monitorCounterStatus.Visibility = string.IsNullOrEmpty(status) ? Visibility.Collapsed : Visibility.Visible;
        ToolTipService.SetToolTip(monitorCounterStatus, null);
    }

    private void ApplyDriverHistory(MonitorSnapshot snapshot, bool available)
    {
        var end = paused ? snapshot.MonotonicMilliseconds : Environment.TickCount64;
        var minutes = settings.DriverHistoryMinutes;
        var points = driverUsageHistory.History.Window(end, TimeSpan.FromMinutes(minutes));
        foreach (var plot in driverPlots)
        {
            var first = points.Select(point => (point.MonotonicMilliseconds, point.Values.GetValueOrDefault(plot.Key))).ToArray();
            var second = plot.SecondKey is { } key ? points.Select(point => (point.MonotonicMilliseconds, point.Values.GetValueOrDefault(key))).ToArray() : [];
            var current = available ? points.LastOrDefault() : null;
            string Value(double? number) => number is { } value ? plot.Format(value) : "--";
            string Reading(MetricHistoryPoint? point) => plot.SecondKey is null ? Value(point?.Values.GetValueOrDefault(plot.Key))
                : $"DPC {Value(point?.Values.GetValueOrDefault(plot.Key))}   ISR {Value(point?.Values.GetValueOrDefault(plot.SecondKey))}";
            plot.Reading.Text = Reading(current);
            AutomationProperties.SetName(plot.Reading, plot.Reading.Text);
            plot.First.FormatSample = stamp =>
            {
                var point = points.MinBy(point => Math.Abs(point.MonotonicMilliseconds - stamp));
                return point is null || Math.Abs(point.MonotonicMilliseconds - stamp) > 1500 ? "No sample" : Reading(point);
            };
            var values = first.Concat(second).Select(point => point.Item2).OfType<double>();
            var maximum = plot.Key == "Cpu" ? Math.Min(100, GraphScale.Maximum(values, 1)) : Math.Max(1, GraphScale.Maximum(values));
            plot.First.Update(first, end, maximum, minutes * 60);
            plot.Second?.Update(second, end, maximum, minutes * 60);
            plot.Axis.Text = $"{minutes} minute{(minutes == 1 ? "" : "s")} to now  |  0 - {plot.Format(maximum)}";
            AutomationProperties.SetName(plot.Axis, plot.Axis.Text);
        }
    }

    private void ApplyDriverCores(IReadOnlyList<double>? cores)
    {
        var count = cores?.Count ?? 0;
        while (driverCoreStrip.Children.Count > count) driverCoreStrip.Children.RemoveAt(driverCoreStrip.Children.Count - 1);
        while (driverCoreStrip.Children.Count < count)
        {
            var bar = new ProgressBar { Width = 45, Height = 4, Maximum = 100 };
            var label = MemoryText("", 10);
            label.Foreground = HeatBrushes.Label;
            var item = new StackPanel { Spacing = 2 };
            item.Children.Add(label);
            item.Children.Add(bar);
            driverCoreStrip.Children.Add(item);
        }
        var scale = count == 0 ? 100 : Math.Min(100, GraphScale.Maximum(cores!, 1));
        for (var index = 0; index < count; index++)
        {
            var item = (StackPanel)driverCoreStrip.Children[index];
            ((ProgressBar)item.Children[1]).Maximum = scale;
            ((TextBlock)item.Children[0]).Text = $"CPU {index}";
            ((ProgressBar)item.Children[1]).Value = cores![index];
            var help = $"CPU {index}: {cores[index]:0.00}% DPC/ISR over 10 s";
            ToolTipService.SetToolTip(item, help);
            AutomationProperties.SetName(item, help);
        }
        driverCoreSummary.Text = count == 0 ? "Per-CPU timing unavailable." : $"Per CPU · busiest {cores!.Max():0.00}% · bars 0 - {scale:0.##}%";
        AutomationProperties.SetName(driverCoreSummary, driverCoreSummary.Text);
    }

    private async Task ShowInterruptDetailsAsync(DriverRow row)
    {
        var item = new DriverItem();
        item.Update(row);
        await ShowDriverTextAsync(row.FileName, $"{row.Description}\n\nRecent 10 s: {CpuShare.Format(row.CorePercent)} CPU\n" +
            $"DPC {row.DpcPerSecond:0.#}/s · ISR {row.IsrPerSecond:0.#}/s\nLongest routine: {row.LongestMs:0.000} ms\n\n" +
            item.SpreadText + "\n\nSession calls grouped by image name; timing alone does not prove app delay.");
    }

    private async Task ShowDriverTextAsync(string title, string text)
    {
        var dialog = NewDialog(title);
        dialog.Content = new ScrollViewer
        {
            MaxHeight = 550, Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontSize = ResponsivenessManager.Services.Ui.FontSize(13), MaxWidth = 680 },
        };
        dialog.CloseButtonText = "Close";
        await ShowDialogAsync(dialog);
    }

    private static string DriverFileDetails(LoadedDriverRecord row) =>
        $"{row.Description ?? row.FileName}\nCompany: {row.Company ?? "Not reported"}\nVersion: {row.Version ?? "Not reported"}\n" +
        $"Loaded image size: {ByteUnits.Size(row.ImageBytes)}\nPath: {row.Path ?? row.KernelPath}\n" +
        (row.MetadataStatus is { } status ? $"\n{status}\n" : "") +
        "\nSource: Windows loaded modules; file metadata is not signature verification.\nImage size is not resident RAM.";

    private static string FilterActivityState(FilterUsageRow row) => row.Activity is not null
        ? row.Altitude is null ? "Observed only" : "Observed"
        : row.Observed == false ? "No recent calls" : "Unavailable";
    private static string FilterNumber(double? value) => value is { } number ? $"{number:0.#}" : "--";
    private static string FilterTime(double? value) => value is { } number ? $"{number:0.000} ms" : "--";
    private static string FilterIssuer(FilterRow? row) => row is { LongestProcessId: > 0 }
        ? $"{row.LongestProcess ?? "PID"} ({row.LongestProcessId})" : "--";
    private static string FilterDetails(FilterUsageRow row) =>
        $"{row.Name}\nAltitude: {row.Altitude ?? "Unmapped"}\nInstances: {row.Instances?.ToString() ?? "Unmapped"}\nFrame: {row.Frame?.ToString() ?? "Unmapped"}\n" +
        (row.Driver is { } driver ? $"\n{DriverFileDetails(driver)}\n" : "") +
        (row.Activity is { } activity ? $"\nCallback average: {activity.AverageMs:0.000} ms\nLongest: {activity.LongestMs:0.000} ms\n" +
            $"≥1 ms: {activity.SlowPerSecond:0.##}/s · ≥10 ms: {activity.VerySlowPerSecond:0.##}/s\n" +
            $"Post-operation time: {activity.PostOperationPercent:0.#}%\nLongest issuer: {FilterIssuer(activity)}\n" : "\nNo callback timing attributed in this window.\n") +
        (row.Status is { } status ? $"\n{status}\n" : "") +
        "\nSource: Filter Manager / 10-second ETW window.\n" +
        "Callbacks: wall time, not CPU or total I/O latency.\nInstances are not volumes; no calls does not mean inactive.";
}
