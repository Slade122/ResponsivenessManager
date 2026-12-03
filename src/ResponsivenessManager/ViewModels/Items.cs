using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Analysis;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.ResourceMonitor;
using System.Collections.ObjectModel;

namespace ResponsivenessManager.ViewModels;

public sealed class GpuMemoryCell : Observable
{
    private string text = "";
    private string detail = "";
    public string Text { get => text; private set => Set(ref text, value); }
    public string Detail { get => detail; private set => Set(ref detail, value); }
    public void Update(ProcessRow row, ulong? luid, string name)
    {
        var allocation = row.GpuMemoryAllocations.FirstOrDefault(memory => memory.AdapterLuid == luid);
        Text = allocation is { DedicatedBytes: > 0 } ? ByteUnits.Size(allocation.DedicatedBytes.Value)
            : allocation is { DedicatedBytes: null } || row.GpuMemoryAvailable == false ? "--" : "";
        if (luid is null && row.GpuMemoryAllocations.Count == 0 && row.GpuMemoryAvailable != false && row.GpuDedicatedBytes > 0)
            Text = ByteUnits.Size(row.GpuDedicatedBytes);
        Detail = $"{name}: {(Text.Length > 0 ? Text : "No dedicated allocation reported")}";
    }
}

/// <summary>A display slot; rows are re-sorted every second, so slots take new processes instead of moving containers.</summary>
public sealed class ProcessItem : Observable
{
    public ObservableCollection<GpuMemoryCell> GpuMemoryCells { get; } = [];
    public void UpdateGpuMemory(ProcessRow row, IReadOnlyList<(ulong? Luid, string Name)> adapters)
    {
        while (GpuMemoryCells.Count < adapters.Count) GpuMemoryCells.Add(new());
        while (GpuMemoryCells.Count > adapters.Count) GpuMemoryCells.RemoveAt(GpuMemoryCells.Count - 1);
        for (var index = 0; index < adapters.Count; index++)
            GpuMemoryCells[index].Update(row, adapters[index].Luid, adapters[index].Name);
    }
    private int processId;
    private string pidText = "";
    private string name = "";
    private string cpuText = "";
    private string busyText = "";
    private SolidColorBrush cpuBrush = HeatBrushes.Stale;
    private string threadText = "";
    private SolidColorBrush threadBrush = HeatBrushes.Stale;
    private string threadsText = "";
    private string switchesText = "";
    private string cpuTimeText = "";
    private string cpuShareText = "";
    private SolidColorBrush cpuShareBrush = HeatBrushes.Stale;
    private string cpuWaitText = "";
    private SolidColorBrush cpuWaitBrush = HeatBrushes.Stale;
    private string? cpuWaitDetail;
    private string inputText = "";
    private SolidColorBrush inputBrush = HeatBrushes.Stale;
    private string framesText = "";
    private string gpuText = "";
    private SolidColorBrush gpuBrush = HeatBrushes.Stale;
    private string vramText = "";
    private string vramDetails = "";
    private string memoryText = "";
    private string privateText = "";
    private string faultsText = "";
    private SolidColorBrush faultsBrush = HeatBrushes.Stale;
    private string handlesText = "";
    private string readText = "";
    private string writeText = "";
    private string diskText = "";
    private SolidColorBrush diskBrush = HeatBrushes.Stale;
    private string downText = "";
    private string upText = "";
    private SolidColorBrush rowBrush = HeatBrushes.Transparent;
    private string tagText = "";
    private string impactText = "";
    private SolidColorBrush impactBrush = HeatBrushes.Stale;
    private string? impactReasons;
    private Thickness treeMargin = new(4, 0, 0, 0);
    private Visibility treeExpandVisibility = Visibility.Collapsed;
    private Visibility treeTotalVisibility = Visibility.Collapsed;
    private string treeGlyph = "", treeToggleLabel = "";

