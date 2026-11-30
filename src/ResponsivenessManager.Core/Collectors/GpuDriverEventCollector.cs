using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace ResponsivenessManager.Core.Collectors;

public enum GpuDriverEventKind
{
    DriverReset,
    GraphicsException,
    LiveKernelEvent,
    DriverError,
}

public sealed record GpuDriverEvent(
    DateTime Time,
    GpuDriverEventKind Kind,
    string Source,
    int EventId,
    int? Xid,
    string? Code,
    string Text)
{
    public string Describe()
    {
        var description = Kind switch
        {
            GpuDriverEventKind.DriverReset => $"GPU driver reset ({Source} {EventId})",
            GpuDriverEventKind.GraphicsException when Xid is { } xid => $"NVIDIA Xid {xid} ({XidDescription(xid)})",
            GpuDriverEventKind.GraphicsException => $"NVIDIA graphics exception ({Source} {EventId})",
            GpuDriverEventKind.LiveKernelEvent => $"LiveKernelEvent {Code ?? "unknown"} ({KernelDescription(Code)})",
            _ => $"GPU driver error ({Source} {EventId})",
        };
        return $"{Time.ToString("MMM dd HH:mm", CultureInfo.InvariantCulture)} {description}";
    }

    private static string XidDescription(int xid) => xid switch
    {
        13 => "graphics engine exception",
        31 => "GPU memory page fault",
        43 => "GPU stopped processing",
        45 => "preemptive cleanup",
        61 or 62 => "internal micro-controller error",
        79 => "GPU fell off the bus",
        109 => "context switch timeout",
        119 => "GSP timeout",
        120 => "GSP error",
        _ => "graphics exception",
    };

    private static string KernelDescription(string? code) => code?.ToLowerInvariant() switch
    {
        "117" => "TDR",
        "141" => "video engine timeout",
        "1a8" => "display driver timeout",
        "1b8" => "GPU error/hang",
        _ => "kernel hardware error",
    };
}

public sealed record GpuDriverEventSummary(
    bool Available,
    string? Status,
    int WindowDays,
    IReadOnlyList<GpuDriverEvent> Events)
{
    public static GpuDriverEventSummary Unavailable(string status) => new(false, status, GpuDriverEventCollector.WindowDays, []);

    public int Resets => Events.Count(item => item.Kind == GpuDriverEventKind.DriverReset);
    public int Exceptions => Events.Count(item => item.Kind == GpuDriverEventKind.GraphicsException);

    public IEnumerable<GpuDriverEvent> Since(DateTime time) => Events.Where(item => item.Time >= time);

    public string Breakdown()
    {
        if (!Available)
        {
            return Status ?? "GPU driver event logs unavailable.";
        }
        if (Events.Count == 0)
        {
            return $"No GPU driver resets or errors in the last {WindowDays} days.";
        }

        var groups = Events.GroupBy(item => item.Kind).OrderBy(group => group.Key).Select(group =>
            $"{group.Count()} {group.Key switch
            {
                GpuDriverEventKind.DriverReset => group.Count() == 1 ? "GPU driver reset" : "GPU driver resets",
                GpuDriverEventKind.GraphicsException => group.Count() == 1 ? "NVIDIA graphics exception" : "NVIDIA graphics exceptions",
                GpuDriverEventKind.LiveKernelEvent => group.Count() == 1 ? "LiveKernelEvent" : "LiveKernelEvents",
                _ => group.Count() == 1 ? "GPU driver error" : "GPU driver errors",
            }}");
        var xids = Events.Where(item => item.Xid.HasValue).GroupBy(item => item.Xid!.Value)
            .OrderBy(group => group.Key).Select(group => $"{group.Key} ×{group.Count()}");
        var xidText = string.Join(", ", xids);
        var detail = xidText.Length == 0 ? "" : $" (Xid {xidText})";
        return $"{string.Join(" and ", groups)} in the last {WindowDays} days{detail}. Latest: {Events.MaxBy(item => item.Time)!.Describe()}.";
    }
}

