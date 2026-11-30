using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace ResponsivenessManager.Core.Collectors;

public enum SystemEventArea
{
    Storage,
    FileSystem,
    Power,
    Hardware,
    Graphics,
    Drivers,
    Applications,
    Services,
    Memory,
    Network,
    StartupShutdown,
    Updates,
    Other,
}

/// <summary>How much an entry matters: noise is routine chatter Windows logs on healthy machines.</summary>
public enum SystemEventWeight
{
    Noise,
    Minor,
    Significant,
    Critical,
}

public sealed record SystemLogEvent(
    DateTime Time,
    string Log,
    long RecordId,
    string Provider,
    int EventId,
    int Level,
    SystemEventArea Area,
    SystemEventWeight Weight,
    bool Responsiveness,
    string Meaning,
    string Advice,
    string? Subject,
    string? Detail)
{
    public string SignatureKey => Subject is null ? $"{Provider}|{EventId}" : $"{Provider}|{EventId}|{Subject}";

    public string Title => Subject is null ? Meaning : $"{Meaning}: {Subject}";

    public string Source => $"{Provider} {EventId}";

    public string LevelText => Level switch { 1 => "Critical", 2 => "Error", 3 => "Warning", _ => "Information" };
}

public sealed record SystemEventSignature(
    string Key,
    SystemLogEvent Latest,
    int Count,
    int Last24Hours,
    DateTime First,
    int WorstLevel,
    Severity Severity,
    IReadOnlyList<DateTime> Times)
{
    public SystemEventArea Area => Latest.Area;
    public SystemEventWeight Weight => Latest.Weight;
    public string Title => Latest.Title;
    public DateTime Last => Latest.Time;

    public string CountText(int windowDays) =>
        $"{Count}× in {windowDays} d" + (Last24Hours > 0 ? $", {Last24Hours} in the last 24 h" : "") + $", last {SystemEventSummary.Ago(Last, DateTime.Now)}";
}

public sealed record SystemEventAreaHealth(
    SystemEventArea Area,
    Severity Severity,
    string Headline,
    int Count,
    int Last24Hours,
    IReadOnlyList<SystemEventSignature> Signatures)
{
    public string Name => SystemEventSummary.AreaName(Area);
}

public sealed record SystemBootRecord(DateTime Time, bool Shutdown, long Milliseconds, long? MainPathMilliseconds, bool Degraded);

