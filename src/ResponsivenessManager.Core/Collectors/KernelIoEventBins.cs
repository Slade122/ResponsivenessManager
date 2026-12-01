namespace ResponsivenessManager.Core.Collectors;

internal enum KernelIoDelivery
{
    Accepted, BeforeCapture, Late, BeyondRetention, WindowFull, StaleGeneration
}

/// <summary>
/// Bins completion timestamps in EventClock units (100 ns monotonic ticks), not wall-clock
/// ticks or raw QPC. All calls are thread-safe. A watermark is consumer progress, not an
/// ETW ordering or completeness guarantee. Call Reset on loss, unknown health or restart.
/// </summary>
internal sealed class KernelIoEventBins
{
    private const long Second = TimeSpan.TicksPerSecond;
    private readonly object gate = new();
    private readonly int retainedSeconds;
    private readonly int keysPerSecond;
    private readonly long delayTicks;
    private readonly SortedDictionary<long, Bin> bins = [];
    private long first;
    private long next;
    private long watermark;
    private long generation;
    private long late;
    private long beyondRetention;
    private long capacityRejected;

    private sealed class Bin
    {
        public readonly KernelWindow Window = new() { ElapsedSeconds = 1 };
        public readonly Dictionary<int, Int128> DiskDurations = [];
        public readonly Dictionary<int, Int128> FaultDurations = [];
        public readonly Dictionary<(int ProcessId, string File, int? DiskNumber), FileState> Files = [];
        public int Keys;
        public long Dropped;
    }

    private sealed class FileState
    {
        public Int128 Duration;
        public long PriorityTime = -1;
    }

    private enum Kind { Disk, HardFault, Network }
    private readonly record struct Entry(long Time, Kind Kind, int ProcessId, long Bytes, double DurationMs,
        bool Direction, string Text, int? DiskNumber, string Priority);

    /// <param name="started">Start of a healthy trace epoch. The first partial second is skipped.</param>
    /// <param name="delayTicks">Minimum time after a second ends before it can be returned.</param>
    /// <param name="retainedSeconds">Maximum future seconds, including empty seconds.</param>
    /// <param name="keysPerSecond">Maximum total distinct keys across the five I/O dictionaries per second.</param>
    public KernelIoEventBins(long started, long delayTicks, int retainedSeconds = 16, int keysPerSecond = 100_000)
    {
        if (delayTicks < 0) throw new ArgumentOutOfRangeException(nameof(delayTicks));
        if (retainedSeconds < 1) throw new ArgumentOutOfRangeException(nameof(retainedSeconds));
        if (keysPerSecond < 1) throw new ArgumentOutOfRangeException(nameof(keysPerSecond));
        this.delayTicks = delayTicks;
        this.retainedSeconds = retainedSeconds;
        this.keysPerSecond = keysPerSecond;
        Reset(started);
    }

    public long Generation { get { lock (gate) return generation; } }
    public (long Late, long BeyondRetention, long CapacityRejected) DeliveryStatus
    {
        get { lock (gate) return (late, beyondRetention, capacityRejected); }
    }

    /// <summary>
    /// Discards all pending data and delivery diagnostics. Capture the returned token when
    /// scheduling callbacks; old callbacks and watermarks must retain their old token.
    /// Health before this point cannot establish coverage of its containing second.
    /// </summary>
    public long Reset(long started)
    {
        if (started < 0 || started > long.MaxValue - 2 * Second)
            throw new ArgumentOutOfRangeException(nameof(started));
        lock (gate)
        {
            bins.Clear();
            first = (started / Second + (started % Second == 0 ? 0 : 1)) * Second;
            next = first;
            watermark = -1;
            late = beyondRetention = capacityRejected = 0;
            return ++generation;
        }
    }

    /// <summary>Advance only from the same ETW consumer/clock domain, after processing events.</summary>
    public bool Observe(long eventTicks, long expectedGeneration)
    {
        if (eventTicks < 0) throw new ArgumentOutOfRangeException(nameof(eventTicks));
        lock (gate)
        {
            if (expectedGeneration != generation) return false;
            watermark = Math.Max(watermark, eventTicks);
            return true;
        }
    }

