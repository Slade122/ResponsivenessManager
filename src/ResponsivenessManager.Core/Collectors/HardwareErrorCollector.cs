using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Xml.Linq;

namespace ResponsivenessManager.Core.Collectors;

public enum HardwareErrorKind
{
    CorrectedMachineCheck,
    CorrectedMemory,
    CorrectedPcie,
    Fatal,
    Other,
}

public sealed record HardwareErrorEvent(
    DateTime Time,
    int EventId,
    HardwareErrorKind Kind,
    string Source,
    string? ErrorType,
    int? ApicId,
    int? McaBank,
    ulong? MciStatus)
{
    public bool Corrected => Kind is not HardwareErrorKind.Fatal && !Uncorrected;

    /// <summary>MCi_STATUS bit 61 (UC): the error was not corrected by hardware.</summary>
    public bool Uncorrected => MciStatus is { } status && (status & (1UL << 61)) != 0;

    /// <summary>MCi_STATUS bit 57 (PCC): processor context was corrupted.</summary>
    public bool ContextCorrupt => MciStatus is { } status && (status & (1UL << 57)) != 0;

    public string Describe()
    {
        var where = Kind switch
        {
            HardwareErrorKind.CorrectedMachineCheck or HardwareErrorKind.Fatal when McaBank is { } bank
                => $" (bank {bank}{(ApicId is { } apic ? $", APIC {apic}" : "")})",
            _ => "",
        };
        var label = Kind switch
        {
            HardwareErrorKind.CorrectedMachineCheck => "corrected CPU machine check",
            HardwareErrorKind.CorrectedMemory => "corrected memory error",
            HardwareErrorKind.CorrectedPcie => "corrected PCIe error",
            HardwareErrorKind.Fatal => "fatal hardware error",
            _ => "hardware error",
        };
        var type = string.IsNullOrWhiteSpace(ErrorType) ? "" : $" [{ErrorType}]";
        return $"{Time:g} {label}{where}{type} from {Source}";
    }
}

public sealed record HardwareErrorSummary(
    bool Available,
    string? Status,
    int WindowDays,
    IReadOnlyList<HardwareErrorEvent> Events)
{
    public static HardwareErrorSummary Unavailable(string status) => new(false, status, HardwareErrorCollector.WindowDays, []);

    public int Fatal => Events.Count(error => error.Kind == HardwareErrorKind.Fatal || error.Uncorrected);
    public int Corrected => Events.Count - Fatal;

    public IEnumerable<HardwareErrorEvent> Since(DateTime time) => Events.Where(error => error.Time >= time);

    public string Breakdown()
    {
        if (!Available)
        {
            return Status ?? "WHEA hardware event logs unavailable.";
        }
        if (Events.Count == 0)
        {
            return $"No WHEA hardware errors in the last {WindowDays} days.";
        }

        var groups = Events.GroupBy(error => error.Kind)
            .OrderByDescending(group => group.Count())
            .Select(group => $"{group.Count()} {group.Key switch
            {
                HardwareErrorKind.CorrectedMachineCheck => "CPU machine check",
                HardwareErrorKind.CorrectedMemory => "memory",
                HardwareErrorKind.CorrectedPcie => "PCIe",
                HardwareErrorKind.Fatal => "fatal",
                _ => "other",
            }}");
        return $"{Events.Count} WHEA hardware error(s) in the last {WindowDays} days: {string.Join(", ", groups)}. Latest: {Events[^1].Describe()}.";
    }
}

/// <summary>
/// Reads WHEA-Logger hardware error events from the System log and watches for new ones.
/// Direct MCA bank reads are virtualized under Hyper-V/VBS, so WHEA is the authoritative source.
/// </summary>
public sealed class HardwareErrorCollector : IDisposable
{
    public const int WindowDays = 30;
    public const string Provider = "Microsoft-Windows-WHEA-Logger";
    private const int MaximumEvents = 500;

    private readonly object gate = new();
    private readonly List<HardwareErrorEvent> events = [];
    private EventLogWatcher? watcher;
    private string? status;
    private bool available;

    public void Start()
    {
        if (watcher is not null) return;
        lock (gate) status = null;
        try
        {
            var since = DateTime.UtcNow.AddDays(-WindowDays).ToString("o", CultureInfo.InvariantCulture);
            var query = new EventLogQuery("System", PathType.LogName,
                $"*[System[Provider[@Name='{Provider}'] and TimeCreated[@SystemTime>='{since}']]]");
            using (var reader = new EventLogReader(query))
            {
                for (var record = reader.ReadEvent(); record is not null; record = reader.ReadEvent())
                {
                    using (record)
                    {
                        Add(Parse(record.ToXml()));
                    }
                }
            }

            var live = new EventLogQuery("System", PathType.LogName, $"*[System[Provider[@Name='{Provider}']]]");
            watcher = new EventLogWatcher(live);
            watcher.EventRecordWritten += OnEventRecordWritten;
            watcher.Enabled = true;
            lock (gate)
            {
                available = status is null;
            }
        }
        catch (Exception exception) when (exception is EventLogException or UnauthorizedAccessException or InvalidOperationException)
        {
            SetUnavailable(exception);
            watcher?.Dispose();
            watcher = null;
        }
    }

