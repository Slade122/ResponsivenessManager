using System.Buffers.Binary;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Analysis;
using ResponsivenessManager.Core.Collectors;

namespace ResponsivenessManager.Tests;

public sealed class MinifilterTests
{
    [Fact]
    public void ClearingFilterHistoryPreventsOldEvidenceFromReturningAfterAnUnavailableInterval()
    {
        var aggregator = new FilterAggregator();
        var first = new KernelWindow();
        MinifilterEvents.Add(first, new(1, 100, 8));
        aggregator.Add(first.FilterRoutines, _ => new("filter.sys", "Filter"), 1);
        aggregator.Clear();
        var current = new KernelWindow();
        MinifilterEvents.Add(current, new(1, 2, 9));
        var row = Assert.Single(aggregator.Add(current.FilterRoutines, _ => new("filter.sys", "Filter"), 1));
        Assert.Equal(2, row.AverageMs);
        Assert.Equal(9, row.LongestProcessId);
    }

    private const long Frequency = 10_000_000;

    private static byte[] Payload(params ulong[] values)
    {
        var data = new byte[Math.Max(values.Length * 8, 52)];
        for (var i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(i * 8), values[i]);
        }

        return data;
    }

    [Fact]
    public void CompletionTimesFromItsOwnStartAndChargesPreOperationsToTheIssuer()
    {
        var pending = new Dictionary<MinifilterEvents.CallbackKey, int>();
        Assert.Null(MinifilterEvents.Read(96, 1234, 1_000, Frequency, Payload(0xF000, 0xA, 0xB), pending));

        var pre = MinifilterEvents.Read(98, -1, 1_000 + 5_000, Frequency, Payload(1_000, 0xF000, 0xA, 0xB), pending);
        Assert.Equal(new MinifilterEvents.Completion(0xF000, 0.5, 1234), pre);
        Assert.Empty(pending);

        // Post-operations run in arbitrary context, so they are timed but never charged to a process.
        var post = MinifilterEvents.Read(99, -1, 2_000 + 20_000, Frequency, Payload(2_000, 0xF000, 0xA, 0xB), pending);
        Assert.Equal(new MinifilterEvents.Completion(0xF000, 2, -1, PostOperation: true), post);

        Assert.Null(MinifilterEvents.Read(98, -1, 10, Frequency, Payload(1_000, 0xF000, 0xA, 0xB), pending));
        Assert.Null(MinifilterEvents.Read(100, 1234, 1_000, Frequency, Payload(1, 2, 3), pending));
    }

    [Fact]
    public void AggregatorRollsRoutinesUpToDriversOrderedBySlowCallbacks()
    {
        var window = new KernelWindow();
        MinifilterEvents.Add(window, new(0x10, 3, 7));
        MinifilterEvents.Add(window, new(0x11, 1, 8));
        MinifilterEvents.Add(window, new(0x20, 6, -1));
        DriverInfo Resolve(ulong address) => address < 0x20 ? new("WdFilter.sys", "Defender") : new("Wof.sys", "Overlay");

        var rows = new FilterAggregator().Add(window.FilterRoutines, Resolve, 2);

        Assert.Equal(["WdFilter.sys", "Wof.sys"], rows.Select(row => row.FileName));
        var defender = rows[0];
        Assert.Equal(1, defender.CallbacksPerSecond);
        Assert.Equal(1, defender.SlowPerSecond);
        Assert.Equal(2, defender.AverageMs);
        Assert.Equal(3, defender.LongestMs);
        Assert.Equal(7, defender.LongestProcessId);
        Assert.Equal(6, rows[1].AverageMs);
    }

    [Fact]
    public void RollingWindowKeepsCaseInsensitiveDriversAndExpiresOldWindows()
    {
        var first = new KernelWindow();
        MinifilterEvents.Add(first, new(0x10, 4, 7));
        MinifilterEvents.Add(first, new(0x10, 4, 8));
        MinifilterEvents.Add(first, new(0x11, 1, 7));
        MinifilterEvents.Add(first, new(0x20, 5, 7));
        MinifilterEvents.Add(first, new(0x20, 2, 9));
        DriverInfo Resolve(ulong address) => address switch
        {
            0x10 => new("WdFilter.sys", "Original metadata") { Version = "1" },
            0x11 => new("wdfilter.SYS", "Other routine"),
            _ => new("Wof.sys", "Overlay"),
        };
        var aggregator = new FilterAggregator(windowSeconds: 3);
        var originalRows = aggregator.Add(first.FilterRoutines, Resolve, 2);
        Assert.Equal(["WdFilter.sys", "Wof.sys"], originalRows.Select(row => row.FileName));

        var next = new KernelWindow();
        MinifilterEvents.Add(next, new(0x20, 1, 7));
        var rolling = aggregator.Add(next.FilterRoutines, Resolve, 1);
        var defender = rolling.Single(row => row.FileName == "WdFilter.sys");
        Assert.Equal("Original metadata", defender.Description);
        Assert.Equal("1", defender.Version);
        Assert.Equal(1, defender.CallbacksPerSecond);
        Assert.Equal(3, defender.AverageMs);
        Assert.Equal((4, 7), (defender.LongestMs, defender.LongestProcessId));
        Assert.Equal(8 / 3.0, rolling.Single(row => row.FileName == "Wof.sys").AverageMs);

        var expired = Assert.Single(aggregator.Add(new Dictionary<ulong, FilterRoutineStats>(), Resolve, 2));
        Assert.Equal("Wof.sys", expired.FileName);
        Assert.Equal(1 / 3.0, expired.CallbacksPerSecond);
        Assert.Equal(1, expired.AverageMs);
        Assert.Equal(3, originalRows[0].AverageMs);
    }

    [Fact]
    public void RollingLongestCallbackKeepsItsIssuerAndPostOperationsHaveNoOwner()
    {
        DriverInfo Resolve(ulong _) => new("filter.sys", "Filter");
        var first = new KernelWindow();
        MinifilterEvents.Add(first, new(1, 4, 8));
        MinifilterEvents.Add(first, new(1, 2, 7));
        var aggregator = new FilterAggregator();
        Assert.Equal(8, Assert.Single(aggregator.Add(first.FilterRoutines, Resolve, 1)).LongestProcessId);
        var next = new KernelWindow();
        MinifilterEvents.Add(next, new(1, 2, 7));
        MinifilterEvents.Add(next, new(1, 20, -1));
        var row = Assert.Single(aggregator.Add(next.FilterRoutines, Resolve, 1));
        Assert.Equal(2, row.CallbacksPerSecond);
        Assert.Equal(7, row.AverageMs);
        Assert.Equal(20, row.LongestMs);
        Assert.Equal(-1, row.LongestProcessId);
    }

    [Fact]
    public void AggregatorReportsPostOperationShareTailRatesAndLongestCallbackIssuer()
    {
        var window = new KernelWindow();
        MinifilterEvents.Add(window, new(0x10, 0.5, 7));
        MinifilterEvents.Add(window, new(0x10, 12, 9));
        MinifilterEvents.Add(window, new(0x10, 3.5, -1, PostOperation: true));
        MinifilterEvents.Add(window, new(0x10, 1, -1, PostOperation: true));

        var row = Assert.Single(new FilterAggregator().Add(window.FilterRoutines, _ => new("WdFilter.sys", "Defender"), 2));

        Assert.Equal(4.5 / 17 * 100, row.PostOperationPercent, 6);
        Assert.Equal(1.5, row.SlowPerSecond);
        Assert.Equal(0.5, row.VerySlowPerSecond);
        Assert.Equal(9, row.LongestProcessId);
    }

    [Fact]
    public void FilterStackParserReadsChainedMinifiltersAndSkipsLegacyEntries()
    {
        static byte[] Entry(uint flags, int frame, int instances, string name, string altitude, bool last)
        {
            var nameBytes = System.Text.Encoding.Unicode.GetBytes(name);
            var altitudeBytes = System.Text.Encoding.Unicode.GetBytes(altitude);
            var size = (28 + nameBytes.Length + altitudeBytes.Length + 7) & ~7;
            var data = new byte[size];
            BinaryPrimitives.WriteInt32LittleEndian(data, last ? 0 : size);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), flags);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(12), frame);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(16), instances);
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(20), (ushort)nameBytes.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(22), 28);
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(24), (ushort)altitudeBytes.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(26), (ushort)(28 + nameBytes.Length));
            nameBytes.CopyTo(data, 28);
            altitudeBytes.CopyTo(data, 28 + nameBytes.Length);
            return data;
        }
        byte[] buffer = [.. Entry(1, 0, 6, "WdFilter", "328010", false), .. Entry(2, 0, 0, "Legacy", "", false),
            .. Entry(1, 0, 4, "bindflt", "409800", true)];

        var entries = new List<FilterStackEntry>();
        FilterStackReader.Parse(buffer, entries);

        Assert.Equal([new("WdFilter", "328010", 6, 0), new FilterStackEntry("bindflt", "409800", 4, 0)], entries);
        Assert.Equal(328010, entries[0].AltitudeValue);
    }
}