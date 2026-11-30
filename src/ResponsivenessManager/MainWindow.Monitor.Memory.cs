using ResponsivenessManager.Services;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using ResponsivenessManager.Controls;
using ResponsivenessManager.Core.ResourceMonitor;
using ResponsivenessManager.ViewModels;
using Windows.UI;

namespace ResponsivenessManager;

public sealed partial class MainWindow
{
    private Grid memoryBar = null!;
    private WrapPanel memoryLegend = null!;
    private Grid memoryPagedBar = null!, memoryNonpagedBar = null!;
    private TextBlock memoryPfnHeading = null!;
    private Grid memoryPfnBar = null!;
    private TextBlock memoryPagedTotal = null!, memoryNonpagedTotal = null!;
    private TextBox memoryPoolSearch = null!;
    private TextBlock memoryPoolCatalogStatus = null!;
    private IReadOnlyList<PoolTagRow>? memoryPoolRows;
    private IReadOnlyList<PoolTagRow>? memoryPoolBreakdownRows;
    private IReadOnlyList<MemoryBarPart> memoryPagedParts = [], memoryNonpagedParts = [];
    private TextBlock memoryScanStatus = null!, memoryUnavailable = null!;
    private readonly Dictionary<string, TextBlock> memoryReadings = [];
    private static readonly Brush MemoryInUseBrush = ThemePalette.Brush(ThemePalette.SeriesPurple2);
    private static readonly Brush MemoryModifiedBrush = ThemePalette.Brush(ThemePalette.SeriesOrange3);
    private static readonly Brush MemoryStandbyBrush = ThemePalette.Brush(ThemePalette.SeriesTeal1);
    private static readonly Brush MemoryFreeBrush = ThemePalette.Brush(ThemePalette.SeriesCyan6);
    private static readonly Brush[] MemoryAllocationBrushes =
    [
        MemoryInUseBrush,
        MemoryStandbyBrush,
        ThemePalette.Brush(ThemePalette.SeriesCyan5),
        ThemePalette.Brush(ThemePalette.SeriesIndigo2),
        MemoryFreeBrush,
        MemoryModifiedBrush,
    ];
    private static readonly Brush[] MemoryPoolBrushes =
    [
        MemoryAllocationBrushes[0], MemoryAllocationBrushes[1], MemoryAllocationBrushes[2], MemoryAllocationBrushes[3],
        ThemePalette.Brush(ThemePalette.SeriesGold2), MemoryFreeBrush,
    ];
    private static readonly Dictionary<string, Brush> MemoryPfnBrushes = new()
    {
        ["Process private"] = MemoryAllocationBrushes[0],
        ["Mapped file"] = MemoryAllocationBrushes[1],
        ["Shareable"] = MemoryAllocationBrushes[3],
        ["Page table"] = ThemePalette.Brush(ThemePalette.SeriesGreen2),
        ["Paged pool"] = MemoryAllocationBrushes[2],
        ["Nonpaged pool"] = ThemePalette.Brush(ThemePalette.SeriesCyan7),
        ["System PTE"] = ThemePalette.Brush(ThemePalette.SeriesRed3),
        ["Session private"] = ThemePalette.Brush(ThemePalette.SeriesRose3),
        ["Metafile"] = ThemePalette.Brush(ThemePalette.SeriesTeal3),
        ["AWE"] = ThemePalette.Brush(ThemePalette.SeriesRed4),
        ["Driver locked"] = ThemePalette.Brush(ThemePalette.SeriesOrange4),
        ["Kernel stack"] = ThemePalette.Brush(ThemePalette.SeriesGold3),
        ["Other"] = MemoryAllocationBrushes[3],
        ["Zeroed"] = MemoryFreeBrush,
        ["Free"] = ThemePalette.Brush(ThemePalette.SeriesNeutral2),
        ["Bad-page list"] = MemoryModifiedBrush,
    };

