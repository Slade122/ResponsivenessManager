using ResponsivenessManager.Services;
using System.Diagnostics;
using System.Globalization;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using ResponsivenessManager.Controls;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Improvements;
using ResponsivenessManager.Core.Recording;
using ResponsivenessManager.Core.ResourceMonitor;
using ResponsivenessManager.ViewModels;
using Windows.Foundation;
using Windows.UI;

namespace ResponsivenessManager;

/// <summary>
/// Resource pages share a collector lifecycle and process selection.
/// Collectors run only while a resource page is visible.
/// </summary>
public sealed partial class MainWindow
{
    private const int MonitorTab = 5;
    private static readonly TimeSpan AverageCpuWindow = TimeSpan.FromSeconds(60);

    private const int CpuPage = 0, MemoryPage = 1, DiskPage = 2, NetworkPage = 3, DriversPage = 4, GpuPage = 5, ServicesPage = 6;
    private static readonly int[] MonitorNavigationOrder = [CpuPage, MemoryPage, GpuPage, DiskPage, NetworkPage, ServicesPage, DriversPage];

    private static readonly (string Label, Color Accent, string[] Views)[] MonitorPages =
    [
        ("CPU", ThemePalette.SeriesRose3, ["Usage"]),
        ("Memory", ThemePalette.SeriesPurple2, ["Usage", "Kernel pool"]),
        ("Storage", ThemePalette.SeriesNeutral2, ["Usage", "Files"]),
        ("Network", ThemePalette.SeriesTeal1, ["Usage", "Endpoints", "TCP connections", "Listening ports"]),
        ("Drivers", ThemePalette.SeriesOrange3, ["Interrupts", "Loaded drivers", "File-system filters"]),
        ("GPU", ThemePalette.SeriesCyan3, ["Usage"]),
        ("Services", ThemePalette.SeriesCyan4, ["Services"]),
    ];

