using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using ResponsivenessManager.Controls;
using ResponsivenessManager.ViewModels;
using Windows.Foundation;

namespace ResponsivenessManager;

/// <summary>Resizable, auto-fitting columns for the XAML list tables (Processes, Drivers).</summary>
public sealed partial class MainWindow
{
    private ColumnSizer processColumns = null!;
    private ColumnSizer comparisonColumns = null!;
    // Process grid column holding the per-adapter VRAM headers; fixed width set from the adapter count.
    private const int VramColumn = 16;

    private void BuildColumnSizers()
    {
        ColumnSizer.Store = settings.ColumnWidths;

        int[] separators = [1, 5, 14, VramColumn, 17, 22, 26];
        processColumns = new ColumnSizer("processes-v4", ProcessHeader,
            Enumerable.Range(0, ProcessHeader.ColumnDefinitions.Count).Except(separators),
            () => RealizedRows(ProcessList).Prepend(ProcessHeader).Prepend(ProcessGroupHeader),
            column => column == 0 ? MeasureProcessNames() : MeasureCells(processes, ProcessCellText(column)));
        processColumns.WidthsChanged += UpdateProcessExtent;
        var nameGrip = ProcessHeader.Children.OfType<FrameworkElement>()
            .First(child => Grid.GetColumn(child) == 0 && child is not FrozenProcessColumn);
        ProcessHeader.Children.Remove(nameGrip);
        FrozenProcessHeaderContent.Children.Add(nameGrip);
        UpdateProcessExtent();
        ProcessList.ContainerContentChanging += (_, args) =>
        {
            if (!args.InRecycleQueue && args.ItemContainer.ContentTemplateRoot is Grid row)
            {
                processColumns.ApplyTo(row);
                AttachProcessDetails(row);
            }
        };

        comparisonColumns = new ColumnSizer("comparison", ComparisonHeader, Enumerable.Range(0, ComparisonHeader.ColumnDefinitions.Count),
            () => RealizedRows(ComparisonList).Prepend(ComparisonHeader), MeasureComparisonColumn);
        comparisonColumns.WidthsChanged += () => ComparisonTable.MinWidth = Math.Max(600, comparisonColumns.Total + ComparisonTable.Padding.Left + ComparisonTable.Padding.Right);
        ComparisonTable.MinWidth = Math.Max(600, comparisonColumns.Total + ComparisonTable.Padding.Left + ComparisonTable.Padding.Right);
        ComparisonList.ContainerContentChanging += (_, args) =>
        {
            if (!args.InRecycleQueue && args.ItemContainer.ContentTemplateRoot is Grid row)
                comparisonColumns.ApplyTo(row);
        };
    }

    /// <summary>Fits after layout so newly realized rows are measured too.</summary>
    private void QueueColumnFit(ColumnSizer sizer) => DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, sizer.ContentChanged);

    private void UpdateProcessExtent() =>
        ProcessTableGrid.MinWidth = processColumns.Total + ProcessHeader.Padding.Left + ProcessHeader.Padding.Right;

    private static IEnumerable<Grid> RealizedRows(ListViewBase list) =>
        list.ItemsPanelRoot?.Children.OfType<ListViewItem>().Select(item => item.ContentTemplateRoot).OfType<Grid>() ?? [];

    /// <summary>Name-cell hover shows priority, efficiency mode, start time and command line, read only when the tooltip opens.</summary>
    private static void AttachProcessDetails(Grid row)
    {
        if (row.Children.Count == 0 || row.Children[0] is not FrameworkElement name || ToolTipService.GetToolTip(name) is not null)
        {
            return;
        }

        var tip = new ToolTip { MaxWidth = 720 };
        tip.Opened += async (_, _) =>
        {
            if (name.DataContext is not ProcessItem item)
            {
                return;
            }

            if (item.Row is null)
            {
                tip.Content = item.TreeKey.StartsWith("session:", StringComparison.Ordinal)
                    ? "Session total: CPU, memory, disk and network include all processes in this session. RAM can count shared memory more than once."
                    : "Group total: CPU, memory, disk and network include this process and its descendants. Expand to see each process. RAM can count shared memory more than once.";
                return;
            }

            tip.Content = "Loading…";
            var (processId, processName, creationTime) = (item.ProcessId, item.Name, item.Row?.CreateTime ?? 0);
            var text = await Task.Run(() => Core.ResourceMonitor.ProcessDetails.Summary(processId, processName, creationTime));
            if (!tip.IsOpen || !ReferenceEquals(name.DataContext, item) || item.Row is not { } currentRow ||
                item.ProcessId != processId || currentRow.CreateTime != creationTime) return;
            tip.Content = new TextBlock
            {
                Text = text,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
            };
        };
        ToolTipService.SetToolTip(name, tip);
    }

    // Measures view-model text instead of realized XAML cells: walking and re-measuring every cell of every
    // realized row was the manager's dominant UI-thread cost. Cells use CellStyle (Consolas 13, 4 px margins).
    private static readonly FontFamily CellFont = new("Segoe UI");

    private static double MeasureCells<T>(IEnumerable<T> items, Func<T, string>? text)
    {
        if (text is null)
        {
            return 0;
        }

        var widest = 0.0;
        foreach (var item in items)
        {
            var value = text(item);
            widest = Math.Max(widest, TextMeasure.Width(value, 13, CellFont));
        }

        return widest == 0 ? 0 : widest + 8;
    }

    private static Func<ProcessItem, string>? ProcessCellText(int column) => column switch
    {
        2 => item => item.ImpactText,
        3 => item => item.InputText,
        4 => item => item.FramesText,
        6 => item => item.CpuText,
        7 => item => item.BusyText,
        8 => item => item.ThreadText,
        9 => item => item.ThreadsText,
        10 => item => item.SwitchesText,
        11 => item => item.CpuTimeText,
        12 => item => item.CpuShareText,
        13 => item => item.CpuWaitText,
        15 => item => item.GpuText,
        16 => item => item.VramText,
        18 => item => item.MemoryText,
        19 => item => item.PrivateText,
        20 => item => item.FaultsText,
        21 => item => item.HandlesText,
        23 => item => item.ReadText,
        24 => item => item.WriteText,
        25 => item => item.DiskText,
        27 => item => item.DownText,
        28 => item => item.UpText,
        _ => null,
    };

    // Name (13) + PID (11) + optional tag (10 bold), 8 px apart, inside a 4 px margin; mirrors the row template.
    private double MeasureProcessNames()
    {
        var widest = 0.0;
        foreach (var process in processes)
        {
            var width = TextMeasure.Width(process.Name, 13) + 8 + TextMeasure.Width(process.PidText, 11);
            if (process.TreeTotalVisibility == Visibility.Visible)
            {
                width += 8 + TextMeasure.Width("TOTAL", 10);
            }
            if (!string.IsNullOrEmpty(process.TagText))
            {
                width += 8 + TextMeasure.Width(process.TagText, 10, weight: FontWeights.Bold);
            }

            widest = Math.Max(widest, width + process.TreeMargin.Left + (process.TreeExpandVisibility == Visibility.Visible ? 24 : 0) + 4);
        }

        return widest;
    }

    private double MeasureComparisonColumn(int column) => column switch
    {
        0 => comparison.Select(item => TextMeasure.Width(item.Metric, 13, weight: item.MetricWeight) + item.RowPadding.Left)
            .DefaultIfEmpty().Max(),
        1 => MeasureCells(comparison, item => item.Before),
        2 => MeasureCells(comparison, item => item.After),
        3 => MeasureCells(comparison, item => item.Change),
        _ => 0,
    };
}
