using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using ResponsivenessManager.Core.Recording;
using ResponsivenessManager.Core.ResourceMonitor;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Collectors;

namespace ResponsivenessManager.Tests;

public sealed class ProcessInspectorTests
{
    [Fact]
    public void BarMembershipRetainsRemainingCategoriesForMatchingTableMarkers()
    {
        var rows = Enumerable.Range(1, 8).Select(index =>
            new InspectorEntry("Module", $"module{index}.dll") { ModuleImageBytes = (ulong)index * 4096 }).ToArray();
        var chart = Assert.IsType<InspectorVisualBreakdown>(InspectorVisualBreakdown.Create("Modules", new(rows, "")));
        var remaining = Assert.Single(chart.Segments, segment => segment.Name == "Remaining");

        Assert.Equal(6, chart.Segments.Count);
        Assert.Equal(3, remaining.Categories.Count);
        foreach (var row in rows)
        {
            var category = InspectorVisualBreakdown.CategoryFor("Modules", row);
            Assert.NotNull(category);
            var segment = Assert.Single(chart.Segments, segment => segment.Categories.Contains(category));
            Assert.True(segment.Name == category || segment == remaining);
        }
        Assert.Null(InspectorVisualBreakdown.CategoryFor("Modules", new("Removed", "old.dll") { ModuleImageBytes = 1 }));
        Assert.Null(InspectorVisualBreakdown.CategoryFor("Modules", new("Module", "unreadable.dll")));
    }

    private static ProcessIdentity CurrentIdentity()
    {
        using var process = Process.GetCurrentProcess();
        return new(process.Id, process.StartTime.ToFileTime(), process.ProcessName);
    }

    [Fact]
    public void ReusedPidDoesNotExposeDetails()
    {
        var identity = CurrentIdentity();
        var result = ProcessInspector.Collect(identity with { CreateTime = identity.CreateTime + 1 },
            "Overview", null, new ThreadInspector(), CancellationToken.None);
        Assert.Empty(result.Rows);
        Assert.Contains("reused", result.Status);
    }

