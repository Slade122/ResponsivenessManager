using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using ResponsivenessManager.Core.Recording;

namespace ResponsivenessManager.Core.ResourceMonitor;

public enum ProcessDumpKind
{
    Triage,
    Heap,
    FullMemory
}

/// <summary>Writes a live process dump without launching a helper or creating a process snapshot.</summary>
public static class ProcessDump
{
    [Flags]
    private enum DumpFlags : uint
    {
        DataSegments = 0x00000001,
        FullMemory = 0x00000002,
        HandleData = 0x00000004,
        UnloadedModules = 0x00000020,
        ProcessThreadData = 0x00000100,
        PrivateReadWriteMemory = 0x00000200,
        FullMemoryInfo = 0x00000800,
        ThreadInfo = 0x00001000,
        PrivateWriteCopyMemory = 0x00010000
    }

    public static async Task CaptureAsync(ProcessIdentity identity, ProcessDumpKind kind, string destination,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (identity.ProcessId == Environment.ProcessId)
            throw new InvalidOperationException("The inspector cannot safely dump its own process.");
        if (identity.ProcessId <= 0 || identity.CreateTime <= 0)
            throw new ArgumentException("A valid process identity is required.", nameof(identity));
        if (!Path.IsPathFullyQualified(destination))
            throw new ArgumentException("An absolute dump path is required.", nameof(destination));

        var flags = kind switch
        {
            ProcessDumpKind.Triage => DumpFlags.ThreadInfo | DumpFlags.UnloadedModules,
            ProcessDumpKind.Heap => DumpFlags.DataSegments | DumpFlags.HandleData | DumpFlags.UnloadedModules |
                DumpFlags.ProcessThreadData | DumpFlags.PrivateReadWriteMemory | DumpFlags.FullMemoryInfo |
                DumpFlags.ThreadInfo | DumpFlags.PrivateWriteCopyMemory,
            ProcessDumpKind.FullMemory => DumpFlags.FullMemory | DumpFlags.HandleData | DumpFlags.UnloadedModules |
                DumpFlags.ProcessThreadData | DumpFlags.FullMemoryInfo | DumpFlags.ThreadInfo,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        await InspectorSymbols.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(() => Capture(identity, flags, destination, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally { InspectorSymbols.Gate.Release(); }
    }

    private static void Capture(ProcessIdentity identity, DumpFlags flags, string destination, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var access = 0x0410u | ((flags & DumpFlags.HandleData) != 0 ? 0x0040u : 0u);
        using var process = OpenProcess(access, false, (uint)identity.ProcessId);
        if (process.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot open the selected process.");
        if (!GetProcessTimes(process, out var created, out var exited, out _, out _) ||
            created != identity.CreateTime || exited != 0)
            throw new InvalidOperationException("The process exited or its PID was reused; no dump was created.");

        var directory = Path.GetDirectoryName(destination)!;
        var temporary = Path.Combine(directory, $".responsiveness-dump-{Guid.NewGuid():N}.partial");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                DumpCallback callback = (_, input, output) =>
                {
                    var type = Marshal.ReadInt32(input, IntPtr.Size == 8 ? 16 : 8);
                    if (type == 6)
                    {
                        Marshal.WriteInt32(output, 0, 1);
                        Marshal.WriteInt32(output, 4, token.IsCancellationRequested ? 1 : 0);
                    }
                    return type is not (5 or 14);
                };
                var callbacks = new CallbackInformation { Routine = Marshal.GetFunctionPointerForDelegate(callback) };
                if (!MiniDumpWriteDump(process, (uint)identity.ProcessId, file.SafeFileHandle, flags, 0, 0, ref callbacks))
                {
                    var error = Marshal.GetLastWin32Error();
                    token.ThrowIfCancellationRequested();
                    throw new Win32Exception(error, $"Dump capture failed (HRESULT 0x{error:X8}).");
                }
                GC.KeepAlive(callback);
                token.ThrowIfCancellationRequested();
                file.Flush(true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, destination, true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool DumpCallback(nint parameter, nint input, nint output);

    [StructLayout(LayoutKind.Sequential)]
    private struct CallbackInformation
    {
        public nint Routine;
        public nint Parameter;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint id);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit,
        out long kernel, out long user);

    [DllImport("dbghelp.dll", SetLastError = true)]
    private static extern bool MiniDumpWriteDump(SafeProcessHandle process, uint processId, SafeFileHandle file,
        DumpFlags flags, nint exception, nint userStreams, ref CallbackInformation callback);
}
