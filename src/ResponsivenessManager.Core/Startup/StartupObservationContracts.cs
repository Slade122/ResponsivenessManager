namespace ResponsivenessManager.Core.Startup;

public sealed record StartupObservedProcessMemory(int ProcessId, DateTime CreatedUtc,
    long? PrivateCommitBytes, long? WorkingSetBytes, long? PrivateWorkingSetBytes);

public sealed record StartupObservationRecord
{
    public required string CaptureId { get; init; }
    public required string Kind { get; init; }
    public DateTime TimeUtc { get; init; }
    public DateTime BootUtc { get; init; }
    public long BootRecordId { get; init; }
    public int SessionId { get; init; }
    public long? AvailableBytes { get; init; }
    public long? PhysicalTotalBytes { get; init; }
    public long? CommitBytes { get; init; }
    public long? CommitLimitBytes { get; init; }
    public double? CpuPercent { get; init; }
    public double? DiskActivePercent { get; init; }
    public double? ResponseMilliseconds { get; init; }
    public double CollectionMilliseconds { get; init; }
    public StartupObservedProcessMemory[] Processes { get; init; } = [];
    public string? Detail { get; init; }
}