public sealed record SystemEventSummary(
    bool Available,
    string? Status,
    int WindowDays,
    IReadOnlyList<SystemLogEvent> Events,
    IReadOnlyList<SystemBootRecord> Boots,
    DateTime BuiltAt)
{
    private IReadOnlyList<SystemEventSignature>? signatures;
    private IReadOnlyList<SystemEventAreaHealth>? areas;

    public static SystemEventSummary Unavailable(string status) => new(false, status, SystemEventLogCollector.WindowDays, [], [], DateTime.Now);

    /// <summary>Every distinct signature, worst first then most recent.</summary>
    public IReadOnlyList<SystemEventSignature> Signatures => signatures ??= BuildSignatures();

    public IReadOnlyList<SystemEventAreaHealth> Areas => areas ??= BuildAreas();

    public Severity Severity => Signatures.Count == 0 ? Severity.Good : Signatures.Max(signature => signature.Severity);

    public int NoiseCount => Events.Count(item => item.Weight == SystemEventWeight.Noise);

    /// <summary>Events in [start, end]; <see cref="Events"/> is kept in time order.</summary>
    public IEnumerable<SystemLogEvent> Between(DateTime start, DateTime end)
    {
        var low = 0;
        var high = Events.Count - 1;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (Events[middle].Time < start) low = middle + 1;
            else high = middle - 1;
        }
        for (var index = low; index < Events.Count && Events[index].Time <= end; index++)
        {
            yield return Events[index];
        }
    }

    public string Headline
    {
        get
        {
            if (!Available)
            {
                return Status ?? "Windows event logs not read yet.";
            }
            var meaningful = Signatures.Where(signature => signature.Weight != SystemEventWeight.Noise).ToArray();
            var noise = NoiseCount;
            var noiseText = noise == 0 ? "" : $" {noise} routine entries were set aside as noise.";
            if (meaningful.Length == 0)
            {
                return $"No notable entries in collected logs from the last {WindowDays} days.{noiseText}";
            }
            var notable = meaningful.Where(signature => signature.Severity >= Severity.Notice).Take(3).ToArray();
            if (notable.Length == 0)
            {
                return $"Collected logs: {meaningful.Sum(signature => signature.Count)} minor entries across {meaningful.Length} kinds in {WindowDays} days.{noiseText}";
            }
            return "Worth a look: " + string.Join("; ", notable.Select(signature =>
                $"{signature.Title} ({signature.Count}×{(signature.Last24Hours > 0 ? $", {signature.Last24Hours} in 24 h" : "")})")) + "." + noiseText;
        }
    }

    public string BootText()
    {
        var boots = Boots.Where(boot => !boot.Shutdown).OrderBy(boot => boot.Time).ToArray();
        var shutdowns = Boots.Where(boot => boot.Shutdown).OrderBy(boot => boot.Time).ToArray();
        var unexpected = Events.Count(item => item.Area == SystemEventArea.Power && item.Weight == SystemEventWeight.Critical);
        var parts = new List<string>();
        if (boots.Length > 0)
        {
            var last = boots[^1];
            parts.Add($"Last startup took {last.Milliseconds / 1000.0:0.0} s" +
                (last.MainPathMilliseconds is { } main ? $" (desktop ready after {main / 1000.0:0.0} s)" : "") +
                (last.Degraded ? ", which Windows flagged as slower than usual" : "") +
                (boots.Length > 1 ? $"; {boots.Length} startups on record averaging {boots.Average(boot => boot.Milliseconds) / 1000.0:0.0} s" : ""));
        }
        if (shutdowns.Length > 0)
        {
            var last = shutdowns[^1];
            parts.Add($"last shutdown took {last.Milliseconds / 1000.0:0.0} s" + (last.Degraded ? " (flagged slower than usual)" : ""));
        }
        parts.Add(unexpected == 0 ? "no unexpected-shutdown entries in collected logs"
            : $"{unexpected} unexpected-shutdown entr{(unexpected == 1 ? "y" : "ies")} in collected logs");
        return string.Join("; ", parts) + ".";
    }

    public static string AreaName(SystemEventArea area) => area switch
    {
        SystemEventArea.Storage => "Storage and disks",
        SystemEventArea.FileSystem => "File system",
        SystemEventArea.Power => "Crashes and power",
        SystemEventArea.Hardware => "Hardware errors",
        SystemEventArea.Graphics => "Graphics",
        SystemEventArea.Drivers => "Drivers and devices",
        SystemEventArea.Applications => "App crashes and hangs",
        SystemEventArea.Services => "Services",
        SystemEventArea.Memory => "Memory and resources",
        SystemEventArea.Network => "Network",
        SystemEventArea.StartupShutdown => "Startup and shutdown",
        SystemEventArea.Updates => "Updates and maintenance",
        _ => "Other",
    };

    public static string Ago(DateTime time, DateTime now)
    {
        var elapsed = now - time;
        return elapsed.TotalMinutes < 1 ? "just now"
            : elapsed.TotalHours < 1 ? $"{elapsed.TotalMinutes:0} min ago"
            : elapsed.TotalDays < 1 ? $"{elapsed.TotalHours:0} h ago"
            : $"{elapsed.TotalDays:0} d ago";
    }

    internal static Severity SeverityOf(SystemEventWeight weight, bool responsiveness, int last24Hours) => weight switch
    {
        SystemEventWeight.Critical => last24Hours > 0 ? Severity.Problem : Severity.Warning,
        SystemEventWeight.Significant when responsiveness => last24Hours > 0 ? Severity.Warning : Severity.Notice,
        SystemEventWeight.Significant => Severity.Notice,
        _ => Severity.Good,
    };

    private IReadOnlyList<SystemEventSignature> BuildSignatures()
    {
        var dayAgo = BuiltAt.AddDays(-1);
        return Events.GroupBy(item => item.SignatureKey, StringComparer.OrdinalIgnoreCase).Select(group =>
        {
            var ordered = group.OrderBy(item => item.Time).ToArray();
            var last24 = ordered.Count(item => item.Time >= dayAgo);
            var latest = ordered[^1];
            return new SystemEventSignature(group.Key, latest, ordered.Length, last24, ordered[0].Time,
                ordered.Min(item => item.Level is >= 1 and <= 3 ? item.Level : 4),
                SeverityOf(latest.Weight, latest.Responsiveness, last24), ordered.Select(item => item.Time).ToArray());
        })
        .OrderByDescending(signature => signature.Severity)
        .ThenByDescending(signature => signature.Weight)
        .ThenByDescending(signature => signature.Last)
        .ToArray();
    }

    private IReadOnlyList<SystemEventAreaHealth> BuildAreas() => Signatures
        .Where(signature => signature.Weight != SystemEventWeight.Noise)
        .GroupBy(signature => signature.Area)
        .Select(group =>
        {
            var list = group.ToArray();
            var worst = list[0];
            var count = list.Sum(signature => signature.Count);
            var headline = worst.Severity >= Severity.Notice
                ? $"{worst.Title} ({worst.Count}×, last {Ago(worst.Last, BuiltAt)})"
                : $"{count} minor entr{(count == 1 ? "y" : "ies")}; latest {worst.Title}";
            return new SystemEventAreaHealth(group.Key, list.Max(signature => signature.Severity), headline, count,
                list.Sum(signature => signature.Last24Hours), list);
        })
        .OrderByDescending(area => area.Severity)
        .ThenByDescending(area => area.Last24Hours)
        .ThenByDescending(area => area.Count)
        .ToArray();
}

