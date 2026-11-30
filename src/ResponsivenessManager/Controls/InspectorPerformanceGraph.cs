using ResponsivenessManager.Services;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.ResourceMonitor;
using ResponsivenessManager.ViewModels;
using Windows.Foundation;

namespace ResponsivenessManager.Controls;

internal sealed class InspectorPerformanceGraph : Grid
{
    private readonly List<(TextBlock Label, Canvas Plot, Func<InspectorSample, double?> Read, string Name, string Unit, double? FixedMaximum)> charts = [];
    private IReadOnlyList<InspectorSample> samples = [];
    private bool latestAvailable = true;

    public InspectorPerformanceGraph() : this(false) { }

    public InspectorPerformanceGraph(bool gpu, bool compact = false)
    {
        ColumnDefinitions.Add(new ColumnDefinition());
        ColumnDefinitions.Add(new ColumnDefinition());
        for (var index = 0; index < (gpu ? 1 : 3); index++) RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        ColumnSpacing = 12;
        RowSpacing = 4;
        if (gpu)
        {
            Add("Process busiest GPU engine", "%", sample => sample.Row.GpuAvailable == true ? sample.Row.GpuPercent : null, 100);
            Add("Process dedicated GPU allocation", "MB", sample => sample.Row.GpuMemoryAvailable == true
                ? sample.Row.GpuDedicatedBytes / 1048576.0 : null);
            return;
        }
        Add("CPU (all logical processors)", "%", sample => sample.Row.CpuPercent, 100);
        Add("Working set", "MB", sample => sample.Row.WorkingSetBytes / 1048576.0);
        if (compact) return;
        Add("Disk read", "MB/s", sample => sample.Row.DiskReadRateMBps);
        Add("Disk write", "MB/s", sample => sample.Row.DiskWriteRateMBps);
        Add("Network receive", "Mbps", sample => sample.Row.NetworkReceiveRateMbps);
        Add("Network send", "Mbps", sample => sample.Row.NetworkSendRateMbps);
    }

    public void Update(IReadOnlyList<InspectorSample> value)
    {
        samples = value;
        latestAvailable = true;
        Render();
    }

    public void SetUnavailable()
    {
        latestAvailable = false;
        Render();
    }

    private void Add(string name, string unit, Func<InspectorSample, double?> read, double? fixedMaximum = null)
    {
        var index = charts.Count;
        var label = new TextBlock { FontSize = ResponsivenessManager.Services.Ui.FontSize(11), Foreground = HeatBrushes.Label, TextTrimming = TextTrimming.CharacterEllipsis };
        var plot = new Canvas { Height = 48, Background = ThemePalette.Brush(ThemePalette.PlotSurface) };
        var panel = new StackPanel { Spacing = 2 };
        panel.Children.Add(label);
        panel.Children.Add(plot);
        SetColumn(panel, index % 2);
        SetRow(panel, index / 2);
        Children.Add(panel);
        charts.Add((label, plot, read, name, unit, fixedMaximum));
        plot.SizeChanged += (_, _) => Render();
    }

    private void Render()
    {
        foreach (var (label, plot, read, name, unit, fixedMaximum) in charts)
        {
            plot.Children.Clear();
            var values = samples.Select(read).ToArray();
            var valid = values.Where(value => value is >= 0 && double.IsFinite(value.Value)).Select(value => value!.Value).ToArray();
            var maximum = GraphScale.Maximum(valid, fixedMaximum);
            var last = latestAvailable ? values.LastOrDefault() : null;
            var duration = samples.Count > 1 ? Math.Max(0, (samples[^1].MonotonicMilliseconds - samples[0].MonotonicMilliseconds) / 1000d) : 0;
            label.Text = $"{name}: {(last is >= 0 && double.IsFinite(last.Value) ? ByteUnits.Quantity(last.Value, unit, "G4") : "unavailable")}   (0–{ByteUnits.Quantity(maximum, unit, "G4")}{(fixedMaximum is null || maximum != fixedMaximum ? ", auto" : "")}; {duration:0.#} s)";
            ToolTipService.SetToolTip(label, label.Text);
            if (samples.Count < 2 || plot.ActualWidth <= 0 || valid.Length == 0) continue;
            var range = samples[^1].MonotonicMilliseconds - samples[0].MonotonicMilliseconds;
            if (range <= 0) continue;
            var geometry = new FilledGraphGeometry(plot.Height);
            long? previous = null;
            for (var index = 0; index < samples.Count; index++)
            {
                if (values[index] is not { } value || value < 0 || !double.IsFinite(value))
                {
                    geometry.Break();
                    previous = null;
                    continue;
                }
                if (previous is { } timestamp && samples[index].MonotonicMilliseconds - timestamp > 3000) geometry.Break();
                var x = (samples[index].MonotonicMilliseconds - samples[0].MonotonicMilliseconds) * plot.ActualWidth / range;
                var y = maximum > 0 ? plot.Height * (1 - value / maximum) : plot.Height - 1;
                geometry.Add(new Point(x, Math.Clamp(y, 0, plot.Height - 1)));
                previous = samples[index].MonotonicMilliseconds;
            }
            geometry.Break();
            plot.Children.Add(new Microsoft.UI.Xaml.Shapes.Path { Data = geometry.Areas, Fill = HeatBrushes.Accent, Opacity = 0.25, IsHitTestVisible = false });
            plot.Children.Add(new Microsoft.UI.Xaml.Shapes.Path { Data = geometry.Lines, Stroke = HeatBrushes.Accent, StrokeThickness = 1.5, IsHitTestVisible = false });
        }
    }
}
