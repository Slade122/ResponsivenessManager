using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace ResponsivenessManager.Core.ResourceMonitor;

public sealed record ProcessHandleEntry(ulong Handle, string Type, uint Access, ulong ObjectAddress);

/// <summary>
/// Named handles of chosen processes (resmon "Associated Handles"). Handles are duplicated with no extra access and
/// only queried. File-object queries can block forever on synchronous pipes, so they run on a sacrificial worker
/// with a short timeout; a handle that times out is never queried again.
/// </summary>
public sealed unsafe partial class HandleCollector : IDisposable
{
    private const int SystemExtendedHandleInformation = 64;
    private const int ObjectNameInformation = 1;
    private const int ObjectTypesInformation = 3;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
    private const int StatusBufferOverflow = unchecked((int)0x80000005);
    private const uint ProcessDupHandle = 0x0040;
    private const int EntrySize = 40;
    private const int MaximumStuckWorkers = 3;
    private static readonly TimeSpan FileQueryTimeout = TimeSpan.FromMilliseconds(150);
    private static readonly SemaphoreSlim InspectorNameWorkers = new(3, 3);

    private readonly Dictionary<int, string> typeNames = [];
    private readonly Dictionary<(int ProcessId, ulong Handle, ulong Object), string?> names = [];
    private readonly HashSet<(int ProcessId, ulong Handle, ulong Object)> poisoned = [];
    private readonly Dictionary<int, nint> processHandles = [];
    private readonly string? userKeyPrefix;
    private FileWorker? worker;
    private int stuckWorkers;
    private nint buffer;
    private uint capacity = 4 * 1024 * 1024;

    public HandleCollector()
    {
        buffer = (nint)NativeMemory.Alloc(capacity);
        LoadTypeNames();
        try
        {
            userKeyPrefix = WindowsIdentity.GetCurrent().User is { } sid ? $@"\REGISTRY\USER\{sid.Value}" : null;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or SystemException)
        {
        }
    }

