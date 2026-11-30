using ResponsivenessManager.Services;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.ResourceMonitor;
using ResponsivenessManager.Controls;
using ResponsivenessManager.ViewModels;
using Windows.Foundation;
using Windows.UI;

namespace ResponsivenessManager;

public sealed partial class MainWindow
{
    private const int GraphsTab = 9;
    private readonly LiveGraphHistory graphHistory = new();
    private readonly GraphViewport graphViewport = new();
    private readonly HashSet<string> graphSelection = ["cpu", "gpu", "memory", "cpu-wait"];
    private readonly Dictionary<string, SolidColorBrush> graphBrushes = [];
    private readonly Dictionary<string, string> graphStatistics = [];
    private readonly Dictionary<string, TextBlock> graphDetailReadouts = [];
    private readonly Grid graphPlotLayout = new();
    private readonly Grid graphDetailRows = new();
    private readonly ColumnDefinition graphDetailColumn = new() { Width = new GridLength(0) };
    private string graphDetailSelection = "";
    private bool graphDetailsInline;
    private readonly Canvas graphCanvas = new() { Background = ThemePalette.Brush(Colors.Transparent) };
    private readonly Canvas graphCursor = new() { IsHitTestVisible = false };
    private readonly Line graphCursorLine = new() { Stroke = HeatBrushes.Neutral, StrokeThickness = 1,
        StrokeDashArray = new DoubleCollection { 3, 3 }, Visibility = Visibility.Collapsed };
    private readonly TextBlock graphCursorLabel = new() { FontSize = ResponsivenessManager.Services.Ui.FontSize(12),
        Foreground = HeatBrushes.Neutral, Visibility = Visibility.Collapsed };
    private readonly Grid graphPlot = new() { MinHeight = 160 };
    private readonly ScrollViewer graphPlotScroll = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly TextBlock graphStatus = new() { FontSize = ResponsivenessManager.Services.Ui.FontSize(12), Foreground = HeatBrushes.Label };
    private readonly Button graphLive = new() { Content = "Freeze" };
    private readonly ComboBox graphRange = new() { Width = 125 };
    private IReadOnlyList<MetricHistoryPoint> graphPoints = [];
    private long graphOldest, graphLatest;
    private double? graphPointerX, graphDragX;
    private long graphLastPanDraw;
    private bool graphsBuilt;
    private const double GraphLeft = 75, GraphRight = 20, GraphTop = 34, GraphBottom = 30;

