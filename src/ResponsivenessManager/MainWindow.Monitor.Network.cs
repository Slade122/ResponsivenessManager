using ResponsivenessManager.Services;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using ResponsivenessManager.Controls;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Hardware;
using ResponsivenessManager.Core.ResourceMonitor;
using ResponsivenessManager.ViewModels;
using Windows.UI;

namespace ResponsivenessManager;

public sealed partial class MainWindow
{
    private readonly NetworkUsageHistory networkUsageHistory = new();
    private readonly Dictionary<string, TextBlock> networkReadings = [];
    private readonly List<NetworkPlot> networkPlots = [];
    private readonly Dictionary<int, TextBox> networkSearches = [];
    private ComboBox networkAdapterChoice = null!;
    private TextBlock networkConfiguration = null!, networkFacts = null!, networkSource = null!;
    private string? selectedNetworkKey;
    private string networkChoiceSignature = "\0";
    private bool updatingNetworkChoices;
    private long networkDrawEnd;

    private sealed record NetworkPlot(string ReceiveKey, string SendKey, Func<double, string> Format,
        Grid Surface, ResourceHistoryVisual Receive, ResourceHistoryVisual Send, TextBlock Reading, TextBlock Axis);

    private FrameworkElement BuildNetworkUsageView()
    {
        var body = new StackPanel { Padding = new Thickness(12, 14, 12, 12), Spacing = 16 };
        var toolbar = new Grid { ColumnSpacing = 12, RowSpacing = 8 };
        toolbar.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        toolbar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        networkAdapterChoice = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Left, MaxWidth = 750, PlaceholderText = "Discovering network interfaces...",
        };
        AutomationProperties.SetAutomationId(networkAdapterChoice, "NetworkAdapter");
        AutomationProperties.SetName(networkAdapterChoice, "Network interface");
        networkAdapterChoice.SelectionChanged += (_, _) =>
        {
            if (updatingNetworkChoices || networkAdapterChoice.SelectedItem is not ComboBoxItem { Tag: string key }) return;
            selectedNetworkKey = key;
            RefreshNetworkUsage();
        };
        toolbar.Children.Add(networkAdapterChoice);
        var range = new ComboBox { Width = 140 };
        foreach (var minutes in new[] { 1, 5, 15 })
            range.Items.Add(new ComboBoxItem { Content = minutes == 1 ? "1 minute" : $"{minutes} minutes", Tag = minutes });
        range.SelectedIndex = settings.NetworkHistoryMinutes switch { 5 => 1, 15 => 2, _ => 0 };
        AutomationProperties.SetAutomationId(range, "NetworkHistoryRange");
        AutomationProperties.SetName(range, "Network history");
        range.SelectionChanged += (_, _) =>
        {
            if (range.SelectedItem is not ComboBoxItem { Tag: int minutes }) return;
            settings.NetworkHistoryMinutes = minutes;
            RefreshNetworkUsage();
            if (!settings.TrySave(out var error)) Notify($"Could not save network history: {error}");
        };
        Grid.SetColumn(range, 1);
        toolbar.Children.Add(range);
        toolbar.SizeChanged += (_, _) =>
        {
            var narrow = toolbar.ActualWidth < 620;
            if (narrow && toolbar.RowDefinitions.Count == 0)
            {
                toolbar.RowDefinitions.Add(new() { Height = GridLength.Auto });
                toolbar.RowDefinitions.Add(new() { Height = GridLength.Auto });
            }
            else if (!narrow && toolbar.RowDefinitions.Count > 0) toolbar.RowDefinitions.Clear();
            Grid.SetColumnSpan(networkAdapterChoice, narrow ? 2 : 1);
            Grid.SetRow(range, narrow ? 1 : 0);
        };
        body.Children.Add(toolbar);
        var charts = new Grid { ColumnSpacing = 24, RowSpacing = 14 };
        charts.Children.Add(BuildNetworkPlot("Receive", "Send", "Throughput", value => Rate(value), "NetworkThroughput"));
        charts.Children.Add(BuildNetworkPlot("ReceivePackets", "SendPackets", "Packets", value => $"{value:0.#}/s", "NetworkPackets"));
        ArrangeResourceColumns(charts, 2);
        var groups = new Grid { ColumnSpacing = 28, RowSpacing = 18 };
        groups.Children.Add(NetworkMetricGroup("Link",
            ("State", "State", "Windows interface operational/administrative state, not an Internet-connectivity test."),
            ("ReceiveLink", "Receive link", "Driver-reported receive link rate. This is not measured Internet speed."),
            ("SendLink", "Send link", "Driver-reported send link rate. Virtual interfaces can report software-defined rates."),
            ("ReceiveUsage", "Receive usage", "Receive bytes per second divided by the reported receive link rate."),
            ("SendUsage", "Send usage", "Send bytes per second divided by the reported send link rate. Receive and send are separate, not summed against one direction.")));
        groups.Children.Add(NetworkMetricGroup("Interface counters",
            ("ReceiveErrors", "Receive errors/s", "Change in the interface's driver-reported receive-error total per measured second."),
            ("SendErrors", "Send errors/s", "Change in the interface's driver-reported send-error total per measured second."),
            ("ReceiveDiscards", "Receive discards/s", "Driver-reported receive discards per second; not a measurement of end-to-end packet loss."),
            ("SendDiscards", "Send discards/s", "Driver-reported send discards per second; not TCP retransmissions or end-to-end packet loss.")));
        ArrangeResourceColumns(groups, 2);
        body.Children.Add(WithProcessReadings(charts, groups, "TopNetworkProcesses",
            "Traffic across all interfaces", NetworkPage, NetworkProcessUsage, value => Rate(value), out networkProcessReadings));
        var heading = MemoryText("Address configuration", 14);
        heading.FontWeight = FontWeights.SemiBold;
        body.Children.Add(heading);
        networkConfiguration = MemoryText("", 12);
        AutomationProperties.SetAutomationId(networkConfiguration, "NetworkConfiguration");
        body.Children.Add(networkConfiguration);
        var activity = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        var endpoints = new Button { Content = "Endpoints" };
        AutomationProperties.SetAutomationId(endpoints, "NetworkViewEndpoints");
        ToolTipService.SetToolTip(endpoints, "Process/endpoint activity across all adapters. These ETW events do not identify the selected interface.");
        endpoints.Click += (_, _) => { monitorViews[NetworkPage] = 1; SelectMonitorPage(NetworkPage); };
        var processes = new Button { Content = "Processes" };
        AutomationProperties.SetAutomationId(processes, "NetworkProcesses");
        processes.Click += (_, _) => SelectTab(ProcessesTab);
        activity.Children.Add(endpoints);
        activity.Children.Add(processes);
        body.Children.Add(activity);
        var scope = MemoryText("Interface usage · Activity views cover all adapters.", 11);
        scope.Foreground = HeatBrushes.Label;
        body.Children.Add(scope);
        var details = new StackPanel { Spacing = 10 };
        networkFacts = MemoryText("", 12);
        networkSource = MemoryText("", 11);
        networkSource.Foreground = HeatBrushes.Label;
        AutomationProperties.SetAutomationId(networkFacts, "NetworkHardwareFacts");
        AutomationProperties.SetAutomationId(networkSource, "NetworkTelemetrySource");
        details.Children.Add(networkFacts);
        details.Children.Add(networkSource);
        var hardware = new Expander
        {
            Header = "Hardware and telemetry details", Content = details,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetAutomationId(hardware, "NetworkHardwareDetails");
        body.Children.Add(hardware);
        return new ScrollViewer
        {
            Content = body, HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
    }

    private FrameworkElement BuildNetworkTableView(int view, DataTable data, MonitorSection section, string id, string name)
    {
        var grid = BuildSearchableMonitorView(data, section, id, name,
            view == 1 ? "All adapters · Last minute" : "All adapters · Live inventory", view == 1
            ? "TCP/UDP activity observed by ETW. Not packet capture or wire utilization. The Usage adapter picker does not filter this view."
            : "Windows connection tables. The Usage adapter picker does not filter this view.", out var search);
        networkSearches.Add(view, search);
        AutomationProperties.SetName(data, "Network " + name);
        return grid;
    }

    private void ApplyNetworkTable<T>(int view, DataTable table, MonitorSection section, IEnumerable<T> rows,
        Func<T, int> processId, string label, string empty) where T : class
    {
        var query = networkSearches[view].Text.Trim();
        var scoped = rows.Where(row => monitorSelection.Count == 0 || monitorSelection.Contains(processId(row))).ToArray();
        var matches = query.Length == 0 ? scoped : scoped.Where(row => table.MatchesSearch(row, query)).ToArray();
        table.EmptyMessage = query.Length > 0 ? $"No matching {label}."
            : monitorSelection.Count > 0 ? $"{empty.TrimEnd('.')} for the checked processes." : empty;
        table.SetRows(matches);
        var summary = query.Length == 0 ? $"{matches.Length:N0} {label}" : $"{matches.Length:N0} of {scoped.Length:N0} {label}";
        section.SetSummary(summary + (view >= 2 && monitorData.NetworkErrors.Count > 0 ? " · partial" : ""));
    }

    private FrameworkElement BuildNetworkPlot(string receiveKey, string sendKey, string title, Func<double, string> format, string id)
    {
        var group = new StackPanel { Spacing = 5 };
        var heading = MemoryText(title, 12);
        heading.Foreground = HeatBrushes.Label;
        var reading = MemoryText("--", 18);
        var surface = new Grid { Height = 140 };
        var receive = new ResourceHistoryVisual(ThemePalette.SeriesCyan5, inspect: true) { InspectionLabel = title, FormatValue = format };
        var send = new ResourceHistoryVisual(MonitorPages[NetworkPage].Accent, showGuides: false, fill: false);
        surface.Children.Add(receive);
        surface.Children.Add(send);
        var axis = MemoryText("", 11);
        axis.Foreground = HeatBrushes.Label;
        AutomationProperties.SetAutomationId(reading, id + "Reading");
        AutomationProperties.SetAutomationId(surface, id + "Plot");
        AutomationProperties.SetAutomationId(axis, id + "Axis");
        var help = receiveKey == "Receive"
            ? "Receive (blue) and send (teal) interface bytes per second on the same scale; not selected-process traffic."
            : "Receive (blue) and send (teal) interface packets per second, including unicast and non-unicast. Driver offloads and virtual layers can change packet accounting.";
        ToolTipService.SetToolTip(heading, help);
        AutomationProperties.SetHelpText(surface, help + " Missing intervals remain gaps.");
        group.Children.Add(heading);
        group.Children.Add(reading);
        group.Children.Add(surface);
        group.Children.Add(axis);
        var legend = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        foreach (var (text, brush) in new[] { ("Receive", ThemePalette.SeriesCyan5), ("Send", MonitorPages[NetworkPage].Accent) })
        {
            var label = MemoryText(text, 11);
            label.Foreground = ThemePalette.Brush(brush);
            legend.Children.Add(label);
        }
        group.Children.Add(legend);
        networkPlots.Add(new(receiveKey, sendKey, format, surface, receive, send, reading, axis));
        return group;
    }

    private FrameworkElement NetworkMetricGroup(string title, params (string Id, string Label, string Help)[] metrics)
    {
        var group = new StackPanel { Spacing = 10 };
        var heading = MemoryText(title, 14);
        heading.FontWeight = FontWeights.SemiBold;
        group.Children.Add(heading);
        var wrap = new WrapPanel { HorizontalSpacing = 18, VerticalSpacing = 10 };
        foreach (var (id, label, help) in metrics)
        {
            var value = MemoryText("--", 18);
            value.Tag = label;
            AutomationProperties.SetAutomationId(value, "Network" + id);
            AutomationProperties.SetHelpText(value, help);
            networkReadings[id] = value;
            var caption = MemoryText(label, 11);
            caption.Foreground = HeatBrushes.Label;
            var item = new StackPanel { Spacing = 2 };
            item.Children.Add(value);
            item.Children.Add(caption);
            ToolTipService.SetToolTip(item, help);
            wrap.Children.Add(item);
        }
        group.Children.Add(wrap);
        return group;
    }

    private void RefreshNetworkUsage()
    {
        if (lastSnapshot is { } snapshot) ApplyNetworkUsage(snapshot);
    }

    private void ApplyNetworkUsage(MonitorSnapshot snapshot)
    {
        if (closed || minimized || dialogOpen || !Showing(NetworkPage, 0) || currentTab != MonitorTab) return;
        if (paused)
        {
            if (pausedMonitorSnapshot is not { } frozen) return;
            snapshot = frozen;
        }
        var sample = snapshot.HardwareCounters?.Network ?? WindowsNetworkSample.Empty;
        var adapters = sample.Adapters.Where(adapter => !adapter.IsFilter).OrderByDescending(adapter => adapter.IsUp)
            .ThenByDescending(adapter => adapter.IsHardware).ThenBy(adapter => adapter.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        var signature = string.Join("|", adapters.Select(adapter => adapter.Key + adapter.Name + adapter.Description + adapter.State));
        if (signature != networkChoiceSignature)
        {
            networkChoiceSignature = signature;
            updatingNetworkChoices = true;
            try
            {
                networkAdapterChoice.Items.Clear();
                foreach (var item in adapters)
                    networkAdapterChoice.Items.Add(new ComboBoxItem { Content = $"{item.Name} - {item.Description}" + (item.IsUp ? "" : $" ({item.State})"), Tag = item.Key });
                var choice = networkAdapterChoice.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, selectedNetworkKey))
                    ?? networkAdapterChoice.Items.OfType<ComboBoxItem>().FirstOrDefault();
                selectedNetworkKey = choice?.Tag as string;
                networkAdapterChoice.SelectedItem = choice;
            }
            finally { updatingNetworkChoices = false; }
        }
        var adapter = adapters.FirstOrDefault(adapter => adapter.Key == selectedNetworkKey);
        var now = paused ? snapshot.MonotonicMilliseconds : Environment.TickCount64;
        var processIoAvailable = now - snapshot.MonotonicMilliseconds <= 3500 &&
            snapshot.Status.KernelTracing && snapshot.Status.KernelSampleComplete &&
            snapshot.Processes.Any(row => NetworkProcessUsage(row) >= 0);
        ApplyResourceProcessReadings(networkProcessReadings, processIoAvailable
                ? snapshot.Processes.Where(row => row.KernelCountersAvailable == true) : [],
            NetworkProcessUsage, processIoAvailable ? "No process network activity" : "Process network readings unavailable",
            recentNetworkProcesses, ResourceProcessReadingsTime(snapshot));
        var fresh = now - sample.MonotonicMilliseconds is >= -3500 and <= 3500;
        var rates = fresh ? adapter?.Rates : null;
        void Reading(string id, string? text)
        {
            var block = networkReadings[id];
            block.Text = text ?? "--";
            block.Foreground = text is null ? HeatBrushes.Stale : HeatBrushes.Neutral;
            AutomationProperties.SetName(block, block.Tag + ": " + block.Text);
        }
        static string? Number(double? value) => value is { } number ? $"{number:0.#}" : null;
        static string? Percent(double? value) => value is > 0 and < 0.1 ? "<0.1%" : value is { } number ? $"{number:0.#}%" : null;
        Reading("State", fresh ? adapter?.State : null);
        Reading("ReceiveLink", fresh ? NetworkLinkSpeed(adapter?.ReceiveLinkBitsPerSecond) : null);
        Reading("SendLink", fresh ? NetworkLinkSpeed(adapter?.SendLinkBitsPerSecond) : null);
        Reading("ReceiveUsage", Percent(NetworkUsageHistory.LinkUsage(rates?.ReceiveBytes, adapter?.ReceiveLinkBitsPerSecond)));
        Reading("SendUsage", Percent(NetworkUsageHistory.LinkUsage(rates?.SendBytes, adapter?.SendLinkBitsPerSecond)));
        Reading("ReceiveErrors", Number(rates?.ReceiveErrors));
        Reading("SendErrors", Number(rates?.SendErrors));
        Reading("ReceiveDiscards", Number(rates?.ReceiveDiscards));
        Reading("SendDiscards", Number(rates?.SendDiscards));
        var configuration = fresh && adapter?.Configuration is { } configured && now - configured.MonotonicMilliseconds <= 30_000 ? configured : null;
        static string List(IReadOnlyList<string> values) => values.Count > 0 ? string.Join(", ", values) : "None reported";
        static string Preview(IReadOnlyList<string> values) => values.Count > 1 ? $"{values[0]} (+{values.Count - 1} more)" : List(values);
        networkConfiguration.Text = configuration is null ? "Address configuration unavailable or stale."
            : configuration.Status is { } configurationFailure ? configurationFailure
            : $"IPv4: {List(configuration.IPv4)}\nIPv6: {Preview(configuration.IPv6)}\nGateway: {List(configuration.Gateways)}\nDNS: {List(configuration.DnsServers)}" +
              (configuration.DnsSuffix is { Length: > 0 } suffix ? $"\nDNS suffix: {suffix}" : "") +
              (configuration.Status is { } error ? $"\n{error}" : "");
        networkFacts.Text = adapter is null ? "No native network interfaces reported."
            : $"{adapter.Description}\n{adapter.Name}  |  {adapter.Kind}  |  {(adapter.IsHardware ? "Windows-reported hardware interface" : "Software/virtual interface")}\n" +
              $"Interface index: {adapter.Index}  |  GUID: {adapter.Id:D}\n" +
              $"MAC: {adapter.PhysicalAddress}  |  MTU: {Size(adapter.Mtu)}\n" +
              $"Driver counter totals: Receive {ByteUnits.Size(adapter.Totals.ReceiveBytes)} / Send {ByteUnits.Size(adapter.Totals.SendBytes)}\n" +
              $"Receive / send errors: {adapter.Totals.ReceiveErrors:N0} / {adapter.Totals.SendErrors:N0}  |  Discards: {adapter.Totals.ReceiveDiscards:N0} / {adapter.Totals.SendDiscards:N0}" +
              (configuration is { Status: null, IPv6.Count: > 1 } ? $"\nIPv6 addresses: {List(configuration.IPv6)}" : "");
        ToolTipService.SetToolTip(networkConfiguration, configuration is { Status: null } ? $"IPv6: {List(configuration.IPv6)}" : null);
        networkSource.Text = "Source: Windows IP Helper / Configuration refresh: 10 seconds.\n" +
            "Link rate is not Internet speed; virtual interfaces may duplicate traffic.\n" +
            "Driver errors are not end-to-end packet loss." +
            (sample.Status is { } problem ? $"\n{problem}" : "");
        monitorCounterStatus.Text = !fresh ? sample.Status ?? "Network interface readings are stale."
            : adapter is null ? "Waiting for native network interfaces."
            : rates is null ? "Waiting for the next interface sample."
            : sample.Status ?? "";
        monitorCounterStatus.Visibility = monitorCounterStatus.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ToolTipService.SetToolTip(monitorCounterStatus, null);
        RenderNetworkHistory(adapter);
    }

