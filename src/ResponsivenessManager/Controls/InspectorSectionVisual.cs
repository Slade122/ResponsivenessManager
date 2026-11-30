using ResponsivenessManager.Services;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.ResourceMonitor;
using ResponsivenessManager.ViewModels;

namespace ResponsivenessManager.Controls;

internal sealed class InspectorSectionVisual : StackPanel
{
    private static readonly Windows.UI.Color[] SeriesColors =
    [
        ThemePalette.SeriesCyan9,
        ThemePalette.SeriesGreen3,
        ThemePalette.SeriesOrange7,
        ThemePalette.SeriesIndigo4,
        ThemePalette.SeriesRose4,
        ThemePalette.SeriesBlue6
    ];
    private readonly TextBlock title = new() { FontSize = 17, FontWeight = FontWeights.SemiBold, Foreground = HeatBrushes.Neutral };
    private readonly TextBlock summary = new() { FontSize = ResponsivenessManager.Services.Ui.FontSize(12), Foreground = HeatBrushes.Label, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock breakdownLabel = new() { FontSize = ResponsivenessManager.Services.Ui.FontSize(11), Foreground = HeatBrushes.Label };
    private readonly Grid bar = new() { Height = 7, ColumnSpacing = 1 };
    private readonly StackPanel breakdown = new() { Spacing = 4 };
    private static readonly Brush[] Brushes = SeriesColors.Select(color => (Brush)ThemePalette.Brush(color)).ToArray();
    private InspectorVisualBreakdown? currentBreakdown;
    private string currentSection = "";

    public InspectorSectionVisual()
    {
        Spacing = 5;
        Children.Add(title);
        Children.Add(summary);
        breakdown.Children.Add(breakdownLabel);
        breakdown.Children.Add(bar);
        Children.Add(breakdown);
    }

    public void Update(string section, IReadOnlyList<InspectorVisualMetric> metrics, InspectorVisualBreakdown? data = null)
    {
        title.Text = section;
        currentSection = section;
        currentBreakdown = data;
        summary.Text = string.Join("    ·    ", metrics.Select(metric => $"{metric.Label} {metric.Value}"));
        summary.Visibility = metrics.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        ToolTipService.SetToolTip(summary, string.Join("\n", metrics.Select(metric => $"{metric.Label}: {metric.Value} — {metric.Detail}")));
        breakdown.Visibility = data is null ? Visibility.Collapsed : Visibility.Visible;
        if (data is null) return;

        breakdownLabel.Text = data.Label + (data.Partial ? " · partial" : "");
        bar.Children.Clear();
        bar.ColumnDefinitions.Clear();
        var total = data.Segments.Sum(segment => segment.Amount);
        for (var index = 0; index < data.Segments.Count; index++)
        {
            var segment = data.Segments[index];
            var brush = Brushes[index % Brushes.Length];
            var value = data.Bytes && segment.Amount <= long.MaxValue
                ? ByteUnits.Size((long)segment.Amount) : segment.Amount.ToString("N0");
            var text = $"{segment.Name} {value}";
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength((double)(segment.Amount / total), GridUnitType.Star) });
            var block = new Border { Background = brush, CornerRadius = new CornerRadius(2) };
            Grid.SetColumn(block, index);
            ToolTipService.SetToolTip(block, text);
            AutomationProperties.SetName(block, text);
            bar.Children.Add(block);
        }
    }

    public Brush? MarkerBrush(string section, InspectorEntry row) =>
        section == currentSection ? MarkerBrush(InspectorVisualBreakdown.CategoryFor(section, row)) : null;

    public Brush? MarkerBrush(string? category)
    {
        if (category is null || currentBreakdown is null) return null;
        for (var index = 0; index < currentBreakdown.Segments.Count; index++)
            if (currentBreakdown.Segments[index].Categories.Contains(category, StringComparer.OrdinalIgnoreCase))
                return Brushes[index % Brushes.Length];
        return null;
    }
}
