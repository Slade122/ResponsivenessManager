using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;
using System.Text;

namespace ResponsivenessManager.Core.Hardware;

public readonly record struct CpuLogicalProcessorId(ushort Group, byte Number)
{
    public override string ToString() => FormattableString.Invariant($"{Group},{Number}");

    public static bool TryParse(string? value, out CpuLogicalProcessorId id)
    {
        id = default;
        if (value is null) return false;
        var parts = value.Split(',');
        if (parts.Length != 2 ||
            !ushort.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var group) ||
            !byte.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
            number >= 64) return false;
        id = new(group, number);
        return true;
    }
}

public sealed record CpuCore(string Id, int Index, IReadOnlyList<CpuLogicalProcessorId> Processors,
    int? PackageId, int? NumaNode, int? CacheId, long? CacheBytes, int? DieId,
    byte? EfficiencyClass, string? CoreType, uint? CcdId);

/// <summary>CacheId identifies a shared unified L3, never an inferred CCD. Missing labels are unknown.</summary>
public sealed record CpuTopology(IReadOnlyList<CpuCore> Cores, string Source, string? Status)
{
    public string Signature
    {
        get
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
            foreach (var core in Cores.OrderBy(c => c.Id, StringComparer.Ordinal))
            {
                writer.Write(core.Id);
                writer.Write(core.Index);
                writer.Write(core.Processors.Count);
                foreach (var processor in core.Processors.OrderBy(p => p.Group).ThenBy(p => p.Number))
                {
                    writer.Write(processor.Group);
                    writer.Write(processor.Number);
                }
                writer.Write(FormattableString.Invariant(
                    $"{core.PackageId}|{core.NumaNode}|{core.CacheId}|{core.CacheBytes}|{core.DieId}|{core.EfficiencyClass}|{core.CcdId}"));
                writer.Write(core.CoreType is not null);
                if (core.CoreType is not null) writer.Write(core.CoreType);
            }
            writer.Flush();
            return Convert.ToHexString(SHA256.HashData(stream.GetBuffer().AsSpan(0, (int)stream.Length)));
        }
    }
}

public static partial class CpuTopologyReader
{
    private const string NativeSource = "GetLogicalProcessorInformationEx";
    private const int MaximumBufferBytes = 32 * 1024 * 1024;
    private sealed record Relationship(int Kind, CpuLogicalProcessorId[] Processors,
        int? Node = null, long? Bytes = null, byte? Efficiency = null);

    /// <summary>
    /// One-shot discovery on an owned worker; callers should cache the result, not call per sample.
    /// Status describes unavailable classification and incomplete or ambiguous native coverage.
    /// </summary>
    public static CpuTopology Read()
    {
        if (!OperatingSystem.IsWindows() ||
            RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
            return new(Array.AsReadOnly(Array.Empty<CpuCore>()), NativeSource,
                "Topology unavailable: requires Windows x64 or ARM64.");

        CpuTopology? result = null;
        var worker = new Thread(() =>
        {
            CpuTopology? topology = null;
            try
            {
                topology = Parse(CaptureNative());
                result = Classify(topology);
            }
            catch (Exception exception)
            {
                result = AddStatus(topology ?? new(Array.AsReadOnly(Array.Empty<CpuCore>()), NativeSource, null),
                    $"Discovery incomplete: {exception.GetType().Name}: {exception.Message}");
            }
        }) { IsBackground = true, Name = "CPU topology discovery" };
        worker.Start();
        worker.Join();
        return result!;
    }

    internal static byte[] CaptureNative()
    {
        uint length = 0;
        if (GetLogicalProcessorInformationEx(0xffff, null, ref length) ||
            Marshal.GetLastWin32Error() != 122)
            throw new InvalidOperationException($"Topology size query failed (Win32 {Marshal.GetLastWin32Error()}).");
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (length is < 8 or > MaximumBufferBytes)
                throw new InvalidOperationException($"Invalid topology buffer length: {length}.");
            var buffer = new byte[length];
            var actual = length;
            if (GetLogicalProcessorInformationEx(0xffff, buffer, ref actual))
            {
                if (actual > buffer.Length)
                    throw new InvalidOperationException("Native topology exceeded its buffer.");
                return buffer.AsSpan(0, (int)actual).ToArray();
            }
            var error = Marshal.GetLastWin32Error();
            if (error != 122)
                throw new InvalidOperationException($"Topology query failed (Win32 {error}).");
            length = actual;
        }
        throw new InvalidOperationException("Topology changed repeatedly during discovery; retry later.");
    }

