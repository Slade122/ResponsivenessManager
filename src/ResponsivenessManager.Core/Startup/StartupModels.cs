namespace ResponsivenessManager.Core.Startup;

public sealed record StartupBootRecord
{
    public required string Id { get; init; }
    public required DateTime ReportedUtc { get; init; }
    public DateTime? BootStartUtc { get; init; }
    public DateTime? BootEndUtc { get; init; }
    public string BootKind { get; init; } = "Unknown";
    public long? SystemBootInstance { get; init; }
    public long? UserBootInstance { get; init; }
    public double? BootMilliseconds { get; init; }
    public double? MainPathMilliseconds { get; init; }
    public double? PostBootMilliseconds { get; init; }
    public double? SignInWaitMilliseconds { get; init; }
    public int? StartupAppCount { get; init; }
    public bool? Degraded { get; init; }
    public StartupPhase[] Phases { get; init; } = [];
    public StartupTimelineSegment[] Timeline { get; init; } = [];
    public StartupBootDiagnostic[] Diagnostics { get; init; } = [];
    public string[] Warnings { get; init; } = [];
}

public sealed record StartupPhase(string Name, double Milliseconds, string Field);
public sealed record StartupTimelineSegment(string Name, double StartMilliseconds, double DurationMilliseconds);
public sealed record StartupBootDiagnostic(
    DateTime StartUtc,
    string Id,
    int EventId,
    string Category,
    string Name,
    string FriendlyName,
    string? Path,
    string? Version,
    double? TotalMilliseconds,
    double? DegradationMilliseconds);
public sealed record StartupBootSnapshot(StartupBootRecord[] Boots, string[] Warnings, DateTime ReadUtc);

public sealed record StartupEntry
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Source { get; init; }
    public required string Command { get; init; }
    public string? Executable { get; init; }
    public string? Arguments { get; init; }
    public string? WorkingDirectory { get; init; }
    public string? UserSid { get; init; }
    public int? SessionId { get; init; }
    public bool? Enabled { get; init; }
    public string Trigger { get; init; } = "";
    public string Details { get; init; } = "";
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsService => Id.StartsWith("service:", StringComparison.OrdinalIgnoreCase);
}

public sealed record StartupInventorySnapshot(StartupEntry[] Entries, string[] Warnings, DateTime ReadUtc);

public sealed record StartupProcessActivity(double OffsetSeconds, double? CpuMilliseconds, long? ReadBytes, long? WriteBytes);

public sealed record StartupProcessObservation
{
    public required string Id { get; init; }
    public int ProcessId { get; init; }
    public int ParentProcessId { get; init; }
    public int SessionId { get; init; }
    public string? UserSid { get; init; }
    public string Image { get; init; } = "";
    public string CommandLine { get; init; } = "";
    public double LaunchSeconds { get; init; }
    public double? ExitSeconds { get; init; }
    public double? CpuMilliseconds { get; init; }
    public long? ReadBytes { get; init; }
    public long? WriteBytes { get; init; }
    public long? DiskRequests { get; init; }
    public double? LongestDiskServiceMilliseconds { get; init; }
    public string? StartupEntryId { get; init; }
    public string Attribution { get; init; } = "Unattributed";
    public string? StartupTriggerKind { get; init; }
    public double? StartupTriggerSeconds { get; init; }
    public bool PresentAtTraceStart { get; init; }
    public StartupProcessActivity[] Activity { get; init; } = [];
    public StartupProcessActivity[]? LogonActivity { get; init; }
    public StartupProcessMemorySample[] Memory { get; init; } = [];
    public StartupSchedulerActivity[] SchedulerActivity { get; init; } = [];
}

public sealed record StartupActivitySample(double OffsetSeconds, double? CpuPercent, double? DiskActivePercent);

public sealed record StartupCaptureResult
{
    public int AnalysisVersion { get; init; }
    public required string Id { get; init; }
    public DateTime StartedUtc { get; init; }
    public DateTime EndedUtc { get; init; }
    public double? DurationSeconds { get; init; }
    public string BootKind { get; init; } = "Unknown";
    public string TimingOrigin { get; init; } = "Trace start";
    public double? LogonOffsetSeconds { get; init; }
    public string? UserSid { get; init; }
    public int? SessionId { get; init; }
    public string CpuMethod { get; init; } = "Unavailable";
    public bool Partial { get; init; }
    public long EventsLost { get; init; }
    public string StopReason { get; init; } = "";
    public double? SettledAfterSeconds { get; init; }
    public bool SettledFromResourceObservations { get; init; }
    public StartupBootRecord? Boot { get; init; }
    public StartupEntry[] Inventory { get; init; } = [];
    public StartupProcessObservation[] Processes { get; init; } = [];
    public StartupActivitySample[] Samples { get; init; } = [];
    public string[] Warnings { get; init; } = [];
    public bool EvidenceTruncated { get; init; }
    public bool SchedulerEvidencePresent { get; init; }
    public bool SchedulerDetailsLimited { get; init; }
    public bool HardFaultEvidencePresent { get; init; }
    public StartupThreadInterval[] ThreadIntervals { get; init; } = [];
    public StartupHardFault[] HardFaults { get; init; } = [];
    public StartupHardFaultBucket[] HardFaultBuckets { get; init; } = [];
    public StartupServiceTransition[] ServiceTransitions { get; init; } = [];
    public StartupSystemMemorySample[] SystemMemory { get; init; } = [];
    public StartupMilestone[] Milestones { get; init; } = [];
    public StartupShellResponse[] ShellResponses { get; init; } = [];
    public StartupBootPhase[] BootPhases { get; init; } = [];
}
