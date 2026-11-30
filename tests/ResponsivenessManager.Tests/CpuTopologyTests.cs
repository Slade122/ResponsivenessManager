using System.Buffers.Binary;
using System.Runtime.InteropServices;
using ResponsivenessManager.Core.Hardware;
using Xunit.Abstractions;

namespace ResponsivenessManager.Tests;

public sealed class CpuTopologyTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("0,0", true)]
    [InlineData("65535,63", true)]
    [InlineData("2,64", false)]
    [InlineData("-1,0", false)]
    [InlineData("65536,0", false)]
    [InlineData("0,256", false)]
    [InlineData("0,1,2", false)]
    [InlineData(" 0,1", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IdentityParsingIsStrictAndGroupAware(string? text, bool valid)
    {
        Assert.Equal(valid, CpuLogicalProcessorId.TryParse(text, out var id));
        if (valid) Assert.Equal(text, id.ToString());
    }

    [Fact]
    public void DecodesSparseNoncontiguousSmtAndMultipleRelationships()
    {
        var records = new[]
        {
            Processor(0, 7, (2, 0x8000000000000001)),
            Processor(0, 1, (4, 0x12)),
            Processor(3, 0, (2, 0x8000000000000001)),
            Processor(3, 0, (4, 0x12)),
            Processor(5, 0, (2, 0x8000000000000001)),
            Processor(5, 0, (4, 0x12)),
            Numa(19, true, (2, 0x8000000000000001)),
            Numa(27, false, (4, 0x12)),
            Cache(32 * 1024 * 1024, true, (2, 0x8000000000000001)),
            Cache(64 * 1024 * 1024, false, (4, 0x12))
        };
        var topology = CpuTopologyReader.Parse(Join(records));
        var first = topology.Cores[0];
        Assert.Equal(new[] { new CpuLogicalProcessorId(2, 0), new CpuLogicalProcessorId(2, 63) }, first.Processors);
        Assert.Equal(0, first.PackageId);
        Assert.Equal(19, first.NumaNode);
        Assert.Equal(0, first.CacheId);
        Assert.Equal(32L * 1024 * 1024, first.CacheBytes);
        Assert.Equal((byte)7, first.EfficiencyClass);
        Assert.Equal(1, topology.Cores[1].PackageId);
        Assert.Equal(27, topology.Cores[1].NumaNode);
        Assert.Equal(1, topology.Cores[1].DieId);
        Assert.All(topology.Cores, c => { Assert.Null(c.CcdId); Assert.Null(c.CoreType); });
        Assert.Contains("Active processor mask coverage unavailable", topology.Status);
        Assert.Equal(topology.Signature, CpuTopologyReader.Parse(Join(records.Reverse().ToArray())).Signature);
        Assert.Throws<NotSupportedException>(() => ((IList<CpuCore>)topology.Cores).Clear());
        Assert.Throws<NotSupportedException>(() => ((IList<CpuLogicalProcessorId>)first.Processors).Clear());
    }

    [Fact]
    public void CrossGroupCoreAndNumaAreNotFlattened()
    {
        var topology = CpuTopologyReader.Parse(Join(
            Processor(0, 0, (0, 1), (3, 1)),
            Processor(3, 0, (0, 1), (3, 1)),
            Numa(42, true, (0, 1), (3, 1)),
            Cache(123456, true, (0, 1), (3, 1))));
        var core = Assert.Single(topology.Cores);
        Assert.Equal(new[] { new CpuLogicalProcessorId(0, 0), new CpuLogicalProcessorId(3, 0) }, core.Processors);
        Assert.Equal(42, core.NumaNode);
        Assert.Equal(123456, core.CacheBytes);
    }

    [Theory]
    [InlineData(128)]
    [InlineData(256)]
    [InlineData(512)]
    public void RepresentativeLargeBuffersHaveExactUniqueMembership(int logicalCount)
    {
        var records = new List<byte[]>();
        var groups = logicalCount / 64;
        for (ushort group = 0; group < groups; group++)
        {
            for (var bit = 0; bit < 32; bit++)
                records.Add(Processor(0, 0, (group, (1UL << bit) | (1UL << (bit + 32)))));
            records.Add(Processor(3, 0, (group, ulong.MaxValue)));
            records.Add(Processor(5, 0, (group, ulong.MaxValue)));
            records.Add(Numa(group, true, (group, ulong.MaxValue)));
            records.Add(Cache(32 * 1024 * 1024, true, (group, ulong.MaxValue)));
        }
        records.Add(Groups(Enumerable.Repeat(ulong.MaxValue, groups).ToArray()));
        var topology = CpuTopologyReader.Parse(Join(records.ToArray()));
        Assert.Null(topology.Status);
        Assert.Equal(logicalCount / 2, topology.Cores.Count);
        Assert.Equal(logicalCount, topology.Cores.SelectMany(c => c.Processors).Distinct().Count());
        Assert.All(topology.Cores, c => Assert.Equal(2, c.Processors.Count));
    }

    [Fact]
    public void OverlapDoesNotInventOrDuplicateCoreMembership()
    {
        var topology = CpuTopologyReader.Parse(Join(
            Processor(0, 0, (0, 3)), Processor(0, 0, (0, 2)), Processor(0, 0, (0, 4)),
            Groups(7)));
        Assert.Equal(new CpuLogicalProcessorId(0, 2), Assert.Single(Assert.Single(topology.Cores).Processors));
        Assert.Contains("Partial core coverage: 1/3", topology.Status);
        Assert.Contains("Conflicting core memberships", topology.Status);
    }

    [Fact]
    public void AmbiguousRelationshipsRemainUnknown()
    {
        var topology = CpuTopologyReader.Parse(Join(Processor(0, 0, (0, 3)),
            Processor(3, 0, (0, 1)), Processor(3, 0, (0, 3)),
            Numa(1, true, (0, 1)), Numa(2, true, (0, 2))));
        var core = Assert.Single(topology.Cores);
        Assert.Null(core.PackageId);
        Assert.Null(core.NumaNode);
        Assert.Contains("Ambiguous relationship", topology.Status);
    }

    [Fact]
    public void NativeActiveMasksRejectStaleCoresAndDiscloseMissingProcessors()
    {
        var topology = CpuTopologyReader.Parse(Join(
            Processor(0, 0, (0, 1)), Processor(0, 0, (0, 2)), Groups(5)));
        Assert.Equal(new CpuLogicalProcessorId(0, 0), Assert.Single(Assert.Single(topology.Cores).Processors));
        Assert.Contains("Partial core coverage: 1/2", topology.Status);
    }

    [Fact]
    public void CacheLevelAndModuleNeverImplyCcdOrHybridType()
    {
        var l2 = Cache(1024, true, (0, 1));
        l2[8] = 2;
        var topology = CpuTopologyReader.Parse(Join(Processor(0, 200, (0, 1)),
            Processor(7, 0, (0, 1)), l2, Record(100, [])));
        var core = Assert.Single(topology.Cores);
        Assert.Null(core.CacheId);
        Assert.Null(core.CacheBytes);
        Assert.Null(core.CcdId);
        Assert.Null(core.DieId);
        Assert.Null(core.CoreType);
        Assert.Equal((byte)200, core.EfficiencyClass);
        Assert.Contains("Unknown native relationship 100", topology.Status);
    }

    [Fact]
    public void MalformedRecordsAreBoundedAndPreserveOnlyVerifiedRecords()
    {
        var valid = Processor(0, 0, (0, 1));
        var zeroSize = new byte[8];
        var tooLarge = new byte[8];
        Put32(tooLarge, 4, uint.MaxValue);
        foreach (var tail in new[] { zeroSize, tooLarge, new byte[3] })
        {
            var topology = CpuTopologyReader.Parse(Join(valid, tail, Processor(0, 0, (0, 2))));
            Assert.Single(topology.Cores);
            Assert.NotNull(topology.Status);
        }
        var missingMasks = Record(0, new byte[24]);
        var hugeCount = Processor(0, 0, (0, 2));
        Put16(hugeCount, 30, ushort.MaxValue);
        var duplicates = Processor(0, 0, (0, 1), (0, 1));
        var emptyMask = Processor(0, 0, (0, 0));
        var result = CpuTopologyReader.Parse(Join(missingMasks, hugeCount, duplicates, emptyMask, valid));
        Assert.Single(result.Cores);
        Assert.Contains("Malformed native relationship", result.Status);
        Assert.Empty(CpuTopologyReader.Parse([]).Cores);
    }

    [Fact]
    public void SignatureTracksOptionalLabelsAndIdentities()
    {
        var topology = CpuTopologyReader.Parse(Processor(0, 0, (0, 1)));
        var core = topology.Cores[0];
        foreach (var changed in new[]
        {
            core with { PackageId = 2 }, core with { NumaNode = 4 }, core with { CacheId = 6 },
            core with { CacheBytes = 100 }, core with { DieId = 1 }, core with { EfficiencyClass = 3 },
            core with { CoreType = "P" }, core with { CcdId = 2 }, core with { Index = 4 },
            core with { Id = "other" }, core with { Processors = new[] { new CpuLogicalProcessorId(2, 0) } }
        })
            Assert.NotEqual(topology.Signature, (topology with { Cores = new[] { changed } }).Signature);
    }

    [Theory]
    [InlineData(false, 0x40000000U, null)]
    [InlineData(true, 0x40000000U, "P")]
    [InlineData(true, 0x20000000U, "E-family")]
    [InlineData(true, 0x30000000U, null)]
    [InlineData(true, 0U, null)]
    public void IntelLabelsRequireVerifiedHybridLeaf(bool hybrid, uint eax, string? expected) =>
        Assert.Equal(expected, CpuTopologyReader.IntelCoreType(hybrid, eax));

    [Fact]
    public void AmdCcdUsesShiftBelowDieNotSocketCollapsingShift()
    {
        var first = CpuTopologyReader.DecodeAmdDomains(AmdLevels(0));
        var second = CpuTopologyReader.DecodeAmdDomains(AmdLevels(16));
        var nextSocket = CpuTopologyReader.DecodeAmdDomains(AmdLevels(64));
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotNull(nextSocket);
        Assert.Equal(0U, first.CcdId);
        Assert.Equal(1U, second.CcdId);
        Assert.Equal(first.SocketId, second.SocketId);
        Assert.NotEqual(first.SocketId, nextSocket.SocketId);
        var malformed = AmdLevels(16);
        malformed[1] = malformed[1] with { Eax = 0 };
        Assert.Null(CpuTopologyReader.DecodeAmdDomains(malformed));
        malformed = AmdLevels(16);
        malformed[2] = malformed[2] with { Edx = 17 };
        Assert.Null(CpuTopologyReader.DecodeAmdDomains(malformed));
        malformed = AmdLevels(16);
        malformed[0] = malformed[0] with { Ebx = 0 };
        Assert.Null(CpuTopologyReader.DecodeAmdDomains(malformed));
        Assert.Null(CpuTopologyReader.DecodeAmdDomains(AmdLevels(16)[..3]));
    }

    [Fact]
    public void AmdMappingRequiresUniqueApicsAndConsistentWindowsPackagesAndCores()
    {
        var topology = CpuTopologyReader.Parse(Join(
            Processor(0, 0, (0, 3)), Processor(0, 0, (0, 12)), Processor(3, 0, (0, 15))));
        var processors = topology.Cores.SelectMany(c => c.Processors).ToArray();
        var domains = processors.Select((p, i) => (p, d: CpuTopologyReader.DecodeAmdDomains(AmdLevels((uint)i))!))
            .ToDictionary(x => x.p, x => x.d);
        Assert.True(CpuTopologyReader.ValidateAmdMapping(topology.Cores, domains));
        domains[processors[3]] = domains[processors[0]];
        Assert.False(CpuTopologyReader.ValidateAmdMapping(topology.Cores, domains));
        domains[processors[3]] = CpuTopologyReader.DecodeAmdDomains(AmdLevels(64))!;
        Assert.False(CpuTopologyReader.ValidateAmdMapping(topology.Cores, domains));
        domains.Remove(processors[3]);
        Assert.False(CpuTopologyReader.ValidateAmdMapping(topology.Cores, domains));
    }

    [Fact]
    public void LiveNativeTopologyMatchesAllActiveProcessorsWithoutInventingLabels()
    {
        if (!OperatingSystem.IsWindows()) return;
        var native = CpuTopologyReader.Parse(CpuTopologyReader.CaptureNative());
        var topology = CpuTopologyReader.Read();
        Assert.NotEmpty(topology.Cores);
        var processors = topology.Cores.SelectMany(c => c.Processors).ToArray();
        Assert.Equal(processors.Length, processors.Distinct().Count());
        Assert.Equal(GetActiveProcessorCount(ushort.MaxValue), (uint)processors.Length);
        Assert.Equal(native.Cores.Select(c => c.Id), topology.Cores.Select(c => c.Id));
        for (ushort group = 0; group < GetActiveProcessorGroupCount(); group++)
            Assert.Equal(GetActiveProcessorCount(group), (uint)processors.Count(p => p.Group == group));
        Assert.DoesNotContain("Partial core coverage", topology.Status ?? "");
        Assert.DoesNotContain("Active processor mask coverage unavailable", topology.Status ?? "");
        output.WriteLine($"LIVE: {topology.Cores.Count} cores, {processors.Length} LP, " +
            $"{GetActiveProcessorGroupCount()} groups; packages={topology.Cores.Select(c => c.PackageId).Distinct().Count()}, " +
            $"L3={topology.Cores.Select(c => c.CacheId).Distinct().Count()}; " +
            $"types={string.Join(",", topology.Cores.GroupBy(c => c.CoreType).Select(g => $"{g.Key ?? "unknown"}:{g.Count()}"))}; " +
            $"status={topology.Status ?? "complete"}; signature={topology.Signature}");
    }

    private static CpuTopologyReader.CpuIdRegisters[] AmdLevels(uint apic) =>
    [
        new(1, 2, 1U << 8, apic),
        new(4, 16, (2U << 8) | 1, apic),
        new(6, 64, (3U << 8) | 2, apic),
        new(7, 128, (4U << 8) | 3, apic),
        new(0, 0, 4, apic)
    ];

    private static byte[] Processor(int kind, byte efficiency, params (ushort Group, ulong Mask)[] masks)
    {
        var payload = new byte[24 + masks.Length * 16];
        payload[0] = 1;
        payload[1] = efficiency;
        Put16(payload, 22, (ushort)masks.Length);
        WriteMasks(payload, 24, masks);
        return Record(kind, payload);
    }

    private static byte[] Numa(uint node, bool extended, params (ushort Group, ulong Mask)[] masks)
    {
        var payload = new byte[24 + masks.Length * 16];
        Put32(payload, 0, node);
        Put16(payload, 22, extended ? (ushort)masks.Length : (ushort)0);
        WriteMasks(payload, 24, masks);
        return Record(extended ? 6 : 1, payload);
    }

    private static byte[] Cache(uint bytes, bool modern, params (ushort Group, ulong Mask)[] masks)
    {
        var payload = new byte[32 + masks.Length * 16];
        payload[0] = 3;
        Put32(payload, 4, bytes);
        Put16(payload, 30, modern ? (ushort)masks.Length : (ushort)0);
        WriteMasks(payload, 32, masks);
        return Record(2, payload);
    }

    private static byte[] Groups(params ulong[] masks)
    {
        var payload = new byte[24 + 48 * masks.Length];
        Put16(payload, 0, (ushort)masks.Length);
        Put16(payload, 2, (ushort)masks.Length);
        for (var i = 0; i < masks.Length; i++)
        {
            payload[24 + i * 48] = 64;
            payload[25 + i * 48] = (byte)System.Numerics.BitOperations.PopCount(masks[i]);
            BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(64 + i * 48), masks[i]);
        }
        return Record(4, payload);
    }

    private static void WriteMasks(byte[] buffer, int start, (ushort Group, ulong Mask)[] masks)
    {
        for (var i = 0; i < masks.Length; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(start + i * 16), masks[i].Mask);
            Put16(buffer, start + i * 16 + 8, masks[i].Group);
        }
    }

    private static byte[] Record(int kind, byte[] payload)
    {
        var record = new byte[payload.Length + 8];
        Put32(record, 0, (uint)kind);
        Put32(record, 4, (uint)record.Length);
        payload.CopyTo(record, 8);
        return record;
    }

    private static byte[] Join(params byte[][] records) => records.SelectMany(r => r).ToArray();
    private static void Put16(byte[] buffer, int offset, ushort value) =>
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(offset), value);
    private static void Put32(byte[] buffer, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset), value);

    [DllImport("kernel32.dll")]
    private static extern uint GetActiveProcessorCount(ushort groupNumber);
    [DllImport("kernel32.dll")]
    private static extern ushort GetActiveProcessorGroupCount();
}
