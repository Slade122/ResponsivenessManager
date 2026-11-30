using ResponsivenessManager.Services;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using ResponsivenessManager.Controls;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Analysis;
using ResponsivenessManager.ViewModels;
using Windows.UI;

namespace ResponsivenessManager;

public sealed partial class MainWindow
{
    private static readonly Color DefenderAccent = ThemePalette.SeriesTeal1;
    private enum DefenderPage { Activity, Components, Recording, Exclusions, AppChecks }
    private readonly List<(DefenderPage Page, TextBlock Text, Border Background, FrameworkElement View)> defenderViews = [];
    private DefenderPage defenderView;
    private MonitorSnapshot? defenderDisplayedSnapshot;
    private DefenderLiveEvidence[] defenderFrozenHistory = [];
    private DataTable defenderProcesses = null!, defenderComponents = null!, defenderCosts = null!,
        defenderExclusionTable = null!, defenderAuditTable = null!;
    private TextBox defenderProcessSearch = null!, defenderComponentSearch = null!, defenderCostSearch = null!,
        DefenderExclusionFilter = null!, DefenderAppFilter = null!;
    private MonitorSection defenderProcessSection = null!, defenderComponentSection = null!, defenderCostSection = null!,
        defenderExclusionSection = null!, defenderAuditSection = null!;
    private TextBlock DefenderExclusionStatus = null!, DefenderCpuText = null!, DefenderIoText = null!,
        DefenderNetworkText = null!, DefenderInterruptText = null!, DefenderFilterText = null!,
        DefenderTargetText = null!, DefenderOverlapText = null!, DefenderLiveStatus = null!,
        DefenderRecordingStatus = null!, DefenderReportStatus = null!, DefenderReportDetails = null!, DefenderReportLocation = null!;
    private Button DefenderRecordButton = null!, DefenderCancelButton = null!, DefenderOpenReportButton = null!,
        defenderRefreshButton = null!, defenderAddAppButton = null!, defenderAddFolderButton = null!, defenderChooseAppButton = null!;
    private StackPanel DefenderReportPanel = null!;
    private IReadOnlyList<DefenderScanCostRow> defenderScanCosts = [];
    private sealed record DefenderScanCostRow(string Kind, DefenderScanCost Cost);

    private void BuildDefender()
    {
        DefenderView.RowDefinitions.Add(new() { Height = GridLength.Auto });
        DefenderView.RowDefinitions.Add(new() { Height = GridLength.Auto });
        DefenderView.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        var header = new Grid
        {
            Padding = new Thickness(12, 8, 12, 8), ColumnSpacing = 12,
            BorderBrush = (Brush)Application.Current.Resources["GridLineBrush"], BorderThickness = new Thickness(0, 0, 0, 1)
        };
        header.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var heading = new StackPanel { Spacing = 3 };
        var title = MemoryText("Defender", 20);
        title.FontWeight = FontWeights.SemiBold;
        AutomationProperties.SetAutomationId(title, "DefenderTitle");
        heading.Children.Add(title);
        DefenderExclusionStatus = DefenderCaption("Reading protection status...", "DefenderExclusionStatus");
        heading.Children.Add(DefenderExclusionStatus);
        header.Children.Add(heading);
        defenderRefreshButton = DefenderButton("Refresh", "DefenderRefresh", RefreshDefenderExclusions_Click);
        Grid.SetColumn(defenderRefreshButton, 1);
        header.Children.Add(defenderRefreshButton);
        DefenderView.Children.Add(header);
        var strip = new Controls.WrapPanel { HorizontalSpacing = 2, VerticalSpacing = 2, Margin = new Thickness(10, 6, 10, 6) };
        Grid.SetRow(strip, 1);
        DefenderView.Children.Add(strip);
        var views = new (DefenderPage Page, string Name, FrameworkElement View)[]
        {
            (DefenderPage.Activity, "Activity", BuildDefenderActivity()),
            (DefenderPage.Components, "Components", BuildDefenderComponents()),
            (DefenderPage.Recording, "Scan recording", BuildDefenderRecording()),
            (DefenderPage.Exclusions, "Exclusions", BuildDefenderExclusions()),
            (DefenderPage.AppChecks, "App checks", BuildDefenderAppChecks()),
        };
        foreach (var (page, name, view) in views)
        {
            var text = MemoryText(name, 12);
            var background = new Border { CornerRadius = new CornerRadius(4), Padding = new Thickness(10, 4, 10, 4), Child = text };
            var button = new Button { Content = background, Style = (Style)Application.Current.Resources["TabButtonStyle"] };
            AutomationProperties.SetName(button, "Defender " + name);
            AutomationProperties.SetAutomationId(button, page switch
            {
                DefenderPage.Exclusions => "DefenderShowExclusions",
                DefenderPage.AppChecks => "DefenderShowAppChecks",
                _ => "DefenderPage" + page,
            });
            button.Click += (_, _) => { defenderView = page; SelectDefenderView(); };
            strip.Children.Add(button);
            Grid.SetRow(view, 2);
            DefenderView.Children.Add(view);
            defenderViews.Add((page, text, background, view));
        }
        SelectDefenderView();
    }

