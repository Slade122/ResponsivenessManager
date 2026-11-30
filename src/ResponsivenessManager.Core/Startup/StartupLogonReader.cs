using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace ResponsivenessManager.Core.Startup;

internal sealed record StartupLogonMarker(DateTime TimeUtc, int SessionId, string User);
internal sealed record StartupLogonReadResult(StartupLogonMarker? Marker, string? Warning);

internal static class StartupLogonReader
{
    private const string Log = "Microsoft-Windows-TerminalServices-LocalSessionManager/Operational";
    private static readonly XNamespace EventNamespace = "http://schemas.microsoft.com/win/2004/08/events/event";
    private static readonly XNamespace DataNamespace = "Event_NS";

    internal static StartupLogonReadResult Read(DateTime startUtc, DateTime endUtc, string account)
    {
        var matches = new List<StartupLogonMarker>();
        try
        {
            var start = startUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
            var end = endUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
            var query = $"*[System[EventID=21 and TimeCreated[@SystemTime >= '{start}' and @SystemTime <= '{end}']]]";
            using var reader = new EventLogReader(new EventLogQuery(Log, PathType.LogName, query));
            for (var index = 0; index < 512; index++)
            {
                using var record = reader.ReadEvent();
                if (record is null)
                    return Select(matches, account, startUtc, endUtc);
                var marker = Parse(record.ToXml());
                if (marker is not null) matches.Add(marker);
            }
            return new(null, "Logon event search exceeded its limit; the target session remains unknown.");
        }
        catch (Exception exception) when (exception is EventLogException or UnauthorizedAccessException or XmlException)
        {
            return new(null, $"Logon event data unavailable: {exception.Message}");
        }
    }

    internal static StartupLogonReadResult Select(
        IEnumerable<StartupLogonMarker> markers, string account, DateTime startUtc, DateTime endUtc)
    {
        var candidates = markers.Where(marker =>
            string.Equals(marker.User, account, StringComparison.OrdinalIgnoreCase) &&
            marker.TimeUtc >= startUtc && marker.TimeUtc <= endUtc && marker.SessionId > 0).ToArray();
        return candidates.Length switch
        {
            1 => new(candidates[0], null),
            0 => new(null, "No matching interactive logon event was found within the trace."),
            _ => new(null, "Multiple matching interactive logons were found; the target session remains ambiguous.")
        };
    }

    internal static StartupLogonMarker? Parse(string xml)
    {
        using var reader = XmlReader.Create(new StringReader(xml),
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 1_000_000 });
        var root = XElement.Load(reader);
        var system = root.Element(EventNamespace + "System");
        if ((string?)system?.Element(EventNamespace + "Provider")?.Attribute("Name") !=
            "Microsoft-Windows-TerminalServices-LocalSessionManager" ||
            (string?)system.Element(EventNamespace + "EventID") != "21")
            return null;
        var rawTime = (string?)system.Element(EventNamespace + "TimeCreated")?.Attribute("SystemTime");
        var data = root.Element(EventNamespace + "UserData")?.Element(DataNamespace + "EventXML");
        var user = (string?)data?.Element(DataNamespace + "User");
        var rawSession = (string?)data?.Element(DataNamespace + "SessionID");
        if (string.IsNullOrWhiteSpace(user) ||
            !DateTimeOffset.TryParse(rawTime, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ||
            !int.TryParse(rawSession, NumberStyles.None, CultureInfo.InvariantCulture, out var session) || session <= 0)
            return null;
        return new(time.UtcDateTime, session, user);
    }
}
