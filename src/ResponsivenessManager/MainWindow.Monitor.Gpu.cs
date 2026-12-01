using ResponsivenessManager.Services;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using ResponsivenessManager.Controls;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Hardware;
using ResponsivenessManager.Core.ResourceMonitor;
using ResponsivenessManager.ViewModels;
using Windows.UI;

namespace ResponsivenessManager;

public sealed partial class MainWindow
{
    private ComboBox gpuAdapterChoice = null!;
    private Grid gpuEnginePlots = null!;
    private TextBlock gpuSource = null!, gpuFacts = null!;
    private Expander gpuAllEngines = null!;
    private DataTable monitorGpuEngines = null!;
    private ulong? selectedGpuLuid;
    private string gpuAdapterSignature = "", gpuEngineSignature = "";
    private readonly Dictionary<string, TextBlock> gpuReadings = [];
    private readonly List<GpuPlot> gpuPlots = [];
    private long gpuDrawEnd;
    private Action arrangeGpuEngines = () => { };

    private sealed record MonitorGpuEngine(string Engine, double? Percent);
    private sealed record GpuPlot(string Key, string Title, TextBlock Heading, ResourceHistoryVisual Plot, TextBlock Reading,
        TextBlock Axis, bool Memory = false, bool Engine = false);

    private void BuildMonitorGpu()
    {
        monitorGpuEngines = Table("monitor.gpuEngines",
        [
            TableColumn.Of<MonitorGpuEngine>("Engine", 0, row => WindowsGpuSample.EngineLabel(row.Engine), alignRight: false),
            TableColumn.Of<MonitorGpuEngine>("Usage %", 110, row => GpuPercent(row.Percent), row => row.Percent,
                row => HeatBrushes.For(Heat.Load, row.Percent), toolTip: "Usage of this engine. Different engines are not additive."),
        ], row => ((MonitorGpuEngine)row).Engine, 0, "GPU engine readings unavailable.");
        monitorGpuEngines.SetSortAscending();
    }

