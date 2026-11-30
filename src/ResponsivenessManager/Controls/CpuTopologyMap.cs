using ResponsivenessManager.Services;
using System.Runtime.InteropServices;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Hardware;
using ResponsivenessManager.Core.ResourceMonitor;
using ResponsivenessManager.ViewModels;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace ResponsivenessManager.Controls;

internal sealed partial class CpuTopologyMap : Grid
{
    private readonly ItemsRepeater rows;
    private readonly ScrollViewer mapScroller;
    private readonly Grid totalView = new() { Visibility = Visibility.Collapsed, RowSpacing = 6 };
    private readonly TextBlock totalReading = Text("", 14);
    private readonly ResourceHistoryVisual totalHistory = new(Accent, inspect: true);
    private readonly ResourceHistoryVisual totalSecondHistory = new(KernelAccent, showGuides: false, fill: false);
    private readonly ResourceHistoryVisual totalThirdHistory = new(KernelAccent, showGuides: false, fill: false);
    private readonly ResourceHistoryVisual totalApplicationHistory = new(ApplicationAccent, showGuides: false, fill: false) { Visibility = Visibility.Collapsed };
    private CpuApplicationHistory? application;
    private readonly Dictionary<MapRowView, CpuCoreGroup> visibleGroups = [];
    private readonly Dictionary<CoreTile, LogicalTile> visibleTiles = [];
    private readonly HashSet<string> collapsed = [];
    private readonly Border detail = new() { Visibility = Visibility.Collapsed, Padding = new Thickness(0, 8, 0, 4) };
    private readonly TextBlock detailTitle = Text("", 13);
    private readonly Grid threadDetails = new() { ColumnSpacing = 14 };
    private readonly List<(CpuLogicalProcessorId Id, TextBlock Reading, ResourceHistoryVisual History, ResourceHistoryVisual Second, ResourceHistoryVisual Third, ResourceHistoryVisual Application)> threadViews = [];
    private CpuTopology? topology;
    private CpuUsageHistory? history;
    private CpuUsageFrame? current;
    private CpuCore? selected;
    private CpuTopologyGrouping grouping;
    private IReadOnlyList<CpuCoreGroup> groupData = [];
    private IReadOnlyList<MapRow> mapRows = [];
    private LogicalTile[] keyboardCores = [];
    private readonly Dictionary<string, int> rowByCore = [];
    private int columns = 1;
    private bool multipleProcessorGroups;
    private sealed record LogicalTile(CpuCore Core, CpuLogicalProcessorId Processor);
    private sealed record MapRow(CpuCoreGroup Group, IReadOnlyList<LogicalTile>? Cores);
    private static readonly Color Accent = ThemePalette.SeriesTeal1;
    private static readonly Color KernelAccent = ThemePalette.SeriesOrange3;
    private static readonly Color CombinedAccent = ThemePalette.SeriesSky;
    private static readonly Color ApplicationAccent = ThemePalette.SeriesPurple2;
    // First series is filled; the rest overlay as lines. Nothing selected falls back to combined.
    private CpuUsageMetric[] series = [CpuUsageMetric.User, CpuUsageMetric.Kernel];
    private int seriesVersion;
    private CpuUsageMetric PrimaryMetric => series[0];
    private Color PrimaryAccent => MetricAccent(PrimaryMetric);
    private Color MetricAccent(CpuUsageMetric metric) => accessibility.HighContrast ? graphAccent : metric switch
    {
        CpuUsageMetric.Total => CombinedAccent,
        CpuUsageMetric.Kernel => KernelAccent,
        _ => Accent,
    };
    public void SetSeries(bool combined, bool user, bool kernel)
    {
        var next = new[] { (combined, CpuUsageMetric.Total), (user, CpuUsageMetric.User), (kernel, CpuUsageMetric.Kernel) }
            .Where(item => item.Item1).Select(item => item.Item2).DefaultIfEmpty(CpuUsageMetric.Total).ToArray();
        if (next.SequenceEqual(series)) return;
        series = next;
        seriesVersion++;
        RefreshContrast();
        if (history is not null) Update(history);
    }

