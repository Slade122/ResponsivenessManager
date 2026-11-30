using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using ResponsivenessManager.Controls;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.ResourceMonitor;
using ResponsivenessManager.Services;

namespace ResponsivenessManager;

public sealed partial class MainWindow
{
    private const int ProcessIconCacheLimit = 256;
    private readonly Dictionary<(int Pid, long Created), (ImageSource? Image, LinkedListNode<(int Pid, long Created)> Node)> monitorProcessIcons = [];
    private readonly LinkedList<(int Pid, long Created)> monitorProcessIconOrder = [];
    private readonly HashSet<(int Pid, long Created)> monitorProcessIconPending = [];
    private bool monitorProcessIconsLoading;
    private MonitorSnapshot? pausedMonitorSnapshot;
    private readonly Dictionary<CpuProcessMetric, RecentResourceProcesses> recentCpuProcesses =
        Enum.GetValues<CpuProcessMetric>().ToDictionary(metric => metric, _ => new RecentResourceProcesses());
    private readonly RecentResourceProcesses recentMemoryProcesses = new(), recentDiskProcesses = new(), recentNetworkProcesses = new();
    private readonly Dictionary<ulong, RecentResourceProcesses> recentGpuProcesses = [];
    private long? lastProcessReadingsSample;
    private ResourceProcessList memoryProcessReadings = null!, gpuProcessReadings = null!, diskProcessReadings = null!, networkProcessReadings = null!;

    private ImageSource? MonitorProcessIcon(ProcessRow row)
    {
        if (closed || row.ProcessId <= 0 || row.CreateTime <= 0) return null;
        var key = (row.ProcessId, row.CreateTime);
        if (monitorProcessIcons.TryGetValue(key, out var cached))
        {
            if (cached.Node != monitorProcessIconOrder.Last)
            {
                monitorProcessIconOrder.Remove(cached.Node);
                monitorProcessIconOrder.AddLast(cached.Node);
            }
            return cached.Image;
        }
        if (monitorProcessIconPending.Count < 64) monitorProcessIconPending.Add(key);
        if (!monitorProcessIconsLoading && monitorProcessIconPending.Count > 0)
        {
            monitorProcessIconsLoading = DispatcherQueue.TryEnqueue(LoadMonitorProcessIcons);
            if (!monitorProcessIconsLoading) monitorProcessIconPending.Clear();
        }
        return null;
    }

    private async void LoadMonitorProcessIcons()
    {
        var batch = monitorProcessIconPending.ToArray();
        try
        {
            var images = await Task.Run(() => batch.Select(key => TryProcessIcon(key,
                () => ProcessIconReader.Read(key.Pid, key.Created))).ToArray());
            if (closed) return;
            for (var index = 0; index < batch.Length; index++)
            {
                var key = batch[index];
                var bitmap = images[index] is { } pixels ? TryProcessIcon(key, () =>
                {
                    var image = new WriteableBitmap(pixels.Width, pixels.Height);
                    using var buffer = image.PixelBuffer.AsStream();
                    buffer.Write(pixels.Data);
                    image.Invalidate();
                    return image;
                }) : null;
                monitorProcessIcons.Add(key, (bitmap, monitorProcessIconOrder.AddLast(key)));
                if (monitorProcessIconOrder.Count > ProcessIconCacheLimit)
                {
                    monitorProcessIcons.Remove(monitorProcessIconOrder.First!.Value);
                    monitorProcessIconOrder.RemoveFirst();
                }
            }
        }
        finally
        {
            monitorProcessIconPending.ExceptWith(batch);
            monitorProcessIconsLoading = false;
        }
        if (closed || currentTab != MonitorTab) return;
        (monitorPage switch
        {
            CpuPage => cpuTopProcessList,
            MemoryPage => memoryProcessReadings,
            GpuPage => gpuProcessReadings,
            DiskPage => diskProcessReadings,
            NetworkPage => networkProcessReadings,
            _ => null,
        })?.RefreshRowIcons();
    }

