using ResponsivenessManager.Services;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.ResourceMonitor;
using ResponsivenessManager.ViewModels;

namespace ResponsivenessManager.Controls;

internal sealed class GpuResourceBreakdownVisual : StackPanel
{
    private static readonly Windows.UI.Color[] SeriesColors =
    [
        ThemePalette.SeriesBlue4,
        ThemePalette.SeriesCyan8,
        ThemePalette.SeriesGreen3,
        ThemePalette.SeriesBlue5,
        ThemePalette.SeriesIndigo3,
        ThemePalette.SeriesOrange6
    ];
    private readonly TextBlock heading = new() { Foreground = HeatBrushes.Label, FontSize = ResponsivenessManager.Services.Ui.FontSize(11) };
    private readonly Grid bar = new() { Height = 8, ColumnSpacing = 1 };
    private static readonly Brush[] Brushes = SeriesColors.Select(color => (Brush)ThemePalette.Brush(color)).ToArray();
    private readonly DataTable amounts;

    public GpuResourceBreakdownVisual()
    {
        Spacing = 5;
        Margin = new Thickness(0, 5, 0, 4);
        Visibility = Visibility.Collapsed;
        Children.Add(heading);
        Children.Add(bar);
        amounts = new DataTable("gpu-resource-breakdown",
        [
            TableColumn.Of<GpuResourceAmount>("Reported mapping", 0, row => row.Category, row => row.Category,
                alignRight: false, markerBrush: row => CategoryBrush(row.Category)),
            TableColumn.Of<GpuResourceAmount>("Bytes", 130, row => row.Bytes <= long.MaxValue
                ? ByteUnits.Size((long)row.Bytes) : $"{row.Bytes:N0} B", row => row.Bytes),
        ], row => ((GpuResourceAmount)row).Category, 1, true) { EmptyMessage = "No mappings reported." };
        AutomationProperties.SetAutomationId(amounts, "GpuResourceMappingTable");
        Children.Add(amounts);
    }

    public void Update(GpuResourceBreakdown? result)
    {
        Visibility = result is null ? Visibility.Collapsed : Visibility.Visible;
        if (result is null) return;
        heading.Text = $"Reported GPU mappings · partial · {result.CapturedAt:T}" + (result.Degraded ? " · incomplete" : "");
        ToolTipService.SetToolTip(heading, "Observed mappings, not physical residency. Unsupported and ambiguous resources remain unclassified." +
            (string.IsNullOrWhiteSpace(result.Detail) ? "" : "\n" + result.Detail));
        bar.Children.Clear();
        bar.ColumnDefinitions.Clear();
        amounts.SetRows(result.Amounts);
        amounts.Height = 40 + Math.Max(1, result.Amounts.Count) * 26;
        var total = result.Amounts.Sum(amount => (decimal)amount.Bytes);
        bar.Visibility = total == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (total == 0)
        {
            return;
        }
        for (var index = 0; index < result.Amounts.Count; index++)
        {
            var amount = result.Amounts[index];
            var brush = CategoryBrush(amount.Category);
            var text = amount.Bytes <= long.MaxValue ? ByteUnits.Size((long)amount.Bytes) : $"{amount.Bytes:N0} B";
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength((double)((decimal)amount.Bytes / total), GridUnitType.Star) });
            var segment = new Border { Background = brush, CornerRadius = new CornerRadius(2) };
            Grid.SetColumn(segment, index);
            ToolTipService.SetToolTip(segment, $"{amount.Category}: {text}");
            AutomationProperties.SetName(segment, $"{amount.Category}: {text}");
            bar.Children.Add(segment);
        }
    }

    private static Brush CategoryBrush(string category) => Brushes[category switch
    {
        "D3D11 buffers" => 1, "D3D11 2D textures" => 2, "D3D12 buffers" => 3,
        "D3D12 2D textures" => 4, "Overlapping categories" => 5, _ => 0,
    }];
}