    private void SetOverlayAccents(ResourceHistoryVisual second, ResourceHistoryVisual third)
    {
        var contrast = accessibility.HighContrast;
        foreach (var (visual, index) in new[] { (second, 1), (third, 2) })
        {
            visual.Visibility = index < series.Length ? Visibility.Visible : Visibility.Collapsed;
            if (index >= series.Length) continue;
            visual.SetAccent(MetricAccent(series[index]), !contrast);
            visual.Opacity = contrast ? 0.6 : 1;
        }
    }

    private void UpdateOverlays(ResourceHistoryVisual second, ResourceHistoryVisual third,
        Func<CpuUsageMetric, IReadOnlyList<(long Timestamp, double? Value)>> values, long end)
    {
        if (series.Length > 1) second.Update(values(series[1]), end, chartScale, 60);
        if (series.Length > 2) third.Update(values(series[2]), end, chartScale, 60);
    }
    private static readonly Brush UsageBrush = ThemePalette.Brush(Accent);
    private readonly AccessibilitySettings accessibility = new();
    private readonly UISettings systemColors = new();
    private Brush foreground = HeatBrushes.Neutral, secondary = HeatBrushes.Label;
    private Brush tileBackground = null!, groupBackground = null!, trackBrush = null!, usageBrush = UsageBrush;
    private Color graphAccent = Accent;
    private static Brush Resource(string key) => (Brush)Application.Current.Resources[key];
    public event Action<bool>? SelectionChanged;

