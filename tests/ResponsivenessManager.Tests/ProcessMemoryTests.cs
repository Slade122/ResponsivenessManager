using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using ResponsivenessManager.Core.Recording;
using ResponsivenessManager.Core.ResourceMonitor;

namespace ResponsivenessManager.Tests;

public sealed class ProcessMemoryTests
{
    [Fact]
    public void ReadsSearchesAndEnumeratesWithProtectedGaps()
    {
        using var fixture = new Fixture();
        var blocks = ProcessMemory.Read(fixture.Identity, fixture.Address, 3 * 4096);
        Assert.Equal(3, blocks.Count);
        Assert.Equal(4096, blocks[0].Data.Length);
        Assert.Empty(blocks[1].Data);
        Assert.Equal(4096, blocks[2].Data.Length);

        var page = ProcessMemory.Regions(fixture.Identity, fixture.Address, 3 * 4096, 1);
        Assert.False(page.Complete);
        Assert.Equal(fixture.Address + 4096, page.NextAddress);
        var remaining = ProcessMemory.Regions(fixture.Identity, page.NextAddress, 2 * 4096, 10);
        Assert.True(remaining.Complete);
        Assert.Equal(2, remaining.Regions.Count);
        Assert.Equal(1u, remaining.Regions[0].Protection & 0xff);

        var search = ProcessMemory.Search(fixture.Identity, fixture.Address, 3 * 4096,
            Fixture.Sentinel, ProcessMemoryTextEncoding.Utf8, 3 * 4096, 10, 10);
        Assert.True(search.HasGaps);
        Assert.False(search.Limited);
        Assert.Equal(new[] { fixture.Address + 8192 + 20 }, search.Matches);

        var limited = ProcessMemory.Search(fixture.Identity, fixture.Address, 3 * 4096,
            Fixture.Sentinel, ProcessMemoryTextEncoding.Utf8, 3 * 4096, 1, 10);
        Assert.Single(limited.Matches);
        Assert.True(limited.Limited);
        var budget = ProcessMemory.Search(fixture.Identity, fixture.Address, 3 * 4096,
            Fixture.Sentinel, ProcessMemoryTextEncoding.Utf8, 4096, 10, 10);
        Assert.True(budget.Limited);
        Assert.Equal(4096UL, budget.BytesAttempted);
    }

    [Fact]
    public void FindsMatchesAcrossReadablePageBoundariesAndUtf16()
    {
        using var fixture = new Fixture();
        fixture.Protect(1, 0x04);
        fixture.Write(4092, Encoding.UTF8.GetBytes(Fixture.Sentinel));
        fixture.Write(9000, Encoding.Unicode.GetBytes("wide marker"));
        var search = ProcessMemory.Search(fixture.Identity, fixture.Address, 3 * 4096,
            Fixture.Sentinel, ProcessMemoryTextEncoding.Utf8, 3 * 4096, 10, 10);
        Assert.Contains(fixture.Address + 4092, search.Matches);
        Assert.False(search.HasGaps);
        var wide = ProcessMemory.Search(fixture.Identity, fixture.Address, 3 * 4096,
            "wide marker", ProcessMemoryTextEncoding.Utf16LittleEndian, 3 * 4096, 10, 10);
        Assert.Contains(fixture.Address + 9000, wide.Matches);
    }

    [Fact]
    public void RechecksChangedMappingsAndDoesNotTouchGuardPages()
    {
        using var fixture = new Fixture();
        ProcessMemory.Regions(fixture.Identity, fixture.Address, 4096, 1);
        fixture.Protect(0, 0x104);
        var blocks = ProcessMemory.Read(fixture.Identity, fixture.Address, 4096);
        Assert.Empty(Assert.Single(blocks).Data);
        var region = Assert.Single(ProcessMemory.Regions(fixture.Identity, fixture.Address, 4096, 1).Regions);
        Assert.NotEqual(0u, region.Protection & 0x100);
        var search = ProcessMemory.Search(fixture.Identity, fixture.Address, 4096, "Memory",
            ProcessMemoryTextEncoding.Utf8, 4096, 10, 10);
        Assert.Empty(search.Matches);
        Assert.True(search.HasGaps);
    }