    private void OnEventRecordWritten(object? sender, EventRecordWrittenEventArgs args)
    {
        using var record = args.EventRecord;
        if (args.EventException is { } exception)
        {
            SetUnavailable(exception);
            return;
        }
        try
        {
            if (record is not null) Add(Parse(record.ToXml()));
        }
        catch (Exception error) when (error is EventLogException or UnauthorizedAccessException or InvalidOperationException)
        {
            SetUnavailable(error);
        }
    }

    internal void SetUnavailable(Exception exception)
    {
        Trace.WriteLine($"WHEA event log unavailable: {exception.Message}");
        lock (gate)
        {
            available = false;
            status = $"WHEA event log unavailable: {exception.Message}";
        }
    }

    public HardwareErrorSummary Snapshot()
    {
        lock (gate)
        {
            if (!available)
            {
                return HardwareErrorSummary.Unavailable(status ?? "WHEA event log not read yet.");
            }

            var cutoff = DateTime.Now.AddDays(-WindowDays);
            events.RemoveAll(error => error.Time < cutoff);
            return new HardwareErrorSummary(true, null, WindowDays, events.ToArray());
        }
    }

    private void Add(HardwareErrorEvent? error)
    {
        if (error is null)
        {
            return;
        }

        lock (gate)
        {
            events.Add(error);
            events.Sort((left, right) => left.Time.CompareTo(right.Time));
            if (events.Count > MaximumEvents)
            {
                events.RemoveRange(0, events.Count - MaximumEvents);
            }
        }
    }

    internal static HardwareErrorEvent? Parse(string xml)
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
        if (system is null || !int.TryParse(system.Element(ns + "EventID")?.Value, out var id))
        {
            return null;
        }

        var created = system.Element(ns + "TimeCreated")?.Attribute("SystemTime")?.Value;
        var time = DateTime.TryParse(created, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var utc)
            ? utc.ToLocalTime()
            : DateTime.Now;
        var data = root.Element(ns + "EventData")?.Elements(ns + "Data")
            .Where(element => element.Attribute("Name") is not null)
            .GroupBy(element => element.Attribute("Name")!.Value, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Value, StringComparer.OrdinalIgnoreCase)
            ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var kind = id switch
        {
            17 => HardwareErrorKind.CorrectedPcie,
            18 => HardwareErrorKind.Fatal,
            19 => HardwareErrorKind.CorrectedMachineCheck,
            47 => HardwareErrorKind.CorrectedMemory,
            _ => HardwareErrorKind.Other,
        };
        if (kind == HardwareErrorKind.Other && !data.ContainsKey("ErrorSource"))
        {
            // Informational WHEA-Logger events (e.g. initialization) are not errors.
            return null;
        }

        return new HardwareErrorEvent(
            time,
            id,
            kind,
            SourceName(data.GetValueOrDefault("ErrorSource")),
            data.GetValueOrDefault("ErrorType"),
            ParseInteger(data.GetValueOrDefault("ApicId")) is { } apic ? (int)apic : null,
            ParseInteger(data.GetValueOrDefault("MCABank")) is { } bank ? (int)bank : null,
            ParseInteger(data.GetValueOrDefault("MciStat")));
    }

    private static ulong? ParseInteger(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        value = value.Trim();
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return ulong.TryParse(value.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex) ? hex : null;
        }

        return ulong.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : null;
    }

    // WHEA_ERROR_SOURCE_TYPE values as rendered in WHEA-Logger event data.
    private static string SourceName(string? value) => ParseInteger(value) switch
    {
        0 => "Machine Check Exception",
        1 => "Corrected Machine Check",
        2 => "Corrected Platform Error",
        3 => "NMI",
        4 => "PCI Express",
        5 => "Generic",
        6 => "IA-64 INIT",
        7 => "BOOT",
        8 => "SCI Generic",
        9 => "IA-64 Corrected Platform",
        10 => "CMC Polling",
        11 => "CPE Polling",
        12 => "Device Driver",
        13 => "SEA",
        14 => "SEI",
        _ => string.IsNullOrWhiteSpace(value) ? "unknown source" : value!,
    };

    public void Dispose()
    {
        if (watcher is not null)
        {
            watcher.Enabled = false;
            watcher.Dispose();
            watcher = null;
        }
    }
}
