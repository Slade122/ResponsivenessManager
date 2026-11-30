using System.Runtime.InteropServices;

namespace ResponsivenessManager.Core.ResourceMonitor;

/// <summary>VMMap-style totals for one memory type in one process.</summary>
public sealed record MemoryTypeSummary(string Type, long Size, long Committed, long WorkingSet, long PrivateWorkingSet,
    long ShareableWorkingSet, long SharedWorkingSet, int Blocks);

/// <summary>
/// Classifies a process's regions the way VMMap does (image, mapped file, shareable, heap, stack, private data) and splits the
/// working set per region from one QueryWorkingSet call. Heap covers each heap's first segment (from the PEB heap list);
/// later segments are reported as private data because finding them needs heap walking.
/// </summary>
internal static unsafe partial class ProcessMemoryMap
{
    public const string Image = "Image";
    public const string MappedFile = "Mapped file";
    public const string Shareable = "Shareable";
    public const string Heap = "Heap";
    public const string Stack = "Stack";
    public const string PrivateData = "Private data";
    public static readonly string[] Order = [Image, MappedFile, Shareable, Heap, Stack, PrivateData];

    internal readonly record struct Region(ulong Start, ulong Length, ulong AllocationBase, uint State, uint Type, uint Protection);

    internal sealed class RegionUsage
    {
        public string Kind = PrivateData;
        public string Details = "";
        public long WorkingSet, PrivateWorkingSet, ShareableWorkingSet, SharedWorkingSet;
    }

    internal static (RegionUsage[] Usage, IReadOnlyList<MemoryTypeSummary> Summary, List<string> Partial) Classify(
        nint process, int processId, IReadOnlyList<Region> regions, CancellationToken cancellationToken)
    {
        var partial = new List<string>();
        var usage = new RegionUsage[regions.Count];
        var heaps = HeapBases(process, partial);
        var stacks = StackBases(process, processId, regions, partial, cancellationToken);
        var files = new Dictionary<ulong, string>();
        var path = stackalloc char[1024];
        for (var index = 0; index < regions.Count; index++)
        {
            var region = regions[index];
            var entry = usage[index] = new RegionUsage();
            if (region.Type is 0x1000000 or 0x40000)
            {
                if (!files.TryGetValue(region.AllocationBase, out var file))
                {
                    var length = GetMappedFileNameW(process, (nint)region.AllocationBase, path, 1024);
                    file = length is > 0 and < 1024 ? DevicePaths.ToDosPath(new string(path, 0, (int)length)) : "";
                    files[region.AllocationBase] = file;
                }

                entry.Kind = region.Type == 0x1000000 ? Image : file.Length > 0 ? MappedFile : Shareable;
                entry.Details = file;
            }
            else if (heaps.TryGetValue(region.AllocationBase, out var heap))
            {
                entry.Kind = Heap;
                entry.Details = heap;
            }
            else if (stacks.TryGetValue(region.AllocationBase, out var stack))
            {
                entry.Kind = Stack;
                entry.Details = stack;
            }
        }

        AddWorkingSet(process, regions, usage, partial, cancellationToken);
        var summary = Order.Select(kind =>
        {
            long size = 0, committed = 0, workingSet = 0, privateSet = 0, shareable = 0, shared = 0;
            var blocks = 0;
            for (var index = 0; index < regions.Count; index++)
            {
                if (usage[index].Kind != kind) continue;
                blocks++;
                size += (long)regions[index].Length;
                if (regions[index].State == 0x1000) committed += (long)regions[index].Length;
                workingSet += usage[index].WorkingSet;
                privateSet += usage[index].PrivateWorkingSet;
                shareable += usage[index].ShareableWorkingSet;
                shared += usage[index].SharedWorkingSet;
            }

            return new MemoryTypeSummary(kind, size, committed, workingSet, privateSet, shareable, shared, blocks);
        }).Where(row => row.Blocks > 0).ToList();
        if (summary.Count > 0)
        {
            summary.Add(new MemoryTypeSummary("Total", summary.Sum(row => row.Size), summary.Sum(row => row.Committed),
                summary.Sum(row => row.WorkingSet), summary.Sum(row => row.PrivateWorkingSet), summary.Sum(row => row.ShareableWorkingSet),
                summary.Sum(row => row.SharedWorkingSet), summary.Sum(row => row.Blocks)));
        }

        return (usage, summary, partial);
    }

