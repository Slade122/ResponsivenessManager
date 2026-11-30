using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Diagnostics.Tracing.Session;

namespace ResponsivenessManager.Core.Collectors;

internal sealed class FilterTraceSession : IDisposable
{
    private const int PropertiesSize = 120;
    private const int NameBytes = 1024;
    private const int ErrorInstanceNotFound = 4201;
    internal const string SessionPrefix = "ResponsivenessManager-Filter-";
    private ulong handle;

    public string Name { get; }
    public TraceEventSession Reader { get; }

    private FilterTraceSession(string name, ulong handle, TraceEventSession reader)
    {
        Name = name;
        this.handle = handle;
        Reader = reader;
    }

    public static FilterTraceSession Start()
    {
        var recovery = SchedulerTraceRecovery.Recover(SessionPrefix, "minifilter");
        if (recovery.Errors.Count > 0) throw new InvalidOperationException(string.Join(" ", recovery.Errors));
        using var owner = Process.GetCurrentProcess();
        var name = SchedulerTraceRecovery.SessionName(SessionPrefix, owner.Id, owner.StartTime.ToFileTime(), Guid.NewGuid());
        var properties = Properties(name);
        BitConverter.TryWriteBytes(properties.AsSpan(40), 1); // QPC clock
        BitConverter.TryWriteBytes(properties.AsSpan(44), 0x00020000); // WNODE_FLAG_TRACED_GUID
        Guid.NewGuid().TryWriteBytes(properties.AsSpan(24, 16));
        BitConverter.TryWriteBytes(properties.AsSpan(48), 64); // KB per buffer
        BitConverter.TryWriteBytes(properties.AsSpan(52), 2048);
        BitConverter.TryWriteBytes(properties.AsSpan(56), 2048);
        BitConverter.TryWriteBytes(properties.AsSpan(64), 0x02000100); // system logger, real-time
        BitConverter.TryWriteBytes(properties.AsSpan(68), 1);
        var error = StartTrace(out var handle, name, properties);
        if (error != 0) throw new Win32Exception(error, "Cannot start minifilter trace");
        try
        {
            var masks = new uint[8];
            masks[0] = 0x00000003; // process and thread lifetime for event identity
            masks[MinifilterEvents.GroupMaskIndex] = MinifilterEvents.GroupMaskBits;
            error = TraceSetInformation(handle, 4, masks, masks.Length * sizeof(uint));
            if (error != 0) throw new Win32Exception(error, "Cannot enable minifilter events");
            var actualMasks = new uint[8];
            error = TraceQueryInformation(handle, 4, actualMasks, actualMasks.Length * sizeof(uint), out _);
            if (error != 0) throw new Win32Exception(error, "Cannot verify minifilter events");
            if ((actualMasks[0] & masks[0]) != masks[0] ||
                (actualMasks[MinifilterEvents.GroupMaskIndex] & MinifilterEvents.GroupMaskBits) != MinifilterEvents.GroupMaskBits)
                throw new InvalidOperationException("Windows did not enable the requested minifilter trace groups.");
            var reader = new TraceEventSession(name, TraceEventSessionOptions.Attach) { StopOnDispose = false };
            return new FilterTraceSession(name, handle, reader);
        }
        catch (Exception startError)
        {
            try { Stop(handle); }
            catch (Win32Exception stopError) { throw new AggregateException("Minifilter trace startup and cleanup failed.", startError, stopError); }
            throw;
        }
    }

    public void Stop()
    {
        if (handle == 0) return;
        Stop(handle);
        handle = 0;
    }

    public void Dispose()
    {
        try { Stop(); }
        finally { Reader.Dispose(); }
    }

    private static void Stop(ulong traceHandle)
    {
        var error = ControlTrace(traceHandle, null, Properties(null), 1);
        if (error is not (0 or ErrorInstanceNotFound))
            throw new Win32Exception(error, "Cannot stop minifilter trace");
    }

    private static byte[] Properties(string? name)
    {
        var properties = new byte[PropertiesSize + NameBytes];
        BitConverter.TryWriteBytes(properties.AsSpan(0), properties.Length);
        BitConverter.TryWriteBytes(properties.AsSpan(116), PropertiesSize);
        if (name is not null) Encoding.Unicode.GetBytes(name, properties.AsSpan(PropertiesSize));
        return properties;
    }

    [DllImport("advapi32.dll", EntryPoint = "StartTraceW", CharSet = CharSet.Unicode)]
    private static extern int StartTrace(out ulong handle, string name, byte[] properties);

    [DllImport("advapi32.dll", EntryPoint = "ControlTraceW", CharSet = CharSet.Unicode)]
    private static extern int ControlTrace(ulong handle, string? name, byte[] properties, uint control);

    [DllImport("advapi32.dll")]
    private static extern int TraceSetInformation(ulong handle, int informationClass, uint[] information, int length);

    [DllImport("advapi32.dll")]
    private static extern int TraceQueryInformation(ulong handle, int informationClass, uint[] information, int length, out int returnLength);
}
