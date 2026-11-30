using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ResponsivenessManager.Core.ResourceMonitor;

/// <summary>Loaded modules, image paths and descriptions of processes (read-only).</summary>
public static unsafe partial class ProcessDetails
{
    private const uint ProcessQueryInformation = 0x0400;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint ProcessVmRead = 0x0010;
    private const uint ProcessSuspendResume = 0x0800;
    private const uint ListModulesAll = 3;
    private static readonly Dictionary<string, (string Version, string Description)> VersionCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<(int ProcessId, string Name), string?> ImageCache = [];

    /// <summary>
    /// Loaded modules of the given processes. With a search, only modules whose name or path contains it are returned.
    /// Reads each loader list once (O(n) reads); K32GetModuleFileNameEx re-walks the list per module and is ~25x slower.
    /// </summary>
    public static IReadOnlyList<ModuleRow> Modules(IEnumerable<int> processIds, string? search = null)
    {
        var rows = new List<ModuleRow>();
        var paths = new List<string>();
        foreach (var processId in processIds)
        {
            var process = OpenProcess(ProcessQueryInformation | ProcessVmRead, false, (uint)processId);
            if (process == 0)
            {
                continue;
            }

            try
            {
                paths.Clear();
                if (!LoaderModulePaths(process, paths))
                {
                    paths.Clear();
                    EnumeratedModulePaths(process, paths);
                }

                foreach (var full in paths)
                {
                    if (search is { Length: > 0 } && !full.Contains(search, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    rows.Add(new ModuleRow(processId, Path.GetFileName(full), VersionOf(full).Version, full));
                }
            }
            finally
            {
                CloseHandle(process);
            }
        }

        return rows;
    }

    /// <summary>Walks the native (and WOW64) loader lists. False when either list cannot be read completely.</summary>
    internal static bool LoaderModulePaths(nint process, List<string> paths)
    {
        const int MaximumModules = 8192;
        var basic = stackalloc long[6];
        if (NtQueryInformationProcess(process, 0, basic, 48, out _) != 0 || basic[1] == 0)
        {
            return false;
        }

        var entry = stackalloc byte[0x60];
        var name = stackalloc char[1024];
        long loader;
        if (!Read(process, basic[1] + 0x18, &loader, 8))
        {
            return false;
        }

        if (loader == 0)
        {
            return false;
        }

        var head = loader + 0x10;
        long link;
        if (!Read(process, head, &link, 8))
        {
            return false;
        }

        while (link != head)
        {
            if (paths.Count >= MaximumModules || !Read(process, link, entry, 0x60))
            {
                return false;
            }

            var length = *(ushort*)(entry + 0x48);
            if (length is > 0 and <= 2048 && length % 2 == 0)
            {
                if (!Read(process, *(long*)(entry + 0x50), name, length))
                {
                    return false;
                }

                paths.Add(new string(name, 0, length / 2));
            }

            link = *(long*)entry;
        }

        long peb32;
        if (NtQueryInformationProcess(process, ProcessWow64Information, &peb32, 8, out _) != 0 || peb32 == 0)
        {
            return paths.Count > 0;
        }

        uint loader32, link32;
        if (!Read(process, peb32 + 0x0C, &loader32, 4) || loader32 == 0 || !Read(process, loader32 + 0x0C, &link32, 4))
        {
            return false;
        }

        var head32 = loader32 + 0x0C;
        while (link32 != head32)
        {
            if (paths.Count >= MaximumModules || !Read(process, link32, entry, 0x30))
            {
                return false;
            }

            var length = *(ushort*)(entry + 0x24);
            if (length is > 0 and <= 2048 && length % 2 == 0)
            {
                if (!Read(process, *(uint*)(entry + 0x28), name, length))
                {
                    return false;
                }

                paths.Add(new string(name, 0, length / 2));
            }

            link32 = *(uint*)entry;
        }

        return paths.Count > 0;
    }

    private static bool Read(nint process, long address, void* buffer, int length) =>
        address != 0 && ReadProcessMemory(process, (nint)address, buffer, length, out var read) && read == length;

    private static void EnumeratedModulePaths(nint process, List<string> paths)
    {
        var path = stackalloc char[1024];
        var modules = new nint[1024];
        fixed (nint* pointer = modules)
        {
            if (!EnumProcessModulesEx(process, pointer, (uint)(modules.Length * IntPtr.Size), out var needed, ListModulesAll))
            {
                return;
            }

            var count = Math.Min(modules.Length, (int)(needed / IntPtr.Size));
            for (var index = 0; index < count; index++)
            {
                var length = GetModuleFileNameExW(process, modules[index], path, 1024);
                if (length != 0)
                {
                    paths.Add(new string(path, 0, (int)length));
                }
            }
        }
    }
    public static string? ImagePath(int processId, string name)
    {
        lock (ImageCache)
        {
            if (ImageCache.TryGetValue((processId, name), out var cached))
            {
                return cached;
            }
        }

        string? result = null;
        var process = OpenProcess(ProcessQueryLimitedInformation, false, (uint)processId);
        if (process != 0)
        {
            try
            {
                var path = stackalloc char[1024];
                var length = 1024u;
                if (QueryFullProcessImageNameW(process, 0, path, ref length))
                {
                    result = new string(path, 0, (int)length);
                }
            }
            finally
            {
                CloseHandle(process);
            }
        }

        lock (ImageCache)
        {
            if (ImageCache.Count > 4096)
            {
                ImageCache.Clear();
            }

            ImageCache[(processId, name)] = result;
        }

        return result;
    }

    public static string Description(int processId, string name) =>
        ImagePath(processId, name) is { } path ? VersionOf(path).Description : "";

    public static string? ImagePathForIdentity(int processId, long creationTime)
    {
        if (processId <= 0 || creationTime <= 0) return null;
        var process = OpenProcess(ProcessQueryLimitedInformation, false, (uint)processId);
        if (process == 0) return null;
        try
        {
            if (!GetProcessTimes(process, out var created, out var exited, out _, out _) || created != creationTime || exited != 0)
                return null;
            var path = stackalloc char[1024];
            var length = 1024u;
            return QueryFullProcessImageNameW(process, 0, path, ref length) ? new string(path, 0, (int)length) : null;
        }
        finally
        {
            CloseHandle(process);
        }
    }

    public static string DescriptionForIdentity(int processId, long creationTime) =>
        ImagePathForIdentity(processId, creationTime) is { } path ? VersionOf(path).Description : "";

    private static (string Version, string Description) VersionOf(string path)
    {
        lock (VersionCache)
        {
            if (VersionCache.TryGetValue(path, out var cached))
            {
                return cached;
            }
        }

        var result = ("", "");
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            result = (info.FileVersion?.Trim() ?? "", info.FileDescription?.Trim() ?? "");
        }
        catch (Exception exception) when (exception is FileNotFoundException or UnauthorizedAccessException or IOException)
        {
        }

        lock (VersionCache)
        {
            if (VersionCache.Count >= 4096)
            {
                VersionCache.Clear();
            }

            VersionCache[path] = result;
        }

        return result;
    }

    /// <summary>User-requested suspend/resume of a whole process (like Resource Monitor). Returns an error message or null.</summary>
    public static string? SetSuspended(int processId, bool suspend)
    {
        var process = OpenProcess(ProcessSuspendResume, false, (uint)processId);
        if (process == 0)
        {
            return $"Could not open process {processId} (error {Marshal.GetLastPInvokeError()}).";
        }

        try
        {
            var status = suspend ? NtSuspendProcess(process) : NtResumeProcess(process);
            return status == 0 ? null : $"{(suspend ? "Suspend" : "Resume")} failed (0x{status:X8}).";
        }
        finally
        {
            CloseHandle(process);
        }
    }

    /// <summary>The process and all descendants, deepest first, from a parent map.</summary>
    public static List<int> Tree(int root, IReadOnlyDictionary<int, int> parents)
    {
        var children = parents.Where(pair => pair.Key != pair.Value).GroupBy(pair => pair.Value)
            .ToDictionary(group => group.Key, group => group.Select(pair => pair.Key).ToList());
        var order = new List<int>();
        var visited = new HashSet<int>();
        void Visit(int id)
        {
            if (!visited.Add(id))
            {
                return;
            }

            foreach (var child in children.GetValueOrDefault(id) ?? [])
            {
                Visit(child);
            }

            order.Add(id);
        }

        Visit(root);
        return order;
    }

    /// <summary>On-demand facts for a process tooltip: priority, efficiency mode, start time, command line. Read-only; ~0.1 ms.</summary>
    public static string Summary(int processId, string name, long creationTime)
    {
        var lines = new List<string> { $"{name}  (PID {processId})" };
        if (creationTime <= 0)
            return string.Join("\n", lines.Append("Process identity unavailable."));
        var process = OpenProcess(ProcessQueryLimitedInformation, false, (uint)processId);
        if (process == 0)
        {
            lines.Add("Details unavailable (access denied or exited).");
            return string.Join("\n", lines);
        }

        try
        {
            if (!GetProcessTimes(process, out var created, out var exited, out _, out _) || created != creationTime || exited != 0)
                return string.Join("\n", lines.Append("Process exited or its identity changed."));
            var priority = GetPriorityClass(process) switch
            {
                0x40 => "Idle",
                0x4000 => "Below normal",
                0x20 => "Normal",
                0x8000 => "Above normal",
                0x80 => "High",
                0x100 => "Realtime",
                _ => null,
            };
            if (priority is not null)
            {
                lines.Add($"Priority: {priority}");
            }

            var throttling = new PowerThrottlingState { Version = 1 };
            if (GetProcessInformation(process, ProcessPowerThrottling, &throttling, (uint)sizeof(PowerThrottlingState)))
            {
                var efficiency = (throttling.ControlMask & throttling.StateMask & 1) != 0;
                lines.Add(efficiency
                    ? "Efficiency mode: ON (EcoQoS; Windows runs it on slow cores at low clocks)"
                    : (throttling.ControlMask & 1) != 0 ? "Efficiency mode: explicitly off" : "Efficiency mode: off");
            }

            var start = DateTime.FromFileTime(created);
            var age = DateTime.Now - start;
            lines.Add($"Started: {start:g} ({(age.TotalDays >= 1 ? $"{(int)age.TotalDays}d {age.Hours}h" : age.TotalHours >= 1 ? $"{(int)age.TotalHours}h {age.Minutes}m" : $"{age.Minutes}m {age.Seconds}s")} ago)");

            var path = stackalloc char[1024];
            var length = 1024u;
            if (QueryFullProcessImageNameW(process, 0, path, ref length))
            {
                lines.Add($"Path: {new string(path, 0, (int)length)}");
            }

            if (CommandLine(process) is { Length: > 0 } command)
            {
                lines.Add($"Command line: {(command.Length > 600 ? command[..600] + "…" : command)}");
            }
        }
        finally
        {
            CloseHandle(process);
        }

        return string.Join("\n", lines);
    }

    internal static string? CommandLine(nint process)
    {
        const int ProcessCommandLineInformation = 60;
        var buffer = stackalloc byte[8192];
        if (NtQueryInformationProcess(process, ProcessCommandLineInformation, buffer, 8192, out _) != 0)
        {
            return null;
        }

        var text = (UnicodeString*)buffer;
        return text->Buffer == 0 ? null : new string((char*)text->Buffer, 0, text->Length / 2).Trim();
    }

    private const int ProcessPowerThrottling = 4;
    private const int ProcessWow64Information = 26;

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ReadProcessMemory(nint process, nint address, void* buffer, nint size, out nint read);

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public nint Buffer;
    }

    [LibraryImport("kernel32.dll")]
    private static partial uint GetPriorityClass(nint process);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessInformation(nint process, int informationClass, void* information, uint size);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessTimes(nint process, out long creation, out long exit, out long kernel, out long user);

    [LibraryImport("ntdll.dll")]
    private static partial int NtQueryInformationProcess(nint process, int informationClass, void* information, uint length, out uint returned);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    [LibraryImport("kernel32.dll", EntryPoint = "K32EnumProcessModulesEx")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EnumProcessModulesEx(nint process, nint* modules, uint size, out uint needed, uint filter);

    [LibraryImport("kernel32.dll", EntryPoint = "K32GetModuleFileNameExW")]
    private static partial uint GetModuleFileNameExW(nint process, nint module, char* path, uint size);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryFullProcessImageNameW(nint process, uint flags, char* path, ref uint size);

    [LibraryImport("ntdll.dll")]
    private static partial int NtSuspendProcess(nint process);

    [LibraryImport("ntdll.dll")]
    private static partial int NtResumeProcess(nint process);
}
