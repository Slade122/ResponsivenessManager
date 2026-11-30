using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;
using Microsoft.Win32.SafeHandles;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Recording;

namespace ResponsivenessManager.Core.ResourceMonitor;

public sealed record GpuResourceBreakdown(
    DateTime CapturedAt, IReadOnlyList<GpuResourceAmount> Amounts, bool Degraded, string Detail);

public sealed record GpuResourceAmount(string Category, ulong Bytes);

/// <summary>Short, PID-filtered observation of reported mappings, not physical GPU residency.</summary>
public static class GpuResourceCollector
{
    private const string Prefix = "ResponsivenessManager-GpuResources-";
    private const int MaximumEvents = 200_000;
    private const int MaximumMetadata = 65_536;
    private static readonly TimeSpan Duration = TimeSpan.FromSeconds(2);
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly Guid Umd = new("a688ee40-d8d9-4736-b6f9-6b74935ba3b1");
    private static readonly Guid D3d11 = new("db6f6ddb-ac77-4e88-8253-819df9bbf140");
    private static readonly Guid D3d12 = new("5d8087dd-3a9b-4f56-90df-49196cdc4f11");
    private static readonly ushort[] D3d11Events = [6, 7, 8, 12, 13, 14];
    private static readonly ushort[] D3d12Events = [72, 73, 74, 91, 92, 93];

    public static async Task<GpuResourceBreakdown> CollectAsync(ProcessIdentity identity, CancellationToken cancellation)
    {
        await Gate.WaitAsync(cancellation);
        try
        {
            return await Task.Run(() => Collect(identity, cancellation), CancellationToken.None);
        }
        finally { Gate.Release(); }
    }

