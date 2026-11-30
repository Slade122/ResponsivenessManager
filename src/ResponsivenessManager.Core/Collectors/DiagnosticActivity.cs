using System.Diagnostics;
using ResponsivenessManager.Core.Analysis;

namespace ResponsivenessManager.Core.Collectors;

internal static class DiagnosticActivity
{
    private static long generation;
    private static int active;
    private static long lastEnded;
    public static readonly long SettlingMilliseconds = FrameAnalysis.WindowTicks / TimeSpan.TicksPerMillisecond;

    public static long Generation => Interlocked.Read(ref generation);

    public static IDisposable Enter()
    {
        Interlocked.Increment(ref active);
        Interlocked.Increment(ref generation);
        return new Scope();
    }

    public static bool Since(ref long previous) => Since(ref previous, Stopwatch.GetTimestamp());

    internal static bool Since(ref long previous, long now)
    {
        var current = Generation;
        var ended = Interlocked.Read(ref lastEnded);
        var affected = Volatile.Read(ref active) > 0 || current != previous ||
            ended > 0 && (now - ended) * 1000.0 / Stopwatch.Frequency < SettlingMilliseconds;
        previous = current;
        return affected;
    }

    private sealed class Scope : IDisposable
    {
        private int disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            Interlocked.Exchange(ref lastEnded, Stopwatch.GetTimestamp());
            Interlocked.Increment(ref generation);
            Interlocked.Decrement(ref active);
        }
    }
}
