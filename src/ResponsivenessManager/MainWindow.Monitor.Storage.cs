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
    private readonly StorageUsageHistory storageHistory = new();
    private readonly Dictionary<string, TextBlock> storageReadings = [];
    private readonly List<StoragePlot> storagePlots = [];
    private ComboBox storageDiskChoice = null!, storageFileChoice = null!;
    private DataTable storageVolumes = null!;
    private TextBlock storageFacts = null!, storageSource = null!, storageVolumeContext = null!;
    private string? selectedStorageKey;
    private string storageFileKey = "", storageChoiceSignature = "\0";
    private bool updatingStorageChoices;
    private long storageDrawEnd;

    private sealed record StoragePlot(string Key, string? SecondKey, Func<double, string> Format,
        Grid Surface, ResourceHistoryVisual First, ResourceHistoryVisual? Second, TextBlock Reading, TextBlock Axis);

    private FrameworkElement BuildStorageUsageView()
    {
        var body = new StackPanel { Padding = new Thickness(12, 14, 12, 12), Spacing = 16 };
        var toolbar = new Grid { ColumnSpacing = 12, RowSpacing = 8 };
        toolbar.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        toolbar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        toolbar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        storageDiskChoice = new ComboBox { HorizontalAlignment = HorizontalAlignment.Left, MaxWidth = 620, PlaceholderText = "Discovering storage devices..." };
        AutomationProperties.SetAutomationId(storageDiskChoice, "StorageDisk");
        AutomationProperties.SetName(storageDiskChoice, "Storage device");
        storageDiskChoice.SelectionChanged += (_, _) =>
        {
            if (updatingStorageChoices || storageDiskChoice.SelectedItem is not ComboBoxItem { Tag: string key }) return;
            selectedStorageKey = key;
            RefreshStorageView();
        };
        toolbar.Children.Add(storageDiskChoice);
        var files = new Button { Content = "View files", HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetAutomationId(files, "StorageViewFiles");
        files.Click += (_, _) =>
        {
            storageFileKey = selectedStorageKey ?? "";
            storageFileChoice.SelectedItem = storageFileChoice.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, storageFileKey));
            monitorViews[DiskPage] = 1;
            SelectMonitorPage(DiskPage);
        };
        Grid.SetColumn(files, 1);
        toolbar.Children.Add(files);
        var range = new ComboBox { Width = 140 };
        foreach (var minutes in new[] { 1, 5, 15 })
            range.Items.Add(new ComboBoxItem { Content = minutes == 1 ? "1 minute" : $"{minutes} minutes", Tag = minutes });
        range.SelectedIndex = settings.StorageHistoryMinutes switch { 5 => 1, 15 => 2, _ => 0 };
        AutomationProperties.SetAutomationId(range, "StorageHistoryRange");
        AutomationProperties.SetName(range, "Storage history");
        range.SelectionChanged += (_, _) =>
        {
            if (range.SelectedItem is not ComboBoxItem { Tag: int minutes }) return;
            settings.StorageHistoryMinutes = minutes;
            RefreshStorageView();
            if (!settings.TrySave(out var error)) Notify($"Could not save storage history: {error}");
        };
        Grid.SetColumn(range, 2);
        toolbar.Children.Add(range);
        toolbar.SizeChanged += (_, _) =>
        {
            var narrow = toolbar.ActualWidth < 620;
            if (narrow && toolbar.RowDefinitions.Count == 0)
            {
                toolbar.RowDefinitions.Add(new() { Height = GridLength.Auto });
                toolbar.RowDefinitions.Add(new() { Height = GridLength.Auto });
            }
            else if (!narrow && toolbar.RowDefinitions.Count > 0) toolbar.RowDefinitions.Clear();
            Grid.SetColumnSpan(storageDiskChoice, narrow ? 3 : 1);
            Grid.SetRow(files, narrow ? 1 : 0);
            Grid.SetColumn(files, narrow ? 0 : 1);
            Grid.SetRow(range, narrow ? 1 : 0);
        };
        body.Children.Add(toolbar);
        var charts = new Grid { ColumnSpacing = 24, RowSpacing = 14 };
        charts.Children.Add(BuildStoragePlot("Active", null, "Active time", value => $"{value:0.#}%", "StorageActive"));
        charts.Children.Add(BuildStoragePlot("Read", "Write", "Throughput", value => Rate(value), "StorageThroughput"));
        charts.Children.Add(BuildStoragePlot("ReadMs", "WriteMs", "Response time", value => $"{value:0.##} ms", "StorageLatency"));
        ArrangeResourceColumns(charts, 3);
        var groups = new Grid { ColumnSpacing = 28, RowSpacing = 18 };
        groups.Children.Add(StorageMetricGroup("I/O activity",
            ("ReadIops", "Read IOPS", "Completed read requests per second, not individual application read calls."),
            ("WriteIops", "Write IOPS", "Completed write requests per second, not individual application write calls."),
            ("Queue", "Current queue", "Snapshot of outstanding Windows disk requests, not average queue length or the device's maximum hardware queue depth.")));
        groups.Children.Add(StorageMetricGroup("Operating state",
            ("Temperature", "Temperature", "Reported device temperature when supported; not inferred from activity."),
            ("Health", "Reported health", "Windows storage-provider status for a device matched by unique serial and capacity. Missing data does not establish health.")));
        ArrangeResourceColumns(groups, 2);
        body.Children.Add(WithProcessReadings(charts, groups, "TopDiskProcesses",
            "Read + write across all disks", DiskPage, DiskProcessUsage, value => Rate(value), out diskProcessReadings));
        var volumeHeading = MemoryText("Volumes", 14);
        volumeHeading.FontWeight = FontWeights.SemiBold;
        body.Children.Add(volumeHeading);
        storageVolumes = Table("monitor.storageVolumes",
        [
            TableColumn.Of<StorageVolume>("Volume / mount points", 0, VolumeName, alignRight: false),
            TableColumn.Of<StorageVolume>("Filesystem", 100, row => row.FileSystem.Length > 0 ? row.FileSystem : "--", alignRight: false),
            TableColumn.Of<StorageVolume>("Used", 110, row => Size(row.UsedBytes), row => row.UsedBytes),
            TableColumn.Of<StorageVolume>("Available", 110, row => Size(row.AvailableBytes), row => row.AvailableBytes),
            TableColumn.Of<StorageVolume>("Capacity", 110, row => Size(row.TotalBytes), row => row.TotalBytes),
            TableColumn.Of<StorageVolume>("Device mapping", 150, row => "Disk " + string.Join(", ", row.DiskNumbers), alignRight: false),
        ], row => ((StorageVolume)row).Id, 0, "No mapped local volumes reported for this device.");
        storageVolumes.SetSortAscending();
        storageVolumes.RowToolTip = row => ((StorageVolume)row).Status ?? ((StorageVolume)row).Id;
        ToolTipService.SetToolTip(storageVolumes, "Volume space is filesystem-level and excludes unallocated device space.");
        AutomationProperties.SetAutomationId(storageVolumes, "StorageVolumes");
        AutomationProperties.SetName(storageVolumes, "Storage volumes");
        body.Children.Add(storageVolumes);
        storageVolumeContext = MemoryText("", 11);
        storageVolumeContext.Foreground = HeatBrushes.Label;
        storageVolumeContext.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(storageVolumeContext, "StorageVolumeContext");
        body.Children.Add(storageVolumeContext);
        var details = new StackPanel { Spacing = 10 };
        storageFacts = MemoryText("", 12);
        AutomationProperties.SetAutomationId(storageFacts, "StorageHardwareFacts");
        storageSource = MemoryText("", 11);
        storageSource.Foreground = HeatBrushes.Label;
        AutomationProperties.SetAutomationId(storageSource, "StorageTelemetrySource");
        details.Children.Add(storageFacts);
        details.Children.Add(storageSource);
        var hardware = new Expander
        {
            Header = "Hardware and telemetry details", Content = details,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetAutomationId(hardware, "StorageHardwareDetails");
        body.Children.Add(hardware);
        return new ScrollViewer
        {
            Content = body, HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
    }

    private FrameworkElement BuildStorageFilesView()
    {
        var grid = new Grid { Padding = new Thickness(12, 10, 12, 8), RowSpacing = 10 };
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        storageFileChoice = new ComboBox { HorizontalAlignment = HorizontalAlignment.Left, MaxWidth = 620 };
        AutomationProperties.SetAutomationId(storageFileChoice, "StorageFilesDisk");
        AutomationProperties.SetName(storageFileChoice, "File activity device");
        storageFileChoice.SelectionChanged += (_, _) =>
        {
            if (updatingStorageChoices || storageFileChoice.SelectedItem is not ComboBoxItem { Tag: string key }) return;
            storageFileKey = key;
            RefreshStorageView();
        };
        var toolbar = new Grid { ColumnSpacing = 12 };
        toolbar.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        toolbar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        toolbar.Children.Add(storageFileChoice);
        var processes = new Button { Content = "Processes" };
        AutomationProperties.SetAutomationId(processes, "StorageProcesses");
        processes.Click += (_, _) => SelectTab(ProcessesTab);
        Grid.SetColumn(processes, 1);
        toolbar.Children.Add(processes);
        grid.Children.Add(toolbar);
        var help = MemoryText("Completed disk I/O / Last minute / Selected disk", 11);
        help.Foreground = HeatBrushes.Label;
        AutomationProperties.SetAutomationId(help, "StorageFilesExplanation");
        Grid.SetRow(help, 1);
        grid.Children.Add(help);
        var table = Stack(diskActivitySection);
        table.Visibility = Visibility.Visible;
        AutomationProperties.SetAutomationId(diskActivity, "StorageFileActivity");
        AutomationProperties.SetName(diskActivity, "Storage file activity");
        Grid.SetRow(table, 2);
        grid.Children.Add(table);
        return grid;
    }

    private FrameworkElement BuildStoragePlot(string key, string? secondKey, string title, Func<double, string> format, string id)
    {
        var group = new StackPanel { Spacing = 5 };
        var heading = MemoryText(title, 12);
        heading.Foreground = HeatBrushes.Label;
        var reading = MemoryText("--", 18);
        AutomationProperties.SetAutomationId(reading, id + "Reading");
        var surface = new Grid { Height = 140 };
        AutomationProperties.SetAutomationId(surface, id + "Plot");
        var first = new ResourceHistoryVisual(secondKey is null ? MonitorPages[DiskPage].Accent : ThemePalette.SeriesCyan5, inspect: true)
        {
            InspectionLabel = title, FormatValue = format,
        };
        surface.Children.Add(first);
        ResourceHistoryVisual? second = null;
        if (secondKey is not null)
        {
            second = new ResourceHistoryVisual(ThemePalette.SeriesTeal1, showGuides: false, fill: false);
            surface.Children.Add(second);
        }
        var help = secondKey is null ? "Percent of the interval with disk activity, not percent of maximum transfer capacity."
            : key == "Read" ? "Read (blue) and write (teal) bytes per second on the same scale."
            : "Mean request duration: read (blue), write (teal). No I/O means no latency measurement.";
        AutomationProperties.SetHelpText(surface, help + " Missing intervals remain gaps.");
        ToolTipService.SetToolTip(heading, help);
        var axis = MemoryText("", 11);
        axis.Foreground = HeatBrushes.Label;
        AutomationProperties.SetAutomationId(axis, id + "Axis");
        group.Children.Add(heading);
        group.Children.Add(reading);
        group.Children.Add(surface);
        group.Children.Add(axis);
        if (secondKey is not null)
        {
            var legend = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
            foreach (var (text, color) in new[] { ("Read", ThemePalette.SeriesCyan5), ("Write", ThemePalette.SeriesTeal1) })
            {
                var label = MemoryText(text, 11);
                label.Foreground = ThemePalette.Brush(color);
                legend.Children.Add(label);
            }
            group.Children.Add(legend);
        }
        storagePlots.Add(new(key, secondKey, format, surface, first, second, reading, axis));
        return group;
    }

    private FrameworkElement StorageMetricGroup(string title, params (string Id, string Label, string Help)[] metrics)
    {
        var group = new StackPanel { Spacing = 10 };
        var heading = MemoryText(title, 14);
        heading.FontWeight = FontWeights.SemiBold;
        group.Children.Add(heading);
        var wrap = new WrapPanel { HorizontalSpacing = 18, VerticalSpacing = 10 };
        foreach (var (id, label, help) in metrics)
        {
            var value = MemoryText("--", 18);
            value.Tag = label;
            AutomationProperties.SetAutomationId(value, "Storage" + id);
            AutomationProperties.SetHelpText(value, help);
            storageReadings[id] = value;
            var caption = MemoryText(label, 11);
            caption.Foreground = HeatBrushes.Label;
            var item = new StackPanel { Spacing = 2 };
            item.Children.Add(value);
            item.Children.Add(caption);
            ToolTipService.SetToolTip(item, help);
            wrap.Children.Add(item);
        }
        group.Children.Add(wrap);
        return group;
    }

    private void RefreshStorageView()
    {
        if (lastSnapshot is { } snapshot) ApplyStorage(snapshot);
    }

    private void UpdateStorageChoices(StorageInventorySample inventory)
    {
        string Label(StorageDisk disk)
        {
            var mounts = inventory.Volumes.Where(volume => volume.DiskNumbers.Contains(disk.Number)).SelectMany(volume => volume.MountPoints);
            var suffix = string.Join(", ", mounts);
            return $"Disk {disk.Number} - {disk.Name}" + (suffix.Length > 0 ? $" ({suffix})" : "");
        }
        var signature = string.Join("|", inventory.Disks.Select(disk => disk.Key + Label(disk)));
        if (signature == storageChoiceSignature) return;
        storageChoiceSignature = signature;
        updatingStorageChoices = true;
        try
        {
            storageDiskChoice.Items.Clear();
            storageFileChoice.Items.Clear();
            storageFileChoice.Items.Add(new ComboBoxItem { Content = "All local disks", Tag = "" });
            foreach (var disk in inventory.Disks)
            {
                storageDiskChoice.Items.Add(new ComboBoxItem { Content = Label(disk), Tag = disk.Key });
                storageFileChoice.Items.Add(new ComboBoxItem { Content = Label(disk), Tag = disk.Key });
            }
            var windowsRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? "";
            var windowsDisk = inventory.Disks.FirstOrDefault(disk => inventory.Volumes.Any(volume => volume.DiskNumbers.Contains(disk.Number) &&
                volume.MountPoints.Any(mount => string.Equals(mount, windowsRoot, StringComparison.OrdinalIgnoreCase))))?.Key;
            var selected = storageDiskChoice.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, selectedStorageKey))
                ?? storageDiskChoice.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, windowsDisk))
                ?? storageDiskChoice.Items.OfType<ComboBoxItem>().FirstOrDefault();
            selectedStorageKey = selected?.Tag as string;
            storageDiskChoice.SelectedItem = selected;
            var files = storageFileChoice.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, storageFileKey))
                ?? storageFileChoice.Items.OfType<ComboBoxItem>().First();
            storageFileKey = (string)files.Tag;
            storageFileChoice.SelectedItem = files;
        }
        finally { updatingStorageChoices = false; }
    }

    private void ApplyStorage(MonitorSnapshot snapshot)
    {
        if (closed || minimized || dialogOpen || monitorPage != DiskPage || currentTab != MonitorTab) return;
        if (paused)
        {
            if (pausedMonitorSnapshot is not { } frozen) return;
            snapshot = frozen;
        }
        var inventory = snapshot.HardwareCounters?.Storage ?? StorageInventorySample.Empty;
        UpdateStorageChoices(inventory);
        var now = paused ? snapshot.MonotonicMilliseconds : Environment.TickCount64;
        var fresh = now - snapshot.MonotonicMilliseconds <= 3500;
        var mapped = now - inventory.MonotonicMilliseconds <= 30000;
        if (Showing(DiskPage, 1))
        {
            var fileDisk = inventory.Disks.FirstOrDefault(disk => disk.Key == storageFileKey);
            var available = fresh && snapshot.Status.KernelSampleComplete;
            var rows = available ? snapshot.FileActivity.Where(row =>
                (storageFileKey.Length == 0 || mapped && fileDisk is not null && row.DiskNumber == fileDisk.Number) &&
                (monitorSelection.Count == 0 || monitorSelection.Contains(row.ProcessId))).ToArray() : [];
            diskActivity.SetRows(rows);
            diskActivitySection.SetSummary($"{rows.Length:N0} file/process/device entries over the recent minute");
            SetStorageStatus(!available ? "File activity unavailable: fresh, lossless kernel tracing is required."
                : storageFileKey.Length > 0 && !mapped ? "Storage device mapping is stale; file attribution is withheld." : "");
            return;
        }
        var disk = inventory.Disks.FirstOrDefault(device => device.Key == selectedStorageKey);
        var processIoAvailable = fresh && snapshot.Status.KernelTracing && snapshot.Status.KernelSampleComplete &&
            snapshot.Processes.Any(row => DiskProcessUsage(row) >= 0);
        ApplyResourceProcessReadings(diskProcessReadings, processIoAvailable
                ? snapshot.Processes.Where(row => row.KernelCountersAvailable == true) : [],
            DiskProcessUsage, processIoAvailable ? "No process disk activity" : "Process disk readings unavailable",
            recentDiskProcesses, ResourceProcessReadingsTime(snapshot));
        var counter = fresh && mapped && disk is not null ? snapshot.HardwareCounters?.Disks.GetValueOrDefault(disk.Number) : null;
        var values = StorageUsageHistory.Values(counter);
        void Reading(string id, string? text)
        {
            var block = storageReadings[id];
            block.Text = text ?? "--";
            block.Foreground = text is null ? HeatBrushes.Stale : HeatBrushes.Neutral;
            AutomationProperties.SetName(block, block.Tag + ": " + block.Text);
        }
        Reading("ReadIops", values["ReadIOPS"] is { } read ? $"{read:0.#}/s" : null);
        Reading("WriteIops", values["WriteIOPS"] is { } write ? $"{write:0.#}/s" : null);
        Reading("Queue", values["Queue"] is { } queue ? $"{queue:0}" : null);
        var healthFresh = mapped && disk is { HealthSampleMilliseconds: > 0 } && now - disk.HealthSampleMilliseconds <= 90_000;
        Reading("Temperature", healthFresh && disk?.TemperatureCelsius is { } temperature ? $"{temperature:0.#} \u00B0C" : null);
        Reading("Health", healthFresh ? disk?.ReportedHealth : null);
        var volumes = disk is not null ? inventory.Volumes.Where(volume => volume.DiskNumbers.Contains(disk.Number)).ToArray() : [];
        storageVolumes.SetRows(mapped ? volumes : []);
        storageVolumes.Height = Math.Min(360, 48 + volumes.Length * 26);
        var spanned = volumes.Any(volume => volume.DiskNumbers.Count > 1);
        storageVolumeContext.Text = spanned ? "Spanned volumes: totals are shared across disks." : "";
        if (volumes.Any(volume => volume.Status is not null))
            storageVolumeContext.Text += (spanned ? " · " : "") + "Some volume details unavailable.";
        storageVolumeContext.Visibility = storageVolumeContext.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        var reliability = healthFresh ? disk?.Reliability : null;
        storageFacts.Text = disk is null ? "No accessible Windows storage devices reported."
            : $"{disk.Name}\nDisk {disk.Number}  |  {disk.Bus}  |  {disk.Media}  |  Device capacity: {Size(disk.CapacityBytes)}\n" +
              $"Firmware: {disk.Firmware ?? "not reported"}  |  Logical / physical sectors: {Size(disk.LogicalSectorBytes)} / {Size(disk.PhysicalSectorBytes)}\n" +
              $"TRIM support (driver): {(disk.TrimSupported is { } trim ? trim ? "Yes" : "No" : "not reported")}\n" +
              $"Reported wear: {(reliability?.WearPercent is { } wear ? $"{wear:0.#}% used" : "not reported")}  |  Power-on hours: {(reliability?.PowerOnHours is { } hours ? $"{hours:0}" : "not reported")}\n" +
              $"Uncorrected read / write errors: {(reliability?.ReadErrorsUncorrected is { } readErrors ? $"{readErrors:0}" : "--")} / {(reliability?.WriteErrorsUncorrected is { } writeErrors ? $"{writeErrors:0}" : "--")}";
        storageSource.Text = "Source: Windows storage APIs and PhysicalDisk counters.\n" +
            "Health cache: up to 1 minute; unavailable health remains unknown.\n" +
            "RAID and virtual disks may hide physical media." +
            (inventory.Status is { } status ? "\n" + status : "");
        SetStorageStatus(!mapped ? inventory.Status ?? "Storage discovery is stale; waiting for current device mapping."
            : disk is null ? "Waiting for storage device discovery."
            : !fresh ? "Storage performance readings are stale."
            : counter is null ? "Performance readings are unavailable for this device; identity and volume facts may still be available." : "");
        RenderStorageHistory(disk);
    }

    private void RenderStorageHistory(StorageDisk? disk)
    {
        var end = paused && storageDrawEnd > 0 ? storageDrawEnd : Environment.TickCount64;
        var minutes = settings.StorageHistoryMinutes;
        var points = disk is null ? [] : storageHistory.Get(disk.Key)?.Window(end, TimeSpan.FromMinutes(minutes)) ?? [];
        foreach (var item in storagePlots)
        {
            var first = points.Select(point => (point.MonotonicMilliseconds, point.Values.GetValueOrDefault(item.Key))).ToArray();
            var second = item.SecondKey is null ? [] : points.Select(point => (point.MonotonicMilliseconds, point.Values.GetValueOrDefault(item.SecondKey))).ToArray();
            var latest = points.LastOrDefault();
            var current = latest is not null && end - latest.MonotonicMilliseconds <= 3500 ? latest : null;
            string Quantity(double? value) => value is { } number ? item.Format(number) : "--";
            static string? Operations(string key) => key switch { "ReadMs" => "ReadIOPS", "WriteMs" => "WriteIOPS", _ => null };
            static bool Idle(MetricHistoryPoint point, string key) => Operations(key) is { } operations &&
                point.Values.GetValueOrDefault(key) is null && point.Values.GetValueOrDefault(operations) is { } count && count <= 0;
            string Sample(MetricHistoryPoint point, string key) => Idle(point, key) ? "no I/O" : Quantity(point.Values.GetValueOrDefault(key));
            item.First.SetIdle(points.Select(point => (point.MonotonicMilliseconds, Idle(point, item.Key))).ToArray());
            if (item.SecondKey is { } secondKey) item.Second?.SetIdle(points.Select(point => (point.MonotonicMilliseconds, Idle(point, secondKey))).ToArray());
            item.Reading.Text = item.SecondKey is null ? Quantity(current?.Values.GetValueOrDefault(item.Key))
                : (current is null ? "R --   W --" : $"R {Sample(current, item.Key)}   W {Sample(current, item.SecondKey)}");
            var maximum = item.Key == "Active" ? 100
                : Math.Max(item.Key == "Read" ? 1024 : 1, GraphScale.Maximum(first.Concat(second).Select(point => point.Item2).OfType<double>()));
            item.Axis.Text = $"{minutes} {(minutes == 1 ? "minute" : "minutes")} to now  |  0 - {item.Format(maximum)}";
            if (item.SecondKey is not null)
                item.First.FormatSample = stamp =>
                {
                    var point = points.MinBy(point => Math.Abs(point.MonotonicMilliseconds - stamp));
                    return point is null || Math.Abs(point.MonotonicMilliseconds - stamp) > 1500 ? "No sample"
                        : $"Read {Sample(point, item.Key)}; Write {Sample(point, item.SecondKey)}";
                };
            item.First.Update(first, end, maximum, minutes * 60);
            item.Second?.Update(second, end, maximum, minutes * 60);
            AutomationProperties.SetName(item.Surface, item.Reading.Text + $"; {minutes} minute history");
            AutomationProperties.SetName(item.Reading, item.First.InspectionLabel + ": " + item.Reading.Text);
        }
        storageDrawEnd = end;
    }

    private void SetStorageStatus(string message)
    {
        monitorCounterStatus.Text = message;
        monitorCounterStatus.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ToolTipService.SetToolTip(monitorCounterStatus, null);
    }

    private static string VolumeName(StorageVolume volume) =>
        (volume.MountPoints.Count > 0 ? string.Join(", ", volume.MountPoints) : "Not mounted") +
        (volume.Label.Length > 0 ? "  " + volume.Label : "");
}