    public string TreeKey { get; private set; } = "";
    public Thickness TreeMargin { get => treeMargin; private set => Set(ref treeMargin, value); }
    public Visibility TreeExpandVisibility { get => treeExpandVisibility; private set => Set(ref treeExpandVisibility, value); }
    public Visibility TreeTotalVisibility { get => treeTotalVisibility; private set => Set(ref treeTotalVisibility, value); }
    public string TreeGlyph { get => treeGlyph; private set => Set(ref treeGlyph, value); }
    public string TreeToggleLabel { get => treeToggleLabel; private set => Set(ref treeToggleLabel, value); }

    public string ImpactText { get => impactText; private set => Set(ref impactText, value); }

    public SolidColorBrush ImpactBrush { get => impactBrush; private set => Set(ref impactBrush, value); }

    public string? ImpactReasons { get => impactReasons; private set => Set(ref impactReasons, value); }

    public int ProcessId => processId;

    public override string ToString() => $"{Name} {PidText}";

    public string PidText { get => pidText; private set => Set(ref pidText, value); }

    public ProcessRow? Row { get; private set; }

    public string Name { get => name; private set => Set(ref name, value); }

    public string CpuText { get => cpuText; private set => Set(ref cpuText, value); }

    public string BusyText { get => busyText; private set => Set(ref busyText, value); }

    public SolidColorBrush CpuBrush { get => cpuBrush; private set => Set(ref cpuBrush, value); }

    public string ThreadText { get => threadText; private set => Set(ref threadText, value); }

    public SolidColorBrush ThreadBrush { get => threadBrush; private set => Set(ref threadBrush, value); }

    public string ThreadsText { get => threadsText; private set => Set(ref threadsText, value); }

    public string SwitchesText { get => switchesText; private set => Set(ref switchesText, value); }

    public string CpuTimeText { get => cpuTimeText; private set => Set(ref cpuTimeText, value); }

    public string CpuShareText { get => cpuShareText; private set => Set(ref cpuShareText, value); }

    public SolidColorBrush CpuShareBrush { get => cpuShareBrush; private set => Set(ref cpuShareBrush, value); }

    public string CpuWaitText { get => cpuWaitText; private set => Set(ref cpuWaitText, value); }

    public SolidColorBrush CpuWaitBrush { get => cpuWaitBrush; private set => Set(ref cpuWaitBrush, value); }

    public string? CpuWaitDetail { get => cpuWaitDetail; private set => Set(ref cpuWaitDetail, value); }

    public string InputText { get => inputText; private set => Set(ref inputText, value); }

    public SolidColorBrush InputBrush { get => inputBrush; private set => Set(ref inputBrush, value); }

    public string FramesText { get => framesText; private set => Set(ref framesText, value); }

    public string GpuText { get => gpuText; private set => Set(ref gpuText, value); }

    public SolidColorBrush GpuBrush { get => gpuBrush; private set => Set(ref gpuBrush, value); }

    public string VramText { get => vramText; private set => Set(ref vramText, value); }
    public string VramDetails { get => vramDetails; private set => Set(ref vramDetails, value); }

    public string MemoryText { get => memoryText; private set => Set(ref memoryText, value); }

    public string PrivateText { get => privateText; private set => Set(ref privateText, value); }

    public string FaultsText { get => faultsText; private set => Set(ref faultsText, value); }

    public SolidColorBrush FaultsBrush { get => faultsBrush; private set => Set(ref faultsBrush, value); }

    public string HandlesText { get => handlesText; private set => Set(ref handlesText, value); }

    public string ReadText { get => readText; private set => Set(ref readText, value); }

    public string WriteText { get => writeText; private set => Set(ref writeText, value); }

    public string DiskText { get => diskText; private set => Set(ref diskText, value); }

    public SolidColorBrush DiskBrush { get => diskBrush; private set => Set(ref diskBrush, value); }

    public string DownText { get => downText; private set => Set(ref downText, value); }

    public string UpText { get => upText; private set => Set(ref upText, value); }

    public SolidColorBrush RowBrush { get => rowBrush; private set => Set(ref rowBrush, value); }

    public string TagText { get => tagText; private set => Set(ref tagText, value); }