    private FrameworkElement BuildGpuUsageView()
    {
        var body = new StackPanel { Padding = new Thickness(12, 14, 12, 12), Spacing = 16 };
        var toolbar = new Grid { ColumnSpacing = 12 };
        toolbar.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        toolbar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        gpuAdapterChoice = new ComboBox { HorizontalAlignment = HorizontalAlignment.Left, MaxWidth = 620 };
        AutomationProperties.SetAutomationId(gpuAdapterChoice, "GpuAdapter");
        AutomationProperties.SetName(gpuAdapterChoice, "GPU adapter");
        gpuAdapterChoice.SelectionChanged += (_, _) =>
        {
            if (gpuAdapterChoice.SelectedItem is not ComboBoxItem { Tag: ulong luid }) return;
            selectedGpuLuid = luid;
            gpuEngineSignature = "";
            if (lastSnapshot is { } snapshot) ApplyMonitorGpu(snapshot);
        };
        toolbar.Children.Add(gpuAdapterChoice);
        var range = new ComboBox { Width = 140 };
        foreach (var minutes in new[] { 1, 5, 15 })
            range.Items.Add(new ComboBoxItem { Content = minutes == 1 ? "1 minute" : $"{minutes} minutes", Tag = minutes });
        range.SelectedIndex = settings.GpuHistoryMinutes switch { 5 => 1, 15 => 2, _ => 0 };
        AutomationProperties.SetAutomationId(range, "GpuHistoryRange");
        AutomationProperties.SetName(range, "GPU history");
        range.SelectionChanged += (_, _) =>
        {
            if (range.SelectedItem is not ComboBoxItem { Tag: int minutes }) return;
            settings.GpuHistoryMinutes = minutes;
            if (lastSnapshot is { } snapshot) ApplyMonitorGpu(snapshot);
            if (!settings.TrySave(out var error)) Notify($"Could not save GPU history: {error}");
        };
        Grid.SetColumn(range, 1);
        toolbar.Children.Add(range);
        body.Children.Add(toolbar);
        var history = new Grid { ColumnSpacing = 24, RowSpacing = 14 };
        history.Children.Add(BuildGpuPlot("", "Busiest engine", MonitorPages[GpuPage].Accent));
        history.Children.Add(BuildGpuPlot("DEDICATED GB", "Dedicated memory", ThemePalette.SeriesCyan5, memory: true));
        history.Children.Add(BuildGpuPlot("SHARED GB", "Shared memory", ThemePalette.SeriesTeal1, memory: true));
        ArrangeResourceColumns(history, 3);
        var metrics = new Grid { ColumnSpacing = 28, RowSpacing = 18 };
        metrics.Children.Add(GpuMetricGroup("Operating state",
            ("Temperature", "Temperature", "Supported GPU temperature, not an inferred thermal condition."),
            ("Clock", "GPU clock", "Reported core or 3D-engine clock. Different engines can have different clocks."),
            ("MemoryClock", "Memory clock", "Reported memory clock, not effective data rate or achieved bandwidth."),
            ("Power", "Power", "Watts when available. Windows percentage readings remain percentages, never converted to watts."),
            ("Fan", "Fan", "Reported RPM or fan duty percentage; these units are not interchangeable.")));
        metrics.Children.Add(GpuMetricGroup("Capacity",
            ("DedicatedCapacity", "Dedicated", "Driver-exposed dedicated memory capacity; can differ from installed VRAM."),
            ("SharedLimit", "Shared limit", "Maximum shared system memory available to this adapter, not reserved RAM."),
            ("Link", "PCIe link", "Current PCIe generation and width when reported by a matched device provider.")));
        ArrangeResourceColumns(metrics, 2);
        body.Children.Add(WithProcessReadings(history, metrics, "TopGpuProcesses",
            "Busiest engine on this GPU", GpuPage, GpuProcessUsage, value => $"{value:0.0}%", out gpuProcessReadings));
        var engineTitle = MemoryText("Engines", 14);
        engineTitle.FontWeight = FontWeights.SemiBold;
        body.Children.Add(engineTitle);
        gpuEnginePlots = new Grid { ColumnSpacing = 24, RowSpacing = 14 };
        arrangeGpuEngines = ArrangeResourceColumns(gpuEnginePlots, 2);
        body.Children.Add(gpuEnginePlots);
        gpuAllEngines = new Expander { Header = "All engines", Content = monitorGpuEngines, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetAutomationId(gpuAllEngines, "GpuAllEngines");
        body.Children.Add(gpuAllEngines);
        gpuFacts = MemoryText("", 12);
        AutomationProperties.SetAutomationId(gpuFacts, "GpuHardwareFacts");
        gpuSource = MemoryText("Waiting for GPU telemetry.", 11);
        gpuSource.Foreground = HeatBrushes.Label;
        AutomationProperties.SetAutomationId(gpuSource, "GpuTelemetrySource");
        var details = new StackPanel { Spacing = 10 };
        details.Children.Add(gpuFacts);
        details.Children.Add(gpuSource);
        var hardware = new Expander { Header = "Hardware and telemetry details", Content = details, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetAutomationId(hardware, "GpuHardwareDetails");
        body.Children.Add(hardware);
        return new ScrollViewer
        {
            Content = body,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
    }

    private static Action ArrangeResourceColumns(Grid grid, int maximum)
    {
        var arrangedColumns = -1;
        var arrangedChildren = -1;
        void Arrange()
        {
            var columns = maximum == 3 && grid.ActualWidth >= 1000 ? 3 : grid.ActualWidth >= 650 ? 2 : 1;
            if (arrangedColumns != columns || arrangedChildren != grid.Children.Count)
            {
                arrangedColumns = columns;
                arrangedChildren = grid.Children.Count;
                grid.ColumnDefinitions.Clear();
                grid.RowDefinitions.Clear();
                for (var index = 0; index < columns; index++) grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
                for (var index = 0; index < (grid.Children.Count + columns - 1) / columns; index++) grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            }
            for (var index = 0; index < grid.Children.Count; index++)
            {
                Grid.SetColumn((FrameworkElement)grid.Children[index], index % columns);
                Grid.SetRow((FrameworkElement)grid.Children[index], index / columns);
            }
        }
        grid.SizeChanged += (_, _) => Arrange();
        Arrange();
        return Arrange;
    }

    private FrameworkElement BuildGpuPlot(string key, string title, Color accent, bool memory = false, bool engine = false)
    {
        var group = new StackPanel { Spacing = 5 };
        var heading = MemoryText(title, 12);
        heading.Foreground = HeatBrushes.Label;
        var reading = MemoryText("--", 18);
        var id = engine ? $"GpuEngine{gpuEnginePlots.Children.Count}" : memory ? key.StartsWith("DEDICATED", StringComparison.Ordinal) ? "GpuDedicated" : "GpuShared" : "GpuUsage";
        AutomationProperties.SetAutomationId(reading, id + "Reading");
        var plot = new ResourceHistoryVisual(accent, inspect: true) { Height = 140, InspectionLabel = title };
        plot.FormatValue = value => memory ? Size((long)(value * 1_073_741_824)) : $"{value:0.#}%";
        AutomationProperties.SetAutomationId(plot, id + "Plot");
        AutomationProperties.SetName(plot, title + " history");
        var help = memory ? "Adapter memory usage reported by Windows. Shared memory is system RAM; its limit is not reserved RAM."
            : "Busiest engine or individual engine busy time. Different engines are not added; busy time does not measure total GPU computing capacity.";
        ToolTipService.SetToolTip(heading, help);
        AutomationProperties.SetHelpText(plot, help + " Missing readings and sampling gaps are not zero.");
        var axis = MemoryText("", 11);
        axis.Foreground = HeatBrushes.Label;
        AutomationProperties.SetAutomationId(axis, id + "Axis");
        group.Children.Add(heading);
        group.Children.Add(reading);
        group.Children.Add(plot);
        group.Children.Add(axis);
        gpuPlots.Add(new(key, title, heading, plot, reading, axis, memory, Engine: engine));
        return group;
    }

    private FrameworkElement GpuMetricGroup(string title, params (string Id, string Label, string Detail)[] readings)
    {
        var group = new StackPanel { Spacing = 10 };
        var heading = MemoryText(title, 14);
        heading.FontWeight = FontWeights.SemiBold;
        group.Children.Add(heading);
        var values = new WrapPanel { HorizontalSpacing = 18, VerticalSpacing = 10 };
        foreach (var (id, label, detail) in readings)
        {
            var value = MemoryText("--", 18);
            value.TextWrapping = TextWrapping.NoWrap;
            value.Tag = label;
            AutomationProperties.SetAutomationId(value, "Gpu" + id);
            AutomationProperties.SetHelpText(value, detail);
            gpuReadings.Add(id, value);
            var caption = MemoryText(label, 11);
            caption.Foreground = HeatBrushes.Label;
            var metric = new StackPanel { Spacing = 2 };
            metric.Children.Add(value);
            metric.Children.Add(caption);
            ToolTipService.SetToolTip(metric, detail);
            values.Children.Add(metric);
        }
        group.Children.Add(values);
        return group;
    }

    private void ApplyMonitorGpu(MonitorSnapshot snapshot)
    {
        if (closed || minimized || dialogOpen || !Showing(GpuPage, 0)) return;
        if (paused)
        {
            if (pausedMonitorSnapshot is not { } frozen) return;
            snapshot = frozen;
        }
        var signature = string.Join("|", snapshot.GpuAdapters.Select(sample => sample.Adapter.Id + sample.Adapter.Name));
        if (signature != gpuAdapterSignature)
        {
            gpuAdapterSignature = signature;
            gpuAdapterChoice.Items.Clear();
            foreach (var (sample, index) in snapshot.GpuAdapters.Select((sample, index) => (sample, index)))
                gpuAdapterChoice.Items.Add(new ComboBoxItem { Content = $"GPU {index} - {sample.Adapter.Name}", Tag = sample.Adapter.Luid });
            var selection = gpuAdapterChoice.Items.OfType<ComboBoxItem>().FirstOrDefault(item => item.Tag is ulong luid && luid == selectedGpuLuid)
                ?? gpuAdapterChoice.Items.OfType<ComboBoxItem>().FirstOrDefault();
            selectedGpuLuid = selection?.Tag is ulong selected ? selected : null;
            gpuAdapterChoice.SelectedItem = selection;
            gpuEngineSignature = "";
        }
        var adapter = snapshot.GpuAdapters.FirstOrDefault(sample => sample.Adapter.Luid == selectedGpuLuid);
        var fresh = Environment.TickCount64 - snapshot.MonotonicMilliseconds <= 3500 || paused;
        var processAdapter = fresh ? adapter?.Adapter.Luid : null;
        var gpuProcessesAvailable = processAdapter.HasValue &&
            snapshot.Processes.Any(row => GpuProcessUsage(row) >= 0);
        ApplyResourceProcessReadings(gpuProcessReadings, gpuProcessesAvailable ? snapshot.Processes : [],
            GpuProcessUsage, gpuProcessesAvailable ? "No active processes on this GPU" : "Process GPU readings unavailable",
            selectedGpuLuid is { } luid ? recentGpuProcesses.GetValueOrDefault(luid) : null, ResourceProcessReadingsTime(snapshot));
        void Reading(string id, string? text)
        {
            var value = gpuReadings[id];
            value.Text = text ?? "--";
            value.Foreground = text is null ? HeatBrushes.Stale : HeatBrushes.Neutral;
            AutomationProperties.SetName(value, value.Tag + ": " + value.Text);
        }
        var nvml = adapter is null ? null : HardwareModelBuilder.MatchGpuSample(adapter.Adapter, snapshot.GpuStates,
            snapshot.GpuAdapters.Count(sample => sample.Adapter.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)));
        if (!fresh || nvml is not null && Math.Abs((snapshot.Time - nvml.Time).TotalSeconds) > 3) nvml = null;
        double? Sensor(string kind, string? name = null) => fresh ? adapter?.Sensors.FirstOrDefault(sensor =>
            sensor.Kind == kind && (name is null || sensor.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) && sensor.Value.HasValue)?.Value : null;
        var temperature = (fresh ? adapter?.PreferSensor("GPU Core", "Temperature", "C", nvml?.TemperatureCelsius)?.Value : null)
            ?? Sensor("Temperature");
        var clock = (fresh ? adapter?.PreferSensor("GPU Core", "Clock", "MHz", nvml?.GraphicsClockMHz)?.Value : null) ??
            (fresh ? adapter?.Sensors.FirstOrDefault(sensor => sensor.Kind == "Clock" && sensor.Name.Contains("3D", StringComparison.OrdinalIgnoreCase))?.Value : null);
        var memoryClock = fresh ? adapter?.PreferSensor("GPU Memory", "Clock", "MHz", nvml?.MemoryClockMHz)?.Value : null;
        var power = nvml?.PowerWatts ?? Sensor("Power", "GPU Package") ?? Sensor("Power");
        var powerPercent = Sensor("Load", "GPU Power (% of limit)");
        var fan = Sensor("Fan");
        Reading("Temperature", temperature is { } degrees ? $"{degrees:0.#} \u00B0C" : null);
        Reading("Clock", clock is { } mhz ? $"{mhz:0} MHz" : null);
        Reading("MemoryClock", memoryClock is { } memoryMhz ? $"{memoryMhz:0} MHz" : null);
        Reading("Power", power is { } watts ? $"{watts:0.#} W" : powerPercent is { } percent ? $"{percent:0.#}%" : null);
        Reading("Fan", fan is { } rpm ? $"{rpm:0} RPM" : nvml?.FanPercent is { } duty ? $"{duty:0}%" : null);
        Reading("DedicatedCapacity", adapter?.Adapter.DedicatedCapacityBytes is > 0 and var capacity ? Size(capacity) : null);
        Reading("SharedLimit", adapter?.Adapter.SharedCapacityBytes is > 0 and var sharedCapacity ? Size(sharedCapacity) : null);
        Reading("Link", nvml is { PcieGeneration: > 0, PcieWidth: > 0 } ? $"PCIe {nvml.PcieGeneration}.0 x{nvml.PcieWidth}" : null);
        var engineSignature = (adapter?.Adapter.Id ?? "") + "|" + string.Join("|", adapter?.Engines.Keys ?? []);
        if (gpuEngineSignature != engineSignature)
        {
            gpuEngineSignature = engineSignature;
            gpuEnginePlots.Children.Clear();
            gpuPlots.RemoveAll(plot => plot.Engine);
            var chosen = new HashSet<string>();
            foreach (var preferred in new[] { "3D", "Compute", "Copy", "Video Decode", "Video Encode" })
            {
                var match = adapter?.Engines.Keys.FirstOrDefault(key => WindowsGpuSample.EngineLabel(key).StartsWith(preferred, StringComparison.OrdinalIgnoreCase));
                if (match is not null) chosen.Add(match);
                if (chosen.Count == 4) break;
            }
            foreach (var key in chosen)
                gpuEnginePlots.Children.Add(BuildGpuPlot(WindowsGpuSample.EngineLabel(key), WindowsGpuSample.EngineLabel(key),
                    MonitorPages[GpuPage].Accent, engine: true));
            arrangeGpuEngines();
        }
        monitorGpuEngines.SetRows(adapter?.Engines.Select(pair => new MonitorGpuEngine(pair.Key, fresh ? pair.Value : null)).ToArray() ?? []);
        monitorGpuEngines.Height = Math.Min(400, 34 + (adapter?.Engines.Count ?? 0) * 24);
        gpuAllEngines.Header = $"All engines ({adapter?.Engines.Count ?? 0})";
        gpuFacts.Text = adapter is null ? "No hardware adapters reported."
            : $"{adapter.Adapter.Name}\n" +
              $"{(adapter.Adapter.IsIntegrated is { } integrated ? integrated ? "Integrated GPU" : "Discrete GPU" : "Graphics adapter")}  |  Driver {adapter.Adapter.DriverVersion ?? "not reported"}\n" +
              $"Dedicated capacity: {(adapter.Adapter.DedicatedCapacityBytes > 0 ? Size(adapter.Adapter.DedicatedCapacityBytes) : "not reported")}  |  Shared limit: {(adapter.Adapter.SharedCapacityBytes > 0 ? Size(adapter.Adapter.SharedCapacityBytes) : "not reported")}" +
              (nvml is { PcieMaxGeneration: > 0, PcieMaxWidth: > 0 } ? $"\nMaximum PCIe link: {nvml.PcieMaxGeneration}.0 x{nvml.PcieMaxWidth}" : "");
        gpuSource.Text = adapter is null ? "GPU telemetry unavailable."
            : $"Engines: {adapter.EngineSource}. Memory: {adapter.MemorySource}.\n{adapter.TelemetryStatus}\n{adapter.SensorStatus}";
        monitorCounterStatus.Text = adapter is null ? "GPU telemetry unavailable; missing readings are not zero."
            : !fresh ? "GPU readings stale; waiting for a fresh sample."
            : adapter.LoadPercent is null && adapter.Engines.Count == 0 ? "This adapter reports no GPU engines (display-only or basic display driver), so there is no GPU load to measure."
            : adapter.LoadPercent is null ? "Waiting for a valid GPU engine interval; memory and sensors may still be available." : "";
        monitorCounterStatus.Visibility = monitorCounterStatus.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ToolTipService.SetToolTip(monitorCounterStatus, null);
        RenderGpuHistory(adapter);
    }

    private void RenderGpuHistory(WindowsGpuSample? adapter)
    {
        var instrument = adapter is not null ? gpuCards.GetValueOrDefault(adapter.Adapter.Id) : null;
        var minutes = settings.GpuHistoryMinutes;
        var end = paused && gpuDrawEnd > 0 ? gpuDrawEnd : Environment.TickCount64;
        var points = instrument?.History.Window(end, TimeSpan.FromMinutes(minutes)) ?? [];
        foreach (var item in gpuPlots)
        {
            var key = item.Key.Length == 0 ? instrument?.PrimarySeries ?? "" : item.Key;
            var values = points.Select(point => (point.MonotonicMilliseconds, point.Values.GetValueOrDefault(key))).ToArray();
            var current = values.Length > 0 && end - values[^1].MonotonicMilliseconds <= 3500 ? values[^1].Item2 : null;
            string Quantity(double value) => item.Memory ? Size((long)(value * 1_073_741_824)) : $"{value:0.#}%";
            var capacity = item.Key == "DEDICATED GB" ? adapter?.Adapter.DedicatedCapacityBytes : adapter?.Adapter.SharedCapacityBytes;
            var maximum = item.Memory ? GraphScale.Maximum(values.Select(value => value.Item2).OfType<double>(), (capacity ?? 0) / 1_073_741_824d) : 100;
            item.Reading.Text = current is { } value ? Quantity(value) : "--";
            item.Axis.Text = $"{minutes} {(minutes == 1 ? "minute" : "minutes")} to now  |  0 - {Quantity(maximum)}";
            item.Plot.Update(values, end, maximum, minutes * 60);
            var busiest = item.Key.Length == 0 && adapter?.BusiestEngine is { } engine ? $"; {WindowsGpuSample.EngineLabel(engine.Key)}" : "";
            item.Heading.Text = item.Key.Length == 0 && busiest.Length > 0 ? item.Title + " - " + busiest[2..] : item.Title;
            AutomationProperties.SetName(item.Plot, $"{item.Title}: {item.Reading.Text}{busiest}; {minutes} minute history");
            AutomationProperties.SetName(item.Reading, item.Title + ": " + item.Reading.Text + busiest);
        }
        gpuDrawEnd = end;
    }

    private static string GpuPercent(double? value) => value.HasValue ? Percent(value) : "--";
    private static string GpuMemory(long? used, long capacity) => $"{(used.HasValue ? Size(used) : "--")} / {(capacity > 0 ? Size(capacity) : "--")}";
}
