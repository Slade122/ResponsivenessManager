using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using ResponsivenessManager.Controls;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.ResourceMonitor;
using ResponsivenessManager.ViewModels;

namespace ResponsivenessManager;

public sealed partial class MainWindow
{
    private sealed class CpuInformationRow(StackPanel element, TextBlock value, TextBlock label)
    {
        public StackPanel Element { get; } = element;
        public TextBlock Value { get; } = value;
        public TextBlock Label { get; } = label;
        public string? Detail { get; set; }
    }

    private sealed record CpuInformationView(StackPanel Group, TextBlock Heading, WrapPanel Metrics,
        Dictionary<string, CpuInformationRow> Rows);

    private readonly Dictionary<string, CpuInformationView> cpuInformationViews = [];
    private CpuPowerPolicy? cpuInformationPolicy;
    private long cpuInformationPolicyAt;

    private Grid BuildCpuInformation()
    {
        var panel = new Grid
        {
            RowSpacing = 18,
            ColumnSpacing = 24,
            Margin = new Thickness(0, 12, 0, 8),
            BorderBrush = (Brush)Application.Current.Resources["GridLineBrush"],
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(0, 12, 0, 0),
        };
        var sections = CpuInformation.Build(null, null, null, null);
        foreach (var section in sections)
        {
            var heading = CpuText(section.Title, 14);
            heading.FontWeight = FontWeights.SemiBold;
            AutomationProperties.SetAutomationId(heading, "Cpu" + section.Id + "Heading");
            var metrics = new WrapPanel { HorizontalSpacing = 18, VerticalSpacing = 10 };
            var content = new StackPanel { Spacing = 10, VerticalAlignment = VerticalAlignment.Top };
            content.Children.Add(heading);
            content.Children.Add(metrics);
            var view = new CpuInformationView(content, heading, metrics, []);
            cpuInformationViews.Add(section.Id, view);
            panel.Children.Add(content);
        }
        var columns = 0;
        void ArrangeGroups()
        {
            var count = panel.ActualWidth >= 1200 ? 4 : panel.ActualWidth >= 650 ? 2 : 1;
            if (columns == count) return;
            columns = count;
            panel.ColumnDefinitions.Clear();
            panel.RowDefinitions.Clear();
            for (var index = 0; index < count; index++)
                panel.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            for (var index = 0; index < (sections.Count + count - 1) / count; index++)
                panel.RowDefinitions.Add(new() { Height = GridLength.Auto });
            for (var index = 0; index < sections.Count; index++)
            {
                var group = cpuInformationViews[sections[index].Id].Group;
                Grid.SetColumn(group, index % count);
                Grid.SetRow(group, index / count);
            }
        }
        panel.SizeChanged += (_, _) => ArrangeGroups();
        ArrangeGroups();
        ApplyCpuInformation(null);
        return panel;

    }

    private void ApplyCpuInformation(CpuUsageFrame? frame)
    {
        foreach (var section in CpuInformation.Build(cpuTopology, frame, lastSnapshot?.System, cpuInformationPolicy))
        {
            var view = cpuInformationViews[section.Id];
            var metrics = section.Metrics.Where(metric => IsCpuInformationMetric(section.Id, metric)).ToArray();
            ToolTipService.SetToolTip(view.Heading, section.Detail + "\n" +
                string.Join("\n", section.Metrics.Except(metrics).Select(metric => $"{metric.Label}: {metric.Value}")));
            var active = metrics.Select(metric => metric.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var (id, row) in view.Rows)
                if (!active.Contains(id)) view.Metrics.Children.Remove(row.Element);
            var position = 0;
            foreach (var metric in metrics)
            {
                if (!view.Rows.TryGetValue(metric.Id, out var row))
                {
                    var label = CpuText(metric.Label, 11);
                    label.Foreground = HeatBrushes.Label;
                    label.TextWrapping = TextWrapping.NoWrap;
                    var value = CpuText("", section.Id == "Topology" ? 14 : 18);
                    value.TextWrapping = TextWrapping.NoWrap;
                    value.TextTrimming = TextTrimming.CharacterEllipsis;
                    AutomationProperties.SetAutomationId(value, "Cpu" + section.Id + metric.Id);
                    var line = new StackPanel { Spacing = 2, MaxWidth = 240 };
                    line.Children.Add(value);
                    line.Children.Add(label);
                    row = new(line, value, label);
                    view.Rows.Add(metric.Id, row);
                    view.Metrics.Children.Add(line);
                }
                var previous = view.Metrics.Children.IndexOf(row.Element);
                if (previous != position)
                {
                    if (previous >= 0) view.Metrics.Children.RemoveAt(previous);
                    view.Metrics.Children.Insert(position, row.Element);
                }
                position++;
                var labelChanged = row.Label.Text != metric.Label;
                if (labelChanged) row.Label.Text = metric.Label;
                if (row.Value.Text != metric.Value || labelChanged)
                {
                    row.Value.Text = metric.Value;
                    AutomationProperties.SetName(row.Value, metric.Label + ": " + metric.Value);
                }
                row.Value.Foreground = metric.Value == "--" ? HeatBrushes.Stale : HeatBrushes.Neutral;
                var detail = metric.Label + ": " + metric.Value + "\n" + metric.Detail;
                if (row.Detail == detail) continue;
                row.Detail = detail;
                ToolTipService.SetToolTip(row.Element, detail);
                AutomationProperties.SetHelpText(row.Value, metric.Detail);
            }
        }
    }

    private bool IsCpuInformationMetric(string section, CpuInformationMetric metric) => section switch
    {
        "Load" => metric.Id is "Total" or "Busiest" or "Split",
        "Speed" => metric.Id is "Reported" or "Active" or "Effective",
        "Limits" => metric.Id is "Temperature" or "Power" or "Thermal" or "Cap",
        "Topology" => metric.Id is "Layout" or "Cache" or "Types" or "Ccd" ||
            metric.Id is "Packages" or "Numa" && metric.Value is not ("1" or "--") ||
            metric.Id == "Smt" && cpuTopology?.Cores.Select(core => core.Processors.Count).Distinct().Take(2).Count() > 1,
        _ => false,
    };
}
