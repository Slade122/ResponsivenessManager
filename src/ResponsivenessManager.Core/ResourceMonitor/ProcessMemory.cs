using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using ResponsivenessManager.Core.Recording;

namespace ResponsivenessManager.Core.ResourceMonitor;

public sealed record ProcessMemoryRegion(ulong Address, ulong Length, uint State, uint Protection, uint Type);
public sealed record ProcessMemoryRegionPage(IReadOnlyList<ProcessMemoryRegion> Regions, ulong NextAddress, bool Complete);
public sealed record ProcessMemoryBlock(ulong Address, int RequestedLength, byte[] Data);
public sealed record ProcessMemorySearchResult(IReadOnlyList<ulong> Matches, ulong BytesAttempted, bool HasGaps, bool Limited);
public enum ProcessMemoryTextEncoding { Utf8, Utf16LittleEndian }

/// <summary>
/// Bounded, read-only access to a live process. Results are not snapshots: mappings and bytes can
/// change concurrently. Blocks with fewer bytes than requested represent inaccessible/partial memory.
/// Addresses and lengths are bytes; creation times use Windows FILETIME units.
/// </summary>
public static class ProcessMemory
{
    public const int MaximumReadBytes = 16 * 1024 * 1024;
    public const int MaximumSearchBytes = 64 * 1024 * 1024;
    public const ulong MaximumRangeBytes = 256UL * 1024 * 1024;
    public const int MaximumRegions = 4096;
    public const int MaximumMatches = 10000;
    private const int PageSize = 4096;
    private const uint MemCommit = 0x1000;

    /// <summary>Enumerates at most maxRegions mappings intersecting the bounded range. Resume at NextAddress.</summary>
    public static ProcessMemoryRegionPage Regions(ProcessIdentity identity, ulong address, ulong length,
        int maxRegions, CancellationToken cancellationToken = default)
    {
        var end = RangeEnd(address, length);
        if (maxRegions is < 1 or > MaximumRegions) throw new ArgumentOutOfRangeException(nameof(maxRegions));
        cancellationToken.ThrowIfCancellationRequested();
        using var target = Target.Open(identity);
        try
        {
            var regions = new List<ProcessMemoryRegion>();
            var cursor = address;
            while (cursor < end && regions.Count < maxRegions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var region = Query(target.Handle, cursor);
                var next = Math.Min(end, RegionEnd(region, cursor));
                regions.Add(new(cursor, next - cursor, region.State, region.Protect, region.Type));
                cursor = next;
            }
            cancellationToken.ThrowIfCancellationRequested();
            return new(regions, cursor, cursor == end);
        }
        finally { target.Validate(); }
    }

    /// <summary>Reads a bounded range in page-sized blocks; gaps and partial reads are retained explicitly.</summary>
    public static IReadOnlyList<ProcessMemoryBlock> Read(ProcessIdentity identity, ulong address, int length,
        CancellationToken cancellationToken = default)
    {
        if (length is < 1 or > MaximumReadBytes) throw new ArgumentOutOfRangeException(nameof(length));
        var end = RangeEnd(address, (ulong)length);
        cancellationToken.ThrowIfCancellationRequested();
        using var target = Target.Open(identity);
        try
        {
            var blocks = new List<ProcessMemoryBlock>();
            for (var cursor = address; cursor < end;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = PageCount(cursor, end);
                var data = ReadBlock(target.Handle, cursor, count);
                blocks.Add(new(cursor, count, data));
                cursor += (uint)count;
            }
            cancellationToken.ThrowIfCancellationRequested();
            return blocks;
        }
        finally { target.Validate(); }
    }

    /// <summary>Searches a selected range for exact, case-sensitive encoded bytes.</summary>
    public static ProcessMemorySearchResult Search(ProcessIdentity identity, ulong address, ulong length,
        string text, ProcessMemoryTextEncoding encoding, int maxBytes, int maxMatches, int maxRegions,
        CancellationToken cancellationToken = default) =>
        SearchCore(identity, address, RangeEnd(address, length), text, encoding, maxBytes, maxMatches, maxRegions, cancellationToken);