    private void SelectDefenderView()
    {
        foreach (var tab in defenderViews)
        {
            var selected = tab.Page == defenderView;
            tab.View.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            tab.Text.Foreground = selected ? HeatBrushes.Neutral : HeatBrushes.Label;
            tab.Background.Background = selected ? (Brush)Application.Current.Resources["FrozenSelectionBrush"] : null;
        }
        RefreshDefenderView();
    }

    private FrameworkElement BuildDefenderActivity()
    {
        defenderProcesses = new DataTable("defender.processes", new TableColumn[]
        {
            TableColumn.Of<DefenderProcessActivity>("Image", 210, row => row.Image, alignRight: false),
            TableColumn.Of<DefenderProcessActivity>("Role", 190, row => row.Role, alignRight: false),
            TableColumn.Of<DefenderProcessActivity>("PID", 80, row => row.ProcessId.ToString(), row => row.ProcessId),
            TableColumn.Of<DefenderProcessActivity>("CPU %", 90, row => DefenderValue(row.CpuPercent), row => row.CpuPercent,
                toolTip: "Share of the whole machine."),
            TableColumn.Of<DefenderProcessActivity>("Memory", 100, row => Size(row.WorkingSetBytes), row => row.WorkingSetBytes,
                toolTip: "Process working set. Shared pages may appear in multiple processes."),
            TableColumn.Of<DefenderProcessActivity>("Disk MB/s", 110, row => DefenderValue(Add(row.ReadMBps, row.WriteMBps)), row => Add(row.ReadMBps, row.WriteMBps)),
            TableColumn.Of<DefenderProcessActivity>("Network (receive / send)", ActivityReadings.WideWidth,
                row => $"{DefenderValue(row.ReceiveMbps, " Mbps")} / {DefenderValue(row.SendMbps, " Mbps")}",
                row => Add(row.ReceiveMbps, row.SendMbps), alignRight: false),
        }, row => $"{((DefenderProcessActivity)row).ProcessId}:{((DefenderProcessActivity)row).CreateTime}", 3, true, maximumRows: 10000, singleSelection: true);
        defenderProcesses.RowTapped += row => _ = ShowDefenderDetailsAsync(((DefenderProcessActivity)row).Image,
            DefenderProcessDetails((DefenderProcessActivity)row));
        defenderProcesses.RowToolTip = row => DefenderProcessDetails((DefenderProcessActivity)row);
        var table = DefenderSearchView(defenderProcesses, "DefenderProcesses", "processes",
            "Known security images · System-wide", out defenderProcessSearch, out defenderProcessSection);
        var context = new StackPanel { Spacing = 8 };
        var metrics = new StackPanel { Spacing = 2 };
        metrics.Children.Add(DefenderCaption("LIVE READINGS"));
        context.Children.Add(DefenderText("Protection activity", size: 15));
        void Metric(string title, string id, string help, out TextBlock reading)
        {
            var group = new Grid { ColumnSpacing = 8, Padding = new Thickness(0, 3, 0, 3) };
            group.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            group.ColumnDefinitions.Add(new() { Width = GridLength.Auto, MaxWidth = 160 });
            var label = DefenderCaption(title);
            label.VerticalAlignment = VerticalAlignment.Center;
            group.Children.Add(label);
            reading = DefenderText("--", id, 13);
            reading.TextAlignment = TextAlignment.Right;
            Grid.SetColumn(reading, 1);
            group.Children.Add(reading);
            ToolTipService.SetToolTip(group, help);
            metrics.Children.Add(group);
        }
        Metric("Process CPU", "DefenderCpuText", "Known image names, including supporting security services. Whole-machine percentage; not total protection cost.", out DefenderCpuText);
        Metric("Disk read / write", "DefenderIoText", "Observed process disk I/O. Requires lossless kernel tracing.", out DefenderIoText);
        Metric("Network receive / send", "DefenderNetworkText", "Observed process traffic, not inline network inspection cost.", out DefenderNetworkText);
        Metric("DPC/ISR CPU", "DefenderInterruptText", "Known Defender drivers over about 10 seconds, as a share of the whole machine. Does not include inline inspection.", out DefenderInterruptText);
        Metric("Longest file callback", "DefenderFilterText", "Known Defender file filters over about 10 seconds. Wall time, not CPU usage or application wait.", out DefenderFilterText);
        DefenderTargetText = DefenderCaption("", "DefenderTargetText");
        DefenderOverlapText = DefenderCaption("", "DefenderOverlapText");
        DefenderLiveStatus = DefenderText("Waiting for a live sample.", "DefenderLiveStatus");
        context.Children.Add(DefenderTargetText);
        context.Children.Add(DefenderOverlapText);
        var measurements = new Expander
        {
            Header = "Measurement details", Content = DefenderLiveStatus,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetAutomationId(measurements, "DefenderMeasurementDetails");
        context.Children.Add(measurements);
        var overview = ActivityReadings.Row(context, metrics);
        overview.Margin = new Thickness(12, 8, 12, 0);
        return DefenderOverviewTable(overview, table);
    }

    private FrameworkElement BuildDefenderComponents()
    {
        defenderComponents = new DataTable("defender.components", new TableColumn[]
        {
            TableColumn.Of<DefenderDriverActivity>("Image", 180, row => row.Image, alignRight: false),
            TableColumn.Of<DefenderDriverActivity>("Role", 200, row => row.Role, alignRight: false),
            TableColumn.Of<DefenderDriverActivity>("State", 125, row => row.State, alignRight: false),
            TableColumn.Of<DefenderDriverActivity>("Altitude", 100, row => row.Stack?.Altitude ?? "--"),
            TableColumn.Of<DefenderDriverActivity>("Instances", 90, row => row.Stack?.Instances.ToString() ?? "--", row => row.Stack?.Instances,
                toolTip: "Filter Manager instances, not distinct volumes."),
            TableColumn.Of<DefenderDriverActivity>("DPC/ISR time %", 120, row => DefenderCpu(row.InterruptMsPerSecond), row => row.InterruptMsPerSecond,
                toolTip: "Share of the whole machine."),
            TableColumn.Of<DefenderDriverActivity>("Longest DPC/ISR", 140, row => DefenderValue(row.LongestInterruptMs, " ms"), row => row.LongestInterruptMs),
            TableColumn.Of<DefenderDriverActivity>("Longest file callback", ActivityReadings.WideWidth,
                row => DefenderValue(row.LongestFilterMs, " ms"), row => row.LongestFilterMs, alignRight: false),
        }, row => ((DefenderDriverActivity)row).Image, 0, false, maximumRows: 10000, singleSelection: true);
        defenderComponents.RowTapped += row => _ = ShowDefenderDetailsAsync(((DefenderDriverActivity)row).Image,
            DefenderComponentDetails((DefenderDriverActivity)row));
        defenderComponents.RowToolTip = row => DefenderComponentDetails((DefenderDriverActivity)row);
        var filters = DefenderButton("All file-system filters", "DefenderAllFilters", (_, _) =>
        {
            monitorViews[DriversPage] = 2;
            OpenMonitorPage(DriversPage);
        });
        return DefenderSearchView(defenderComponents, "DefenderComponents", "components",
            "Known Defender drivers · Recent 10 s", out defenderComponentSearch, out defenderComponentSection, filters);
    }

    private FrameworkElement BuildDefenderRecording()
    {
        var overview = new StackPanel { Padding = new Thickness(12, 10, 12, 0), Spacing = 8 };
        overview.Children.Add(DefenderCaption("Record, then repeat the slow action. Protection stays on."));
        var buttons = DefenderToolbar();
        DefenderRecordButton = DefenderButton("Record 30 s", "DefenderRecordButton", RecordDefenderPerformance_Click);
        ToolTipService.SetToolTip(DefenderRecordButton, "Administrator access required. Adds diagnostic overhead and saves file paths and process names locally.");
        DefenderCancelButton = DefenderButton("Cancel", "DefenderCancelButton", CancelDefenderPerformance_Click);
        DefenderOpenReportButton = DefenderButton("Open recording", "DefenderOpenReportButton", OpenDefenderReport_Click);
        DefenderCancelButton.IsEnabled = DefenderOpenReportButton.IsEnabled = false;
        buttons.Children.Add(DefenderRecordButton);
        buttons.Children.Add(DefenderCancelButton);
        buttons.Children.Add(DefenderOpenReportButton);
        overview.Children.Add(buttons);
        DefenderRecordingStatus = DefenderText("Ready.", "DefenderRecordingStatus");
        overview.Children.Add(DefenderRecordingStatus);
        var defenderRecordingDetails = new StackPanel { Spacing = 8 };
        defenderRecordingDetails.Children.Add(DefenderCaption("Scan rankings are event wall time, not CPU usage or time saved by adding exclusions."));
        DefenderReportPanel = new StackPanel { Spacing = 6, Visibility = Visibility.Collapsed };
        DefenderReportStatus = DefenderText("", "DefenderReportStatus");
        DefenderReportDetails = DefenderText("", "DefenderReportDetails");
        DefenderReportLocation = DefenderText("", "DefenderReportLocation");
        DefenderReportPanel.Children.Add(DefenderReportStatus);
        var details = new StackPanel { Spacing = 6 };
        details.Children.Add(DefenderReportDetails);
        details.Children.Add(DefenderReportLocation);
        var reportDetails = new Expander { Header = "Recording details", Content = details,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetAutomationId(reportDetails, "DefenderRecordingDetails");
        DefenderReportPanel.Children.Add(reportDetails);
        defenderRecordingDetails.Children.Add(DefenderReportPanel);
        defenderCosts = new DataTable("defender.scanCosts", new TableColumn[]
        {
            TableColumn.Of<DefenderScanCostRow>("Type", 80, row => row.Kind, alignRight: false),
            TableColumn.Of<DefenderScanCostRow>("Path", 0, row => row.Cost.Path, alignRight: false),
            TableColumn.Of<DefenderScanCostRow>("Events", 90, row => row.Cost.Count.ToString("N0"), row => row.Cost.Count),
            TableColumn.Of<DefenderScanCostRow>("Total ms", 110, row => DefenderValue(row.Cost.TotalMs), row => row.Cost.TotalMs),
            TableColumn.Of<DefenderScanCostRow>("Longest scan event", ActivityReadings.WideWidth,
                row => DefenderValue(row.Cost.MaximumMs, " ms"), row => row.Cost.MaximumMs, alignRight: false),
        }, row => $"{((DefenderScanCostRow)row).Kind}:{((DefenderScanCostRow)row).Cost.Path}", 3, true, maximumRows: 10000, singleSelection: true);
        defenderCosts.RowTapped += row =>
        {
            var item = (DefenderScanCostRow)row;
            _ = ShowDefenderDetailsAsync(item.Kind, $"{item.Cost.Path}\n\n{item.Cost.Count:N0} events\nTotal: {item.Cost.TotalMs:0.000} ms\nLongest: {item.Cost.MaximumMs:0.000} ms\n\nOverlapping wall time, including skipped checks; not CPU usage or app wait.");
        };
        defenderCosts.RowToolTip = row => ((DefenderScanCostRow)row).Cost.Path;
        var table = DefenderSearchView(defenderCosts, "DefenderScanCosts", "scan hotspots",
            "Last completed recording · Ranked event wall time", out defenderCostSearch, out defenderCostSection);
        defenderRecordingDetails.Margin = new Thickness(12, 10, 12, 0);
        return DefenderOverviewTable(ActivityReadings.Row(overview, defenderRecordingDetails), table);
    }

    private FrameworkElement BuildDefenderExclusions()
    {
        defenderExclusionTable = new DataTable("defender.exclusions", new TableColumn[]
        {
            TableColumn.Of<DefenderExclusionItem>("Value", 0, row => row.Value, alignRight: false),
            TableColumn.Of<DefenderExclusionItem>("Exclusion type", ActivityReadings.WideWidth, row => row.Category, alignRight: false),
        }, row => $"{((DefenderExclusionItem)row).Category}:{((DefenderExclusionItem)row).Value}", 1, false, maximumRows: 10000, singleSelection: true);
        defenderExclusionTable.RowToolTip = row => ((DefenderExclusionItem)row).Value;
        defenderExclusionTable.RowTapped += row => _ = ShowDefenderExclusionAsync((DefenderExclusionItem)row);
        defenderAddAppButton = DefenderButton("Add app exclusion", "DefenderAddApp", AddDefenderAppExclusion_Click);
        defenderAddFolderButton = DefenderButton("Add folder exclusion", "DefenderAddFolder", AddDefenderFolderExclusion_Click);
        var actions = DefenderToolbar();
        actions.Children.Add(defenderAddAppButton);
        actions.Children.Add(defenderAddFolderButton);
        return DefenderSearchView(defenderExclusionTable, "DefenderExclusions", "exclusions",
            "Exclusions reduce scanning and protection · Select a row to review or remove",
            out DefenderExclusionFilter, out defenderExclusionSection, actions);
    }

    private FrameworkElement BuildDefenderAppChecks()
    {
        defenderAuditTable = new DataTable("defender.appChecks", new TableColumn[]
        {
            TableColumn.Of<DefenderAppAuditItem>("App", 190, row => row.Name, alignRight: false),
            TableColumn.Of<DefenderAppAuditItem>("Path", 0, row => row.Path, alignRight: false),
            TableColumn.Of<DefenderAppAuditItem>("Exact match", ActivityReadings.WideWidth, row => row.Coverage, alignRight: false),
        }, row => ((DefenderAppAuditItem)row).Path, 0, false, maximumRows: 10000, singleSelection: true);
        defenderAuditTable.RowTapped += row =>
        {
            var item = (DefenderAppAuditItem)row;
            _ = ShowDefenderDetailsAsync(item.Name, $"{item.Path}\n\n{item.Coverage}\n\nExact matches only; other exclusions and policy may be unreported.\nProcess exclusions apply to files the app opens.");
        };
        defenderChooseAppButton = DefenderButton("Choose app...", "DefenderChooseApp", AuditDefenderApp_Click);
        return DefenderSearchView(defenderAuditTable, "DefenderAppChecks", "checked apps",
            "Exact path/process matches only · Not a protection verdict",
            out DefenderAppFilter, out defenderAuditSection, defenderChooseAppButton,
            "Exact matches only; protection coverage remains unverified.");
    }

    private FrameworkElement DefenderSearchView(DataTable table, string id, string name, string scope,
        out TextBox search, out MonitorSection section, FrameworkElement? actions = null, string? help = null)
    {
        section = new(name.ToUpperInvariant(), DefenderAccent, table, 1);
        var view = BuildSearchableMonitorView(table, section, id, name, scope, help ?? scope, out search, RefreshDefenderView, actions);
        AutomationProperties.SetHelpText(search, "Search displayed columns. System-wide; process selection does not apply.");
        return view;
    }

    private static Grid DefenderOverviewTable(FrameworkElement overview, FrameworkElement table)
    {
        var root = new Grid();
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        root.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        var scroll = new ScrollViewer { Content = overview, MaxHeight = 250,
            HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        root.SizeChanged += (_, _) => scroll.MaxHeight = Math.Max(100, root.ActualHeight * 0.45);
        root.Children.Add(scroll);
        Grid.SetRow(table, 1);
        root.Children.Add(table);
        return root;
    }

    private TextBlock DefenderText(string text, string? id = null, double size = 12)
    {
        var block = MemoryText(text, size);
        block.TextWrapping = TextWrapping.Wrap;
        if (id is not null) AutomationProperties.SetAutomationId(block, id);
        return block;
    }

    private TextBlock DefenderCaption(string text, string? id = null)
    {
        var block = DefenderText(text, id, 11);
        block.Foreground = HeatBrushes.Label;
        return block;
    }

    private static Controls.WrapPanel DefenderToolbar() => new() { HorizontalSpacing = 8, VerticalSpacing = 6 };

    private static Button DefenderButton(string text, string id, RoutedEventHandler? action = null)
    {
        var button = new Button { Content = text, Style = (Style)Application.Current.Resources["FlatButtonStyle"],
            MinHeight = 32, CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAutomationId(button, id);
        if (action is not null) button.Click += action;
        return button;
    }

    private async Task ShowDefenderDetailsAsync(string title, string text)
    {
        var dialog = NewDialog(title);
        dialog.Content = new ScrollViewer { MaxHeight = 550, Content = new TextBlock { Text = text,
            FontSize = ResponsivenessManager.Services.Ui.FontSize(13), MaxWidth = 680, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true } };
        dialog.CloseButtonText = "Close";
        await ShowDialogAsync(dialog);
    }

    private static double? Add(double? first, double? second) => first is not null && second is not null ? first + second : null;
    private static string DefenderValue(double? value, string unit = "") => value is { } number ? $"{number:0.000}{unit}" : "--";
    private static string DefenderCpu(double? interruptMsPerSecond) => interruptMsPerSecond is { } value ? CpuShare.Format(value / 10) : "--";
    private static string DefenderProcessDetails(DefenderProcessActivity row) =>
        $"{row.Image} ({row.ProcessId})\n{row.Role}\n\nCPU: {DefenderValue(row.CpuPercent, "% of the machine")}\n" +
        $"Read / write: {DefenderValue(row.ReadMBps)} / {DefenderValue(row.WriteMBps)} MB/s\n" +
        $"Receive / send: {DefenderValue(row.ReceiveMbps)} / {DefenderValue(row.SendMbps)} Mbps\n\n" +
        "Image-name match, not signature verification; observed process cost only.";
    private static string DefenderComponentDetails(DefenderDriverActivity row) =>
        $"{row.Image}\n{row.Role}\nState: {row.State}\nAltitude: {row.Stack?.Altitude ?? "--"}\nInstances: {row.Stack?.Instances.ToString() ?? "--"}\n\n" +
        $"DPC/ISR CPU: {DefenderCpu(row.InterruptMsPerSecond)}\nLongest routine: {DefenderValue(row.LongestInterruptMs, " ms")}\n" +
        $"Longest callback: {DefenderValue(row.LongestFilterMs, " ms")}\n\n" +
        (row.Filter is { } filter ? $"Callbacks: {filter.CallbacksPerSecond:0.#}/s\nAverage: {filter.AverageMs:0.000} ms\n" +
            $">=1 ms: {filter.SlowPerSecond:0.##}/s\nPost-operation time: {filter.PostOperationPercent:0.#}%\n\n" : "") +
        "Source: SCM, Filter Manager and 10-second ETW window.\n" +
        "Callbacks: wall time, not CPU or app wait.\n" +
        "Instances are not volumes; inline protection work is incomplete.";
}
