using ResponsivenessManager.Services;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using ResponsivenessManager.Controls;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Hardware;
using ResponsivenessManager.Core.ResourceMonitor;
using ResponsivenessManager.ViewModels;

namespace ResponsivenessManager;

public sealed partial class MainWindow
{
    private readonly object cpuCounterLock = new();
    private readonly CpuUsageHistory cpuUsage = new();
    private int cpuCounterProcessorCount;
    private volatile bool cpuMapRequested, cpuCounterReset;
    private CpuTopology? cpuTopology;
    private Task? cpuMapTask;
    private Task? cpuTopologyTask;
    private long cpuTopologyAttempt = long.MinValue / 2;
    private int cpuMapEpoch;
    private long cpuMapLastRequest;
    private bool cpuTopologyRescan;
    private CpuTopologyMap cpuMap = null!;
    private TextBlock cpuModel = null!, cpuTotals = null!, cpuSource = null!;
    private ComboBox cpuGrouping = null!;
    private Button cpuRescan = null!;

    private FrameworkElement BuildCpuUsageView()
    {
        var root = new Grid { Padding = new Thickness(12, 4, 12, 0), RowSpacing = 6, Height = 600 };
        var scroller = new ScrollViewer
        {
            Content = root,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var mapRow = new RowDefinition { Height = GridLength.Auto, MinHeight = 180 };
        root.RowDefinitions.Add(mapRow);
        var heading = new Grid { ColumnSpacing = 12 };
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        heading.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        heading.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        heading.RowDefinitions.Add(new() { Height = GridLength.Auto });
        heading.RowDefinitions.Add(new() { Height = GridLength.Auto });
        cpuModel = CpuText("Reading CPU topology...", 14);
        cpuModel.TextWrapping = TextWrapping.NoWrap;
        cpuModel.TextTrimming = TextTrimming.CharacterEllipsis;
        cpuTotals = CpuText("", 12);
        cpuTotals.Foreground = HeatBrushes.Label;
        cpuTotals.TextWrapping = TextWrapping.Wrap;
        cpuSource = CpuText("", 11);
        cpuSource.Foreground = HeatBrushes.Label;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(cpuTotals, "CpuMapSummary");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(cpuSource, "CpuMapSource");
        heading.Children.Add(cpuModel);
        Grid.SetRow(cpuSource, 1);
        Grid.SetColumnSpan(cpuSource, 2);
        heading.Children.Add(cpuSource);
        root.Children.Add(heading);
        var tools = new Grid { ColumnSpacing = 8 };
        tools.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        tools.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        tools.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        cpuGrouping = new ComboBox { MinWidth = 110, HorizontalAlignment = HorizontalAlignment.Left };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(cpuGrouping, "CpuGrouping");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(cpuGrouping, "CPU grouping");
        ToolTipService.SetToolTip(cpuGrouping, "Show total CPU usage or group logical processors by hardware, NUMA, shared cache or package.");
        cpuGrouping.SelectionChanged += (_, _) =>
        {
            if (cpuTopology is null || cpuGrouping.SelectedItem is not ComboBoxItem { Tag: CpuTopologyGrouping grouping }) return;
            settings.CpuGrouping = grouping.ToString();
            cpuMap.SetTopology(cpuTopology, grouping);
            cpuMap.Update(cpuUsage);
        };
        tools.Children.Add(cpuGrouping);
        cpuRescan = new Button { Content = new SymbolIcon(Symbol.Refresh), Padding = new Thickness(6) };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(cpuRescan, "CpuRescan");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(cpuRescan, "Rescan CPU topology");
        ToolTipService.SetToolTip(cpuRescan, "Rediscover physical cores, processor groups, NUMA, caches and verified vendor identifiers.");
        cpuRescan.Click += (_, _) =>
        {
            cpuTopologyRescan = true;
            cpuCounterReset = true;
            cpuMapEpoch++;
            cpuMapLastRequest = 0;
            RefreshCpuMap();
        };
        var user = new CheckBox { IsChecked = settings.CpuShowUser ?? settings.CpuUserKernelOverlay, FontSize = ResponsivenessManager.Services.Ui.FontSize(12), MinWidth = 0 };
        var kernel = new CheckBox { IsChecked = settings.CpuShowKernel ?? settings.CpuUserKernelOverlay, FontSize = ResponsivenessManager.Services.Ui.FontSize(12), MinWidth = 0 };
        user.Content = new TextBlock { Text = "User", FontSize = ResponsivenessManager.Services.Ui.FontSize(12), Foreground = ThemePalette.Brush(ThemePalette.SeriesTeal1) };
        kernel.Content = new TextBlock { Text = "Kernel", FontSize = ResponsivenessManager.Services.Ui.FontSize(12), Foreground = ThemePalette.Brush(ThemePalette.SeriesOrange3) };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(user, "Show user time");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(kernel, "Show kernel time");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(user, "CpuShowUser");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(kernel, "CpuShowKernel");
        ToolTipService.SetToolTip(user, "Teal: user share of the selected CPU measurement.");
        ToolTipService.SetToolTip(kernel, "Amber: kernel share of the selected CPU measurement.");
        var combined = new CheckBox { IsChecked = settings.CpuShowCombined ?? (user.IsChecked != true && kernel.IsChecked != true), Content = new TextBlock { Text = "Combined", FontSize = ResponsivenessManager.Services.Ui.FontSize(12), Foreground = ThemePalette.Brush(ThemePalette.SeriesSky) }, FontSize = ResponsivenessManager.Services.Ui.FontSize(12), MinWidth = 0 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(combined, "Show combined CPU usage");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(combined, "CpuShowCombined");
        ToolTipService.SetToolTip(combined, "Blue: total in the selected CPU measurement (user + kernel). Nothing selected: total.");
        void SetSeries()
        {
            settings.CpuShowCombined = combined.IsChecked == true;
            settings.CpuShowUser = user.IsChecked == true;
            settings.CpuShowKernel = kernel.IsChecked == true;
            settings.CpuUserKernelOverlay = settings.CpuShowUser == true || settings.CpuShowKernel == true;
            cpuMap.SetSeries(combined.IsChecked == true, user.IsChecked == true, kernel.IsChecked == true);
        }
        foreach (var box in new[] { combined, user, kernel })
        {
            box.Checked += (_, _) => SetSeries();
            box.Unchecked += (_, _) => SetSeries();
        }
        var options = new WrapPanel { HorizontalSpacing = 16, VerticalSpacing = 4, Margin = new Thickness(10, 0, 0, 0) };
        options.Children.Add(combined);
        options.Children.Add(user);
        options.Children.Add(kernel);
        Grid.SetColumn(options, 1);
        tools.Children.Add(options);
        Grid.SetColumn(cpuRescan, 2);
        tools.Children.Add(cpuRescan);
        Grid.SetRow(tools, 1);
        root.Children.Add(tools);
        cpuMap = new CpuTopologyMap();
        cpuMap.SetSeries(combined.IsChecked == true, user.IsChecked == true, kernel.IsChecked == true);
        var mapSection = BuildCpuProcessRow();
        Grid.SetRow(mapSection, 2);
        root.Children.Add(mapSection);
        var information = BuildCpuInformation();
        Grid.SetRow(information, 3);
        root.Children.Add(information);
        // Bound the map's viewport even when a short window needs whole-page scrolling.
        void SizePage()
        {
            var total = cpuGrouping.SelectedItem is ComboBoxItem { Tag: CpuTopologyGrouping.Total };
            cpuMap.Height = total ? 200 : double.NaN;
            var mapMinimum = total ? 200 : mapRow.MinHeight;
            var stacked = ActivityReadings.WidthFor(mapSection.ActualWidth) == 0;
            var stackedReadings = stacked ? mapSection.RowDefinitions[1].ActualHeight + mapSection.RowSpacing : 0;
            var other = heading.ActualHeight + tools.ActualHeight + information.ActualHeight +
                root.RowSpacing * 3 + root.Padding.Top + root.Padding.Bottom + mapSection.Padding.Top + mapSection.Padding.Bottom;
            cpuMap.MaxHeight = total ? 200 : Math.Max(mapMinimum, scroller.ActualHeight - other);
            var minimum = other + Math.Max(mapMinimum, cpuMap.ActualHeight) + stackedReadings;
            root.Height = Math.Max(scroller.ActualHeight, minimum);
        }
        scroller.SizeChanged += (_, _) => SizePage();
        heading.SizeChanged += (_, _) => SizePage();
        tools.SizeChanged += (_, _) => SizePage();
        information.SizeChanged += (_, _) => SizePage();
        mapSection.SizeChanged += (_, _) => SizePage();
        cpuMap.SelectionChanged += selected =>
        {
            mapRow.MinHeight = selected ? 300 : 180;
            SizePage();
        };
        return scroller;
    }

    private void RefreshCpuMap()
    {
        if (cpuMap is null) return;
        var active = !closed && !paused && !minimized && !dialogOpen &&
            currentTab == MonitorTab && monitorPage == CpuPage && monitorViews[CpuPage] == 0;
        if (active != cpuMapRequested)
        {
            cpuMapRequested = active;
            cpuMapEpoch++;
            cpuMapLastRequest = 0;
        }
        RefreshCpuApplicationRequest();
        if (active && cpuUsage.Latest is { } latest && Environment.TickCount64 - latest.Milliseconds > 3500)
        {
            cpuMap.Update(cpuUsage);
            ApplyCpuInformation(null);
            cpuSource.Text = "CPU readings stale; waiting for a fresh interval.";
            cpuSource.Visibility = Visibility.Visible;
        }
        if (!active || cpuMapTask is { IsCompleted: false } || Environment.TickCount64 - cpuMapLastRequest < 900) return;
        cpuMapLastRequest = Environment.TickCount64;
        var epoch = cpuMapEpoch;
        var topology = cpuTopology;
        var rescan = cpuTopologyRescan;
        cpuTopologyRescan = false;
        cpuRescan.IsEnabled = false;
        cpuMapTask = Task.Run(() =>
        {
            CpuPerformanceSnapshot reading;
            try
            {
                if (cpuInformationPolicy is null || Environment.TickCount64 - cpuInformationPolicyAt >= 5000)
                {
                    cpuInformationPolicy = SystemConfigurationReader.ReadCpuPowerPolicy();
                    cpuInformationPolicyAt = Environment.TickCount64;
                }
                reading = ReadCpuCounters(out var topologyChanged);
                if (topology is null || rescan || topologyChanged) topology = CpuTopologyReader.Read();
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException)
            {
                Trace.WriteLine($"CPU map failed: {exception}");
                reading = new(DateTime.Now, [], $"CPU map unavailable: {exception.Message}");
            }
            DispatcherQueue.TryEnqueue(() =>
            {
                if (closed) return;
                cpuRescan.IsEnabled = true;
                if (!cpuMapRequested || epoch != cpuMapEpoch)
                {
                    if (rescan) cpuTopologyRescan = true;
                    return;
                }
                if (topology is null)
                {
                    cpuSource.Text = reading.Error ?? "CPU topology unavailable.";
                    return;
                }
                var changed = cpuTopology?.Signature != topology.Signature;
                cpuTopology = topology;
                if (changed || cpuGrouping.Items.Count == 0) ConfigureCpuGrouping(topology);
                var grouping = cpuGrouping.SelectedItem is ComboBoxItem { Tag: CpuTopologyGrouping mode } ? mode : CpuTopologyGrouping.Hardware;
                cpuUsage.Add(topology, reading);
                cpuMap.SetTopology(topology, grouping);
                cpuMap.Update(cpuUsage);
                ApplyCpuInformation(cpuUsage.Latest);
                cpuModel.Text = hardwareInventory?.Processor?.Name ?? "CPU topology";
                var values = cpuUsage.Latest!.Processors.Values.Where(value => value.LoadPercent.HasValue).ToArray();
                var measurement = cpuUsage.Latest.Measurement;
                var measurementName = CpuMeasurements.Name(measurement);
                var total = (cpuUsage.Total() is { } machineTotal && (cpuUsage.Latest.TotalPercent is not null || values.Length == topology.Cores.Sum(core => core.Processors.Count))
                        ? $"{measurementName} {machineTotal:0}%  /  " : measurement is CpuMeasurement.Etw or CpuMeasurement.Capacity ? $"{measurementName} --  /  " : "") +
                    (measurement != CpuMeasurement.Time && cpuUsage.Latest.BusyPercent is { } machineBusy ? $"Busy {machineBusy:0}%  /  " : "");
                cpuTotals.Text = total + $"{topology.Cores.Count}C / {topology.Cores.Sum(core => core.Processors.Count)}T";
                var all = cpuUsage.Latest.Processors.Values.ToArray();
                var expected = topology.Cores.Sum(core => core.Processors.Count);
                var splitValues = all.Where(value => value.UserPercent.HasValue && value.PrivilegedPercent.HasValue).ToArray();
                var interruptValues = all.Where(value => value.DpcPercent.HasValue && value.InterruptPercent.HasValue).ToArray();
                var executionContext =
                    (splitValues.Length == expected && expected > 0
                        ? $"User {cpuUsage.Total(CpuUsageMetric.User):0.0}% / Kernel {cpuUsage.Total(CpuUsageMetric.Kernel):0.0}%"
                        : $"User/kernel coverage {splitValues.Length}/{expected}") +
                    (interruptValues.Length == expected && expected > 0
                        ? $" / DPC+ISR {interruptValues.Average(value => value.DpcPercent + value.InterruptPercent):0.00}%"
                        : " / DPC/ISR time unavailable") +
                    (all.Any(value => value.BusyPercent.HasValue) ? $" / {all.Count(value => value.BusyPercent >= 90)} LPs >=90% busy" : "");
                cpuSource.Text = measurement is CpuMeasurement.Etw or CpuMeasurement.Capacity && cpuUsage.Latest.TotalPercent is null
                    ? cpuUsage.Latest.Status ?? (measurement == CpuMeasurement.Etw ? "ETW scheduler time: waiting for kernel trace." : "Capacity: waiting for processor performance.")
                    : cpuUsage.Latest.Status is not null || values.Length != expected
                    ? $"CPU readings incomplete ({values.Length}/{expected})" : "";
                cpuSource.Visibility = cpuSource.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                var provenance = topology.Source + "\n" + topology.Status +
                    $"\n{CpuMeasurements.Describe(measurement)}\nGroup values: logical-thread means.";
                ToolTipService.SetToolTip(cpuSource, cpuUsage.Latest.Status + "\n" + provenance);
                ToolTipService.SetToolTip(cpuModel, provenance);
                ToolTipService.SetToolTip(cpuTotals, executionContext + "\n" + provenance +
                    "\nUser/kernel: time-ratio split; DPC/ISR: time.\nDriver window: 10 seconds.");
            });
        });
    }

    private void ConfigureCpuGrouping(CpuTopology topology)
    {
        var preferred = Enum.TryParse<CpuTopologyGrouping>(settings.CpuGrouping, out var saved) && Enum.IsDefined(saved)
            ? saved : CpuTopologyGrouping.Hardware;
        cpuGrouping.Items.Clear();
        foreach (var (value, label, available) in new[]
        {
            (CpuTopologyGrouping.Total, "Total", true),
            (CpuTopologyGrouping.Hardware, "Hardware", true),
            (CpuTopologyGrouping.Numa, "NUMA nodes", topology.Cores.Any(core => core.NumaNode.HasValue)),
            (CpuTopologyGrouping.Cache, "Shared L3", topology.Cores.Any(core => core.CacheId.HasValue)),
            (CpuTopologyGrouping.Package, "Packages", topology.Cores.Any(core => core.PackageId.HasValue)),
        })
            if (available) cpuGrouping.Items.Add(new ComboBoxItem { Content = label, Tag = value });
        cpuGrouping.SelectedItem = cpuGrouping.Items.Cast<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, preferred))
            ?? cpuGrouping.Items.Cast<ComboBoxItem>().First(item => Equals(item.Tag, CpuTopologyGrouping.Hardware));
    }