    /// <summary>Explicit opt-in to scanning the address space; all work and results remain bounded.</summary>
    public static ProcessMemorySearchResult SearchAll(ProcessIdentity identity, string text,
        ProcessMemoryTextEncoding encoding, int maxBytes, int maxMatches, int maxRegions,
        CancellationToken cancellationToken = default)
    {
        GetSystemInfo(out var info);
        return SearchCore(identity, (ulong)(nuint)info.MinimumAddress, checked((ulong)(nuint)info.MaximumAddress + 1),
            text, encoding, maxBytes, maxMatches, maxRegions, cancellationToken);
    }

    private static ProcessMemorySearchResult SearchCore(ProcessIdentity identity, ulong address, ulong end,
        string text, ProcessMemoryTextEncoding encoding, int maxBytes, int maxMatches, int maxRegions, CancellationToken token)
    {
        if (maxBytes is < 1 or > MaximumSearchBytes) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        if (maxMatches is < 1 or > MaximumMatches) throw new ArgumentOutOfRangeException(nameof(maxMatches));
        if (maxRegions is < 1 or > MaximumRegions) throw new ArgumentOutOfRangeException(nameof(maxRegions));
        ArgumentException.ThrowIfNullOrEmpty(text);
        var encoder = encoding switch
        {
            ProcessMemoryTextEncoding.Utf8 => new UTF8Encoding(false, true),
            ProcessMemoryTextEncoding.Utf16LittleEndian => (Encoding)new UnicodeEncoding(false, false, true),
            _ => throw new ArgumentOutOfRangeException(nameof(encoding))
        };
        if (text.Length > 4096 || encoder.GetByteCount(text) > 4096)
            throw new ArgumentException("The encoded search text must not exceed 4096 bytes.", nameof(text));
        var needle = encoder.GetBytes(text);
        token.ThrowIfCancellationRequested();
        using var target = Target.Open(identity);
        try
        {
            var matches = new List<ulong>();
            var carry = Array.Empty<byte>();
            ulong attempted = 0;
            var gaps = false;
            var cursor = address;
            var regionCount = 0;
            while (cursor < end && attempted < (ulong)maxBytes && matches.Count < maxMatches && regionCount < maxRegions)
            {
                token.ThrowIfCancellationRequested();
                var region = Query(target.Handle, cursor);
                regionCount++;
                var regionEnd = Math.Min(end, RegionEnd(region, cursor));
                if (!Readable(region))
                {
                    gaps = true;
                    carry = [];
                    cursor = regionEnd;
                    continue;
                }
                while (cursor < regionEnd && attempted < (ulong)maxBytes && matches.Count < maxMatches)
                {
                    token.ThrowIfCancellationRequested();
                    var count = Math.Min(PageCount(cursor, regionEnd), maxBytes - (int)attempted);
                    var data = ReadBlock(target.Handle, cursor, count);
                    attempted += (uint)count;
                    var combined = new byte[carry.Length + data.Length];
                    carry.CopyTo(combined, 0);
                    data.CopyTo(combined, carry.Length);
                    var offset = 0;
                    while (offset <= combined.Length - needle.Length && matches.Count < maxMatches)
                    {
                        var found = combined.AsSpan(offset).IndexOf(needle);
                        if (found < 0) break;
                        offset += found;
                        matches.Add(cursor - (ulong)carry.Length + (uint)offset);
                        offset++;
                    }
                    if (data.Length != count)
                    {
                        gaps = true;
                        carry = [];
                    }
                    else
                        carry = combined.AsSpan(Math.Max(0, combined.Length - (needle.Length - 1))).ToArray();
                    cursor += (uint)count;
                }
            }
            token.ThrowIfCancellationRequested();
            return new(matches, attempted, gaps, cursor < end || matches.Count == maxMatches);
        }
        finally { target.Validate(); }
    }