    public void Update(ProcessRow row, bool pinned, ImpactScore impact = default)
    {
        TreeKey = "";
        TreeMargin = new Thickness(4, 0, 0, 0);
        TreeExpandVisibility = Visibility.Collapsed;
        TreeTotalVisibility = Visibility.Collapsed;
        Row = row;
        processId = row.ProcessId;
        PidText = row.ProcessId.ToString();
        Name = row.Name;
        var shown = impact.Score >= ResponsivenessImpact.DisplayFloor;
        ImpactText = shown ? $"{impact.Score:0}" : "";
        ImpactBrush = shown ? HeatBrushes.ForLevel(impact.Score / 100) : HeatBrushes.Stale;
        ImpactReasons = shown ? impact.Reasons : null;
        CpuText = row.CpuPercent >= 0.05 ? $"{row.CpuPercent:0.0}%" : "";
        CpuBrush = row.CpuPercent >= 0.05 ? HeatBrushes.For(Heat.ProcessCpu, row.CpuPercent) : HeatBrushes.Stale;
        BusyText = row.BusyCpuPercent is not { } busy ? "--" : busy >= 0.05 ? $"{busy:0.0}%" : "";
        ThreadText = row.BusiestThreadPercent >= 0.5 ? CpuShare.Format(row.BusiestThreadPercent) : "";
        ThreadBrush = row.BusiestThreadPercent >= 0.5 ? HeatBrushes.For(Heat.CoreLoad, row.BusiestThreadPercent) : HeatBrushes.Stale;
        ThreadsText = row.ThreadCount.ToString();
        SwitchesText = row.ContextSwitchesPerSecond >= 1 ? $"{row.ContextSwitchesPerSecond:#,0}" : "";
        CpuTimeText = CpuTime(row.CpuTime);
        CpuShareText = row.CpuMinuteAverage >= 0.05 ? $"{row.CpuMinuteAverage:0.0}%" : "";
        CpuShareBrush = row.CpuMinuteAverage >= 0.05 ? HeatBrushes.For(Heat.ProcessCpu, row.CpuMinuteAverage) : HeatBrushes.Stale;
        CpuWaitText = row.CpuWaitP99Ms is not { } wait ? "--" : wait > 0 ? (wait < 1 ? $"{wait:0.00} ms" : $"{wait:0.0} ms") : "";
        CpuWaitBrush = row.CpuWaitP99Ms is { } waitValue ? HeatBrushes.For(Heat.ProcessCpuWait, waitValue) : HeatBrushes.Stale;
        CpuWaitDetail = row.CpuWaitLongestMs is { } longest && row.CpuWaitP99Ms is not null
            ? $"Longest wait {longest:0.00} ms. One event-time second, delayed 2–3 seconds for ETW delivery."
            : "Needs observed waits and administrator kernel tracing without lost events.";
        InputText = row.Hung ? "HUNG" : row.UiResponseMs is { } ui ? $"{ui:0.0} ms" : "";
        InputBrush = row.Hung ? HeatBrushes.ForLevel(1) : HeatBrushes.For(Heat.UiResponse, row.UiResponseMs);
        FramesText = row.PresentsPerSecond > 0 ? $"{row.PresentsPerSecond:0}" : "";
        GpuText = row.GpuAvailable == false ? "--" : row.GpuPercent >= 0.5 ? $"{row.GpuPercent:0}%" : "";
        GpuBrush = row.GpuAvailable == false ? HeatBrushes.Stale : HeatBrushes.For(Heat.ProcessGpu, row.GpuPercent);
        VramText = GpuMemoryDisplay.Format(row);
        VramDetails = GpuMemoryDisplay.Format(row, detailed: true);
        MemoryText = Bytes(row.WorkingSetBytes);
        PrivateText = Bytes(row.PrivateBytes);
        FaultsText = row.HardFaultsPerSecond >= 1 ? $"{row.HardFaultsPerSecond:0}" : "";
        FaultsBrush = HeatBrushes.For(Heat.ProcessHardFaults, row.HardFaultsPerSecond);
        HandlesText = $"{row.HandleCount:#,0}";
        ReadText = row.DiskReadRateMBps is { } read ? Rate(ByteUnits.FromMebibytes(read)) : "--";
        WriteText = row.DiskWriteRateMBps is { } write ? Rate(ByteUnits.FromMebibytes(write)) : "--";
        DiskText = row.DiskLatencyMs is { } latency ? $"{latency:0.0}" : "";
        DiskBrush = HeatBrushes.For(Heat.DiskLatency, row.DiskLatencyMs);
        DownText = row.NetworkReceiveRateMbps is { } receive ? Rate(ByteUnits.FromMegabits(receive)) : "--";
        UpText = row.NetworkSendRateMbps is { } send ? Rate(ByteUnits.FromMegabits(send)) : "--";
        RowBrush = row.IsTarget ? HeatBrushes.TargetRow : HeatBrushes.Transparent;
        TagText = row.IsTarget ? pinned ? "PINNED" : "TARGET" : "";
    }

