using System.Runtime.InteropServices;

namespace ResponsivenessManager.Core.ResourceMonitor;

/// <summary>Win32 services with their host process, svchost group and description (read-only SCM queries).</summary>
public static unsafe partial class ServiceCollector
{
    private const uint ScManagerEnumerateService = 0x0004;
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryConfig = 0x0001;
    private const uint ServiceWin32 = 0x30;
    private const uint ServiceStateAll = 3;
    private const int ErrorMoreData = 234;
    private static readonly Dictionary<string, (string Group, string Description)> ConfigCache = new(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<ServiceRow> Collect() => Collect(out _);

    public static IReadOnlyList<ServiceRow> Collect(out string? error)
    {
        error = null;
        var manager = OpenSCManagerW(null, null, ScManagerConnect | ScManagerEnumerateService);
        if (manager == 0)
        {
            error = $"Windows could not list services (error {Marshal.GetLastPInvokeError()}).";
            return [];
        }

        try
        {
            uint resume = 0;
            var rows = new List<ServiceRow>();
            var size = 256u * 1024;
            var buffer = NativeMemory.Alloc(size);
            try
            {
                while (true)
                {
                    var ok = EnumServicesStatusExW(manager, 0, ServiceWin32, ServiceStateAll, buffer, size, out var needed, out var returned, ref resume, null);
                    var status = ok ? 0 : Marshal.GetLastPInvokeError();
                    if (!ok && status != ErrorMoreData)
                    {
                        error = $"Windows could not list services (error {status}).";
                        break;
                    }

                    var entry = (byte*)buffer;
                    for (var index = 0; index < returned; index++, entry += 56)
                    {
                        var name = new string(*(char**)entry);
                        var display = new string(*(char**)(entry + 8));
                        var state = *(uint*)(entry + 16 + 4);
                        var processId = (int)*(uint*)(entry + 16 + 28);
                        var (group, description) = Config(manager, name);
                        rows.Add(new ServiceRow(name, display, processId, StateText(state), group, description));
                    }

                    if (ok)
                    {
                        break;
                    }

                    if (needed > size)
                    {
                        NativeMemory.Free(buffer);
                        size = needed;
                        buffer = NativeMemory.Alloc(size);
                    }
                }
            }
            finally
            {
                NativeMemory.Free(buffer);
            }

            return rows;
        }
        finally
        {
            CloseServiceHandle(manager);
        }
    }

    internal static string StateText(uint state) => state switch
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

    /// <summary>The svchost group is the "-k name" argument of the service's command line.</summary>
    internal static string GroupFromCommandLine(string commandLine)
    {
        var parts = commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var index = Array.FindIndex(parts, part => part.Equals("-k", StringComparison.OrdinalIgnoreCase));
        return index >= 0 && index + 1 < parts.Length ? parts[index + 1] : "";
    }

    internal static (string? Path, string? Error) ReadImagePath(string name)
    {
        var manager = OpenSCManagerW(null, null, ScManagerConnect);
        if (manager == 0) return (null, $"Service configuration unavailable ({Marshal.GetLastPInvokeError()}).");
        try
        {
            var service = OpenServiceW(manager, name, ServiceQueryConfig);
            if (service == 0) return (null, $"Service configuration unavailable ({Marshal.GetLastPInvokeError()}).");
            try
            {
                QueryServiceConfigW(service, null, 0, out var needed);
                if (needed == 0) return (null, $"Service image path unavailable ({Marshal.GetLastPInvokeError()}).");
                var buffer = NativeMemory.Alloc(needed);
                try
                {
                    if (!QueryServiceConfigW(service, buffer, needed, out _))
                        return (null, $"Service image path unavailable ({Marshal.GetLastPInvokeError()}).");
                    var path = *(char**)((byte*)buffer + 16);
                    return path is null ? (null, "Service image path was not reported.") : (new string(path), null);
                }

                finally { NativeMemory.Free(buffer); }
            }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }

    internal static (string State, string? Error) ReadState(string name)
    {
        var manager = OpenSCManagerW(null, null, ScManagerConnect);
        if (manager == 0) return ("Unavailable", $"Service status unavailable ({Marshal.GetLastPInvokeError()}).");
        try
        {
            var service = OpenServiceW(manager, name, 0x0004);
            if (service == 0)
            {
                var error = Marshal.GetLastPInvokeError();
                return error == 1060 ? ("Not registered", null) : ("Unavailable", $"Service status unavailable ({error}).");
            }
            try
            {
                byte* buffer = stackalloc byte[36];
                return QueryServiceStatusEx(service, 0, buffer, 36, out _)
                    ? (StateText(*(uint*)(buffer + 4)), null)
                    : ("Unavailable", $"Service status unavailable ({Marshal.GetLastPInvokeError()}).");
            }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryServiceStatusEx(nint service, int infoLevel, void* buffer, uint size, out uint needed);

    private static (string Group, string Description) Config(nint manager, string name)
    {
        lock (ConfigCache)
        {
            if (ConfigCache.TryGetValue(name, out var cached))
            {
                return cached;
            }
        }

        var result = ("", "");
        var service = OpenServiceW(manager, name, ServiceQueryConfig);
        if (service != 0)
        {
            try
            {
                QueryServiceConfigW(service, null, 0, out var needed);
                if (needed > 0)
                {
                    var buffer = NativeMemory.Alloc(needed);
                    try
                    {
                        if (QueryServiceConfigW(service, buffer, needed, out _))
                        {
                            var path = *(char**)((byte*)buffer + 16);
                            result.Item1 = path is null ? "" : GroupFromCommandLine(new string(path));
                        }
                    }
                    finally
                    {
                        NativeMemory.Free(buffer);
                    }
                }

                QueryServiceConfig2W(service, 1, null, 0, out needed);
                if (needed > 0)
                {
                    var buffer = NativeMemory.Alloc(needed);
                    try
                    {
                        if (QueryServiceConfig2W(service, 1, buffer, needed, out _) && *(char**)buffer is var text && text is not null)
                        {
                            result.Item2 = new string(text);
                        }
                    }
                    finally
                    {
                        NativeMemory.Free(buffer);
                    }
                }
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }

        lock (ConfigCache)
        {
            ConfigCache[name] = result;
        }

        return result;
    }

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint OpenSCManagerW(string? machine, string? database, uint access);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint OpenServiceW(nint manager, string name, uint access);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EnumServicesStatusExW(nint manager, int infoLevel, uint serviceType, uint serviceState, void* services,
        uint bufferSize, out uint bytesNeeded, out uint servicesReturned, ref uint resumeHandle, char* groupName);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryServiceConfigW(nint service, void* config, uint size, out uint needed);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryServiceConfig2W(nint service, uint level, void* buffer, uint size, out uint needed);

    [LibraryImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseServiceHandle(nint handle);
}
