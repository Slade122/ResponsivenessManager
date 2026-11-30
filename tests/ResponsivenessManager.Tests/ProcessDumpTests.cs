using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using ResponsivenessManager.Core.Recording;
using ResponsivenessManager.Core.ResourceMonitor;

namespace ResponsivenessManager.Tests;

public sealed class ProcessDumpTests
{
    private const string Sentinel = "RM_DUMP_FIXTURE_MEMORY_31CDB934A8EC4BC7";

    [Theory]
    [InlineData(ProcessDumpKind.Triage)]
    [InlineData(ProcessDumpKind.Heap)]
    [InlineData(ProcessDumpKind.FullMemory)]
    public async Task WritesValidDumpAndLeavesTargetResponsive(ProcessDumpKind kind)
    {
        var root = Path.Combine(Path.GetTempPath(), "rm-dump-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "capture.dmp");
        using var child = StartChild();
        try
        {
            var identity = Identity(child);
            await File.WriteAllTextAsync(path, "old dump");
            await ProcessDump.CaptureAsync(identity, kind, path, CancellationToken.None);
            using (var stream = File.OpenRead(path))
            using (var reader = new BinaryReader(stream))
            {
                Assert.Equal(0x504D444Du, reader.ReadUInt32());
                reader.ReadUInt32();
                var count = reader.ReadUInt32();
                var directory = reader.ReadUInt32();
                Assert.True(count > 0);
                Assert.True(directory < stream.Length);
                stream.Position = directory;
                var streamTypes = new List<uint>();
                for (var index = 0; index < count; index++)
                {
                    streamTypes.Add(reader.ReadUInt32());
                    var size = reader.ReadUInt32();
                    var offset = reader.ReadUInt32();
                    Assert.True((long)offset + size <= stream.Length);
                }
                Assert.Contains(3u, streamTypes);
                Assert.Contains(4u, streamTypes);
                if (kind == ProcessDumpKind.FullMemory) Assert.Contains(9u, streamTypes);
            }
            if (kind is ProcessDumpKind.Heap or ProcessDumpKind.FullMemory)
                Assert.True(File.ReadAllBytes(path).AsSpan().IndexOf(Encoding.Unicode.GetBytes(Sentinel)) >= 0,
                    "The fixture's private memory was not included.");
            await child.StandardInput.WriteLineAsync("exit 37");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await child.WaitForExitAsync(timeout.Token);
            Assert.Equal(37, child.ExitCode);
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task RejectsStaleIdentityWithoutReplacingExistingFile()
    {
        var root = Path.Combine(Path.GetTempPath(), "rm-dump-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "existing.dmp");
        await File.WriteAllTextAsync(path, "keep");
        using var child = StartChild();
        try
        {
            var identity = Identity(child);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ProcessDump.CaptureAsync(identity with { CreateTime = identity.CreateTime + 1 },
                    ProcessDumpKind.Triage, path, CancellationToken.None));
            Assert.Equal("keep", await File.ReadAllTextAsync(path));
            Assert.Single(Directory.GetFiles(root));
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task CancellationWhileWaitingForSymbolsDoesNotCreateAFile()
    {
        var root = Path.Combine(Path.GetTempPath(), "rm-dump-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "capture.dmp");
        using var child = StartChild();
        using var cancellation = new CancellationTokenSource();
        await InspectorSymbols.Gate.WaitAsync();
        try
        {
            var capture = ProcessDump.CaptureAsync(Identity(child), ProcessDumpKind.Triage, path, cancellation.Token);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => capture);
            Assert.Empty(Directory.GetFiles(root));
        }
        finally
        {
            InspectorSymbols.Gate.Release();
            if (!child.HasExited) child.Kill();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task CancellationDuringFullDumpCleansPartialFileAndResumesTarget()
    {
        var root = Path.Combine(Path.GetTempPath(), "rm-dump-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "capture.dmp");
        using var child = StartChild();
        using var cancellation = new CancellationTokenSource();
        try
        {
            var allocation = VirtualAllocEx(child.Handle, 0, 256u * 1024 * 1024, 0x3000, 0x04);
            Assert.NotEqual(IntPtr.Zero, allocation);
            var capture = ProcessDump.CaptureAsync(Identity(child), ProcessDumpKind.FullMemory, path, cancellation.Token);
            for (var attempt = 0; attempt < 1000 && Directory.GetFiles(root).Length == 0 && !capture.IsCompleted; attempt++)
                await Task.Delay(1);
            Assert.False(capture.IsCompleted, "Dump completed before cancellation could be exercised.");
            Assert.NotEmpty(Directory.GetFiles(root));
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => capture);
            Assert.Empty(Directory.GetFiles(root));
            await child.StandardInput.WriteLineAsync("exit 37");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await child.WaitForExitAsync(timeout.Token);
            Assert.Equal(37, child.ExitCode);
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task RejectsSelfCapture()
    {
        using var self = Process.GetCurrentProcess();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ProcessDump.CaptureAsync(Identity(self), ProcessDumpKind.Triage,
                Path.Combine(Path.GetTempPath(), "self.dmp"), CancellationToken.None));
    }

    private static ProcessIdentity Identity(Process process) =>
        new(process.Id, process.StartTime.ToFileTime(), process.ProcessName);

    private static Process StartChild()
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.Environment.Clear();
        start.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        start.Environment["RM_DUMP_SENTINEL"] = Sentinel;
        return Process.Start(start)!;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint VirtualAllocEx(nint process, nint address, nuint size, uint allocationType, uint protection);
}