    private void RenderNetworkHistory(NetworkAdapterSample? adapter)
    {
        var end = paused && networkDrawEnd > 0 ? networkDrawEnd : Environment.TickCount64;
        var minutes = settings.NetworkHistoryMinutes;
        var points = adapter is null ? [] : networkUsageHistory.Get(adapter.Key)?.Window(end, TimeSpan.FromMinutes(minutes)) ?? [];
        foreach (var item in networkPlots)
        {
            var receive = points.Select(point => (point.MonotonicMilliseconds, point.Values.GetValueOrDefault(item.ReceiveKey))).ToArray();
            var send = points.Select(point => (point.MonotonicMilliseconds, point.Values.GetValueOrDefault(item.SendKey))).ToArray();
            var latest = points.LastOrDefault();
            var current = latest is not null && end - latest.MonotonicMilliseconds <= 3500 ? latest : null;
            string Quantity(double? value) => value is { } number ? item.Format(number) : "--";
            item.Reading.Text = $"R {Quantity(current?.Values.GetValueOrDefault(item.ReceiveKey))}   S {Quantity(current?.Values.GetValueOrDefault(item.SendKey))}";
            var maximum = Math.Max(item.ReceiveKey == "Receive" ? 1024 : 1, GraphScale.Maximum(receive.Concat(send).Select(point => point.Item2).OfType<double>()));
            item.Axis.Text = $"{minutes} {(minutes == 1 ? "minute" : "minutes")} to now  |  0 - {item.Format(maximum)}";
            item.Receive.FormatSample = stamp =>
            {
                var point = points.MinBy(point => Math.Abs(point.MonotonicMilliseconds - stamp));
                return point is null || Math.Abs(point.MonotonicMilliseconds - stamp) > 1500 ? "No sample"
                    : $"Receive {Quantity(point.Values.GetValueOrDefault(item.ReceiveKey))}; Send {Quantity(point.Values.GetValueOrDefault(item.SendKey))}";
            };
            item.Receive.Update(receive, end, maximum, minutes * 60);
            item.Send.Update(send, end, maximum, minutes * 60);
            AutomationProperties.SetName(item.Surface, item.Reading.Text + $"; {minutes} minute history");
            AutomationProperties.SetName(item.Reading, item.Receive.InspectionLabel + ": " + item.Reading.Text);
        }
        networkDrawEnd = end;
    }

    private static string? NetworkLinkSpeed(ulong? bits) => bits is not > 0 ? null
        : bits >= 1_000_000_000 ? $"{bits / 1_000_000_000.0:0.#} Gbps"
        : bits >= 1_000_000 ? $"{bits / 1_000_000.0:0.#} Mbps"
        : $"{bits / 1000.0:0.#} Kbps";
}
