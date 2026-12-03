using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.ViewModels;

namespace ResponsivenessManager;

/// <summary>Events tab: Windows event log warnings and errors summarized by health area.</summary>
public sealed partial class MainWindow
{
    private const int EventsTab = 8;
    private const string AllEventAreas = "all";
    private const string NoiseEventArea = "noise";

    private readonly ObservableCollection<EventAreaItem> eventAreaItems = [];
    private readonly ObservableCollection<EventSignatureItem> eventSignatureItems = [];
    private readonly Dictionary<EventAreaItem, string> eventAreaKeys = [];
    private SystemEventSummary? appliedEvents;
    private string eventAreaSignature = "";
    private string eventListSignature = "";
    private string selectedEventArea = AllEventAreas;
    private string? selectedEventSignature;
    private bool showEventNoise;
    private bool applyingEvents;
    private int eventDetailVersion;

    private void BuildEvents()
    {
        EventAreaList.ItemsSource = eventAreaItems;
        EventSignatureList.ItemsSource = eventSignatureItems;
        EventDetailText.Text = "Select an event.";
    }

    private void ApplyEvents(MonitorSnapshot snapshot, bool force = false)
    {
        if (snapshot.SystemEvents is not { } summary)
        {
            return;
        }
        if (!force && ReferenceEquals(summary, appliedEvents))
        {
            return;
        }
        appliedEvents = summary;

        var notable = summary.Signatures.Count(signature => signature.Weight != SystemEventWeight.Noise && signature.Severity >= Severity.Notice);
        EventsHeadline.Text = !summary.Available ? "Windows event logs"
            : notable > 0 ? $"{notable} event kind{(notable == 1 ? "" : "s")} worth checking"
            : "No notable entries in collected logs";
        ToolTipService.SetToolTip(EventsHeadline, summary.Headline);
        var boot = summary.Boots.Where(item => !item.Shutdown).MaxBy(item => item.Time);
        var shutdown = summary.Boots.Where(item => item.Shutdown).MaxBy(item => item.Time);
        var unexpected = summary.Events.Count(item => item.Area == SystemEventArea.Power && item.Weight == SystemEventWeight.Critical);
        EventsBootText.Text = summary.Available ? string.Join(" · ", new[]
        {
            boot is null ? null : $"Startup {boot.Milliseconds / 1000.0:0.0} s" + (boot.Degraded ? " (Windows flagged)" : ""),
            shutdown is null ? null : $"Shutdown {shutdown.Milliseconds / 1000.0:0.0} s" + (shutdown.Degraded ? " (Windows flagged)" : ""),
            $"{unexpected:N0} unexpected shutdown entries",
        }.Where(item => item is not null)) : "";
        EventsStatus.Text = !summary.Available
            ? summary.Status ?? "Reading Windows event logs…"
            : $"{summary.Events.Count:N0} collected entries · {summary.WindowDays} days · Updated {summary.BuiltAt:T}";
        ToolTipService.SetToolTip(EventsStatus, "System, Application and Diagnostics-Performance logs.");
        EventsHistoryWarning.Text = summary.Available && summary.Status is { } partial ? $"Partial history: {partial}" : "";
        EventsHistoryWarning.Visibility = EventsHistoryWarning.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

        var attention = summary.Signatures.Count(signature => signature.Severity >= Severity.Warning);
        SetTabBadge(EventsTab, attention, HeatBrushes.ForLevel(Heat.LevelOf(summary.Severity >= Severity.Warning ? summary.Severity : Severity.Warning)));

        ApplyEventAreas(summary);
        ApplyEventSignatures(summary);
    }

    private void ApplyEventAreas(SystemEventSummary summary)
    {
        var rows = new List<(string Key, EventAreaItem Item)>
        {
            (AllEventAreas, new EventAreaItem(null, "All areas", summary.Available ? summary.Headline : summary.Status ?? "Reading…",
                $"{summary.Events.Count - summary.NoiseCount} meaningful · {summary.NoiseCount} noise", summary.Severity)),
        };
        foreach (var area in summary.Areas)
        {
            rows.Add((area.Area.ToString(), new EventAreaItem(area, area.Name, area.Headline,
                $"{area.Count} in {summary.WindowDays} d" + (area.Last24Hours > 0 ? $" · {area.Last24Hours} in 24 h" : "") +
                $" · {area.Signatures.Count} kind{(area.Signatures.Count == 1 ? "" : "s")}", area.Severity,
                summary.Events.Count - summary.NoiseCount)));
        }
        if (showEventNoise && summary.NoiseCount > 0)
        {
            var kinds = summary.Signatures.Count(signature => signature.Weight == SystemEventWeight.Noise);
            rows.Add((NoiseEventArea, new EventAreaItem(null, "Routine noise", "Logged constantly by healthy Windows installs. Shown only for completeness.",
                $"{summary.NoiseCount} in {summary.WindowDays} d · {kinds} kinds", Severity.Good)));
        }

        var signature = string.Join('|', rows.Select(row => $"{row.Key}:{row.Item.Headline}:{row.Item.Counts}:{row.Item.DotBrush.Color}"));
        if (signature == eventAreaSignature)
        {
            return;
        }
        eventAreaSignature = signature;
        applyingEvents = true;
        try
        {
            eventAreaItems.Clear();
            eventAreaKeys.Clear();
            foreach (var (key, item) in rows)
            {
                eventAreaItems.Add(item);
                eventAreaKeys[item] = key;
            }
            if (rows.All(row => row.Key != selectedEventArea))
            {
                selectedEventArea = AllEventAreas;
            }
            EventAreaList.SelectedItem = rows.First(row => row.Key == selectedEventArea).Item;
        }
        finally
        {
            applyingEvents = false;
        }
    }

