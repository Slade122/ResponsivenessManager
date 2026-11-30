using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace ResponsivenessManager.Core.Startup;

public static class StartupBootReader
{
    private const string DiagnosticsLog = "Microsoft-Windows-Diagnostics-Performance/Operational";
    private const string DiagnosticsProvider = "Microsoft-Windows-Diagnostics-Performance";
    private static readonly XNamespace EventNamespace = "http://schemas.microsoft.com/win/2004/08/events/event";

    public static StartupBootSnapshot Read()
    {
        var warnings = new List<string>();
        var boots = new List<StartupBootRecord>();
        var diagnostics = new List<StartupBootDiagnostic>();
        var transitions = new List<(DateTime Time, string Kind)>();
        ReadLog(DiagnosticsLog, $"*[System[Provider[@Name='{DiagnosticsProvider}'] and EventID=100]]",
            xml => { if (Parse(xml) is { } boot) boots.Add(boot); }, warnings);
        ReadLog(DiagnosticsLog,
            $"*[System[Provider[@Name='{DiagnosticsProvider}'] and (EventID=101 or EventID=102 or EventID=103 or EventID=110)]]",
            xml =>
            {
                if (ParseDiagnostic(xml) is { } diagnostic)
                    diagnostics.Add(diagnostic);
            }, warnings);
        ReadLog("System", "*[System[Provider[@Name='Microsoft-Windows-Kernel-Boot'] and EventID=27]]",
            xml => { if (ParseTransition(xml) is { } transition) transitions.Add(transition); }, warnings);
        var records = boots.Select(boot =>
        {
            var correlated = boot;
            if (boot.BootStartUtc is { } start)
            {
                var matchingTransitions = transitions
                    .Where(transition => Math.Abs((transition.Time - start).TotalSeconds) <= 5)
                    .ToArray();
                if (matchingTransitions.Length == 1)
                    correlated = correlated with { BootKind = matchingTransitions[0].Kind };
                correlated = correlated with
                {
                    Diagnostics = diagnostics
                        .Where(item => Math.Abs((item.StartUtc - start).TotalSeconds) <= 5)
                        .OrderByDescending(item => item.DegradationMilliseconds ?? 0)
                        .ToArray()
                };
            }
            return correlated;
        }).OrderByDescending(boot => boot.BootStartUtc ?? boot.ReportedUtc).ToArray();
        return new(records, warnings.ToArray(), DateTime.UtcNow);
    }

    private static void ReadLog(string log, string query, Action<string> consume, List<string> warnings)
    {
        try
        {
            using var reader = new EventLogReader(new EventLogQuery(log, PathType.LogName, query) { ReverseDirection = true });
            for (var index = 0; index < 100; index++)
            {
                using var record = reader.ReadEvent();
                if (record is null) return;
                try { consume(record.ToXml()); }
                catch (Exception exception) when (exception is XmlException or FormatException or InvalidDataException)
                {
                    warnings.Add($"{log} record {record.RecordId}: {exception.Message}");
                }
            }
        }
        catch (Exception exception) when (exception is EventLogException or UnauthorizedAccessException)
        {
            warnings.Add($"{log}: {exception.Message}");
        }
    }

