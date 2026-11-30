using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace ResponsivenessManager.Core.Startup;

public sealed record StartupTaskLaunch(DateTime TimeUtc, string TaskPath, string Executable, int ProcessId)
{
    public string? TriggerKind { get; init; }
    public DateTime? TriggerTimeUtc { get; init; }
    public Guid? InstanceId { get; init; }
}
internal sealed record StartupTaskAction(DateTime TimeUtc, string TaskPath, string Executable, int ProcessId, Guid InstanceId);
internal sealed record StartupTaskTrigger(DateTime TimeUtc, string TaskPath, string Kind, Guid InstanceId);
internal sealed record StartupTaskEvent(int Id, DateTime TimeUtc, Dictionary<string, string> Fields);
internal sealed record StartupTaskLogResult(StartupTaskLaunch[] Launches, string? Warning);

internal static class StartupTaskLogReader
{
    private const string Log = "Microsoft-Windows-TaskScheduler/Operational";
    private static readonly XNamespace EventNamespace = "http://schemas.microsoft.com/win/2004/08/events/event";

    internal static StartupTaskLogResult Read(DateTime startUtc, DateTime endUtc)
    {
        var launches = new List<StartupTaskLaunch>();
        var actions = new List<StartupTaskAction>();
        var triggers = new List<StartupTaskTrigger>();
        try
        {
            var start = startUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
            var end = endUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
            var query = $"*[System[(EventID=118 or EventID=119 or EventID=129 or EventID=200) and TimeCreated[@SystemTime >= '{start}' and @SystemTime <= '{end}']]]";
            using var reader = new EventLogReader(new EventLogQuery(Log, PathType.LogName, query));
            for (var index = 0; index < 10_000; index++)
            {
                using var record = reader.ReadEvent();
                if (record is null) return new(Correlate(launches, actions, triggers), null);
                var parsed = ParseEvent(record.ToXml());
                if (parsed is null) continue;
                if (ParseLaunch(parsed) is { } launch) launches.Add(launch);
                var fields = parsed.Fields;
                if (!fields.TryGetValue("TaskName", out var task)) continue;
                if (parsed.Id == 200 && fields.TryGetValue("ActionName", out var executable) &&
                    fields.TryGetValue("EnginePID", out var rawPid) && int.TryParse(rawPid, out var pid) && pid > 0 &&
                    fields.TryGetValue("TaskInstanceId", out var rawAction) && Guid.TryParse(rawAction, out var actionId))
                    actions.Add(new(parsed.TimeUtc, task, executable, pid, actionId));
                if (parsed.Id is 118 or 119 && fields.TryGetValue("InstanceId", out var rawTrigger) &&
                    Guid.TryParse(rawTrigger, out var triggerId))
                    triggers.Add(new(parsed.TimeUtc, task, parsed.Id == 118 ? "Boot" : "Sign-in", triggerId));
            }
            return new(Correlate(launches, actions, triggers), "Task Scheduler event search reached its limit; task attribution is incomplete.");
        }
        catch (Exception exception) when (exception is EventLogException or UnauthorizedAccessException or XmlException)
        {
            return new(Correlate(launches, actions, triggers), $"Task Scheduler launch events unavailable: {exception.Message}");
        }
    }

    internal static StartupTaskLaunch? Parse(string xml) => ParseEvent(xml) is { } item ? ParseLaunch(item) : null;

    internal static StartupTaskLaunch[] Correlate(IReadOnlyList<StartupTaskLaunch> launches,
        IReadOnlyList<StartupTaskAction> actions, IReadOnlyList<StartupTaskTrigger> triggers) =>
        launches.Select(launch =>
        {
            var matches = actions.Where(action => action.ProcessId == launch.ProcessId &&
                action.TaskPath.Equals(launch.TaskPath, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(StartupAttribution.NormalizePath(action.Executable), StartupAttribution.NormalizePath(launch.Executable),
                    StringComparison.OrdinalIgnoreCase) &&
                Math.Abs((action.TimeUtc - launch.TimeUtc).TotalSeconds) <= 2).ToArray();
            if (matches.Length != 1) return launch;
            var action = matches[0];
            var trigger = triggers.Where(item => item.InstanceId == action.InstanceId &&
                item.TaskPath.Equals(action.TaskPath, StringComparison.OrdinalIgnoreCase) &&
                item.TimeUtc <= action.TimeUtc && item.TimeUtc >= action.TimeUtc.AddMinutes(-20)).ToArray();
            return trigger.Length == 1 ? launch with
            {
                InstanceId = action.InstanceId, TriggerKind = trigger[0].Kind, TriggerTimeUtc = trigger[0].TimeUtc
            } : launch;
        }).ToArray();

    internal static StartupTaskEvent? ParseEvent(string xml)
    {
        using var reader = XmlReader.Create(new StringReader(xml),
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 1_000_000 });
        var root = XElement.Load(reader);
        var system = root.Element(EventNamespace + "System");
        if ((string?)system?.Element(EventNamespace + "Provider")?.Attribute("Name") != "Microsoft-Windows-TaskScheduler" ||
            !int.TryParse((string?)system.Element(EventNamespace + "EventID"), out var eventId))
            return null;
        var rawTime = (string?)system.Element(EventNamespace + "TimeCreated")?.Attribute("SystemTime");
        var fields = root.Element(EventNamespace + "EventData")?.Elements(EventNamespace + "Data")
            .Where(item => item.Attribute("Name") is not null)
            .GroupBy(item => (string)item.Attribute("Name")!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Value, StringComparer.Ordinal) ?? [];
        return DateTimeOffset.TryParse(rawTime, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
            ? new(eventId, time.UtcDateTime, fields) : null;
    }

    private static StartupTaskLaunch? ParseLaunch(StartupTaskEvent item)
    {
        var fields = item.Fields;
        if (item.Id != 129 || !fields.TryGetValue("TaskName", out var task) || string.IsNullOrWhiteSpace(task) ||
            !fields.TryGetValue("Path", out var executable) || string.IsNullOrWhiteSpace(executable) ||
            !fields.TryGetValue("ProcessID", out var rawPid) ||
            !int.TryParse(rawPid, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 0)
            return null;
        return new(item.TimeUtc, task, executable, pid);
    }
}