    private FrameworkElement BuildMemoryUsageView()
    {
        var body = new StackPanel { Padding = new Thickness(12, 14, 12, 12), Spacing = 16 };
        var history = BuildMemoryUsageHistory();
        var metrics = new Grid { ColumnSpacing = 28, RowSpacing = 18 };
        var groups = new[]
        {
            MemoryMetricGroup("Usage",
                ("InUse", "In use", "Physical RAM currently used by Windows, drivers and applications."),
                ("Available", "Available", "Standby plus free RAM, immediately available for reuse."),
                ("Cached", "Cached", "Standby plus modified pages. Overlaps available memory; do not add them together."),
                ("HardFaults", "Hard faults/s", "Disk-backed page faults summed across sampled processes, not hardware errors or memory bandwidth. Short-lived processes can be missed.")),
            MemoryMetricGroup("Commit",
                ("Committed", "Committed", "Virtual memory Windows has promised to back with RAM or paging files. Not physical RAM usage."),
                ("CommitLimit", "Limit", "Current system commit limit, including RAM and paging-file backing."),
                ("Headroom", "Headroom", "Commit limit minus current committed bytes. Not free physical RAM.")),
            MemoryMetricGroup("Capacity",
                ("Installed", "Installed", "Physically installed RAM."),
                ("Usable", "Usable", "Physical memory Windows can use; excludes hardware-reserved RAM."),
                ("Reserved", "Hardware reserved", "Installed RAM unavailable to Windows, including firmware and device reservations.")),
        };
        foreach (var group in groups) metrics.Children.Add(group);
        var columns = 0;
        void ArrangeMetrics()
        {
            var count = metrics.ActualWidth >= 1000 ? 3 : metrics.ActualWidth >= 650 ? 2 : 1;
            if (columns == count) return;
            columns = count;
            metrics.ColumnDefinitions.Clear();
            metrics.RowDefinitions.Clear();
            for (var index = 0; index < count; index++)
                metrics.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            for (var index = 0; index < (groups.Length + count - 1) / count; index++)
                metrics.RowDefinitions.Add(new() { Height = GridLength.Auto });
            for (var index = 0; index < groups.Length; index++)
            {
                Grid.SetColumn(groups[index], index % count);
                Grid.SetRow(groups[index], index / count);
            }
        }
        metrics.SizeChanged += (_, _) => ArrangeMetrics();
        ArrangeMetrics();
        body.Children.Add(WithProcessReadings(history, metrics, "TopMemoryProcesses",
            "RAM working set", MemoryPage, MemoryProcessUsage, bytes => Size((long)bytes), out memoryProcessReadings));
        var composition = new StackPanel { Spacing = 6 };
        memoryBar = new Grid { Height = 10, ColumnSpacing = 1 };
        memoryLegend = new WrapPanel { HorizontalSpacing = 18, VerticalSpacing = 4 };
        memoryUnavailable = MemoryText("Waiting for memory counters", 12);
        memoryUnavailable.Foreground = HeatBrushes.Stale;
        AutomationProperties.SetAutomationId(memoryUnavailable, "MemoryUnavailable");
        composition.Children.Add(memoryBar);
        composition.Children.Add(memoryLegend);
        composition.Children.Add(memoryUnavailable);
        body.Children.Add(composition);
        var tableHeading = new Grid { ColumnSpacing = 12 };
        tableHeading.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        tableHeading.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var title = memoryPfnHeading = MemoryText("PFN map", 14);
        title.FontWeight = FontWeights.SemiBold;
        title.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetAutomationId(title, "MemoryTechnicalHeading");
        tableHeading.Children.Add(title);
        var actions = new WrapPanel { HorizontalSpacing = 12, VerticalSpacing = 4 };
        memoryScanStatus = MemoryText("Not updated yet", 11);
        memoryScanStatus.Foreground = HeatBrushes.Label;
        memoryScanStatus.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetAutomationId(memoryScanStatus, "MemoryScanStatus");
        memoryScanButton = new Button
        {
            Content = "Update details",
            Style = (Style)Application.Current.Resources["FlatButtonStyle"],
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAutomationId(memoryScanButton, "MonitorMemoryScan");
        ToolTipService.SetToolTip(memoryScanButton, "Capture Windows physical-page uses and states. This can take a few seconds; readings above keep updating.");
        memoryScanButton.Click += (_, _) => StartMemoryScan();
        actions.Children.Add(memoryScanButton);
        Grid.SetColumn(actions, 1);
        tableHeading.Children.Add(actions);
        var technical = new StackPanel { Spacing = 6 };
        technical.Children.Add(tableHeading);
        technical.Children.Add(memoryScanStatus);
        var scope = MemoryText("Windows physical-page categories and states, not an app-by-app RAM breakdown.", 12);
        scope.Foreground = HeatBrushes.Label;
        technical.Children.Add(scope);
        memoryPfnBar = new Grid { Height = 10, ColumnSpacing = 1 };
        AutomationProperties.SetAutomationId(memoryPfnBar, "MemoryPfnBar");
        AutomationProperties.SetName(memoryPfnBar, "PFN map");
        AutomationProperties.SetHelpText(memoryPfnBar, "Physical-page uses, including zeroed, free and bad-page lists, from the same snapshot as the table below.");
        technical.Children.Add(memoryPfnBar);
        memoryTechnicalUses.Height = 66;
        AutomationProperties.SetAutomationId(memoryTechnicalUses, "MemoryTechnicalTable");
        AutomationProperties.SetName(memoryTechnicalUses, "Physical-page uses and states");
        AutomationProperties.SetHelpText(memoryTechnicalUses, "Windows page-use categories with separate Active, Standby, Modified and Transition bytes from one snapshot. These are page uses, not software ownership.");
        technical.Children.Add(memoryTechnicalUses);
        body.Children.Add(technical);
        ApplyMemoryBar(null);
        return new ScrollViewer
        {
            Content = body,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
    }

    private FrameworkElement BuildMemoryPoolView()
    {
        var layout = new Grid { RowSpacing = 12 };
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        var summaries = new StackPanel { Padding = new Thickness(12, 14, 12, 0), Spacing = 14 };
        StackPanel Pool(string label, string id, out TextBlock total, out Grid bar)
        {
            var group = new StackPanel { Spacing = 6 };
            total = MemoryText(label + ": --", 14);
            total.FontWeight = FontWeights.SemiBold;
            ToolTipService.SetToolTip(total, "Sum of Windows pool-tag allocation bytes, not a physical-page total.");
            bar = new Grid { Height = 10, ColumnSpacing = 1 };
            AutomationProperties.SetAutomationId(total, id + "Total");
            AutomationProperties.SetAutomationId(bar, id + "Bar");
            AutomationProperties.SetName(bar, label + " allocation shares");
            AutomationProperties.SetHelpText(bar, "Five largest allocation tags and all remaining tags. Widths show shares of this pool's collected allocations, not a capacity limit.");
            group.Children.Add(total);
            group.Children.Add(bar);
            return group;
        }
        summaries.Children.Add(Pool("Paged pool", "MemoryPaged", out memoryPagedTotal, out memoryPagedBar));
        summaries.Children.Add(Pool("Nonpaged pool", "MemoryNonpaged", out memoryNonpagedTotal, out memoryNonpagedBar));
        memoryPoolSearch = new TextBox
        {
            PlaceholderText = "Search tags, binaries or purpose",
            Width = 320,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        AutomationProperties.SetAutomationId(memoryPoolSearch, "MemoryPoolSearch");
        AutomationProperties.SetName(memoryPoolSearch, "Search pool tags");
        AutomationProperties.SetHelpText(memoryPoolSearch, "Filter by tag, catalog binary/component, scanned binary candidate or allocation purpose. Pool bars remain system-wide.");
        ToolTipService.SetToolTip(memoryPoolSearch, "Filter by tag, catalog binary/component, scanned binary candidate or allocation purpose. Pool bars remain system-wide.");
        memoryPoolSearch.TextChanged += (_, _) => ApplyMemoryPoolTable(monitorData.PoolTags);
        var tools = new WrapPanel { HorizontalSpacing = 12, VerticalSpacing = 6 };
        tools.Children.Add(memoryPoolSearch);
        tools.Children.Add(BuildMemoryBinaryScanButton());
        summaries.Children.Add(tools);
        memoryBinaryScanStatus = MemoryText("Binary strings: not scanned", 11);
        memoryBinaryScanStatus.Foreground = HeatBrushes.Label;
        AutomationProperties.SetAutomationId(memoryBinaryScanStatus, "MemoryBinaryScanStatus");
        summaries.Children.Add(memoryBinaryScanStatus);
        memoryPoolCatalogStatus = MemoryText("", 11);
        memoryPoolCatalogStatus.Foreground = HeatBrushes.Stale;
        memoryPoolCatalogStatus.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(memoryPoolCatalogStatus, "MemoryPoolCatalogStatus");
        summaries.Children.Add(memoryPoolCatalogStatus);
        layout.Children.Add(summaries);
        var table = Stack(poolTagSection);
        table.Visibility = Visibility.Visible;
        Grid.SetRow(table, 1);
        layout.Children.Add(table);
        return layout;
    }

    private void ApplyMemoryPoolTable(IReadOnlyList<PoolTagRow> rows)
    {
        UpdateMemoryPoolParts(rows);
        var query = memoryPoolSearch.Text.Trim();
        IReadOnlyList<PoolTagRow> matches = query.Length == 0 ? rows :
            rows.Where(row => row.Matches(query)).ToArray();
        poolTags.EmptyMessage = rows.Count == 0 ? "Pool tags unavailable." : "No matching pool tags.";
        poolTags.SetRows(matches);
        poolTagSection.SetSummary(rows.Count == 0 ? "" : query.Length == 0
            ? $"{rows.Count:N0} tags" : $"{matches.Count:N0} of {rows.Count:N0} tags");
        memoryPoolCatalogStatus.Text = monitorData.PoolTagCatalogProblem ?? "";
        memoryPoolCatalogStatus.Visibility = monitorData.PoolTagCatalogProblem is null ? Visibility.Collapsed : Visibility.Visible;
        if (rows.Count > 0) ApplyMemoryBinaryCacheStatus();
    }

    private void ApplyMemoryTechnical(PhysicalMemoryScan scan)
    {
        memoryTechnicalUses.EmptyMessage = scan.Error ?? "No classified physical pages.";
        var rows = MemoryBarBreakdown.PfnRows(scan);
        memoryTechnicalUses.SetRows(rows);
        memoryTechnicalUses.Height = 40 + Math.Clamp(rows.Count, 1, 19) * 26;
        var parts = MemoryBarBreakdown.Pfn(scan);
        FillBar(memoryPfnBar, null, parts.Select(part =>
            (part.Label, part.Bytes, MemoryPfnBrushes.GetValueOrDefault(part.Label, MemoryAllocationBrushes[3]), part.Description)));
        memoryPfnBar.Visibility = parts.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        memoryPfnHeading.Foreground = scan.Error is null ? HeatBrushes.Neutral : HeatBrushes.Stale;
        var details = scan.Error is { } error ? $"PFN snapshot unavailable: {error}" :
            $"PFN snapshot {scan.Time.ToLocalTime():HH:mm:ss} / {scan.Duration.TotalSeconds:0.0} s / Scanned {Size(scan.TotalBytes)}" +
            $" / Zeroed {Size(scan.ZeroBytes)} / Free {Size(scan.FreeBytes)} / Bad-page list {Size(scan.BadBytes)}";
        details += "\nIn use = Active + Transition. Total includes Standby + Modified.\n" +
            "RAM % includes zeroed/free/bad lists. Bad pages are Windows-reported, not a hardware test.";
        ToolTipService.SetToolTip(memoryPfnHeading, details);
        AutomationProperties.SetHelpText(memoryPfnHeading, details);
    }

    private void ApplyMemoryPools(IReadOnlyList<PoolTagRow> rows)
    {
        if (closed || paused || minimized || dialogOpen || currentTab != MonitorTab || !Showing(MemoryPage, 1)) return;
        if (ReferenceEquals(memoryPoolRows, rows)) return;
        memoryPoolRows = rows;
        UpdateMemoryPoolParts(rows);
        void Pool(bool paged, TextBlock total, Grid bar)
        {
            var parts = paged ? memoryPagedParts : memoryNonpagedParts;
            total.Text = (paged ? "Paged pool: " : "Nonpaged pool: ") +
                (rows.Count == 0 ? "--" : Size(parts.Sum(part => part.Bytes)));
            FillBar(bar, null, parts.Select((part, index) =>
                (part.Label, part.Bytes, MemoryPoolBrushes[index], part.Description)));
            bar.Visibility = parts.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        Pool(true, memoryPagedTotal, memoryPagedBar);
        Pool(false, memoryNonpagedTotal, memoryNonpagedBar);
    }

    private void UpdateMemoryPoolParts(IReadOnlyList<PoolTagRow> rows)
    {
        if (ReferenceEquals(memoryPoolBreakdownRows, rows)) return;
        memoryPoolBreakdownRows = rows;
        memoryPagedParts = MemoryBarBreakdown.Pool(rows, true);
        memoryNonpagedParts = MemoryBarBreakdown.Pool(rows, false);
    }

    private Brush? MemoryPoolMarker(PoolTagRow row, bool paged)
    {
        if ((paged ? row.PagedBytes : row.NonPagedBytes) <= 0) return null;
        var parts = paged ? memoryPagedParts : memoryNonpagedParts;
        for (var index = 0; index < parts.Count; index++)
            if (parts[index].Key == row.Tag || parts[index].Key == "Other tags") return MemoryPoolBrushes[index];
        return null;
    }

    private StackPanel MemoryMetricGroup(string title, params (string Id, string Label, string Detail)[] readings)
    {
        var group = new StackPanel { Spacing = 10 };
        var heading = MemoryText(title, 14);
        heading.FontWeight = FontWeights.SemiBold;
        AutomationProperties.SetAutomationId(heading, "Memory" + title + "Heading");
        group.Children.Add(heading);
        var values = new WrapPanel { HorizontalSpacing = 18, VerticalSpacing = 10 };
        foreach (var (id, label, detail) in readings)
        {
            var value = MemoryText("--", 18);
            value.TextWrapping = TextWrapping.NoWrap;
            value.Tag = label;
            AutomationProperties.SetAutomationId(value, "Memory" + id);
            AutomationProperties.SetName(value, label + ": --");
            AutomationProperties.SetHelpText(value, detail);
            memoryReadings.Add(id, value);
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

    private void ApplyMemoryBar(MemoryComposition? memory)
    {
        if (closed || paused || minimized || dialogOpen || currentTab != MonitorTab || !Showing(MemoryPage, 0)) return;
        void Reading(string id, long? bytes)
        {
            var value = memoryReadings[id];
            var text = bytes is { } size ? Size(size) : "--";
            if (id == "InUse" && memory is { TotalBytes: > 0 })
                text += $" ({100.0 * memory.InUseBytes / memory.TotalBytes:0}%)";
            if (value.Text == text) return;
            value.Text = text;
            value.Foreground = bytes.HasValue ? HeatBrushes.Neutral : HeatBrushes.Stale;
            AutomationProperties.SetName(value, value.Tag + ": " + text);
        }
        Reading("InUse", memory?.InUseBytes);
        Reading("Available", memory?.AvailableBytes);
        Reading("Cached", memory?.CachedBytes);
        Reading("Committed", memory?.CommitBytes);
        Reading("CommitLimit", memory?.CommitLimitBytes);
        Reading("Headroom", memory is null ? null : Math.Max(0, memory.CommitLimitBytes - memory.CommitBytes));
        Reading("Installed", memory?.InstalledBytes);
        Reading("Usable", memory?.TotalBytes);
        Reading("Reserved", memory?.HardwareReservedBytes);
        var faults = MemoryHardFaultRate(Environment.TickCount64);
        var faultText = faults is { } rate && rate >= 0 && double.IsFinite(rate) ? $"{rate:0.#}" : "--";
        var faultReading = memoryReadings["HardFaults"];
        if (faultReading.Text != faultText)
        {
            faultReading.Text = faultText;
            faultReading.Foreground = faultText == "--" ? HeatBrushes.Stale : HeatBrushes.Neutral;
            AutomationProperties.SetName(faultReading, "Hard faults/s: " + faultText);
        }
        memoryUnavailable.Visibility = memory is null ? Visibility.Visible : Visibility.Collapsed;
        memoryUnavailable.Text = "Memory readings unavailable; waiting for valid counters.";
        RenderMemoryUsageHistory();
        if (memory is null)
        {
            memoryBar.Children.Clear();
            memoryBar.ColumnDefinitions.Clear();
            memoryLegend.Children.Clear();
            return;
        }
        FillBar(memoryBar, memoryLegend,
        [
            ("In use", memory.InUseBytes, MemoryInUseBrush, $"In use: {Size(memory.InUseBytes)}"),
            ("Modified", memory.ModifiedBytes, MemoryModifiedBrush, "Modified pages must be written before reuse."),
            ("Standby", memory.StandbyBytes, MemoryStandbyBrush, "Cached pages that can be reused without a disk write."),
            ("Free", memory.FreeBytes, MemoryFreeBrush, "Free and zeroed pages ready for allocation."),
        ]);
    }

    private double? MemorySharePercent(PhysicalMemoryPfnRow row) =>
        memoryScan is { Error: null, TotalBytes: > 0 } scan && row.TotalBytes >= 0 && row.TotalBytes <= scan.TotalBytes
            ? 100.0 * row.TotalBytes / scan.TotalBytes : null;

    private static TextBlock MemoryText(string text, double size) => new()
    {
        Text = text,
        FontSize = size,
        Foreground = HeatBrushes.Neutral,
        TextWrapping = TextWrapping.Wrap,
    };
}
