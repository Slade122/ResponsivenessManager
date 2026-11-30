using System.Diagnostics;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;

namespace ResponsivenessManager.Core.Collectors;

public readonly record struct MouseTimingClick(long Counter, uint MessageTime);
internal readonly record struct MouseTimingQueue(long Counter, uint ReadyTime);

public sealed class MouseInputTiming : IDisposable
{
    private static readonly Guid Win32k = new("8c416c79-d49b-4f01-a467-e56d3aa8234c");
    private const int MouseReadStop = 73;
    private const int QueueInputMessage = 88;
    private const int EventBudget = 250_000;
    private readonly List<long> reads = [];
    private readonly List<MouseTimingQueue> queues = [];
    private readonly TraceEventSession session;
    private readonly ETWTraceEventSource source;
    private readonly Task reader;
    private int observed;
    private readonly long started;

    public MouseInputTiming(nint target)
    {
        ArgumentOutOfRangeException.ThrowIfZero(target);
        session = new TraceEventSession($"RM-MouseTiming-{Guid.NewGuid():N}", TraceEventSessionOptions.NoRestartOnCreate)
        {
            BufferSizeMB = 8,
            StopOnDispose = true,
        };
        try
        {
            source = session.Source;
            var parser = new RegisteredTraceEventParser(source);
            parser.All += entry =>
            {
                if (entry.ProviderGuid != Win32k || entry.Version != 0 || ++observed > EventBudget)
                    return;
                switch ((int)entry.ID)
                {
                    case MouseReadStop when entry.PayloadByName("DeviceType") is int and 0:
                        reads.Add(Counter(entry));
                        break;
                    case QueueInputMessage when Unsigned(entry.PayloadByName("hwnd")) == unchecked((ulong)(nuint)target) &&
                        Unsigned(entry.PayloadByName("inputReadyTimeMs")) is > 0 and <= uint.MaxValue and var ready:
                        queues.Add(new(Counter(entry), (uint)ready));
                        break;
                }
            };
            session.EnableProvider(Win32k, TraceEventLevel.Informational, 0x40C00000,
                new TraceEventProviderOptions { EventIDsToEnable = [MouseReadStop, QueueInputMessage] });
            started = Stopwatch.GetTimestamp();
            reader = Task.Factory.StartNew(() => source.Process(), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    public async Task<IReadOnlyList<double>> FinishAsync(IReadOnlyList<MouseTimingClick> clicks)
    {
        bool endedEarly = reader.IsCompleted;
        var lost = session.EventsLost;
        session.Stop();
        await reader.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        if (endedEarly || lost > 0 || source.EventsLost > 0 || observed > EventBudget)
            throw new InvalidOperationException("The input trace ended early, lost events, or reached its event limit. No estimate was retained.");
        return Pair(clicks, queues, reads, started, Stopwatch.Frequency);
    }

    public void Dispose() => session.Dispose();

    internal static IReadOnlyList<double> Pair(IReadOnlyList<MouseTimingClick> clicks, IReadOnlyList<MouseTimingQueue> queues,
        IReadOnlyList<long> reads, long started, long frequency)
    {
        var candidates = new List<(long Read, long Queue)>(clicks.Count);
        long window = frequency / 40;
        foreach (var click in clicks)
        {
            if (click.MessageTime == 0 || clicks.Count(other => other.MessageTime == click.MessageTime) != 1)
                continue;
            var matchingQueues = queues.Where(item => item.ReadyTime == click.MessageTime &&
                item.Counter <= click.Counter && item.Counter >= click.Counter - window).Take(2).ToArray();
            if (matchingQueues.Length != 1)
                continue;
            long queued = matchingQueues[0].Counter;
            long earliestRead = queued - window;
            if (earliestRead < started)
                continue;
            var matchingReads = reads.Where(read => read >= earliestRead && read <= queued).Take(2).ToArray();
            if (matchingReads.Length == 1)
                candidates.Add((matchingReads[0], queued));
        }
        return candidates.GroupBy(item => item.Read).Where(matches => matches.Count() == 1)
            .Select(matches => matches.Single()).Select(item => (item.Queue - item.Read) * 1000d / frequency).ToArray();
    }

    private static ulong? Unsigned(object? value) => value switch
    {
        ulong number => number,
        long number => unchecked((ulong)number),
        uint number => number,
        int number => unchecked((uint)number),
        UIntPtr pointer => pointer.ToUInt64(),
        IntPtr pointer => unchecked((ulong)(nuint)pointer),
        _ => null
    };

#pragma warning disable CS0618 // The ETW events and the window messages must share the same QPC clock.
    private static long Counter(TraceEvent entry) => entry.TimeStampQPC;
#pragma warning restore CS0618
}