    public void UpdateTree(string key, string label, int depth, bool hasChildren, bool expanded,
        ProcessTreeTotals totals, ProcessRow? row, bool pinned, ImpactScore impact, string? detail = null)
    {
        Update(row ?? new ProcessRow(0, label, 0, 0, null, false, 0, 0, null, null, 0, 0, false), pinned, impact);
        if (row is null)
        {
            Row = null;
            PidText = detail ?? $"{totals.Count:N0} processes";
            ImpactText = InputText = FramesText = BusyText = ThreadText = ThreadsText = SwitchesText = CpuTimeText = CpuShareText =
                CpuWaitText = GpuText = FaultsText = HandlesText = DiskText = TagText = "";
            CpuWaitDetail = null;
            GpuMemoryCells.Clear();
        }
        TreeKey = key;
        TreeTotalVisibility = row is null ? Visibility.Visible : Visibility.Collapsed;
        TreeMargin = new Thickness(4 + depth * 16 + (hasChildren ? 0 : 24), 0, 0, 0);
        TreeExpandVisibility = hasChildren ? Visibility.Visible : Visibility.Collapsed;
        TreeGlyph = expanded ? "\uE70D" : "\uE76C";
        TreeToggleLabel = $"{(expanded ? "Collapse" : "Expand")} {label}" +
            (row is null && key.StartsWith("process:", StringComparison.Ordinal) ? $" group, {detail}" : "");
        CpuText = totals.CpuPercent >= 0.05 ? $"{totals.CpuPercent:0.0}%" : "";
        CpuBrush = totals.CpuPercent >= 0.05 ? HeatBrushes.For(Heat.ProcessCpu, totals.CpuPercent) : HeatBrushes.Stale;
        MemoryText = Bytes(totals.WorkingSetBytes);
        PrivateText = Bytes(totals.PrivateBytes);
        ReadText = totals.ReadMBps is { } read ? Rate(ByteUnits.FromMebibytes(read)) : "--";
        WriteText = totals.WriteMBps is { } write ? Rate(ByteUnits.FromMebibytes(write)) : "--";
        DownText = totals.ReceiveMbps is { } down ? Rate(ByteUnits.FromMegabits(down)) : "--";
        UpText = totals.SendMbps is { } up ? Rate(ByteUnits.FromMegabits(up)) : "--";
    }

    private static string Bytes(long bytes) => ByteUnits.Size(bytes);

    private static string CpuTime(long ticks)
    {
        var time = TimeSpan.FromTicks(Math.Max(0, ticks));
        return time.TotalHours >= 1 ? $"{(int)time.TotalHours}h {time.Minutes:00}m"
            : time.TotalMinutes >= 1 ? $"{time.Minutes}m {time.Seconds:00}s"
            : time.TotalSeconds >= 1 ? $"{time.Seconds}s" : "";
    }

    // Headers carry the "/s", matching the summary cards, so cells stay narrow enough for the table to fit the window.
    private static string Rate(double bytesPerSecond) => bytesPerSecond < 102.4 ? "" : ByteUnits.Size(bytesPerSecond);
}