/// <summary>
/// Reads warnings and errors from the System and Application logs plus the Diagnostics-Performance channel,
/// classifies each into a plain-language health area, and keeps a rolling window for correlation with slowdowns.
/// </summary>
public sealed class SystemEventLogCollector : IDisposable
{
    public const int WindowDays = 7;
    internal const string DiagnosticsLog = "Microsoft-Windows-Diagnostics-Performance/Operational";
    private const int MaximumEvents = 20000;
    private static readonly TimeSpan RebuildInterval = TimeSpan.FromMinutes(1);
    private static readonly Regex WhitespacePattern = new(@"\s+", RegexOptions.CultureInvariant);
    private static readonly string[] Logs = ["System", "Application", DiagnosticsLog];
    // Windows Server has no Diagnostics-Performance channel; subscribing to it breaks live updates for every log.
    private static readonly Lazy<string[]> presentLogs = new(() => Logs.Where(log => log != DiagnosticsLog || ChannelExists(log)).ToArray());
    private static string[] PresentLogs => presentLogs.Value;

    private static bool ChannelExists(string log)
    {
        try
        {
            using var configuration = new EventLogConfiguration(log);
            return true;
        }
        catch (EventLogNotFoundException)
        {
            return false;
        }
        catch (Exception exception) when (IsLogException(exception))
        {
            return true;
        }
    }
    private readonly object gate = new();
    private readonly object lifecycleGate = new();
    private readonly List<SystemLogEvent> events = [];
    private readonly List<SystemBootRecord> boots = [];
    private readonly HashSet<string> keys = new(StringComparer.Ordinal);
    private readonly List<EventLogWatcher> watchers = [];
    private readonly List<string> failures = [];
    private readonly List<string> watcherFailures = [];
    private readonly List<string> historyLimits = [];
    private DateTime? lastDiscardedEvent;
    private SystemEventSummary cached = SystemEventSummary.Unavailable("Reading Windows event logs…");
    private bool dirty;
    private bool loaded;
    private bool started;
    private bool disposed;

    public void Start()
    {
        lock (lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (started)
            {
                return;
            }
            started = true;
            foreach (var log in PresentLogs)
            {
                try
                {
                    var watcher = new EventLogWatcher(new EventLogQuery(log, PathType.LogName, QueryFor(log, null)));
                    watcher.EventRecordWritten += OnEventRecordWritten;
                    watcher.Enabled = true;
                    watchers.Add(watcher);
                }
                catch (Exception exception) when (IsLogException(exception))
                {
                    RecordFailure(log, exception);
                }
            }
        }
        _ = Task.Run(Backfill);
    }

    /// <summary>Re-reads the logs from scratch; used by the Events view's Rescan.</summary>
    public Task RescanAsync() => Task.Run(Backfill);

    public SystemEventSummary Snapshot()
    {
        lock (gate)
        {
            if (!loaded)
            {
                return cached;
            }
            var now = DateTime.Now;
            if (!dirty && now - cached.BuiltAt < RebuildInterval)
            {
                return cached;
            }
            var cutoff = now.AddDays(-WindowDays);
            var expired = events.FindIndex(item => item.Time >= cutoff);
            if (expired < 0)
            {
                expired = events.Count;
            }
            if (expired > 0)
            {
                foreach (var item in events.Take(expired))
                {
                    keys.Remove(KeyOf(item.Log, item.RecordId));
                }
                events.RemoveRange(0, expired);
            }
            boots.RemoveAll(boot => boot.Time < cutoff.AddDays(-23));
            if (lastDiscardedEvent < cutoff)
            {
                lastDiscardedEvent = null;
            }
            var problems = failures.Concat(watcherFailures).Concat(historyLimits)
                .Concat(lastDiscardedEvent is not null ? ["Event history limited in memory"] : []).ToArray();
            var status = problems.Length == 0 ? null : string.Join("; ", problems);
            cached = new SystemEventSummary(failures.Count < PresentLogs.Length, status, WindowDays, events.ToArray(), boots.ToArray(), now);
            dirty = false;
            return cached;
        }
    }

