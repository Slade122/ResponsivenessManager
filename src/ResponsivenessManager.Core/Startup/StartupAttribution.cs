using System.Runtime.InteropServices;

namespace ResponsivenessManager.Core.Startup;

public static class StartupAttribution
{
    public static StartupProcessObservation[] Match(StartupProcessObservation[] processes, StartupEntry[] entries,
        IReadOnlyList<StartupTaskLaunch>? taskLaunches = null, DateTime? traceStartUtc = null)
    {
        var result = processes.Select(process => process with
        {
            StartupEntryId = null, Attribution = "Unattributed", StartupTriggerKind = null, StartupTriggerSeconds = null
        }).ToArray();
        var commands = entries.Where(entry => entry.Enabled != false)
            .Select(entry => (Entry: entry, Path: NormalizePath(entry.Executable), Args: Arguments(entry.Arguments ?? "")))
            .Where(entry => entry.Path is not null).ToArray();
        var taskEntries = commands.Where(candidate => candidate.Entry.Id.StartsWith("task:", StringComparison.OrdinalIgnoreCase))
            .Select(candidate => (candidate.Entry, candidate.Path, Separator: candidate.Entry.Id.LastIndexOf(':')))
            .Where(candidate => candidate.Separator > 5)
            .GroupBy(candidate => candidate.Entry.Id[5..candidate.Separator], StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
        var launchesByPid = (taskLaunches ?? []).GroupBy(item => item.ProcessId)
            .ToDictionary(group => group.Key, group => group.ToArray());
        var processesByPid = result.Where(process => !process.PresentAtTraceStart)
            .GroupBy(process => process.ProcessId).ToDictionary(group => group.Key, group => group.ToArray());
        static bool LaunchMatchesProcess(StartupTaskLaunch launch, StartupProcessObservation process, DateTime start) =>
            Math.Abs((launch.TimeUtc - start).TotalSeconds - process.LaunchSeconds) <= 2 &&
            (process.ExitSeconds is null || (launch.TimeUtc - start).TotalSeconds <= process.ExitSeconds + 0.1) &&
            string.Equals(NormalizePath(launch.Executable), NormalizePath(process.Image), StringComparison.OrdinalIgnoreCase);
        for (var index = 0; index < result.Length; index++)
        {
            var process = result[index];
            if (process.PresentAtTraceStart) continue;
            var image = NormalizePath(process.Image);
            if (traceStartUtc is { } start && image is not null && launchesByPid.TryGetValue(process.ProcessId, out var launches))
            {
                var taskCandidates = launches.Where(launch => LaunchMatchesProcess(launch, process, start) &&
                        processesByPid[process.ProcessId].Count(candidate => LaunchMatchesProcess(launch, candidate, start)) == 1)
                    .SelectMany(launch => taskEntries.TryGetValue(launch.TaskPath, out var matches)
                        ? matches.Select(candidate => (candidate.Entry, candidate.Path, Launch: launch)) : [])
                    .Where(candidate => string.Equals(candidate.Path, image, StringComparison.OrdinalIgnoreCase) &&
                        (candidate.Entry.UserSid is null || process.UserSid is null ||
                         candidate.Entry.UserSid.Equals(process.UserSid, StringComparison.OrdinalIgnoreCase)))
                    .GroupBy(candidate => candidate.Entry.Id, StringComparer.Ordinal).ToArray();
                if (taskCandidates.Length == 1)
                {
                    var evidence = taskCandidates[0].Select(candidate => candidate.Launch).Distinct().ToArray();
                    var launch = evidence.Length == 1 ? evidence[0] : null;
                    result[index] = process with
                    {
                        StartupEntryId = taskCandidates[0].Key,
                        Attribution = launch?.TriggerKind is { } trigger
                            ? $"Task Scheduler {trigger.ToLowerInvariant()} trigger / instance {launch.InstanceId} / event 129 PID and image"
                            : "Task Scheduler event 129 / PID and image",
                        StartupTriggerKind = launch?.TriggerKind,
                        StartupTriggerSeconds = launch?.TriggerTimeUtc is { } time ? (time - start).TotalSeconds : null
                    };
                    continue;
                }
                if (taskCandidates.Length > 1)
                {
                    result[index] = process with { Attribution = "Ambiguous Task Scheduler actions" };
                    continue;
                }
            }
            var parsed = ParseCommand(process.CommandLine);
            var arguments = Arguments(parsed.Arguments);
            var candidates = commands.Where(candidate =>
                image is not null && candidate.Path!.Equals(image, StringComparison.OrdinalIgnoreCase) &&
                (candidate.Entry.SessionId is null || candidate.Entry.SessionId == process.SessionId) &&
                (candidate.Entry.UserSid is null || candidate.Entry.UserSid.Equals(process.UserSid, StringComparison.OrdinalIgnoreCase)) &&
                parsed.Executable is not null && NormalizePath(parsed.Executable)?.Equals(image, StringComparison.OrdinalIgnoreCase) == true &&
                candidate.Args.SequenceEqual(arguments, StringComparer.Ordinal)).ToArray();
            if (candidates.Length == 1)
                result[index] = process with { StartupEntryId = candidates[0].Entry.Id, Attribution = "Exact command match" };
            else if (candidates.Length > 1)
                result[index] = process with { Attribution = "Ambiguous startup entries" };
        }
        var lifetimes = result.Select((process, index) => (Process: process, Index: index))
            .GroupBy(item => item.Process.ProcessId).ToDictionary(group => group.Key, group => group.ToArray());
        foreach (var index in Enumerable.Range(0, result.Length).OrderBy(index => result[index].LaunchSeconds))
        {
            var child = result[index];
            if (child.StartupEntryId is not null || child.PresentAtTraceStart ||
                child.Attribution.StartsWith("Ambiguous", StringComparison.Ordinal) ||
                !lifetimes.TryGetValue(child.ParentProcessId, out var parents)) continue;
            var candidates = parents.Where(parent => parent.Process.Id != child.Id &&
                parent.Process.SessionId == child.SessionId && parent.Process.LaunchSeconds < child.LaunchSeconds &&
                (parent.Process.ExitSeconds is null || parent.Process.ExitSeconds >= child.LaunchSeconds)).ToArray();
            if (candidates.Length == 1 && result[candidates[0].Index].StartupEntryId is { } entry)
            {
                var parent = result[candidates[0].Index];
                result[index] = child with
                {
                    StartupEntryId = entry, Attribution = "Child of attributed process",
                    StartupTriggerKind = parent.StartupTriggerKind, StartupTriggerSeconds = parent.StartupTriggerSeconds
                };
            }
        }
        return result;
    }

    internal static (string? Executable, string Arguments) ParseCommand(string command)
    {
        command = command.Trim();
        if (command.Length == 0) return (null, "");
        if (command[0] == '"')
        {
            var end = command.IndexOf('"', 1);
            return end < 0 ? (null, "") : (command[1..end], command[(end + 1)..].Trim());
        }
        var separator = command.IndexOfAny([' ', '\t']);
        var executable = separator < 0 ? command : command[..separator];
        return (executable, separator < 0 ? "" : command[(separator + 1)..].Trim());
    }

    internal static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        path = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
        if (path.StartsWith(@"\??\", StringComparison.Ordinal) || path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path[4..];
        if (!Path.IsPathFullyQualified(path)) return null;
        try { return Path.GetFullPath(path); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    private static string[] Arguments(string arguments)
    {
        var pointer = CommandLineToArgvW("\"startup-observer\" " + arguments, out var count);
        if (pointer == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        try
        {
            return Enumerable.Range(1, count - 1)
                .Select(index => Marshal.PtrToStringUni(Marshal.ReadIntPtr(pointer, index * IntPtr.Size)) ?? "").ToArray();
        }
        finally { LocalFree(pointer); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CommandLineToArgvW(string commandLine, out int count);
    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);
}