    [Fact]
    public void ExportIsCompleteAndNeverOverwritesOrLeavesPartialFiles()
    {
        using var fixture = new Fixture();
        var root = Path.Combine(Environment.CurrentDirectory, "memory-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "memory.bin");
            ProcessMemory.Export(fixture.Identity, fixture.Address, 4096, path);
            Assert.Equal(ProcessMemory.Read(fixture.Identity, fixture.Address, 4096)[0].Data, File.ReadAllBytes(path));
            Assert.Throws<IOException>(() => ProcessMemory.Export(fixture.Identity, fixture.Address, 4096, path));
            Assert.Equal(4096, new FileInfo(path).Length);
            var missing = Path.Combine(root, "missing.bin");
            Assert.Throws<IOException>(() => ProcessMemory.Export(fixture.Identity, fixture.Address, 8192, missing));
            Assert.False(File.Exists(missing));
            Assert.Throws<InvalidOperationException>(() => ProcessMemory.Export(
                fixture.Identity with { CreateTime = fixture.Identity.CreateTime + 1 }, fixture.Address, 4096, missing));
            Assert.Single(Directory.GetFiles(root));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ValidatesIdentityBoundsCancellationAndFullScanBudgets()
    {
        using var fixture = new Fixture();
        var stale = fixture.Identity with { CreateTime = fixture.Identity.CreateTime + 1 };
        Assert.Throws<InvalidOperationException>(() => ProcessMemory.Read(stale, fixture.Address, 1));
        Assert.Throws<InvalidOperationException>(() => ProcessMemory.Regions(stale, fixture.Address, 1, 1));
        Assert.Throws<InvalidOperationException>(() => ProcessMemory.Search(stale, fixture.Address, 1, "x", ProcessMemoryTextEncoding.Utf8, 1, 1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => ProcessMemory.Read(fixture.Identity, fixture.Address, ProcessMemory.MaximumReadBytes + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => ProcessMemory.Search(fixture.Identity, fixture.Address, ProcessMemory.MaximumRangeBytes + 1, "x", ProcessMemoryTextEncoding.Utf8, 1, 1, 1));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.Throws<OperationCanceledException>(() => ProcessMemory.Read(fixture.Identity, fixture.Address, 1, canceled.Token));
        var scan = ProcessMemory.SearchAll(fixture.Identity, "a", ProcessMemoryTextEncoding.Utf8, 4096, 10, 1);
        Assert.True(scan.Limited);
        Assert.True(scan.BytesAttempted <= 4096);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedExportRemovesStagingFile(bool cancel)
    {
        using var fixture = new Fixture();
        var address = fixture.Allocate(ProcessMemory.MaximumReadBytes);
        var root = Path.Combine(Environment.CurrentDirectory, "memory-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var cancellation = new CancellationTokenSource();
        Task? export = null;
        try
        {
            var path = Path.Combine(root, "memory.bin");
            export = Task.Factory.StartNew(() => ProcessMemory.Export(fixture.Identity, address,
                ProcessMemory.MaximumReadBytes, path, cancellation.Token), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
            for (var attempt = 0; attempt < 1000 && Directory.GetFiles(root).Length == 0 && !export.IsCompleted; attempt++)
                await Task.Delay(1);
            Assert.False(export.IsCompleted, "Export finished before interruption.");
            Assert.NotEmpty(Directory.GetFiles(root));
            if (cancel) cancellation.Cancel();
            else fixture.Stop();
            if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => export);
            else await Assert.ThrowsAsync<InvalidOperationException>(() => export);
            Assert.Empty(Directory.GetFiles(root));
        }
        finally
        {
            cancellation.Cancel();
            if (export is not null) { try { await export; } catch { } }
            Directory.Delete(root, true);
        }
    }

    private sealed class Fixture : IDisposable
    {
        public const string Sentinel = "MemoryFixtureSecret";
        private readonly Process child;
        public ProcessIdentity Identity { get; }
        public ulong Address { get; }

        public Fixture()
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true
            };
            start.Environment.Clear();
            start.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            child = Process.Start(start)!;
            Identity = new(child.Id, child.StartTime.ToFileTime(), child.ProcessName);
            var address = VirtualAllocEx(child.Handle, 0, 3 * 4096, 0x3000, 0x04);
            Assert.NotEqual(IntPtr.Zero, address);
            Address = (ulong)(nuint)address;
            Write(4092, Encoding.UTF8.GetBytes(Sentinel));
            Write(8192 + 20, Encoding.UTF8.GetBytes(Sentinel));
            Protect(1, 0x01);
        }

        public void Write(int offset, byte[] bytes)
        {
            Assert.True(WriteProcessMemory(child.Handle, (nint)(nuint)(Address + (uint)offset), bytes, (nuint)bytes.Length, out var written));
            Assert.Equal((nuint)bytes.Length, written);
        }

        public void Protect(int page, uint protection) =>
            Assert.True(VirtualProtectEx(child.Handle, (nint)(nuint)(Address + (uint)(page * 4096)), 4096, protection, out _));

        public ulong Allocate(int length)
        {
            var address = VirtualAllocEx(child.Handle, 0, (nuint)length, 0x3000, 0x04);
            Assert.NotEqual(IntPtr.Zero, address);
            return (ulong)(nuint)address;
        }

        public void Stop()
        {
            if (!child.HasExited) { child.Kill(); child.WaitForExit(); }
        }

        public void Dispose()
        {
            Stop();
            child.Dispose();
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint VirtualAllocEx(nint process, nint address, nuint size, uint allocationType, uint protection);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualProtectEx(nint process, nint address, nuint size, uint protection, out uint oldProtection);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteProcessMemory(nint process, nint address, byte[] data, nuint size, out nuint written);
}
