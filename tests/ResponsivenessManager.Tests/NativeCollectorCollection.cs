using Microsoft.Diagnostics.Tracing.Session;
using ResponsivenessManager.Core.Collectors;

namespace ResponsivenessManager.Tests;

[CollectionDefinition("Native wait probes", DisableParallelization = true)]
public sealed class NativeCollectorCollection
{
    internal static void RequireUnusedRoutineSessions()
    {
        var sessions = TraceEventSession.GetActiveSessionNames();
        if (sessions.Contains(KernelTraceCollector.KernelSessionName) || sessions.Contains(KernelTraceCollector.PresentSessionName))
            throw new InvalidOperationException("Close the companion before running native routine-collector fixtures. Existing app sessions must not be restarted by a test.");
    }
}