    private void BuildGraphs()
    {
        graphSelection.Clear();
        foreach (var id in settings.GraphMetrics ?? [])
            if (LiveGraph.Metrics.Any(metric => metric.Id == id)) graphSelection.Add(id);
        foreach (var metric in LiveGraph.Metrics)
        {
            var readout = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 12, 0),
                FontSize = ResponsivenessManager.Services.Ui.FontSize(12) };
            graphDetailReadouts[metric.Id] = readout;
            graphDetailRows.Children.Add(readout);
        }
        GraphsView.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(250) });
        GraphsView.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var sidebar = new StackPanel { Spacing = 6, Padding = new Thickness(14) };
        sidebar.Children.Add(new TextBlock { Text = "METRICS", FontSize = ResponsivenessManager.Services.Ui.FontSize(12), FontWeight = FontWeights.SemiBold });
        Color[] colors = [
            ThemePalette.SeriesSky, ThemePalette.SeriesRose1,
            ThemePalette.SeriesOrange1, ThemePalette.SeriesIndigo1,
            ThemePalette.SeriesTeal2, ThemePalette.SeriesRed1,
            ThemePalette.SeriesPurple1, ThemePalette.SeriesGold1,
            ThemePalette.SeriesRed2,
            ThemePalette.SeriesCyan1, ThemePalette.SeriesMagenta1,
            ThemePalette.SeriesBlue1, ThemePalette.SeriesLime1,
            ThemePalette.SeriesRose2, ThemePalette.SeriesCyan2,
            ThemePalette.SeriesOrange2, ThemePalette.SeriesBlue2,
            ThemePalette.SeriesNeutral1, ThemePalette.SeriesGreen1];
        var index = 0;
        foreach (var group in LiveGraph.Metrics.GroupBy(metric => metric.Group))
        {
            sidebar.Children.Add(new TextBlock { Text = group.Key, FontSize = ResponsivenessManager.Services.Ui.FontSize(12), Margin = new Thickness(0, 12, 0, 0),
                Foreground = HeatBrushes.Label });
            foreach (var metric in group)
            {
                var brush = ThemePalette.Brush(colors[index++ % colors.Length]);
                graphBrushes[metric.Id] = brush;
                var text = new TextBlock { Text = metric.Name, FontSize = ResponsivenessManager.Services.Ui.FontSize(12), Foreground = brush };
                var check = new CheckBox { Content = text, IsChecked = graphSelection.Contains(metric.Id), MinHeight = 28 };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(check, metric.Name);
                check.Checked += (_, _) =>
                {
                    graphSelection.Add(metric.Id);
                    RenderGraphs();
                };
                check.Unchecked += (_, _) => { graphSelection.Remove(metric.Id); RenderGraphs(); };
                sidebar.Children.Add(check);
            }
        }
        GraphsView.Children.Add(new ScrollViewer { Content = sidebar, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        var body = new Grid { Padding = new Thickness(12), RowSpacing = 10 };
        Grid.SetColumn(body, 1);
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        GraphsView.Children.Add(body);
        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        toolbar.Children.Add(new TextBlock { Text = "Live graphs", FontSize = ResponsivenessManager.Services.Ui.FontSize(20), FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center });
        foreach (var range in new[] { ("30 seconds", 30), ("1 minute", 60), ("5 minutes", 300), ("15 minutes", 900) })
            graphRange.Items.Add(new ComboBoxItem { Content = range.Item1, Tag = range.Item2 });
        graphRange.SelectedIndex = settings.GraphRangeSeconds switch { 30 => 0, 300 => 2, 900 => 3, _ => 1 };
        graphViewport.SetRange(TimeSpan.FromSeconds((int)((ComboBoxItem)graphRange.SelectedItem).Tag), graphLatest);
        graphRange.SelectionChanged += (_, _) =>
        {
            if (graphRange.SelectedItem is ComboBoxItem { Tag: int seconds })
                graphViewport.SetRange(TimeSpan.FromSeconds(seconds), graphLatest);
            RenderGraphs();
        };
        toolbar.Children.Add(graphRange);
        graphLive.Click += (_, _) =>
        {
            if (graphViewport.Following) graphViewport.Freeze();
            else graphViewport.Resume(graphLatest);
            RenderGraphs();
        };
        toolbar.Children.Add(graphLive);
        var reset = new Button { Content = "Reset zoom" };
        reset.Click += (_, _) =>
        {
            var seconds = graphRange.SelectedItem is ComboBoxItem { Tag: int value } ? value : 60;
            graphViewport.SetRange(TimeSpan.FromSeconds(seconds), graphLatest);
            RenderGraphs();
        };
        toolbar.Children.Add(reset);
        body.Children.Add(new ScrollViewer { Content = toolbar, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled });
        var help = new TextBlock
        {
            Text = "Hover: values · Wheel: zoom · Drag: pan · Double-click: live. GPU history resets when the selected adapter changes.",
            FontSize = ResponsivenessManager.Services.Ui.FontSize(12), Foreground = HeatBrushes.Label, TextWrapping = TextWrapping.Wrap,
        };
        Grid.SetRow(help, 1);
        body.Children.Add(help);
        graphPlot.Background = (Brush)Application.Current.Resources["CardBrush"];
        graphPlot.CornerRadius = new CornerRadius(8);
        graphPlot.Height = 200;
        graphPlot.Children.Add(graphCanvas);
        graphPlot.Children.Add(graphCursor);
        graphCursor.Children.Add(graphCursorLine);
        graphCursor.Children.Add(graphCursorLabel);
        graphPlotLayout.ColumnDefinitions.Add(new ColumnDefinition());
        graphPlotLayout.ColumnDefinitions.Add(graphDetailColumn);
        graphPlotLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        graphPlotLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        graphPlotLayout.Children.Add(graphPlot);
        graphPlotLayout.Children.Add(graphDetailRows);
        graphPlotScroll.Content = graphPlotLayout;
        graphPlotScroll.SizeChanged += (_, _) =>
        {
            var width = ActivityReadings.WidthFor(graphPlotScroll.ActualWidth);
            graphDetailColumn.Width = new GridLength(width);
            graphDetailsInline = width > 0;
            Grid.SetColumn(graphDetailRows, graphDetailsInline ? 1 : 0);
            Grid.SetRow(graphDetailRows, graphDetailsInline ? 0 : 1);
            graphDetailSelection = "";
            RenderGraphs();
        };
        Grid.SetRow(graphPlotScroll, 2);
        body.Children.Add(graphPlotScroll);
        Grid.SetRow(graphStatus, 3);
        body.Children.Add(graphStatus);
        graphCanvas.SizeChanged += (_, _) => RenderGraphs();
        graphCanvas.PointerMoved += GraphPointerMoved;
        graphCanvas.PointerExited += (_, _) =>
        {
            if (graphDragX is not null) return;
            graphPointerX = null;
            UpdateGraphCursor();
        };
        graphCanvas.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(graphCanvas).Properties.IsLeftButtonPressed) return;
            graphDragX = e.GetCurrentPoint(graphCanvas).Position.X;
            graphCanvas.CapturePointer(e.Pointer);
            graphViewport.Freeze();
            e.Handled = true;
        };
        graphCanvas.PointerReleased += (_, e) =>
        {
            graphDragX = null;
            graphCanvas.ReleasePointerCapture(e.Pointer);
            RenderGraphs();
        };
        graphCanvas.PointerCaptureLost += (_, _) => { graphDragX = null; RenderGraphs(); };
        graphCanvas.PointerWheelChanged += (_, e) =>
        {
            var point = e.GetCurrentPoint(graphCanvas);
            graphViewport.Zoom(point.Properties.MouseWheelDelta > 0 ? 0.75 : 1 / 0.75,
                (point.Position.X - GraphLeft) / PlotWidth, graphOldest, graphLatest);
            RenderGraphs();
            e.Handled = true;
        };
        graphCanvas.DoubleTapped += (_, _) => { graphViewport.Resume(graphLatest); RenderGraphs(); };
        graphsBuilt = true;
    }

    private double PlotWidth => Math.Max(1, graphCanvas.ActualWidth - GraphLeft - GraphRight);

    private void ObserveGraphs(MonitorSnapshot snapshot)
    {
        var gpuChanged = graphHistory.Add(snapshot);
        graphLatest = snapshot.MonotonicMilliseconds;
        graphOldest = Math.Max(0, graphLatest - MetricHistory.RetentionMilliseconds);
        var oldEnd = graphViewport.EndMilliseconds;
        graphViewport.Update(graphOldest, graphLatest);
        if (!paused && !minimized && currentTab == GraphsTab && (gpuChanged || graphViewport.Following || oldEnd != graphViewport.EndMilliseconds))
            RenderGraphs();
    }

    private void GraphPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var x = e.GetCurrentPoint(graphCanvas).Position.X;
        if (graphDragX is { } previous)
        {
            graphViewport.Pan((previous - x) / PlotWidth * graphViewport.DurationMilliseconds, graphOldest, graphLatest);
            graphDragX = x;
            if (Environment.TickCount64 - graphLastPanDraw >= 33)
            {
                graphLastPanDraw = Environment.TickCount64;
                RenderGraphs();
            }
        }
        graphPointerX = x;
        UpdateGraphCursor();
    }

    private void RenderGraphs()
    {
        if (!graphsBuilt || currentTab != GraphsTab || graphCanvas.ActualWidth < 100 || graphCanvas.ActualHeight < 100) return;
        graphCanvas.Children.Clear();
        graphPoints = graphHistory.Window((long)graphViewport.EndMilliseconds, TimeSpan.FromMilliseconds(graphViewport.DurationMilliseconds));
        var selected = LiveGraph.Metrics.Where(metric => graphSelection.Contains(metric.Id)).ToArray();
        var selection = string.Join("|", selected.Select(metric => metric.Id));
        if (selection != graphDetailSelection)
        {
            graphDetailSelection = selection;
            graphDetailRows.RowDefinitions.Clear();
            for (var lane = 0; lane < selected.Length; lane++)
            {
                graphDetailRows.RowDefinitions.Add(new RowDefinition
                {
                    Height = graphDetailsInline ? new GridLength(1, GridUnitType.Star) : GridLength.Auto
                });
                Grid.SetRow(graphDetailReadouts[selected[lane].Id], lane);
                graphDetailReadouts[selected[lane].Id].Margin = graphDetailsInline
                    ? new Thickness(16, 0, 12, 0) : new Thickness(16, 8, 12, 8);
            }
        }
        graphStatistics.Clear();
        foreach (var metric in selected)
        {
            var values = graphPoints.Select(point => LiveGraph.Value(point, metric.Id)).OfType<double>().ToArray();
            graphStatistics[metric.Id] = values.Length > 0
                ? $"Min {values.Min():G4}   Avg {values.Average():G4}   Max {values.Max():G4}"
                : "Unavailable";
        }
        graphLive.Content = graphViewport.Following ? "Freeze" : "Go live";
        if (selected.Length == 0 || graphPoints.Count == 0)
        {
            GraphText(selected.Length == 0 ? "Select metrics on the left." : "Waiting for samples in this time range.", 20, 20, HeatBrushes.Label);
            graphStatus.Text = selected.Length == 0 ? "No metrics selected." : "Waiting for samples.";
            UpdateGraphCursor();
            return;
        }
        var desiredHeight = Math.Max(graphPlotScroll.ActualHeight, selected.Length * 180);
        if (Math.Abs(graphPlot.Height - desiredHeight) > 1)
        {
            graphPlot.Height = desiredHeight;
            return;
        }
        var height = Math.Max(1, graphCanvas.ActualHeight / selected.Length);
        for (var lane = 0; lane < selected.Length; lane++)
        {
            var metric = selected[lane];
            var top = lane * height + GraphTop;
            var plotHeight = Math.Max(1, height - GraphTop - GraphBottom);
            var maximum = LiveGraph.Maximum(graphPoints, new[] { metric });
            var scaleKind = metric.FixedMaximum == maximum ? "fixed" : "auto";
            GraphText($"{metric.Name}  ·  {metric.Unit}  ·  {scaleKind} scale", GraphLeft, lane * height + 6, graphBrushes[metric.Id]);
            for (var tick = 0; tick <= 4; tick++)
            {
                var y = top + tick * plotHeight / 4;
                GraphLine(GraphLeft, y, graphCanvas.ActualWidth - GraphRight, y,
                    (Brush)Application.Current.Resources["GridLineBrush"]);
                GraphText($"{maximum * (1 - tick / 4d):G4}", 4, y - 8, HeatBrushes.Label);
            }
            for (var tick = 0; tick <= 4; tick++)
            {
                var x = GraphLeft + tick * PlotWidth / 4;
                GraphLine(x, top, x, top + plotHeight, (Brush)Application.Current.Resources["GridLineBrush"]);
                var time = graphPoints[^1].Time.AddMilliseconds(graphViewport.StartMilliseconds +
                    tick * graphViewport.DurationMilliseconds / 4 - graphPoints[^1].MonotonicMilliseconds);
                GraphText(time.ToString("HH:mm:ss"), Math.Clamp(x - 25, 0, graphCanvas.ActualWidth - 60),
                    top + plotHeight + 4, HeatBrushes.Label);
            }
            var geometry = new FilledGraphGeometry(top + plotHeight, showIsolatedPoints: true);
            long? previous = null;
            foreach (var sample in graphPoints)
            {
                var value = LiveGraph.Value(sample, metric.Id);
                if (value is null) { geometry.Break(); previous = null; continue; }
                var point = new Point(GraphLeft + (sample.MonotonicMilliseconds - graphViewport.StartMilliseconds) /
                    graphViewport.DurationMilliseconds * PlotWidth, top + plotHeight * (1 - value.Value / maximum));
                if (previous is { } last && sample.MonotonicMilliseconds - last > 3000) geometry.Break();
                geometry.Add(point);
                previous = sample.MonotonicMilliseconds;
            }
            geometry.Break();
            graphCanvas.Children.Add(new Microsoft.UI.Xaml.Shapes.Path { Data = geometry.Areas, Fill = graphBrushes[metric.Id],
                Opacity = 0.25, IsHitTestVisible = false });
            graphCanvas.Children.Add(new Microsoft.UI.Xaml.Shapes.Path { Data = geometry.Lines, Stroke = graphBrushes[metric.Id],
                StrokeThickness = 1.7, StrokeLineJoin = PenLineJoin.Round, IsHitTestVisible = false });
        }
        graphStatus.Text = $"{(graphViewport.Following ? "LIVE" : "FROZEN")}  |  {graphViewport.DurationMilliseconds / 1000:0.#} s window  |  " +
            $"{graphPoints.Count} samples  |  Per-metric scale · Gaps = unavailable";
        UpdateGraphCursor();
    }

    private void UpdateGraphCursor()
    {
        var time = graphPointerX is { } x ? graphViewport.StartMilliseconds +
            Math.Clamp((x - GraphLeft) / PlotWidth, 0, 1) * graphViewport.DurationMilliseconds : graphViewport.EndMilliseconds;
        var sample = graphPointerX is null ? graphPoints.LastOrDefault() : LiveGraph.Nearest(graphPoints, time);
        if (graphPointerX is not null && sample is not null)
        {
            var cursorX = GraphLeft + (sample.MonotonicMilliseconds - graphViewport.StartMilliseconds) / graphViewport.DurationMilliseconds * PlotWidth;
            graphCursorLine.X1 = graphCursorLine.X2 = cursorX;
            graphCursorLine.Y1 = GraphTop;
            graphCursorLine.Y2 = graphCanvas.ActualHeight - GraphBottom;
            graphCursorLine.Visibility = Visibility.Visible;
            graphCursorLabel.Text = sample.Time.ToString("HH:mm:ss.fff");
            graphCursorLabel.Visibility = Visibility.Visible;
            Canvas.SetLeft(graphCursorLabel, Math.Clamp(cursorX + 8, GraphLeft, Math.Max(GraphLeft, graphCanvas.ActualWidth - 110)));
            Canvas.SetTop(graphCursorLabel, 5);
        }
        else
        {
            graphCursorLine.Visibility = Visibility.Collapsed;
            graphCursorLabel.Visibility = Visibility.Collapsed;
        }
        foreach (var metric in LiveGraph.Metrics)
        {
            var detail = graphDetailReadouts[metric.Id];
            var selected = graphSelection.Contains(metric.Id);
            detail.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            if (!selected) continue;
            var current = sample is null ? null : LiveGraph.Value(sample, metric.Id);
            var reading = current is { } value ? $"{value:G4} {metric.Unit}" : "--";
            var timeLabel = sample is null ? "No samples in this range" :
                $"{(graphPointerX is null ? "Latest" : "Cursor")} · {sample.Time:HH:mm:ss.fff}";
            var text = $"{metric.Name}\n{reading}\n{timeLabel}\n{graphStatistics.GetValueOrDefault(metric.Id, "Unavailable")}";
            if (detail.Text != text) detail.Text = text;
        }
    }

    private void GraphText(string text, double x, double y, Brush brush)
    {
        var label = new TextBlock { Text = text, FontSize = ResponsivenessManager.Services.Ui.FontSize(11), Foreground = brush, IsHitTestVisible = false };
        Canvas.SetLeft(label, x);
        Canvas.SetTop(label, y);
        graphCanvas.Children.Add(label);
    }

    private void GraphLine(double x1, double y1, double x2, double y2, Brush brush) =>
        graphCanvas.Children.Add(new Line { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
            Stroke = brush, StrokeThickness = 1, IsHitTestVisible = false });
}