    private static GpuResourceBreakdown Collect(ProcessIdentity identity, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (identity.ProcessId <= 0 || identity.CreateTime <= 0)
            throw new ArgumentException("A verified process identity is required.", nameof(identity));
        if (TraceEventSession.IsElevated() != true)
            throw new InvalidOperationException("GPU resource scanning requires administrator rights.");
        using var target = OpenProcess(0x1000, false, (uint)identity.ProcessId);
        if (target.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot open the selected process.");
        VerifyIdentity(target, identity);
        var recovery = SchedulerTraceRecovery.Recover(Prefix, "GPU resource");
        if (recovery.Errors.Count > 0) throw new InvalidOperationException(string.Join(" ", recovery.Errors));
        cancellation.ThrowIfCancellationRequested();
        using var activity = DiagnosticActivity.Enter();
        using var owner = Process.GetCurrentProcess();
        var name = SchedulerTraceRecovery.SessionName(Prefix, owner.Id, owner.StartTime.ToFileTime(), Guid.NewGuid());
        var properties = Properties(name);
        BitConverter.TryWriteBytes(properties.AsSpan(40), 1);
        BitConverter.TryWriteBytes(properties.AsSpan(44), 0x00020000);
        Guid.NewGuid().TryWriteBytes(properties.AsSpan(24, 16));
        BitConverter.TryWriteBytes(properties.AsSpan(48), 64);
        BitConverter.TryWriteBytes(properties.AsSpan(52), 64);
        BitConverter.TryWriteBytes(properties.AsSpan(56), 256);
        BitConverter.TryWriteBytes(properties.AsSpan(64), 0x00000100);
        BitConverter.TryWriteBytes(properties.AsSpan(68), 1);
        var error = StartTrace(out var handle, name, properties);
        if (error != 0) throw new Win32Exception(error, "Cannot start GPU resource trace.");

        TraceEventSession? reader = null;
        ETWTraceEventSource? source = null;
        Task? consumer = null;
        Exception? failure = null;
        var model = new GpuResourceMappings();
        var count = 0;
        var budgetReached = false;
        var placedHeaps = new HashSet<ulong>();
        var heaps = new HashSet<(ulong Heap, ulong Resource)>();
        var d3d12Resources = new HashSet<(ulong Resource, ulong Handle)>();
        TraceSessionStatistics? statistics = null;
        try
        {
            reader = new TraceEventSession(name, TraceEventSessionOptions.Attach) { StopOnDispose = false };
            source = reader.Source;
            var eventSource = source;
            bool Accept(TraceEvent data)
            {
                if (data.ProcessID != identity.ProcessId) { model.MarkIncomplete(); return false; }
                if (++count <= MaximumEvents) return true;
                budgetReached = true;
                model.MarkIncomplete();
                return false;
            }
            new RegisteredTraceEventParser(eventSource).All += data =>
            {
                var id = (int)data.ID;
                var is11 = data.ProviderGuid == D3d11 && id is 6 or 7 or 8 or 12 or 13 or 14;
                var is12 = data.ProviderGuid == D3d12 && id is 72 or 73 or 74 or 91 or 92 or 93;
                if ((!is11 && !is12) || !Accept(data)) return;
                if ((is11 && data.Version != 0) || (is12 && data.Version != (id is 72 or 73 or 74 ? 0 : 1)))
                {
                    model.MarkIncomplete();
                    return;
                }
                try
                {
                    ulong Field(string field)
                    {
                        var index = Array.IndexOf(data.PayloadNames, field);
                        if (index < 0) throw new InvalidOperationException($"GPU resource event lacks {field}.");
                        return Convert.ToUInt64(data.PayloadValue(index));
                    }
                    void Add<T>(HashSet<T> set, T value) where T : notnull
                    {
                        if (set.Contains(value)) return;
                        if (set.Count >= MaximumMetadata) { model.MarkIncomplete(); return; }
                        set.Add(value);
                    }
                    if (is11)
                    {
                        var resource = Field("hUMResource");
                        if (resource != 0)
                            model.ObserveResource(resource, id is 6 or 7 or 8 ? GpuResourceKind.Buffer : GpuResourceKind.Texture2D,
                                id is 7 or 13, id is 8 or 14);
                    }
                    else if (id is 72 or 73 or 74)
                    {
                        var heap = Field("pID3D12Heap");
                        var resource = Field("pID3D12ConjoinedResource");
                        if (heap != 0 && resource != 0) Add(heaps, (heap, resource));
                    }
                    else
                    {
                        var handle = Field("hUMResource");
                        var resource = Field("pID3D12Resource");
                        var heap = Field("pHeap");
                        var dimension = Field("Dimension");
                        if (heap != 0) Add(placedHeaps, heap);
                        if (resource != 0 && handle != 0) Add(d3d12Resources, (resource, handle));
                        if (heap == 0 && handle != 0 && dimension is 1 or 3)
                            model.ObserveResource(handle, dimension == 1 ? GpuResourceKind.D3d12Buffer : GpuResourceKind.D3d12Texture2D,
                                id == 92, id == 93);
                    }
                }
                catch (Exception exception) when (exception is FormatException or InvalidCastException or OverflowException or InvalidOperationException)
                {
                    model.MarkIncomplete();
                }
            };
            eventSource.AllEvents += data =>
            {
                if (data.ProviderGuid != Umd || !Accept(data)) return;
                unsafe
                {
                    model.ObserveMapping((int)data.ID, data.Version,
                        new ReadOnlySpan<byte>((void*)data.DataStart, data.EventDataLength));
                }
            };
            consumer = Task.Run(() => eventSource.Process());
            Enable(handle, Umd, identity.ProcessId, 1, 1, []);
            Enable(handle, D3d11, identity.ProcessId, 4, 1, D3d11Events);
            Enable(handle, D3d12, identity.ProcessId, 4, 1, D3d12Events);
            cancellation.ThrowIfCancellationRequested();
            VerifyIdentity(target, identity);
            Enable(handle, Umd, identity.ProcessId, 1, 2, []);
            Enable(handle, D3d11, identity.ProcessId, 4, 2, D3d11Events);
            Enable(handle, D3d12, identity.ProcessId, 4, 2, D3d12Events);
            cancellation.WaitHandle.WaitOne(Duration);
            cancellation.ThrowIfCancellationRequested();
            statistics = TraceSessionStatisticsReader.Read(name);
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        finally
        {
            try { Stop(handle); }
            catch (Exception exception) when (exception is Win32Exception)
            {
                failure = failure is null ? exception : new AggregateException("GPU trace and cleanup failed.", failure, exception);
            }
            if (consumer is not null)
            {
                try
                {
                    if (!consumer.Wait(TimeSpan.FromSeconds(5)))
                    {
                        source!.StopProcessing();
                        if (!consumer.Wait(TimeSpan.FromSeconds(2)))
                            throw new TimeoutException("GPU trace consumer did not stop.");
                    }
                }
                catch (Exception exception) when (exception is AggregateException or TimeoutException)
                {
                    failure = failure is null ? exception : new AggregateException("GPU trace and consumer failed.", failure, exception);
                }
            }
            if (reader is not null)
            {
                if (source is not null && source.EventsLost != 0) model.MarkIncomplete();
                reader.Dispose();
            }
        }
        if (failure is not null) throw failure;
        cancellation.ThrowIfCancellationRequested();
        VerifyIdentity(target, identity);
        if (statistics is null || statistics.Error is not null || statistics.EventsLost != 0 || statistics.RealTimeBuffersLost != 0)
            model.MarkIncomplete();
        ExcludeUncertainD3d12(model, placedHeaps, heaps, d3d12Resources);
        var amounts = model.Summarize().Select(item => new GpuResourceAmount(item.Kind switch
        {
            GpuResourceKind.Buffer => "D3D11 buffers",
            GpuResourceKind.Texture2D => "D3D11 2D textures",
            GpuResourceKind.D3d12Buffer => "D3D12 buffers",
            GpuResourceKind.D3d12Texture2D => "D3D12 2D textures",
            GpuResourceKind.Mixed => "Overlapping categories",
            _ => "Unclassified"
        }, item.Bytes)).ToArray();
        return new(DateTime.Now, amounts, model.Incomplete,
            budgetReached ? "Event budget reached." : model.Incomplete ? "Events or metadata were incomplete." : "Reported mappings.");
    }

    internal static void ExcludeUncertainD3d12(GpuResourceMappings model, IReadOnlySet<ulong> placedHeaps,
        IEnumerable<(ulong Heap, ulong Resource)> heaps, IEnumerable<(ulong Resource, ulong Handle)> resources)
    {
        if (model.Incomplete)
        {
            model.ExcludeD3d12Resources();
            return;
        }

        var heapResources = heaps.Where(item => placedHeaps.Contains(item.Heap)).Select(item => item.Resource).ToHashSet();
        foreach (var (resource, handle) in resources)
            if (heapResources.Contains(resource)) model.ExcludeResource(handle);
    }

    private static void VerifyIdentity(SafeProcessHandle process, ProcessIdentity identity)
    {
        if (!GetProcessTimes(process, out var created, out var exited, out _, out _) ||
            created != identity.CreateTime || exited != 0)
            throw new InvalidOperationException("The selected process exited or its PID was reused.");
    }

    private static unsafe void Enable(ulong trace, Guid provider, int pid, ulong keywords, uint operation, ReadOnlySpan<ushort> eventIds)
    {
        var filters = stackalloc EventFilter[2];
        filters[0] = new EventFilter { Pointer = (ulong)(nuint)(&pid), Size = sizeof(int), Type = 0x80000004 };
        var ids = stackalloc byte[4 + eventIds.Length * sizeof(ushort)];
        ids[0] = 1;
        ids[1] = 0;
        *(ushort*)(ids + 2) = checked((ushort)eventIds.Length);
        for (var index = 0; index < eventIds.Length; index++) *(ushort*)(ids + 4 + index * sizeof(ushort)) = eventIds[index];
        if (!eventIds.IsEmpty)
            filters[1] = new EventFilter { Pointer = (ulong)(nuint)ids, Size = (uint)(4 + eventIds.Length * sizeof(ushort)), Type = 0x80000200 };
        var parameters = new EnableParameters { Version = 2, Filters = (nint)filters, FilterCount = eventIds.IsEmpty ? 1u : 2u };
        var error = EnableTraceEx2(trace, in provider, operation, 5, keywords, 0, 5000, in parameters);
        if (error != 0) throw new Win32Exception(error, operation == 2 ? "GPU resource rundown failed." : "GPU provider enablement failed.");
    }

    private static void Stop(ulong handle)
    {
        var error = ControlTrace(handle, null, Properties(null), 1);
        if (error is not (0 or 4201)) throw new Win32Exception(error, "GPU resource trace cleanup failed.");
    }

    private static byte[] Properties(string? name)
    {
        var result = new byte[1144];
        BitConverter.TryWriteBytes(result.AsSpan(0), result.Length);
        BitConverter.TryWriteBytes(result.AsSpan(116), 120);
        if (name is not null) System.Text.Encoding.Unicode.GetBytes(name, result.AsSpan(120));
        return result;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EventFilter { public ulong Pointer; public uint Size, Type; }
    [StructLayout(LayoutKind.Sequential)]
    private struct EnableParameters
    {
        public uint Version, EnableProperty, ControlFlags;
        public Guid SourceId;
        public nint Filters;
        public uint FilterCount;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint processId);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("advapi32.dll", EntryPoint = "StartTraceW", CharSet = CharSet.Unicode)]
    private static extern int StartTrace(out ulong handle, string name, byte[] properties);
    [DllImport("advapi32.dll", EntryPoint = "ControlTraceW", CharSet = CharSet.Unicode)]
    private static extern int ControlTrace(ulong handle, string? name, byte[] properties, uint control);
    [DllImport("advapi32.dll")]
    private static extern int EnableTraceEx2(ulong handle, in Guid provider, uint control, byte level,
        ulong any, ulong all, uint timeout, in EnableParameters parameters);
}