    internal static CpuTopology Parse(ReadOnlySpan<byte> buffer)
    {
        var relationships = new List<Relationship>();
        var active = new HashSet<CpuLogicalProcessorId>();
        var status = new SortedSet<string>(StringComparer.Ordinal);
        var sawGroups = false;
        for (var offset = 0; offset < buffer.Length;)
        {
            if (buffer.Length - offset < 8)
            {
                status.Add("Truncated native record header.");
                break;
            }
            var kind = (int)U32(buffer[offset..]);
            var size = U32(buffer[(offset + 4)..]);
            if (size < 8 || size > buffer.Length - offset)
            {
                status.Add("Invalid native record size; remaining records were not decoded.");
                break;
            }
            var payload = buffer.Slice(offset + 8, (int)size - 8);
            try
            {
                switch (kind)
                {
                    case 0: // Core
                    case 3: // Package
                    case 5: // Die (not necessarily an AMD CCD)
                        Require(payload.Length >= 24);
                        relationships.Add(new(kind, Masks(payload, 24, U16(payload[22..])),
                            Efficiency: kind == 0 ? payload[1] : null));
                        break;
                    case 1:
                    case 6: // NUMA node Ex
                        Require(payload.Length >= 24 && U32(payload) <= int.MaxValue);
                        var count = U16(payload[22..]);
                        relationships.Add(new(1, Masks(payload, 24, count == 0 ? 1 : count),
                            Node: (int)U32(payload)));
                        break;
                    case 2:
                        Require(payload.Length >= 32);
                        count = U16(payload[30..]);
                        var processors = Masks(payload, 32, count == 0 ? 1 : count);
                        if (payload[0] == 3 && U32(payload[8..]) == 0)
                            relationships.Add(new(2, processors, Bytes: U32(payload[4..])));
                        break;
                    case 4:
                        Require(payload.Length >= 24);
                        count = U16(payload[2..]);
                        Require(count > 0 && count <= U16(payload) && count <= (payload.Length - 24) / 48);
                        var groupProcessors = new HashSet<CpuLogicalProcessorId>();
                        for (ushort group = 0; group < count; group++)
                        {
                            var info = payload.Slice(24 + group * 48, 48);
                            var mask = BinaryPrimitives.ReadUInt64LittleEndian(info[40..]);
                            Require(info[0] <= 64 && info[1] <= info[0] &&
                                System.Numerics.BitOperations.PopCount(mask) == info[1]);
                            AddMask(groupProcessors, mask, group);
                        }
                        active.UnionWith(groupProcessors);
                        sawGroups = true;
                        break;
                    case 7: // Module is intentionally not called CCD.
                        break;
                    default:
                        status.Add($"Unknown native relationship {kind}; ignored.");
                        break;
                }
            }
            catch (InvalidDataException)
            {
                status.Add($"Malformed native relationship {kind}; ignored.");
            }
            offset += (int)size;
        }

        var coreRecords = relationships.Where(r => r.Kind == 0).ToArray();
        var occurrences = coreRecords.SelectMany(r => r.Processors).GroupBy(p => p)
            .ToDictionary(g => g.Key, g => g.Count());
        var valid = coreRecords.Where(r => r.Processors.All(p => occurrences[p] == 1 &&
            (!sawGroups || active.Contains(p)))).OrderBy(r => r.Processors[0].Group)
            .ThenBy(r => r.Processors[0].Number).ToArray();
        if (valid.Length != coreRecords.Length)
            status.Add("Conflicting core memberships or inactive processors; affected cores omitted.");

        // IDs are assigned by sorted membership, not native record order.
        var maps = new Dictionary<int, Relationship[]>();
        foreach (var kind in new[] { 1, 2, 3, 5 })
            maps[kind] = relationships.Where(r => r.Kind == kind)
                .OrderBy(r => r.Processors[0].Group).ThenBy(r => r.Processors[0].Number)
                .ThenBy(r => string.Join(";", r.Processors), StringComparer.Ordinal).ToArray();

        var cores = new List<CpuCore>();
        foreach (var core in valid)
        {
            (int? Id, Relationship? Value) Match(int kind)
            {
                var candidates = maps[kind].Select((r, i) => (r, i))
                    .Where(x => x.r.Processors.Intersect(core.Processors).Any()).ToArray();
                if (candidates.Length == 1 && core.Processors.All(candidates[0].r.Processors.Contains))
                    return (candidates[0].i, candidates[0].r);
                if (candidates.Length != 0)
                    status.Add($"Ambiguous relationship {kind}; affected labels omitted.");
                return (null, null);
            }
            var package = Match(3);
            var node = Match(1);
            var cache = Match(2);
            var die = Match(5);
            cores.Add(new($"core:{string.Join(";", core.Processors)}", cores.Count,
                Array.AsReadOnly(core.Processors), package.Id, node.Value?.Node, cache.Id,
                cache.Value?.Bytes, die.Id, core.Efficiency, null, null));
        }
        if (cores.Count == 0) status.Add("No valid physical core membership available.");
        var covered = cores.SelectMany(c => c.Processors).ToHashSet();
        if (sawGroups)
        {
            if (!covered.SetEquals(active))
                status.Add($"Partial core coverage: {covered.Count}/{active.Count} active logical processors.");
        }
        else status.Add("Active processor mask coverage unavailable.");
        foreach (var (kind, label) in new[] { (3, "Package"), (1, "NUMA"), (2, "Shared L3 cache"), (5, "Die") })
        {
            var count = cores.Count(c => kind switch
            {
                3 => c.PackageId.HasValue, 1 => c.NumaNode.HasValue,
                2 => c.CacheId.HasValue, _ => c.DieId.HasValue
            });
            if (count < cores.Count) status.Add($"{label} coverage: {count}/{cores.Count} cores.");
        }
        return new(cores.AsReadOnly(), NativeSource, status.Count == 0 ? null : string.Join(" ", status));
    }