    private readonly List<FrameworkElement> monitorPages = [];
    private readonly Dictionary<int, NavigationButton> monitorNavigation = [];
    private readonly TextBlock monitorPageTitle = new() { FontSize = ResponsivenessManager.Services.Ui.FontSize(20), FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly List<List<(TextBlock Label, Border Background, FrameworkElement View)>> monitorViewTabs = [];
    private readonly int[] monitorViews = new int[MonitorPages.Length];
    private readonly List<(DataTable Table, string Message)> monitorFilteredTables = [];
    private readonly HashSet<int> monitorSelection = [];
    private readonly Dictionary<int, (long CreateTime, Queue<(long Milliseconds, double Cpu, double Seconds)> Samples)> cpuHistory = [];
    private readonly Dictionary<int, string> monitorDescriptions = [];
    private readonly NetworkTableCollector networkTables = new();
    private SystemCountersCollector? systemCounters;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? monitorTimer;
    private Task? monitorTask;
    private int monitorPage;
    private long nextServicesRead, nextNetworkRead, nextPoolsRead;
    private bool monitorDetailsDirty = true;
    private MonitorData monitorData = MonitorData.Empty;

    private DataTable services = null!;
    private TextBox servicesSearch = null!;
    private DataTable diskActivity = null!;
    private DataTable memoryTechnicalUses = null!, poolTags = null!;
    private MonitorSection poolTagSection = null!;
    private PhysicalMemoryScan? memoryScan;
    private Task? memoryScanTask;
    private Button memoryScanButton = null!;
    private DataTable networkActivity = null!, tcpConnections = null!, listeningPorts = null!;
    private MonitorSection servicesSection = null!;
    private MonitorSection diskActivitySection = null!;
    private MonitorSection networkActivitySection = null!, tcpSection = null!, listeningSection = null!;
    private TextBlock monitorSelectionText = null!;
    private TextBlock monitorCounterStatus = null!;
    private Button monitorClearButton = null!;

    private sealed record MonitorProcess(ProcessRow Row, string Description, string Status, double? AverageCpu,
        double? ReadBytes, double? WriteBytes, double? SendBytes, double? ReceiveBytes)
    {
        public string Key => Row.ProcessId.ToString(CultureInfo.InvariantCulture);
    }

    private sealed record MonitorData(SystemCounters? Counters, IReadOnlyList<ServiceRow> Services,
        IReadOnlyList<TcpConnectionRow> Connections, IReadOnlyList<ListeningPortRow> Listening)
    {
        public static readonly MonitorData Empty = new(null, [], [], []);
        public IReadOnlyList<string> NetworkErrors { get; init; } = [];
        public string? ServiceError { get; init; }
        public DriverInventorySnapshot DriverInventory { get; init; } = DriverInventorySnapshot.Empty;
        public IReadOnlyList<PoolTagRow> PoolTags { get; init; } = [];
        public string? PoolTagCatalogProblem { get; init; }
    }

    // ---- Construction ----

    private void BuildMonitorNavigation()
    {
        foreach (var page in MonitorNavigationOrder)
        {
            var (label, accent, _) = MonitorPages[page];
            var item = CreateNavigationButton(label, accent, "Resource" + label, () => OpenMonitorPage(page));
            monitorNavigation.Add(page, item);
            TabStrip.Children.Add(item.Button);
        }
    }

    private void OpenMonitorPage(int page)
    {
        SelectMonitorPage(page);
        SelectTab(MonitorTab);
    }

    private void MonitorPageMenu_Click(object sender, RoutedEventArgs e) =>
        OpenMonitorPage(int.Parse((string)((FrameworkElement)sender).Tag, CultureInfo.InvariantCulture));

    private void UpdateMonitorNavigation()
    {
        foreach (var (page, item) in monitorNavigation)
            SetNavigationSelected(item, currentTab == MonitorTab && monitorPage == page);
    }

    private void BuildMonitor()
    {
        MonitorView.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        MonitorView.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        MonitorView.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var strip = new Grid { Padding = new Thickness(12, 8, 12, 8), BorderBrush = (Brush)Application.Current.Resources["GridLineBrush"], BorderThickness = new Thickness(0, 0, 0, 1) };
        strip.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        strip.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(monitorPageTitle, "ResourcePageTitle");
        strip.Children.Add(monitorPageTitle);
        var selectionPanel = new Grid { ColumnSpacing = 10, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        selectionPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        selectionPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        monitorSelectionText = new TextBlock
        {
            FontSize = ResponsivenessManager.Services.Ui.FontSize(12),
            Foreground = HeatBrushes.Label,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextAlignment = TextAlignment.Right,
        };
        monitorClearButton = new Button { Content = "Clear selection", Style = (Style)Application.Current.Resources["FlatButtonStyle"], Visibility = Visibility.Collapsed };
        monitorClearButton.Click += (_, _) => SetMonitorSelection([]);
        selectionPanel.Children.Add(monitorSelectionText);
        Grid.SetColumn(monitorClearButton, 1);
        selectionPanel.Children.Add(monitorClearButton);
        Grid.SetColumn(selectionPanel, 1);
        strip.Children.Add(selectionPanel);
        MonitorView.Children.Add(strip);
        monitorCounterStatus = new TextBlock
        {
            Margin = new Thickness(12, 4, 12, 4),
            FontSize = ResponsivenessManager.Services.Ui.FontSize(12),
            TextWrapping = TextWrapping.Wrap,
            Foreground = HeatBrushes.Label,
            Visibility = Visibility.Collapsed,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(monitorCounterStatus, "MonitorCounterStatus");
        Grid.SetRow(monitorCounterStatus, 1);
        MonitorView.Children.Add(monitorCounterStatus);

        BuildMonitorTables();
        BuildMonitorGpu();
        var views = new FrameworkElement[][]
        {
            [BuildCpuUsageView()],
            [BuildMemoryUsageView(), BuildMemoryPoolView()],
            [BuildStorageUsageView(), BuildStorageFilesView()],
            [BuildNetworkUsageView(),
                BuildNetworkTableView(1, networkActivity, networkActivitySection, "NetworkEndpoints", "endpoints"),
                BuildNetworkTableView(2, tcpConnections, tcpSection, "NetworkConnections", "connections"),
                BuildNetworkTableView(3, listeningPorts, listeningSection, "NetworkPorts", "ports")],
            [BuildDriverInterruptsView(), BuildLoadedDriversView(), BuildFileSystemFiltersView()],
            [BuildGpuUsageView()],
            [BuildServicesView()],
        };
        var pages = views.Select((pageViews, index) => BuildMonitorViews(index, pageViews)).ToArray();

        for (var index = 0; index < MonitorPages.Length; index++)
        {
            Grid.SetRow(pages[index], 2);
            MonitorView.Children.Add(pages[index]);
            monitorPages.Add(pages[index]);
        }

        SelectMonitorPage(0);
        UpdateSelectionText();
    }

    /// <summary>Second-level strip: one table (or closely related pair) per view instead of stacking them.</summary>
    private Grid BuildMonitorViews(int page, FrameworkElement[] views)
    {
        var grid = new Grid { Visibility = Visibility.Collapsed };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var strip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Padding = new Thickness(10, 6, 10, 6) };
        strip.Visibility = views.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        grid.Children.Add(strip);
        var tabs = new List<(TextBlock, Border, FrameworkElement)>();
        for (var index = 0; index < views.Length; index++)
        {
            var name = MonitorPages[page].Views[index];
            var text = new TextBlock { Text = name, FontSize = ResponsivenessManager.Services.Ui.FontSize(12), Foreground = HeatBrushes.Label };
            var background = new Border { CornerRadius = new CornerRadius(4), Padding = new Thickness(10, 4, 10, 4), Child = text };
            var button = new Button { Content = background, Style = (Style)Application.Current.Resources["TabButtonStyle"], Tag = index };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, $"{MonitorPages[page].Label} {name}");
            button.Click += (sender, _) => { monitorViews[page] = (int)((Button)sender).Tag; SelectMonitorPage(page); };
            strip.Children.Add(button);
            Grid.SetRow(views[index], 1);
            grid.Children.Add(views[index]);
            tabs.Add((text, background, views[index]));
        }

        monitorViewTabs.Add(tabs);
        return grid;
    }

    private bool Showing(int page, int view) => monitorPage == page && monitorViews[page] == view;

    private void BuildMonitorTables()
    {
        TableColumn ImageOf<T>(Func<T, int> processId) => TableColumn.Of<T>("Image", 170, row => NameOf(processId(row)), row => NameOf(processId(row)), alignRight: false);
        TableColumn PidOf<T>(Func<T, int> processId) => TableColumn.Of<T>("PID", 70, row => processId(row).ToString(CultureInfo.InvariantCulture), row => processId(row));
        TableColumn[] fileColumns() =>
        [
            ImageOf<FileActivityRow>(row => row.ProcessId), PidOf<FileActivityRow>(row => row.ProcessId),
            TableColumn.Of<FileActivityRow>("Disk", 65, row => row.DiskNumber?.ToString(CultureInfo.InvariantCulture) ?? "--", row => row.DiskNumber),
            TableColumn.Of<FileActivityRow>("File", 0, row => row.File, alignRight: false),
            TableColumn.Of<FileActivityRow>("Read", 120, row => Rate(row.ReadBytesPerSecond), row => row.ReadBytesPerSecond),
            TableColumn.Of<FileActivityRow>("Write", 120, row => Rate(row.WriteBytesPerSecond), row => row.WriteBytesPerSecond),
            TableColumn.Of<FileActivityRow>("Total", 120, row => Rate(row.TotalBytesPerSecond), row => row.TotalBytesPerSecond),
            TableColumn.Of<FileActivityRow>("I/O Priority", 100, row => row.Priority, alignRight: false),
            TableColumn.Of<FileActivityRow>("Response Time (ms)", 150, row => Decimal(row.ResponseMs), row => row.ResponseMs,
                row => HeatBrushes.For(Heat.DiskLatency, row.ResponseMs), toolTip: "Mean completion time of this file's disk I/O"),
        ];
        TableColumn[] endpointColumns() =>
        [
            ImageOf<EndpointActivityRow>(row => row.ProcessId), PidOf<EndpointActivityRow>(row => row.ProcessId),
            TableColumn.Of<EndpointActivityRow>("Address", 0, row => row.Address, alignRight: false),
            TableColumn.Of<EndpointActivityRow>("Send", 130, row => Rate(row.SendBytesPerSecond), row => row.SendBytesPerSecond),
            TableColumn.Of<EndpointActivityRow>("Receive", 130, row => Rate(row.ReceiveBytesPerSecond), row => row.ReceiveBytesPerSecond),
            TableColumn.Of<EndpointActivityRow>("Total", 130, row => Rate(row.TotalBytesPerSecond), row => row.TotalBytesPerSecond),
        ];

        diskActivity = Table("monitor.diskActivity", fileColumns(), row => $"{((FileActivityRow)row).DiskNumber}|{((FileActivityRow)row).ProcessId}|{((FileActivityRow)row).File}", 6, "No disk activity in the last minute.");
        networkActivity = Table("monitor.networkActivity", endpointColumns(), row => $"{((EndpointActivityRow)row).ProcessId}|{((EndpointActivityRow)row).Address}", 5, "No network activity in the last minute.");

        services = Table("monitor.services",
        [
            TableColumn.Of<ServiceRow>("Name", 190, row => row.Name, alignRight: false, toolTip: "Windows service key name"),
            TableColumn.Of<ServiceRow>("PID", 70, row => row.ProcessId > 0 ? row.ProcessId.ToString(CultureInfo.InvariantCulture) : "", row => row.ProcessId),
            TableColumn.Of<ServiceRow>("Display name", 0, row => row.DisplayName, alignRight: false),
            TableColumn.Of<ServiceRow>("Status", 100, row => row.Status, alignRight: false),
            TableColumn.Of<ServiceRow>("Group", 160, row => row.Group, alignRight: false),
            TableColumn.Of<ServiceRow>("Host CPU", 100, row => row.ProcessId > 0 ? Percent(CpuOf(row.ProcessId)) : "", row => row.ProcessId > 0 ? CpuOf(row.ProcessId) : null,
                row => HeatBrushes.For(Heat.ProcessCpu, row.ProcessId > 0 ? CpuOf(row.ProcessId) : null), toolTip: "CPU of the hosting process (shared by every service in it)"),
        ], row => ((ServiceRow)row).Name, 3, "No services.");
        services.PinToTop = row => ((ServiceRow)row).Status == "Running";
        services.RowToolTip = row =>
        {
            var service = (ServiceRow)row;
            return service.DisplayName + (service.Description.Length > 0 ? "\n" + service.Description : "");
        };

        memoryTechnicalUses = Table("monitor.memoryTechnicalUses",
        [
            TableColumn.Of<PhysicalMemoryPfnRow>("Page use", 0, row => row.Use, row => row.Use, alignRight: false,
                markerBrush: row => MemoryPfnBrushes.GetValueOrDefault(row.Use, MemoryAllocationBrushes[3])),
            TableColumn.Of<PhysicalMemoryPfnRow>("Total", 105, row => Size(row.TotalBytes), row => row.TotalBytes,
                toolTip: "Category total, or the separate zeroed/free/bad-page list total. Separate list rows do not invent Active or other per-use state values."),
            TableColumn.Of<PhysicalMemoryPfnRow>("RAM %", 85, row => MemorySharePercent(row) is { } share ? Percent(share) : "--", row => row.TotalBytes,
                toolTip: "Category total divided by all physical bytes in this same PFN snapshot, including zeroed/free/bad lists in the denominator."),
            TableColumn.Of<PhysicalMemoryPfnRow>("In use", 110, row => Size(row.InUseBytes), row => row.InUseBytes,
                toolTip: "Active + Transition bytes. Excludes standby, modified, zeroed, free and bad-page lists."),
            TableColumn.Of<PhysicalMemoryPfnRow>("Active", 110, row => Size(row.ActiveBytes), row => row.ActiveBytes,
                toolTip: "Active/valid physical pages assigned to this use."),
            TableColumn.Of<PhysicalMemoryPfnRow>("Standby", 110, row => Size(row.StandbyBytes), row => row.StandbyBytes,
                toolTip: "Reusable cached physical pages."),
            TableColumn.Of<PhysicalMemoryPfnRow>("Modified", 110, row => Size(row.ModifiedBytes), row => row.ModifiedBytes,
                toolTip: "Modified and modified-no-write page lists; not immediately reusable."),
            TableColumn.Of<PhysicalMemoryPfnRow>("Transition", 110, row => Size(row.TransitionBytes), row => row.TransitionBytes,
                toolTip: "Physical pages in the transition list, counted separately from Active and included in In use."),
        ], row => ((PhysicalMemoryPfnRow)row).Use, 1, "No physical-page snapshot yet.");
        memoryTechnicalUses.RowToolTip = row => ((PhysicalMemoryPfnRow)row).Description;

        poolTags = Table("monitor.poolTags",
        [
            TableColumn.Of<PoolTagRow>("Tag", 80, row => row.Tag, alignRight: false, toolTip: "Four-character tag the driver attached to the allocation"),
            TableColumn.Of<PoolTagRow>("Binary / component", 230, row => row.BinaryDisplayForQuery(memoryPoolSearch?.Text.Trim() ?? ""), alignRight: false,
                toolTip: "Catalog binary/component, or Possible binaries containing the tag bytes when undocumented. String hits are not proof of ownership. Row help lists candidates."),
            TableColumn.Of<PoolTagRow>("Paged", 110, row => Size(row.PagedBytes), row => row.PagedBytes,
                toolTip: "Dot matches the Paged pool bar; gray groups the remaining tags.", markerBrush: row => MemoryPoolMarker(row, true)),
            TableColumn.Of<PoolTagRow>("Nonpaged", 110, row => Size(row.NonPagedBytes), row => row.NonPagedBytes,
                toolTip: "Dot matches the Nonpaged pool bar; gray groups the remaining tags.", markerBrush: row => MemoryPoolMarker(row, false)),
            TableColumn.Of<PoolTagRow>("Total", 110, row => Size(row.TotalBytes), row => row.TotalBytes),
            TableColumn.Of<PoolTagRow>("Allocations", 110, row => Integer(row.Allocations), row => row.Allocations, toolTip: "Outstanding allocations"),
            TableColumn.Of<PoolTagRow>("Allocation purpose", 0, row => row.Definition?.Purpose ?? "Not documented", alignRight: false,
                toolTip: "Documented allocation kind from pooltag.txt, not an exact live object or call stack. Row help identifies wildcard and ambiguous matches."),
        ], row => ((PoolTagRow)row).Tag, 4, "Pool tags unavailable.", maximumRows: 10000);
        poolTags.RowToolTip = row => ((PoolTagRow)row).DetailsForQuery(memoryPoolSearch?.Text.Trim() ?? "");

        tcpConnections = Table("monitor.tcpConnections",
        [
            ImageOf<TcpConnectionRow>(row => row.ProcessId), PidOf<TcpConnectionRow>(row => row.ProcessId),
            TableColumn.Of<TcpConnectionRow>("Local Address", 0, row => row.LocalAddress, alignRight: false),
            TableColumn.Of<TcpConnectionRow>("Local Port", 90, row => row.LocalPort.ToString(CultureInfo.InvariantCulture), row => row.LocalPort),
            TableColumn.Of<TcpConnectionRow>("Remote Address", 0, row => row.RemoteAddress, alignRight: false),
            TableColumn.Of<TcpConnectionRow>("Remote Port", 100, row => row.RemotePort.ToString(CultureInfo.InvariantCulture), row => row.RemotePort),
            TableColumn.Of<TcpConnectionRow>("Retransmitted (%)", 140, row => Decimal(row.PacketLossPercent), row => row.PacketLossPercent,
                row => HeatBrushes.For(Heat.Loss, row.PacketLossPercent), toolTip: "Retransmitted / sent segments over the connection's life (TCP ESTATS)"),
            TableColumn.Of<TcpConnectionRow>("Latency (ms)", 110, row => Integer(row.LatencyMs), row => row.LatencyMs,
                row => HeatBrushes.For(Heat.Rtt, row.LatencyMs), toolTip: "Smoothed TCP round-trip time (TCP ESTATS)"),
        ], row => ((TcpConnectionRow)row) is var c ? $"{c.ProcessId}|{c.LocalAddress}|{c.LocalPort}|{c.RemoteAddress}|{c.RemotePort}" : "", 7,
            "No established TCP connections.");

        listeningPorts = Table("monitor.listeningPorts",
        [
            ImageOf<ListeningPortRow>(row => row.ProcessId), PidOf<ListeningPortRow>(row => row.ProcessId),
            TableColumn.Of<ListeningPortRow>("Address", 0, row => row.Address, alignRight: false),
            TableColumn.Of<ListeningPortRow>("Port", 80, row => row.Port.ToString(CultureInfo.InvariantCulture), row => row.Port),
            TableColumn.Of<ListeningPortRow>("Protocol", 90, row => row.Protocol, alignRight: false),
            TableColumn.Of<ListeningPortRow>("Firewall estimate", 280, row => row.Firewall, alignRight: false,
                toolTip: "Windows Firewall's current-profile estimate, refreshed every 30 seconds; not a connectivity test or a complete evaluation of other filters."),
        ], row => ((ListeningPortRow)row) is var l ? $"{l.ProcessId}|{l.Address}|{l.Port}|{l.Protocol}" : "", 3, "No listening ports.");
        listeningPorts.SetSortAscending();
        foreach (var table in new[] { diskActivity, networkActivity, services, tcpConnections, listeningPorts })
        {
            monitorFilteredTables.Add((table, table.EmptyMessage));
        }

        var memoryAccent = MonitorPages[MemoryPage].Accent;
        var diskAccent = MonitorPages[DiskPage].Accent;
        var networkAccent = MonitorPages[NetworkPage].Accent;
        servicesSection = new MonitorSection("SERVICES", MonitorPages[ServicesPage].Accent, services, 2);
        poolTagSection = new MonitorSection("KERNEL POOL", memoryAccent, poolTags, 2);
        diskActivitySection = new MonitorSection("DISK ACTIVITY", diskAccent, diskActivity, 3);
        networkActivitySection = new MonitorSection("NETWORK ACTIVITY", networkAccent, networkActivity, 2);
        tcpSection = new MonitorSection("TCP CONNECTIONS", networkAccent, tcpConnections, 2);
        listeningSection = new MonitorSection("LISTENING PORTS", networkAccent, listeningPorts, 2);

        foreach (var table in new[] { services, diskActivity, networkActivity, tcpConnections, listeningPorts })
        {
            table.RowRightTapped += (row, target, position) => ShowMonitorMenu(table, row, target, position);
        }
    }

    private static DataTable Table(string id, TableColumn[] columns, Func<object, string> key, int sortColumn, string empty, int maximumRows = 2000) =>
        new(id, columns, key, sortColumn, sortDescending: columns[sortColumn].AlignRight, maximumRows: maximumRows) { EmptyMessage = empty };

    private static Grid Stack(params MonitorSection[] sections)
    {
        var grid = new Grid { Visibility = Visibility.Collapsed };
        if (sections.Length == 1)
        {
            sections[0].Fix();
        }

        foreach (var section in sections)
        {
            section.AddTo(grid);
        }

        MonitorSection.Layout(grid, sections);
        foreach (var section in sections)
        {
            section.Toggled += () => MonitorSection.Layout(grid, sections);
        }

        return grid;
    }

    private FrameworkElement BuildSearchableMonitorView(DataTable data, MonitorSection section, string id, string name,
        string scope, string help, out TextBox search, Action? refresh = null, FrameworkElement? actions = null)
    {
        var grid = new Grid { Padding = new Thickness(12, 10, 12, 8), RowSpacing = 10 };
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        var input = new TextBox { PlaceholderText = "Search " + name, Width = 440, HorizontalAlignment = HorizontalAlignment.Left };
        search = input;
        AutomationProperties.SetAutomationId(input, id + "Search");
        AutomationProperties.SetName(input, "Search " + name);
        AutomationProperties.SetHelpText(input, "Filter displayed columns. Process selection also applies.");
        input.TextChanged += (_, _) => { if (refresh is not null) refresh(); else ApplyMonitorData(); };
        if (actions is null)
        {
            var toolbar = new Grid();
            toolbar.Children.Add(input);
            toolbar.SizeChanged += (_, _) => input.Width = Math.Min(440, toolbar.ActualWidth);
            grid.Children.Add(toolbar);
        }
        else
        {
            var toolbar = new Controls.WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 6 };
            input.Width = 280;
            input.VerticalAlignment = VerticalAlignment.Center;
            toolbar.Children.Add(input);
            toolbar.Children.Add(actions);
            toolbar.SizeChanged += (_, _) => input.Width = Math.Min(280, toolbar.ActualWidth);
            grid.Children.Add(toolbar);
        }
        var scopeText = MemoryText(scope, 11);
        scopeText.Foreground = HeatBrushes.Label;
        if (actions is not null) scopeText.TextWrapping = TextWrapping.Wrap;
        AutomationProperties.SetAutomationId(scopeText, id + "Scope");
        ToolTipService.SetToolTip(scopeText, help);
        Grid.SetRow(scopeText, 1);
        grid.Children.Add(scopeText);
        var table = Stack(section);
        table.Visibility = Visibility.Visible;
        AutomationProperties.SetAutomationId(data, id + "Table");
        AutomationProperties.SetName(data, name);
        Grid.SetRow(table, 2);
        grid.Children.Add(table);
        return grid;
    }