    private void ApplyEventSignatures(SystemEventSummary summary)
    {
        IEnumerable<SystemEventSignature> source = selectedEventArea switch
        {
            AllEventAreas => summary.Signatures.Where(signature => showEventNoise || signature.Weight != SystemEventWeight.Noise),
            NoiseEventArea => summary.Signatures.Where(signature => signature.Weight == SystemEventWeight.Noise),
            _ => summary.Signatures.Where(signature => signature.Area.ToString() == selectedEventArea &&
                (showEventNoise || signature.Weight != SystemEventWeight.Noise)),
        };
        var matching = source.ToArray();
        var items = matching
            .Take(200)
            .Select(signature => new EventSignatureItem(signature, summary.WindowDays))
            .ToArray();
        EventsListCount.Text = matching.Length > items.Length
            ? $"{items.Length:N0} of {matching.Length:N0} event kinds"
            : $"{items.Length:N0} event kind{(items.Length == 1 ? "" : "s")}";
        EventsListEmpty.Text = summary.Available ? "No events in this area." : "Event history unavailable.";
        EventsListEmpty.Visibility = items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        EventDetailPanel.Visibility = items.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        var listSignature = selectedEventArea + "|" + string.Join('|', items.Select(item =>
            $"{item.Signature.Key}:{item.Signature.Latest.Log}:{item.Signature.Latest.RecordId}:{item.Counts}:{item.DotBrush.Color}"));
        if (listSignature == eventListSignature)
        {
            return;
        }
        eventListSignature = listSignature;
        applyingEvents = true;
        try
        {
            eventSignatureItems.Clear();
            foreach (var item in items)
            {
                eventSignatureItems.Add(item);
            }
            EventSignatureList.SelectedItem = items.FirstOrDefault(item => item.Signature.Key == selectedEventSignature);
        }
        finally
        {
            applyingEvents = false;
        }
        if (EventSignatureList.SelectedItem is not EventSignatureItem)
            selectedEventSignature = null;
        ShowEventDetail(EventSignatureList.SelectedItem as EventSignatureItem);
    }

    private void EventAreaList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (applyingEvents || EventAreaList.SelectedItem is not EventAreaItem item || !eventAreaKeys.TryGetValue(item, out var key))
        {
            return;
        }
        selectedEventArea = key;
        if (appliedEvents is { } summary)
        {
            ApplyEventSignatures(summary);
        }
    }

    private void EventSignatureList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!applyingEvents)
            ShowEventDetail(EventSignatureList.SelectedItem as EventSignatureItem);
    }

    private async void ShowEventDetail(EventSignatureItem? item)
    {
        var version = ++eventDetailVersion;
        if (item is null)
        {
            selectedEventSignature = null;
            ToolTipService.SetToolTip(EventDetailText, null);
            EventDetailText.Text = appliedEvents?.Available == false
                ? appliedEvents.Status ?? "Reading Windows event logs…"
                : eventSignatureItems.Count == 0 ? "No events in this area."
                : "Select an event.";
            return;
        }
        selectedEventSignature = item.Signature.Key;
        var latest = item.Signature.Latest;
        var header = $"{latest.Time:G} · {latest.LevelText} · {latest.Source} · {latest.Log} log (record {latest.RecordId})";
        var context = item.Title;
        ToolTipService.SetToolTip(EventDetailText, item.Advice);
        EventDetailText.Text = $"{context}\n\n{header}\nReading message…";
        var message = await Task.Run(() => SystemEventLogCollector.ReadMessage(latest));
        if (closed || version != eventDetailVersion)
        {
            return;
        }
        var times = item.Signature.Times;
        var recent = string.Join(", ", times.Skip(Math.Max(0, times.Count - 6)).Reverse().Select(time => time.ToString("MMM dd HH:mm:ss", System.Globalization.CultureInfo.CurrentCulture)));
        EventDetailText.Text = $"{context}\n\n{header}\n{message ?? "Windows message unavailable: provider file missing or entry cleared."}" +
            $"\nRecent occurrences: {recent}";
    }

    private void EventsNoise_Click(object sender, RoutedEventArgs e)
    {
        showEventNoise = EventsNoiseToggle.IsChecked == true;
        eventAreaSignature = "";
        eventListSignature = "";
        if (lastSnapshot is { } snapshot)
        {
            ApplyEvents(snapshot, force: true);
        }
    }

    private async void EventsRescan_Click(object sender, RoutedEventArgs e)
    {
        EventsStatus.Text = "Re-reading Windows event logs…";
        await engine.RescanSystemEventsAsync();
    }
}
