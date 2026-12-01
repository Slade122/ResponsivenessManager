using ResponsivenessManager.Services;
using Microsoft.UI.Composition;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Hardware;
using ResponsivenessManager.Core.ResourceMonitor;
using ResponsivenessManager.ViewModels;
using Windows.UI;

namespace ResponsivenessManager.Controls;

/// <summary>Time-aligned resource lanes with current component detail.</summary>
internal sealed class SystemActivityView : Grid
{
    private readonly StackPanel lanes = new();
    private readonly Grid timeAxis = new() { Height = 22 };
    private readonly TextBlock position = new() { FontSize = ResponsivenessManager.Services.Ui.FontSize(11), Foreground = HeatBrushes.Label, Text = "Live system activity" };
    private readonly Button history = new() { HorizontalAlignment = HorizontalAlignment.Right };
    private readonly Dictionary<ResourceInstrument, ActivityLane> rows = [];
    private readonly TextBlock detailsHeading = new() { Text = "LIVE READINGS", FontSize = ResponsivenessManager.Services.Ui.FontSize(10), Foreground = HeatBrushes.Label, Margin = new Thickness(16, 0, 0, 0) };
    private MonitorSnapshot? snapshot;
    private HardwareCounterSample? counters;
    private IReadOnlyList<ResourceInstrument> resources = [];
    private ResourceInstrument? selected;
    private bool active;
    private double? hoverFraction;
    private int axisMinutes;
    private long renderEnd;

    public SystemActivityView()
    {
        RowSpacing = 10;
        for (var index = 0; index < 4; index++) RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var heading = new Grid { Margin = new Thickness(12, 0, 12, 0) };
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(138) });
        heading.ColumnDefinitions.Add(new ColumnDefinition());
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ActivityReadings.WideWidth) });
        heading.Children.Add(new TextBlock { Text = "RESOURCE", FontSize = ResponsivenessManager.Services.Ui.FontSize(10), Foreground = HeatBrushes.Label });
        SetColumn(position, 1);
        heading.Children.Add(position);
        SetColumn(detailsHeading, 2);
        heading.Children.Add(detailsHeading);
        Children.Add(heading);
        var body = new Grid { Background = (Brush)Application.Current.Resources["PanelBrush"], CornerRadius = new CornerRadius(6) };
        body.Children.Add(lanes);
        SetRow(body, 1);
        Children.Add(body);
        for (var index = 0; index < 4; index++) timeAxis.ColumnDefinitions.Add(new ColumnDefinition());
        SetRow(timeAxis, 2);
        Children.Add(timeAxis);
        history.Style = (Style)Application.Current.Resources["FlatButtonStyle"];
        history.Click += async (_, _) => { if (selected is { } resource) await resource.ShowGraphAsync(XamlRoot); };
        SetRow(history, 3);
        Children.Add(history);
        SizeChanged += (_, _) =>
        {
            var detailWidth = ActivityReadings.WidthFor(ActualWidth);
            heading.ColumnDefinitions[2].Width = new GridLength(detailWidth);
            detailsHeading.Visibility = detailWidth > 0 ? Visibility.Visible : Visibility.Collapsed;
            timeAxis.Margin = new Thickness(150, 0, detailWidth + 12, 0);
            foreach (var row in rows.Values) row.SetDetailWidth(detailWidth);
        };
    }

    public bool Active
    {
        get => active;
        set
        {
            active = value;
            if (active) Render();
            else foreach (var row in rows.Values) row.StopScrolling();
        }
    }

    public void Update(MonitorSnapshot value, IReadOnlyList<ResourceInstrument> instruments, HardwareCounterSample? hardware)
    {
        snapshot = value;
        resources = instruments.OrderBy(resource => resource.OverviewOrder).ToArray();
        counters = hardware;
        if (active) Render();
    }

    public void Refresh() { if (active) Render(); }

    private void Select(ResourceInstrument resource)
    {
        selected = resource;
        foreach (var (instrument, row) in rows) row.Select(instrument == resource);
        history.Content = $"{ActivityLane.Label(resource)} sensor history";
    }

    private void Hover(double fraction)
    {
        if (snapshot is null || resources.Count == 0 || renderEnd == 0) return;
        hoverFraction = fraction;
        var milliseconds = resources[0].HistoryMinutes * 60_000 * (1 - fraction);
        var end = renderEnd;
        position.Text = $"History  {snapshot.Time.AddMilliseconds(end - snapshot.MonotonicMilliseconds - milliseconds):HH:mm:ss}";
        foreach (var row in rows.Values) row.Hover(fraction, end - milliseconds);
    }

    private void EndHover()
    {
        hoverFraction = null;
        position.Text = "Live system activity";
        foreach (var row in rows.Values) row.EndHover();
    }

    private void Render()
    {
        if (snapshot is null) return;
        foreach (var removed in rows.Keys.Where(resource => !resources.Contains(resource)).ToArray())
        {
            lanes.Children.Remove(rows[removed]);
            rows.Remove(removed);
        }
        var end = renderEnd = Environment.TickCount64;
        foreach (var resource in resources)
        {
            if (!rows.TryGetValue(resource, out var row))
            {
                row = new ActivityLane(resource, () => Select(resource), Hover, EndHover);
                rows.Add(resource, row);
                var index = resources.TakeWhile(item => item != resource).Count();
                lanes.Children.Insert(Math.Min(index, lanes.Children.Count), row);
            }
            row.SetDetailWidth(ActivityReadings.WidthFor(ActualWidth));
            row.Update(snapshot, counters, end);
        }
        if (selected is null || !rows.ContainsKey(selected)) Select(resources.First(resource => resource.Title == "CPU"));
        var minutes = resources[0].HistoryMinutes;
        if (axisMinutes != minutes)
        {
            axisMinutes = minutes;
            timeAxis.Children.Clear();
            for (var index = 0; index < 5; index++)
            {
                var seconds = minutes * 60 * (4 - index) / 4;
                var text = new TextBlock
                {
                    Text = index == 4 ? "Now" : $"-{seconds / 60}:{seconds % 60:00}",
                    FontSize = ResponsivenessManager.Services.Ui.FontSize(10),
                    Foreground = HeatBrushes.Label,
                    HorizontalAlignment = index == 4 ? HorizontalAlignment.Right : HorizontalAlignment.Left
                };
                SetColumn(text, Math.Min(index, 3));
                timeAxis.Children.Add(text);
            }
        }
        if (hoverFraction is { } fraction) Hover(fraction);
    }
}