    private CpuPerformanceSnapshot ReadCpuCounters() => ReadCpuCounters(out _);

    private CpuPerformanceSnapshot ReadCpuCounters(out bool topologyChanged)
    {
        lock (cpuCounterLock)
        {
            var reading = Volatile.Read(ref lastSnapshot)?.CpuCounters;
            var count = reading?.Processors.Count ?? 0;
            topologyChanged = cpuCounterReset || count > 0 && count != cpuCounterProcessorCount;
            if (count > 0) cpuCounterProcessorCount = count;
            cpuCounterReset = false;
            return reading is not null && Environment.TickCount64 - reading.MonotonicMilliseconds is >= 0 and <= 3500
                ? reading : new(DateTime.Now, [], "Native CPU counters unavailable or stale.");
        }
    }

    private void ShutDownCpuMap()
    {
        cpuMapRequested = false;
        cpuMapEpoch++;
    }

    /// <summary>Keeps per-CPU history recording while the CPU page is hidden, so opening it shows the full window instead of starting empty.</summary>
    private void RecordCpuUsage(MonitorSnapshot snapshot)
    {
        if (closed || paused) return;
        if (cpuTopology is not { } topology)
        {
            if (cpuTopologyTask is { IsCompleted: false } || Environment.TickCount64 - cpuTopologyAttempt < 30_000) return;
            cpuTopologyAttempt = Environment.TickCount64;
            cpuTopologyTask = Task.Run(() =>
            {
                try
                {
                    var read = CpuTopologyReader.Read();
                    DispatcherQueue.TryEnqueue(() => cpuTopology ??= read);
                }
                catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException)
                {
                    Trace.WriteLine($"CPU topology unavailable for background history: {exception.Message}");
                }
            });
            return;
        }
        if (snapshot.CpuCounters is { } counters && Environment.TickCount64 - counters.MonotonicMilliseconds is >= 0 and <= 3500)
            cpuUsage.Add(topology, counters);
    }
}