    internal static StartupBootRecord? Parse(string xml)
    {
        var root = ReadXml(xml);
        var system = root.Element(EventNamespace + "System");
        if ((string?)system?.Element(EventNamespace + "Provider")?.Attribute("Name") != DiagnosticsProvider ||
            (string?)system?.Element(EventNamespace + "EventID") != "100") return null;
        var data = Fields(root);
        var warnings = new List<string>();
        var durationValues = new Dictionary<string, double?>(StringComparer.Ordinal);
        double? Duration(string field)
        {
            if (durationValues.TryGetValue(field, out var cached)) return cached;
            if (!data.TryGetValue(field, out var raw)) return durationValues[field] = null;
            if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) &&
                double.IsFinite(value) && value >= 0 && value <= TimeSpan.FromDays(7).TotalMilliseconds)
                return durationValues[field] = value;
            warnings.Add($"{field}: invalid duration.");
            return durationValues[field] = null;
        }
        long? Integer(string field) => data.TryGetValue(field, out var raw) &&
            long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= 0 ? value : null;
        DateTime? Timestamp(string field) => data.TryGetValue(field, out var value) ? Utc(value) : null;
        var reported = Utc((string?)system?.Element(EventNamespace + "TimeCreated")?.Attribute("SystemTime"))
            ?? throw new InvalidDataException("The boot report has no valid event timestamp.");
        var start = Timestamp("BootStartTime");
        var end = Timestamp("BootEndTime");
        if (start is not null && end < start)
        {
            warnings.Add("The reported boot end precedes its start; wall-clock span is unavailable.");
            end = null;
        }
        var phases = new (string Name, string Field)[]
        {
            ("OS loader", "OSLoaderDuration"), ("Kernel initialization", "BootKernelInitTime"),
            ("Driver initialization", "BootDriverInitTime"), ("Device initialization", "BootDevicesInitTime"),
            ("Prefetch initialization", "BootPrefetchInitTime"), ("Automatic disk check", "BootAutoChkTime"),
            ("Session manager", "BootSmssInitTime"), ("Critical services", "BootCriticalServicesInitTime"),
            ("Machine profile", "BootMachineProfileProcessingTime"), ("User profile", "BootUserProfileProcessingTime"),
            ("Explorer initialization", "BootExplorerInitTime"),
        }.Select(phase => (phase.Name, phase.Field, Duration: Duration(phase.Field)))
            .Where(phase => phase.Duration is not null)
            .Select(phase => new StartupPhase(phase.Name, phase.Duration!.Value, phase.Field)).ToArray();
        var mainPath = Duration("MainPathBootTime");
        var bootTime = Duration("BootTime");
        var timeline = new List<StartupTimelineSegment>();
        void AddInterval(string name, double? start, double? end)
        {
            if (start is null || end is null) return;
            if (start.Value < 0 || end.Value <= start.Value || end.Value > TimeSpan.FromDays(7).TotalMilliseconds ||
                (bootTime is { } reportedBoot && end.Value > reportedBoot))
            {
                warnings.Add($"{name}: invalid timeline interval.");
                return;
            }
            timeline.Add(new StartupTimelineSegment(name, start.Value, end.Value - start.Value));
        }

        void AddMeasuredInterval(string name, string startField, string durationField)
        {
            var start = Duration(startField);
            var duration = Duration(durationField);
            if (start is not null && duration is not null)
                AddInterval(name, start, start + duration);
        }

        AddMeasuredInterval("Boot PnP", "BootPNPInitStartTimeMS", "BootPNPInitDuration");
        AddMeasuredInterval("System PnP", "SystemPNPInitStartTimeMS", "SystemPNPInitDuration");
        var sessionStart = Duration("SessionInitStartTimeMS");
        var winLogonStart = Duration("WinLogonStartTimeMS");
        AddInterval("Session initialization", sessionStart, winLogonStart);
        AddInterval("Winlogon to main-path complete", winLogonStart, mainPath);
        AddInterval("Post-boot", mainPath, bootTime);
        var count = Integer("BootNumStartupApps");
        return new()
        {
            Id = $"event100:{(string?)system?.Element(EventNamespace + "EventRecordID")}:{reported:O}",
            ReportedUtc = reported,
            BootStartUtc = start,
            BootEndUtc = end,
            SystemBootInstance = Integer("SystemBootInstance"),
            UserBootInstance = Integer("UserBootInstance"),
            BootMilliseconds = Duration("BootTime"),
            MainPathMilliseconds = Duration("MainPathBootTime"),
            PostBootMilliseconds = Duration("BootPostBootTime"),
            SignInWaitMilliseconds = Duration("UserLogonWaitDuration"),
            StartupAppCount = count is <= int.MaxValue ? (int?)count : null,
            Degraded = data.TryGetValue("BootIsDegradation", out var degraded) && bool.TryParse(degraded, out var flag) ? flag : null,
            Phases = phases,
            Timeline = timeline.OrderBy(segment => segment.StartMilliseconds).ToArray(),
            Warnings = warnings.ToArray(),
        };
    }

    internal static StartupBootDiagnostic? ParseDiagnostic(string xml)
    {
        var root = ReadXml(xml);
        var system = root.Element(EventNamespace + "System");
        if ((string?)system?.Element(EventNamespace + "Provider")?.Attribute("Name") != DiagnosticsProvider ||
            !int.TryParse((string?)system?.Element(EventNamespace + "EventID"), NumberStyles.None,
                CultureInfo.InvariantCulture, out var eventId) ||
            eventId is not (101 or 102 or 103 or 110))
            return null;

        var data = Fields(root);
        var start = data.TryGetValue("StartTime", out var rawStart) ? Utc(rawStart) : null;
        if (start is null)
            throw new InvalidDataException($"Diagnostics-Performance event {eventId} has no valid startup time.");
        string? Value(string field) => data.TryGetValue(field, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value : null;
        double? Duration(string field)
        {
            if (!data.TryGetValue(field, out var raw)) return null;
            return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) &&
                double.IsFinite(value) && value >= 0 && value <= TimeSpan.FromDays(7).TotalMilliseconds
                ? value : null;
        }

        var name = Value("Name");
        if (name is null)
            throw new InvalidDataException($"Diagnostics-Performance event {eventId} has no item name.");
        var category = eventId switch
        {
            101 => "Application",
            102 => "Driver",
            103 => "Service",
            110 => "Session manager",
            _ => "Startup item"
        };
        var recordId = (string?)system?.Element(EventNamespace + "EventRecordID") ?? "unknown";
        return new StartupBootDiagnostic(
            start.Value,
            $"event{eventId}:{recordId}",
            eventId,
            category,
            name,
            Value("FriendlyName") ?? name,
            Value("Path"),
            Value("Version"),
            Duration("TotalTime"),
            Duration("DegradationTime"));
    }

    internal static (DateTime Time, string Kind)? ParseTransition(string xml)
    {
        var root = ReadXml(xml);
        var system = root.Element(EventNamespace + "System");
        if ((string?)system?.Element(EventNamespace + "Provider")?.Attribute("Name") != "Microsoft-Windows-Kernel-Boot" ||
            (string?)system?.Element(EventNamespace + "EventID") != "27") return null;
        var time = Utc((string?)system?.Element(EventNamespace + "TimeCreated")?.Attribute("SystemTime"));
        var fields = Fields(root);
        if (time is null || !fields.TryGetValue("BootType", out var raw)) return null;
        var type = raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? int.TryParse(raw.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex) ? hex : -1
            : int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : -1;
        return (time.Value, type switch { 0 => "Full boot", 1 => "Fast Startup", 2 => "Resume", _ => "Unknown" });
    }

    private static XElement ReadXml(string xml)
    {
        using var reader = XmlReader.Create(new StringReader(xml),
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 1_000_000 });
        return XElement.Load(reader);
    }

    private static Dictionary<string, string> Fields(XElement root) =>
        root.Element(EventNamespace + "EventData")?.Elements(EventNamespace + "Data")
            .Where(element => element.Attribute("Name") is not null)
            .GroupBy(element => (string)element.Attribute("Name")!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Value, StringComparer.Ordinal) ?? [];

    private static DateTime? Utc(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var result)
            ? result.UtcDateTime : null;
}
