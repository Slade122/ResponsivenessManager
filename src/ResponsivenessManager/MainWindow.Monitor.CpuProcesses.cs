using ResponsivenessManager.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using ResponsivenessManager.Controls;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Recording;
using ResponsivenessManager.Core.ResourceMonitor;

namespace ResponsivenessManager;

public sealed partial class MainWindow
{
    private ResourceProcessList cpuTopProcessList = null!;
    private TextBlock cpuApplicationLabel = null!;
    private Button cpuApplicationClear = null!;
    private readonly CpuApplicationHistory cpuApplicationHistory = new();
    private ProcessIdentity? cpuSelectedApplication;
    private CpuProcessMetric cpuProcessMetric;
    private static readonly Brush CpuApplicationBrush = ThemePalette.Brush(ThemePalette.SeriesPurple2);

    private Button BuildCpuProcessOptions()
    {
        var options = new StackPanel { Spacing = 10, MinWidth = 188 };
        var enabled = new CheckBox { Content = "Show top processes", IsChecked = settings.CpuTopProcesses, FontSize = Ui.FontSize(12), MinWidth = 0 };
        var ranking = new ComboBox { Header = "Rank by", HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = settings.CpuTopProcesses };
        foreach (var (label, metric) in new[]
        {
            ("Total CPU", CpuProcessMetric.Total), ("Busy scheduler time", CpuProcessMetric.Busy),
            ("User CPU", CpuProcessMetric.User), ("Kernel CPU", CpuProcessMetric.Kernel),
        })
            ranking.Items.Add(new ComboBoxItem { Content = label, Tag = metric });
        ranking.SelectedIndex = 0;
        ranking.SelectionChanged += (_, _) =>
        {
            if (ranking.SelectedItem is not ComboBoxItem { Tag: CpuProcessMetric metric }) return;
            cpuProcessMetric = metric;
            if (lastSnapshot is { } snapshot) ApplyCpuProcesses(snapshot);
        };
        AutomationProperties.SetAutomationId(ranking, "CpuProcessRanking");
        AutomationProperties.SetAutomationId(enabled, "CpuTopProcesses");
        ToolTipService.SetToolTip(enabled, "Show top CPU processes. Select a row to overlay that app and its children on the graphs.");
        void SetEnabled()
        {
            settings.CpuTopProcesses = enabled.IsChecked == true;
            ranking.IsEnabled = settings.CpuTopProcesses;
            cpuTopProcessList.Visibility = settings.CpuTopProcesses ? Visibility.Visible : Visibility.Collapsed;
            if (!settings.CpuTopProcesses) SelectCpuApplication(null);
            if (lastSnapshot is { } snapshot) ApplyCpuProcesses(snapshot);
        }
        enabled.Checked += (_, _) => SetEnabled();
        enabled.Unchecked += (_, _) => SetEnabled();
        options.Children.Add(enabled);
        options.Children.Add(ranking);
        var button = new Button
        {
            Content = new FontIcon { Glyph = "\uE713", FontSize = 14 },
            Padding = new Thickness(5),
            BorderThickness = new Thickness(0),
            Background = ThemePalette.Brush(Microsoft.UI.Colors.Transparent),
            VerticalAlignment = VerticalAlignment.Center,
            Flyout = new Flyout { Content = options },
        };
        AutomationProperties.SetName(button, "Top process options");
        AutomationProperties.SetAutomationId(button, "CpuProcessOptions");
        ToolTipService.SetToolTip(button, "Top process options");
        return button;
    }

    private Grid BuildCpuProcessRow()
    {
        var heading = new WrapPanel { HorizontalSpacing = 12, VerticalSpacing = 4 };
        cpuApplicationLabel = CpuText("", 12);
        cpuApplicationLabel.TextWrapping = TextWrapping.Wrap;
        cpuApplicationLabel.MaxWidth = 232;
        cpuApplicationLabel.Foreground = CpuApplicationBrush;
        cpuApplicationLabel.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(cpuApplicationLabel, "CpuApplicationStatus");
        cpuApplicationClear = new Button { Content = "Clear overlay", Padding = new Thickness(8, 2, 8, 2), Visibility = Visibility.Collapsed };
        AutomationProperties.SetAutomationId(cpuApplicationClear, "CpuApplicationClear");
        cpuApplicationClear.Click += (_, _) => SelectCpuApplication(null);
        heading.Children.Add(cpuApplicationLabel);
        heading.Children.Add(cpuApplicationClear);
        cpuTopProcessList = new ResourceProcessList("CpuTopProcessList", ThemePalette.Brush(ThemePalette.SeriesSky), row => CpuProcessValue(row) ?? 0,
            value => CpuProcessPercent(value), MonitorProcessIcon,
            process => SelectCpuApplication(new(process.ProcessId, process.CreateTime, process.Name)), CpuApplicationBrush)
        {
            Visibility = settings.CpuTopProcesses ? Visibility.Visible : Visibility.Collapsed,
        };
        AutomationProperties.SetHelpText(cpuTopProcessList, "Select a process to overlay it and its children on the core graphs.");
        return ProcessReadingsRow(cpuMap, cpuTotals, cpuTopProcessList, BuildCpuProcessOptions(), heading);
    }

