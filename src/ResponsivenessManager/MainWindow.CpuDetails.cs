using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.ViewModels;

namespace ResponsivenessManager;

public sealed partial class MainWindow
{
    private void CpuDetails_Click(object sender, RoutedEventArgs e) => _ = ShowCpuDetailsAsync();

    private async Task ShowCpuDetailsAsync()
    {
        if (dialogOpen || closed)
        {
            return;
        }

        var summary = CpuText("Reading Windows CPU counters...", 15);
        var busiestText = CpuText("", 14);
        var policyText = CpuText("", 12);
        var targetText = CpuText("", 12);
        var temperatureText = CpuText("", 12);
        var sampleText = CpuText("", 11);
        var errorText = CpuText("", 12);
        errorText.Foreground = HeatBrushes.ForLevel(0.6);
        var table = new Grid { ColumnSpacing = 16, RowSpacing = 5 };
        foreach (var width in new[] { 55, 60, 65, 90, 70, 85 })
        {
            table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width) });
        }

        var rows = new Dictionary<string, TextBlock[]>();
        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(summary);
        body.Children.Add(busiestText);
        body.Children.Add(policyText);
        body.Children.Add(targetText);
        body.Children.Add(temperatureText);
        ToolTipService.SetToolTip(busiestText, "Threads migrate between processors; these readings are not attributed to the target thread.");
        body.Children.Add(new ScrollViewer { Content = table, MaxHeight = 285, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto });
        body.Children.Add(errorText);
        body.Children.Add(sampleText);

        var dialog = NewDialog("CPU clocks and boost");
        dialog.Resources["ContentDialogMaxWidth"] = 760.0;
        dialog.Resources["ContentDialogBackground"] = Application.Current.Resources["PanelBrush"];
        dialog.Resources["ContentDialogTopOverlay"] = Application.Current.Resources["PanelBrush"];
        dialog.Resources["ContentDialogBorderBrush"] = Application.Current.Resources["GridLineBrush"];
        dialog.Background = (Brush)Application.Current.Resources["PanelBrush"];
        dialog.PrimaryButtonStyle = (Style)Application.Current.Resources["FlatButtonStyle"];
        dialog.CloseButtonStyle = (Style)Application.Current.Resources["FlatButtonStyle"];
        dialog.Content = new ScrollViewer { Content = body, MaxHeight = 640 };
        dialog.CloseButtonText = "Close";
        dialog.PrimaryButtonText = "Power options";
        using var cancellation = new CancellationTokenSource();
        var sampling = Task.Run(async () =>
        {
            try
            {
                var policy = SystemConfigurationReader.ReadCpuPowerPolicy();
                var nextPolicy = DateTime.UtcNow.AddSeconds(5);
                while (!cancellation.IsCancellationRequested)
                {
                    await Task.Delay(1000, cancellation.Token);
                    var reading = ReadCpuCounters();
                    if (DateTime.UtcNow >= nextPolicy)
                    {
                        policy = SystemConfigurationReader.ReadCpuPowerPolicy();
                        nextPolicy = DateTime.UtcNow.AddSeconds(5);
                    }

                    var currentPolicy = policy;
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (!cancellation.IsCancellationRequested && !closed)
                        {
                            ApplyReading(reading, currentPolicy);
                        }
                    });
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                Trace.WriteLine($"CPU details failed: {exception}");
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!cancellation.IsCancellationRequested && !closed)
                    {
                        summary.Text = "CPU diagnostics unavailable";
                        errorText.Text = exception.Message;
                        errorText.Visibility = Visibility.Visible;
                    }
                });
            }
        });

        ContentDialogResult result;
        try
        {
            result = await ShowDialogAsync(dialog);
        }
        finally
        {
            cancellation.Cancel();
            await sampling;
        }

        if (result == ContentDialogResult.Primary && !closed)
        {
            Tool_Click(new Button { Tag = "powercfg.cpl" }, new RoutedEventArgs());
        }

        void ApplyReading(CpuPerformanceSnapshot reading, CpuPowerPolicy policy)
        {
            var valid = reading.Processors.Where(processor => processor.PerformancePercent is not null).ToList();
            var boosting = valid.Count(processor => processor.PerformancePercent > 100);
            summary.Text = valid.Count == 0
                ? "Boost state not exposed in this sample"
                : boosting > 0
                    ? $"Boost reported: {boosting} of {valid.Count} logical processors above nominal"
                    : "No above-nominal performance reported in this sample";
            summary.Foreground = boosting > 0 ? OverlayOnBrush : HeatBrushes.Neutral;
            var busiest = reading.BusiestProcessor;
            busiestText.Text = busiest is null
                ? "Busiest logical processor: not exposed"
                : $"Busiest LP {busiest.Processor}: {busiest.LoadPercent:0}% load | {(busiest.ActualMHz is { } mhz ? $"{mhz / 1000:0.00} GHz" : "clock not exposed")} | {busiest.Boost}";
            busiestText.Foreground = busiest is null ? HeatBrushes.Stale : HeatBrushes.Neutral;
            policyText.Text = $"Plan: {policy.Scheme ?? "not exposed"} | Power: {policy.OnAcPower switch { true => "AC", false => "battery", null => "unknown" }}\n" +
                $"Boost policy: {policy.BoostModeText} | Maximum processor state: {(policy.MaximumState is { } maximum ? $"{maximum}%" : "not exposed")}";
            ToolTipService.SetToolTip(policyText, "Policy permits or restricts boost; firmware and hardware determine the actual clock.");
            policyText.Foreground = policy.BoostMode == 0 || policy.MaximumState < 100 ? HeatBrushes.ForLevel(0.6) : HeatBrushes.Neutral;

            var snapshot = lastSnapshot;
            var target = snapshot?.Processes.FirstOrDefault(process => process.IsTarget);
            targetText.Text = target is null
                ? "No target thread sampled."
                : $"Target: {target.Name} (PID {target.ProcessId}) | Busiest TID: {(target.BusiestThreadId > 0 ? $"{target.BusiestThreadId}" : "--")} | {target.BusiestThreadPercent:0}% of one logical processor\n" +
                    $"Sampled at {snapshot!.Time:HH:mm:ss}";
            ToolTipService.SetToolTip(targetText, "Busy does not prove useful work or CPU-limited frames.");
            temperatureText.Text = snapshot?.System is { CpuTemperatureAvailable: true } system
                ? $"CPU temperature: {system.CpuTemperatureCelsius:0} C (system sensor)"
                : "CPU temperature unavailable.";
            ToolTipService.SetToolTip(temperatureText, "System sensor, not necessarily this thread's core.");
            temperatureText.Foreground = snapshot?.System is { CpuTemperatureAvailable: true } sensors
                ? HeatBrushes.For(Heat.CpuTemperature, sensors.CpuTemperatureCelsius)
                : HeatBrushes.Label;

            if (!rows.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(reading.Processors.Select(processor => processor.Processor)))
            {
                table.Children.Clear();
                table.RowDefinitions.Clear();
                rows.Clear();
            }

            foreach (var processor in reading.Processors)
            {
                if (table.RowDefinitions.Count == 0)
                {
                    var header = AddTableRow(["LP", "LOAD", "GHz", "NOMINAL %", "LIMIT %", "FLAGS"]);
                    ToolTipService.SetToolTip(header[0], "Processor group and logical processor; SMT threads are separate.");
                    ToolTipService.SetToolTip(header[2], "Windows-reported actual frequency.");
                    ToolTipService.SetToolTip(header[3], "Performance while executing relative to nominal; above 100% indicates boost, not remaining headroom.");
                    ToolTipService.SetToolTip(header[4], "Windows-reported performance limit relative to nominal; it does not identify the cause.");
                    ToolTipService.SetToolTip(header[5], "Windows-reported limit flags; 0 means no flags reported.");
                }

                if (!rows.TryGetValue(processor.Processor, out var cells))
                {
                    cells = AddTableRow([processor.Processor, "", "", "", "", ""]);
                    rows.Add(processor.Processor, cells);
                    AutomationProperties.SetAutomationId(cells[2], $"Cpu{processor.Processor}Clock");
                }

                cells[1].Text = processor.LoadPercent is { } load ? $"{load:0}%" : "--";
                cells[1].Foreground = HeatBrushes.For(Heat.CoreLoad, processor.LoadPercent);
                cells[2].Text = processor.ActualMHz is { } clock ? $"{clock / 1000:0.00}" : "--";
                cells[3].Text = processor.PerformancePercent is { } performance ? $"{performance:0}%" : "--";
                cells[3].Foreground = processor.PerformancePercent > 100 ? OverlayOnBrush : HeatBrushes.Neutral;
                ToolTipService.SetToolTip(cells[3], processor.Boost);
                cells[4].Text = processor.LimitPercent is { } limit ? $"{limit:0}%" : "--";
                cells[4].Foreground = HeatBrushes.For(Heat.CpuLimit, processor.LimitPercent);
                cells[5].Text = processor.LimitFlags is { } flags ? $"0x{flags:X}" : "--";
                cells[5].Foreground = processor.LimitFlags > 0 ? HeatBrushes.ForLevel(0.6) : HeatBrushes.Label;
            }

            errorText.Text = reading.Error ?? "";
            errorText.Visibility = reading.Error is null ? Visibility.Collapsed : Visibility.Visible;
            sampleText.Text = $"{reading.Time:HH:mm:ss} | 1 s samples | Read-only | Turbo headroom unmeasured";
            sampleText.Foreground = HeatBrushes.Label;
        }

        TextBlock[] AddTableRow(string[] values)
        {
            var index = table.RowDefinitions.Count;
            table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            return values.Select((value, column) =>
            {
                var cell = CpuText(value, 12);
                cell.FontFamily = new FontFamily("Consolas");
                Grid.SetColumn(cell, column);
                Grid.SetRow(cell, index);
                table.Children.Add(cell);
                return cell;
            }).ToArray();
        }
    }

    private static TextBlock CpuText(string text, double size) => new()
    {
        Text = text,
        FontSize = size,
        TextWrapping = TextWrapping.Wrap,
    };
}
