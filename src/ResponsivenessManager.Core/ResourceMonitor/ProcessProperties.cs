using System.Runtime.InteropServices;
using System.Text;
using ResponsivenessManager.Core.Recording;

namespace ResponsivenessManager.Core.ResourceMonitor;

public enum ProcessPropertyStatus
{
    Complete,
    Partial,
    AccessDenied,
    IdentityMismatch,
    Unavailable,
}

public sealed record ProcessPropertyResult<T>(
    IReadOnlyList<T> Items,
    ProcessPropertyStatus Status,
    string Detail);

public sealed record ProcessEnvironmentVariable(string Name, string Value);

public sealed record HostedWindowsService(string Name, string DisplayName, string State);

/// <summary>On-demand, read-only process properties. Environment values can contain secrets.</summary>
public static class ProcessProperties
{
    private const uint QueryLimitedInformation = 0x1000;
    private const uint VmRead = 0x0010;
    private const int MaximumEnvironmentBytes = 1024 * 1024;
    private const int MaximumEnvironmentVariables = 4096;
    private const int MaximumServices = 16384;
    private const int InitialServiceBufferBytes = 64 * 1024;
    private const int MaximumServiceBufferBytes = 4 * 1024 * 1024;
    private const int ErrorAccessDenied = 5;
    private const int ErrorMoreData = 234;
    private const uint ServiceWin32 = 0x30;
    private const uint ServiceStateAll = 0x3;
    private const uint ScManagerEnumerateService = 0x0004;

