using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace ResponsivenessManager.Core.ResourceMonitor;

/// <summary>Physical pages of one use, split by the page list they sit on.</summary>
public sealed record PhysicalMemoryUseRow(string Use, string Description, long ActiveBytes, long StandbyBytes, long ModifiedBytes, long TransitionBytes)
{
    public long TotalBytes => ActiveBytes + StandbyBytes + ModifiedBytes + TransitionBytes;
    public long InUseBytes => ActiveBytes + TransitionBytes;
}

public sealed record PhysicalMemoryScan(
    IReadOnlyList<PhysicalMemoryUseRow> Uses,
    long ZeroBytes,
    long FreeBytes,
    long BadBytes,
    long TotalBytes,
    DateTimeOffset Time,
    TimeSpan Duration,
    string? Error)
{
    public static PhysicalMemoryScan Failed(string error) => new([], 0, 0, 0, 0, DateTimeOffset.Now, TimeSpan.Zero, error);
}

public sealed record PoolTagRow(string Tag, long PagedBytes, long NonPagedBytes, long Allocations)
{
    public long TotalBytes => PagedBytes + NonPagedBytes;
    public PoolTagDefinition? Definition { get; init; }
    public IReadOnlyList<PoolTagBinaryMatch> BinaryCandidates { get; init; } = [];
    public string BinaryDisplay => BinaryDisplayForQuery("");
    public string BinaryDisplayForQuery(string query)
    {
        var documented = Definition is { Binary: not "Unknown" } definition ? definition.Binary : null;
        if (documented is not null && query.Length == 0) return documented;
        var matching = query.Length == 0 ? [] : BinaryCandidates.Where(match =>
            match.Path.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        IReadOnlyList<PoolTagBinaryMatch> candidates = matching.Length > 0 ? matching : BinaryCandidates;
        var possible = candidates.Count == 0 ? "Unknown" : "Possible: " +
            string.Join("; ", candidates.Take(3).Select(match => Path.GetFileName(match.Path))) +
            (candidates.Count > 3 ? $" (+{candidates.Count - 3})" : "");
        return documented is null ? possible :
            matching.Length > 0 && !documented.Contains(query, StringComparison.OrdinalIgnoreCase)
                ? documented + " | " + possible : documented;
    }

    public string Details => DetailsForQuery("");
    public string DetailsForQuery(string query) => (Definition?.Details ?? "No tag definition is available.") +
        (BinaryCandidates.Count == 0 ? "" : $"\n\n{BinaryCandidates.Count} binary string match(es), not proof of allocation ownership or purpose. " +
            "Cached files may no longer be loaded. Four-byte strings can occur by chance.\n" +
            string.Join("\n", CandidatesForQuery(query).Take(10).Select(match =>
                $"{match.Path} [{(match.Cached ? "cached" : "scanned")}, SHA-256 {match.Sha256}]")) +
            (BinaryCandidates.Count > 10 ? $"\n{BinaryCandidates.Count - 10} more matches are retained in the local binary scan cache." : ""));

    private IEnumerable<PoolTagBinaryMatch> CandidatesForQuery(string query) => query.Length == 0 ? BinaryCandidates :
        BinaryCandidates.Where(match => match.Path.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Concat(BinaryCandidates.Where(match => !match.Path.Contains(query, StringComparison.OrdinalIgnoreCase)));

    public bool Matches(string query) =>
        Tag.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        Definition?.Binary.Contains(query, StringComparison.OrdinalIgnoreCase) == true ||
        Definition?.Purpose.Contains(query, StringComparison.OrdinalIgnoreCase) == true ||
        BinaryCandidates.Any(match => match.Path.Contains(query, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// RAMMap-style breakdown: asks the memory manager for the use and list of every physical page (Superfetch PFN query).
/// A full scan of 96 GB costs ~2 s of one core, so callers run it on demand, never per tick. Requires elevation.
/// </summary>
public static unsafe partial class PhysicalMemoryUse
{
    private const int PageSize = 4096;
    private const int Batch = 65536;
    private const int SystemSuperfetchInformation = 79;
    private const int SystemPoolTagInformation = 22;
    private const int SuperfetchMemoryRanges = 17;
    private const int SuperfetchPfnQuery = 6;
    private const uint StatusInfoLengthMismatch = 0xC0000004;
    private static readonly object ScanLock = new();

    private static readonly (string Name, string Description)[] UseNames =
    [
        ("Process private", "Memory owned by one process (heaps, stacks, private data)"),
        ("Mapped file", "File contents mapped into memory, including cached DLLs and EXEs"),
        ("Shareable", "Pagefile-backed sections that processes can share"),
        ("Page table", "Page tables that map virtual addresses to physical pages"),
        ("Paged pool", "Kernel and driver allocations that can be paged out"),
        ("Nonpaged pool", "Kernel and driver allocations that always stay in RAM"),
        ("System PTE", "Kernel mappings such as driver images and I/O buffers"),
        ("Session private", "Per-session kernel memory (desktop, win32k)"),
        ("Metafile", "File system metadata (MFT, directories)"),
        ("AWE", "Locked pages allocated with Address Windowing Extensions"),
        ("Driver locked", "Pages drivers locked in RAM, including VM memory"),
        ("Kernel stack", "Kernel-mode thread stacks"),
    ];

    public static PhysicalMemoryScan Scan()
    {
        lock (ScanLock)
        {
            try
            {
                using var token = ScanToken();
                return WindowsIdentity.RunImpersonated(token, ScanCore);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                return PhysicalMemoryScan.Failed(exception.Message);
            }
        }
    }

    private static PhysicalMemoryScan ScanCore()
    {
        var stopwatch = Stopwatch.StartNew();
        var ranges = Ranges(out var rangeStatus);
        if (ranges.Count == 0)
        {
            return PhysicalMemoryScan.Failed($"Windows could not read the memory details (error 0x{rangeStatus:X8}).");
        }

        var counts = new long[16, 8];
        var length = 16 + 176 + Batch * 24;
        var request = (byte*)NativeMemory.AllocZeroed((nuint)length);
        try
        {
            var entries = (long*)(request + 16 + 176);
            foreach (var (basePage, pageCount) in ranges)
            {
                for (long offset = 0; offset < pageCount; offset += Batch)
                {
                    var count = (int)Math.Min(Batch, pageCount - offset);
                    *(uint*)request = 1;
                    *(uint*)(request + 4) = 1;
                    *(long*)(request + 8) = count;
                    for (var index = 0; index < count; index++)
                    {
                        entries[index * 3] = 0;
                        entries[index * 3 + 1] = basePage + offset + index;
                        entries[index * 3 + 2] = 0;
                    }

                    var status = Superfetch(SuperfetchPfnQuery, request, 16 + 176 + count * 24);
                    if (status != 0)
                    {
                        return PhysicalMemoryScan.Failed($"Windows could not read the memory details (error 0x{status:X8}).");
                    }

                    for (var index = 0; index < count; index++)
                    {
                        var information = (ulong)entries[index * 3];
                        counts[(int)(information & 0xF), (int)((information >> 4) & 7)]++;
                    }
                }
            }
        }
        finally
        {
            NativeMemory.Free(request);
        }

        long zero = 0, free = 0, bad = 0, total = 0;
        var rows = new List<PhysicalMemoryUseRow>();
        long otherActive = 0, otherStandby = 0, otherModified = 0, otherTransition = 0;
        for (var use = 0; use < 16; use++)
        {
            zero += counts[use, 0];
            free += counts[use, 1];
            bad += counts[use, 5];
            for (var list = 0; list < 8; list++)
            {
                total += counts[use, list];
            }

            var active = counts[use, 6] * PageSize;
            var standby = counts[use, 2] * PageSize;
            var modified = (counts[use, 3] + counts[use, 4]) * PageSize;
            var transition = counts[use, 7] * PageSize;
            if (use >= UseNames.Length)
            {
                otherActive += active;
                otherStandby += standby;
                otherModified += modified;
                otherTransition += transition;
            }
            else if (active + standby + modified + transition > 0)
            {
                rows.Add(new PhysicalMemoryUseRow(UseNames[use].Name, UseNames[use].Description, active, standby, modified, transition));
            }
        }

        if (otherActive + otherStandby + otherModified + otherTransition > 0)
        {
            rows.Add(new PhysicalMemoryUseRow("Other", "Page uses Windows does not document", otherActive, otherStandby, otherModified, otherTransition));
        }

        rows.Sort((left, right) => right.TotalBytes.CompareTo(left.TotalBytes));
        return new PhysicalMemoryScan(rows, zero * PageSize, free * PageSize, bad * PageSize, total * PageSize,
            DateTimeOffset.Now, stopwatch.Elapsed, null);
    }

    private static List<(long Base, long Count)> Ranges(out uint status)
    {
        var buffer = (byte*)NativeMemory.AllocZeroed(1 << 16);
        try
        {
            *(uint*)buffer = 2;
            status = Superfetch(SuperfetchMemoryRanges, buffer, 1 << 16);
            var countOffset = 8;
            var firstRange = 16;
            if (status != 0)
            {
                NativeMemory.Clear(buffer, 1 << 16);
                *(uint*)buffer = 1;
                status = Superfetch(SuperfetchMemoryRanges, buffer, 1 << 16);
                countOffset = 4;
                firstRange = 8;
            }

            var ranges = new List<(long, long)>();
            if (status != 0)
            {
                return ranges;
            }

            var count = Math.Min(*(uint*)(buffer + countOffset), (uint)(((1 << 16) - firstRange) / 16));
            for (var index = 0; index < count; index++)
            {
                var range = buffer + firstRange + index * 16;
                if (*(long*)(range + 8) > 0)
                {
                    ranges.Add((*(long*)range, *(long*)(range + 8)));
                }
            }

            return ranges;
        }
        finally
        {
            NativeMemory.Free(buffer);
        }
    }

    /// <summary>Kernel pool usage by tag. Loads binary cache metadata once; never scans images here.</summary>
    public static IReadOnlyList<PoolTagRow> PoolTags()
    {
        uint length = 1 << 18;
        var buffer = NativeMemory.Alloc(length);
        try
        {
            var status = NtQuerySystemInformation(SystemPoolTagInformation, buffer, length, out var needed);
            for (var attempt = 0; status == StatusInfoLengthMismatch && attempt < 4; attempt++)
            {
                NativeMemory.Free(buffer);
                length = Math.Max(needed, length * 2) + 65536;
                buffer = NativeMemory.Alloc(length);
                status = NtQuerySystemInformation(SystemPoolTagInformation, buffer, length, out needed);
            }

            if (status != 0)
            {
                return [];
            }

            var count = Math.Min(*(uint*)buffer, (length - 8) / 40);
            var catalog = PoolTagCatalog.Default;
            var binaries = PoolTagBinaryScanner.Default;
            var rows = new List<PoolTagRow>((int)count);
            var tag = stackalloc char[4];
            for (var index = 0; index < count; index++)
            {
                var entry = (byte*)buffer + 8 + index * 40;
                var paged = *(long*)(entry + 16);
                var nonPaged = *(long*)(entry + 32);
                if (paged + nonPaged <= 0)
                {
                    continue;
                }

                for (var character = 0; character < 4; character++)
                {
                    var value = entry[character];
                    tag[character] = value is >= 0x20 and < 0x7F ? (char)value : '?';
                }

                var allocations = (long)*(uint*)(entry + 4) - *(uint*)(entry + 8) + *(uint*)(entry + 24) - *(uint*)(entry + 28);
                var name = new string(tag, 0, 4).TrimEnd();
                rows.Add(new PoolTagRow(name, paged, nonPaged, Math.Max(0, allocations))
                {
                    Definition = catalog.Find(name),
                    BinaryCandidates = binaries.Find(name),
                });
            }

            return rows;
        }
        finally
        {
            NativeMemory.Free(buffer);
        }
    }

    private static uint Superfetch(int informationClass, void* data, int length)
    {
        var information = stackalloc byte[32];
        new Span<byte>(information, 32).Clear();
        *(uint*)information = 45;
        *(uint*)(information + 4) = 0x6B756843;
        *(int*)(information + 8) = informationClass;
        *(void**)(information + 16) = data;
        *(uint*)(information + 24) = (uint)length;
        return NtQuerySystemInformation(SystemSuperfetchInformation, information, 32, out _);
    }

    private static SafeAccessTokenHandle ScanToken()
    {
        if (!OpenProcessToken(GetCurrentProcess(), 0xA, out var processToken))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "Could not read the process token.");
        using (processToken)
        {
            if (!DuplicateTokenEx(processToken, 0x2E, 0, 2, 2, out var token))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "Could not create a memory-scan token.");
            try
            {
                EnablePrivilege(token, "SeProfileSingleProcessPrivilege", required: true);
                EnablePrivilege(token, "SeDebugPrivilege", required: false);
                return token;
            }
            catch { token.Dispose(); throw; }
        }
    }

    private static void EnablePrivilege(SafeAccessTokenHandle token, string name, bool required)
    {
        if (!LookupPrivilegeValueW(null, name, out var luid))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), $"Could not look up {name}.");
        var privileges = new TokenPrivileges { Count = 1, Luid = luid, Attributes = 2 };
        if ((!AdjustTokenPrivileges(token, false, &privileges, 0, 0, 0) || Marshal.GetLastPInvokeError() != 0) && required)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), $"Memory collection requires {name} and administrator rights.");
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TokenPrivileges
    {
        public uint Count;
        public long Luid;
        public uint Attributes;
    }

    [LibraryImport("ntdll.dll")]
    private static partial uint NtQuerySystemInformation(int informationClass, void* information, uint length, out uint returned);

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DuplicateTokenEx(SafeAccessTokenHandle existing, uint access, nint attributes,
        int level, int type, out SafeAccessTokenHandle token);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(nint process, uint access, out SafeAccessTokenHandle token);

    [LibraryImport("advapi32.dll", EntryPoint = "LookupPrivilegeValueW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool LookupPrivilegeValueW(string? system, string name, out long luid);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AdjustTokenPrivileges(SafeAccessTokenHandle token, [MarshalAs(UnmanagedType.Bool)] bool disableAll,
        TokenPrivileges* newState, int length, nint previous, nint returned);

}
