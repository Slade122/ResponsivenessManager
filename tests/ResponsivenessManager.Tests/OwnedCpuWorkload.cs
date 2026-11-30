using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using ResponsivenessManager.Core.Recording;

namespace ResponsivenessManager.Tests;

internal sealed class OwnedCpuWorkload : IAsyncDisposable
{
    private readonly MemoryMappedFile mapping;
    private readonly MemoryMappedViewAccessor progress;
    public Process Process { get; }
    public ProcessIdentity Identity { get; }
    public long CompletedHashes => progress.ReadInt64(0);

    private OwnedCpuWorkload(Process process, MemoryMappedFile mapping, MemoryMappedViewAccessor progress)
    {
        Process = process;
        this.mapping = mapping;
        this.progress = progress;
        Identity = new(process.Id, process.StartTime.ToFileTime(), process.ProcessName + ".exe");
    }

    public static async Task<OwnedCpuWorkload> StartAsync(nint affinity)
    {
        var name = "Local\\RmOwnedCpu-" + Guid.NewGuid().ToString("N");
        var mapping = MemoryMappedFile.CreateNew(name, sizeof(long));
        var progress = mapping.CreateViewAccessor();
        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add("""
            $ErrorActionPreference = 'Stop'
            Add-Type -TypeDefinition @'
            using System;
            using System.Diagnostics;
            using System.IO.MemoryMappedFiles;
            using System.Security.Cryptography;
            public static class OwnedHashWorkload
            {
                public static void Run(string name)
                {
                    using (var mapping = MemoryMappedFile.OpenExisting(name))
                    using (var progress = mapping.CreateViewAccessor())
                    using (var sha = SHA256.Create())
                    {
                        var data = new byte[65536];
                        new Random(1729).NextBytes(data);
                        sha.ComputeHash(data);
                        Console.WriteLine("ready");
                        Console.Out.Flush();
                        var timer = Stopwatch.StartNew();
                        long count = 0;
                        while (timer.Elapsed < TimeSpan.FromMinutes(6))
                        {
                            sha.ComputeHash(data);
                            count++;
                            if (count % 16 == 0) progress.Write(0, count);
                        }
                        progress.Write(0, count);
                    }
                }
            }
            '@
            """ + Environment.NewLine + "[OwnedHashWorkload]::Run('" + name + "')");
        Process? process = null;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException("Owned CPU workload did not start.");
            process.ProcessorAffinity = affinity;
            if (process.ProcessorAffinity != affinity) throw new InvalidOperationException("Owned workload affinity was not applied.");
            var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
            if (line != "ready")
                throw new InvalidOperationException("Owned CPU workload failed: " +
                    (process.HasExited ? await process.StandardError.ReadToEndAsync() : line));
            return new(process, mapping, progress);
        }
        catch
        {
            if (process is not null)
            {
                if (!process.HasExited) process.Kill();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                process.Dispose();
            }
            progress.Dispose();
            mapping.Dispose();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!Process.HasExited) Process.Kill();
            await Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            Process.Dispose();
            progress.Dispose();
            mapping.Dispose();
        }
    }
}