    /// <summary>Formats the full Windows message for one event; slow, so call off the UI thread and only on demand.</summary>
    public static string? ReadMessage(SystemLogEvent item)
    {
        try
        {
            var query = new EventLogQuery(item.Log, PathType.LogName, $"*[System[EventRecordID={item.RecordId}]]");
            using var reader = new EventLogReader(query);
            using var record = reader.ReadEvent();
            var text = record?.FormatDescription();
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }
            text = WhitespacePattern.Replace(text, " ").Trim();
            return text.Length > 900 ? text[..897] + "..." : text;
        }
        catch (Exception exception) when (IsLogException(exception))
        {
            return null;
        }
    }

    private static string QueryFor(string log, DateTime? since)
    {
        var time = since is { } value ? $" and TimeCreated[@SystemTime>='{value.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture)}']" : "";
        // Diagnostics-Performance is tiny and its boot/shutdown timings are informational, so read every level there.
        return log == DiagnosticsLog
            ? $"*[System[(EventID>=100 and EventID<=599){time}]]"
            : $"*[System[(Level=1 or Level=2 or Level=3){time}]]";
    }

    private void Backfill()
    {
        var since = DateTime.Now.AddDays(-WindowDays);
        var read = new List<(string Key, SystemLogEvent? Event, SystemBootRecord? Boot)>();
        var readFailures = new List<string>();
        var readLimits = new List<string>();
        foreach (var log in PresentLogs)
        {
            try
            {
                var bootSince = log == DiagnosticsLog ? since.AddDays(-23) : since;
                using var reader = new EventLogReader(new EventLogQuery(log, PathType.LogName, QueryFor(log, bootSince)) { ReverseDirection = true });
                var index = 0;
                for (; index < MaximumEvents; index++)
                {
                    using var record = reader.ReadEvent();
                    if (record is null)
                    {
                        break;
                    }
                    var (item, boot) = Read(record, log);
                    if (item is not null && item.Time < since)
                    {
                        item = null;
                    }
                    if (item is not null || boot is not null)
                    {
                        read.Add((KeyOf(log, record.RecordId ?? 0), item, boot));
                    }
                }
                if (index == MaximumEvents)
                {
                    using var extra = reader.ReadEvent();
                    if (extra is not null) readLimits.Add($"{log}: history read limit reached");
                }
            }
            catch (Exception exception) when (IsLogException(exception))
            {
                readFailures.Add($"{log}: {exception.Message}");
                Trace.WriteLine($"Event log {log} unavailable: {exception.Message}");
            }
        }

        lock (gate)
        {
            if (disposed)
            {
                return;
            }
            failures.Clear();
            failures.AddRange(readFailures);
            historyLimits.Clear();
            historyLimits.AddRange(readLimits);
            if (readFailures.Count == 0 && readLimits.Count == 0) lastDiscardedEvent = null;
            foreach (var (key, item, boot) in read)
            {
                if (!keys.Add(key))
                {
                    continue;
                }
                if (item is not null)
                {
                    events.Add(item);
                }
                if (boot is not null)
                {
                    boots.Add(boot);
                }
            }
            events.Sort((left, right) => left.Time.CompareTo(right.Time));
            boots.Sort((left, right) => left.Time.CompareTo(right.Time));
            Trim();
            loaded = true;
            dirty = true;
        }
    }

    private void OnEventRecordWritten(object? sender, EventRecordWrittenEventArgs args)
    {
        using var record = args.EventRecord;
        if (args.EventException is { } eventException)
        {
            RecordFailure("Event log", eventException);
            return;
        }
        if (record is null)
        {
            return;
        }
        var log = "Event log";
        try
        {
            log = record.LogName ?? "Event log";
            var (item, boot) = Read(record, log);
            if (item is null && boot is null)
            {
                return;
            }
            lock (gate)
            {
                if (!keys.Add(KeyOf(log, record.RecordId ?? 0)))
                {
                    return;
                }
                if (item is not null)
                {
                    var index = events.Count;
                    while (index > 0 && events[index - 1].Time > item.Time)
                    {
                        index--;
                    }
                    events.Insert(index, item);
                    Trim();
                }
                if (boot is not null)
                {
                    boots.Add(boot);
                }
                dirty = true;
            }
        }
        catch (Exception exception) when (IsLogException(exception))
        {
            RecordFailure(log, exception);
        }
    }

    private void Trim()
    {
        if (events.Count > MaximumEvents)
        {
            var discarded = events[events.Count - MaximumEvents - 1].Time;
            if (lastDiscardedEvent is null || discarded > lastDiscardedEvent) lastDiscardedEvent = discarded;
            foreach (var item in events.Take(events.Count - MaximumEvents))
            {
                keys.Remove(KeyOf(item.Log, item.RecordId));
            }
            events.RemoveRange(0, events.Count - MaximumEvents);
        }
    }

    private static (SystemLogEvent? Event, SystemBootRecord? Boot) Read(EventRecord record, string log)
    {
        if (log == DiagnosticsLog)
        {
            // Named fields matter here and the channel is small, so the XML cost is negligible.
            return ParseWithBoot(record.ToXml());
        }
        var values = record.Properties.Select(property => Convert.ToString(property.Value, CultureInfo.InvariantCulture) ?? "").ToArray();
        var time = record.TimeCreated ?? DateTime.Now;
        var item = SystemEventCatalog.Classify(log, record.ProviderName ?? "", record.Id, record.Level ?? 4, time, record.RecordId ?? 0,
            new SystemEventFields(values, null));
        return (item, null);
    }

    internal static SystemLogEvent? Parse(string xml) => ParseWithBoot(xml).Event;

    internal static (SystemLogEvent? Event, SystemBootRecord? Boot) ParseWithBoot(string xml)
    {
        XElement root;
        try
        {
            root = XElement.Parse(xml);
        }
        catch (System.Xml.XmlException)
        {
            return (null, null);
        }
        XNamespace ns = root.Name.Namespace;
        var system = root.Element(ns + "System");
        if (system is null || !int.TryParse(system.Element(ns + "EventID")?.Value, out var eventId))
        {
            return (null, null);
        }
        var provider = system.Element(ns + "Provider")?.Attribute("Name")?.Value ?? "";
        var log = system.Element(ns + "Channel")?.Value ?? "";
        var level = int.TryParse(system.Element(ns + "Level")?.Value, out var parsedLevel) ? parsedLevel : 4;
        var recordId = long.TryParse(system.Element(ns + "EventRecordID")?.Value, out var parsedRecord) ? parsedRecord : 0;
        var created = system.Element(ns + "TimeCreated")?.Attribute("SystemTime")?.Value;
        var time = DateTime.TryParse(created, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var utc)
            ? utc.ToLocalTime() : DateTime.Now;
        var dataElements = root.Element(ns + "EventData")?.Elements(ns + "Data").ToArray() ?? [];
        var named = dataElements.Where(element => element.Attribute("Name") is not null)
            .GroupBy(element => element.Attribute("Name")!.Value, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Value.Trim(), StringComparer.OrdinalIgnoreCase);
        var fields = new SystemEventFields(dataElements.Select(element => element.Value.Trim()).ToArray(), named);
        var item = SystemEventCatalog.Classify(log, provider, eventId, level, time, recordId, fields);
        SystemBootRecord? boot = null;
        if (provider.Equals("Microsoft-Windows-Diagnostics-Performance", StringComparison.OrdinalIgnoreCase) && eventId is 100 or 200)
        {
            var shutdown = eventId == 200;
            if (long.TryParse(fields.Named(shutdown ? "ShutdownTime" : "BootTime"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var milliseconds))
            {
                long? main = long.TryParse(fields.Named("MainPathBootTime"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var mainPath) ? mainPath : null;
                var degraded = string.Equals(fields.Named(shutdown ? "ShutdownIsDegradation" : "BootIsDegradation"), "true", StringComparison.OrdinalIgnoreCase);
                boot = new SystemBootRecord(time, shutdown, milliseconds, main, degraded);
            }
        }
        return (item, boot);
    }

    private static string KeyOf(string log, long recordId) => $"{log}:{recordId}";

    private static bool IsLogException(Exception exception) => exception is EventLogException or UnauthorizedAccessException or InvalidOperationException;

    private void RecordFailure(string log, Exception exception)
    {
        Trace.WriteLine($"Event log {log} unavailable: {exception.Message}");
        lock (gate)
        {
            var failure = $"{log} (live updates): {exception.Message}";
            if (!watcherFailures.Contains(failure))
            {
                watcherFailures.Add(failure);
                dirty = true;
            }
        }
    }

    public void Dispose()
    {
        lock (lifecycleGate)
        {
            lock (gate)
            {
                disposed = true;
            }
            foreach (var watcher in watchers)
            {
                watcher.EventRecordWritten -= OnEventRecordWritten;
                watcher.Dispose();
            }
            watchers.Clear();
        }
    }
}