    /// <summary>Exports a completely readable bounded range to a new file; never replaces an existing file.</summary>
    public static void Export(ProcessIdentity identity, ulong address, int length, string destination,
        CancellationToken cancellationToken = default)
    {
        if (length is < 1 or > MaximumReadBytes) throw new ArgumentOutOfRangeException(nameof(length));
        var end = RangeEnd(address, (ulong)length);
        if (string.IsNullOrWhiteSpace(destination) || !Path.IsPathFullyQualified(destination))
            throw new ArgumentException("An absolute destination is required.", nameof(destination));
        cancellationToken.ThrowIfCancellationRequested();
        using var target = Target.Open(identity);
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".process-memory-{Guid.NewGuid():N}.partial");
        var created = false;
        try
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    for (var cursor = address; cursor < end;)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var count = PageCount(cursor, end);
                        var data = ReadBlock(target.Handle, cursor, count);
                        if (data.Length != count) throw new IOException("The selected memory range is not completely readable.");
                        file.Write(data);
                        cursor += (uint)count;
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    file.Flush(true);
                }
            }
            finally { target.Validate(); }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, destination, false);
            created = false;
        }
        finally { if (created) File.Delete(temporary); }
    }

    private static ulong RangeEnd(ulong address, ulong length)
    {
        if (length is 0 or > MaximumRangeBytes || address > (ulong)nint.MaxValue || length > (ulong)nint.MaxValue - address)
            throw new ArgumentOutOfRangeException(nameof(length), "Invalid or oversized address range.");
        return address + length;
    }

    private static int PageCount(ulong address, ulong end) =>
        (int)Math.Min(end - address, (ulong)(PageSize - address % PageSize));

    private static bool Readable(MemoryInformation region) =>
        region.State == MemCommit && (region.Protect & 0x100) == 0 &&
        (region.Protect & 0xff) is 0x02 or 0x04 or 0x08 or 0x20 or 0x40 or 0x80;

    private static byte[] ReadBlock(SafeProcessHandle process, ulong address, int count)
    {
        var region = Query(process, address);
        if (!Readable(region)) return [];
        count = (int)Math.Min((ulong)count, RegionEnd(region, address) - address);
        var buffer = new byte[count];
        ReadProcessMemory(process, (nint)(nuint)address, buffer, (nuint)count, out var read);
        var actual = (int)Math.Min((ulong)read, (ulong)count);
        if (actual != count) Array.Resize(ref buffer, actual);
        return buffer;
    }

    private static MemoryInformation Query(SafeProcessHandle process, ulong address)
    {
        if (VirtualQueryEx(process, (nint)(nuint)address, out var region, (nuint)Marshal.SizeOf<MemoryInformation>()) == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot query process memory.");
        return region;
    }

    private static ulong RegionEnd(MemoryInformation region, ulong cursor)
    {
        var start = (ulong)(nuint)region.BaseAddress;
        var size = (ulong)region.RegionSize;
        if (size == 0 || start > ulong.MaxValue - size || start + size <= cursor)
            throw new IOException("The process memory map changed during enumeration.");
        return start + size;
    }

    private sealed class Target : IDisposable
    {
        private readonly ProcessIdentity identity;
        public SafeProcessHandle Handle { get; }
        private Target(ProcessIdentity identity, SafeProcessHandle handle) { this.identity = identity; Handle = handle; }
        public static Target Open(ProcessIdentity identity)
        {
            ArgumentNullException.ThrowIfNull(identity);
            if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
                throw new PlatformNotSupportedException("A 64-bit Windows process is required.");
            if (identity.ProcessId <= 0 || identity.CreateTime <= 0)
                throw new ArgumentException("A valid process identity is required.", nameof(identity));
            var handle = OpenProcess(0x0410, false, (uint)identity.ProcessId);
            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new Win32Exception(error, "Cannot open the selected process.");
            }
            var target = new Target(identity, handle);
            try { target.Validate(); return target; }
            catch { target.Dispose(); throw; }
        }
        public void Validate()
        {
            if (!GetProcessTimes(Handle, out var created, out var exited, out _, out _) ||
                !GetExitCodeProcess(Handle, out var exitCode) || created != identity.CreateTime || exited != 0 || exitCode != 259)
                throw new InvalidOperationException("The process exited or its identity changed.");
        }
        public void Dispose() => Handle.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryInformation
    {
        public nint BaseAddress, AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public nuint RegionSize;
        public uint State, Protect, Type;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemInfo
    {
        public uint Architecture, PageSize;
        public nint MinimumAddress, MaximumAddress;
        public nuint ActiveProcessorMask;
        public uint NumberOfProcessors, ProcessorType, AllocationGranularity;
        public ushort ProcessorLevel, ProcessorRevision;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint processId);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nuint VirtualQueryEx(SafeProcessHandle process, nint address, out MemoryInformation information, nuint length);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(SafeProcessHandle process, nint address, [Out] byte[] buffer, nuint size, out nuint bytesRead);
    [DllImport("kernel32.dll")]
    private static extern void GetSystemInfo(out SystemInfo information);
}