    private void SelectCpuApplication(ProcessIdentity? process)
    {
        cpuSelectedApplication = process;
        cpuApplicationHistory.Clear();
        cpuMap.SetApplication(process is null ? null : cpuApplicationHistory);
        cpuApplicationClear.Visibility = process is null ? Visibility.Collapsed : Visibility.Visible;
        RefreshCpuApplicationRequest();
        if (lastSnapshot is { } snapshot) ApplyCpuProcesses(snapshot);
    }

    private void RefreshCpuApplicationRequest() =>
        engine.CpuApplicationTarget = settings.CpuTopProcesses ? cpuSelectedApplication : null;

    private void RecordCpuApplication(MonitorSnapshot snapshot)
    {
        if (cpuSelectedApplication is { } selected && snapshot.CpuApplication is { } frame && frame.Root == selected)
            cpuApplicationHistory.Add(frame);
    }

    private void ApplyCpuProcesses(MonitorSnapshot snapshot)
    {
        if (cpuTopProcessList is null || !settings.CpuTopProcesses || closed || minimized || dialogOpen || !Showing(CpuPage, 0) ||
            currentTab != MonitorTab) return;
        if (paused)
        {
            if (pausedMonitorSnapshot is not { } frozen) return;
            snapshot = frozen;
        }
        var fresh = paused || Environment.TickCount64 - snapshot.MonotonicMilliseconds <= 3500;
        var rows = fresh ? CpuProcessUsage.Top(snapshot.Processes.Where(row => row.ProcessId > 0 && CpuProcessValue(row) > 0),
            Math.Max(1, snapshot.Processes.Count), cpuProcessMetric) : [];
        cpuTopProcessList.SetRows(rows, fresh ? "No active CPU processes" : "Process CPU readings are stale",
            cpuSelectedApplication is { } application ? (application.ProcessId, application.CreateTime) : null,
            recentCpuProcesses[cpuProcessMetric].Read(ResourceProcessReadingsTime(snapshot), rows));
        if (cpuSelectedApplication is not { } selected)
        {
            cpuApplicationLabel.Visibility = Visibility.Collapsed;
            return;
        }
        if (!fresh) return;
        if (!snapshot.Processes.Any(process => process.ProcessId == selected.ProcessId && process.CreateTime == selected.CreateTime))
        {
            SelectCpuApplication(null);
            cpuApplicationLabel.Visibility = Visibility.Visible;
            cpuApplicationLabel.Text = "Selected app exited. Select another process.";
            return;
        }
        RecordCpuApplication(snapshot);
        cpuApplicationLabel.Visibility = Visibility.Visible;
        cpuApplicationLabel.Text = $"Overlay: {selected.Name} + children" +
            (cpuApplicationHistory.Latest is null ? " / warming up" :
            cpuApplicationHistory.Latest.Status is { } status ? $" / {status}" : "");
        ToolTipService.SetToolTip(cpuApplicationLabel,
            $"{cpuApplicationHistory.Latest?.ProcessCount ?? 0} processes. Scheduled CPU time includes interrupt preemption and is delayed 2-3 seconds. Scaling to the selected CPU measurement is an estimate based on overlapping counter intervals.");
        cpuMap.RefreshApplication();
    }

    private double? CpuProcessValue(ProcessRow row) => CpuProcessValue(row, cpuProcessMetric);

    private static double? CpuProcessValue(ProcessRow row, CpuProcessMetric metric) => metric switch
    {
        CpuProcessMetric.Busy => row.BusyCpuPercent,
        CpuProcessMetric.User => row.UserCpuPercent,
        CpuProcessMetric.Kernel => row.KernelCpuPercent,
        _ => row.CpuPercent,
    };
    private static string CpuProcessPercent(double? value) => value switch
    {
        > 0 and < 0.05 => "<0.1%",
        >= 0 and var number when double.IsFinite(number) => $"{number:0.0}%",
        _ => "--",
    };
}
