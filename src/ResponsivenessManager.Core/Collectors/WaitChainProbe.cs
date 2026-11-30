using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ResponsivenessManager.Core.Recording;

namespace ResponsivenessManager.Core.Collectors;

public sealed record WaitChainNode(uint Type, uint Status, uint ProcessId, uint ThreadId)
{
    public string TypeText => Type switch
    {
        1 => "Critical section", 2 => "Window message", 3 => "Mutex", 4 => "ALPC", 5 => "COM",
        6 => "Thread wait", 7 => "Process wait", 8 => "Thread", 9 => "COM activation",
        11 => "Socket I/O", 12 => "SMB I/O", _ => $"Unknown ({Type})",
    };
    public string StatusText => Status switch
    {
        1 => "No access", 2 => "Running", 3 => "Blocked", 4 => "PID only", 5 => "RPCSS PID only",
        6 => "Owned", 7 => "Not owned", 8 => "Abandoned", 9 => "Unknown", 10 => "Error", _ => $"Unknown ({Status})",
    };
}

public sealed record ThreadWaitChain(int ThreadId, bool Cycle, IReadOnlyList<WaitChainNode> Nodes, string? Error);
public sealed record WaitChainSnapshot(DateTime Time, ProcessIdentity Subject, IReadOnlyList<ThreadWaitChain> Threads,
    string? Limitation, int UiThreadId = 0)
{
    public UiProbeIdentity? UiProbe { get; init; }
}

/// <summary>On-demand current-state inspection, not a trace of the earlier incident.</summary>
public static class WaitChainProbe
{
    public const int MaximumThreads = 16;
    public const int MaximumNodes = 16;
    private static readonly SemaphoreSlim gate = new(1, 1);

    public static async Task<WaitChainSnapshot> CollectAsync(ProcessIdentity subject, int preferredThreadId = 0,
        UiProbeIdentity? uiProbe = null)
        => await CollectBoundedAsync(subject, preferredThreadId, uiOnly: false, uiProbe);

    public static async Task<WaitChainSnapshot> CollectUiAsync(ProcessIdentity subject, UiProbeIdentity? uiProbe = null)
        => await CollectBoundedAsync(subject, 0, uiOnly: true, uiProbe);

