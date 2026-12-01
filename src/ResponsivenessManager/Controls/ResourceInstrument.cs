using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.ResourceMonitor;
using ResponsivenessManager.ViewModels;
using Windows.UI;

namespace ResponsivenessManager.Controls;

public readonly record struct CardMetric(string Label, string? Text, Brush? Brush = null, string? ToolTip = null,
    double? GraphValue = null, string GraphUnit = "", double? GraphMaximum = null, bool GraphOnly = false);

/// <summary>Resource telemetry and retained history, independent of its presentation.</summary>
internal sealed class ResourceInstrument(string title, Color accent, Func<ContentDialog, Task<ContentDialogResult>> showDialog,
    Action? openDetails = null, int historyLength = 60)
{
    private readonly Dictionary<string, (string Unit, double? Maximum)> graphMetrics = [];
    private Action? refreshGraph;
    private bool graphOpen;

    public string Title { get; } = title;
    public Color Accent { get; } = accent;
    public Action? OpenDetails { get; } = openDetails;
    public int HistoryMinutes { get; private set; } = historyLength / 60;
    public MetricHistory History { get; } = new();
    public IReadOnlyList<CardMetric> Metrics { get; private set; } = [];
    public string PrimarySeries { get; private set; } = "";
    public string Unit { get; private set; } = "%";
    public double? Value { get; private set; }
    public double? Capacity { get; private set; }
    public ulong? AdapterLuid { get; set; }
    public double? UsagePercent => Unit == "%" ? Value : Capacity is > 0 ? Value / Capacity * 100 : null;
    public int OverviewOrder => Title switch { "CPU" => 0, "MEMORY" => 1, var name when name.StartsWith("GPU") => 2, "DISK" => 3, "NETWORK" => 4, _ => 5 };

    public void SetHistoryMinutes(int minutes)
    {
        if (minutes is not (1 or 5 or 15)) throw new ArgumentOutOfRangeException(nameof(minutes));
        HistoryMinutes = minutes;
    }

    public void Update(IReadOnlyList<CardMetric> metrics, double? sparkValue, double sparkMaximum, Brush? sparkBrush, string sparkToolTip,
        string unit = "%", bool observedScale = false, DateTime? sampleTime = null, long? sampleMilliseconds = null,
        bool render = true)
    {
        Metrics = metrics;
        PrimarySeries = sparkToolTip.Split(',')[0];
        Unit = unit;
        Value = sparkValue is >= 0 && double.IsFinite(sparkValue.Value) ? sparkValue : null;
        Capacity = !observedScale && sparkMaximum > 0 && double.IsFinite(sparkMaximum) ? sparkMaximum : null;
        var values = new Dictionary<string, double?> { [PrimarySeries] = Value };
        values[nameof(UsagePercent)] = UsagePercent;
        graphMetrics[PrimarySeries] = (unit, Capacity);
        foreach (var metric in metrics.Where(metric => metric.GraphUnit.Length > 0))
        {
            values[metric.Label] = metric.GraphValue;
            graphMetrics[metric.Label] = (metric.GraphUnit, metric.GraphMaximum);
        }
        History.Add(sampleMilliseconds ?? Environment.TickCount64, sampleTime ?? DateTime.Now, values);
        if (render) refreshGraph?.Invoke();
    }

    public void AddGap(long milliseconds, DateTime time) => History.Add(milliseconds, time, new Dictionary<string, double?>());

    public static string Quantity(double value, string unit) => unit == "B/s" ? ByteUnits.Rate(value)
        : unit == "%" ? value.ToString(value < 10 ? "0.0'%'" : "0'%'") : ByteUnits.Quantity(value, unit, "0.##");

    public async Task ShowGraphAsync(XamlRoot root)
    {
        if (graphOpen) return;
        graphOpen = true;
        try
        {
            var selection = new ComboBox { Header = "Metric", MinWidth = 180, MaxWidth = 330 };
            foreach (var name in graphMetrics.Keys) selection.Items.Add(name);
            selection.SelectedIndex = 0;
            var range = new ComboBox { Header = "History", MinWidth = 130 };
            var scale = new NumberBox
            {
                Header = "Scale maximum",
                Minimum = 0.001,
                Width = 150,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact
            };
            foreach (var name in new[] { "1 minute", "5 minutes", "15 minutes" }) range.Items.Add(name);
            range.SelectedIndex = HistoryMinutes switch { 15 => 2, 5 => 1, _ => 0 };
            var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
            controls.Children.Add(selection);
            controls.Children.Add(range);
            controls.Children.Add(scale);
            var summary = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = ResponsivenessManager.Services.Ui.FontSize(12) };
            var chart = new ResourceHistoryVisual(Accent, inspect: true) { Height = 250 };
            AutomationProperties.SetAutomationId(chart, "ResourceSensorHistoryPlot");
            var axis = new TextBlock { FontSize = ResponsivenessManager.Services.Ui.FontSize(11), Foreground = HeatBrushes.Label, TextWrapping = TextWrapping.Wrap };
            var body = new StackPanel { Spacing = 12, Width = 740, MaxWidth = Math.Max(260, root.Size.Width - 100) };
            body.Children.Add(controls);
            body.Children.Add(summary);
            body.Children.Add(chart);
            body.Children.Add(axis);
            IReadOnlyList<MetricHistoryPoint> visible = [];
            long end = 0;
            var minutes = 1;
            var fixedScales = new Dictionary<string, double>();
            var updatingScale = false;
            void Draw()
            {
                if (selection.SelectedItem is not string metric) return;
                foreach (var name in graphMetrics.Keys)
                    if (!selection.Items.Contains(name)) selection.Items.Add(name);
                minutes = range.SelectedIndex switch { 1 => 5, 2 => 15, _ => 1 };
                end = Environment.TickCount64;
                visible = History.Window(end, TimeSpan.FromMinutes(minutes));
                var units = graphMetrics[metric].Unit;
                chart.InspectionLabel = metric;
                chart.FormatValue = value => Quantity(value, units);
                AutomationProperties.SetName(chart, $"{Title} {metric} history");
                var points = visible.Select(point => (point.MonotonicMilliseconds, point.Values.GetValueOrDefault(metric))).ToArray();
                var valid = points.Select(point => point.Item2).OfType<double>().ToArray();
                var maximum = scale.Value;
                if (!double.IsFinite(maximum) || maximum <= 0)
                {
                    summary.Text = "Enter a finite, positive scale maximum.";
                    axis.Text = "";
                    chart.Update([], end, 1, minutes * 60);
                    return;
                }
                summary.Text = valid.Length == 0 ? "No measurements available."
                    : $"Min {Quantity(valid.Min(), units)}    Mean {Quantity(valid.Average(), units)}    Max {Quantity(valid.Max(), units)}";
                chart.Update(points, end, maximum, minutes * 60);
                var exceeded = valid.Count(value => value > maximum);
                axis.Text = $"{minutes} minutes to now  |  0 - {Quantity(maximum, units)}  |  Fixed display range" +
                    (exceeded > 0 ? $"; {exceeded} samples exceed the displayed maximum" : "") +
                    ". Gaps mean no samples; history starts with this session.";
            }
            void ChooseMetric()
            {
                if (selection.SelectedItem is not string metric) return;
                var (units, capacity) = graphMetrics[metric];
                updatingScale = true;
                scale.Header = $"Scale maximum ({units})";
                scale.Value = fixedScales.TryGetValue(metric, out var saved) ? saved : GraphScale.FixedMaximum(units, capacity);
                updatingScale = false;
                Draw();
            }
            selection.SelectionChanged += (_, _) => ChooseMetric();
            range.SelectionChanged += (_, _) => Draw();
            scale.ValueChanged += (_, _) =>
            {
                if (updatingScale) return;
                if (selection.SelectedItem is string metric && double.IsFinite(scale.Value) && scale.Value > 0)
                    fixedScales[metric] = scale.Value;
                Draw();
            };
            refreshGraph = Draw;
            ChooseMetric();
            var dialog = new ContentDialog
            {
                XamlRoot = root,
                Title = $"{Title} history",
                Content = new ScrollViewer
                {
                    Content = body,
                    MaxHeight = Math.Max(200, root.Size.Height - 200),
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
                },
                CloseButtonText = "Close",
                PrimaryButtonText = OpenDetails is null ? "" : "CPU details"
            };
            dialog.Resources["ContentDialogMaxWidth"] = 850.0;
            if (await showDialog(dialog) == ContentDialogResult.Primary) OpenDetails?.Invoke();
        }
        finally { refreshGraph = null; graphOpen = false; }
    }
}