    private static Dictionary<ulong, string> HeapBases(nint process, List<string> partial)
    {
        var heaps = new Dictionary<ulong, string>();
        var basic = stackalloc long[6];
        if (NtQueryInformationProcess(process, 0, basic, 48, out _) == 0 && basic[1] != 0)
        {
            uint count;
            long array;
            if (Read(process, basic[1] + 0xE8, &count, 4) && Read(process, basic[1] + 0xF0, &array, 8) && count is > 0 and <= 4096)
            {
                var bases = new long[count];
                fixed (long* pointer = bases)
                {
                    if (Read(process, array, pointer, (int)count * 8))
                    {
                        for (var index = 0; index < count; index++)
                            if (bases[index] != 0) heaps.TryAdd((ulong)bases[index], index == 0 ? "Default heap" : $"Heap {index}");
                    }
                }
            }
        }

        long peb32;
        if (NtQueryInformationProcess(process, 26, &peb32, 8, out _) == 0 && peb32 != 0)
        {
            uint count, array;
            if (Read(process, peb32 + 0x88, &count, 4) && Read(process, peb32 + 0x90, &array, 4) && count is > 0 and <= 4096)
            {
                var bases = new uint[count];
                fixed (uint* pointer = bases)
                {
                    if (Read(process, array, pointer, (int)count * 4))
                    {
                        for (var index = 0; index < count; index++)
                            if (bases[index] != 0) heaps.TryAdd(bases[index], index == 0 ? "Default heap (32-bit)" : $"Heap {index} (32-bit)");
                    }
                }
            }
        }

        if (heaps.Count == 0) partial.Add("Heaps unidentified");
        return heaps;
    }

    private static Dictionary<ulong, string> StackBases(nint process, int processId, IReadOnlyList<Region> regions,
        List<string> partial, CancellationToken cancellationToken)
    {
        var stacks = new Dictionary<ulong, string>();
        long peb32;
        var wow64 = NtQueryInformationProcess(process, 26, &peb32, 8, out _) == 0 && peb32 != 0;
        var snapshot = CreateToolhelp32Snapshot(4, 0);
        if (snapshot == -1)
        {
            partial.Add("Stacks unidentified");
            return stacks;
        }

        var unread = 0;
        try
        {
            var entry = new ThreadEntry { Size = (uint)sizeof(ThreadEntry) };
            var basic = stackalloc long[6];
            for (var more = Thread32First(snapshot, &entry); more; more = Thread32Next(snapshot, &entry))
            {
                if (entry.OwnerProcessId != processId) continue;
                cancellationToken.ThrowIfCancellationRequested();
                var thread = OpenThread(0x0800, false, entry.ThreadId);
                if (thread == 0)
                {
                    unread++;
                    continue;
                }

                try
                {
                    long limit;
                    if (NtQueryInformationThread(thread, 0, basic, 48, out _) != 0 || basic[1] == 0 || !Read(process, basic[1] + 0x10, &limit, 8))
                    {
                        unread++;
                        continue;
                    }

                    if (Find(regions, (ulong)limit) is { } native)
                        stacks.TryAdd(regions[native].AllocationBase, $"Thread {entry.ThreadId}");
                    uint limit32;
                    if (wow64 && Read(process, basic[1] + 0x2000 + 8, &limit32, 4) && limit32 != 0 && Find(regions, limit32) is { } wow &&
                        regions[wow].Type == 0x20000)
                        stacks.TryAdd(regions[wow].AllocationBase, $"Thread {entry.ThreadId} (32-bit)");
                }
                finally
                {
                    CloseHandle(thread);
                }
            }
        }
        finally
        {
            CloseHandle(snapshot);
        }

        if (unread > 0) partial.Add($"{unread:N0} thread stacks unidentified");
        return stacks;
    }

