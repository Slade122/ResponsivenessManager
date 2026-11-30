using System.Diagnostics;
using System.Text.Json.Serialization;
using ResponsivenessManager.Core.Improvements;
using ResponsivenessManager.Core.Collectors;

namespace ResponsivenessManager.Core.Recording;

public sealed record EventThreadIdentity(ProcessIdentity Subject, int ThreadId, long ThreadCreated);
public enum ResponseWindowKind { UiMessage, PresentInterval }
public sealed record LoggedWake(long Timestamp, long EventFileTime, int ProcessId, int ThreadId, EventThreadIdentity? Source);
public sealed record LoggedThreadInterval(long Start, long End, SchedulerState State, string? WaitReason, int Processor)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LoggedWake? Wake { get; init; }
}
public sealed record LoggedWakeDependency(LoggedWake Wake, long WaitStart, long WaitEnd, bool Complete,
    IReadOnlyList<LoggedThreadInterval> Scheduler);
public sealed record ThreadDependencyEvidence(EventThreadIdentity Thread, long Start, long End,
    ThreadWaitChain Chain, IReadOnlyList<EventThreadIdentity> Owners, string Limitation)
{
    public bool IsValid() => EventLogEvidence.ValidIdentity(Thread) && Start > 0 && End >= Start &&
        End - Start <= TimeSpan.TicksPerSecond * 60 && Chain is not null && Chain.ThreadId == Thread.ThreadId &&
        Chain.Nodes is { Count: <= WaitChainProbe.MaximumNodes } && Chain.Nodes.All(node => node is not null) &&
        Chain.Error is null or { Length: <= 2048 } && Owners is { Count: <= WaitChainProbe.MaximumNodes } &&
        Owners.All(owner => owner is not null && owner != Thread && EventLogEvidence.ValidIdentity(owner) &&
            Chain.Nodes.Any(node => node.Type == 8 && node.ProcessId == owner.Subject.ProcessId && node.ThreadId == owner.ThreadId)) &&
        !string.IsNullOrWhiteSpace(Limitation) && Limitation.Length <= 2048;
}
public sealed record LoggedIoInterval(long Start, long End, bool HardFault);
public sealed record ResponseEventWindow(EventThreadIdentity Thread, ResponseWindowKind Kind, long Start, long End,
    bool Answered, UiProbeIdentity? UiProbe, bool Complete, string Coverage,
    IReadOnlyList<LoggedThreadInterval> Scheduler, IReadOnlyList<LoggedIoInterval> Io)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<LoggedWakeDependency>? WakeDependencies { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int OmittedWakeContexts { get; init; }
}