    private static T? TryProcessIcon<T>((int Pid, long Created) key, Func<T> load)
    {
        try { return load(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            System.Runtime.InteropServices.ExternalException or InvalidOperationException or ArgumentException)
        {
            Trace.WriteLine($"Process icon unavailable for PID {key.Pid}: {exception}");
            return default;
        }
    }

    private FrameworkElement WithProcessReadings(FrameworkElement chart, FrameworkElement metrics, string id, string subtitle, int page,
        Func<ProcessRow, double> usage, Func<double, string> format, out ResourceProcessList list)
    {
        list = new ResourceProcessList(id, ThemePalette.Brush(MonitorPages[page].Accent), usage, format, MonitorProcessIcon);
        var activity = new StackPanel
        {
            Spacing = 12,
            Children = { chart, metrics },
        };
        return ProcessReadingsRow(activity, ActivityReadings.Label(subtitle), list);
    }

    private static Grid ProcessReadingsRow(FrameworkElement chart, TextBlock subtitle, ResourceProcessList list,
        Button? options = null, FrameworkElement? footer = null)
    {
        const double spacing = 5;
        var title = ActivityReadings.Label("TOP PROCESSES");
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level3);
        ToolTipService.SetToolTip(title, "Bars are relative to the busiest live process. Spare rows show activity observed in the last minute.");
        var header = new Grid { ColumnSpacing = 6 };
        header.ColumnDefinitions.Add(new());
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        header.Children.Add(new StackPanel { Spacing = 2, Children = { title, subtitle, ActivityReadings.Label("Bars relative to top process") }, VerticalAlignment = VerticalAlignment.Center });
        if (options is not null)
        {
            Grid.SetColumn(options, 1);
            header.Children.Add(options);
        }
        var readings = new StackPanel { Spacing = spacing, Children = { header, list } };
        if (footer is not null) readings.Children.Add(footer);
        // Measure the chart independently so adding readings cannot enlarge their own budget.
        chart.VerticalAlignment = VerticalAlignment.Top;
        var row = ActivityReadings.Row(chart, readings, inset: false);
        row.Padding = new Thickness(12, 8, 12, 8);
        row.CornerRadius = new CornerRadius(6);
        row.Background = (Brush)Application.Current.Resources["PanelBrush"];
        ScrollViewer? viewport = null;
        void Fit()
        {
            var footerHeight = footer?.ActualHeight ?? 0;
            var stacked = Grid.GetRow(readings) != 0;
            var height = stacked && viewport is { ActualHeight: > 0 }
                ? viewport.ActualHeight - row.Padding.Top - row.Padding.Bottom
                : chart.ActualHeight;
            list.SetAvailableHeight(height - header.ActualHeight - spacing -
                (footerHeight > 0 ? footerHeight + spacing : 0));
        }
        void ViewportChanged(object sender, SizeChangedEventArgs args) => Fit();
        row.Loaded += (_, _) =>
        {
            viewport = null;
            for (var parent = VisualTreeHelper.GetParent(row); parent is not null; parent = VisualTreeHelper.GetParent(parent))
            {
                if (parent is not ScrollViewer scroll) continue;
                viewport = scroll;
                viewport.SizeChanged += ViewportChanged;
                break;
            }
            Fit();
        };
        row.Unloaded += (_, _) =>
        {
            if (viewport is not null) viewport.SizeChanged -= ViewportChanged;
            viewport = null;
        };
        row.SizeChanged += (_, args) => { if (args.NewSize.Width != args.PreviousSize.Width) Fit(); };
        chart.SizeChanged += (_, _) => Fit();
        header.SizeChanged += (_, _) => Fit();
        if (footer is not null) footer.SizeChanged += (_, _) => Fit();
        return row;
    }

    private static void ApplyResourceProcessReadings(ResourceProcessList list, IEnumerable<ProcessRow> processes,
        Func<ProcessRow, double> usage, string emptyMessage, RecentResourceProcesses? history, long now)
    {
        var rows = processes.Select(row => (Row: row, Value: usage(row)))
            .Where(item => item.Value > 0 && double.IsFinite(item.Value))
            .OrderByDescending(item => item.Value).ThenBy(item => item.Row.ProcessId)
            .Select(item => item.Row).ToArray();
        list.SetRows(rows, emptyMessage, recent: history?.Read(now, rows));
    }

    private void ObserveResourceProcesses(MonitorSnapshot snapshot)
    {
        var now = snapshot.MonotonicMilliseconds;
        if (lastProcessReadingsSample is { } last && now <= last) return;
        lastProcessReadingsSample = now;
        var kernelAvailable = snapshot.Status.KernelTracing && snapshot.Status.KernelSampleComplete;
        foreach (var row in snapshot.Processes)
        {
            if (row.ProcessId <= 0 || row.CreateTime <= 0) continue;
            foreach (var (metric, history) in recentCpuProcesses)
                history.Observe(row, CpuProcessValue(row, metric) ?? 0, now);
            recentMemoryProcesses.Observe(row, MemoryProcessUsage(row), now);
            if (kernelAvailable)
            {
                recentDiskProcesses.Observe(row, DiskProcessUsage(row), now);
                recentNetworkProcesses.Observe(row, NetworkProcessUsage(row), now);
            }
            if (row.GpuAdapterEnginePeaks is not { } peaks) continue;
            foreach (var (adapter, usage) in peaks)
            {
                if (usage is not > 0) continue;
                if (!recentGpuProcesses.TryGetValue(adapter, out var history))
                    recentGpuProcesses.Add(adapter, history = new());
                history.Observe(row, usage.Value, now);
            }
        }
        foreach (var history in recentCpuProcesses.Values) history.Prune(now);
        recentMemoryProcesses.Prune(now);
        recentDiskProcesses.Prune(now);
        recentNetworkProcesses.Prune(now);
        foreach (var adapter in recentGpuProcesses.Where(pair => !pair.Value.Prune(now)).Select(pair => pair.Key).ToArray())
            recentGpuProcesses.Remove(adapter);
    }

    private long ResourceProcessReadingsTime(MonitorSnapshot snapshot) =>
        paused ? snapshot.MonotonicMilliseconds : Environment.TickCount64;

    private static double MemoryProcessUsage(ProcessRow row) => row.WorkingSetBytes;
    private double GpuProcessUsage(ProcessRow row) => selectedGpuLuid is { } adapter
        ? row.GpuAdapterEnginePeaks?.GetValueOrDefault(adapter) ?? double.NaN : double.NaN;
    private static double DiskProcessUsage(ProcessRow row) =>
        (row.DiskReadRateMBps + row.DiskWriteRateMBps ?? double.NaN) * 1_048_576;
    private static double NetworkProcessUsage(ProcessRow row) =>
        ByteUnits.FromMegabits(row.NetworkReceiveRateMbps + row.NetworkSendRateMbps ?? double.NaN);
}