    /// <summary>Report an invalid or oversized payload that the caller could not submit.</summary>
    public void RejectInvalid(long expectedGeneration)
    {
        lock (gate)
            if (expectedGeneration == generation) capacityRejected++;
    }

    public KernelIoDelivery AddDisk(long eventTicks, long expectedGeneration, int processId, long bytes,
        double durationMs, bool write, string? file, int? diskNumber, string? priority)
    {
        Validate(bytes, durationMs);
        file = string.IsNullOrEmpty(file) ? "(unnamed)" : file;
        priority ??= "";
        ValidateText(file, nameof(file));
        ValidateText(priority, nameof(priority));
        return Add(new(eventTicks, Kind.Disk, processId, bytes, durationMs, write, file,
            diskNumber is >= 0 ? diskNumber : null, priority), expectedGeneration);
    }

    public KernelIoDelivery AddHardFault(long eventTicks, long expectedGeneration, int processId, long bytes, double durationMs)
    {
        Validate(bytes, durationMs);
        return Add(new(eventTicks, Kind.HardFault, processId, bytes, durationMs, false, "", null, ""), expectedGeneration);
    }

    /// <param name="remoteAddress">Normalized remote address, or empty when unknown.</param>
    public KernelIoDelivery AddNetwork(long eventTicks, long expectedGeneration, int processId, long bytes,
        bool received, string? remoteAddress)
    {
        ValidateBytes(bytes);
        remoteAddress ??= "";
        ValidateText(remoteAddress, nameof(remoteAddress));
        return Add(new(eventTicks, Kind.Network, processId, bytes, 0, received, remoteAddress, null, ""), expectedGeneration);
    }

    private static void Validate(long bytes, double durationMs)
    {
        ValidateBytes(bytes);
        if (!double.IsFinite(durationMs) || durationMs < 0 || durationMs > TimeSpan.MaxValue.TotalMilliseconds)
            throw new ArgumentOutOfRangeException(nameof(durationMs));
    }

    // At most Int32.MaxValue events can be aggregated in a bin, so their byte sums
    // cannot overflow Int64 when each ETW transfer is bounded to UInt32.MaxValue.
    private static void ValidateBytes(long bytes)
    {
        if (bytes < 0 || bytes > uint.MaxValue) throw new ArgumentOutOfRangeException(nameof(bytes));
    }

    private static void ValidateText(string text, string name)
    {
        // Bound retained key size. No silent truncation of keys.
        if (text.Length > 4096) throw new ArgumentOutOfRangeException(name);
    }

    private KernelIoDelivery Add(Entry entry, long expectedGeneration)
    {
        if (entry.Time < 0) throw new ArgumentOutOfRangeException(nameof(entry.Time));
        lock (gate)
        {
            if (expectedGeneration != generation) return KernelIoDelivery.StaleGeneration;
            var start = entry.Time / Second * Second;
            if (start < first) return KernelIoDelivery.BeforeCapture;
            if (start < next) { late++; return KernelIoDelivery.Late; }
            if ((start - next) / Second >= retainedSeconds)
            {
                beyondRetention++;
                return KernelIoDelivery.BeyondRetention;
            }
            if (!bins.TryGetValue(start, out var bin)) bins.Add(start, bin = new Bin());
            var required = RequiredKeys(bin.Window, entry);
            if (bin.Window.EventCount == int.MaxValue || required > keysPerSecond - bin.Keys)
            {
                bin.Dropped++;
                capacityRejected++;
                return KernelIoDelivery.WindowFull;
            }
            bin.Keys += required;
            Accumulate(bin, entry);
            return KernelIoDelivery.Accepted;
        }
    }

    /// <summary>
    /// Returns the next eligible half-open second exactly once, including empty seconds.
    /// Null means delay or progress has not reached its end, not that there was no I/O.
    /// The caller owns the returned mutable KernelWindow. Only its I/O fields, EventCount,
    /// and ElapsedSeconds are populated; unrelated KernelWindow fields are not evidence.
    /// </summary>
    public KernelIoSnapshot? TakeNext(long now)
    {
        if (now < 0) throw new ArgumentOutOfRangeException(nameof(now));
        lock (gate)
        {
            if (next > long.MaxValue - Second) return null;
            var end = next + Second;
            if (watermark < end || now < end || now - end < delayTicks) return null;
            bins.Remove(next, out var bin);
            var window = bin?.Window ?? new KernelWindow { ElapsedSeconds = 1 };
            var result = new KernelIoSnapshot(generation, next, end, watermark, window,
                bin?.Dropped ?? 0, late, beyondRetention);
            next = end;
            return result;
        }
    }