public sealed class DriverItem : Observable
{
    private string fileName = "";
    private string description = "";
    private string dpcText = "";
    private string isrText = "";
    private string coreText = "";
    private SolidColorBrush coreBrush = HeatBrushes.Stale;
    private string longestText = "";
    private SolidColorBrush longestBrush = HeatBrushes.Stale;
    private string recentText = "";
    private SolidColorBrush recentBrush = HeatBrushes.Stale;
    private string worstEverText = "";
    private SolidColorBrush worstEverBrush = HeatBrushes.Stale;
    private string longCallsText = "";
    private SolidColorBrush longCallsBrush = HeatBrushes.Stale;
    private string spreadText = "";

    public string FileName { get => fileName; private set => Set(ref fileName, value); }

    public override string ToString() => FileName;

    public string Description { get => description; private set => Set(ref description, value); }

    public string DpcText { get => dpcText; private set => Set(ref dpcText, value); }

    public string IsrText { get => isrText; private set => Set(ref isrText, value); }

    public string CoreText { get => coreText; private set => Set(ref coreText, value); }

    public SolidColorBrush CoreBrush { get => coreBrush; private set => Set(ref coreBrush, value); }

    public string LongestText { get => longestText; private set => Set(ref longestText, value); }

    public SolidColorBrush LongestBrush { get => longestBrush; private set => Set(ref longestBrush, value); }

    public string RecentText { get => recentText; private set => Set(ref recentText, value); }

    public SolidColorBrush RecentBrush { get => recentBrush; private set => Set(ref recentBrush, value); }

    public string WorstEverText { get => worstEverText; private set => Set(ref worstEverText, value); }

    public SolidColorBrush WorstEverBrush { get => worstEverBrush; private set => Set(ref worstEverBrush, value); }

    public string LongCallsText { get => longCallsText; private set => Set(ref longCallsText, value); }

    public SolidColorBrush LongCallsBrush { get => longCallsBrush; private set => Set(ref longCallsBrush, value); }

    /// <summary>Tooltip: every call since start by duration.</summary>
    public string SpreadText { get => spreadText; private set => Set(ref spreadText, value); }

    public void Update(DriverRow row)
    {
        FileName = row.FileName;
        Description = row.Description;
        DpcText = row.DpcPerSecond >= 0.5 ? $"{row.DpcPerSecond:#,0}" : "";
        IsrText = row.IsrPerSecond >= 0.5 ? $"{row.IsrPerSecond:#,0}" : "";
        CoreText = $"{row.CorePercent:0.00}%";
        CoreBrush = HeatBrushes.For(Heat.DpcCorePercent, row.CorePercent);
        LongestText = $"{row.LongestMs:0.000} ms";
        LongestBrush = HeatBrushes.For(Heat.DpcLongestMs, row.LongestMs);
        RecentText = row.LongestRecentMs > 0 ? $"{row.LongestRecentMs:0.000} ms" : "";
        RecentBrush = HeatBrushes.For(Heat.DpcLongestMs, row.LongestRecentMs);
        WorstEverText = row.WorstEverMs > 0 ? $"{row.WorstEverMs:0.000} ms" : "";
        WorstEverBrush = HeatBrushes.For(Heat.DpcLongestMs, row.WorstEverMs);
        var longCalls = row.LifetimeLongCalls;
        LongCallsText = longCalls > 0 ? $"{longCalls:#,0}" : row.LifetimeCalls > 0 ? "0" : "";
        LongCallsBrush = longCalls > 0 ? HeatBrushes.For(Heat.DpcLongestMs, 1) : HeatBrushes.Neutral;
        SpreadText = row.LifetimeCalls == 0 ? "No calls recorded since start." :
            $"{row.LifetimeCalls:#,0} calls since start" +
            (row.WorstEverTime is { } worst ? $", worst {row.WorstEverMs:0.000} ms at {worst:T}" : "") + "\n" +
            string.Join("\n", row.LifetimeBuckets.Select((count, bucket) =>
                $"{DurationBuckets.Labels[bucket],8} ms  {count,12:#,0}  {count * 100.0 / row.LifetimeCalls,7:0.000}%"));
    }
}