/// <summary>Exact measured response windows cut from the bounded, pre-existing event ring.</summary>
public sealed record EventLogEvidence(long EventsLost, long DroppedIntervals, int OmittedWindows,
    IReadOnlyList<ResponseEventWindow> Windows)
{
    public const int MaximumWindows = 8;
    public const int MaximumIntervals = 256;
    public const int MaximumIo = 16;
    public const int MaximumWakeDependencies = 2;
    public const int MaximumWakeContexts = 8;
    public const int MaximumDependencyIntervals = 64;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ThreadDependencyEvidence>? DependencyChecks { get; init; }

    public bool IsValid() => EventsLost >= 0 && DroppedIntervals >= 0 && OmittedWindows >= 0 &&
        (DependencyChecks is null || DependencyChecks.Count <= 1 && DependencyChecks.All(check => check is not null && check.IsValid())) &&
        Windows is { Count: <= MaximumWindows } &&
        Windows.All(window => window?.Scheduler is not null) &&
        Windows.All(window => window.WakeDependencies is null || window.WakeDependencies.All(dependency => dependency?.Scheduler is not null)) &&
        Windows.Sum(window => window.Scheduler.Count(interval => interval?.Wake is not null)) <= MaximumWakeContexts &&
        Windows.Sum(window => window.WakeDependencies?.Count ?? 0) <= MaximumWakeDependencies &&
        Windows.Sum(window => window.Scheduler.Count +
            (window.WakeDependencies?.Sum(dependency => dependency.Scheduler.Count) ?? 0)) <= MaximumIntervals &&
        Windows.All(window => window is not null &&
        window.Thread is { Subject: { ProcessId: > 0, CreateTime: > 0, Name.Length: <= 260 }, ThreadId: > 0, ThreadCreated: > 0 } &&
        window.Thread.ThreadCreated >= window.Thread.Subject.CreateTime &&
        window.OmittedWakeContexts >= 0 && Enum.IsDefined(window.Kind) && window.Start > 0 && window.End > window.Start &&
        window.End - window.Start <= TimeSpan.TicksPerSecond * 60 &&
        window.UiProbe is null or { IsValid: true } &&
        (window.UiProbe is null || window.UiProbe.ThreadId == window.Thread.ThreadId) &&
        (window.Kind != ResponseWindowKind.UiMessage || window.UiProbe is not null) &&
        !string.IsNullOrWhiteSpace(window.Coverage) && window.Coverage.Length <= 512 &&
        (!window.Complete || EventsLost == 0 && window.Answered) &&
        window.Scheduler is { Count: <= MaximumIntervals } && window.Io is { Count: <= MaximumIo } &&
        window.Scheduler.All(interval => interval is not null && interval.Start >= window.Start && interval.End <= window.End &&
            interval.End > interval.Start && Enum.IsDefined(interval.State) && interval.Processor >= -1 &&
            interval.WaitReason is null or { Length: <= 128 } &&
            (interval.Wake is null || interval.State == SchedulerState.Waiting && ValidWake(interval.Wake) &&
                interval.Wake.Timestamp >= interval.End && interval.Wake.Timestamp <= window.End)) &&
        window.Scheduler.Zip(window.Scheduler.Skip(1)).All(pair => pair.First.End <= pair.Second.Start) &&
        window.Io.All(interval => interval is not null && interval.Start >= window.Start && interval.End <= window.End &&
            interval.End > interval.Start) &&
        (window.WakeDependencies is null || window.WakeDependencies.Count <= MaximumWakeDependencies &&
            window.WakeDependencies.All(dependency => dependency is not null && ValidWake(dependency.Wake) &&
                dependency.Wake.Source is not null && dependency.WaitStart >= window.Start &&
                dependency.WaitEnd <= window.End && dependency.WaitEnd > dependency.WaitStart &&
                dependency.Wake.Timestamp == dependency.WaitEnd &&
                window.Scheduler.Any(interval => interval.State == SchedulerState.Waiting &&
                    interval.Start == dependency.WaitStart && interval.End == dependency.WaitEnd &&
                    interval.Wake == dependency.Wake) &&
                dependency.Scheduler is { Count: <= MaximumDependencyIntervals } &&
                dependency.Scheduler.All(interval => interval is not null && interval.Start >= dependency.WaitStart &&
                    interval.End <= dependency.WaitEnd && interval.End > interval.Start && Enum.IsDefined(interval.State) &&
                    interval.Processor >= -1 && interval.WaitReason is null or { Length: <= 128 } && interval.Wake is null) &&
                dependency.Scheduler.Zip(dependency.Scheduler.Skip(1)).All(pair => pair.First.End <= pair.Second.Start) &&
                (!dependency.Complete || EventsLost == 0 && dependency.Scheduler.Where(interval => interval.State != SchedulerState.Unknown)
                    .Sum(interval => interval.End - interval.Start) >= (dependency.WaitEnd - dependency.WaitStart) * 0.95))));

    internal static bool ValidIdentity(EventThreadIdentity identity) =>
        identity is { Subject: { ProcessId: > 0, CreateTime: > 0, Name.Length: <= 260 }, ThreadId: > 0, ThreadCreated: > 0 } &&
        identity.ThreadCreated >= identity.Subject.CreateTime;

    private static bool ValidWake(LoggedWake wake) => wake is not null && wake.Timestamp > 0 && wake.EventFileTime > 0 &&
        wake.ProcessId >= -1 && wake.ThreadId >= 0 &&
        (wake.Source is null || ValidIdentity(wake.Source) && wake.Source.Subject.ProcessId == wake.ProcessId &&
            wake.Source.ThreadId == wake.ThreadId && wake.Source.ThreadCreated <= wake.EventFileTime);
}

internal static class EventClock
{
    public static long Now => FromCounter(Stopwatch.GetTimestamp());
    public static long FromCounter(long counter) => Stopwatch.Frequency == TimeSpan.TicksPerSecond ? counter :
        counter / Stopwatch.Frequency * TimeSpan.TicksPerSecond +
        counter % Stopwatch.Frequency * TimeSpan.TicksPerSecond / Stopwatch.Frequency;
}