internal sealed class ActivityLane : Grid
{
    private readonly ResourceInstrument resource;
    private readonly TextBlock value = new() { FontSize = 24, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock subtitle = new() { FontSize = ResponsivenessManager.Services.Ui.FontSize(10), Foreground = HeatBrushes.Label, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock scaleLabel = new() { FontSize = 9, Foreground = HeatBrushes.Label, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 5, 0) };
    private readonly TextBlock sampleReading = new() { FontSize = ResponsivenessManager.Services.Ui.FontSize(10) };
    private readonly Border sampleLabel;
    private readonly Border primaryMarker;
    private readonly Border secondaryMarker;
    private readonly ResourceHistoryVisual primary;
    private readonly ResourceHistoryVisual secondary;
    private readonly Grid plot = new() { Background = ThemePalette.Brush(Microsoft.UI.Colors.Transparent) };
    private readonly Canvas overlay = new() { IsHitTestVisible = false };
    private readonly RectangleGeometry plotClip = new();
    private readonly Border cursor = new()
    {
        Width = 1,
        Background = HeatBrushes.Neutral,
        HorizontalAlignment = HorizontalAlignment.Left,
        Visibility = Visibility.Collapsed,
        Opacity = 0.6,
        IsHitTestVisible = false
    };
    private readonly StackPanel detail = new() { Spacing = 5, Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly Grid coreGrid = new() { ColumnSpacing = 2, RowSpacing = 2 };
    private readonly List<Border> coreCells = [];
    private readonly List<Visual> coreVisuals = [];
    private readonly Dictionary<int, TextBlock> detailTexts = [];
    private readonly Dictionary<string, (Grid Row, TextBlock Number, ResourceActivityMeter Meter)> detailBars = [];
    private readonly HashSet<UIElement> usedDetails = [];
    private int textIndex;
    private int detailPosition;
    private readonly bool animationsEnabled = new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
    private readonly SolidColorBrush accent;
    private IReadOnlyList<MetricHistoryPoint> points = [];
    private string liveText = "--";
    private double graphMaximum = 100;
    private long renderEnd;
    private bool hasGraphScale;

    public ActivityLane(ResourceInstrument resource, Action select, Action<double> hover, Action endHover)
    {
        this.resource = resource;
        accent = ThemePalette.Brush(resource.Accent);
        Padding = new Thickness(12, 8, 12, 8);
        ColumnSpacing = 0;
        MinHeight = resource.Title == "SYSTEM" ? 74 : resource.OverviewOrder is 2 or 3 ? 104 : 92;
        BorderBrush = (Brush)Application.Current.Resources["GridLineBrush"];
        BorderThickness = new Thickness(0, 0, 0, 1);
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(138) });
        ColumnDefinitions.Add(new ColumnDefinition());
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ActivityReadings.WideWidth) });
        var caption = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        var label = new Button
        {
            Content = Label(resource),
            FontSize = ResponsivenessManager.Services.Ui.FontSize(12),
            FontWeight = FontWeights.SemiBold,
            Padding = new Thickness(0),
            MinHeight = 20,
            BorderThickness = new Thickness(0),
            Background = ThemePalette.Brush(Microsoft.UI.Colors.Transparent)
        };
        AutomationProperties.SetName(label, $"Select {Label(resource)} resource");
        label.Click += (_, _) => select();
        caption.Children.Add(label);
        caption.Children.Add(value);
        if (resource.OverviewOrder == 2)
            caption.Children.Add(new TextBlock { Text = resource.AdapterLuid.HasValue ? "Busiest engine" : "Reported GPU busy", FontSize = 9, Foreground = HeatBrushes.Label });
        if (resource.Title is "CPU" or "MEMORY" or "NETWORK")
        {
            var legend = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            foreach (var (text, brush) in new[]
            {
                (resource.Title == "CPU" ? "Total" : resource.Title == "MEMORY" ? "RAM" : "RX", (Brush)accent),
                (resource.Title == "CPU" ? "Core" : resource.Title == "MEMORY" ? "Commit" : "TX", (Brush)HeatBrushes.Label),
            })
            {
                legend.Children.Add(new Border { Width = 8, Height = 2, Background = brush, VerticalAlignment = VerticalAlignment.Center });
                legend.Children.Add(new TextBlock { Text = text, FontSize = 9, Foreground = HeatBrushes.Label });
            }
            caption.Children.Add(legend);
        }
        else caption.Children.Add(subtitle);
        Children.Add(caption);
        primary = new ResourceHistoryVisual(resource.Accent);
        secondary = new ResourceHistoryVisual(ThemePalette.SeriesNeutral3, showGuides: false, fill: false) { Opacity = 0.35 };
        plot.Children.Add(primary);
        plot.Children.Add(secondary);
        plot.Clip = plotClip;
        plot.Children.Add(overlay);
        for (var index = 1; index < 4; index++)
        {
            var guide = new Border
            {
                Width = 1,
                Background = (Brush)Application.Current.Resources["GridLineBrush"],
                Opacity = 0.2,
                HorizontalAlignment = HorizontalAlignment.Left,
                IsHitTestVisible = false
            };
            var fraction = index / 4d;
            plot.SizeChanged += (_, _) => { Canvas.SetLeft(guide, plot.ActualWidth * fraction); guide.Height = plot.ActualHeight; };
            overlay.Children.Add(guide);
        }
        overlay.Children.Add(scaleLabel);
        overlay.Children.Add(cursor);
        scaleLabel.IsHitTestVisible = false;
        primaryMarker = new Border
        {
            Width = 5,
            Height = 5,
            Background = accent,
            CornerRadius = new CornerRadius(3),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        secondaryMarker = new Border
        {
            Width = 5,
            Height = 5,
            Background = HeatBrushes.Neutral,
            CornerRadius = new CornerRadius(3),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        overlay.Children.Add(primaryMarker);
        overlay.Children.Add(secondaryMarker);
        sampleLabel = new Border
        {
            Child = sampleReading,
            Height = 18,
            Padding = new Thickness(4, 1, 4, 1),
            Background = (Brush)Application.Current.Resources["PanelBrush"],
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        overlay.Children.Add(sampleLabel);
        void PositionOverlay()
        {
            plotClip.Rect = new Windows.Foundation.Rect(0, 0, Math.Max(0, plot.ActualWidth), Math.Max(0, plot.ActualHeight));
            cursor.Height = plot.ActualHeight;
            Canvas.SetLeft(scaleLabel, Math.Max(0, plot.ActualWidth - scaleLabel.ActualWidth - 5));
            Canvas.SetLeft(sampleLabel, 4);
            Canvas.SetTop(sampleLabel, Math.Max(0, plot.ActualHeight - 21));
        }
        plot.SizeChanged += (_, _) => PositionOverlay();
        scaleLabel.SizeChanged += (_, _) => PositionOverlay();
        plot.PointerMoved += (_, args) =>
        {
            var fraction = Math.Clamp(args.GetCurrentPoint(plot).Position.X / Math.Max(1, plot.ActualWidth), 0, 1);
            hover(fraction);
        };
        plot.PointerExited += (_, _) => endHover();
        plot.Tapped += (_, _) => select();
        SetColumn(plot, 1);
        Children.Add(plot);
        SetColumn(detail, 2);
        Children.Add(detail);
    }

    public static string Label(ResourceInstrument resource) => resource.Title switch
    {
        "MEMORY" => "Memory",
        "DISK" => "Storage",
        "NETWORK" => "Network",
        "SYSTEM" => "Interrupts",
        var title => title.Split('·')[0].Trim(),
    };

    public void Select(bool selected) => Background = selected ? (Brush)Application.Current.Resources["FrozenSelectionBrush"] : null;

    public void SetDetailWidth(double width)
    {
        ColumnDefinitions[2].Width = new GridLength(width);
        detail.Visibility = width > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    public void StopScrolling()
    {
        primary.StopScrolling();
        secondary.StopScrolling();
    }

    private double? PrimaryValue(MetricHistoryPoint point) => resource.Title switch
    {
        "MEMORY" => point.Values.GetValueOrDefault(nameof(ResourceInstrument.UsagePercent)),
        "NETWORK" => point.Values.GetValueOrDefault("DOWN/s") * 125_000,
        _ => point.Values.GetValueOrDefault(resource.PrimarySeries),
    };

    private double? SecondaryValue(MetricHistoryPoint point) => resource.Title switch
    {
        "CPU" => point.Values.GetValueOrDefault("CORE"),
        "MEMORY" => point.Values.GetValueOrDefault("COMMIT"),
        "NETWORK" => point.Values.GetValueOrDefault("UP/s") * 125_000,
        _ => null,
    };

    public void Hover(double fraction, double timestamp)
    {
        cursor.Visibility = Visibility.Visible;
        Canvas.SetLeft(cursor, Math.Clamp(plot.ActualWidth * fraction, 0, Math.Max(0, plot.ActualWidth - 1)));
        var point = LiveGraph.Nearest(points, timestamp);
        var first = point is null ? null : PrimaryValue(point);
        var second = point is null ? null : SecondaryValue(point);
        var unit = resource.Title == "NETWORK" ? "B/s" : "%";
        string Format(double? measured) => measured is { } number ? ResourceInstrument.Quantity(number, unit) : "--";
        sampleReading.Text = resource.Title switch
        {
            "CPU" => $"Total {Format(first)}  /  Core {Format(second)}",
            "MEMORY" => $"RAM {Format(first)}  /  Commit {Format(second)}",
            "NETWORK" => $"RX {Format(first)}  /  TX {Format(second)}",
            _ => Format(first),
        };
        sampleLabel.Visibility = Visibility.Visible;
        void Marker(Border marker, double? measured)
        {
            marker.Visibility = hasGraphScale && measured is >= 0 && double.IsFinite(measured.Value) ? Visibility.Visible : Visibility.Collapsed;
            if (marker.Visibility == Visibility.Visible && point is not null)
            {
                var sampleFraction = 1 - (renderEnd - point.MonotonicMilliseconds) / (resource.HistoryMinutes * 60_000d);
                Canvas.SetLeft(marker, Math.Clamp(plot.ActualWidth * sampleFraction - 2.5, 0, Math.Max(0, plot.ActualWidth - 5)));
                Canvas.SetTop(marker, Math.Clamp(2 + (plot.ActualHeight - 4) * (1 - Math.Clamp(measured!.Value / graphMaximum, 0, 1)) - 2.5,
                    0, Math.Max(0, plot.ActualHeight - 5)));
            }
        }
        Marker(primaryMarker, first);
        Marker(secondaryMarker, second);
    }

    public void EndHover()
    {
        cursor.Visibility = Visibility.Collapsed;
        primaryMarker.Visibility = secondaryMarker.Visibility = sampleLabel.Visibility = Visibility.Collapsed;
        value.Text = liveText;
    }

    public void Update(MonitorSnapshot snapshot, HardwareCounterSample? hardware, long end)
    {
        renderEnd = end;
        var percent = resource.UsagePercent;
        liveText = resource.Title != "NETWORK" && percent is { } usage ? ResourceInstrument.Quantity(usage, "%")
            : resource.Value is { } measured ? ResourceInstrument.Quantity(measured, resource.Unit) : "--";
        value.Text = liveText;
        subtitle.Text = resource.Title switch
        {
            "CPU" => "Total / busiest core",
            "MEMORY" => "RAM / commit",
            "NETWORK" => "Receive / send",
            "DISK" => "Busiest drive",
            "SYSTEM" => "Busiest core",
            var title when title.Contains('·') => title[(title.IndexOf('·') + 1)..].Trim()
                .Replace("NVIDIA GeForce ", "", StringComparison.Ordinal)
                .Replace("Intel(R) ", "", StringComparison.Ordinal)
                .Replace("Graphics ", "", StringComparison.Ordinal),
            _ => "GPU activity",
        };
        ToolTipService.SetToolTip(subtitle, resource.Title.Contains('·') ? resource.Title : subtitle.Text);
        points = resource.History.Window(end, TimeSpan.FromMinutes(resource.HistoryMinutes));
        var first = points.Select(point => (point.MonotonicMilliseconds, PrimaryValue(point))).ToArray();
        var second = points.Select(point => (point.MonotonicMilliseconds, SecondaryValue(point))).ToArray();
        var network = resource.Title == "NETWORK";
        var linkCapacity = resource.Capacity / 2;
        var cpu = resource.Title == "CPU";
        var maximum = network ? linkCapacity ?? 0
            : cpu ? Math.Ceiling(Math.Max(100, first.Concat(second).Where(point => point.Item2 is >= 0 && double.IsFinite(point.Item2.Value))
                .Select(point => point.Item2!.Value).DefaultIfEmpty(0).Max()) / 25) * 25
            : 100;
        if (network && maximum <= 0)
            maximum = Math.Max(1, first.Concat(second).Where(point => point.Item2 is >= 0)
                .Select(point => point.Item2!.Value).DefaultIfEmpty(0).Max());
        hasGraphScale = maximum > 0;
        graphMaximum = hasGraphScale ? maximum : 1;
        primary.Update(hasGraphScale ? first : [], end, graphMaximum, resource.HistoryMinutes * 60);
        secondary.Visibility = resource.Title is "CPU" or "MEMORY" or "NETWORK" ? Visibility.Visible : Visibility.Collapsed;
        if (secondary.Visibility == Visibility.Visible) secondary.Update(hasGraphScale ? second : [], end, graphMaximum, resource.HistoryMinutes * 60);
        scaleLabel.Text = network
            ? $"0 - {ResourceInstrument.Quantity(maximum, "B/s")} / direction ({(linkCapacity is > 0 ? "link rate" : "observed")})"
            : $"0-{maximum:0}%";
        if (resource.Title == "NETWORK")
            AutomationProperties.SetHelpText(plot, linkCapacity is > 0
                ? "Summed reported adapter link rates per direction, including virtual interfaces. Not Internet speed or available throughput."
                : "Scaled to observed interface traffic, not link capacity or possible throughput. Virtual interfaces can count the same traffic more than once.");
        if (resource.OverviewOrder == 2)
        {
            scaleLabel.Text = resource.AdapterLuid.HasValue ? "Busiest WDDM engine / 0-100%" : "Reported GPU busy / 0-100%";
            AutomationProperties.SetHelpText(plot, "Fixed 0 to 100 percent scale. WDDM shows the busiest reported engine, not combined GPU capacity. Memory occupancy is shown separately.");
        }
        RenderDetails(snapshot, hardware);
        AutomationProperties.SetName(plot, $"{Label(resource)}, {liveText}, history scale {scaleLabel.Text}");
        AutomationProperties.SetAccessibilityView(plot, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Content);
    }

    private void RenderDetails(MonitorSnapshot snapshot, HardwareCounterSample? hardware)
    {
        usedDetails.Clear();
        textIndex = 0;
        detailPosition = 0;
        CardMetric Metric(string name) => resource.Metrics.FirstOrDefault(metric => metric.Label == name);
        string Text(string name) => Metric(name).Text ?? "--";
        if (resource.Title == "CPU")
        {
            var native = snapshot.CpuCounters is { } cpu && Environment.TickCount64 - cpu.MonotonicMilliseconds is >= 0 and <= 3500
                ? cpu.Processors : null;
            var values = native is { Count: > 0 } ? native.Select(processor => processor.LoadPercent ?? double.NaN).ToArray()
                : snapshot.System is { CpuCoreClocksAvailable: true } telemetry ? telemetry.CpuCoreBusyPercent : null;
            if (values is { Length: > 0 })
            {
                const int columns = 8;
                AddText($"{values.Length} logical CPUs");
                while (coreGrid.ColumnDefinitions.Count < columns) coreGrid.ColumnDefinitions.Add(new ColumnDefinition());
                while (coreGrid.RowDefinitions.Count < (values.Length + columns - 1) / columns)
                    coreGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                while (coreCells.Count < values.Length)
                {
                    var cell = new Border { Height = 6, Background = accent, CornerRadius = new CornerRadius(1) };
                    SetColumn(cell, coreCells.Count % columns);
                    SetRow(cell, coreCells.Count / columns);
                    coreGrid.Children.Add(cell);
                    coreCells.Add(cell);
                    var visual = ElementCompositionPreview.GetElementVisual(cell);
                    visual.Opacity = 0.16f;
                    if (animationsEnabled)
                    {
                        var transition = visual.Compositor.CreateScalarKeyFrameAnimation();
                        transition.Target = "Opacity";
                        transition.Duration = TimeSpan.FromMilliseconds(300);
                        transition.InsertExpressionKeyFrame(1, "this.FinalValue");
                        var implicitAnimations = visual.Compositor.CreateImplicitAnimationCollection();
                        implicitAnimations["Opacity"] = transition;
                        visual.ImplicitAnimations = implicitAnimations;
                    }
                    coreVisuals.Add(visual);
                }
                for (var index = 0; index < coreCells.Count; index++)
                {
                    coreCells[index].Visibility = index < values.Length ? Visibility.Visible : Visibility.Collapsed;
                    if (index >= values.Length) continue;
                    var valid = double.IsFinite(values[index]) && values[index] >= 0;
                    coreVisuals[index].Opacity = valid ? (float)(0.16 + Math.Clamp(values[index] / 100, 0, 1) * 0.84) : 0.05f;
                    var identity = native is { Count: > 0 } ? native[index].Processor : index.ToString();
                    ToolTipService.SetToolTip(coreCells[index], $"Logical CPU {identity}: {(valid ? $"{values[index]:0}%" : "unavailable")}");
                }
                UseDetail(coreGrid);
            }
            else AddText("Per-core readings unavailable");
            AddText($"{Text("GHz")} GHz    {Text("TEMP")}    {Text("WATTS")} W");
        }
        else if (resource.Title == "MEMORY")
        {
            AddBar("RAM", resource.UsagePercent, 100, $"{Text("RAM GB")} GB", accent);
            AddBar("Commit", Metric("COMMIT").GraphValue, 100, Text("COMMIT"), HeatBrushes.Label);
            AddText($"{Text("PAGE-INS/s")} page-ins/s");
        }
        else if (resource.OverviewOrder == 2)
        {
            var gpu = resource.AdapterLuid is { } luid ? snapshot.GpuAdapters.FirstOrDefault(sample => sample.Adapter.Luid == luid) : null;
            var busiest = gpu?.BusiestEngine;
            AddBar("Busiest engine", resource.Value, 100,
                busiest is { } engine ? $"{WindowsGpuSample.EngineLabel(engine.Key)}: {liveText}" : liveText, accent);
            var memory = resource.Metrics.FirstOrDefault(metric => metric.Label is "DEDICATED GB" or "VRAM GB");
            AddBar(memory.Label == "DEDICATED GB" ? "Dedicated" : "VRAM", memory.GraphValue, memory.GraphMaximum ?? 0, $"{memory.Text ?? "--"} GB", HeatBrushes.Label);
            if (resource.Metrics.FirstOrDefault(metric => metric.Label == "SHARED GB") is { Label: not null } shared)
                AddBar("Shared", shared.GraphValue, shared.GraphMaximum ?? 0, $"{shared.Text ?? "--"} GB", HeatBrushes.Label);
            AddText($"{Text("TEMP")}   /   {Text("WATTS")} W   /   {Text("GHz")} GHz");
        }
        else if (resource.Title == "DISK")
        {
            foreach (var drive in (hardware?.Disks ?? new Dictionary<int, DiskCounters>()).OrderBy(pair => pair.Key))
                AddBar($"Disk {drive.Key} {drive.Value.Volumes}", drive.Value.ActivePercent, 100,
                    double.IsFinite(drive.Value.ActivePercent) ? $"{drive.Value.ActivePercent:0}%" : "--", accent);
            AddText($"R {Text("READ/s")}    W {Text("WRITE/s")}");
        }
        else if (resource.Title == "NETWORK")
        {
            AddText($"RX  {Text("DOWN/s")}");
            AddText($"TX  {Text("UP/s")}");
            AddText($"Gateway  {Text("GW PROBE ms")} ms");
        }
        else
        {
            AddText($"CPU wait p99  {Text("CPU WAIT ms")} ms");
            AddText($"Hardware errors  {Text("HW ERRORS")}");
        }
        foreach (var child in detail.Children)
            if (!usedDetails.Contains(child)) child.Visibility = Visibility.Collapsed;
    }

    private void UseDetail(UIElement child)
    {
        var index = detail.Children.IndexOf(child);
        if (index != detailPosition)
        {
            if (index >= 0) detail.Children.RemoveAt(index);
            detail.Children.Insert(Math.Min(detailPosition, detail.Children.Count), child);
        }
        detailPosition++;
        usedDetails.Add(child);
        child.Visibility = Visibility.Visible;
    }

    private void AddText(string text)
    {
        var index = textIndex++;
        if (!detailTexts.TryGetValue(index, out var label))
        {
            label = new TextBlock { FontSize = ResponsivenessManager.Services.Ui.FontSize(10), Foreground = HeatBrushes.Label, TextTrimming = TextTrimming.CharacterEllipsis };
            detailTexts.Add(index, label);
        }
        label.Text = text;
        UseDetail(label);
    }

    private void AddBar(string label, double? measured, double maximum, string text, Brush brush)
    {
        if (!detailBars.TryGetValue(label, out var entry))
        {
            var line = new Grid { ColumnSpacing = 8, RowSpacing = 2 };
            line.ColumnDefinitions.Add(new ColumnDefinition());
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            line.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            line.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            line.Children.Add(new TextBlock { Text = label, FontSize = ResponsivenessManager.Services.Ui.FontSize(10), Foreground = HeatBrushes.Label, TextTrimming = TextTrimming.CharacterEllipsis });
            var number = new TextBlock { FontSize = ResponsivenessManager.Services.Ui.FontSize(10) };
            SetColumn(number, 1);
            line.Children.Add(number);
            var bar = new ResourceActivityMeter(((SolidColorBrush)brush).Color);
            AutomationProperties.SetName(bar, $"{Label(resource)} {label}");
            SetRow(bar, 1);
            SetColumnSpan(bar, 2);
            line.Children.Add(bar);
            entry = (line, number, bar);
            detailBars.Add(label, entry);
        }
        entry.Number.Text = text;
        entry.Meter.Update(measured, maximum);
        ToolTipService.SetToolTip(entry.Row, $"{label}: {text}");
        UseDetail(entry.Row);
    }
}