    /// <summary>
    /// Reads the target's environment block. Returned values are sensitive and must not be logged or exported.
    /// The process identity is checked before and after reading, and the read is capped at one MB.
    /// </summary>
    public static ProcessPropertyResult<ProcessEnvironmentVariable> CollectEnvironment(
        ProcessIdentity identity, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var process = OpenProcess(QueryLimitedInformation | VmRead, false, (uint)identity.ProcessId);
        if (process.IsInvalid)
            return Failure<ProcessEnvironmentVariable>(OpenErrorStatus(), "Cannot open process for environment read.");
        if (!HasIdentity(process, identity))
            return Failure<ProcessEnvironmentVariable>(ProcessPropertyStatus.IdentityMismatch, "Process exited or its PID identity changed.");

        var pebResult = TryEnvironmentAddress(process, out var environment, out var detail);
        if (pebResult != ProcessPropertyStatus.Complete)
            return Finish(process, identity, Array.Empty<ProcessEnvironmentVariable>(), pebResult, detail);

        cancellationToken.ThrowIfCancellationRequested();
        var buffer = new byte[MaximumEnvironmentBytes];
        var (bytesRead, terminated, error) = ReadEnvironmentBlock(process, environment, buffer, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (bytesRead == 0)
        {
            var status = error == ErrorAccessDenied ? ProcessPropertyStatus.AccessDenied : ProcessPropertyStatus.Unavailable;
            return Finish(process, identity, Array.Empty<ProcessEnvironmentVariable>(), status,
                error == 0 ? "Environment block is empty or unavailable." : $"Environment read failed (Windows error {error}).");
        }

        var parsed = ParseEnvironmentBuffer(buffer.AsSpan(0, bytesRead), terminated);
        var finalStatus = parsed.Status;
        var finalDetail = parsed.Status == ProcessPropertyStatus.Complete
            ? "Environment read completed; values may be sensitive."
            : $"Environment read was partial: {parsed.StatusDetail}";
        if (!terminated && error != 0)
        {
            finalStatus = error == ErrorAccessDenied ? ProcessPropertyStatus.AccessDenied : ProcessPropertyStatus.Partial;
            finalDetail = $"Environment read was partial (Windows error {error}); values may be sensitive.";
        }

        return Finish(process, identity, parsed.Items, finalStatus, finalDetail);
    }

    internal static (int BytesRead, bool Terminated, int Error) ReadEnvironmentBlock(
        Microsoft.Win32.SafeHandles.SafeProcessHandle process, nint address, byte[] buffer,
        CancellationToken cancellationToken)
    {
        var pageSize = Environment.SystemPageSize;
        var page = new byte[pageSize];
        var total = 0;
        var previousNull = false;
        while (total < buffer.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var currentAddress = address + total;
            var pageRemaining = pageSize - (int)((nuint)currentAddress % (nuint)pageSize);
            var requested = Math.Min(pageRemaining, buffer.Length - total);
            var success = ReadProcessMemory(process, currentAddress, page, (nuint)requested, out var read);
            var error = success ? 0 : Marshal.GetLastWin32Error();
            var count = checked((int)read);
            Buffer.BlockCopy(page, 0, buffer, total, count);
            var end = total + count;
            // Stop at the block terminator instead of probing unrelated/unreadable memory beyond it.
            for (var index = total & ~1; index + 1 < end; index += sizeof(char))
            {
                var isNull = buffer[index] == 0 && buffer[index + 1] == 0;
                if (previousNull && isNull)
                    return (index + sizeof(char), true, 0);
                previousNull = isNull;
            }

            total = end;
            if (!success || count != requested)
                return (total, false, error);
        }
        return (total, false, 0);
    }

    /// <summary>Returns services currently hosted by the identified process. Does not control services.</summary>
    public static ProcessPropertyResult<HostedWindowsService> CollectHostedServices(
        ProcessIdentity identity, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var process = OpenProcess(QueryLimitedInformation, false, (uint)identity.ProcessId);
        if (process.IsInvalid)
            return Failure<HostedWindowsService>(OpenErrorStatus(), "Cannot open process for identity verification.");
        if (!HasIdentity(process, identity))
            return Failure<HostedWindowsService>(ProcessPropertyStatus.IdentityMismatch, "Process exited or its PID identity changed.");

        var manager = OpenSCManagerW(null, null, ScManagerEnumerateService);
        if (manager == 0)
        {
            var error = Marshal.GetLastWin32Error();
            return Finish(process, identity, Array.Empty<HostedWindowsService>(),
                error == ErrorAccessDenied ? ProcessPropertyStatus.AccessDenied : ProcessPropertyStatus.Unavailable,
                $"Service enumeration unavailable (Windows error {error}).");
        }

        var services = new List<HostedWindowsService>();
        var status = ProcessPropertyStatus.Complete;
        var detail = "Hosted services read from the Windows service manager.";
        try
        {
            var bufferSize = InitialServiceBufferBytes;
            uint resume = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var buffer = Marshal.AllocHGlobal(bufferSize);
                try
                {
                    var success = EnumServicesStatusExW(manager, 0, ServiceWin32, ServiceStateAll,
                        buffer, (uint)bufferSize, out var needed, out var returned, ref resume, null);
                    var error = success ? 0 : Marshal.GetLastWin32Error();
                    var recordSize = Marshal.SizeOf<EnumServiceStatusProcess>();
                    for (var index = 0; index < returned; index++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var entry = Marshal.PtrToStructure<EnumServiceStatusProcess>(buffer + index * recordSize);
                        if (entry.Status.ProcessId != identity.ProcessId)
                            continue;
                        if (services.Count == MaximumServices)
                        {
                            status = ProcessPropertyStatus.Partial;
                            detail = "Hosted service list exceeded its item limit.";
                            break;
                        }

                        var name = ReadBoundedServiceString(entry.ServiceName, 256);
                        var displayName = ReadBoundedServiceString(entry.DisplayName, 256);
                        services.Add(new(name.Value, displayName.Value, ServiceStateName(entry.Status.CurrentState)));
                        if (name.Truncated || displayName.Truncated)
                        {
                            status = ProcessPropertyStatus.Partial;
                            detail = "A service name exceeded its bounded read limit.";
                        }
                    }

                    if (status == ProcessPropertyStatus.Partial || success)
                        break;
                    if (error != ErrorMoreData)
                    {
                        status = error == ErrorAccessDenied ? ProcessPropertyStatus.AccessDenied : ProcessPropertyStatus.Unavailable;
                        detail = $"Service enumeration failed (Windows error {error}).";
                        break;
                    }

                    if (bufferSize >= MaximumServiceBufferBytes)
                    {
                        status = ProcessPropertyStatus.Partial;
                        detail = "Service list exceeded its four-MB read limit.";
                        break;
                    }

                    bufferSize = (int)Math.Min(MaximumServiceBufferBytes,
                        Math.Max((long)bufferSize * 2, needed));
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
        }
        finally
        {
            _ = CloseServiceHandle(manager);
        }

        return Finish(process, identity, services, status, detail);
    }

    internal static (IReadOnlyList<ProcessEnvironmentVariable> Items, ProcessPropertyStatus Status, string StatusDetail)
        ParseEnvironmentBuffer(ReadOnlySpan<byte> bytes, bool completeRead)
    {
        var evenLength = bytes.Length & ~1;
        var chars = new char[evenLength / sizeof(char)];
        Encoding.Unicode.GetChars(bytes[..evenLength], chars);
        var variables = new List<ProcessEnvironmentVariable>();
        var start = 0;
        var terminated = false;
        var partial = !completeRead || evenLength != bytes.Length;
        while (start < chars.Length)
        {
            var end = Array.IndexOf(chars, '\0', start);
            if (end < 0)
                break;
            if (end == start)
            {
                terminated = true;
                break;
            }

            var separator = Array.IndexOf(chars, '=', start, end - start);
            if (separator <= start && chars[start] == '=')
                separator = Array.IndexOf(chars, '=', start + 1, end - start - 1);
            if (separator <= start)
            {
                partial = true;
            }
            else
            {
                variables.Add(new(new string(chars, start, separator - start),
                    new string(chars, separator + 1, end - separator - 1)));
                if (variables.Count == MaximumEnvironmentVariables)
                {
                    partial = true;
                    break;
                }
            }

            start = end + 1;
        }

        if (!terminated)
            partial = true;
        return (variables, partial ? ProcessPropertyStatus.Partial : ProcessPropertyStatus.Complete,
            partial ? "The bounded environment block was incomplete or contained skipped entries." : "");
    }

    private static ProcessPropertyResult<T> Finish<T>(Microsoft.Win32.SafeHandles.SafeProcessHandle process,
        ProcessIdentity identity, IReadOnlyList<T> items, ProcessPropertyStatus status, string detail)
    {
        if (!HasIdentity(process, identity))
            return Failure<T>(ProcessPropertyStatus.IdentityMismatch, "Process exited or its PID identity changed while collecting.");
        return new(items, status, detail);
    }

    private static ProcessPropertyResult<T> Failure<T>(ProcessPropertyStatus status, string detail) =>
        new(Array.Empty<T>(), status, detail);

    private static ProcessPropertyStatus OpenErrorStatus() =>
        Marshal.GetLastWin32Error() == ErrorAccessDenied ? ProcessPropertyStatus.AccessDenied : ProcessPropertyStatus.Unavailable;

    private static bool HasIdentity(Microsoft.Win32.SafeHandles.SafeProcessHandle process, ProcessIdentity identity) =>
        GetProcessTimes(process, out var created, out var exited, out _, out _) &&
        created == identity.CreateTime && exited == 0;

    private static ProcessPropertyStatus TryEnvironmentAddress(Microsoft.Win32.SafeHandles.SafeProcessHandle process,
        out nint environment, out string detail)
    {
        environment = 0;
        detail = "Process environment is unavailable.";
        if (!IsWow64Process2(process, out var processMachine, out _))
        {
            var error = Marshal.GetLastWin32Error();
            return error == ErrorAccessDenied ? ProcessPropertyStatus.AccessDenied : ProcessPropertyStatus.Unavailable;
        }

        var is32BitTarget = processMachine != 0;
        if (!is32BitTarget && IntPtr.Size != 8)
        {
            detail = "A 32-bit collector cannot safely read a 64-bit process environment.";
            return ProcessPropertyStatus.Unavailable;
        }

        nint peb;
        if (is32BitTarget)
        {
            if (NtQueryInformationProcess(process, 26, out nuint wow64Peb, (uint)IntPtr.Size, out _) != 0 || wow64Peb == 0)
                return ProcessPropertyStatus.Unavailable;
            peb = (nint)wow64Peb;
        }
        else
        {
            var info = new ProcessBasicInformation();
            if (NtQueryInformationProcess(process, 0, ref info,
                    (uint)Marshal.SizeOf<ProcessBasicInformation>(), out _) != 0 || info.PebBaseAddress == 0)
                return ProcessPropertyStatus.Unavailable;
            peb = info.PebBaseAddress;
        }

        var processParametersOffset = is32BitTarget ? 0x10 : 0x20;
        var environmentOffset = is32BitTarget ? 0x48 : 0x80;
        if (!ReadPointer(process, peb + processParametersOffset, is32BitTarget, out var processParameters) ||
            processParameters == 0 ||
            !ReadPointer(process, processParameters + environmentOffset, is32BitTarget, out environment) ||
            environment == 0)
        {
            var error = Marshal.GetLastWin32Error();
            detail = $"Process environment pointer could not be read (Windows error {error}).";
            return error == ErrorAccessDenied ? ProcessPropertyStatus.AccessDenied : ProcessPropertyStatus.Unavailable;
        }

        detail = "";
        return ProcessPropertyStatus.Complete;
    }

    private static bool ReadPointer(Microsoft.Win32.SafeHandles.SafeProcessHandle process, nint address,
        bool is32BitTarget, out nint value)
    {
        value = 0;
        if (is32BitTarget)
        {
            if (!ReadProcessMemory32(process, address, out var pointer, sizeof(uint), out var read) || read != sizeof(uint))
                return false;
            value = (nint)pointer;
            return true;
        }
        return ReadProcessMemoryPointer(process, address, out value, (nuint)IntPtr.Size, out var bytesRead) &&
            bytesRead == (nuint)IntPtr.Size;
    }

    private static string ServiceStateName(uint state) => state switch
    {
        1 => "Stopped",
        2 => "Start pending",
        3 => "Stop pending",
        4 => "Running",
        5 => "Continue pending",
        6 => "Pause pending",
        7 => "Paused",
        _ => "Unknown",
    };

    private static (string Value, bool Truncated) ReadBoundedServiceString(nint pointer, int maximumLength)
    {
        if (pointer == 0)
            return ("", false);
        var chars = new char[maximumLength];
        for (var index = 0; index < chars.Length; index++)
        {
            chars[index] = (char)Marshal.ReadInt16(pointer, index * sizeof(char));
            if (chars[index] == '\0')
                return (new string(chars, 0, index), false);
        }
        return (new string(chars), true);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        public nint Reserved1;
        public nint PebBaseAddress;
        public nint Reserved2a;
        public nint Reserved2b;
        public nuint UniqueProcessId;
        public nuint InheritedFromUniqueProcessId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatusProcess
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
        public uint ProcessId;
        public uint ServiceFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EnumServiceStatusProcess
    {
        public nint ServiceName;
        public nint DisplayName;
        public ServiceStatusProcess Status;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeProcessHandle OpenProcess(uint access, bool inherit, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(Microsoft.Win32.SafeHandles.SafeProcessHandle process,
        out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(Microsoft.Win32.SafeHandles.SafeProcessHandle process,
        nint address, byte[] buffer, nuint size, out nuint bytesRead);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "ReadProcessMemory")]
    private static extern bool ReadProcessMemory32(Microsoft.Win32.SafeHandles.SafeProcessHandle process,
        nint address, out uint value, nuint size, out nuint bytesRead);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "ReadProcessMemory")]
    private static extern bool ReadProcessMemoryPointer(Microsoft.Win32.SafeHandles.SafeProcessHandle process,
        nint address, out nint value, nuint size, out nuint bytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsWow64Process2(Microsoft.Win32.SafeHandles.SafeProcessHandle process,
        out ushort processMachine, out ushort nativeMachine);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(Microsoft.Win32.SafeHandles.SafeProcessHandle process,
        int informationClass, ref ProcessBasicInformation information, uint length, out uint returnedLength);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(Microsoft.Win32.SafeHandles.SafeProcessHandle process,
        int informationClass, out nuint information, uint length, out uint returnedLength);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool EnumServicesStatusExW(nint manager, int infoLevel, uint serviceType,
        uint serviceState, nint services, uint bufferSize, out uint bytesNeeded, out uint servicesReturned,
        ref uint resumeHandle, string? groupName);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(nint serviceHandle);
}