    private FrameworkElement BuildServicesView() => BuildSearchableMonitorView(services, servicesSection,
        "Services", "services", "Windows services · Live inventory",
        "Read-only Service Control Manager inventory. Hover a row for its description.", out servicesSearch);

    private void ApplyServicesTable(IReadOnlyList<ServiceRow> rows)
    {
        var query = servicesSearch.Text.Trim();
        var scoped = rows.Where(row => monitorSelection.Count == 0 || monitorSelection.Contains(row.ProcessId)).ToArray();
        var matches = query.Length == 0 ? scoped : scoped.Where(row => services.MatchesSearch(row, query)).ToArray();
        services.EmptyMessage = query.Length > 0 ? "No matching services."
            : monitorSelection.Count > 0 ? "No services for the checked processes." : "No services.";
        services.SetRows(matches);
        var count = query.Length == 0 ? $"{matches.Length:N0} services" : $"{matches.Length:N0} of {scoped.Length:N0} services";
        servicesSection.SetSummary($"{count} · {matches.Count(row => row.Status == "Running"):N0} running" +
            (monitorData.ServiceError is not null ? " · partial" : ""));
    }

    // Thin segmented bar with a square-and-label legend, matching the process details visual.
    private static void FillBar(Grid bar, Panel? legend, IEnumerable<(string Label, long Bytes, Brush Brush, string Tip)> segments,
        Action<int, FrameworkElement>? configureElement = null)
    {
        bar.Children.Clear();
        bar.ColumnDefinitions.Clear();
        legend?.Children.Clear();
        foreach (var (label, bytes, brush, tip) in segments)
        {
            if (bytes <= 0) continue;
            var text = $"{label} {Size(bytes)}";
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(bytes, GridUnitType.Star) });
            var block = new Border { Background = brush, CornerRadius = new CornerRadius(2) };
            ToolTipService.SetToolTip(block, tip);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(block, text);
            Grid.SetColumn(block, bar.ColumnDefinitions.Count - 1);
            configureElement?.Invoke(bar.ColumnDefinitions.Count - 1, block);
            bar.Children.Add(block);
            if (legend is null) continue;
            var item = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            item.Children.Add(new Border { Background = brush, Width = 7, Height = 7, CornerRadius = new CornerRadius(2), VerticalAlignment = VerticalAlignment.Center });
            item.Children.Add(new TextBlock { Text = text, Foreground = HeatBrushes.Label, FontSize = ResponsivenessManager.Services.Ui.FontSize(11) });
            ToolTipService.SetToolTip(item, tip);
            configureElement?.Invoke(bar.ColumnDefinitions.Count - 1, item);
            legend.Children.Add(item);
        }
    }

    // ---- Navigation and timers ----

    private void SelectMonitorPage(int index)
    {
        monitorPage = index;
        monitorPageTitle.Text = MonitorPages[index].Label;
        UpdateSelectionText();
        for (var page = 0; page < monitorPages.Count; page++)
        {
            var selected = page == index;
            monitorPages[page].Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        }

        var selection = (Brush)Application.Current.Resources["FrozenSelectionBrush"];
        var tabs = monitorViewTabs[index];
        for (var view = 0; view < tabs.Count; view++)
        {
            var selected = view == monitorViews[index];
            tabs[view].View.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            tabs[view].Label.Foreground = selected ? HeatBrushes.Neutral : HeatBrushes.Label;
            tabs[view].Background.Background = selected ? selection : null;
        }

        monitorDetailsDirty = true;
        UpdateMonitorNavigation();
        if (lastSnapshot is { } snapshot)
        {
            ApplyMonitor(snapshot);
        }

        if (index == DriversPage && currentTab == MonitorTab && lastSnapshot is { } driverSnapshot)
        {
            ApplyDrivers(driverSnapshot);
        }

        RefreshMonitorCollectors();
        ScanMemoryIfStale();
    }

    /// <summary>The page scan costs ~2 s of one core, so it runs on page open when older than a minute, or on request; never per tick.</summary>
    private void ScanMemoryIfStale()
    {
        if (Showing(MemoryPage, 0) && currentTab == MonitorTab && (memoryScan is null || DateTimeOffset.Now - memoryScan.Time > TimeSpan.FromMinutes(1)))
        {
            StartMemoryScan();
        }
    }

    private void StartMemoryScan()
    {
        if (closed || memoryScanTask is { IsCompleted: false })
        {
            return;
        }

        memoryScanButton.IsEnabled = false;
        memoryScanStatus.Text = "Updating...";
        memoryScanStatus.Foreground = HeatBrushes.Label;
        memoryScanTask = Task.Run(() =>
        {
            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            try
            {
                return PhysicalMemoryUse.Scan();
            }
            finally
            {
                Thread.CurrentThread.Priority = ThreadPriority.Normal;
            }
        }).ContinueWith(task => DispatcherQueue.TryEnqueue(() =>
        {
            if (closed)
            {
                return;
            }

            memoryScan = task.Result;
            memoryScanButton.IsEnabled = true;
            ApplyMemoryScan();
        }), TaskScheduler.Default);
    }

    private void ApplyMemoryScan()
    {
        if (memoryScan is not { } scan)
        {
            return;
        }

        ApplyMemoryTechnical(scan);
        if (scan.Error is { } error)
        {
            memoryScanStatus.Text = $"Memory details unavailable: {error}";
            memoryScanStatus.Foreground = HeatBrushes.Stale;
            ToolTipService.SetToolTip(memoryScanStatus, error);
            return;
        }

        memoryScanStatus.Text = $"Updated at {scan.Time.ToLocalTime():HH:mm:ss}";
        memoryScanStatus.Foreground = HeatBrushes.Label;
        ToolTipService.SetToolTip(memoryScanStatus,
            $"Snapshot: {scan.Duration.TotalSeconds:0.0} s / Unused: {Size(scan.ZeroBytes + scan.FreeBytes)}.\n" +
            "Select Update details to refresh; not a hardware test.");
    }

    private void MonitorVisibilityChanged(bool visible)
    {
        RefreshCpuMap();
        if (visible)
        {
            if (monitorTimer is null)
            {
                monitorTimer = DispatcherQueue.CreateTimer();
                monitorTimer.Interval = TimeSpan.FromMilliseconds(settings.SampleIntervalMilliseconds);
                monitorTimer.Tick += (_, _) => RefreshMonitorCollectors();
            }

            monitorTimer.Start();
            monitorDetailsDirty = true;
            RefreshMonitorCollectors();
            ScanMemoryIfStale();
            if (lastSnapshot is { } snapshot)
            {
                ApplyMonitor(snapshot);
            }
        }
        else
        {
            monitorTimer?.Stop();
        }
    }

    private void ShutDownMonitor()
    {
        memoryBinaryScanCancellation?.Cancel();
        ShutDownCpuMap();
        monitorTimer?.Stop();
        var counters = systemCounters;
        if (monitorTask is { IsCompleted: false } pending)
        {
            _ = pending.ContinueWith(_ =>
            {
                counters?.Dispose();
            }, TaskScheduler.Default);
            return;
        }

        counters?.Dispose();
    }

    /// <summary>Runs the slow collectors off the UI thread; one pass at a time, only what the visible page shows.</summary>
    private void RefreshMonitorCollectors()
    {
        RefreshCpuMap();
        if (!paused && currentTab == MonitorTab && Showing(CpuPage, 0) && lastSnapshot is { } snapshot &&
            Environment.TickCount64 - snapshot.MonotonicMilliseconds > 3500)
            ApplyCpuProcesses(snapshot);
        if (closed || currentTab != MonitorTab || monitorTask is { IsCompleted: false })
        {
            return;
        }

        if (monitorPage == GpuPage || monitorPage == DiskPage || Showing(NetworkPage, 0) || Showing(NetworkPage, 1)) return;

        var now = Environment.TickCount64;
        var page = monitorPage;
        var wantServices = page == ServicesPage && (monitorDetailsDirty || now >= nextServicesRead || monitorData.Services.Count == 0);
        var wantNetwork = page == NetworkPage && monitorViews[page] >= 2 && (monitorDetailsDirty || now >= nextNetworkRead);
        var wantPools = Showing(MemoryPage, 1) && (monitorDetailsDirty || now >= nextPoolsRead);
        if (wantServices) nextServicesRead = now + 5000;
        if (wantNetwork) nextNetworkRead = now + 2000;
        if (wantPools) nextPoolsRead = now + 2000;
        var wantDrivers = page == DriversPage && (driverInventoryNextRead <= Environment.TickCount64);
        if (wantDrivers) driverInventoryNextRead = Environment.TickCount64 + 30_000;
        monitorDetailsDirty = false;
        var names = lastSnapshot?.Processes.ToDictionary(row => row.ProcessId, row => row.Name) ?? [];
        var missing = lastSnapshot?.Processes.Where(row => !monitorDescriptions.ContainsKey(row.ProcessId))
            .Select(row => (row.ProcessId, row.CreateTime)).ToList() ?? [];
        var previous = monitorData;
        systemCounters ??= new SystemCountersCollector(collectStorage: false, collectNetwork: false);
        var counters = systemCounters;

        monitorTask = CollectAsync();

        async Task CollectAsync()
        {
            try
            {
                await Task.Run(() =>
                {
                    var sample = counters.Sample();
                    var sampleMilliseconds = Environment.TickCount64;
                    var sampleTime = DateTime.Now;
                    var serviceError = previous.ServiceError;
                    var serviceRows = wantServices ? ServiceCollector.Collect(out serviceError) : previous.Services;
                    var (connections, listening) = wantNetwork
                        ? networkTables.Collect(processId => ProcessDetails.ImagePath(processId, names.GetValueOrDefault(processId, "")))
                        : (previous.Connections, previous.Listening);
                    var descriptions = missing.Select(row => (row.ProcessId, row.CreateTime,
                        Description: ProcessDetails.DescriptionForIdentity(row.ProcessId, row.CreateTime))).ToList();
                    var data = new MonitorData(sample, serviceRows, connections, listening)
                    {
                        NetworkErrors = wantNetwork ? networkTables.LastReadErrors : previous.NetworkErrors,
                        ServiceError = serviceError,
                        DriverInventory = wantDrivers ? driverInventoryCollector.Read() : previous.DriverInventory,
                        PoolTags = wantPools ? PhysicalMemoryUse.PoolTags() : previous.PoolTags,
                        PoolTagCatalogProblem = wantPools ? PoolTagCatalog.Default.Problem : previous.PoolTagCatalogProblem,
                    };
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (closed)
                        {
                            return;
                        }

                        foreach (var (processId, createTime, description) in descriptions)
                        {
                            if (cpuHistory.TryGetValue(processId, out var history) && history.CreateTime == createTime)
                                monitorDescriptions[processId] = description;
                        }

                        ObserveMemoryUsage(sample, sampleMilliseconds, sampleTime);
                        monitorData = data;
                        ApplyMonitorData();
                    });
                });
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                Trace.WriteLine($"Resource Monitor collection failed: {exception}");
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (closed) return;
                    monitorData = MonitorData.Empty with
                    {
                        Counters = new(null, [], [], null, $"Resource Monitor collection failed: {exception.Message}"),
                    };
                    ObserveMemoryUsage(null, Environment.TickCount64, DateTime.Now);
                    ApplyMonitorData();
                });
            }
        }
    }

    // ---- Applying data ----

    private void TrackAverageCpu(MonitorSnapshot snapshot)
    {
        var now = snapshot.MonotonicMilliseconds;
        var live = new HashSet<int>();
        var invalidSelections = new HashSet<int>();
        foreach (var row in snapshot.Processes)
        {
            live.Add(row.ProcessId);
            if (!cpuHistory.TryGetValue(row.ProcessId, out var history) || history.CreateTime != row.CreateTime)
            {
                if (cpuHistory.ContainsKey(row.ProcessId)) invalidSelections.Add(row.ProcessId);
                history = (row.CreateTime, new Queue<(long, double, double)>());
                cpuHistory[row.ProcessId] = history;
                monitorDescriptions.Remove(row.ProcessId);
            }

            history.Samples.Enqueue((now, row.CpuPercent, snapshot.SampleSeconds));
            while (history.Samples.Count > 0 && now - history.Samples.Peek().Milliseconds > AverageCpuWindow.TotalMilliseconds)
            {
                history.Samples.Dequeue();
            }
        }

        foreach (var processId in cpuHistory.Keys.Where(id => !live.Contains(id)).ToList())
        {
            cpuHistory.Remove(processId);
            monitorDescriptions.Remove(processId);
            invalidSelections.Add(processId);
        }
        if (monitorSelection.Overlaps(invalidSelections))
            SetMonitorSelection(monitorSelection.Except(invalidSelections));
    }

    private double? AverageCpu(int processId)
    {
        if (!cpuHistory.TryGetValue(processId, out var history)) return null;
        var samples = history.Samples.Where(sample => double.IsFinite(sample.Seconds) && sample.Seconds > 0).ToArray();
        return samples.Length > 0 ? samples.Sum(sample => sample.Cpu * sample.Seconds) / samples.Sum(sample => sample.Seconds) : null;
    }

    private double? CpuOf(int processId) => lastSnapshot?.Processes.FirstOrDefault(row => row.ProcessId == processId)?.CpuPercent;

    private string NameOf(int processId) =>
        processId == 0 ? "System Idle Process" : lastSnapshot?.Processes.FirstOrDefault(row => row.ProcessId == processId)?.Name ?? "";

    private void ApplyMonitor(MonitorSnapshot snapshot)
    {
        if (currentTab != MonitorTab)
        {
            return;
        }

        if (monitorPage == DiskPage)
        {
            ApplyStorage(snapshot);
            return;
        }
        if (monitorPage == GpuPage)
        {
            ApplyMonitorGpu(snapshot);
            return;
        }
        if (Showing(NetworkPage, 0))
        {
            ApplyNetworkUsage(snapshot);
            return;
        }
        if (monitorPage == DriversPage)
        {
            ApplyDrivers(snapshot);
            return;
        }
        if (monitorPage == CpuPage)
        {
            ApplyCpuProcesses(snapshot);
            return;
        }
        if (monitorPage == MemoryPage)
        {
            if (Showing(MemoryPage, 0) && !minimized && !dialogOpen)
            {
                if (paused)
                {
                    if (pausedMonitorSnapshot is not { } frozen) return;
                    snapshot = frozen;
                }
                var fresh = paused || Environment.TickCount64 - snapshot.MonotonicMilliseconds <= 3500;
                ApplyResourceProcessReadings(memoryProcessReadings, fresh ? snapshot.Processes : [], MemoryProcessUsage,
                    fresh ? "No process working sets reported" : "Process memory readings are stale",
                    recentMemoryProcesses, ResourceProcessReadingsTime(snapshot));
            }
            UpdateMonitorStatus(null);
            return;
        }

        var kernelError = !snapshot.Status.KernelTracing
            ? "Process I/O and activity history unavailable: kernel tracing is not running."
            : !snapshot.Status.KernelSampleComplete
                ? "Process I/O and activity history unavailable: kernel events were lost."
                : null;
        UpdateMonitorStatus(monitorPage == ServicesPage ? null : kernelError);
        if (Showing(NetworkPage, 1))
        {
            var fresh = paused || Environment.TickCount64 - snapshot.MonotonicMilliseconds <= 3500;
            ApplyNetworkTable(1, networkActivity, networkActivitySection,
                kernelError is null && fresh ? snapshot.NetworkActivity : [], row => row.ProcessId, "endpoints", "No network activity in the last minute.");
            if (!fresh) UpdateMonitorStatus("Endpoint activity is stale.");
        }
    }

    private void ApplyMonitorData()
    {
        var data = monitorData;
        if (Showing(ServicesPage, 0))
        {
            ApplyServicesTable(data.Services);
        }
        if (Showing(MemoryPage, 0)) ApplyMemoryBar(data.Counters?.Memory);
        if (Showing(MemoryPage, 1))
        {
            ApplyMemoryPoolTable(data.PoolTags);
            ApplyMemoryPools(data.PoolTags);
        }
        if (Showing(NetworkPage, 2))
        {
            ApplyNetworkTable(2, tcpConnections, tcpSection, data.Connections, row => row.ProcessId, "connections", "No TCP connections.");
        }
        if (Showing(NetworkPage, 3))
        {
            ApplyNetworkTable(3, listeningPorts, listeningSection, data.Listening, row => row.ProcessId, "ports", "No listening ports.");
        }

        if (lastSnapshot is { } snapshot)
        {
            ApplyMonitor(snapshot);
        }
        else
        {
            UpdateMonitorStatus(null);
        }
    }

    private void UpdateMonitorStatus(string? kernelError)
    {
        var networkError = monitorPage == NetworkPage && monitorViews[NetworkPage] >= 2 && monitorData.NetworkErrors.Count > 0;
        monitorCounterStatus.Text = string.Join(" · ", new[] { monitorData.Counters?.Error, kernelError,
            monitorPage == ServicesPage ? monitorData.ServiceError : null,
            networkError ? "Network tables incomplete" : null }.Where(text => !string.IsNullOrEmpty(text)));
        ToolTipService.SetToolTip(monitorCounterStatus, networkError ? string.Join(Environment.NewLine, monitorData.NetworkErrors) : null);
        monitorCounterStatus.Visibility = monitorCounterStatus.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    // ---- Selection ----

    private void SetMonitorSelection(IEnumerable<int> processIds)
    {
        var next = processIds.ToHashSet();
        if (next.SetEquals(monitorSelection))
        {
            return;
        }

        monitorSelection.Clear();
        monitorSelection.UnionWith(next);
        var keys = monitorSelection.Select(id => id.ToString(CultureInfo.InvariantCulture)).ToList();

        UpdateSelectionText();
        monitorDetailsDirty = true;
        ApplyMonitorData();
        RefreshMonitorCollectors();
    }

    private void UpdateSelectionText()
    {
        var processContext = monitorPage is not (CpuPage or MemoryPage or DriversPage);
        monitorSelectionText.Visibility = processContext ? Visibility.Visible : Visibility.Collapsed;
        monitorSelectionText.Text = monitorSelection.Count switch
        {
            0 => "All processes",
            1 => $"{NameOf(monitorSelection.First())} ({monitorSelection.First()}) selected",
            var count => $"{count} processes selected",
        };
        monitorClearButton.Visibility = processContext && monitorSelection.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(monitorSelectionText, monitorSelectionText.Text);
        foreach (var (table, message) in monitorFilteredTables)
        {
            table.EmptyMessage = monitorSelection.Count > 0 ? $"{message.TrimEnd('.')} for the checked processes." : message;
        }
    }

    // ---- Context menu actions ----

    private static int ProcessIdOf(object row) => row switch
    {
        MonitorProcess process => process.Row.ProcessId,
        FileActivityRow file => file.ProcessId,
        EndpointActivityRow endpoint => endpoint.ProcessId,
        ServiceRow service => service.ProcessId,
        HandleRow handle => handle.ProcessId,
        ModuleRow module => module.ProcessId,
        TcpConnectionRow connection => connection.ProcessId,
        ListeningPortRow port => port.ProcessId,
        _ => 0,
    };

    private void ShowMonitorMenu(DataTable table, object row, UIElement target, Point position)
    {
        var menu = new MenuFlyout();
        var processId = ProcessIdOf(row);
        var process = lastSnapshot?.Processes.FirstOrDefault(candidate => candidate.ProcessId == processId);
        if (process is not null)
        {
            Add("Process details", () => OpenProcessInspector(process));
            AddProcessCaptureMenu(menu, process, OpenProcessCapture);
            menu.Items.Add(new MenuFlyoutSeparator());
        }
        if (process is not null && processId > 4)
        {
            Add("End process", () => _ = EndMonitorProcessAsync(process, tree: false));
            Add("End process tree", () => _ = EndMonitorProcessAsync(process, tree: true));
            menu.Items.Add(new MenuFlyoutSeparator());
            Add(process.Suspended ? "Resume process" : "Suspend process", () => _ = SuspendMonitorProcessAsync(process, !process.Suspended));
            Add("Analyze wait chain", () => _ = AnalyzeWaitChainAsync(process));
            menu.Items.Add(new MenuFlyoutSeparator());
            Add("Search online", () => _ = Windows.System.Launcher.LaunchUriAsync(new Uri($"https://www.bing.com/search?q={Uri.EscapeDataString(process.Name)}")));
            Add("Open file location", () => OpenPath(ProcessDetails.ImagePathForIdentity(process.ProcessId, process.CreateTime), process.Name));
            menu.Items.Add(new MenuFlyoutSeparator());
        }

        switch (row)
        {
            case FileActivityRow file:
                Add("Copy file path", () => SetClipboard(file.File));
                break;
            case HandleRow handle:
                Add("Copy handle name", () => SetClipboard(handle.Name));
                break;
            case ModuleRow module:
                Add("Open module location", () => OpenPath(module.Path, module.Name));
                Add("Copy module path", () => SetClipboard(module.Path));
                break;
            case ServiceRow service:
                Add("Copy service name", () => SetClipboard(service.Name));
                break;
            case EndpointActivityRow endpoint:
                Add("Copy address", () => SetClipboard(endpoint.Address));
                break;
            case TcpConnectionRow connection:
                Add("Copy remote address", () => SetClipboard(connection.RemoteAddress));
                break;
        }

        Add("Copy row", () => SetClipboard(table.Describe(row)));
        menu.ShowAt(target, new FlyoutShowOptions { Position = position });

        void Add(string text, Action action)
        {
            var entry = new MenuFlyoutItem { Text = text };
            entry.Click += (_, _) => action();
            menu.Items.Add(entry);
        }
    }

    private void OpenPath(string? path, string name)
    {
        if (path is not null && File.Exists(path))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true })?.Dispose();
        }
        else
        {
            Notify($"No file location for {name}");
        }
    }

    /// <summary>Parent links, ignoring a parent PID that was reused by a process started after the child.</summary>
    private Dictionary<int, int> ParentMap(IReadOnlyList<ProcessRow> rows)
    {
        var created = rows.ToDictionary(row => row.ProcessId, row => row.CreateTime);
        return rows.Where(row => created.TryGetValue(row.ParentProcessId, out var parentCreated) && (parentCreated == 0 || row.CreateTime == 0 || parentCreated <= row.CreateTime))
            .ToDictionary(row => row.ProcessId, row => row.ParentProcessId);
    }

    private async Task EndMonitorProcessAsync(ProcessRow process, bool tree)
    {
        if (lastSnapshot is not { } snapshot)
        {
            return;
        }

        var targetIds = (tree ? ProcessDetails.Tree(process.ProcessId, ParentMap(snapshot.Processes)) : [process.ProcessId])
            .Where(id => id > 4 && id != Environment.ProcessId).ToHashSet();
        var targets = snapshot.Processes.Where(row => targetIds.Contains(row.ProcessId)).ToList();
        if (process.CreateTime <= 0 || !targets.Any(row => row.ProcessId == process.ProcessId && row.CreateTime == process.CreateTime))
        {
            Notify("Process identity is unavailable or has changed.");
            return;
        }
        var dialog = NewDialog(tree ? $"End process tree of {process.Name}?" : $"End {process.Name}?");
        dialog.Content = new TextBlock
        {
            Text = tree ? $"PID {process.ProcessId} and {targets.Count - 1} descendant process(es). Anything unsaved in them is lost." : $"PID {process.ProcessId}. Anything unsaved in it is lost.",
            TextWrapping = TextWrapping.Wrap,
        };
        dialog.PrimaryButtonText = tree ? "End process tree" : "End process";
        dialog.CloseButtonText = "Cancel";
        dialog.DefaultButton = ContentDialogButton.Close;
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary)
        {
            return;
        }

        var failures = 0;
        foreach (var target in targets)
        {
            try
            {
                using var running = Process.GetProcessById(target.ProcessId);
                _ = running.Handle;
                if (target.CreateTime <= 0 || running.HasExited || running.StartTime.ToFileTime() != target.CreateTime)
                {
                    failures++;
                    continue;
                }
                running.Kill();
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                failures++;
            }
        }

        Notify(failures == 0 ? $"Ended {targets.Count} process(es)" : $"Ended {targets.Count - failures}, {failures} failed");
    }

    private async Task SuspendMonitorProcessAsync(ProcessRow process, bool suspend)
    {
        if (suspend)
        {
            var dialog = NewDialog($"Suspend {process.Name}?");
            dialog.Content = new TextBlock
            {
                Text = $"PID {process.ProcessId} stops running until you resume it. Suspending a system process can hang Windows.",
                TextWrapping = TextWrapping.Wrap,
            };
            dialog.PrimaryButtonText = "Suspend";
            dialog.CloseButtonText = "Cancel";
            dialog.DefaultButton = ContentDialogButton.Close;
            if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary)
            {
                return;
            }
        }

        var error = await Task.Run(() =>
        {
            try
            {
                using var running = Process.GetProcessById(process.ProcessId);
                _ = running.Handle;
                if (process.CreateTime <= 0 || running.HasExited || running.StartTime.ToFileTime() != process.CreateTime)
                    return "Process identity is unavailable or has changed.";
                return ProcessDetails.SetSuspended(process.ProcessId, suspend);
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return $"Could not {(suspend ? "suspend" : "resume")} {process.Name}: {exception.Message}";
            }
        });
        Notify(error ?? $"{(suspend ? "Suspended" : "Resumed")} {process.Name}");
    }

    private async Task AnalyzeWaitChainAsync(ProcessRow process)
    {
        Notify($"Reading wait chain for {process.Name}...");
        WaitChainSnapshot snapshot;
        try
        {
            snapshot = await WaitChainProbe.CollectAsync(new ProcessIdentity(process.ProcessId, process.CreateTime, process.Name), process.BusiestThreadId, process.UiProbe);
        }
        catch (InvalidOperationException exception)
        {
            Notify($"Wait chain failed: {exception.Message}");
            return;
        }

        if (closed)
        {
            return;
        }

        var guidance = WaitChainGuidance.Describe(snapshot);
        var dialog = NewDialog($"Wait chain: {process.Name} ({process.ProcessId})");
        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(new TextBlock { Text = $"{guidance.Summary}\n{guidance.NextStep}", TextWrapping = TextWrapping.Wrap });
        body.Children.Add(new TextBlock { Text = DescribeWaitSnapshot(snapshot), FontFamily = new FontFamily("Consolas"), FontSize = ResponsivenessManager.Services.Ui.FontSize(11), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        dialog.Content = new ScrollViewer { Content = body, MaxHeight = 520 };
        dialog.CloseButtonText = "Close";
        await ShowDialogAsync(dialog);
    }

    private static string DescribeWaitSnapshot(WaitChainSnapshot snapshot) =>
        $"Current-state snapshot {snapshot.Time:HH:mm:ss} | {snapshot.Subject.Name}\n{snapshot.Limitation}\n" +
        (snapshot.UiProbe is { } uiProbe ? $"Selected window 0x{uiProbe.WindowHandle:X}, thread {uiProbe.ThreadId}; native handle reuse is not fully detectable.\n" :
            "No verified window locator was retained with this snapshot.\n") +
        string.Join("\n", snapshot.Threads.Select(thread =>
            $"TID {thread.ThreadId}{(thread.Cycle ? " | Windows reported a wait cycle" : "")}: " +
            (thread.Error is { } error ? error + " " : "") +
            string.Join(" -> ", thread.Nodes.Select(node => $"{node.TypeText}/{node.StatusText}" +
                (node.Type == 8 ? $" PID {node.ProcessId} TID {node.ThreadId}" : "")))));

    // ---- Formatting ----

    private static string Integer(double value) => value.ToString("N0", CultureInfo.CurrentCulture);

    private static string Integer(double? value) => value is { } actual ? Integer(actual) : "";

    private static string Decimal(double? value) => value is { } actual ? actual.ToString("N1", CultureInfo.CurrentCulture) : "";

    // One decimal below 10 %: on a many-core machine most per-process CPU is under 1 % and would all round to 0.
    private static string Percent(double? value) => value is { } actual
        ? actual.ToString(actual < 9.95 ? "0.0" : "0", CultureInfo.CurrentCulture) : "";

    private static string Size(long? bytes) => bytes is { } actual ? ByteUnits.Size(actual) : "";

    private static string Rate(double? bytesPerSecond) => bytesPerSecond is { } value ? ByteUnits.Rate(value) : "--";


    /// <summary>Collapsible section with a live summary; expanded bodies share the height.</summary>
    private sealed class MonitorSection
    {
        private readonly Border header;
        private readonly TextBlock chevron;
        private readonly TextBlock summary;
        private readonly FrameworkElement body;
        private readonly double weight;
        private readonly double maxHeight;
        private readonly TextBlock label;
        private readonly bool hasExtra;
        private bool fixedOpen;

        public MonitorSection(string title, Color accent, FrameworkElement body, double weight, FrameworkElement? extra = null, bool expanded = true, double maxHeight = double.PositiveInfinity)
        {
            this.body = body;
            this.weight = weight;
            this.maxHeight = maxHeight;
            Expanded = expanded;
            body.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            chevron = new TextBlock { Text = expanded ? "\uE70D" : "\uE76C", FontFamily = new FontFamily("Segoe Fluent Icons"), FontSize = ResponsivenessManager.Services.Ui.FontSize(10), Foreground = HeatBrushes.Label, VerticalAlignment = VerticalAlignment.Center };
            summary = new TextBlock { FontSize = ResponsivenessManager.Services.Ui.FontSize(12), FontFamily = new FontFamily("Segoe UI"), Foreground = HeatBrushes.Label, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            var content = new Grid { ColumnSpacing = 10 };
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            content.Children.Add(chevron);
            label = new TextBlock { Text = title.Length > 0 ? title[..1] + title[1..].ToLowerInvariant() : title, FontSize = ResponsivenessManager.Services.Ui.FontSize(12), FontWeight = FontWeights.SemiBold, Foreground = HeatBrushes.Label, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(label, 1);
            content.Children.Add(label);
            Grid.SetColumn(summary, 2);
            summary.HorizontalAlignment = HorizontalAlignment.Right;
            content.Children.Add(summary);
            if (extra is not null)
            {
                Grid.SetColumn(extra, 3);
                content.Children.Add(extra);
            }

            hasExtra = extra is not null;
            header = new Border
            {
                Padding = new Thickness(14, 6, 16, 5),
                MinHeight = 32,
                BorderBrush = (Brush)Application.Current.Resources["GridLineBrush"],
                BorderThickness = new Thickness(0, 0, 0, 1),
                Background = (Brush)Application.Current.Resources["PanelAltBrush"],
                Child = content,
            };
            header.Tapped += (_, args) =>
            {
                if (fixedOpen || args.OriginalSource is DependencyObject source && extra is not null && IsWithin(source, extra))
                {
                    return;
                }

                Expanded = !Expanded;
                chevron.Text = Expanded ? "\uE70D" : "\uE76C";
                body.Visibility = Expanded ? Visibility.Visible : Visibility.Collapsed;
                Toggled?.Invoke();
            };
        }

        public bool Expanded { get; private set; } = true;

        public event Action? Toggled;

        /// <summary>Alone in its view: the sub-tab already names it and collapsing would leave the view empty.</summary>
        public void Fix()
        {
            fixedOpen = true;
            chevron.Visibility = Visibility.Collapsed;
            label.Visibility = Visibility.Collapsed;
            summary.HorizontalAlignment = HorizontalAlignment.Left;
            UpdateFixedHeader();
        }

        // A fixed, single-table view with no live summary and no embedded control shows nothing useful in its
        // header, so collapse it rather than leave a blank band (keeps search-box views like Handles intact).
        private void UpdateFixedHeader()
        {
            if (fixedOpen && !hasExtra)
            {
                header.Visibility = summary.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        public void SetSummary(string text)
        {
            if (summary.Text != text)
            {
                summary.Text = text;
                UpdateFixedHeader();
            }
        }

        public void AddTo(Grid grid)
        {
            grid.Children.Add(header);
            grid.Children.Add(body);
        }

        public static void Layout(Grid grid, IReadOnlyList<MonitorSection> sections)
        {
            grid.RowDefinitions.Clear();
            var anyFill = sections.Any(section => section.Expanded && section.weight > 0);
            for (var index = 0; index < sections.Count; index++)
            {
                var section = sections[index];
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                grid.RowDefinitions.Add(new RowDefinition
                {
                    Height = !section.Expanded ? new GridLength(0)
                        : section.weight > 0 ? new GridLength(section.weight, GridUnitType.Star)
                        : GridLength.Auto,
                    MaxHeight = section.Expanded ? section.maxHeight : double.PositiveInfinity,
                });
                Grid.SetRow(section.header, index * 2);
                Grid.SetRow(section.body, index * 2 + 1);
            }

            if (!anyFill)
            {
                grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            }
        }

        private static bool IsWithin(DependencyObject source, DependencyObject container)
        {
            for (var node = source; node is not null; node = VisualTreeHelper.GetParent(node))
            {
                if (node == container)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