    [Fact]
    public void ProcessTooltipRejectsMissingOrReusedIdentity()
    {
        var identity = CurrentIdentity();
        var missing = ProcessDetails.Summary(identity.ProcessId, identity.Name, 0);
        Assert.Contains("identity unavailable", missing, StringComparison.OrdinalIgnoreCase);
        var stale = ProcessDetails.Summary(identity.ProcessId, identity.Name, identity.CreateTime + 1);
        Assert.Contains("identity changed", stale, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Command line:", stale);
        var current = ProcessDetails.Summary(identity.ProcessId, identity.Name, identity.CreateTime);
        Assert.Contains("Started:", current);
    }

    [Fact]
    public void ProcessImagePathRequiresMatchingLiveIdentity()
    {
        var identity = CurrentIdentity();
        Assert.Null(ProcessDetails.ImagePathForIdentity(identity.ProcessId, 0));
        Assert.Null(ProcessDetails.ImagePathForIdentity(identity.ProcessId, identity.CreateTime + 1));
        Assert.Equal("", ProcessDetails.DescriptionForIdentity(identity.ProcessId, identity.CreateTime + 1));
        Assert.Equal(Environment.ProcessPath, ProcessDetails.ImagePathForIdentity(identity.ProcessId, identity.CreateTime),
            ignoreCase: true);
    }

    [Fact]
    public void CancellationIsHonoredBeforeCollecting()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => ProcessInspector.Collect(CurrentIdentity(),
            "Handles", null, new ThreadInspector(), cancellation.Token));
    }

    [Fact]
    public void GpuDetailsKeepProcessAllocationsAndUnavailableValues()
    {
        var identity = CurrentIdentity();
        var row = new ProcessRow(identity.ProcessId, identity.Name, 0, 0, null, false, 0, 0, null, null, 0, 0, false,
            GpuDedicatedBytes: 512, CreateTime: identity.CreateTime)
        {
            GpuMemoryAvailable = false,
            GpuMemoryAllocations = [new(7, "selected", null), new(null, "unknown", 512)]
        };
        var result = ProcessInspector.Collect(identity, "GPU", row, null, CancellationToken.None);
        Assert.Contains(result.Rows, entry => entry.Item == "selected" && entry.Field(4) == "0x7");
        Assert.Contains(result.Rows, entry => entry.Item == "selected" && entry.Value == "Unavailable");
        Assert.Contains(result.Rows, entry => entry.Item == "Dedicated memory" && entry.Value == "Unavailable");
        Assert.DoesNotContain(result.Rows, entry => entry.Field(0).StartsWith("Adapter ", StringComparison.Ordinal));
    }

    [Fact]
    public void MissingGpuSampleStillVerifiesIdentityWithoutInventingValues()
    {
        var identity = CurrentIdentity();
        var result = ProcessInspector.Collect(identity, "GPU", null, null, CancellationToken.None);
        Assert.True(result.IsIdentityVerified);
        Assert.Empty(result.Rows);
        var stale = ProcessInspector.Collect(identity with { CreateTime = identity.CreateTime + 1 },
            "GPU", null, null, CancellationToken.None);
        Assert.False(stale.IsIdentityVerified);
    }

    [Fact]
    public void VisualSummaryDoesNotInventValuesForUnavailableGpuSample()
    {
        var result = new InspectorResult([new("Dedicated memory", "Unavailable")], "");
        var metrics = InspectorVisualSummary.Create("GPU", result, null);
        Assert.All(metrics, metric => Assert.Equal("Unavailable", metric.Value));
        Assert.All(metrics, metric => Assert.Null(metric.Fraction));
    }

    [Fact]
    public void MemoryVisualSummaryExcludesComparisonRowsAndMarksIncompleteMaps()
    {
        var result = new InspectorResult(
        [
            new("region", "", "") { MemoryRegion = new(0, 4096, 0x1000, 0, 0) },
            new("region", "", "") { MemoryRegion = new(4096, 4096, 0x2000, 0, 0) },
            new("baseline change", "100")
        ], "");
        var metrics = InspectorVisualSummary.Create("Memory", result, null);
        Assert.Equal("2 partial", metrics[0].Value);
        Assert.Equal("4.0 KB", metrics[1].Value);
        Assert.Equal("4.0 KB", metrics[2].Value);
        Assert.Equal(0.5, metrics[1].Fraction);
        Assert.Equal(0.5, metrics[2].Fraction);
    }

    [Fact]
    public void MemoryBreakdownUsesCommittedBytesAndMarksPartialMaps()
    {
        var result = new InspectorResult(
        [
            new("private", "") { MemoryRegion = new(0, 4096, 0x1000, 0x20000, 0), Fields = ["0x0", "4 KB", "Commit", "Heap"] },
            new("image", "") { MemoryRegion = new(4096, 8192, 0x1000, 0x1000000, 0), Fields = ["0x1000", "8 KB", "Commit", "Image"] },
            new("reserved", "") { MemoryRegion = new(12288, 32768, 0x2000, 0, 0), Fields = ["0x3000", "32 KB", "Reserve", "Private data"] },
            new("baseline change", "100")
        ], "");
        var chart = Assert.IsType<InspectorVisualBreakdown>(InspectorVisualBreakdown.Create("Memory", result));
        Assert.True(chart.Partial);
        Assert.True(chart.Bytes);
        Assert.Equal(12288, chart.Segments.Sum(segment => segment.Amount));
        Assert.Contains(chart.Segments, segment => segment.Name == "Image" && segment.Amount == 8192);
        Assert.Contains(chart.Segments, segment => segment.Name == "Heap" && segment.Amount == 4096);
        Assert.DoesNotContain(chart.Segments, segment => segment.Name == "Unknown");
    }

    [Fact]
    public void ModuleBreakdownExcludesChangesAndMarksMissingSizes()
    {
        var result = new InspectorResult(
        [
            new("Module", "one.dll") { ModuleImageBytes = 4096 },
            new("Module", "unknown.dll"),
            new("Removed", "old.dll") { ModuleImageBytes = 16384 }
        ], "") { IsCompleteModuleList = true };
        var chart = Assert.IsType<InspectorVisualBreakdown>(InspectorVisualBreakdown.Create("Modules", result));
        Assert.True(chart.Partial);
        var segment = Assert.Single(chart.Segments);
        Assert.Equal("one.dll", segment.Name);
        Assert.Equal(4096, segment.Amount);
    }

    [Fact]
    public void NetworkBreakdownExcludesProcessTotalsAndKeepsUnknownStates()
    {
        var result = new InspectorResult(
        [
            new("Process total", ""),
            new("TCP", "") { Fields = ["TCP", "", "", "", "", "Established"] },
            new("TCP", "") { Fields = ["TCP", "", "", "", "", ""] },
            new("UDP", "") { Fields = ["UDP", "", "", "", "", "Bound"] }
        ], "");
        var chart = Assert.IsType<InspectorVisualBreakdown>(InspectorVisualBreakdown.Create("Network", result));
        Assert.Equal(3, chart.Segments.Sum(segment => segment.Amount));
        Assert.Contains(chart.Segments, segment => segment.Name == "Unknown");
        Assert.Null(InspectorVisualBreakdown.Create("Network", new([new("Process total", "")], "")));
    }

    [Fact]
    public void ModuleVisualSummaryExcludesComparisonRowsAndMarksIncompleteLists()
    {
        var result = new InspectorResult([new("Module", "one"), new("Removed", "old")], "");
        Assert.Equal("1 partial", Assert.Single(InspectorVisualSummary.Create("Modules", result, null)).Value);
    }

    [Fact]
    public async Task AutomaticGpuSamplingRejectsStaleIdentityAndHonorsCancellation()
    {
        var identity = CurrentIdentity();
        InspectorResult? result = null;
        await ProcessInspector.MonitorGpuEnginesAsync(identity with { CreateTime = identity.CreateTime + 1 },
            sample => result = sample, CancellationToken.None);
        Assert.NotNull(result);
        Assert.Empty(result.Rows);
        Assert.Contains("reused", result.Status);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ProcessInspector.MonitorGpuEnginesAsync(identity, _ => { }, cancellation.Token));
    }

    [Fact]
    public void FamilyRejectsReusedPidsAndUnavailableIdentities()
    {
        var identity = CurrentIdentity();
        ProcessRow Row(int pid, long created, int parent = 0) =>
            new(pid, $"process-{pid}", 0, 0, null, false, 0, 0, null, null, 0, 0, false, CreateTime: created)
            { ParentProcessId = parent };
        var target = Row(identity.ProcessId, identity.CreateTime, 123);
        var parent = Row(123, identity.CreateTime - 100);
        var child = Row(124, identity.CreateTime + 100, identity.ProcessId);
        var staleChild = Row(125, identity.CreateTime - 100, identity.ProcessId);
        var result = ProcessInspector.Collect(identity, "Family", target, null, CancellationToken.None,
            [target, parent, child, staleChild]);
        Assert.Equal(2, result.Rows.Count);
        Assert.Contains(result.Rows, row => row.Field(0) == "Parent" && row.Field(1) == "123");
        Assert.Contains(result.Rows, row => row.Field(0) == "Child" && row.Field(1) == "124");

        var reusedParent = Row(123, identity.CreateTime + 1);
        result = ProcessInspector.Collect(identity, "Family", target, null, CancellationToken.None,
            [target, reusedParent, staleChild]);
        Assert.Empty(result.Rows);
        result = ProcessInspector.Collect(identity, "Family", target, null, CancellationToken.None,
            [parent, child]);
        Assert.Empty(result.Rows);
        Assert.Contains("withheld", result.Status);
    }

    [Theory]
    [InlineData("Overview", "PID")]
    [InlineData("Security", "User SID")]
    [InlineData("Memory", "")]
    [InlineData("Modules", "Module")]
    [InlineData("Handles", "")]
    public void CollectsDetailsOfIsolatedTestProcess(string section, string expectedItem)
    {
        var result = ProcessInspector.Collect(CurrentIdentity(), section, null, new ThreadInspector(), CancellationToken.None);
        Assert.NotEmpty(result.Rows);
        if (expectedItem.Length > 0) Assert.Contains(result.Rows, row => row.Item == expectedItem);
        Assert.DoesNotContain("unavailable (Windows error", result.Status);
    }

    [Fact]
    public void WindowEnumerationReportsSuccessfulEmptyOrPopulatedSnapshot()
    {
        var result = ProcessInspector.Collect(CurrentIdentity(), "Windows", null, null, CancellationToken.None);
        Assert.Contains("Top-level windows", result.Status);
    }

    [Fact]
    public void ThreadCpuRequiresTwoSamples()
    {
        var identity = CurrentIdentity();
        var sampler = new ThreadInspector();
        var first = ProcessInspector.Collect(identity, "Threads", null, sampler, CancellationToken.None);
        Assert.Contains(first.Rows, row => row.Value == "Warming up");
        Thread.Sleep(150);
        var second = ProcessInspector.Collect(identity, "Threads", null, sampler, CancellationToken.None);
        Assert.Contains(second.Rows, row => row.Value.EndsWith('%'));
        Assert.Contains(second.Rows, row => row.Field(6) is "System managed" or "Eco requested" or "Throttling disabled");
    }

    [Fact]
    public async Task ThreadStartAddressIsWin32EntryPointInsteadOfKernelLauncher()
    {
        var address = GetProcAddress(GetModuleHandle("kernel32.dll"), "Sleep");
        Assert.NotEqual(IntPtr.Zero, address);
        using var thread = CreateThread(0, 0, address, 0, 0x4, out var threadId);
        Assert.False(thread.IsInvalid);
        try
        {
            var result = ProcessInspector.Collect(CurrentIdentity(), "Threads", null, new ThreadInspector(), CancellationToken.None);
            var row = Assert.Single(result.Rows, entry => entry.Item == threadId.ToString());
            Assert.Equal($"0x{unchecked((ulong)address.ToInt64()):X}", row.Field(8));
            Assert.Empty(row.Field(9));
            var symbols = await InspectorSymbols.ResolveAsync(CurrentIdentity(), row, false, CancellationToken.None);
            var symbol = Assert.Single(symbols.Rows);
            Assert.Equal(row.Field(8), symbol.Field(0));
            Assert.NotEqual("Unavailable", symbol.Field(2));
        }
        finally
        {
            Assert.NotEqual(uint.MaxValue, ResumeThread(thread));
            Assert.Equal(0u, WaitForSingleObject(thread, 5000));
        }
    }

    [Fact]
    public void ThreadQosReportsExplicitEcoRequest()
    {
        using var ready = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        var threadId = 0;
        var setSucceeded = false;
        var worker = new Thread(() =>
        {
            threadId = GetCurrentThreadId();
            var state = new ThreadPowerState { Version = 1, ControlMask = 1, StateMask = 1 };
            setSucceeded = SetThreadInformation(GetCurrentThread(), 3, ref state, (uint)Marshal.SizeOf<ThreadPowerState>());
            ready.Set();
            finish.Wait();
        }) { IsBackground = true };
        worker.Start();
        try
        {
            Assert.True(ready.Wait(TimeSpan.FromSeconds(5)));
            Assert.True(setSucceeded);
            var result = ProcessInspector.Collect(CurrentIdentity(), "Threads", null, new ThreadInspector(), CancellationToken.None);
            var row = Assert.Single(result.Rows, entry => entry.Item == threadId.ToString());
            Assert.Equal("Eco requested", row.Field(6));
            Assert.NotEmpty(row.Field(5));
        }
        finally
        {
            finish.Set();
            worker.Join();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ThreadPowerState
    {
        public uint Version, ControlMask, StateMask;
    }

    [DllImport("kernel32.dll")]
    private static extern int GetCurrentThreadId();
    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentThread();
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetThreadInformation(nint thread, int infoClass, ref ThreadPowerState state, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeWaitHandle CreateThread(nint attributes, nuint stackSize,
        nint startAddress, nint parameter, uint flags, out int threadId);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(Microsoft.Win32.SafeHandles.SafeWaitHandle thread);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(Microsoft.Win32.SafeHandles.SafeWaitHandle handle, uint milliseconds);

    [Fact]
    public void TimelineRejectsStaleSamplesAndBoundsHistory()
    {
        var identity = CurrentIdentity();
        var row = new ProcessRow(identity.ProcessId, identity.Name, 2, 0, null, false, 0, 0,
            null, null, 0, 4096, false, HandleCount: 20, PrivateBytes: 8192, CreateTime: identity.CreateTime);
        var timeline = new ProcessTimeline(identity);
        var now = DateTime.Now;
        Assert.False(timeline.Add(new(now, 0, row with { CreateTime = identity.CreateTime + 1 })));
        for (var index = 0; index < 605; index++)
            Assert.True(timeline.Add(new(now.AddSeconds(index), index * 1000, row with { HandleCount = 20 + index })));
        Assert.False(timeline.Add(new(now, 604000, row)));
        var samples = timeline.Snapshot();
        Assert.Equal(600, samples.Length);
        Assert.Equal(5000, samples[0].MonotonicMilliseconds);
        var result = ProcessTimeline.Describe(samples);
        Assert.Contains(result.Rows, entry => entry.Item == "Change" && entry.Field(4) == "+599");
        Assert.Contains(result.Rows, entry => entry.Field(9) == "unavailable");
    }

    [Theory]
    [InlineData("9%", "100%")]
    [InlineData("900 KB", "1.0 MB")]
    [InlineData("0xFF", "0x100")]
    [InlineData("0xFFFFFFFFFFFFFFFE", "0xFFFFFFFFFFFFFFFF")]
    [InlineData("00:00:09", "00:00:10")]
    [InlineData("2026-11-15 23:59:59.000", "2026-11-16 00:00:00.000")]
    [InlineData("<0.1 KB", "0.1 KB")]
    [InlineData("-0.1 KB", "-<0.1 KB")]
    public void InspectorSortOrdersDisplayedQuantitiesByValue(string smaller, string larger)
    {
        var original = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
            Assert.True(InspectorSort.Key(smaller)!.CompareTo(InspectorSort.Key(larger)) < 0);
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = original; }
    }

    [Fact]
    public void InspectorSortKeepsUnavailableValuesSeparate()
    {
        Assert.Null(InspectorSort.Key("Unavailable"));
        Assert.Null(InspectorSort.Key("Warming up"));
        Assert.True(InspectorSort.Key("alpha")!.CompareTo(InspectorSort.Key("beta")) < 0);
    }

    [Fact]
    public void InspectorSortUsesDisplayCultureForDecimals()
    {
        var original = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("de-DE");
            Assert.True(InspectorSort.Key("1,2 MB")!.CompareTo(InspectorSort.Key("1,3 MB")) < 0);
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = original; }
    }

    [Fact]
    public void MemoryComparisonRejectsIncompleteMapsAndInspectsSelectedRegion()
    {
        var identity = CurrentIdentity();
        var map = ProcessInspector.Collect(identity, "Memory", null, null, CancellationToken.None);
        Assert.True(InspectorMemoryTotals.TryCapture(map, out var baseline), map.Status);
        Assert.NotNull(baseline);
        Assert.False(InspectorMemoryTotals.TryCapture(map with { IsCompleteMemoryMap = false }, out _));
        var committed = Assert.Single(map.Rows.Where(row => row.MemoryRegion is { State: 0x1000 }).Take(1));
        var result = ProcessInspector.InspectMemoryRegion(identity, committed.MemoryRegion!, CancellationToken.None);
        Assert.Contains(result.Rows, row => row.Item.Contains("sample", StringComparison.OrdinalIgnoreCase));
        var stale = ProcessInspector.InspectMemoryRegion(identity with { CreateTime = identity.CreateTime + 1 },
            committed.MemoryRegion!, CancellationToken.None);
        Assert.Empty(stale.Rows);
        var changed = ProcessInspector.InspectMemoryRegion(identity,
            committed.MemoryRegion! with { Length = committed.MemoryRegion!.Length + 1 }, CancellationToken.None);
        Assert.Empty(changed.Rows);
        var comparison = baseline.Compare(baseline with { Committed = baseline.Committed + 4096 });
        Assert.Contains(comparison, row => row.Item == "Change: Committed address space" && row.Value.StartsWith("+"));
    }

    [Fact]
    public async Task ThreadWaitProbeRejectsReusedThreadIdentity()
    {
        var identity = CurrentIdentity();
        var threads = ProcessInspector.Collect(identity, "Threads", null, new ThreadInspector(), CancellationToken.None);
        var thread = Assert.Single(threads.Rows.Where(row => row.ThreadCreated is not null).Take(1));
        var result = await WaitChainProbe.CollectThreadAsync(
            new EventThreadIdentity(identity, int.Parse(thread.Item), thread.ThreadCreated!.Value + 1));
        Assert.Empty(result.Chain.Nodes);
        Assert.NotNull(result.Chain.Error);
    }

    [Fact]
    public async Task GpuEngineProbeRejectsReusedProcessAndHonorsCancellation()
    {
        var identity = CurrentIdentity();
        var stale = await ProcessInspector.InspectGpuEnginesAsync(identity with { CreateTime = identity.CreateTime + 1 },
            CancellationToken.None);
        Assert.Empty(stale.Rows);
        Assert.Contains("reused", stale.Status);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => ProcessInspector.InspectGpuEnginesAsync(identity, cancellation.Token));
    }

    [Fact]
    public async Task SymbolLookupResolvesLoadedExportAndRejectsReusedIdentity()
    {
        var identity = CurrentIdentity();
        var rows = ProcessInspector.Collect(identity, "Threads", null, new ThreadInspector(), CancellationToken.None);
        var selected = Assert.Single(rows.Rows.Where(row => row.ThreadCreated is not null).Take(1));
        var library = GetModuleHandle("kernel32.dll");
        var address = GetProcAddress(library, "GetCurrentThreadId");
        Assert.NotEqual(IntPtr.Zero, address);
        var fields = selected.Fields!.ToArray();
        fields[8] = $"0x{address.ToInt64():X}";
        selected = selected with { Fields = fields };
        var result = await InspectorSymbols.ResolveAsync(identity, selected, false, CancellationToken.None);
        var symbol = Assert.Single(result.Rows);
        Assert.NotEqual("Unavailable", symbol.Field(2));
        var stale = await InspectorSymbols.ResolveAsync(identity with { CreateTime = identity.CreateTime + 1 },
            selected, false, CancellationToken.None);
        Assert.Empty(stale.Rows);
        Assert.Contains("reused", stale.Status);
    }

    [Fact]
    public async Task SymbolOperationsHonorCancellationAndRejectInvalidConfiguration()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var invalid = new SymbolSettings { CacheDirectory = "relative" };
        var selected = new InspectorEntry("0", "");
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            InspectorSymbols.ResolveAsync(CurrentIdentity(), selected, false, cancellation.Token, invalid));
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            InspectorSymbols.StackAsync(CurrentIdentity(), selected, cancellation.Token, invalid));
        var result = await InspectorSymbols.ResolveAsync(CurrentIdentity(), selected, false, CancellationToken.None, invalid);
        Assert.Empty(result.Rows);
        Assert.Contains("Invalid symbol settings", result.Status);
    }

    [Fact]
    public async Task RepeatedModuleLookupsReuseServerMissesAndRespectChangedSettings()
    {
        var root = Path.Combine(Path.GetTempPath(), "rm-symbol-session-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var stop = new CancellationTokenSource();
        var requests = 0;
        var server = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(stop.Token); }
                catch (OperationCanceledException) { break; }
                using (client)
                using (var stream = client.GetStream())
                using (var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true))
                {
                    if (await reader.ReadLineAsync(stop.Token) is not null) Interlocked.Increment(ref requests);
                    while (!string.IsNullOrEmpty(await reader.ReadLineAsync(stop.Token))) { }
                    await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), stop.Token);
                }
            }
        });
        try
        {
            var identity = CurrentIdentity();
            var threads = ProcessInspector.Collect(identity, "Threads", null, new ThreadInspector(), CancellationToken.None);
            var selected = threads.Rows.First(row => row.ThreadCreated is not null);
            var address = GetProcAddress(GetModuleHandle("kernel32.dll"), "GetCurrentThreadId");
            Assert.NotEqual(IntPtr.Zero, address);
            var fields = selected.Fields!.ToArray();
            fields[8] = $"0x{address.ToInt64():X}";
            selected = selected with { Fields = fields };
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var settings = new SymbolSettings
            {
                CacheDirectory = Path.Combine(root, "first"),
                DownloadSymbols = true,
                MicrosoftServer = false,
                CustomServers = [$"http://127.0.0.1:{port}"]
            };
            var session = new InspectorSymbolSession();
            var first = await InspectorSymbols.ResolveAsync(identity, selected, false, CancellationToken.None, settings, session);
            Assert.Single(first.Rows);
            var firstRequests = Volatile.Read(ref requests);
            Assert.True(firstRequests > 0, first.Status);
            var second = await InspectorSymbols.ResolveAsync(identity, selected, false, CancellationToken.None, settings, session);
            Assert.Single(second.Rows);
            Assert.Equal(firstRequests, Volatile.Read(ref requests));
            settings = settings with { CacheDirectory = Path.Combine(root, "second") };
            var third = await InspectorSymbols.ResolveAsync(identity, selected, false, CancellationToken.None, settings, session);
            Assert.Single(third.Rows);
            Assert.True(Volatile.Read(ref requests) > firstRequests);
        }
        finally
        {
            stop.Cancel();
            listener.Stop();
            try { await server; } catch (OperationCanceledException) { }
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ModuleSymbolLookupUsesEntryPointRatherThanBase()
    {
        var identity = CurrentIdentity();
        var modules = ProcessInspector.Collect(identity, "Modules", null, null, CancellationToken.None);
        var module = Assert.Single(modules.Rows.Where(row => row.Value.Equals("kernel32.dll", StringComparison.OrdinalIgnoreCase)).Take(1));
        var result = await InspectorSymbols.ResolveAsync(identity, module, true, CancellationToken.None);
        var entry = Assert.Single(result.Rows);
        Assert.NotEqual(module.Field(2), entry.Field(0));
    }

    [Fact]
    public async Task ModuleSymbolLookupSupportsLongImagePaths()
    {
        var root = Path.Combine(Path.GetTempPath(), "rm-long-module-" + Guid.NewGuid().ToString("N"));
        var directory = root;
        for (var index = 0; index < 6; index++) directory = Path.Combine(directory, new string((char)('a' + index), 90));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "fixture.dll");
        nint library = 0;
        try
        {
            File.Copy(Path.Combine(Environment.SystemDirectory, "version.dll"), path);
            library = NativeLibrary.Load(path);
            var identity = CurrentIdentity();
            var modules = ProcessInspector.Collect(identity, "Modules", null, null, CancellationToken.None);
            var selected = Assert.Single(modules.Rows, row => string.Equals(row.Detail, path, StringComparison.OrdinalIgnoreCase));
            var result = await InspectorSymbols.ResolveAsync(identity, selected, true, CancellationToken.None);
            Assert.Single(result.Rows);
        }
        finally
        {
            if (library != 0) NativeLibrary.Free(library);
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task StackSnapshotCapturesIsolatedThreadAndRejectsReusedIdentity()
    {
        using var child = Process.Start(new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true
        })!;
        try
        {
            await Task.Delay(250);
            var identity = new ProcessIdentity(child.Id, child.StartTime.ToFileTime(), child.ProcessName);
            var threads = ProcessInspector.Collect(identity, "Threads", null, new ThreadInspector(), CancellationToken.None);
            var selected = Assert.Single(threads.Rows.Where(row => row.ThreadCreated is not null).Take(1));
            var result = await InspectorSymbols.StackAsync(identity, selected, CancellationToken.None);
            Assert.True(result.Rows.Count >= 2, result.Status + " " + string.Join("; ", result.Rows.Select(row => string.Join(" | ", row.Fields ?? []))));
            Assert.All(result.Rows, row => Assert.StartsWith("0x", row.Field(1)));
            var stale = await InspectorSymbols.StackAsync(identity, selected with { ThreadCreated = selected.ThreadCreated + 1 },
                CancellationToken.None);
            Assert.Empty(stale.Rows);
            Assert.Contains("identity changed", stale.Status);
        }
        finally
        {
            child.StandardInput.WriteLine("exit");
            child.WaitForExit(5000);
        }
    }

    [Fact]
    public async Task ThreadOnlyStackCaptureResumesThreadAndRejectsReusedIdentity()
    {
        using var child = Process.Start(new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true
        })!;
        try
        {
            await Task.Delay(250);
            var identity = new ProcessIdentity(child.Id, child.StartTime.ToFileTime(), child.ProcessName);
            var threads = ProcessInspector.Collect(identity, "Threads", null, new ThreadInspector(), CancellationToken.None);
            var selected = Assert.Single(threads.Rows.Where(row => row.ThreadCreated is not null).Take(1));
            var capture = typeof(InspectorSymbols).GetMethod("SnapshotFailure",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            var result = (InspectorResult)capture.Invoke(null, [identity, selected, CancellationToken.None, 1816u])!;
            Assert.True(result.Rows.Count >= 2, result.Status);
            Assert.Contains("Thread-only stack copy", result.Status);
            Assert.All(result.Rows, row => Assert.StartsWith("0x", row.Field(1)));
            var resolve = typeof(InspectorSymbols).GetMethod("ResolveStack",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            var resolved = (InspectorResult)resolve.Invoke(null, [identity, selected, result, CancellationToken.None, null])!;
            Assert.Equal(result.Rows.Count, resolved.Rows.Count);
            Assert.Contains(resolved.Rows, row => row.Field(3) != "Unavailable");
            var stale = (InspectorResult)capture.Invoke(null,
                [identity, selected with { ThreadCreated = selected.ThreadCreated + 1 }, CancellationToken.None, 1816u])!;
            Assert.Empty(stale.Rows);
            Assert.Contains("identity changed", stale.Status);
            await child.StandardInput.WriteLineAsync("exit 37");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await child.WaitForExitAsync(timeout.Token);
            Assert.Equal(37, child.ExitCode);
        }
        finally
        {
            if (!child.HasExited) child.Kill();
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern nint GetProcAddress(nint module, string name);

    [Fact]
    public void GpuEngineLabelsDistinguishInstances()
    {
        Assert.Equal("Copy · engine 10 (physical 1)", ProcessInspector.GpuEngineLabel("phys_1_eng_10_engtype_Copy"));
        Assert.Equal("Unknown", ProcessInspector.GpuEngineLabel("Unknown"));
    }

    [Fact]
    public void InventoryComparisonReportsChangedHandlesAndCapsLargeDiffs()
    {
        var old = new InspectorResult([new("0x4", "Event", "", 100), new("0x8", "File", "", 200)], "")
            { IsCompleteHandleInventory = true };
        var current = new InspectorResult([new("0x4", "Event", "", 101), new("0xC", "Event", "", 300)], "")
            { IsCompleteHandleInventory = true };
        var baseline = InspectorInventoryComparison.Handles(old)!;
        var comparison = baseline.Compare(InspectorInventoryComparison.Handles(current)!);
        Assert.Contains("2 added, 2 removed", comparison.Status);
        Assert.Contains(comparison.Rows, row => row.Item == "Added handle 0x4");
        Assert.Contains(comparison.Rows, row => row.Item == "Removed handle 0x4");
        Assert.Null(InspectorInventoryComparison.Handles(old with { IsCompleteHandleInventory = false }));
        var many = new InspectorResult(Enumerable.Range(1, 6000)
            .Select(index => new InspectorEntry($"0x{index:X}", "Event", "", (ulong)index)).ToArray(), "")
            { IsCompleteHandleInventory = true };
        var large = InspectorInventoryComparison.Handles(new([], "") { IsCompleteHandleInventory = true })!
            .Compare(InspectorInventoryComparison.Handles(many)!);
        Assert.Equal(5000, large.Rows.Count);
        Assert.Contains("showing first 5000", large.Status);
    }

    [Fact]
    public void ModuleComparisonUsesFullPathAndRejectsPartialInventory()
    {
        var first = new InspectorResult([new("Module", "same.dll", @"C:\A\same.dll")], "") { IsCompleteModuleList = true };
        var second = new InspectorResult([new("Module", "same.dll", @"C:\B\same.dll")], "") { IsCompleteModuleList = true };
        var difference = InspectorInventoryComparison.Modules(first)!.Compare(InspectorInventoryComparison.Modules(second)!);
        Assert.Contains(difference.Rows, row => row.Item == "Added module" && row.Detail == @"C:\B\same.dll");
        Assert.Contains(difference.Rows, row => row.Item == "Removed module" && row.Detail == @"C:\A\same.dll");
        Assert.Null(InspectorInventoryComparison.Modules(second with { IsCompleteModuleList = false }));
    }

    [Fact]
    public void HandleNamesAreResolvedOnlyForTheRequestedPage()
    {
        var path = Path.GetTempFileName();
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var handle = $"0x{file.SafeFileHandle.DangerousGetHandle().ToInt64():X}";
            var identity = CurrentIdentity();
            var inventory = ProcessInspector.Collect(identity, "Handles", null, null, CancellationToken.None);
            var selected = Assert.Single(inventory.Rows, row => row.Item == handle);
            var resolved = ProcessInspector.ResolveHandleNames(identity, [selected], CancellationToken.None);
            Assert.Contains(path, Assert.Single(resolved.Rows).Detail, StringComparison.OrdinalIgnoreCase);
            var stale = ProcessInspector.ResolveHandleNames(identity with { CreateTime = identity.CreateTime + 1 },
                [selected], CancellationToken.None);
            Assert.Empty(stale.Rows);
            Assert.Contains("reused", stale.Status);
            var changed = ProcessInspector.ResolveHandleNames(identity, [selected with { HandleObject = selected.HandleObject + 1 }],
                CancellationToken.None);
            Assert.Contains("closed or changed", Assert.Single(changed.Rows).Detail);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void LargeHandleInventoryIsNotSilentlyTruncated()
    {
        var handles = new List<EventWaitHandle>();
        try
        {
            for (var index = 0; index < 5000; index++)
                handles.Add(new EventWaitHandle(false, EventResetMode.ManualReset));
            var result = ProcessInspector.Collect(CurrentIdentity(), "Handles", null, null, CancellationToken.None);
            Assert.True(result.Rows.Count >= 5000, result.Status);
        }
        finally
        {
            foreach (var handle in handles) handle.Dispose();
        }
    }

    [Fact]
    public void ExitedProcessDoesNotReturnDetails()
    {
        using var child = Process.Start(new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true
        })!;
        var identity = new ProcessIdentity(child.Id, child.StartTime.ToFileTime(), child.ProcessName);
        child.StandardInput.WriteLine("exit");
        Assert.True(child.WaitForExit(5000));
        var result = ProcessInspector.Collect(identity, "Overview", null, null, CancellationToken.None);
        Assert.Empty(result.Rows);
    }

    [Fact]
    public void ReadOnlyNetworkInventoryFiltersToSelectedProcess()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var client = new TcpClient();
        client.Connect(IPAddress.Loopback, port);
        using var server = listener.AcceptTcpClient();

        var collector = new NetworkTableCollector();
        var (connections, listening) = collector.CollectForProcess(Environment.ProcessId);
        Assert.All(connections, row => Assert.Equal(Environment.ProcessId, row.ProcessId));
        Assert.All(listening, row => Assert.Equal(Environment.ProcessId, row.ProcessId));
        Assert.True(listening.Any(row => row.Port == port) ||
            connections.Any(row => row.LocalPort == port && row.State == "Unknown"));
        Assert.Contains(connections, row => row.RemotePort == port);
        Assert.All(connections, row => { Assert.Null(row.LatencyMs); Assert.Null(row.PacketLossPercent); });
        if (connections.Any(row => row.State == "Unknown"))
            Assert.Contains(collector.LastReadErrors, warning => warning.Contains("inventories may be incomplete", StringComparison.Ordinal));
    }

    [Fact]
    public void Ipv6TcpListenerIsReportedAsListening()
    {
        Assert.Equal("Listening", ProcessInspector.ListeningState("TCPv6"));
        Assert.Equal("Bound", ProcessInspector.ListeningState("UDPv6"));
        if (!Socket.OSSupportsIPv6) return;
        using var listener = new TcpListener(IPAddress.IPv6Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port.ToString();
        var result = ProcessInspector.Collect(CurrentIdentity(), "Network", null, null, CancellationToken.None);
        var row = Assert.Single(result.Rows, entry => entry.Field(2) == port);
        Assert.True(row.Field(0) == "TCPv6" && row.Field(5) == "Listening" ||
            row.Field(0) == "TCP" && row.Field(5) == "Unknown", row.Field(5));
        if (row.Field(5) == "Unknown") Assert.Contains("inventories may be incomplete", result.Status);
    }
}