    private static int RequiredKeys(KernelWindow window, Entry e) => e.Kind switch
    {
        Kind.Disk => (window.Disk.ContainsKey(e.ProcessId) ? 0 : 1) +
            (window.Files.ContainsKey((e.ProcessId, e.Text, e.DiskNumber)) ? 0 : 1),
        Kind.HardFault => window.HardFaults.ContainsKey(e.ProcessId) ? 0 : 1,
        _ => (window.Network.ContainsKey(e.ProcessId) ? 0 : 1) +
            (window.Endpoints.ContainsKey((e.ProcessId, e.Text)) ? 0 : 1),
    };

    // Duration totals use integer nanoseconds, rounded per event to nearest even after
    // double scaling. Floating-point scaling precision also applies. Integer sums are
    // independent of arrival order; KernelWindow still exposes double milliseconds.
    private static void Accumulate(Bin bin, Entry e)
    {
        var window = bin.Window;
        window.EventCount++;
        if (e.Kind == Kind.Network)
        {
            if (!window.Network.TryGetValue(e.ProcessId, out var process))
                window.Network.Add(e.ProcessId, process = new NetworkBytes());
            if (!window.Endpoints.TryGetValue((e.ProcessId, e.Text), out var endpoint))
                window.Endpoints.Add((e.ProcessId, e.Text), endpoint = new NetworkBytes());
            if (e.Direction) { process.Received += e.Bytes; endpoint.Received += e.Bytes; }
            else { process.Sent += e.Bytes; endpoint.Sent += e.Bytes; }
            return;
        }
        var map = e.Kind == Kind.Disk ? window.Disk : window.HardFaults;
        if (!map.TryGetValue(e.ProcessId, out var io)) map.Add(e.ProcessId, io = new IoStats());
        io.Count++;
        io.Bytes += e.Bytes;
        var duration = (Int128)Math.Round(e.DurationMs * 1_000_000, MidpointRounding.ToEven);
        var durations = e.Kind == Kind.Disk ? bin.DiskDurations : bin.FaultDurations;
        var total = durations.GetValueOrDefault(e.ProcessId) + duration;
        durations[e.ProcessId] = total;
        io.TotalMs = (double)total / 1_000_000;
        io.LongestMs = Math.Max(io.LongestMs, e.DurationMs);
        if (e.Kind != Kind.Disk) return;
        if (e.Direction) io.WriteBytes += e.Bytes;
        var key = (e.ProcessId, e.Text, e.DiskNumber);
        if (!window.Files.TryGetValue(key, out var file))
        {
            window.Files.Add(key, file = new FileIoStats());
            bin.Files.Add(key, new FileState());
        }
        var state = bin.Files[key];
        file.Count++;
        state.Duration += duration;
        file.TotalMs = (double)state.Duration / 1_000_000;
        if (e.Priority.Length != 0 && (e.Time > state.PriorityTime ||
            e.Time == state.PriorityTime && StringComparer.Ordinal.Compare(e.Priority, file.Priority) > 0))
        {
            state.PriorityTime = e.Time;
            file.Priority = e.Priority;
        }
        if (e.Direction) file.WriteBytes += e.Bytes;
        else file.ReadBytes += e.Bytes;
    }
}

/// <summary>
/// Watermark and delay are heuristics, not proof of completeness. DroppedInWindow reports
/// capacity loss in this second. LateSinceReset refers to already returned seconds.
/// BeyondRetentionSinceReset is sticky: rejected future events can affect later seconds,
/// whose identities are deliberately not retained without bound. Reset on trace-health loss.
/// </summary>
internal sealed record KernelIoSnapshot(long Generation, long StartTicks, long EndTicks, long WatermarkTicks,
    KernelWindow Window, long DroppedInWindow, long LateSinceReset, long BeyondRetentionSinceReset)
{
    public bool IsPartial => DroppedInWindow != 0 || BeyondRetentionSinceReset != 0;
}
