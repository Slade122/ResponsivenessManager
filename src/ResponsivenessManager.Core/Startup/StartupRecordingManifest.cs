namespace ResponsivenessManager.Core.Startup;

internal sealed record StartupRecordingManifest
{
    public int SchemaVersion { get; init; } = 1;
    public required string Id { get; init; }
    public required string OwnerSid { get; init; }
    public required string InstanceName { get; init; }
    public required string TaskName { get; init; }
    public required string TaskDescription { get; init; }
    public required string State { get; set; }
    public required DateTime StartedUtc { get; init; }
    public DateTime? EndedUtc { get; set; }
    public string StopReason { get; set; } = "";
    public string? LastError { get; set; }
    public bool AutologgerDisarmed { get; set; }
    public string ProfileName { get; init; } = "StartupBoot.Light";
    public int MaximumFileSizeMegabytes { get; init; } = 2048;
    public int MaximumDurationSeconds { get; init; } = 300;
    public int PostLogonDurationSeconds { get; init; }
    public long? ArmedBootRecordId { get; init; }
    public bool ObservationHelpers { get; init; }
    public StartupEntry[] Inventory { get; init; } = [];
}

public sealed record StartupRecordingStatus(string State, string Detail, bool CanArm, bool CanCancel);
