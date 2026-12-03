using Microsoft.UI.Dispatching;
using System.Diagnostics;
using System.Globalization;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using ResponsivenessManager.Controls;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Recording;
using ResponsivenessManager.Core.ResourceMonitor;
using ResponsivenessManager.Services;
using ResponsivenessManager.ViewModels;

namespace ResponsivenessManager;

/// <summary>One read-only process inspector; slow pages are collected only when selected.</summary>
internal sealed class ProcessInspectorWindow : Window
{
    private static readonly string[] Sections = ["Overview", "Family", "Performance", "Threads", "Security", "Environment", "Services", "Memory", "Modules", "Handles", "GPU", "Network", "Windows"];
    private const int PageSize = 250;
    private readonly ProcessIdentity identity;
    private readonly Func<InspectorSample?> latest;
    private readonly Func<SymbolSettings?> symbolSettings;
    private readonly Func<IReadOnlyList<ProcessRow>?> latestProcesses;
    private readonly ProcessTimeline timeline;
    private readonly ThreadInspector threads = new();
    private readonly DispatcherQueueTimer timer;
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? active;
    private CancellationTokenSource? symbolWork;
    private CancellationTokenSource? handleWork;
    private long handleResolutionVersion;
    private CancellationTokenSource? dumpWork;
    private CancellationTokenSource? gpuWork;
    private CancellationTokenSource? gpuResourceWork;
    private InspectorResult gpuEngines = new([], "Waiting for GPU engine sample.");
    private GpuResourceBreakdown? gpuResources;
    private string gpuResourceStatus = "";
    private readonly Dictionary<ThreadSymbolKey, ThreadSymbol> threadSymbols = [];
    private SymbolSettings? threadSymbolSettings;
    private bool threadSymbolSettingsInitialized;
    private InspectorSymbolSession threadSymbolSession = new();
    private readonly Dictionary<string, (TextBlock Label, Border Background, Rectangle Indicator)> buttons = [];
    private readonly TextBlock status = new() { TextTrimming = TextTrimming.CharacterEllipsis, Foreground = HeatBrushes.Label, FontSize = ResponsivenessManager.Services.Ui.FontSize(12) };
    private readonly TextBlock dumpStatus = new() { TextWrapping = TextWrapping.Wrap, Foreground = HeatBrushes.Label,
        FontSize = ResponsivenessManager.Services.Ui.FontSize(12), Visibility = Visibility.Collapsed };
    private readonly TextBlock ttdStatus = new() { TextWrapping = TextWrapping.Wrap, Foreground = HeatBrushes.Label,
        FontSize = ResponsivenessManager.Services.Ui.FontSize(12), Visibility = Visibility.Collapsed };
    private readonly TextBlock pages = new() { VerticalAlignment = VerticalAlignment.Center, Foreground = HeatBrushes.Neutral };
    private readonly TextBox search = new() { PlaceholderText = "Filter this section", MinWidth = 210 };
    private readonly TextBox detail = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
        PlaceholderText = "Select a row to see its full details", MinHeight = 72 };
    private readonly Button previous = new() { Content = "Previous" };
    private readonly Button next = new() { Content = "Next" };
    private readonly Button inspectSelected = new() { Content = "Inspect selected", Visibility = Visibility.Collapsed, IsEnabled = false };
    private readonly Button resolveSymbols = new() { Content = "Resolve symbol", Visibility = Visibility.Collapsed, IsEnabled = false };
    private readonly Button inspectStack = new() { Content = "Capture thread stack", Visibility = Visibility.Collapsed, IsEnabled = false };
    private readonly Button dumpButton = new() { Content = "Create dump" };
    private readonly Button ttdButton = new() { Content = "Record TTD" };
    private readonly Button setBaseline = new() { Content = "Set memory baseline", Visibility = Visibility.Collapsed };
    private readonly Button searchMemory = new() { Content = "Search process memory", Visibility = Visibility.Collapsed };
    private readonly Button back = new() { Content = "Back to list", Visibility = Visibility.Collapsed };
    private InspectorEntry? selectedRow;
    private InspectorMemoryTotals? memoryBaseline;
    private InspectorInventoryComparison? moduleBaseline;
    private InspectorInventoryComparison? handleBaseline;
    private readonly Dictionary<string, DataTable> tables = [];
    private readonly Dictionary<string, (int Column, bool Descending)> sorts = [];
    private DataTable table = null!;
    private Border tablePanel = null!;
    private readonly InspectorPerformanceGraph performanceGraph = new();
    private readonly InspectorPerformanceGraph overviewGraph = new(gpu: false, compact: true);
    private readonly InspectorPerformanceGraph gpuGraph = new(gpu: true);
    private readonly InspectorSectionVisual sectionVisual = new();
    private DataTable? memoryTypeTable;
    private string? memoryTypeFilter;
    private readonly GpuResourceBreakdownVisual gpuResourceVisual = new();
    private string tableView = "";
    private InspectorResult? beforeInspection;
    private int beforeInspectionPage;
    private InspectorResult result = new([], "Loading…");
    private List<InspectorEntry> filtered = [];
    private string section = "";
    private int page;
    private long revision;
    private DateTime lastRefresh = DateTime.MinValue;
    private bool collecting;
    private bool pending;
    private bool closed;
    private bool filtering;
    private bool filterPending;
    private bool stackConfirmationOpen;
    private bool dumpDialogOpen;
    private bool ttdDialogOpen;
    private bool memoryDialogOpen;
    private TtdRecording? observedTtd;
    private int sortColumn;
    private bool sortDescending;

    public void SetSampleInterval(int milliseconds) => timer.Interval = TimeSpan.FromMilliseconds(milliseconds);

    private void ApplyInspectorTheme()
    {
        if (Content is FrameworkElement root) root.RequestedTheme = ThemePalette.IsLight ? ElementTheme.Light : ElementTheme.Dark;
        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            var titleBar = AppWindow.TitleBar;
            titleBar.BackgroundColor = ThemePalette.WindowSurface;
            titleBar.ForegroundColor = ThemePalette.TextPrimary;
            titleBar.InactiveBackgroundColor = ThemePalette.WindowSurface;
            titleBar.InactiveForegroundColor = ThemePalette.TextSecondary;
            titleBar.ButtonBackgroundColor = ThemePalette.WindowSurface;
            titleBar.ButtonForegroundColor = ThemePalette.TextPrimary;
            titleBar.ButtonInactiveBackgroundColor = ThemePalette.WindowSurface;
            titleBar.ButtonInactiveForegroundColor = ThemePalette.TextSecondary;
            titleBar.ButtonHoverBackgroundColor = ThemePalette.HoverSurface;
            titleBar.ButtonHoverForegroundColor = ThemePalette.TextEmphasis;
            titleBar.ButtonPressedBackgroundColor = ThemePalette.PressedSurface;
            titleBar.ButtonPressedForegroundColor = ThemePalette.TextEmphasis;
        }
    }

    public ProcessInspectorWindow(ProcessIdentity identity, Func<InspectorSample?> latest)
        : this(identity, latest, () => null) { }

    public ProcessInspectorWindow(ProcessIdentity identity, Func<InspectorSample?> latest, Func<SymbolSettings?> symbolSettings)
        : this(identity, latest, symbolSettings, () => null) { }

    public ProcessInspectorWindow(ProcessIdentity identity, Func<InspectorSample?> latest, Func<SymbolSettings?> symbolSettings,
        Func<IReadOnlyList<ProcessRow>?> latestProcesses, IReadOnlyList<InspectorSample>? history = null)
    {
        this.identity = identity;
        this.latest = latest;
        this.symbolSettings = symbolSettings;
        this.latestProcesses = latestProcesses;
        timeline = new ProcessTimeline(identity);
        foreach (var sample in history ?? []) timeline.Add(sample);
        Title = $"{identity.Name} — Process details";
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1120, 760));
        var root = new Grid
        {
            Padding = new Thickness(16), RowSpacing = 8, ColumnSpacing = 12, RequestedTheme = ThemePalette.IsLight ? ElementTheme.Light : ElementTheme.Dark,
            Background = (Brush)Application.Current.Resources["PanelAltBrush"]
        };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(166) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var heading = new TextBlock
        {
            Text = $"{identity.Name}   PID {identity.ProcessId}", FontSize = ResponsivenessManager.Services.Ui.FontSize(18),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = HeatBrushes.Neutral
        };
        var headingPanel = new Border
        {
            Background = (Brush)Application.Current.Resources["PanelBrush"], CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16, 12, 16, 12), Child = heading
        };
        Grid.SetColumnSpan(headingPanel, 2);
        root.Children.Add(headingPanel);
        var tabs = new StackPanel { Spacing = 2 };
        foreach (var name in Sections)
        {
            if (name is "Overview" or "Threads" or "GPU")
                tabs.Children.Add(new TextBlock { Text = name switch { "Overview" => "PROCESS", "Threads" => "DETAILS", _ => "ACTIVITY" },
                    FontSize = ResponsivenessManager.Services.Ui.FontSize(10), Foreground = HeatBrushes.Stale, Margin = new Thickness(10, name == "Overview" ? 2 : 12, 0, 4) });
            var label = new TextBlock { Text = name, FontSize = ResponsivenessManager.Services.Ui.FontSize(12), Foreground = HeatBrushes.Label };
            var indicator = new Rectangle { Width = 3, Height = 18, Fill = HeatBrushes.Accent, Opacity = 0,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
            var body = new Grid();
            body.Children.Add(indicator);
            body.Children.Add(new Border { Padding = new Thickness(12, 7, 8, 7), Child = label });
            var background = new Border { CornerRadius = new CornerRadius(6), Child = body };
            var button = new Button { Content = background, Style = (Style)Application.Current.Resources["TabButtonStyle"],
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, name);
            button.Click += (_, _) => Select(name);
            buttons.Add(name, (label, background, indicator));
            tabs.Children.Add(button);
        }
        var tabScroller = new ScrollViewer
        {
            Content = tabs, HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollMode = ScrollMode.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        Grid.SetRow(tabScroller, 1);
        Grid.SetRowSpan(tabScroller, 5);
        root.Children.Add(tabScroller);

        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 0, 0, 12) };
        StyleTextBox(search);
        tools.Children.Add(search);
        var refresh = StyleButton(new Button { Content = "Refresh" });
        refresh.Click += (_, _) => { ExitInspection(); QueueRefresh(); };
        tools.Children.Add(refresh);
        StyleButton(dumpButton);
        dumpButton.Click += async (_, _) => await CreateDumpAsync();
        tools.Children.Add(dumpButton);
        StyleButton(ttdButton);
        ttdButton.Click += async (_, _) => await ToggleTtdAsync();
        tools.Children.Add(ttdButton);
        StyleButton(inspectSelected);
        inspectSelected.Click += (_, _) => InspectSelected();
        tools.Children.Add(inspectSelected);
        StyleButton(resolveSymbols);
        resolveSymbols.Click += async (_, _) => await InspectExtraAsync(stack: false);
        tools.Children.Add(resolveSymbols);
        StyleButton(inspectStack);
        ToolTipService.SetToolTip(inspectStack, "Captures a process snapshot; pauses the process and reserves additional commit memory.");
        inspectStack.Click += async (_, _) => await ConfirmStackAsync();
        tools.Children.Add(inspectStack);
        StyleButton(setBaseline);
        setBaseline.Click += (_, _) => SetBaseline();
        tools.Children.Add(setBaseline);
        StyleButton(searchMemory);
        searchMemory.Click += async (_, _) => await SearchMemoryAsync(null);
        tools.Children.Add(searchMemory);
        StyleButton(back);
        back.Click += (_, _) => { ExitInspection(); FilterRows(); };
        tools.Children.Add(back);
        var toolScroller = new ScrollViewer
        {
            Content = tools, HorizontalScrollMode = ScrollMode.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        Grid.SetColumn(toolScroller, 1);
        Grid.SetRow(toolScroller, 1);
        root.Children.Add(toolScroller);
        var statusPanel = new StackPanel { Spacing = 2 };
        statusPanel.Children.Add(status);
        statusPanel.Children.Add(dumpStatus);
        statusPanel.Children.Add(ttdStatus);
        status.RegisterPropertyChangedCallback(TextBlock.TextProperty, (sender, _) =>
            ToolTipService.SetToolTip((TextBlock)sender, ((TextBlock)sender).Text));
        Grid.SetColumn(statusPanel, 1);
        Grid.SetRow(statusPanel, 2);
        root.Children.Add(statusPanel);

        tablePanel = new Border
        {
            Background = (Brush)Application.Current.Resources["PanelBrush"], CornerRadius = new CornerRadius(8)
        };
        Grid.SetColumn(tablePanel, 1);
        Grid.SetRow(tablePanel, 3);
        root.Children.Add(tablePanel);
        var paging = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        StyleButton(previous);
        StyleButton(next);
        previous.Click += (_, _) => { if (page > 0) { symbolWork?.Cancel(); page--; ShowPage(); } };
        next.Click += (_, _) => { if ((page + 1) * PageSize < filtered.Count) { symbolWork?.Cancel(); page++; ShowPage(); } };
        paging.Children.Add(previous);
        paging.Children.Add(pages);
        paging.Children.Add(next);
        Grid.SetColumn(paging, 1);
        Grid.SetRow(paging, 4);
        root.Children.Add(paging);
        StyleTextBox(detail);
        ScrollViewer.SetVerticalScrollBarVisibility(detail, ScrollBarVisibility.Auto);
        detail.MaxHeight = 120;
        var detailPanel = new StackPanel { Spacing = 6, Visibility = Visibility.Collapsed };
        detailPanel.Children.Add(new TextBlock { Text = "Selected row / inspection", FontSize = ResponsivenessManager.Services.Ui.FontSize(12), Foreground = HeatBrushes.Label });
        detailPanel.Children.Add(detail);
        detail.RegisterPropertyChangedCallback(TextBox.TextProperty, (sender, _) =>
            detailPanel.Visibility = string.IsNullOrEmpty(((TextBox)sender).Text) ? Visibility.Collapsed : Visibility.Visible);
        Grid.SetColumn(detailPanel, 1);
        Grid.SetRow(detailPanel, 5);
        root.Children.Add(detailPanel);
        Content = root;
        ApplyInspectorTheme();
        ThemePalette.ThemeChanged += ApplyInspectorTheme;
        search.TextChanged += (_, _) => { symbolWork?.Cancel(); FilterRows(); };

        timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(1);
        timer.Tick += (_, _) =>
        {
            if (closed || AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized }) return;
            UpdateTtdState();
            if (section == "Threads" && beforeInspection is null && UpdateSymbolSettings())
            {
                result = result with { Rows = DecorateThreadSymbols(result.Rows) };
                FilterRows();
            }
            var currentSample = latest();
            if (currentSample is { } sample && timeline.Add(sample))
            {
                if (section == "Overview") overviewGraph.Update(timeline.Snapshot());
                if (section == "Performance") performanceGraph.Update(timeline.Snapshot());
                if (section == "GPU") gpuGraph.Update(timeline.Snapshot());
            }
            else if (currentSample is null || currentSample.Row.ProcessId != identity.ProcessId ||
                     currentSample.Row.CreateTime != identity.CreateTime)
            {
                if (section == "GPU") gpuGraph.SetUnavailable();
                if (section == "Overview") overviewGraph.SetUnavailable();
                if (section == "Performance") performanceGraph.SetUnavailable();
            }
            var interval = beforeInspection is not null ? 0 : section switch { "Overview" or "Performance" or "GPU" => 1, "Threads" or "Family" => 2, "Network" or "Windows" => 5, _ => 0 };
            if (!collecting && !stackConfirmationOpen && interval > 0 && (DateTime.UtcNow - lastRefresh).TotalSeconds >= interval) QueueRefresh();
        };
        timer.Start();
        Closed += (_, _) =>
        {
            ThemePalette.ThemeChanged -= ApplyInspectorTheme;
            closed = true;
            timer.Stop();
            lifetime.Cancel();
            active?.Cancel();
            symbolWork?.Cancel();
            handleWork?.Cancel();
            dumpWork?.Cancel();
            gpuWork?.Cancel();
            gpuResourceWork?.Cancel();
        };
        Select("Overview");
        UpdateTtdState();
    }

    private static (string Header, double Width)[] Columns(string name) => name switch
    {
        "Family" => [("Relationship", 140), ("PID", 100), ("Name", 220), ("Started", 180)],
        "Performance" => [("Time", 120), ("CPU", 90), ("Working set", 125), ("Private commit", 130),
            ("Handles", 90), ("Threads", 90), ("GPU busiest", 115), ("Disk read", 115), ("Disk write", 115),
            ("Receive", 115), ("Send", 115), ("Date", 105)],
        "Threads" => [("Thread ID", 105), ("CPU", 90), ("Start address", 150), ("Start module", 160), ("Start symbol", 300), ("Symbol offset", 120),
            ("State", 120), ("Wait reason", 150), ("Priority", 90), ("Base priority", 110),
            ("QoS policy", 150), ("CPU time", 150), ("Error", 240), ("Symbol status", 360), ("Symbol time", 160)],
        "Security" => [("Category", 150), ("Name / value", 240), ("Status / SID", 220)],
        "Environment" => [("Name", 220), ("Value", 440)],
        "Services" => [("Service", 220), ("Display name", 300), ("State", 120)],
        "Memory" => [("Address / metric", 190), ("Size / change", 135), ("State", 115), ("Type", 115),
            ("Protection", 120), ("Working set", 115), ("Private WS", 115), ("Details", 360), ("Before", 125), ("After", 125), ("Baseline time", 180)],
        "Modules" => [("Module", 220), ("Path", 440), ("Base address", 160), ("Change", 100), ("Image size", 115)],
        "Handles" => [("Handle", 120), ("Type", 150), ("Access", 125), ("Name", 440), ("Change", 100)],
        "GPU" => [("Metric", 180), ("Value", 125), ("Engine", 170), ("Adapter", 240), ("Adapter LUID", 160)],
        "Network" => [("Protocol", 120), ("Local address", 170), ("Local port", 100), ("Remote address", 170),
            ("Remote port", 105), ("State", 130), ("Receive", 120), ("Send", 120)],
        "Windows" => [("Title", 260), ("Handle", 140), ("Thread ID", 105), ("Visibility", 110), ("Class", 220)],
        "Threads:Inspection" => [("Node", 180), ("State", 130), ("Process", 200), ("PID", 100), ("Thread ID", 110),
            ("Identity", 180), ("Error", 260)],
        "Symbols:Inspection" => [("Address", 160), ("Module", 220), ("Nearest symbol", 320), ("Offset", 120), ("Path", 440)],
        "Threads:Stack" => [("Frame", 80), ("Address", 160), ("Module", 220), ("Nearest symbol", 320), ("Offset", 120)],
        _ => [("Metric", 220), ("Value", 300), ("Note", 400)]
    };

    private static string DisplayField(string view, InspectorEntry row, int column) =>
        view == "Threads" ? row.Field(column switch
        {
            2 => 8, 3 => 14, 4 => 10, 5 => 11, 6 => 2, 7 => 3, 8 => 4, 9 => 5, 10 => 6, 11 => 7,
            12 => 9, 13 => 12, 14 => 13, _ => column
        }) : view == "Network" && column >= 6 ? row.Field(column + 2)
        : view == "Memory" && column >= 5 ? row.Field(column <= 7 ? column + 3 : column - 3) : row.Field(column);

    private static IComparable? SortKey(string view, InspectorEntry row, int column) =>
        InspectorSort.Key(view == "Performance" && column == 0 && row.Field(11).Length > 0
            ? $"{row.Field(11)} {row.Field(0)}" : DisplayField(view, row, column));

    private void SwitchTable(string view)
    {
        tableView = view;
        if (!tables.TryGetValue(view, out var existing))
        {
            var columns = Columns(view).Select((column, index) =>
                TableColumn.Of<InspectorEntry>(column.Header, column.Width, row => DisplayField(view, row, index),
                    row => SortKey(view, row, index),
                    alignRight: false, minimumFitWidth: view == "Threads" && column.Header == "Start symbol" ? 220 : 0,
                    markerBrush: index == (view switch
                    {
                        "Threads" => 6, "Security" or "Services" => 2, "Memory" or "Windows" => 3,
                        "Handles" => 1, "Network" => 5, "Family" or "Modules" => 0, _ => -1,
                    }) ? row => sectionVisual.MarkerBrush(view, row) : null)).ToArray();
            var tableId = view is "Threads" or "Memory" ? $"process-inspector-{view}-v2" : $"process-inspector-{view}";
            existing = new DataTable(tableId, columns, row =>
            {
                var entry = (InspectorEntry)row;
                return view switch
                {
                    "Threads" => $"{entry.Item}:{entry.ThreadCreated}",
                    "Modules" => $"{entry.Field(2)}:{entry.Field(1)}",
                    "GPU" => $"{entry.Field(0)}:{entry.Field(2)}:{entry.Field(4)}:{entry.Item}",
                    _ => entry.Item
                };
            }, sortColumn: 0, sortDescending: false, maximumRows: PageSize,
                singleSelection: view is "Threads" or "Modules" or "Memory")
            {
                EmptyMessage = "No matching details."
            };
            existing.SortChanged += (column, descending) =>
            {
                sorts[view] = (column, descending);
                if (tableView != view) return;
                symbolWork?.Cancel();
                sortColumn = column;
                sortDescending = descending;
                FilterRows();
            };
            existing.RowTapped += row =>
            {
                var selected = (InspectorEntry)row;
                if (beforeInspection is null)
                {
                    selectedRow = selected;
                    inspectSelected.IsEnabled = CanInspect();
                    resolveSymbols.IsEnabled = CanResolveSymbol();
                    inspectStack.IsEnabled = section == "Threads" && selected.ThreadCreated is not null;
                    status.Text = CurrentStatus();
                }
                detail.Text = DescribeRow(view, selected);
            };
            existing.RowRightTapped += (row, target, position) =>
            {
                existing.SelectRow(row);
                var menu = new MenuFlyout();
                void Add(string text, Action action)
                {
                    var item = new MenuFlyoutItem { Text = text };
                    item.Click += (_, _) => action();
                    menu.Items.Add(item);
                }
                if (beforeInspection is null && CanInspect())
                    Add(section == "Threads" ? "Analyze wait chain" : section == "Memory" ? "Inspect memory" : "Inspect module metadata",
                        InspectSelected);
                if (beforeInspection is null && section == "Threads" && selectedRow?.ThreadCreated is not null)
                {
                    Add("Capture thread stack", () => _ = ConfirmStackAsync());
                    var thread = selectedRow;
                    Add("Suspend thread", () => _ = RunThreadActionAsync(thread, InspectorThreadAction.Suspend));
                    Add("Resume thread", () => _ = RunThreadActionAsync(thread, InspectorThreadAction.Resume));
                    var priority = new MenuFlyoutSubItem { Text = "Thread priority" };
                    foreach (var (label, action) in new[]
                    {
                        ("Lowest", InspectorThreadAction.LowestPriority), ("Below normal", InspectorThreadAction.BelowNormalPriority),
                        ("Normal", InspectorThreadAction.NormalPriority), ("Above normal", InspectorThreadAction.AboveNormalPriority),
                        ("Highest", InspectorThreadAction.HighestPriority)
                    })
                    {
                        var item = new MenuFlyoutItem { Text = label };
                        item.Click += (_, _) => _ = RunThreadActionAsync(thread, action);
                        priority.Items.Add(item);
                    }
                    menu.Items.Add(priority);
                }
                if (beforeInspection is null && section == "Windows")
                {
                    var window = selectedRow!;
                    Add("Show window", () => _ = RunWindowActionAsync(window, InspectorWindowAction.Show));
                    Add("Hide window", () => _ = RunWindowActionAsync(window, InspectorWindowAction.Hide));
                    Add("Bring to front", () => _ = RunWindowActionAsync(window, InspectorWindowAction.BringToFront));
                }
                if (beforeInspection is null && section == "Services" && selectedRow is { } service)
                {
                    if (service.Field(2) == "Running")
                        Add("Pause service", () => _ = RunServiceActionAsync(service, InspectorServiceAction.Pause));
                    if (service.Field(2) == "Paused")
                        Add("Resume service", () => _ = RunServiceActionAsync(service, InspectorServiceAction.Resume));
                    if (service.Field(2) is "Running" or "Paused")
                        Add("Stop service", () => _ = RunServiceActionAsync(service, InspectorServiceAction.Stop));
                }
                if (beforeInspection is null && section == "Security" && selectedRow is { Item: "Privilege" } privilege &&
                    privilege.Value.StartsWith("Se", StringComparison.Ordinal) && privilege.Field(2) is "Enabled" or "Disabled")
                {
                    var enable = privilege.Field(2) == "Disabled";
                    Add(enable ? "Enable privilege" : "Disable privilege", () => _ = SetPrivilegeAsync(privilege, enable));
                }
                if (beforeInspection is null && section == "Memory" && selectedRow?.MemoryRegion is { } region)
                {
                    Add("View first 4 KiB", () => _ = ViewMemoryAsync(region));
                    Add("Search region", () => _ = SearchMemoryAsync(region));
                    Add("Export region", () => _ = ExportMemoryAsync(region));
                }
                if (beforeInspection is null && CanResolveSymbol())
                    Add("Resolve symbol", () => _ = InspectExtraAsync(stack: false));
                if (beforeInspection is null && section is "Memory" or "Modules" or "Handles")
                    Add(setBaseline.Content.ToString()!, SetBaseline);
                if (menu.Items.Count > 0) menu.Items.Add(new MenuFlyoutSeparator());
                Add("Create dump", () => _ = CreateDumpAsync());
                Add(TtdRecording.Find(identity) is null ? "Record TTD" : "Stop TTD", () => _ = ToggleTtdAsync());
                menu.Items.Add(new MenuFlyoutSeparator());
                Add("Copy row", () =>
                {
                    var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
                    package.SetText(existing.Describe(row));
                    Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
                });
                menu.ShowAt(target, new FlyoutShowOptions { Position = position });
            };
            tables.Add(view, existing);
        }
        table = existing;
        (sortColumn, sortDescending) = sorts.GetValueOrDefault(view, (0, false));
        if (tablePanel.Child is Grid oldLayout)
        {
            foreach (var scroller in oldLayout.Children.OfType<ScrollViewer>())
            {
                if (scroller.Content is StackPanel content) content.Children.Clear();
                scroller.Content = null;
            }
            oldLayout.Children.Clear();
        }
        if (view == "GPU")
        {
            const double MinimumInventoryHeight = 96;
            var gpuLayout = new Grid { RowSpacing = 8, Padding = new Thickness(10) };
            gpuLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            gpuLayout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            var visuals = new StackPanel { Spacing = 8 };
            sectionVisual.Visibility = view == section ? Visibility.Visible : Visibility.Collapsed;
            visuals.Children.Add(sectionVisual);
            visuals.Children.Add(gpuGraph);
            gpuResourceVisual.Visibility = gpuResources is null ? Visibility.Collapsed : Visibility.Visible;
            visuals.Children.Add(gpuResourceVisual);
            var visualScroller = new ScrollViewer
            {
                Content = visuals, VerticalScrollMode = ScrollMode.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            gpuLayout.SizeChanged += (_, _) => visualScroller.MaxHeight = Math.Max(0,
                gpuLayout.ActualHeight - gpuLayout.Padding.Top - gpuLayout.Padding.Bottom - gpuLayout.RowSpacing - MinimumInventoryHeight);
            gpuLayout.Children.Add(visualScroller);
            table.MinHeight = MinimumInventoryHeight;
            Grid.SetRow(table, 1);
            gpuLayout.Children.Add(table);
            gpuGraph.Update(timeline.Snapshot());
            tablePanel.Child = gpuLayout;
            return;
        }
        var memoryTypes = view == "Memory" && view == section;
        var layout = new Grid { RowSpacing = 8, Padding = new Thickness(10) };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = view == "Performance" ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        layout.RowDefinitions.Add(memoryTypes
            ? new RowDefinition { Height = new GridLength(2, GridUnitType.Star), MaxHeight = 230 }
            : new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(memoryTypes ? 3 : 1, GridUnitType.Star) });
        sectionVisual.Visibility = view == section ? Visibility.Visible : Visibility.Collapsed;
        layout.Children.Add(sectionVisual);
        if (view is "Overview" or "Performance")
        {
            var graph = view == "Overview" ? overviewGraph : performanceGraph;
            var graphScroller = new ScrollViewer
            {
                Content = graph, MaxHeight = view == "Overview" ? 90 : 230,
                VerticalScrollMode = ScrollMode.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            Grid.SetRow(graphScroller, 1);
            layout.Children.Add(graphScroller);
            graph.Update(timeline.Snapshot());
        }
        gpuResourceVisual.Visibility = Visibility.Collapsed;
        Grid.SetRow(gpuResourceVisual, 2);
        layout.Children.Add(gpuResourceVisual);
        if (memoryTypes)
        {
            var types = MemoryTypeTable();
            Grid.SetRow(types, 2);
            layout.Children.Add(types);
        }
        Grid.SetRow(table, 3);
        layout.Children.Add(table);
        tablePanel.Child = layout;
    }

    private async Task RunThreadActionAsync(InspectorEntry row, InspectorThreadAction action)
    {
        if (row.ThreadCreated is not { } created || !int.TryParse(row.Item, out var threadId))
        {
            status.Text = "Thread identity unavailable.";
            return;
        }

        if (action == InspectorThreadAction.Suspend)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = ((FrameworkElement)Content).XamlRoot,
                Title = "Suspend thread?",
                Content = "Suspending a thread can hang the process or Windows. Resume removes only one suspension.",
                PrimaryButtonText = "Suspend",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        }
        try
        {
            await Task.Run(() => InspectorActions.Thread(identity, threadId, created, action));
            if (!closed) { status.Text = $"Thread {threadId}: {action} completed."; QueueRefresh(); }
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            if (!closed) status.Text = $"Thread action failed: {exception.Message}";
        }
    }

    private async Task RunServiceActionAsync(InspectorEntry row, InspectorServiceAction action)
    {
        if (action is InspectorServiceAction.Stop or InspectorServiceAction.Pause)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = ((FrameworkElement)Content).XamlRoot,
                Title = $"{action} service?",
                Content = $"{(action == InspectorServiceAction.Stop ? "Stopping" : "Pausing")} {row.Item} can disrupt dependent services or Windows.",
                PrimaryButtonText = action.ToString(),
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        }
        try
        {
            await Task.Run(() => InspectorActions.Service(identity, row.Item, action));
            if (!closed) { QueueRefresh(); status.Text = $"Service {row.Item}: {action} request accepted."; }
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException)
        {
            if (!closed) status.Text = $"Service action failed: {exception.Message}";
        }
    }

    private async Task SetPrivilegeAsync(InspectorEntry row, bool enable)
    {
        var action = enable ? "Enable" : "Disable";
        var dialog = new ContentDialog
        {
            XamlRoot = ((FrameworkElement)Content).XamlRoot, Title = $"{action} privilege?",
            Content = $"Changing {row.Value} affects the process and may disrupt it or reduce security.",
            PrimaryButtonText = action, CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        try
        {
            await Task.Run(() => InspectorActions.SetPrivilege(identity, row.Value, enable));
            if (!closed) { QueueRefresh(); status.Text = $"Privilege {row.Value}: {action.ToLowerInvariant()}d."; }
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException)
        {
            if (!closed) status.Text = $"Privilege action failed: {exception.Message}";
        }
    }

    private async Task RunWindowActionAsync(InspectorEntry row, InspectorWindowAction action)
    {
        var value = row.Field(1);
        var hex = value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? value.AsSpan(2) : value.AsSpan();
        if (!long.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var handle) ||
            !int.TryParse(row.Field(2), out var threadId))
        {
            status.Text = "Window identity unavailable.";
            return;
        }
        if (action == InspectorWindowAction.Hide)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = ((FrameworkElement)Content).XamlRoot, Title = "Hide window?",
                Content = "The window may be difficult to find again. Use Show window to restore it.",
                PrimaryButtonText = "Hide", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        }
        try
        {
            InspectorActions.Window(identity, (nint)handle, threadId, row.Field(0), row.Field(4), action);
            if (!closed) { status.Text = $"Window: {action} completed."; QueueRefresh(); }
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            if (!closed) status.Text = $"Window action failed: {exception.Message}";
        }
    }

    private async Task ViewMemoryAsync(InspectorMemoryRegion region)
    {
        if (closed || region.Length == 0) return;
        try
        {
            var length = (int)Math.Min(region.Length, 4096);
            status.Text = "Reading live process memory…";
            var blocks = await Task.Run(() => ProcessMemory.Read(identity, region.Address, length, lifetime.Token));
            if (closed || section != "Memory") return;
            var text = new System.Text.StringBuilder();
            foreach (var block in blocks)
            {
                for (var index = 0; index < block.Data.Length; index += 16)
                {
                    text.Append($"0x{block.Address + (uint)index:X16}  ");
                    text.AppendLine(Convert.ToHexString(block.Data.AsSpan(index, Math.Min(16, block.Data.Length - index))));
                }
                if (block.Data.Length < block.RequestedLength)
                    text.AppendLine($"0x{block.Address + (uint)block.Data.Length:X16}: unreadable ({block.RequestedLength - block.Data.Length} bytes)");
            }
            detail.Text = text.ToString();
            status.Text = "Live memory can change during reading. Unreadable bytes are marked.";
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            if (!closed) status.Text = $"Memory read failed: {exception.Message}";
        }
    }

    private async Task SearchMemoryAsync(InspectorMemoryRegion? region)
    {
        if (closed || memoryDialogOpen || collecting || section != "Memory") return;
        memoryDialogOpen = true;
        try
        {
            var query = new TextBox { Header = "Text to find", PlaceholderText = "Enter text", MaxLength = 4096 };
            var encoding = new ComboBox { Header = "Encoding", HorizontalAlignment = HorizontalAlignment.Stretch };
            encoding.Items.Add("UTF-8");
            encoding.Items.Add("UTF-16");
            encoding.SelectedIndex = 0;
            var content = new StackPanel { Spacing = 12 };
            content.Children.Add(query);
            content.Children.Add(encoding);
            content.Children.Add(new TextBlock { Text = "Reads live memory, up to 64 MB. Results may contain sensitive information; inaccessible pages are skipped.", TextWrapping = TextWrapping.Wrap });
            var dialog = new ContentDialog
            {
                XamlRoot = Content.XamlRoot, Title = region is null ? "Search process memory" : "Search memory region",
                Content = content, PrimaryButtonText = "Search", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || closed || section != "Memory") return;
            if (query.Text.Length == 0) { status.Text = "Enter text to search."; return; }
            collecting = true;
            active = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            var token = active.Token;
            var text = query.Text;
            var format = encoding.SelectedIndex == 1 ? ProcessMemoryTextEncoding.Utf16LittleEndian : ProcessMemoryTextEncoding.Utf8;
            status.Text = "Searching live memory…";
            try
            {
                var match = await Task.Run(() => region is null
                    ? ProcessMemory.SearchAll(identity, text, format, ProcessMemory.MaximumSearchBytes, 1000, ProcessMemory.MaximumRegions, token)
                    : ProcessMemory.Search(identity, region.Address, Math.Min(region.Length, ProcessMemory.MaximumRangeBytes),
                        text, format, ProcessMemory.MaximumSearchBytes, 1000, ProcessMemory.MaximumRegions, token), token);
                if (closed || token.IsCancellationRequested || section != "Memory") return;
                beforeInspection = result;
                beforeInspectionPage = page;
                result = new(match.Matches.Select(address => new InspectorEntry($"0x{address:X}", "Match")).ToArray(),
                    $"Scanned {ByteUnits.Size((long)match.BytesAttempted)}. {(match.Limited ? "Search limit reached. " : "")}{(match.HasGaps ? "Some pages were inaccessible. " : "")}Live memory may change.");
                SwitchTable("Memory:Inspection");
                back.Visibility = Visibility.Visible;
                inspectSelected.Visibility = Visibility.Collapsed;
                setBaseline.Visibility = Visibility.Collapsed;
                searchMemory.Visibility = Visibility.Collapsed;
                page = 0;
                status.Text = result.Status;
                FilterRows();
            }
            finally
            {
                active.Dispose();
                active = null;
                collecting = false;
                if (!closed && pending) QueueRefresh();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            if (!closed) status.Text = $"Memory search failed: {exception.Message}";
        }
        finally { memoryDialogOpen = false; }
    }

    private async Task ExportMemoryAsync(InspectorMemoryRegion region)
    {
        if (closed || memoryDialogOpen || region.Length == 0) return;
        memoryDialogOpen = true;
        try
        {
            var length = new NumberBox { Header = "Bytes to export", Minimum = 1,
                Maximum = Math.Min(region.Length, (ulong)ProcessMemory.MaximumReadBytes),
                Value = Math.Min(region.Length, 1024UL * 1024), SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };
            var content = new StackPanel { Spacing = 12 };
            content.Children.Add(length);
            content.Children.Add(new TextBlock { Text = "Exports live memory starting at the selected address. It may contain secrets. Existing files are not overwritten.", TextWrapping = TextWrapping.Wrap });
            var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = "Export memory", Content = content,
                PrimaryButtonText = "Choose location", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || closed || section != "Memory") return;
            if (!double.IsFinite(length.Value) || length.Value < 1 || length.Value > length.Maximum || length.Value != Math.Truncate(length.Value))
            {
                status.Text = "Choose a whole number of bytes within the displayed limit.";
                return;
            }
            var path = NativeFileDialog.Save(WinRT.Interop.WindowNative.GetWindowHandle(this), "Export memory",
                $"memory-{identity.ProcessId}-{region.Address:X}.bin", "Binary files|*.bin", "bin");
            if (path is null || closed) return;
            var count = (int)length.Value;
            status.Text = "Exporting live memory…";
            await Task.Run(() => ProcessMemory.Export(identity, region.Address, count, path, lifetime.Token));
            if (!closed) status.Text = $"Memory exported: {path}";
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            if (!closed) status.Text = $"Memory export failed: {exception.Message}";
        }
        finally { memoryDialogOpen = false; }
    }

    private static string DescribeRow(string view, InspectorEntry selected)
    {
        var text = string.Join(Environment.NewLine, Columns(view).Select((heading, index) =>
            (heading.Header, Value: DisplayField(view, selected, index))).Where(field => field.Value.Length > 0)
            .Select(field => $"{field.Header}: {field.Value}"));
        return view == "Threads" && selected.ThreadCreated is null
            ? text + Environment.NewLine + "Thread identity unavailable; the thread may have exited or be protected." : text;
    }

    private string CurrentStatus() => section == "GPU" && beforeInspection is null
        ? result.Status + " " + gpuEngines.Status + (gpuResourceStatus.Length == 0 ? "" : " " + gpuResourceStatus)
        : section == "Threads" && beforeInspection is null
        ? result.Status + " Start symbols: automatic, point-in-time." : result.Status;

    private void ExitInspection()
    {
        if (beforeInspection is null) return;
        result = beforeInspection;
        beforeInspection = null;
        status.Text = CurrentStatus();
        back.Visibility = Visibility.Collapsed;
        inspectSelected.Visibility = section is "Threads" or "Memory" or "Modules" ? Visibility.Visible : Visibility.Collapsed;
        inspectSelected.IsEnabled = CanInspect();
        resolveSymbols.Visibility = section == "Modules" ? Visibility.Visible : Visibility.Collapsed;
        resolveSymbols.IsEnabled = CanResolveSymbol();
        inspectStack.Visibility = section == "Threads" ? Visibility.Visible : Visibility.Collapsed;
        inspectStack.IsEnabled = section == "Threads" && selectedRow?.ThreadCreated is not null;
        setBaseline.Visibility = section is "Memory" or "Modules" or "Handles" ? Visibility.Visible : Visibility.Collapsed;
        searchMemory.Visibility = section == "Memory" ? Visibility.Visible : Visibility.Collapsed;
        SwitchTable(section);
        page = beforeInspectionPage;
        detail.Text = selectedRow is null ? "" : DescribeRow(section, selectedRow);
    }

    private static Button StyleButton(Button button)
    {
        var surface = (Brush)Application.Current.Resources["PanelBrush"];
        var border = (Brush)Application.Current.Resources["CardBorderBrush"];
        button.Style = (Style)Application.Current.Resources["FlatButtonStyle"];
        button.Foreground = HeatBrushes.Neutral;
        button.Resources["ButtonForegroundPointerOver"] = HeatBrushes.Neutral;
        button.Resources["ButtonForegroundPressed"] = HeatBrushes.Neutral;
        button.Resources["ButtonForegroundDisabled"] = HeatBrushes.Stale;
        button.Resources["ButtonBackgroundDisabled"] = surface;
        button.Resources["ButtonBorderBrushDisabled"] = border;
        return button;
    }

    private static void StyleTextBox(TextBox textBox)
    {
        var background = (Brush)Application.Current.Resources["PanelAltBrush"];
        var border = (Brush)Application.Current.Resources["CardBorderBrush"];
        textBox.Foreground = HeatBrushes.Neutral;
        textBox.Background = background;
        textBox.BorderBrush = border;
        textBox.Resources["TextControlForeground"] = HeatBrushes.Neutral;
        textBox.Resources["TextControlForegroundPointerOver"] = HeatBrushes.Neutral;
        textBox.Resources["TextControlForegroundFocused"] = HeatBrushes.Neutral;
        textBox.Resources["TextControlPlaceholderForeground"] = HeatBrushes.Label;
        textBox.Resources["TextControlPlaceholderForegroundPointerOver"] = HeatBrushes.Label;
        textBox.Resources["TextControlPlaceholderForegroundFocused"] = HeatBrushes.Label;
        textBox.Resources["TextControlBackground"] = background;
        textBox.Resources["TextControlBackgroundPointerOver"] = background;
        textBox.Resources["TextControlBackgroundFocused"] = background;
    }

    private void Select(string name)
    {
        if (closed || section == name) return;
        symbolWork?.Cancel();
        CancelHandleResolution();
        gpuWork?.Cancel();
        gpuWork = null;
        gpuResourceWork?.Cancel();
        gpuResourceWork = null;
        section = name;
        memoryTypeFilter = null;
        memoryTypeTable?.SetRows([]);
        beforeInspection = null;
        back.Visibility = Visibility.Collapsed;
        SwitchTable(name);
        table.ClearSelection();
        revision++;
        inspectSelected.Visibility = name is "Threads" or "Memory" or "Modules" ? Visibility.Visible : Visibility.Collapsed;
        inspectSelected.Content = name switch { "Threads" => "Inspect selected thread wait", "Modules" => "Inspect module metadata", _ => "Inspect selected region" };
        inspectSelected.IsEnabled = false;
        resolveSymbols.Visibility = name == "Modules" ? Visibility.Visible : Visibility.Collapsed;
        resolveSymbols.Content = "Resolve entry-point symbol";
        resolveSymbols.IsEnabled = false;
        inspectStack.Visibility = name == "Threads" ? Visibility.Visible : Visibility.Collapsed;
        inspectStack.IsEnabled = false;
        setBaseline.Visibility = name is "Memory" or "Modules" or "Handles" ? Visibility.Visible : Visibility.Collapsed;
        searchMemory.Visibility = name == "Memory" ? Visibility.Visible : Visibility.Collapsed;
        gpuResources = null;
        gpuResourceStatus = "";
        gpuResourceVisual.Update(null);
        setBaseline.Content = name switch { "Handles" => "Set handle baseline", "Modules" => "Set module baseline", _ => "Set memory baseline" };
        selectedRow = null;
        detail.PlaceholderText = name == "Threads"
            ? "Select a thread to inspect its wait or capture its stack."
            : "Select a row to see its full details";
        foreach (var (key, tab) in buttons)
        {
            var selected = key == name;
            tab.Label.Foreground = selected ? HeatBrushes.Neutral : HeatBrushes.Label;
            tab.Label.FontWeight = selected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
            tab.Indicator.Opacity = selected ? 1 : 0;
            tab.Background.Background = selected ? (Brush)Application.Current.Resources["FrozenSelectionBrush"] : null;
        }
        result = new([], "Loading…");
        sectionVisual.Update(name, InspectorVisualSummary.Create(name, result, null));
        status.Text = "Loading…";
        filtered.Clear();
        detail.Text = "";
        page = 0;
        ShowPage();
        active?.Cancel();
        pending = true;
        QueueRefresh();
        if (name == "GPU")
        {
            StartGpuMonitoring();
            _ = ScanGpuResourcesAsync();
        }
    }

    private async Task ScanGpuResourcesAsync()
    {
        if (closed || section != "GPU" || gpuResourceWork is not null) return;
        var work = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        gpuResourceWork = work;
        gpuResources = null;
        gpuResourceVisual.Update(null);
        gpuResourceStatus = "Scanning reported GPU mappings…";
        status.Text = CurrentStatus();
        try
        {
            var snapshot = await GpuResourceCollector.CollectAsync(identity, work.Token);
            if (closed || work.IsCancellationRequested || !ReferenceEquals(gpuResourceWork, work)) return;
            gpuResources = snapshot;
            gpuResourceStatus = snapshot.Degraded ? "GPU mappings incomplete." : "";
            gpuResourceVisual.Update(snapshot);
            if (!result.IsIdentityVerified) gpuResourceVisual.Visibility = Visibility.Collapsed;
            QueueRefresh();
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (!closed && ReferenceEquals(gpuResourceWork, work))
            {
                gpuResourceStatus = $"GPU scan failed: {exception.Message}";
                status.Text = CurrentStatus();
            }
        }
        finally
        {
            if (ReferenceEquals(gpuResourceWork, work))
                gpuResourceWork = null;
            work.Dispose();
        }
    }

    private async void StartGpuMonitoring()
    {
        var work = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        gpuWork = work;
        gpuEngines = new([], "Waiting for GPU engine sample.");
        try
        {
            while (!work.IsCancellationRequested)
            {
                try
                {
                    await ProcessInspector.MonitorGpuEnginesAsync(identity, sample =>
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            if (closed || work.IsCancellationRequested || !ReferenceEquals(gpuWork, work)) return;
                            gpuEngines = sample;
                            if (beforeInspection is null) QueueRefresh();
                        }), work.Token);
                    break;
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    if (closed || !ReferenceEquals(gpuWork, work)) break;
                    gpuEngines = new([], $"GPU engine sampling failed: {exception.Message} Retrying in 10 seconds.");
                    if (beforeInspection is null) QueueRefresh();
                    await Task.Delay(TimeSpan.FromSeconds(10), work.Token);
                }
            }
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(gpuWork, work)) gpuWork = null;
            work.Dispose();
        }
    }

    private async void SetBaseline()
    {
        if (collecting || section is not ("Memory" or "Modules" or "Handles") || beforeInspection is not null) return;
        var requested = section;
        collecting = true;
        setBaseline.IsEnabled = false;
        var input = result;
        status.Text = "Calculating baseline…";
        try
        {
            var baseline = await Task.Run(() =>
                (Memory: requested == "Memory" && InspectorMemoryTotals.TryCapture(input, out var totals) ? totals : null,
                    Modules: requested == "Modules" ? InspectorInventoryComparison.Modules(input) : null,
                    Handles: requested == "Handles" ? InspectorInventoryComparison.Handles(input) : null));
            if (closed || section != requested) return;
            if ((requested == "Memory" && baseline.Memory is null) || (requested == "Modules" && baseline.Modules is null) ||
                (requested == "Handles" && baseline.Handles is null))
            {
                status.Text = "A complete snapshot is required for a baseline. Refresh and try again.";
                return;
            }
            if (requested == "Memory") memoryBaseline = baseline.Memory;
            else if (requested == "Modules") moduleBaseline = baseline.Modules;
            else handleBaseline = baseline.Handles;
            status.Text = "Baseline saved.";
            ToolTipService.SetToolTip(status, "Refresh to compare. Changes are observations, not proof of a leak.");
        }
        catch (Exception exception)
        {
            if (!closed && section == requested) status.Text = $"Baseline failed: {exception.Message}";
        }
        finally
        {
            collecting = false;
            setBaseline.IsEnabled = true;
            if (!closed && pending) QueueRefresh();
        }
    }

    private async void InspectSelected()
    {
        if (closed || collecting || selectedRow is null) return;
        var requested = section;
        var selected = selectedRow;
        collecting = true;
        inspectSelected.IsEnabled = false;
        active = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = active.Token;
        status.Text = "Inspecting selected item…";
        try
        {
            InspectorResult data;
            if (requested == "Threads" && selected?.ThreadCreated is { } created &&
                int.TryParse(selected.Item, out var threadId))
            {
                var evidence = await WaitChainProbe.CollectThreadAsync(new EventThreadIdentity(identity, threadId, created));
                var chain = evidence.Chain;
                var rows = chain.Nodes.Select(node =>
                {
                    if (node.ProcessId == 0) return new InspectorEntry(node.TypeText, node.StatusText);
                    var owner = evidence.Owners.FirstOrDefault(item =>
                        item.Subject.ProcessId == node.ProcessId && item.ThreadId == node.ThreadId);
                    var target = node.ProcessId == identity.ProcessId && node.ThreadId == threadId;
                    var processName = owner?.Subject.Name ?? (target ? identity.Name : "Unavailable");
                    return new InspectorEntry(node.TypeText, node.StatusText,
                        "")
                    {
                        Fields = [node.TypeText, node.StatusText, processName, node.ProcessId.ToString(),
                            node.ThreadId.ToString(), owner is not null || target ? "Verified during probe" : "Unverified"]
                    };
                }).ToList();
                if (chain.Error is not null) rows.Add(new InspectorEntry("Wait chain", "Unavailable", chain.Error)
                    { Fields = ["Wait chain", "Unavailable", "", "", "", "", chain.Error] });
                if (chain.Cycle) rows.Add(new InspectorEntry("Cycle", "Detected") { Fields = ["Cycle", "Detected"] });
                data = new(rows, evidence.Limitation);
            }
            else if (requested == "Memory" && selected?.MemoryRegion is { } region)
                data = await Task.Run(() => ProcessInspector.InspectMemoryRegion(identity, region, token), token);
            else if (requested == "Modules" && selected is not null)
                data = await Task.Run(() => InspectorModuleDetails.Inspect(identity, selected, token), token);
            else return;
            if (!closed && !token.IsCancellationRequested && section == requested &&
                ReferenceEquals(selectedRow, selected))
            {
                beforeInspection = result;
                beforeInspectionPage = page;
                result = data;
                SwitchTable($"{requested}:Inspection");
                back.Visibility = Visibility.Visible;
                inspectSelected.Visibility = Visibility.Collapsed;
                resolveSymbols.Visibility = Visibility.Collapsed;
                inspectStack.Visibility = Visibility.Collapsed;
                setBaseline.Visibility = Visibility.Collapsed;
                page = 0;
                detail.Text = "";
                status.Text = data.Status;
                FilterRows();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            if (!closed && section == requested)
                detail.Text = status.Text = $"Inspection failed: {exception.Message}";
        }
        finally
        {
            active.Dispose();
            active = null;
            collecting = false;
            if (!closed && section == requested) inspectSelected.IsEnabled = CanInspect();
            if (!closed && pending) QueueRefresh();
        }
    }

    private bool CanInspect() => section == "Threads" ? selectedRow?.ThreadCreated is not null
        : section == "Memory" ? selectedRow?.MemoryRegion is not null : section == "Modules" && CanResolveSymbol();

    private bool CanResolveSymbol() =>
        section == "Modules" && selectedRow?.Field(2).StartsWith("0x", StringComparison.OrdinalIgnoreCase) == true;

    private void SetDumpStatus(string text)
    {
        dumpStatus.Text = text;
        dumpStatus.Visibility = Visibility.Visible;
    }

    private async Task CreateDumpAsync()
    {
        if (dumpWork is { } running)
        {
            running.Cancel();
            dumpButton.IsEnabled = false;
            SetDumpStatus("Canceling dump; Windows will stop when it can.");
            return;
        }
        if (closed || dumpDialogOpen || stackConfirmationOpen || ttdDialogOpen) return;
        if (identity.ProcessId == Environment.ProcessId)
        {
            SetDumpStatus("The inspector cannot safely dump its own process.");
            return;
        }
        dumpDialogOpen = true;
        try
        {
            var choices = new ComboBox { Header = "Dump type", HorizontalAlignment = HorizontalAlignment.Stretch };
            choices.Items.Add("Triage — thread stacks and modules");
            choices.Items.Add("Heap — private memory, handles and threads");
            choices.Items.Add("Full memory — all accessible process memory");
            choices.SelectedIndex = 0;
            var content = new StackPanel { Spacing = 12 };
            content.Children.Add(choices);
            content.Children.Add(new TextBlock
            {
                Text = "May pause the process and create large files containing sensitive data.",
                TextWrapping = TextWrapping.Wrap
            });
            var dialog = new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"],
                Title = "Create process dump",
                Content = content,
                PrimaryButtonText = "Choose location",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || closed) return;
            var kind = choices.SelectedIndex switch
            {
                0 => ProcessDumpKind.Triage,
                1 => ProcessDumpKind.Heap,
                2 => ProcessDumpKind.FullMemory,
                _ => throw new InvalidOperationException("Select a dump type.")
            };
            var invalid = System.IO.Path.GetInvalidFileNameChars();
            var name = string.Concat(identity.Name.Select(character => invalid.Contains(character) ? '_' : character));
            var path = NativeFileDialog.Save(WinRT.Interop.WindowNative.GetWindowHandle(this), "Save process dump",
                $"{name}-{identity.ProcessId}-{DateTime.Now:yyyyMMdd-HHmmss}.dmp", "Dump files|*.dmp", "dmp");
            if (path is null || closed) return;
            var work = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            dumpWork = work;
            dumpButton.Content = "Cancel dump";
            SetDumpStatus("Creating dump; the process may pause…");
            try
            {
                await ProcessDump.CaptureAsync(identity, kind, path, work.Token);
                if (!closed) SetDumpStatus($"Dump saved: {path}");
            }
            catch (OperationCanceledException)
            {
                if (!closed) SetDumpStatus("Dump canceled; no dump was saved.");
            }
            catch (Exception exception)
            {
                Trace.WriteLine($"Process dump failed: {exception}");
                if (!closed) SetDumpStatus($"Dump failed: {exception.Message}");
            }
            finally
            {
                dumpWork = null;
                work.Dispose();
                if (!closed)
                {
                    dumpButton.Content = "Create dump";
                    dumpButton.IsEnabled = true;
                }
            }
        }
        catch (Exception exception)
        {
            Trace.WriteLine($"Process dump setup failed: {exception}");
            if (!closed) SetDumpStatus($"Dump failed: {exception.Message}");
        }
        finally { dumpDialogOpen = false; }
    }

    internal async Task CreateDumpFromMenuAsync() => await CreateDumpAsync();

    internal async Task ToggleTtdAsync()
    {
        if (closed || ttdDialogOpen || dumpDialogOpen || stackConfirmationOpen) return;
        var existing = TtdRecording.Find(identity);
        if (existing is not null)
        {
            ttdButton.IsEnabled = false;
            SetTtdStatus("Stopping TTD recording…");
            try { await existing.StopAsync(); }
            catch (Exception exception) { SetTtdStatus($"TTD stop failed: {exception.Message}"); }
            finally { if (!closed) { ttdButton.IsEnabled = true; UpdateTtdState(); } }
            return;
        }
        ttdDialogOpen = true;
        try
        {
            var size = new NumberBox { Header = "Maximum trace size (MB)", Value = 256, Minimum = 1, Maximum = 32768,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };
            var content = new StackPanel { Spacing = 12 };
            content.Children.Add(new TextBlock
            {
                Text = "TTD may slow the process 5–20x or more and capture secrets.\nStops at the size cap; instrumentation remains until exit.",
                TextWrapping = TextWrapping.Wrap
            });
            content.Children.Add(size);
            var dialog = new ContentDialog
            {
                XamlRoot = Content.XamlRoot, Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"],
                Title = "Record time travel trace", Content = content, PrimaryButtonText = "Choose location",
                CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || closed) return;
            if (!double.IsFinite(size.Value) || size.Value < 1 || size.Value > 32768 || size.Value != Math.Truncate(size.Value))
                throw new InvalidOperationException("Enter a whole number between 1 and 32768 MB.");
            var invalid = System.IO.Path.GetInvalidFileNameChars();
            var name = string.Concat(identity.Name.Select(character => invalid.Contains(character) ? '_' : character));
            var path = NativeFileDialog.Save(WinRT.Interop.WindowNative.GetWindowHandle(this), "Save time travel trace",
                $"{name}-{identity.ProcessId}-{DateTime.Now:yyyyMMdd-HHmmss}.run", "Time travel traces|*.run", "run");
            if (path is null || closed) return;
            ttdButton.IsEnabled = false;
            SetTtdStatus("Starting TTD recording…");
            var recording = await TtdRecording.StartAsync(identity, path, (int)size.Value, lifetime.Token);
            if (!closed)
            {
                ObserveTtd(recording);
                if (!recording.Completion.IsCompleted) SetTtdStatus($"Recording TTD: {path}");
            }
        }
        catch (Exception exception)
        {
            Trace.WriteLine($"TTD recording failed: {exception}");
            if (!closed) SetTtdStatus($"TTD failed: {exception.Message}");
        }
        finally
        {
            ttdDialogOpen = false;
            if (!closed) { ttdButton.IsEnabled = true; UpdateTtdState(); }
        }
    }

    private void SetTtdStatus(string text)
    {
        ttdStatus.Text = text;
        ttdStatus.Visibility = Visibility.Visible;
    }

    private void UpdateTtdState()
    {
        var recording = TtdRecording.Find(identity);
        ttdButton.Content = recording is null ? "Record TTD" : "Stop TTD";
        if (recording is not null && !ReferenceEquals(observedTtd, recording))
        {
            ObserveTtd(recording);
            SetTtdStatus($"Recording TTD: {recording.Path}");
        }
    }

    private async void ObserveTtd(TtdRecording recording)
    {
        observedTtd = recording;
        try
        {
            await recording.Completion;
            if (!closed && ReferenceEquals(observedTtd, recording))
                SetTtdStatus($"TTD trace saved: {recording.Path}. Instrumentation remains until the process exits.");
        }
        catch (Exception exception)
        {
            Trace.WriteLine($"TTD recording failed: {exception}");
            if (!closed && ReferenceEquals(observedTtd, recording)) SetTtdStatus($"TTD failed: {exception.Message}");
        }
        finally { if (!closed && ReferenceEquals(observedTtd, recording)) UpdateTtdState(); }
    }

    private async Task ConfirmStackAsync()
    {
        if (closed || collecting || stackConfirmationOpen || dumpDialogOpen || ttdDialogOpen || section != "Threads" || selectedRow?.ThreadCreated is null) return;
        var selected = selectedRow;
        symbolWork?.Cancel();
        stackConfirmationOpen = true;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"],
                Title = "Capture thread stack?",
                Content = "Snapshot pauses the process and may double its commit memory.\nIf quota is exceeded, only the selected thread is paused; module data may change.\nMissing symbols download if enabled.",
                PrimaryButtonText = "Capture",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close
            };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary && !closed && section == "Threads" &&
                ReferenceEquals(selectedRow, selected))
                await InspectExtraAsync(stack: true);
        }
        finally
        {
            stackConfirmationOpen = false;
            if (!closed && beforeInspection is null) StartThreadSymbolResolution();
        }
    }

    private async Task InspectExtraAsync(bool stack)
    {
        if (closed || collecting || beforeInspection is not null || selectedRow is null ||
            (stack ? section != "Threads" || selectedRow.ThreadCreated is null : !CanResolveSymbol())) return;
        var selected = selectedRow;
        var requested = section;
        collecting = true;
        resolveSymbols.IsEnabled = false;
        inspectStack.IsEnabled = false;
        inspectSelected.IsEnabled = false;
        active = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = active.Token;
        var symbols = symbolSettings();
        status.Text = stack ? "Capturing process snapshot and thread stack…" :
            symbols?.DownloadSymbols == true ? "Resolving symbols; downloads may take time…" : "Resolving local symbols…";
        try
        {
            var data = stack ? await InspectorSymbols.StackAsync(identity, selected, token, symbols) :
                await InspectorSymbols.ResolveAsync(identity, selected, requested == "Modules", token, symbols);
            if (!closed && !token.IsCancellationRequested && section == requested && ReferenceEquals(selectedRow, selected))
            {
                beforeInspection = result;
                beforeInspectionPage = page;
                result = data;
                SwitchTable(stack ? "Threads:Stack" : "Symbols:Inspection");
                back.Visibility = Visibility.Visible;
                inspectSelected.Visibility = Visibility.Collapsed;
                resolveSymbols.Visibility = Visibility.Collapsed;
                inspectStack.Visibility = Visibility.Collapsed;
                setBaseline.Visibility = Visibility.Collapsed;
                page = 0;
                detail.Text = "";
                status.Text = data.Status;
                FilterRows();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            if (!closed && section == requested) status.Text = $"Inspection failed: {exception.Message}";
        }
        finally
        {
            active.Dispose();
            active = null;
            collecting = false;
            if (!closed && section == requested)
            {
                resolveSymbols.IsEnabled = beforeInspection is null && CanResolveSymbol();
                inspectStack.IsEnabled = beforeInspection is null && section == "Threads" && selectedRow?.ThreadCreated is not null;
                inspectSelected.IsEnabled = beforeInspection is null && CanInspect();
            }
            if (!closed && pending && beforeInspection is null) QueueRefresh();
        }
    }

    private void CancelHandleResolution()
    {
        handleResolutionVersion++;
        handleWork?.Cancel();
        handleWork = null;
    }

    private void StartHandleResolution()
    {
        if (closed || collecting || section != "Handles" || beforeInspection is not null || handleWork is not null) return;
        var unresolved = result.Rows.Where(row => row.HandleObject is not null && row.Field(3).Length == 0).ToArray();
        if (unresolved.Length == 0) return;
        var visible = filtered.Skip(page * PageSize).Take(PageSize)
            .Select(row => (row.Item, row.HandleObject)).ToHashSet();
        var ordered = unresolved.OrderByDescending(row => visible.Contains((row.Item, row.HandleObject))).ToArray();
        var work = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        handleWork = work;
        var version = ++handleResolutionVersion;
        _ = ResolveHandlesAsync(ordered, work, version);
    }

    private async Task ResolveHandlesAsync(InspectorEntry[] rows, CancellationTokenSource work, long version)
    {
        try
        {
            var pendingRows = new Queue<InspectorEntry>(rows);
            var replacements = new Dictionary<(string, ulong?), InspectorEntry>();
            var lastUpdate = Stopwatch.StartNew();
            var updated = false;
            while (pendingRows.Count > 0)
            {
                var batch = new List<InspectorEntry>(Math.Min(PageSize, pendingRows.Count));
                while (batch.Count < PageSize && pendingRows.TryDequeue(out var row)) batch.Add(row);
                var data = await Task.Run(() => ProcessInspector.ResolveHandleNames(identity, batch, work.Token), work.Token);
                if (closed || work.IsCancellationRequested || version != handleResolutionVersion || section != "Handles") return;
                if (data.Rows.Count == 0)
                {
                    status.Text = data.Status;
                    return;
                }
                foreach (var row in data.Rows) replacements[(row.Item, row.HandleObject)] = row;
                var deferred = data.Rows.Where(row => row.Field(3) == "Not attempted (time budget)").ToArray();
                if (deferred.Length < batch.Count)
                    foreach (var row in deferred) pendingRows.Enqueue(row);
                else if (deferred.Length > 0)
                {
                    result = result with { Rows = result.Rows.Select(row => replacements.GetValueOrDefault((row.Item, row.HandleObject), row)).ToArray() };
                    status.Text = "Handle name resolution stopped: the time budget was exhausted before any handle could be queried.";
                    FilterRows();
                    return;
                }
                if (!updated || pendingRows.Count == 0 || lastUpdate.ElapsedMilliseconds >= 500)
                {
                    result = result with { Rows = result.Rows.Select(row => replacements.GetValueOrDefault((row.Item, row.HandleObject), row)).ToArray() };
                    replacements.Clear();
                    status.Text = pendingRows.Count == 0
                        ? $"Handle names resolved automatically. {data.Status}"
                        : $"Resolving handle names automatically: {rows.Length - pendingRows.Count:N0} of {rows.Length:N0}. {data.Status}";
                    FilterRows();
                    updated = true;
                    lastUpdate.Restart();
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            if (!closed && version == handleResolutionVersion && section == "Handles")
                status.Text = $"Automatic handle name resolution failed: {exception.Message}";
        }
        finally
        {
            if (ReferenceEquals(handleWork, work)) handleWork = null;
            work.Dispose();
        }
    }

    private async void QueueRefresh()
    {
        if (closed) return;
        if (collecting) { pending = true; return; }
        if (section == "Handles") CancelHandleResolution();
        collecting = true;
        pending = false;
        lastRefresh = DateTime.UtcNow;
        var requested = section;
        var sample = latest();
        if (sample is not null && (sample.Row.ProcessId != identity.ProcessId || sample.Row.CreateTime != identity.CreateTime))
            sample = null;
        var processes = requested == "Family" ? latestProcesses() : null;
        if (sample is not null && timeline.Add(sample))
        {
            if (requested == "Overview") overviewGraph.Update(timeline.Snapshot());
            if (requested == "Performance") performanceGraph.Update(timeline.Snapshot());
            if (requested == "GPU") gpuGraph.Update(timeline.Snapshot());
        }
        var history = requested == "Performance" ? timeline.Snapshot() : null;
        var baseline = memoryBaseline;
        var savedModules = moduleBaseline;
        var savedHandles = handleBaseline;
        active = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = active.Token;
        status.Text = $"Loading {requested.ToLowerInvariant()}…";
        try
        {
            var collected = await Task.Run(() =>
            {
                var data = history is not null ? ProcessTimeline.Describe(history)
                    : ProcessInspector.Collect(identity, requested, sample?.Row, threads, token, processes);
                if (requested == "Memory" && baseline is not null && InspectorMemoryTotals.TryCapture(data, out var current))
                {
                    var changes = baseline.Compare(current);
                    data = data with
                    {
                        Rows = changes.Concat(data.Rows).ToArray(),
                        Status = data.Status + " Compared with the saved baseline; changes are not proof of a leak."
                    };
                }
                if (requested == "Modules" && savedModules is not null && InspectorInventoryComparison.Modules(data) is { } modules)
                {
                    var changes = savedModules.Compare(modules);
                    data = data with { Rows = changes.Rows.Concat(data.Rows).ToArray(), Status = data.Status + " " + changes.Status };
                }
                if (requested == "Handles" && savedHandles is not null && InspectorInventoryComparison.Handles(data) is { } handles)
                {
                    var changes = savedHandles.Compare(handles);
                    data = data with { Rows = changes.Rows.Concat(data.Rows).ToArray(), Status = data.Status + " " + changes.Status };
                }
                return (Data: data, Summary: InspectorVisualSummary.Create(requested, data, sample, history),
                    Breakdown: InspectorVisualBreakdown.Create(requested, data));
            }, token);
            if (!closed && !token.IsCancellationRequested && section == requested)
            {
                var data = collected.Data;
                sectionVisual.Update(requested, collected.Summary, collected.Breakdown);
                if (requested == "Threads")
                {
                    UpdateSymbolSettings();
                    PruneThreadSymbols(data.Rows);
                    data = data with { Rows = DecorateThreadSymbols(data.Rows) };
                }
                if (requested == "GPU" && data.IsIdentityVerified)
                    data = data with { Rows = data.Rows.Concat(gpuEngines.Rows).ToArray() };
                if (requested == "GPU")
                    gpuResourceVisual.Visibility = data.IsIdentityVerified && gpuResources is not null
                        ? Visibility.Visible : Visibility.Collapsed;
                result = data;
                if (requested == "Memory") MemoryTypeTable().SetRows(data.MemoryTypes);
                if (requested is "Threads" or "Memory" or "Modules" && selectedRow is { } selected)
                {
                    selectedRow = data.Rows.FirstOrDefault(row => requested switch
                    {
                        "Threads" => row.Item == selected.Item && row.ThreadCreated == selected.ThreadCreated,
                        "Memory" => row.MemoryRegion is not null && row.MemoryRegion == selected.MemoryRegion,
                        _ => row.Item == selected.Item && row.Field(2) == selected.Field(2) &&
                            string.Equals(row.Field(1), selected.Field(1), StringComparison.OrdinalIgnoreCase)
                    });
                    if (selectedRow is null)
                    {
                        table.ClearSelection();
                        detail.Text = "";
                        inspectSelected.IsEnabled = false;
                        resolveSymbols.IsEnabled = false;
                        inspectStack.IsEnabled = false;
                    }
                    else detail.Text = DescribeRow(requested, selectedRow);
                }
                status.Text = CurrentStatus();
                FilterRows();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            if (!closed && section == requested)
            {
                result = new([], $"Collection failed: {exception.Message}");
                sectionVisual.Update(requested, InspectorVisualSummary.Create(requested, result, null));
                status.Text = result.Status;
                FilterRows();
            }
        }
        finally
        {
            active.Dispose();
            active = null;
            collecting = false;
            if (!closed && section == "Handles") StartHandleResolution();
            if (!closed && pending) QueueRefresh();
        }
    }

    private DataTable MemoryTypeTable()
    {
        if (memoryTypeTable is not null) return memoryTypeTable;
        TableColumn Bytes(string header, Func<MemoryTypeSummary, long> value, string? tip = null) =>
            TableColumn.Of<MemoryTypeSummary>(header, 110, row => ByteUnits.Size(value(row)), row => value(row), toolTip: tip);
        memoryTypeTable = new DataTable("process-inspector-memory-types",
        [
            TableColumn.Of<MemoryTypeSummary>("Type", 120, row => row.Type, row => Array.IndexOf(ProcessMemoryMapOrder, row.Type), alignRight: false,
                toolTip: "Click a type to filter the regions below", markerBrush: row => sectionVisual.MarkerBrush(row.Type)),
            Bytes("Size", row => row.Size, "Reserved and committed address space"),
            Bytes("Committed", row => row.Committed),
            Bytes("Working set", row => row.WorkingSet, "Resident in RAM"),
            Bytes("Private WS", row => row.PrivateWorkingSet, "Resident and owned by this process only"),
            Bytes("Shareable WS", row => row.ShareableWorkingSet, "Resident and shareable with other processes"),
            Bytes("Shared WS", row => row.SharedWorkingSet, "Resident and currently mapped by another process too"),
            TableColumn.Of<MemoryTypeSummary>("Blocks", 80, row => row.Blocks.ToString("N0"), row => row.Blocks),
        ], row => ((MemoryTypeSummary)row).Type, sortColumn: 0, sortDescending: false, maximumRows: 16)
        {
            EmptyMessage = "Memory types unavailable.",
            MaxHeight = 230,
        };
        memoryTypeTable.RowTapped += row =>
        {
            var type = ((MemoryTypeSummary)row).Type;
            memoryTypeFilter = type == "Total" || type == memoryTypeFilter ? null : type;
            status.Text = memoryTypeFilter is null ? result.Status : $"Showing {memoryTypeFilter.ToLowerInvariant()} regions; click it again to show all.";
            page = 0;
            FilterRows();
        };
        return memoryTypeTable;
    }

    private static readonly string[] ProcessMemoryMapOrder = ["Image", "Mapped file", "Shareable", "Heap", "Stack", "Private data", "Total"];

    private void FilterRows()
    {
        if (closed) return;
        revision++;
        filterPending = true;
        if (!filtering) ApplyFilter();
    }

    private async void ApplyFilter()
    {
        if (closed || filtering || !filterPending) return;
        filtering = true;
        filterPending = false;
        var version = revision;
        var input = result.Rows;
        var query = search.Text.Trim();
        var sortIndex = sortColumn;
        var descending = sortDescending;
        var view = tableView;
        var columnCount = Columns(view).Length;
        var typeFilter = view == "Memory" ? memoryTypeFilter : null;
        try
        {
            var rows = await Task.Run(() =>
            {
                var matches = input.Where(row => (typeFilter is null || (row.MemoryRegion is not null && row.Field(3) == typeFilter)) && (query.Length == 0 ||
                    Enumerable.Range(0, columnCount).Any(index => DisplayField(view, row, index).Contains(query, StringComparison.OrdinalIgnoreCase))));
                var keyed = matches.Select(row => (Row: row, Key: SortKey(view, row, sortIndex)));
                var ordered = keyed.OrderBy(entry => entry.Key is null);
                var sorted = descending ? ordered.ThenByDescending(entry => entry.Key)
                    : ordered.ThenBy(entry => entry.Key);
                return sorted.ThenBy(entry => entry.Row.Item, StringComparer.Ordinal).Select(entry => entry.Row).ToList();
            });
            if (!closed && version == revision)
            {
                filtered = rows;
                page = Math.Min(page, Math.Max(0, (rows.Count - 1) / PageSize));
                ShowPage();
            }
        }
        catch (Exception exception)
        {
            if (!closed && version == revision) status.Text = $"Filter failed: {exception.Message}";
        }
        finally
        {
            filtering = false;
            if (!closed && filterPending) ApplyFilter();
        }
    }

    private void ShowPage()
    {
        table.SetRows(filtered.Skip(page * PageSize).Take(PageSize));
        var count = filtered.Count;
        pages.Text = count == 0 ? "0 results" : $"{page * PageSize + 1}–{Math.Min((page + 1) * PageSize, count)} of {count}";
        previous.IsEnabled = page > 0;
        next.IsEnabled = (page + 1) * PageSize < count;
        if (section == "Threads" && beforeInspection is null) StartThreadSymbolResolution();
        if (section == "Handles" && beforeInspection is null) StartHandleResolution();
    }

    private readonly record struct ThreadSymbolKey(string ThreadId, long Created, ulong Address);
    private sealed record ThreadSymbol(string Module, string Name, string Offset, string Status, DateTime SampledAt);

    private static ThreadSymbolKey? SymbolKey(InspectorEntry row)
    {
        var address = row.Field(8);
        return row.ThreadCreated is { } created && address.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            ulong.TryParse(address.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value) && value != 0
            ? new(row.Item, created, value) : null;
    }

    private bool UpdateSymbolSettings()
    {
        var settings = symbolSettings();
        if (threadSymbolSettingsInitialized && ReferenceEquals(threadSymbolSettings, settings)) return false;
        threadSymbolSettingsInitialized = true;
        threadSymbolSettings = settings;
        symbolWork?.Cancel();
        threadSymbols.Clear();
        threadSymbolSession = new();
        return true;
    }

    private void PruneThreadSymbols(IReadOnlyList<InspectorEntry> rows)
    {
        var present = rows.Select(SymbolKey).Where(key => key.HasValue).Select(key => key!.Value).ToHashSet();
        var cutoff = DateTime.UtcNow.AddMinutes(-5);
        foreach (var key in threadSymbols.Where(pair => !present.Contains(pair.Key) || pair.Value.SampledAt < cutoff)
            .Select(pair => pair.Key).ToArray())
            threadSymbols.Remove(key);
    }

    private IReadOnlyList<InspectorEntry> DecorateThreadSymbols(IReadOnlyList<InspectorEntry> rows) =>
        rows.Select(row =>
        {
            var fields = new string[15];
            Array.Fill(fields, "");
            if (row.Fields is { } original)
                for (var index = 0; index < Math.Min(original.Count, 10); index++) fields[index] = original[index];
            var key = SymbolKey(row);
            if (key is { } current && threadSymbols.TryGetValue(current, out var symbol))
            {
                fields[10] = symbol.Name;
                fields[11] = symbol.Offset;
                fields[12] = symbol.Status;
                fields[13] = symbol.SampledAt.ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture);
                fields[14] = symbol.Module;
            }
            else fields[10] = key is null ? "Unavailable" : "Resolving…";
            return row with { Fields = fields };
        }).ToArray();

    private void ApplyThreadSymbols()
    {
        if (closed || section != "Threads" || beforeInspection is not null) return;
        result = result with { Rows = DecorateThreadSymbols(result.Rows) };
        if (!collecting && !stackConfirmationOpen && selectedRow is { } selected)
        {
            selectedRow = result.Rows.FirstOrDefault(row => SymbolKey(row) == SymbolKey(selected) && row.Item == selected.Item);
            if (selectedRow is not null) detail.Text = DescribeRow("Threads", selectedRow);
        }
        FilterRows();
    }

    private async void StartThreadSymbolResolution()
    {
        if (closed || section != "Threads" || beforeInspection is not null || stackConfirmationOpen || symbolWork is not null) return;
        if (UpdateSymbolSettings())
        {
            result = result with { Rows = DecorateThreadSymbols(result.Rows) };
            FilterRows();
            return;
        }
        var candidates = filtered.Skip(page * PageSize).Take(PageSize)
            .Select(row => (Row: row, Key: SymbolKey(row)))
            .Where(item => item.Key is { } key && !threadSymbols.ContainsKey(key))
            .GroupBy(item => item.Key!.Value.Address).ToArray();
        if (candidates.Length == 0) return;

        var settings = threadSymbolSettings;
        var session = threadSymbolSession;
        var worker = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        symbolWork = worker;
        var token = worker.Token;
        var lastUpdate = Stopwatch.StartNew();
        var completed = 0;
        try
        {
            foreach (var group in candidates)
            {
                token.ThrowIfCancellationRequested();
                var first = group.First();
                InspectorResult resolved;
                try
                {
                    resolved = await InspectorSymbols.ResolveAsync(identity, first.Row, false, token, settings, session);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    resolved = new([], "Symbol lookup failed: " + exception.Message);
                }
                token.ThrowIfCancellationRequested();
                var item = resolved.Rows.FirstOrDefault();
                var symbol = new ThreadSymbol(item?.Field(1) ?? "", item?.Field(2) ?? "Unavailable", item?.Field(3) ?? "",
                    resolved.Status, DateTime.UtcNow);
                foreach (var candidate in item is null ? group.Take(1) : group)
                    threadSymbols[candidate.Key!.Value] = symbol;
                if (++completed % 8 == 0 || lastUpdate.ElapsedMilliseconds >= 300)
                {
                    ApplyThreadSymbols();
                    lastUpdate.Restart();
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(symbolWork, worker)) symbolWork = null;
            worker.Dispose();
            if (!closed && section == "Threads" && beforeInspection is null)
            {
                ApplyThreadSymbols();
                StartThreadSymbolResolution();
            }
        }
    }
}