    public CpuTopologyMap()
    {
        RefreshContrast();
        Loaded += (_, _) =>
        {
            try { systemColors.ColorValuesChanged += ContrastChanged; }
            catch (COMException) { } // UISettings can refuse the subscription (0x80070490); theme changes still arrive via ThemePalette.
            ThemePalette.ThemeChanged += RefreshContrast;
            RefreshContrast();
        };
        Unloaded += (_, _) =>
        {
            try { systemColors.ColorValuesChanged -= ContrastChanged; }
            catch (COMException) { }
            ThemePalette.ThemeChanged -= RefreshContrast;
        };
        RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star), MinHeight = 90 });
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        const double scrollbarGutter = 16;
        rows = new ItemsRepeater
        {
            ItemTemplate = new RowFactory(this), Layout = new StackLayout { Spacing = 6 },
            Margin = new Thickness(0, 0, scrollbarGutter, 0),
        };
        rows.ElementPrepared += (_, args) =>
        {
            ((MapRowView)args.Element).Bind(mapRows[args.Index]);
        };
        rows.ElementClearing += (_, args) => ((MapRowView)args.Element).Unbind();
        mapScroller = new ScrollViewer
        {
            Content = rows,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        mapScroller.SizeChanged += (_, _) =>
        {
            var count = Math.Max(1, (int)((mapScroller.ActualWidth - scrollbarGutter) / 210));
            if (columns == count) return;
            columns = count;
            RebuildRows();
        };
        Children.Add(mapScroller);
        totalView.RowDefinitions.Add(new() { Height = GridLength.Auto });
        totalView.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        totalView.Children.Add(totalReading);
        AutomationProperties.SetAutomationId(totalReading, "CpuTotalReading");
        var totalPlot = new Grid { MinHeight = 80 };
        totalPlot.Children.Add(totalHistory);
        totalPlot.Children.Add(totalSecondHistory);
        totalPlot.Children.Add(totalThirdHistory);
        totalPlot.Children.Add(totalApplicationHistory);
        SetRow(totalPlot, 1);
        totalView.Children.Add(totalPlot);
        Children.Add(totalView);
        var title = new Grid();
        title.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        title.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        title.Children.Add(detailTitle);
        var close = new Button { Content = "Close detail", Padding = new Thickness(8, 2, 8, 2) };
        close.Click += (_, _) => Select(null);
        SetColumn(close, 1);
        title.Children.Add(close);
        var inspector = new StackPanel { Spacing = 5 };
        inspector.Children.Add(title);
        inspector.Children.Add(threadDetails);
        detail.Child = inspector;
        SetRow(detail, 1);
        Children.Add(detail);
    }

    private void ContrastChanged(UISettings sender, object args) => DispatcherQueue.TryEnqueue(RefreshContrast);

    private void RefreshContrast()
    {
        var contrast = accessibility.HighContrast;
        graphAccent = contrast ? systemColors.GetColorValue(UIColorType.Foreground) : Accent;
        foreground = contrast ? ThemePalette.FixedBrush(graphAccent) : HeatBrushes.Neutral;
        secondary = contrast ? foreground : HeatBrushes.Label;
        tileBackground = contrast ? ThemePalette.FixedBrush(systemColors.GetColorValue(UIColorType.Background)) : Resource("PanelBrush");
        groupBackground = contrast ? tileBackground : Resource("PanelAltBrush");
        trackBrush = contrast ? ThemePalette.FixedBrush(ThemePalette.WithAlpha(graphAccent, 64)) : Resource("GridLineBrush");
        usageBrush = contrast ? foreground : UsageBrush;
        Background = contrast ? tileBackground : null;
        detailTitle.Foreground = foreground;
        totalReading.Foreground = foreground;
        totalHistory.SetAccent(PrimaryAccent, !contrast);
        SetOverlayAccents(totalSecondHistory, totalThirdHistory);
        totalApplicationHistory.SetAccent(contrast ? graphAccent : ApplicationAccent, !contrast);
        totalApplicationHistory.Opacity = contrast ? 0.4 : 1;
        foreach (var tile in visibleTiles.Keys) tile.RefreshContrast();
        foreach (var group in visibleGroups.Keys) group.RefreshContrast();
        foreach (var (_, label, graph, second, third, app) in threadViews)
        {
            label.Foreground = foreground;
            graph.SetAccent(PrimaryAccent, !contrast);
            SetOverlayAccents(second, third);
            app.SetAccent(contrast ? graphAccent : ApplicationAccent, !contrast);
            app.Opacity = contrast ? 0.4 : 1;
        }
    }

    public void SetTopology(CpuTopology value, CpuTopologyGrouping mode)
    {
        var changed = topology?.Signature != value.Signature;
        if (!changed && grouping == mode) return;
        topology = value;
        multipleProcessorGroups = value.Cores.SelectMany(core => core.Processors).Select(id => id.Group).Distinct().Take(2).Count() > 1;
        grouping = mode;
        if (changed) collapsed.Clear();
        var isTotal = mode == CpuTopologyGrouping.Total;
        mapScroller.Visibility = isTotal ? Visibility.Collapsed : Visibility.Visible;
        totalView.Visibility = isTotal ? Visibility.Visible : Visibility.Collapsed;
        groupData = isTotal ? [] : CpuTopologyGroups.Build(value, mode);
        RebuildRows();
        if (changed)
        {
            Select(value.Cores.FirstOrDefault(core => core.Id == selected?.Id));
        }
        else SetDetailVisibility();
    }

    private void RebuildRows()
    {
        var result = new List<MapRow>();
        rowByCore.Clear();
        foreach (var group in groupData)
        {
            result.Add(new(group, null));
            if (collapsed.Contains(group.Id)) continue;
            foreach (var chunk in group.Cores.SelectMany(core => core.Processors.Select(id => new LogicalTile(core, id))).Chunk(columns))
            {
                foreach (var tile in chunk) rowByCore[tile.Processor.ToString()] = result.Count;
                result.Add(new(group, chunk));
            }
        }
        keyboardCores = groupData.Where(group => !collapsed.Contains(group.Id)).SelectMany(group => group.Cores)
            .SelectMany(core => core.Processors.Select(id => new LogicalTile(core, id))).ToArray();
        mapRows = result;
        rows.ItemsSource = mapRows;
    }

    private void FocusRelative(LogicalTile tile, int offset)
    {
        var index = Array.FindIndex(keyboardCores, candidate => candidate.Processor == tile.Processor);
        var next = index + offset;
        if (index < 0 || next < 0 || next >= keyboardCores.Length) return;
        var target = keyboardCores[next];
        if (rowByCore.TryGetValue(target.Processor.ToString(), out var row))
            ((MapRowView)rows.GetOrCreateElement(row)).FocusCore(target.Processor.ToString());
    }

    public void Update(CpuUsageHistory value)
    {
        history = value;
        chartScale = value.Scale;
        current = value.Latest is { } latest && Environment.TickCount64 - latest.Milliseconds <= 3500 ? latest : null;
        if (grouping == CpuTopologyGrouping.Total)
        {
            UpdateTotal();
            return;
        }
        foreach (var (tile, processor) in visibleTiles) tile.Update(processor, current, selected?.Id == processor.Core.Id);
        foreach (var (view, group) in visibleGroups) UpdateGroup(view, group);
        UpdateDetail();
    }

    public void SetApplication(CpuApplicationHistory? value)
    {
        application = value;
        RefreshApplication();
    }

    public void RefreshApplication()
    {
        if (grouping == CpuTopologyGrouping.Total)
        {
            UpdateApplication(totalApplicationHistory, null);
            return;
        }
        foreach (var tile in visibleTiles.Keys) tile.UpdateApplication();
        foreach (var (id, _, _, _, _, app) in threadViews) UpdateApplication(app, id);
    }

    private double chartScale = 100;

    private void UpdateApplication(ResourceHistoryVisual visual, CpuLogicalProcessorId? processor)
    {
        visual.Visibility = application is null ? Visibility.Collapsed : Visibility.Visible;
        if (application is null) return;
        var end = Environment.TickCount64;
        visual.Update(application.Values(processor, end), end, chartScale, 60);
    }

    private void UpdateTotal()
    {
        if (history is null) return;
        var end = Environment.TickCount64;
        totalReading.Text = $"Total {Percent(current is null ? null : history.Total())}";
        totalHistory.InspectionLabel = PrimaryMetric.ToString();
        totalHistory.Update(history.TotalValues(end, PrimaryMetric), end, chartScale, 60);
        UpdateOverlays(totalSecondHistory, totalThirdHistory, metric => history.TotalValues(end, metric), end);
        UpdateApplication(totalApplicationHistory, null);
        ToolTipService.SetToolTip(totalReading,
            $"Whole CPU: {Percent(current is null ? null : history.Total())}. User {Percent(current is null ? null : history.Total(CpuUsageMetric.User))}. Kernel {Percent(current is null ? null : history.Total(CpuUsageMetric.Kernel))}.\n" +
            $"60 seconds / 0-{chartScale:0}% / Logical-thread mean.\nKernel includes DPC/ISR; missing readings leave gaps.");
    }

    private void SetDetailVisibility()
    {
        var visible = selected is not null && grouping != CpuTopologyGrouping.Total;
        detail.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        SelectionChanged?.Invoke(visible);
    }

    private void Select(CpuCore? core)
    {
        selected = core;
        threadDetails.Children.Clear();
        threadDetails.ColumnDefinitions.Clear();
        threadViews.Clear();
        SetDetailVisibility();
        if (core is not null)
        {
            detailTitle.Text = $"Core {core.Index}  /  {string.Join(", ", core.Processors.Select(id => $"LP {id}"))}  /  last 60 s";
            foreach (var id in core.Processors)
            {
                var column = threadViews.Count;
                threadDetails.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
                var label = Text("", 11);
                label.Foreground = foreground;
                var graph = new ResourceHistoryVisual(PrimaryAccent, inspect: true) { Height = 48 };
                var second = new ResourceHistoryVisual(KernelAccent, showGuides: false, fill: false) { Height = 48 };
                var third = new ResourceHistoryVisual(KernelAccent, showGuides: false, fill: false) { Height = 48 };
                SetOverlayAccents(second, third);
                var plot = new Grid();
                plot.Children.Add(graph);
                plot.Children.Add(second);
                plot.Children.Add(third);
                var app = new ResourceHistoryVisual(accessibility.HighContrast ? graphAccent : ApplicationAccent,
                    showGuides: false, fill: false)
                { Height = 48, Visibility = Visibility.Collapsed };
                plot.Children.Add(app);
                var body = new StackPanel { Spacing = 3 };
                body.Children.Add(label);
                body.Children.Add(plot);
                AutomationProperties.SetAutomationId(label, $"CpuThread{id}Detail");
                ToolTipService.SetToolTip(label, "Selected measurement and Windows-reported frequency.");
                SetColumn(body, column);
                threadDetails.Children.Add(body);
                threadViews.Add((id, label, graph, second, third, app));
            }
        }
        if (history is not null) Update(history);
    }

    private void UpdateDetail()
    {
        if (history?.Latest is not { } latest || selected is null) return;
        var end = Environment.TickCount64;
        foreach (var (id, label, graph, second, third, app) in threadViews)
        {
            var reading = current?.Processors.GetValueOrDefault(id);
            label.Text = $"LP {id}  /  {Percent(reading?.LoadPercent)} {CpuMeasurements.Name(latest.Measurement).ToLowerInvariant()}  /  " +
                (reading?.ActualMHz is { } mhz ? $"{mhz / 1000:0.00} GHz (Windows)" : "frequency unavailable");
            graph.InspectionLabel = $"LP {id} {PrimaryMetric}";
            graph.Update(history.Values(id, end, PrimaryMetric), end, chartScale, 60);
            UpdateOverlays(second, third, metric => history.Values(id, end, metric), end);
            UpdateApplication(app, id);
        }
    }

    private void UpdateGroup(MapRowView view, CpuCoreGroup group)
    {
        var values = group.Cores.SelectMany(core => core.Processors)
            .Select(id => current?.Processors.GetValueOrDefault(id)?.LoadPercent).ToArray();
        var valid = values.OfType<double>().ToArray();
        view.Summary.Text = $"{group.Cores.Count} cores / {values.Length} threads" +
            (valid.Length < values.Length ? $" / {valid.Length}/{values.Length} readings" : "");
        ToolTipService.SetToolTip(view.Summary, valid.Length > 0 ? $"Logical-thread mean {valid.Average():0}% {CpuMeasurements.Name(current?.Measurement ?? CpuMeasurement.Utility).ToLowerInvariant()}." : "Waiting for CPU readings.");
        var clocks = CpuInformation.ReportedClocks(group.Cores.SelectMany(core => core.Processors), current);
        view.Clocks.Text = $"Clocks {clocks.Value}";
        AutomationProperties.SetName(view.Clocks, $"{group.Title}: {clocks.Label}: {clocks.Value}");
        AutomationProperties.SetHelpText(view.Clocks, clocks.Detail);
        ToolTipService.SetToolTip(view.Clocks, group.Title + "\n" + clocks.Detail);
    }

    private static string Percent(double? value) => value is { } number ? $"{number:0}%" : "--";
    private static TextBlock Text(string text, double size) => new()
    {
        Text = text,
        FontSize = size,
        Foreground = HeatBrushes.Neutral,
        TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private sealed partial class CoreTile : Grid
    {
        private readonly CpuTopologyMap owner;
        private readonly Button button = new();
        private readonly TextBlock title = Text("", 12);
        private readonly ResourceHistoryVisual primary = new(Accent, inspect: true);
        private readonly ResourceHistoryVisual second = new(KernelAccent, showGuides: false, fill: false);
        private readonly ResourceHistoryVisual third = new(KernelAccent, showGuides: false, fill: false);
        private readonly ResourceHistoryVisual app = new(ApplicationAccent, showGuides: false, fill: false) { Visibility = Visibility.Collapsed };
        private CpuApplicationFrame? renderedApplication;
        private CpuApplicationHistory? renderedApplicationHistory;
        private LogicalTile? core;
        private CpuUsageFrame? renderedFrame;
        private int renderedSeries = -1;

        public CoreTile(CpuTopologyMap owner)
        {
            this.owner = owner;
            button.Padding = new Thickness(6);
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.VerticalContentAlignment = VerticalAlignment.Stretch;
            button.Background = Resource("PanelBrush");
            button.BorderThickness = new Thickness(1);
            var body = new Grid { RowSpacing = 4 };
            body.RowDefinitions.Add(new() { Height = GridLength.Auto });
            body.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
            title.FontWeight = FontWeights.SemiBold;
            body.Children.Add(title);
            var plot = new Grid { MinHeight = 42 };
            plot.Children.Add(primary);
            plot.Children.Add(second);
            plot.Children.Add(third);
            plot.Children.Add(app);
            SetRow(plot, 1);
            body.Children.Add(plot);
            button.Content = body;
            button.Click += (_, _) => owner.Select(core?.Core);
            button.KeyDown += (_, args) =>
            {
                var offset = args.Key switch
                {
                    Windows.System.VirtualKey.Left => -1,
                    Windows.System.VirtualKey.Right => 1,
                    Windows.System.VirtualKey.Up => -owner.columns,
                    Windows.System.VirtualKey.Down => owner.columns,
                    _ => 0,
                };
                if (offset == 0 || core is null) return;
                args.Handled = true;
                owner.FocusRelative(core, offset);
            };
            Children.Add(button);
        }

        public void RefreshContrast()
        {
            title.Foreground = owner.foreground;
            button.Background = owner.tileBackground;
            button.BorderBrush = owner.selected?.Id == core?.Core.Id ? owner.usageBrush : owner.trackBrush;
            primary.SetAccent(owner.PrimaryAccent, !owner.accessibility.HighContrast);
            owner.SetOverlayAccents(second, third);
            app.SetAccent(owner.accessibility.HighContrast ? owner.graphAccent : ApplicationAccent, !owner.accessibility.HighContrast);
            app.Opacity = owner.accessibility.HighContrast ? 0.4 : 1;
        }

        public string? CoreId => core?.Processor.ToString();
        public void FocusCore()
        {
            button.StartBringIntoView();
            button.Focus(FocusState.Keyboard);
        }

        public void Update(LogicalTile value, CpuUsageFrame? frame, bool isSelected)
        {
            var changed = core != value;
            if (changed)
            {
                core = value;
                AutomationProperties.SetAutomationId(button, $"CpuLogical{value.Processor}");
                RefreshContrast();
            }
            button.BorderBrush = isSelected ? owner.usageBrush : owner.trackBrush;
            UpdateApplication(changed);
            if (!changed && ReferenceEquals(renderedFrame, frame) && renderedSeries == owner.seriesVersion) return;
            renderedFrame = frame;
            renderedSeries = owner.seriesVersion;
            var reading = frame?.Processors.GetValueOrDefault(value.Processor);
            UpdateTitle();
            if (owner.history is { } history)
            {
                var end = Environment.TickCount64;
                primary.InspectionLabel = owner.PrimaryMetric.ToString();
                primary.Update(history.Values(value.Processor, end, owner.PrimaryMetric),                 end, owner.chartScale, 60);
                owner.UpdateOverlays(second, third, metric => history.Values(value.Processor, end, metric), end);
            }
            var measurement = frame?.Measurement ?? CpuMeasurement.Utility;
            var description = $"Logical processor {value.Processor}, physical core {value.Core.Index}. {CpuMeasurements.Name(measurement)} {Percent(reading?.LoadPercent)}. " +
                (measurement != CpuMeasurement.Utility ? $"Utility {Percent(reading?.UtilityPercent)}. " : "") +
                (measurement != CpuMeasurement.Time ? $"Busy {Percent(reading?.BusyPercent)}. " : "") +
                $"User {Percent(reading?.UserPercent)}. Kernel {Percent(reading?.PrivilegedPercent)}." +
                (owner.application is { } application ? $" App scheduled {Percent(application.Current(value.Processor, Environment.TickCount64))}." : "");
            AutomationProperties.SetName(button, description);
            ToolTipService.SetToolTip(button, description + "\nUser/kernel: time-ratio split; DPC/ISR: time.");
        }

        public void UpdateApplication(bool force = false)
        {
            if (core is null) return;
            if (!force && ReferenceEquals(renderedApplication, owner.application?.Latest) &&
                ReferenceEquals(renderedApplicationHistory, owner.application)) return;
            renderedApplication = owner.application?.Latest;
            renderedApplicationHistory = owner.application;
            owner.UpdateApplication(app, core.Processor);
            UpdateTitle();
            AutomationProperties.SetAutomationId(app, $"CpuApplicationGraph{core.Processor}");
            AutomationProperties.SetName(app, owner.application is { } application
                ? $"App scheduled CPU {core.Processor}: {Percent(application.Current(core.Processor, Environment.TickCount64))}" : "");
        }

        private void UpdateTitle()
        {
            if (core is null) return;
            var identity = owner.multipleProcessorGroups ? core.Processor.ToString() : core.Processor.Number.ToString();
            title.Text = $"CPU {identity} / {Percent(owner.current?.Processors.GetValueOrDefault(core.Processor)?.LoadPercent)}" +
                (owner.application is { } application
                    ? $" / app {Percent(application.Current(core.Processor, Environment.TickCount64))}" : "");
        }
    }

    private sealed partial class MapRowView : Grid
    {
        private readonly CpuTopologyMap owner;
        private readonly Button header = new() { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(10, 7, 10, 7) };
        private readonly Grid tiles = new() { ColumnSpacing = 6 };
        private readonly List<CoreTile> pool = [];
        private readonly TextBlock title = Text("", 13);
        private readonly TextBlock chevron = Text("", 12);
        public TextBlock Summary { get; } = Text("", 11);
        public TextBlock Clocks { get; } = Text("", 11);
        private MapRow? data;

        public MapRowView(CpuTopologyMap owner)
        {
            this.owner = owner;
            HorizontalAlignment = HorizontalAlignment.Stretch;
            var heading = new WrapPanel { HorizontalSpacing = 12, VerticalSpacing = 2 };
            heading.Children.Add(title);
            Summary.Foreground = HeatBrushes.Label;
            heading.Children.Add(Summary);
            Clocks.Foreground = HeatBrushes.Label;
            heading.Children.Add(Clocks);
            var line = new Grid { ColumnSpacing = 10 };
            line.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            line.Children.Add(heading);
            chevron.FontFamily = new FontFamily("Segoe Fluent Icons");
            SetColumn(chevron, 1);
            line.Children.Add(chevron);
            header.Content = line;
            header.Background = Resource("PanelAltBrush");
            header.Click += (_, _) =>
            {
                if (data is null) return;
                if (!owner.collapsed.Add(data.Group.Id)) owner.collapsed.Remove(data.Group.Id);
                owner.RebuildRows();
            };
            Children.Add(header);
            Children.Add(tiles);
        }

        public void Bind(MapRow value)
        {
            Unbind();
            data = value;
            var isHeader = value.Cores is null;
            header.Visibility = isHeader ? Visibility.Visible : Visibility.Collapsed;
            tiles.Visibility = isHeader ? Visibility.Collapsed : Visibility.Visible;
            Height = isHeader ? double.NaN : 88;
            if (isHeader)
            {
                title.Text = value.Group.Title;
                var closed = owner.collapsed.Contains(value.Group.Id);
                chevron.Text = closed ? "\uE76C" : "\uE70D";
                AutomationProperties.SetAutomationId(header, "CpuGroup" + value.Group.Id);
                AutomationProperties.SetAutomationId(Clocks, "CpuGroupClocks" + value.Group.Id);
                AutomationProperties.SetName(header, $"{(closed ? "Expand" : "Collapse")} {value.Group.Title}");
                owner.visibleGroups[this] = value.Group;
                RefreshContrast();
                owner.UpdateGroup(this, value.Group);
                return;
            }
            if (tiles.ColumnDefinitions.Count != owner.columns)
            {
                tiles.ColumnDefinitions.Clear();
                for (var index = 0; index < owner.columns; index++)
                    tiles.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            }
            for (var index = 0; index < value.Cores!.Count; index++)
            {
                if (index == pool.Count)
                {
                    var added = new CoreTile(owner);
                    SetColumn(added, index);
                    tiles.Children.Add(added);
                    pool.Add(added);
                }
                var tile = pool[index];
                var core = value.Cores[index];
                tile.Visibility = Visibility.Visible;
                owner.visibleTiles[tile] = core;
                tile.Update(core, owner.current, owner.selected?.Id == core.Core.Id);
            }
            for (var index = value.Cores.Count; index < pool.Count; index++) pool[index].Visibility = Visibility.Collapsed;
        }

        public void FocusCore(string id)
        {
            pool.FirstOrDefault(tile => tile.CoreId == id && tile.Visibility == Visibility.Visible)?.FocusCore();
        }

        public void RefreshContrast()
        {
            title.Foreground = owner.foreground;
            Summary.Foreground = owner.secondary;
            Clocks.Foreground = owner.secondary;
            chevron.Foreground = owner.foreground;
            header.Background = owner.groupBackground;
        }

        public void Unbind()
        {
            foreach (var tile in pool) owner.visibleTiles.Remove(tile);
            owner.visibleGroups.Remove(this);
            data = null;
        }
    }

    private sealed partial class RowFactory(CpuTopologyMap owner) : IElementFactory
    {
        private readonly Stack<MapRowView> pool = [];
        public UIElement GetElement(ElementFactoryGetArgs args) => pool.Count > 0 ? pool.Pop() : new MapRowView(owner);
        public void RecycleElement(ElementFactoryRecycleArgs args) => pool.Push((MapRowView)args.Element);
    }
}