    /// <summary>Named handles owned by <paramref name="processIds"/>, or by every process whose handle name contains <paramref name="search"/>.</summary>
    public IReadOnlyList<HandleRow> Collect(IReadOnlySet<int> processIds, string? search, int limit = 2000)
    {
        if (processIds.Count == 0 && string.IsNullOrWhiteSpace(search))
        {
            return [];
        }

        if (!Query())
        {
            return [];
        }

        var self = Environment.ProcessId;
        var rows = new List<HandleRow>();
        var seen = new HashSet<(int, ulong, ulong)>();
        var count = (long)*(nuint*)buffer;
        var entries = (byte*)buffer + 16;
        for (long index = 0; index < count && rows.Count < limit; index++)
        {
            var entry = entries + index * EntrySize;
            var processId = (int)*(nuint*)(entry + 8);
            if (processId == self || processId == 4 || (search is null or "" && !processIds.Contains(processId)))
            {
                continue;
            }

            var handle = (ulong)*(nuint*)(entry + 16);
            var objectAddress = (ulong)*(nuint*)entry;
            var type = typeNames.GetValueOrDefault(*(ushort*)(entry + 30), "");
            if (!Named(type))
            {
                continue;
            }

            var key = (processId, handle, objectAddress);
            seen.Add(key);
            if (!names.TryGetValue(key, out var name))
            {
                name = Resolve(processId, (nint)handle, type, key);
                names[key] = name;
            }

            if (string.IsNullOrEmpty(name) || (search is { Length: > 0 } && !name.Contains(search, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            rows.Add(new HandleRow(processId, type, name));
        }

        if (names.Count > 200_000)
        {
            foreach (var stale in names.Keys.Where(key => !seen.Contains(key)).ToList())
            {
                names.Remove(stale);
            }
        }

        return rows;
    }

    /// <summary>Inventory every handle type without duplicating handles or resolving potentially blocking names.</summary>
    public IReadOnlyList<ProcessHandleEntry> CollectInventory(int processId, CancellationToken cancellationToken)
    {
        if (processId <= 0) throw new ArgumentOutOfRangeException(nameof(processId));
        if (!Query()) throw new InvalidOperationException("Windows handle inventory is unavailable.");
        var rows = new List<ProcessHandleEntry>();
        var count = (long)*(nuint*)buffer;
        var entries = (byte*)buffer + 16;
        for (long index = 0; index < count; index++)
        {
            if ((index & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var entry = entries + index * EntrySize;
            if ((int)*(nuint*)(entry + 8) != processId) continue;
            var typeIndex = *(ushort*)(entry + 30);
            rows.Add(new ProcessHandleEntry((ulong)*(nuint*)(entry + 16),
                typeNames.GetValueOrDefault(typeIndex, $"Type {typeIndex}"), *(uint*)(entry + 24), (ulong)*(nuint*)entry));
        }
        return rows;
    }

    /// <summary>Resolve a bounded page of names; stalled native queries cannot create unbounded workers.</summary>
    public IReadOnlyDictionary<ulong, string> ResolveInventoryNames(nint process, int processId,
        IReadOnlyDictionary<ulong, ulong> requested, CancellationToken cancellationToken)
    {
        if (!Query()) throw new InvalidOperationException("Windows handle inventory is unavailable.");
        var matches = new Dictionary<ulong, string>();
        var count = (long)*(nuint*)buffer;
        var entries = (byte*)buffer + 16;
        var started = System.Diagnostics.Stopwatch.StartNew();
        for (long index = 0; index < count; index++)
        {
            if ((index & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var entry = entries + index * EntrySize;
            if ((int)*(nuint*)(entry + 8) != processId) continue;
            var handle = (ulong)*(nuint*)(entry + 16);
            if (!requested.TryGetValue(handle, out var objectAddress) || objectAddress != (ulong)*(nuint*)entry) continue;
            var typeIndex = *(ushort*)(entry + 30);
            var type = typeNames.GetValueOrDefault(typeIndex, "");
            if (!Named(type)) { matches[handle] = "Name not applicable or type unavailable"; continue; }
            if (started.Elapsed >= TimeSpan.FromSeconds(2))
            {
                matches[handle] = "Not attempted (time budget)";
                continue;
            }
            if (!InspectorNameWorkers.Wait(0))
            {
                matches[handle] = "Unavailable (name-query workers busy)";
                continue;
            }
            if (!DuplicateHandle(process, (nint)handle, GetCurrentProcess(), out var duplicate, 0, false, 0))
            {
                var error = Marshal.GetLastWin32Error();
                InspectorNameWorkers.Release();
                matches[handle] = $"Unavailable (Windows error {error})";
                continue;
            }
            var work = StartInspectorNameQuery(duplicate, type, userKeyPrefix);
            matches[handle] = work.Wait(FileQueryTimeout, cancellationToken) ? work.Result : "Unavailable (name query timed out)";
        }
        foreach (var handle in requested.Keys)
            matches.TryAdd(handle, "Unavailable (handle closed or changed)");
        return matches;
    }

    private static Task<string> StartInspectorNameQuery(nint duplicate, string type, string? userKeyPrefix) => Task.Run(() =>
    {
        try
        {
            var name = type == "File" ? FileName(duplicate) : ObjectName(duplicate);
            return name is null ? "Unnamed or inaccessible" : FriendlyName(type, name, userKeyPrefix);
        }
        finally
        {
            CloseHandle(duplicate);
            InspectorNameWorkers.Release();
        }
    });

    /// <summary>Types Resource Monitor lists: those that carry a name.</summary>
    private static bool Named(string type) => type is "File" or "Key" or "Section" or "Mutant" or "Event" or "Semaphore" or "Directory"
        or "SymbolicLink" or "ALPC Port" or "Desktop" or "WindowStation" or "Timer" or "Job" or "Partition";

    internal static string FriendlyName(string type, string name, string? userKeyPrefix)
    {
        if (type != "Key")
        {
            return name;
        }

        if (userKeyPrefix is not null && name.StartsWith(userKeyPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return "HKCU" + name[userKeyPrefix.Length..];
        }

        return name.StartsWith(@"\REGISTRY\MACHINE", StringComparison.OrdinalIgnoreCase) ? "HKLM" + name[17..]
            : name.StartsWith(@"\REGISTRY\USER", StringComparison.OrdinalIgnoreCase) ? "HKU" + name[14..]
            : name;
    }

    private string? Resolve(int processId, nint handle, string type, (int, ulong, ulong) key)
    {
        if (poisoned.Contains(key))
        {
            return null;
        }

        if (!processHandles.TryGetValue(processId, out var process))
        {
            process = OpenProcess(ProcessDupHandle, false, (uint)processId);
            processHandles[processId] = process;
        }

        if (process == 0 || !DuplicateHandle(process, handle, GetCurrentProcess(), out var duplicate, 0, false, 0))
        {
            return null;
        }

        try
        {
            string? name;
            if (type == "File")
            {
                if (stuckWorkers >= MaximumStuckWorkers)
                {
                    return null;
                }

                worker ??= new FileWorker();
                if (!worker.TryQuery(duplicate, FileQueryTimeout, out name))
                {
                    // The worker is stuck inside the kernel; abandon it (and the duplicate) rather than block.
                    poisoned.Add(key);
                    stuckWorkers++;
                    worker = null;
                    return null;
                }
            }
            else
            {
                name = ObjectName(duplicate);
            }

            return name is null ? null : FriendlyName(type, name, userKeyPrefix);
        }
        finally
        {
            if (type != "File" || worker is not null)
            {
                CloseHandle(duplicate);
            }
        }
    }

    private static string? ObjectName(nint handle)
    {
        var size = 1024u;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var name = NativeMemory.Alloc(size);
            try
            {
                var status = NtQueryObject(handle, ObjectNameInformation, name, size, out var needed);
                if (status is StatusInfoLengthMismatch or StatusBufferOverflow && needed > size)
                {
                    size = needed;
                    continue;
                }

                if (status != 0)
                {
                    return null;
                }

                var length = *(ushort*)name;
                var text = *(char**)((byte*)name + 8);
                return length == 0 || text is null ? null : new string(text, 0, length / 2);
            }
            finally
            {
                NativeMemory.Free(name);
            }
        }

        return null;
    }

    private static string? FileName(nint handle)
    {
        // Disk files get a drive-letter path; pipes and devices fall back to the object name.
        if (GetFileType(handle) == 1)
        {
            var path = stackalloc char[1024];
            var length = GetFinalPathNameByHandleW(handle, path, 1024, 0);
            if (length is > 0 and < 1024)
            {
                var text = new string(path, 0, (int)length);
                return text.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\\" + text[8..]
                    : text.StartsWith(@"\\?\", StringComparison.Ordinal) ? text[4..] : text;
            }
        }

        return ObjectName(handle);
    }

    private bool Query()
    {
        for (var attempt = 0; attempt < 6; attempt++)
        {
            var status = NtQuerySystemInformation(SystemExtendedHandleInformation, (void*)buffer, capacity, out var needed);
            if (status == 0)
            {
                return true;
            }

            if (status != StatusInfoLengthMismatch)
            {
                return false;
            }

            capacity = Math.Max(capacity * 2, needed + 1024 * 1024);
            NativeMemory.Free((void*)buffer);
            buffer = (nint)NativeMemory.Alloc(capacity);
        }

        return false;
    }

    private void LoadTypeNames()
    {
        var size = 64u * 1024;
        var types = NativeMemory.Alloc(size);
        try
        {
            if (NtQueryObject(0, ObjectTypesInformation, types, size, out var needed) != 0)
            {
                NativeMemory.Free(types);
                size = Math.Max(needed, size * 4);
                types = NativeMemory.Alloc(size);
                if (NtQueryObject(0, ObjectTypesInformation, types, size, out _) != 0)
                {
                    return;
                }
            }

            var count = *(uint*)types;
            var entry = (byte*)types + 8;
            for (var index = 0; index < count; index++)
            {
                // OBJECT_TYPE_INFORMATION: UNICODE_STRING TypeName, ..., UCHAR TypeIndex at 0x5A; 0x68 bytes, then the name, 8-aligned.
                var length = *(ushort*)entry;
                var maximum = *(ushort*)(entry + 2);
                var text = *(char**)(entry + 8);
                var typeIndex = entry[0x5A];
                if (text is not null)
                {
                    typeNames[typeIndex != 0 ? typeIndex : index + 2] = new string(text, 0, length / 2);
                }

                entry += 0x68 + ((maximum + 7) & ~7);
            }
        }
        finally
        {
            NativeMemory.Free(types);
        }
    }

    public void Dispose()
    {
        foreach (var handle in processHandles.Values.Where(handle => handle != 0))
        {
            CloseHandle(handle);
        }

        processHandles.Clear();
        worker?.Dispose();
        if (buffer != 0)
        {
            NativeMemory.Free((void*)buffer);
            buffer = 0;
        }
    }

    /// <summary>Forgets process handles for processes that have exited.</summary>
    public void Retain(IReadOnlySet<int> liveProcessIds)
    {
        foreach (var processId in processHandles.Keys.Where(id => !liveProcessIds.Contains(id)).ToList())
        {
            if (processHandles[processId] != 0)
            {
                CloseHandle(processHandles[processId]);
            }

            processHandles.Remove(processId);
            foreach (var key in names.Keys.Where(key => key.ProcessId == processId).ToList())
            {
                names.Remove(key);
            }
        }
    }

    private sealed class FileWorker : IDisposable
    {
        private readonly BlockingCollection<(nint Handle, TaskCompletionSource<string?> Result)> requests = [];
        private readonly Thread thread;

        public FileWorker()
        {
            thread = new Thread(() =>
            {
                foreach (var (handle, result) in requests.GetConsumingEnumerable())
                {
                    result.TrySetResult(FileName(handle));
                }
            }) { IsBackground = true, Name = "Handle names" };
            thread.Start();
        }

        public bool TryQuery(nint handle, TimeSpan timeout, out string? name)
        {
            var result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            requests.Add((handle, result));
            if (result.Task.Wait(timeout))
            {
                name = result.Task.Result;
                return true;
            }

            requests.CompleteAdding();
            name = null;
            return false;
        }

        public void Dispose() => requests.CompleteAdding();
    }

    [LibraryImport("ntdll.dll")]
    private static partial int NtQuerySystemInformation(int informationClass, void* buffer, uint length, out uint returnLength);

    [LibraryImport("ntdll.dll")]
    private static partial int NtQueryObject(nint handle, int informationClass, void* buffer, uint length, out uint returnLength);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DuplicateHandle(nint sourceProcess, nint sourceHandle, nint targetProcess, out nint targetHandle,
        uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetFileType(nint handle);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetFinalPathNameByHandleW(nint handle, char* path, uint length, uint flags);
}
