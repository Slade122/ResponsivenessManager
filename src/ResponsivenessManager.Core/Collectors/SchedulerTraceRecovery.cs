using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Diagnostics.Tracing.Session;

namespace ResponsivenessManager.Core.Collectors;

public sealed record SchedulerRecoveryReport(int StoppedSessions, IReadOnlyList<string> Errors);

/// <summary>Only uniquely named scheduler sessions whose encoded owner lifetime has ended are eligible.</summary>
public static class SchedulerTraceRecovery
{
    private const int MaximumSessions = 16;

    internal static string SessionName(int owner, long created, Guid id) =>
        SessionName("ResponsivenessManager-Scheduler-", owner, created, id);

    internal static string SessionName(string prefix, int owner, long created, Guid id) =>
        $"{prefix}{owner}-{created:x16}-{id:N}";

    internal static bool TryReadOwner(string name, out int owner, out long created)
        => TryReadOwner("ResponsivenessManager-Scheduler-", name, out owner, out created);

    internal static bool TryReadOwner(string prefix, string name, out int owner, out long created)
    {
        owner = 0;
        created = 0;
        if (!name.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var parts = name[prefix.Length..].Split('-');
        return parts.Length == 3 &&
            int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out owner) && owner > 0 &&
            parts[1].Length == 16 && long.TryParse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out created) &&
            created > 0 && created <= DateTime.MaxValue.ToFileTimeUtc() &&
            Guid.TryParseExact(parts[2], "N", out var id) && id != Guid.Empty;
    }

    public static SchedulerRecoveryReport Recover() => Recover("ResponsivenessManager-Scheduler-", "scheduler");

    internal static SchedulerRecoveryReport Recover(string prefix, string label)
    {
        var stopped = 0;
        var errors = new List<string>();
        try
        {
            var sessions = TraceEventSession.GetActiveSessionNames()
                .Where(name => name.StartsWith(prefix, StringComparison.Ordinal))
                .Take(MaximumSessions + 1).ToArray();
            if (sessions.Length > MaximumSessions)
                errors.Add($"Earlier {label} cleanup reached its 16-session enumeration budget.");
            foreach (var name in sessions.Take(MaximumSessions))
            {
                if (!TryReadOwner(prefix, name, out var owner, out var created))
                {
                    errors.Add($"An earlier {label} session has no verifiable owner metadata and was not stopped.");
                    continue;
                }
                try
                {
                    if (!OwnerEnded(owner, created)) continue;
                    if (TraceEventSession.IsElevated() != true)
                    {
                        errors.Add($"Cleaning up an interrupted {label} session requires administrator rights.");
                        continue;
                    }
                    using var activity = DiagnosticActivity.Enter();
                    if (!TraceSessionControl.Stop(name)) continue;
                    if (TraceEventSession.GetActiveSessionNames().Contains(name, StringComparer.Ordinal))
                        throw new InvalidOperationException("The owned session still appears active after the stop request.");
                    stopped++;
                }
                catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or COMException or UnauthorizedAccessException)
                {
                    Trace.WriteLine($"{label} recovery failed for {name}: {exception}");
                    errors.Add($"Interrupted {label} session could not be stopped: {exception.Message}");
                }
            }
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or COMException or UnauthorizedAccessException)
        {
            Trace.WriteLine($"{label} recovery inventory failed: {exception}");
            errors.Add($"Earlier {label} session inventory is unavailable: {exception.Message}");
        }
        return new(stopped, errors);
    }

    private static bool OwnerEnded(int owner, long created)
    {
        Process process;
        try { process = Process.GetProcessById(owner); }
        catch (ArgumentException) { return true; } // A nonexistent process is a known ended owner, not missing telemetry.
        using (process)
            return process.HasExited || process.StartTime.ToFileTime() != created;
    }
}