public sealed class FilterItem : Observable
{
    private string fileName = "";
    private string description = "";
    private string versionText = "";
    private string callsText = "";
    private string averageText = "";
    private string longestText = "";
    private SolidColorBrush longestBrush = HeatBrushes.Stale;
    private string processText = "";

    public string FileName { get => fileName; private set => Set(ref fileName, value); }

    public override string ToString() => FileName;

    public string Description { get => description; private set => Set(ref description, value); }

    public string VersionText { get => versionText; private set => Set(ref versionText, value); }

    public string CallsText { get => callsText; private set => Set(ref callsText, value); }

    public string AverageText { get => averageText; private set => Set(ref averageText, value); }

    public string LongestText { get => longestText; private set => Set(ref longestText, value); }

    public SolidColorBrush LongestBrush { get => longestBrush; private set => Set(ref longestBrush, value); }

    public string ProcessText { get => processText; private set => Set(ref processText, value); }

    public void Update(FilterRow row)
    {
        FileName = row.FileName;
        Description = row.Description;
        VersionText = string.IsNullOrEmpty(row.Version) ? row.FileName : $"{row.FileName} {row.Version}";
        CallsText = row.CallbacksPerSecond >= 0.5 ? $"{row.CallbacksPerSecond:#,0}" : "";
        AverageText = row.CallbacksPerSecond > 0 ? Duration(row.AverageMs) : "";
        LongestText = Duration(row.LongestMs);
        LongestBrush = HeatBrushes.For(Heat.FilterLongestMs, row.LongestMs);
        ProcessText = row.LongestProcess is { Length: > 0 } process ? $"Longest for {process}" : "";
    }

    internal static string Duration(double ms) => ms switch
    {
        < 0.01 => $"{ms * 1000:0.0} µs",
        < 1 => $"{ms * 1000:0} µs",
        _ => $"{ms:0.00} ms",
    };
}

public sealed class FindingItem(Finding finding)
{
    public string Title { get; } = finding.Title;

    public string Detail { get; } = finding.Detail;

    public SolidColorBrush Brush { get; } = HeatBrushes.ForLevel(finding.Level);
}

public sealed class RecordingItem(Core.Recording.RecordingSummary summary)
{
    public Core.Recording.RecordingSummary Summary { get; } = summary;

    public string Title { get; } = $"{summary.Start:MMM d  HH:mm}  ·  {summary.Target ?? "system"}";

    public string Subtitle { get; } =
        $"{summary.Duration:h\\:mm\\:ss}  ·  {(summary.AverageFps is { } fps ? $"{fps:0} frame/Present calls/s  ·  " : "")}{(summary.AverageFps is null ? "no frame data" : $"{summary.HitchesPerMinute:0.0} hitches/min")}" +
        (summary.InvalidRows > 0 ? $"  ·  {summary.InvalidRows} invalid rows skipped" : "") +
        (summary.DiagnosticRows > 0 ? $"  ·  {summary.DiagnosticRows} samples with extra diagnostics (may skew numbers)" : "");

    public override string ToString() => Title;
}

public sealed class ComparisonItem(Core.Recording.ComparisonRow row, bool isHeader = false)
{
    public static ComparisonItem Header(string group) => new(new Core.Recording.ComparisonRow(group, "", "", "", null), true);

    public Windows.UI.Text.FontWeight MetricWeight { get; } = isHeader ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;

    public SolidColorBrush MetricBrush { get; } = isHeader ? HeatBrushes.Accent : HeatBrushes.Neutral;

    public Microsoft.UI.Xaml.Thickness RowPadding { get; } = isHeader ? new Microsoft.UI.Xaml.Thickness(0, 14, 0, 2) : new Microsoft.UI.Xaml.Thickness(12, 3, 0, 3);

    public string Metric { get; } = row.Metric;

    public string Before { get; } = row.Before;

    public string After { get; } = row.After;

    public string Change { get; } = row.Change;

    public SolidColorBrush ChangeBrush { get; } = row.Improved switch
    {
        true => HeatBrushes.ForLevel(0),
        false => HeatBrushes.ForLevel(1),
        null => HeatBrushes.Label,
    };
}