    public static async Task<ThreadDependencyEvidence> CollectThreadAsync(EventThreadIdentity identity)
    {
        if (!EventLogEvidence.ValidIdentity(identity)) throw new ArgumentException("An original process/thread lifetime is required.", nameof(identity));
        if (!await gate.WaitAsync(0))
        {
            var now = EventClock.Now;
            return new(identity, now, now, new(identity.ThreadId, false, [], "A native wait inspection is still finishing."), [],
                "No automatic probe was started; the shared native inspection gate was busy.");
        }
        var work = Task.Run(() =>
        {
            using var activity = DiagnosticActivity.Enter();
            var start = EventClock.Now;
            try
            {
                if (RollingEventHistory.Verify(identity.Subject, identity.ThreadId) != identity)
                    throw new InvalidOperationException("The measured thread exited or its lifetime changed. No worker or main-window substitution was used.");
                var startFileTime = DateTime.UtcNow.ToFileTimeUtc();
                var session = OpenThreadWaitChainSession(0, 0);
                if (session == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
                ThreadWaitChain chain;
                try { chain = ReadThread(session, identity.Subject.ProcessId, identity.ThreadId); }
                finally { CloseThreadWaitChainSession(session); }
                if (RollingEventHistory.Verify(identity.Subject, identity.ThreadId) != identity)
                    throw new InvalidOperationException("The measured thread changed lifetime during its dependency check; the returned chain was rejected.");
                var owners = new List<EventThreadIdentity>();
                foreach (var node in chain.Nodes.Where(node => node.Type == 8 && node.ProcessId > 0 && node.ThreadId > 0 &&
                    (node.ProcessId != identity.Subject.ProcessId || node.ThreadId != identity.ThreadId)))
                {
                    try
                    {
                        using var owner = Process.GetProcessById((int)node.ProcessId);
                        var subject = new ProcessIdentity(owner.Id, owner.StartTime.ToFileTime(), owner.ProcessName + ".exe");
                        if (RollingEventHistory.Verify(subject, (int)node.ThreadId) is { } verified && verified.ThreadCreated <= startFileTime)
                            owners.Add(verified);
                    }
                    catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or Win32Exception)
                    {
                        Trace.WriteLine($"Automatic wait owner verification unavailable for PID {node.ProcessId}: {exception.Message}");
                    }
                }
                return new ThreadDependencyEvidence(identity, start, EventClock.Now, chain, owners,
                    "Live follow-up of the original thread. Its current wait may differ from the recorded incident. " +
                    "Names are shown only after checking process and thread start times. " +
                    "No COM callbacks, lock names, stacks or GPU-fence ownership were collected.");
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or Win32Exception)
            {
                Trace.WriteLine($"Automatic thread dependency inspection unavailable: {exception}");
                return new(identity, start, EventClock.Now, new(identity.ThreadId, false, [], exception.Message), [],
                    "Automatic dependency inspection unavailable; no substitute thread was inspected.");
            }
            finally { gate.Release(); }
        });
        try { return await work.WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (TimeoutException)
        {
            var now = EventClock.Now;
            return new(identity, now, now, new(identity.ThreadId, false, [], "Three-second dependency inspection budget exhausted."), [],
                "The native call may still be finishing. The shared native gate prevents another inspection until it returns.");
        }
    }

    private static async Task<WaitChainSnapshot> CollectBoundedAsync(ProcessIdentity subject, int preferredThreadId,
        bool uiOnly, UiProbeIdentity? uiProbe)
    {
        if (uiProbe is { IsValid: false }) throw new ArgumentException("A valid measured UI window/thread is required.", nameof(uiProbe));
        if (!await gate.WaitAsync(0))
        {
            throw new InvalidOperationException("A native wait inspection is still finishing. No second inspection was started.");
        }

        using var stop = new CancellationTokenSource();
        var token = stop.Token;
        var work = Task.Run(() =>
        {
            using var activity = DiagnosticActivity.Enter();
            try
            {
                return Collect(subject, preferredThreadId, token, uiOnly, uiProbe);
            }
            finally
            {
                gate.Release();
            }
        });
        try
        {
            return await work.WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (TimeoutException)
        {
            stop.Cancel();
            return new(DateTime.Now, subject, [], "Three-second UI budget exhausted. A native call may still be finishing; no further inspection can start until it returns.");
        }
    }

    private static WaitChainSnapshot Collect(ProcessIdentity subject, int preferredThreadId, CancellationToken stop,
        bool uiOnly, UiProbeIdentity? uiProbe)
    {
        var timer = Stopwatch.StartNew();
        try
        {
            using var process = Process.GetProcessById(subject.ProcessId);
            VerifyIdentity(process, subject);
            var available = process.Threads.Cast<ProcessThread>().Select(thread => thread.Id).ToHashSet();
            var window = uiProbe is { } selected ? new nint(selected.WindowHandle) : process.MainWindowHandle;
            var nativeThread = (int)NativeMethods.GetWindowThreadProcessId(window, out var windowOwner);
            var windowThread = windowOwner == subject.ProcessId ? nativeThread : 0;
            if (uiProbe is not null && (windowThread != uiProbe.ThreadId || !available.Contains(windowThread)))
                return new(DateTime.Now, subject, [], "The measured UI window exited or changed thread/owner. No main window or worker was substituted.");
            var context = windowThread > 0 ? new UiProbeIdentity(window.ToInt64(), windowThread) : null;
            if (uiOnly && (windowThread == 0 || !available.Contains(windowThread)))
                return new(DateTime.Now, subject, [], "The original app has no identifiable current main-window UI thread. No worker was substituted.");
            var selectedThreads = (uiOnly || uiProbe is not null ? [windowThread] : new[] { windowThread, preferredThreadId }.Concat(available))
                .Where(id => id > 0 && available.Contains(id)).Distinct().Take(MaximumThreads).ToArray();
            var session = OpenThreadWaitChainSession(0, 0);
            if (session == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
            var chains = new List<ThreadWaitChain>();
            try
            {
                foreach (var threadId in selectedThreads)
                {
                    if (stop.IsCancellationRequested || timer.Elapsed.TotalSeconds >= 2) break;
                    chains.Add(ReadThread(session, subject.ProcessId, threadId));
                }
            }
            finally
            {
                CloseThreadWaitChainSession(session);
            }

            VerifyIdentity(process, subject);
            if (context is not null && ((int)NativeMethods.GetWindowThreadProcessId(window, out var currentOwner) != windowThread ||
                currentOwner != subject.ProcessId))
                return new(DateTime.Now, subject, [], "The selected UI window exited or changed thread/owner while reading waits; its chains were rejected.");
            return new(DateTime.Now, subject, chains,
                (uiProbe is not null ? $"Inspected {chains.Count} measured-window UI thread; main-window/worker substitution was not allowed. " :
                    uiOnly ? $"Inspected {chains.Count} main-window UI thread; workers were excluded. " :
                    $"Inspected {chains.Count} of {available.Count} threads (limit 16); UI and busiest sampled thread are prioritized when available. ") +
                "\nCurrent wait only; single nodes may mean running or an unsupported wait.\n" +
                "No COM callbacks, stacks or wait history; downstream PIDs are not lifetime-verified. " +
                (chains.Count < selectedThreads.Length ? "Collection budget exhausted; remaining threads were not inspected." : ""), windowThread)
                { UiProbe = context };
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or Win32Exception)
        {
            Trace.WriteLine($"Wait inspection failed for PID {subject.ProcessId}: {exception}");
            return new(DateTime.Now, subject, [], $"Wait inspection unavailable: {exception.Message}");
        }
    }

    private static void VerifyIdentity(Process process, ProcessIdentity subject)
    {
        if (process.HasExited || process.StartTime.ToFileTime() != subject.CreateTime)
        {
            throw new InvalidOperationException("The original process has exited or its PID was reused.");
        }
    }

    private static unsafe ThreadWaitChain ReadThread(nint session, int processId, int threadId)
    {
        var thread = OpenThread(0x0800, false, (uint)threadId);
        if (thread == 0) return new(threadId, false, [], new Win32Exception(Marshal.GetLastPInvokeError()).Message);
        try
        {
            if (GetProcessIdOfThread(thread) != processId)
            {
                return new(threadId, false, [], "Thread exited or changed owner; no chain was attributed.");
            }

            var nodes = stackalloc NativeNode[MaximumNodes];
            new Span<NativeNode>(nodes, MaximumNodes).Clear();
            uint count = MaximumNodes;
            var ok = GetThreadWaitChain(session, 0, 0x1 | 0x4, (uint)threadId, ref count, nodes, out var cycle);
            var error = ok ? 0 : Marshal.GetLastPInvokeError();
            var partial = error is 234 or 565;
            var result = new List<WaitChainNode>();
            if (ok || partial)
            {
                for (var index = 0; index < Math.Min(count, MaximumNodes); index++)
                {
                    var node = nodes[index];
                    result.Add(new(node.Type, node.Status, node.Type == 8 ? node.ProcessId : 0, node.Type == 8 ? node.ThreadId : 0));
                }
            }
            return new(threadId, (ok || partial) && cycle, result, ok ? null : $"Win32 {error}: {new Win32Exception(error).Message}" + (partial ? " Partial chain only." : ""));
        }
        finally
        {
            CloseHandle(thread);
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 280)]
    internal struct NativeNode
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(4)] public uint Status;
        [FieldOffset(8)] public uint ProcessId;
        [FieldOffset(12)] public uint ThreadId;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern nint OpenThreadWaitChainSession(uint flags, nint callback);
    [DllImport("advapi32.dll")]
    private static extern void CloseThreadWaitChainSession(nint session);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool GetThreadWaitChain(nint session, nuint context, uint flags, uint threadId,
        ref uint count, NativeNode* nodes, [MarshalAs(UnmanagedType.Bool)] out bool cycle);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenThread(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint id);
    [DllImport("kernel32.dll")]
    private static extern uint GetProcessIdOfThread(nint thread);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);
}
