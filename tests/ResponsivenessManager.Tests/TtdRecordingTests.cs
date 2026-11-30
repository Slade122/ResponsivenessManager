using System.Diagnostics;
using ResponsivenessManager.Core.Recording;
using ResponsivenessManager.Core.ResourceMonitor;

namespace ResponsivenessManager.Tests;

public sealed class TtdRecordingTests
{
    [Fact]
    public async Task RejectsExistingTraceAndSidecar()
    {
        var root = Path.Combine(Path.GetTempPath(), "rm-ttd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "capture.run");
        try
        {
            await File.WriteAllTextAsync(Path.ChangeExtension(path, ".out"), "keep");
            var identity = new ProcessIdentity(int.MaxValue, 1, "fixture");
            await Assert.ThrowsAsync<IOException>(() => TtdRecording.StartAsync(identity, path, 32));
            Assert.Equal("keep", await File.ReadAllTextAsync(Path.ChangeExtension(path, ".out")));
        }
        finally { Directory.Delete(root, true); }
    }

    [TtdIntegrationFact]
    public async Task RecordsAndStopsWithoutEndingTarget()
    {
        var root = Path.Combine(Path.GetTempPath(), "rm-ttd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "capture.run");
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        info.Environment.Clear();
        info.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        using var child = Process.Start(info)!;
        TtdRecording? recording = null;
        try
        {
            var identity = new ProcessIdentity(child.Id, child.StartTime.ToFileTime(), child.ProcessName);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                TtdRecording.StartAsync(identity with { CreateTime = identity.CreateTime + 1 }, path, 32));
            recording = await TtdRecording.StartAsync(identity, path, 256);
            Assert.Same(recording, TtdRecording.Find(identity));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                TtdRecording.StartAsync(identity, Path.Combine(root, "other.run"), 32));
            await child.StandardInput.WriteLineAsync("echo fixture");
            await recording.StopAsync();
            Assert.Null(TtdRecording.Find(identity));
            Assert.True(new FileInfo(path).Length > 0);
            await child.StandardInput.WriteLineAsync("exit 37");
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(37, child.ExitCode);
        }
        finally
        {
            if (recording is not null && !recording.Completion.IsCompleted) await recording.StopAsync();
            if (!child.HasExited) child.Kill();
            Directory.Delete(root, true);
        }
    }

    [TtdIntegrationFact]
    public async Task DoesNotReplaceFileCreatedDuringRecording()
    {
        var root = Path.Combine(Path.GetTempPath(), "rm-ttd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "capture.run");
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        info.Environment.Clear();
        info.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        using var child = Process.Start(info)!;
        TtdRecording? recording = null;
        try
        {
            var identity = new ProcessIdentity(child.Id, child.StartTime.ToFileTime(), child.ProcessName);
            recording = await TtdRecording.StartAsync(identity, path, 256);
            await File.WriteAllTextAsync(path, "keep");
            var error = await Assert.ThrowsAsync<IOException>(() => recording.StopAsync());
            Assert.Contains("Remaining files", error.Message);
            Assert.Equal("keep", await File.ReadAllTextAsync(path));
            Assert.Single(Directory.GetFiles(root, "capture.run", SearchOption.AllDirectories), file => file != path);
        }
        finally
        {
            if (recording is not null && !recording.Completion.IsCompleted) await recording.StopAsync();
            if (!child.HasExited) child.Kill();
            Directory.Delete(root, true);
        }
    }
}

public sealed class TtdIntegrationFactAttribute : FactAttribute
{
    public TtdIntegrationFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("RM_TEST_TTD") != "1")
            Skip = "Requires the standalone TTD recorder and an elevated isolated test environment.";
    }
}