public sealed class GpuDriverEventCollector : IDisposable
{
    public const int WindowDays = 30;
    private const int MaximumEvents = 500;
    private static readonly Regex XidPattern = new(@"\bXid\s*(?:\([^)]*\))?\s*:?\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex WhitespacePattern = new(@"\s+", RegexOptions.CultureInvariant);
    private readonly object gate = new();
    private readonly object lifecycleGate = new();
    private readonly List<(string Key, GpuDriverEvent Event)> events = [];
    private EventLogWatcher? watcher;
    private string? status;
    private bool available;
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
            try
            {
                var since = DateTime.UtcNow.AddDays(-WindowDays).ToString("o", CultureInfo.InvariantCulture);
                var queryText = $"""
                    <QueryList><Query Id="0">
                    <Select Path="System">*[System[TimeCreated[@SystemTime&gt;='{since}'] and ((Provider[@Name='nvlddmkm'] and (EventID=13 or EventID=14 or EventID=153 or (Level&gt;=1 and Level&lt;=3))) or (Provider[@Name='Display'] and EventID=4101) or (Provider[@Name='Microsoft-Windows-DxgKrnl'] and Level&gt;=1 and Level&lt;=3))]]</Select>
                    <Select Path="Application">*[System[Provider[@Name='Windows Error Reporting'] and EventID=1001 and TimeCreated[@SystemTime&gt;='{since}']]] and *[EventData[Data[@Name='EventName']='LiveKernelEvent']]</Select>
                    </Query></QueryList>
                    """;
                // Subscribe first; record identities deduplicate events also seen by the backfill.
                watcher = new EventLogWatcher(new EventLogQuery(null, PathType.LogName, queryText));
                watcher.EventRecordWritten += OnEventRecordWritten;
                watcher.Enabled = true;
                var query = new EventLogQuery(null, PathType.LogName, queryText) { ReverseDirection = true };
                using var reader = new EventLogReader(query);
                for (var index = 0; index < MaximumEvents; index++)
                {
                    using var record = reader.ReadEvent();
                    if (record is null)
                    {
                        break;
                    }
                    Add(record);
                }
                lock (gate)
                {
                    available = status is null;
                }
            }
            catch (Exception exception) when (IsLogException(exception))
            {
                SetUnavailable(exception);
                watcher?.Dispose();
                watcher = null;
            }
        }
    }

    public GpuDriverEventSummary Snapshot()
    {
        lock (gate)
        {
            if (!available)
            {
                return GpuDriverEventSummary.Unavailable(status ?? "GPU driver event logs not read yet.");
            }
            var cutoff = DateTime.Now.AddDays(-WindowDays);
            events.RemoveAll(item => item.Event.Time < cutoff);
            return new GpuDriverEventSummary(true, null, WindowDays, events.Select(item => item.Event).ToArray());
        }
    }

    private void OnEventRecordWritten(object? sender, EventRecordWrittenEventArgs args)
    {
        using var record = args.EventRecord;
        if (args.EventException is { } eventException)
        {
            SetUnavailable(eventException);
            return;
        }
        if (record is null)
        {
            return;
        }
        try
        {
            Add(record);
        }
        catch (Exception exception) when (IsLogException(exception))
        {
            SetUnavailable(exception);
        }
    }

    private void Add(EventRecord record)
    {
        var item = Parse(record.ToXml());
        if (item is null)
        {
            return;
        }
        var key = $"{record.LogName}:{record.RecordId}";
        lock (gate)
        {
            if (events.Any(existing => existing.Key == key))
            {
                return;
            }
            events.Add((key, item));
            events.Sort((left, right) => left.Event.Time.CompareTo(right.Event.Time));
            if (events.Count > MaximumEvents)
            {
                events.RemoveRange(0, events.Count - MaximumEvents);
            }
        }
    }

    internal static GpuDriverEvent? Parse(string xml)
    {
        XElement root;
        try
        {
            root = XElement.Parse(xml);
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
        XNamespace ns = root.Name.Namespace;
        var system = root.Element(ns + "System");
        if (system is null || !int.TryParse(system.Element(ns + "EventID")?.Value, out var eventId))
        {
            return null;
        }
        var source = system.Element(ns + "Provider")?.Attribute("Name")?.Value ?? "";
        var dataElements = root.Element(ns + "EventData")?.Elements(ns + "Data").ToArray() ?? [];
        var data = dataElements.Where(element => element.Attribute("Name") is not null)
            .GroupBy(element => element.Attribute("Name")!.Value, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Value.Trim(), StringComparer.OrdinalIgnoreCase);
        var text = string.Join(" ", dataElements.Select(element => element.Value));
        var xidMatch = XidPattern.Match(text);
        int? xid = int.TryParse(data.GetValueOrDefault("Xid"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var namedXid)
            ? namedXid
            : xidMatch.Success && int.TryParse(xidMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var textXid) ? textXid : null;
        string? code = null;
        GpuDriverEventKind kind;
        var warningOrError = int.TryParse(system.Element(ns + "Level")?.Value, out var level) && level is >= 1 and <= 3;
        if (source.Equals("nvlddmkm", StringComparison.OrdinalIgnoreCase) && (eventId is 13 or 14 or 153 || warningOrError))
        {
            kind = eventId == 153 ? GpuDriverEventKind.DriverReset
                : eventId == 13 || xid.HasValue || text.Contains("Graphics Exception", StringComparison.OrdinalIgnoreCase)
                    ? GpuDriverEventKind.GraphicsException : GpuDriverEventKind.DriverError;
        }
        else if (source.Equals("Display", StringComparison.OrdinalIgnoreCase) && eventId == 4101)
        {
            kind = GpuDriverEventKind.DriverReset;
            xid = null;
        }
        else if (source.Equals("Windows Error Reporting", StringComparison.OrdinalIgnoreCase) && eventId == 1001
            && string.Equals(data.GetValueOrDefault("EventName"), "LiveKernelEvent", StringComparison.OrdinalIgnoreCase))
        {
            kind = GpuDriverEventKind.LiveKernelEvent;
            code = data.GetValueOrDefault("P1");
            code = string.IsNullOrWhiteSpace(code) ? null : code.ToLowerInvariant();
            if (code?.StartsWith("0x", StringComparison.Ordinal) == true)
            {
                code = code[2..];
            }
            xid = null;
        }
        else if (source.Equals("Microsoft-Windows-DxgKrnl", StringComparison.OrdinalIgnoreCase) && warningOrError)
        {
            kind = GpuDriverEventKind.DriverError;
            xid = null;
        }
        else
        {
            return null;
        }
        var created = system.Element(ns + "TimeCreated")?.Attribute("SystemTime")?.Value;
        var time = DateTime.TryParse(created, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var utc)
            ? utc.ToLocalTime() : DateTime.Now;
        text = WhitespacePattern.Replace(text, " ").Trim();
        if (text.Length == 0)
        {
            text = $"{source} event {eventId}";
        }
        if (text.Length > 200)
        {
            text = text[..197] + "...";
        }
        return new GpuDriverEvent(time, kind, source, eventId, xid, code, text);
    }

    private static bool IsLogException(Exception exception) => exception is EventLogException or UnauthorizedAccessException or InvalidOperationException;

    private void SetUnavailable(Exception exception)
    {
        Trace.WriteLine($"GPU driver event logs unavailable: {exception.Message}");
        lock (gate)
        {
            available = false;
            status = $"GPU driver event logs unavailable: {exception.Message}";
        }
    }

    public void Dispose()
    {
        lock (lifecycleGate)
        {
            disposed = true;
            if (watcher is not null)
            {
                watcher.EventRecordWritten -= OnEventRecordWritten;
                watcher.Dispose();
                watcher = null;
            }
        }
    }
}