    private static CpuLogicalProcessorId[] Masks(ReadOnlySpan<byte> payload, int start, int count)
    {
        Require(count > 0 && count <= (payload.Length - start) / 16);
        var processors = new HashSet<CpuLogicalProcessorId>();
        for (var i = 0; i < count; i++)
        {
            var mask = payload.Slice(start + i * 16, 16);
            var bits = BinaryPrimitives.ReadUInt64LittleEndian(mask);
            Require(bits != 0);
            var before = processors.Count;
            AddMask(processors, bits, U16(mask[8..]));
            Require(processors.Count - before == System.Numerics.BitOperations.PopCount(bits));
        }
        return processors.OrderBy(p => p.Group).ThenBy(p => p.Number).ToArray();
    }

    private static void AddMask(HashSet<CpuLogicalProcessorId> processors, ulong mask, ushort group)
    {
        for (byte number = 0; number < 64; number++)
            if ((mask & (1UL << number)) != 0) processors.Add(new(group, number));
    }

    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidDataException();
    }

    private static ushort U16(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt16LittleEndian(bytes);
    private static uint U32(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32LittleEndian(bytes);
    private static CpuTopology AddStatus(CpuTopology topology, string status) =>
        topology with { Status = topology.Status is null ? status : $"{topology.Status} {status}" };

    internal readonly record struct CpuIdRegisters(uint Eax, uint Ebx, uint Ecx, uint Edx);
    internal sealed record AmdDomain(uint ApicId, uint CoreId, uint CcdId, uint SocketId);

    /// <summary>
    /// AMD Fn8000_0026: Core=1, Complex=2, CCD=3, Socket=4.
    /// A level's shift removes that level's low identifier bits. Thus the shift BELOW
    /// CCD (Complex) identifies the CCD; using the CCD shift would collapse to socket.
    /// Requires the complete known hierarchy; virtualized/unknown layouts remain unlabeled.
    /// </summary>
    internal static AmdDomain? DecodeAmdDomains(IReadOnlyList<CpuIdRegisters> levels)
    {
        if (levels.Count != 5 || ((levels[4].Ecx >> 8) & 255) != 0) return null;
        uint previousShift = 0;
        uint previousCount = 0;
        var apic = levels[0].Edx;
        for (var i = 0; i < 4; i++)
        {
            var level = levels[i];
            var shift = level.Eax & 31;
            var count = level.Ebx & 65535;
            if (((level.Ecx >> 8) & 255) != i + 1 || (level.Ecx & 255) != i ||
                count == 0 || count < previousCount || shift < previousShift ||
                count > (1UL << (int)shift) || level.Edx != apic) return null;
            previousShift = shift;
            previousCount = count;
        }
        return new(apic, apic >> (int)(levels[0].Eax & 31),
            apic >> (int)(levels[1].Eax & 31), apic >> (int)(levels[2].Eax & 31));
    }

    internal static string? IntelCoreType(bool hybrid, uint leaf1AEax) =>
        !hybrid ? null : (leaf1AEax >> 24) switch { 0x40 => "P", 0x20 => "E-family", _ => null };

    private static CpuIdRegisters Cpuid(uint leaf, uint subleaf = 0)
    {
        var value = X86Base.CpuId(unchecked((int)leaf), (int)subleaf);
        return new((uint)value.Eax, (uint)value.Ebx, (uint)value.Ecx, (uint)value.Edx);
    }

    private static CpuTopology Classify(CpuTopology topology)
    {
        if (topology.Cores.Count == 0) return topology;
        if (!X86Base.IsSupported)
            return AddStatus(topology, "Vendor core/CCD classification unavailable on this architecture; Windows efficiency classes retained.");

        var types = new Dictionary<CpuLogicalProcessorId, string?>();
        var domains = new Dictionary<CpuLogicalProcessorId, AmdDomain>();
        var notes = new SortedSet<string>(StringComparer.Ordinal);
        bool sawAmd = false;
        foreach (var core in topology.Cores)
        foreach (var processor in core.Processors)
        {
            var affinity = new GroupAffinity { Mask = 1UL << processor.Number, Group = processor.Group };
            if (!SetThreadGroupAffinity(GetCurrentThread(), in affinity, out var previous))
            {
                notes.Add($"Vendor classification partial: thread affinity denied (Win32 {Marshal.GetLastWin32Error()}).");
                continue;
            }
            try
            {
                GetCurrentProcessorNumberEx(out var current);
                if (current.Group != processor.Group || current.Number != processor.Number)
                {
                    notes.Add("Vendor classification partial: intended processor could not be verified.");
                    continue;
                }
                var leaf0 = Cpuid(0);
                var intel = leaf0.Ebx == 0x756e6547 && leaf0.Edx == 0x49656e69 && leaf0.Ecx == 0x6c65746e;
                var amd = leaf0.Ebx == 0x68747541 && leaf0.Edx == 0x69746e65 && leaf0.Ecx == 0x444d4163;
                if (intel)
                {
                    var hybrid = leaf0.Eax >= 7 && (Cpuid(7).Edx & (1U << 15)) != 0;
                    var type = IntelCoreType(hybrid, leaf0.Eax >= 0x1a ? Cpuid(0x1a).Eax : 0);
                    types[processor] = type;
                    if (hybrid && type is null)
                        notes.Add("Intel hybrid core type unavailable/unknown on some processors.");
                }
                else if (amd)
                {
                    sawAmd = true;
                    if (Cpuid(0x80000000).Eax < 0x80000026) continue;
                    var levels = new List<CpuIdRegisters>();
                    for (uint level = 0; level < 8; level++)
                    {
                        var registers = Cpuid(0x80000026, level);
                        levels.Add(registers);
                        if (((registers.Ecx >> 8) & 255) == 0) break;
                    }
                    var domain = DecodeAmdDomains(levels);
                    if (domain is not null) domains.Add(processor, domain);
                }
                else notes.Add("Vendor core/CCD classification unsupported; Windows topology retained.");
            }
            finally
            {
                if (!SetThreadGroupAffinity(GetCurrentThread(), in previous, out _))
                    throw new InvalidOperationException(
                        $"Discovery thread affinity restoration failed (Win32 {Marshal.GetLastWin32Error()}); classification stopped.");
            }
        }

        var amdVerified = sawAmd && ValidateAmdMapping(topology.Cores, domains);
        if (sawAmd && !amdVerified)
            notes.Add("AMD CCD classification unavailable: CPUID 80000026 hierarchy not exposed or mapping unverified; shared L3 is not a CCD.");
        var classified = topology.Cores.Select(core =>
        {
            var labels = core.Processors.Select(p => types.GetValueOrDefault(p)).Distinct().ToArray();
            if (labels.Length > 1)
                notes.Add("Inconsistent vendor core types within native SMT membership; affected labels omitted.");
            return core with
            {
                CoreType = labels.Length == 1 ? labels[0] : null,
                CcdId = amdVerified ? domains[core.Processors[0]].CcdId : null
            };
        }).ToArray();
        topology = topology with { Cores = Array.AsReadOnly(classified) };
        return notes.Count == 0 ? topology : AddStatus(topology, string.Join(" ", notes));
    }

    internal static bool ValidateAmdMapping(IReadOnlyList<CpuCore> cores,
        IReadOnlyDictionary<CpuLogicalProcessorId, AmdDomain> domains)
    {
        var all = cores.SelectMany(c => c.Processors).ToArray();
        if (all.Length == 0 || all.Any(p => !domains.ContainsKey(p)) ||
            all.Select(p => domains[p].ApicId).Distinct().Count() != all.Length ||
            cores.Any(c => c.PackageId is null ||
                c.Processors.Select(p => domains[p].CoreId).Distinct().Count() != 1 ||
                c.Processors.Select(p => domains[p].CcdId).Distinct().Count() != 1 ||
                c.Processors.Select(p => domains[p].SocketId).Distinct().Count() != 1))
            return false;
        if (cores.Select(c => domains[c.Processors[0]].CoreId).Distinct().Count() != cores.Count) return false;
        var packages = cores.GroupBy(c => c.PackageId).ToArray();
        return packages.All(g => g.Select(c => domains[c.Processors[0]].SocketId).Distinct().Count() == 1) &&
            packages.Select(g => domains[g.First().Processors[0]].SocketId).Distinct().Count() == packages.Length;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GroupAffinity
    {
        public ulong Mask;
        public ushort Group;
        public ushort Reserved0, Reserved1, Reserved2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessorNumber
    {
        public ushort Group;
        public byte Number, Reserved;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLogicalProcessorInformationEx(int relationship,
        [Out] byte[]? buffer, ref uint returnedLength);

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadGroupAffinity(nint thread, in GroupAffinity affinity,
        out GroupAffinity previousAffinity);

    [DllImport("kernel32.dll")]
    private static extern void GetCurrentProcessorNumberEx(out ProcessorNumber processorNumber);
}
