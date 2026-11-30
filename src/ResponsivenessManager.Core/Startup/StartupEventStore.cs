namespace ResponsivenessManager.Core.Startup;

internal sealed class StartupEventStore : IDisposable
{
    private const int DefaultChunkSize = 100_000;
    private readonly string directory;
    private readonly int chunkSize;
    private readonly List<(StartupCaptureTraceEvent Event, long Sequence)> pending = [];
    private readonly List<FileStream> streams = [];
    private long sequence;
    private bool completed;

    public StartupEventStore(string directory, int chunkSize = DefaultChunkSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkSize);
        this.directory = directory;
        this.chunkSize = chunkSize;
    }

    public double LastOffsetSeconds { get; private set; }
    public bool HasSamples { get; private set; }
    public bool HasDiskIo { get; private set; }
    public bool HasDiskIoStart { get; private set; }
    public bool HasScheduler { get; private set; }
    public bool HasHardFaults { get; private set; }

    public void Add(StartupCaptureTraceEvent item)
    {
        if (completed) throw new InvalidOperationException("The startup event store is already complete.");
        pending.Add((item, sequence++));
        LastOffsetSeconds = Math.Max(LastOffsetSeconds, item.OffsetSeconds);
        HasSamples |= item.Kind == StartupCaptureEventKind.Sample;
        HasDiskIo |= item.Kind == StartupCaptureEventKind.DiskIo;
        HasDiskIoStart |= item.Kind == StartupCaptureEventKind.DiskIoStart;
        HasScheduler |= item.Kind == StartupCaptureEventKind.ContextSwitch;
        HasHardFaults |= item.Kind == StartupCaptureEventKind.HardFault;
        if (pending.Count >= chunkSize) Flush();
    }

    public void Complete()
    {
        if (completed) return;
        Flush();
        completed = true;
    }

    private void Flush()
    {
        if (pending.Count == 0) return;
        pending.Sort((left, right) =>
        {
            var order = left.Event.OffsetSeconds.CompareTo(right.Event.OffsetSeconds);
            return order != 0 ? order : left.Sequence.CompareTo(right.Sequence);
        });
        var path = Path.Combine(directory, $".startup-events-{Guid.NewGuid():N}.tmp");
        var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete, 65536,
            FileOptions.SequentialScan | FileOptions.DeleteOnClose);
        streams.Add(stream);
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            foreach (var (item, index) in pending)
            {
                writer.Write(index);
                writer.Write((byte)item.Kind);
                writer.Write(item.OffsetSeconds);
                writer.Write(item.ProcessId);
                writer.Write(item.ParentProcessId);
                writer.Write(item.SessionId);
                writer.Write(item.ThreadId);
                writer.Write(item.ProcessorNumber);
                writer.Write(item.Image);
                writer.Write(item.ImageFileHint);
                writer.Write(item.CommandLine);
                writer.Write(item.CommandLineTruncated);
                writer.Write(item.UserSid is not null);
                if (item.UserSid is not null) writer.Write(item.UserSid);
                writer.Write(item.PresentAtTraceStart);
                writer.Write(item.IsWrite);
                writer.Write(item.RequestId);
                writer.Write(item.TransferBytes);
                writer.Write(item.DiskNumber);
                writer.Write(item.DiskServiceTimeMilliseconds);
                writer.Write(item.ExecutingDpc);
                writer.Write(item.ExecutingIsr);
                writer.Write(item.RelatedThreadId);
                writer.Write(item.RelatedProcessId);
                writer.Write(item.State);
                writer.Write(item.DurationMilliseconds);
                writer.Write(item.Name);
                writer.Write(item.Correlation);
            }
            writer.Flush();
        }
        pending.Clear();
    }

    public IEnumerable<StartupCaptureTraceEvent> ReadSorted(CancellationToken cancellationToken)
    {
        if (!completed) throw new InvalidOperationException("Complete the startup event store before reading it.");
        var readers = new List<BinaryReader>(streams.Count);
        var queue = new PriorityQueue<(StartupCaptureTraceEvent Event, long Sequence, int Reader), (double Offset, long Sequence)>();
        try
        {
            foreach (var stream in streams)
            {
                cancellationToken.ThrowIfCancellationRequested();
                stream.Position = 0;
                var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
                readers.Add(reader);
                if (Read(reader) is { } first)
                    queue.Enqueue((first.Event, first.Sequence, readers.Count - 1), (first.Event.OffsetSeconds, first.Sequence));
            }
            var count = 0;
            while (queue.TryDequeue(out var current, out _))
            {
                if ((count++ & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                yield return current.Event;
                if (Read(readers[current.Reader]) is { } next)
                    queue.Enqueue((next.Event, next.Sequence, current.Reader), (next.Event.OffsetSeconds, next.Sequence));
            }
        }
        finally
        {
            foreach (var reader in readers) reader.Dispose();
        }
    }

    private static (StartupCaptureTraceEvent Event, long Sequence)? Read(BinaryReader reader)
    {
        if (reader.BaseStream.Position == reader.BaseStream.Length) return null;
        var sequence = reader.ReadInt64();
        var kind = (StartupCaptureEventKind)reader.ReadByte();
        var offset = reader.ReadDouble();
        var process = reader.ReadInt32();
        var parent = reader.ReadInt32();
        var session = reader.ReadInt32();
        var thread = reader.ReadInt32();
        var processor = reader.ReadInt32();
        var image = reader.ReadString();
        var hint = reader.ReadString();
        var command = reader.ReadString();
        var commandTruncated = reader.ReadBoolean();
        var sid = reader.ReadBoolean() ? reader.ReadString() : null;
        return (new StartupCaptureTraceEvent
        {
            Kind = kind, OffsetSeconds = offset, ProcessId = process, ParentProcessId = parent, SessionId = session,
            ThreadId = thread, ProcessorNumber = processor, Image = image, ImageFileHint = hint, CommandLine = command,
            CommandLineTruncated = commandTruncated, UserSid = sid, PresentAtTraceStart = reader.ReadBoolean(),
            IsWrite = reader.ReadBoolean(), RequestId = reader.ReadUInt64(), TransferBytes = reader.ReadInt64(),
            DiskNumber = reader.ReadInt32(), DiskServiceTimeMilliseconds = reader.ReadDouble(),
            ExecutingDpc = reader.ReadBoolean(), ExecutingIsr = reader.ReadBoolean(),
            RelatedThreadId = reader.ReadInt32(), RelatedProcessId = reader.ReadInt32(),
            State = reader.ReadInt32(), DurationMilliseconds = reader.ReadDouble(), Name = reader.ReadString(),
            Correlation = reader.ReadString()
        }, sequence);
    }

    public void Dispose()
    {
        foreach (var stream in streams) stream.Dispose();
        streams.Clear();
        pending.Clear();
    }
}
