namespace ResponsivenessManager.Core.ResourceMonitor;

/// <summary>Bytes per second to one file by one process, over whole collection batches retained for approximately one minute.</summary>
public sealed record FileActivityRow(int ProcessId, string File, double ReadBytesPerSecond, double WriteBytesPerSecond, string Priority, double ResponseMs)
{
    public int? DiskNumber { get; init; }
    public double TotalBytesPerSecond => ReadBytesPerSecond + WriteBytesPerSecond;
}

/// <summary>Bytes per second between one process and one remote address, over recent whole collection batches.</summary>
public sealed record EndpointActivityRow(int ProcessId, string Address, double SendBytesPerSecond, double ReceiveBytesPerSecond)
{
    public double TotalBytesPerSecond => SendBytesPerSecond + ReceiveBytesPerSecond;
}

public sealed record ServiceRow(string Name, string DisplayName, int ProcessId, string Status, string Group, string Description);

public sealed record HandleRow(int ProcessId, string Type, string Name);

public sealed record ModuleRow(int ProcessId, string Name, string Version, string Path);

public sealed record TcpConnectionRow(int ProcessId, string LocalAddress, int LocalPort, string RemoteAddress, int RemotePort,
    string State, double? LatencyMs, double? PacketLossPercent);

public sealed record ListeningPortRow(int ProcessId, string Address, int Port, string Protocol, string Firewall);

public sealed record StorageRow(string LogicalDisk, string PhysicalDisk, double? ActiveTimePercent, long? AvailableBytes, long? TotalBytes, double? QueueLength);

public sealed record AdapterRow(string Name, double BytesPerSecond, double? UtilizationPercent);

public sealed record SystemMemoryUsage(long TotalBytes, long AvailableBytes, long CommitBytes, long CommitLimitBytes);

/// <summary>Physical memory split the way Resource Monitor draws its bar.</summary>
public sealed record MemoryComposition(
    long InstalledBytes,
    long TotalBytes,
    long InUseBytes,
    long ModifiedBytes,
    long StandbyBytes,
    long FreeBytes,
    long CommitBytes,
    long CommitLimitBytes)
{
    public long HardwareReservedBytes => Math.Max(0, InstalledBytes - TotalBytes);
    public long AvailableBytes => StandbyBytes + FreeBytes;
    public long CachedBytes => StandbyBytes + ModifiedBytes;

    internal static MemoryComposition? From(long installed, long total, long? modified, long? standby, long? free, long commit, long commitLimit)
    {
        if (total <= 0 || modified is not >= 0 || standby is not >= 0 || free is not >= 0 ||
            modified > total || standby > total - modified || free > total - modified - standby)
            return null;
        installed = Math.Max(installed, total);
        var inUse = total - modified.Value - standby.Value - free.Value;
        return new(installed, total, inUse, modified.Value, standby.Value, free.Value, commit, commitLimit);
    }
}

/// <summary>System-wide counters for the Resource Monitor tab, sampled only while it is visible.</summary>
public sealed record SystemCounters(
    MemoryComposition? Memory,
    IReadOnlyList<StorageRow> Storage,
    IReadOnlyList<AdapterRow> Adapters,
    double? MaximumFrequencyPercent,
    string? Error)
{
    public double? PageFaultsPerSecond { get; init; }
}