    private static void AddWorkingSet(nint process, IReadOnlyList<Region> regions, RegionUsage[] usage, List<string> partial,
        CancellationToken cancellationToken)
    {
        var capacity = 1 << 16;
        for (var attempt = 0; attempt < 6; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var buffer = new ulong[capacity + 1];
            fixed (ulong* pointer = buffer)
            {
                if (!QueryWorkingSet(process, pointer, (uint)(buffer.Length * 8)))
                {
                    if (Marshal.GetLastPInvokeError() != 24 || buffer[0] > 64UL << 20)
                    {
                        partial.Add("Working set unavailable");
                        return;
                    }

                    capacity = (int)buffer[0] + 4096;
                    continue;
                }

                var count = (int)Math.Min(buffer[0], (ulong)capacity);
                var pageSize = (ulong)Environment.SystemPageSize;
                for (var index = 1; index <= count; index++)
                {
                    var page = buffer[index];
                    if (Find(regions, page & ~(pageSize - 1)) is not { } region) continue;
                    var target = usage[region];
                    var bytes = (long)pageSize;
                    target.WorkingSet += bytes;
                    if ((page & 0x100) == 0)
                    {
                        target.PrivateWorkingSet += bytes;
                    }
                    else
                    {
                        target.ShareableWorkingSet += bytes;
                        if (((page >> 5) & 7) > 1) target.SharedWorkingSet += bytes;
                    }
                }

                return;
            }
        }

        partial.Add("Working set kept changing");
    }

    private static int? Find(IReadOnlyList<Region> regions, ulong address)
    {
        int low = 0, high = regions.Count - 1;
        while (low <= high)
        {
            var middle = (low + high) >>> 1;
            var region = regions[middle];
            if (address < region.Start) high = middle - 1;
            else if (address >= region.Start + region.Length) low = middle + 1;
            else return middle;
        }

        return null;
    }

    private static bool Read(nint process, long address, void* buffer, int length) =>
        address != 0 && ReadProcessMemory(process, (nint)address, buffer, length, out var read) && read == length;

    [StructLayout(LayoutKind.Sequential)]
    private struct ThreadEntry
    {
        public uint Size, Usage, ThreadId, OwnerProcessId;
        public int BasePriority, DeltaPriority;
        public uint Flags;
    }

    [LibraryImport("ntdll.dll")]
    private static partial int NtQueryInformationProcess(nint process, int informationClass, void* information, int length, out int returned);

    [LibraryImport("ntdll.dll")]
    private static partial int NtQueryInformationThread(nint thread, int informationClass, void* information, int length, out int returned);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ReadProcessMemory(nint process, nint address, void* buffer, nint size, out nint read);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint CreateToolhelp32Snapshot(uint flags, uint processId);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Thread32First(nint snapshot, ThreadEntry* entry);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Thread32Next(nint snapshot, ThreadEntry* entry);

    [LibraryImport("kernel32.dll")]
    private static partial nint OpenThread(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint threadId);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    [LibraryImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryWorkingSet(nint process, void* buffer, uint size);

    [LibraryImport("psapi.dll")]
    private static partial uint GetMappedFileNameW(nint process, nint address, char* path, uint size);
}

/// <summary>Maps \Device\HarddiskVolumeN prefixes to drive letters; refreshed when a path matches no known device.</summary>
internal static unsafe partial class DevicePaths
{
    private static Dictionary<string, string> map = Build();

    public static string ToDosPath(string path)
    {
        if (Translate(map, path) is { } dos) return dos;
        map = Build();
        return Translate(map, path) ?? path;
    }

    private static string? Translate(Dictionary<string, string> devices, string path)
    {
        foreach (var (device, drive) in devices)
        {
            if (path.Length > device.Length && path[device.Length] == '\\' && path.StartsWith(device, StringComparison.OrdinalIgnoreCase))
                return drive + path[device.Length..];
        }

        return null;
    }

    private static Dictionary<string, string> Build()
    {
        var devices = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var target = stackalloc char[1024];
        foreach (var drive in Environment.GetLogicalDrives())
        {
            var name = drive.TrimEnd('\\');
            var length = QueryDosDeviceW(name, target, 1024);
            if (length > 0) devices.TryAdd(new string(target), name);
        }

        return devices;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint QueryDosDeviceW(string device, char* target, uint length);
}
