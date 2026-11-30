using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using ResponsivenessManager.Core.Recording;
using ResponsivenessManager.Core.ResourceMonitor;

namespace ResponsivenessManager.Tests;

public sealed class ProcessPropertiesTests
{
    [Fact]
    public void ReadsControlledEnvironmentFromIsolatedChild()
    {
        using var child = StartIsolatedChild();
        var result = ProcessProperties.CollectEnvironment(child.Identity);

        Assert.True(result.Status is ProcessPropertyStatus.Complete or ProcessPropertyStatus.Partial, result.Detail);
        Assert.Contains(result.Items, variable =>
            variable.Name == "RM_TEST_SECRET" && variable.Value == "controlled-test-value");
        Assert.DoesNotContain("controlled-test-value", result.Detail);
    }

    [Fact]
    public void ReportsHostedServicesForIsolatedChild()
    {
        using var child = StartIsolatedChild();

        var result = ProcessProperties.CollectHostedServices(child.Identity);

        Assert.Equal(ProcessPropertyStatus.Complete, result.Status);
        Assert.Empty(result.Items);
    }

    [Fact]
    public void RejectsReusedProcessIdentityForBothCollectors()
    {
        using var child = StartIsolatedChild();
        var stale = child.Identity with { CreateTime = child.Identity.CreateTime + 1 };

        var environment = ProcessProperties.CollectEnvironment(stale);
        var services = ProcessProperties.CollectHostedServices(stale);

        Assert.Equal(ProcessPropertyStatus.IdentityMismatch, environment.Status);
        Assert.Empty(environment.Items);
        Assert.Equal(ProcessPropertyStatus.IdentityMismatch, services.Status);
        Assert.Empty(services.Items);
    }

    [Fact]
    public void HonorsCancellationBeforeReading()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var identity = CurrentIdentity();

        Assert.Throws<OperationCanceledException>(() =>
            ProcessProperties.CollectEnvironment(identity, cancellation.Token));
        Assert.Throws<OperationCanceledException>(() =>
            ProcessProperties.CollectHostedServices(identity, cancellation.Token));
    }

    [Fact]
    public void ParsesEnvironmentValuesAndReportsTruncatedBlocks()
    {
        var completeBytes = Encoding.Unicode.GetBytes("FIRST=one=two\0=C:=C:\\data\0\0");
        var complete = ProcessProperties.ParseEnvironmentBuffer(completeBytes, true);

        Assert.Equal(ProcessPropertyStatus.Complete, complete.Status);
        Assert.Contains(complete.Items, variable => variable.Name == "FIRST" && variable.Value == "one=two");
        Assert.Contains(complete.Items, variable => variable.Name == "=C:" && variable.Value == "C:\\data");

        var truncated = ProcessProperties.ParseEnvironmentBuffer(
            Encoding.Unicode.GetBytes("FIRST=one\0SECOND=incomplete"), false);
        Assert.Equal(ProcessPropertyStatus.Partial, truncated.Status);
        Assert.Single(truncated.Items);
        Assert.Equal("FIRST", truncated.Items[0].Name);
    }

    [Fact]
    public void EnvironmentReadStopsBeforeInaccessibleFollowingPage()
    {
        var pageSize = Environment.SystemPageSize;
        var memory = VirtualAlloc(0, (nuint)(pageSize * 2), 0x3000, 0x04);
        Assert.NotEqual(0, memory);
        try
        {
            var controlled = Encoding.Unicode.GetBytes("RM_TEST=controlled\0\0");
            var address = memory + pageSize - controlled.Length;
            Marshal.Copy(controlled, 0, address, controlled.Length);
            Assert.True(VirtualProtect(memory + pageSize, (nuint)pageSize, 0x01, out _));
            using var process = Process.GetCurrentProcess();
            var buffer = new byte[1024 * 1024];

            var read = ProcessProperties.ReadEnvironmentBlock(process.SafeHandle, address, buffer, CancellationToken.None);

            Assert.True(read.Terminated);
            Assert.Equal(0, read.Error);
            Assert.Equal(controlled.Length, read.BytesRead);
            var parsed = ProcessProperties.ParseEnvironmentBuffer(buffer.AsSpan(0, read.BytesRead), true);
            Assert.Equal(ProcessPropertyStatus.Complete, parsed.Status);
            Assert.Single(parsed.Items);
        }
        finally
        {
            Assert.True(VirtualFree(memory, 0, 0x8000));
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint VirtualAlloc(nint address, nuint size, uint allocationType, uint protection);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualProtect(nint address, nuint size, uint protection, out uint previousProtection);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualFree(nint address, nuint size, uint freeType);

    private static ProcessIdentity CurrentIdentity()
    {
        using var process = Process.GetCurrentProcess();
        return new(process.Id, process.StartTime.ToFileTime(), process.ProcessName);
    }

    private static IsolatedChild StartIsolatedChild()
    {
        var commandShell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        var startInfo = new ProcessStartInfo(commandShell)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("/d");
        startInfo.ArgumentList.Add("/q");
        startInfo.ArgumentList.Add("/c");
        startInfo.ArgumentList.Add("echo ready&set /p RM_TEST_INPUT=");
        startInfo.Environment.Clear();
        startInfo.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        startInfo.Environment["WINDIR"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        startInfo.Environment["TEMP"] = Path.GetTempPath();
        startInfo.Environment["TMP"] = Path.GetTempPath();
        // Keep the test block immutable: no PowerShell startup workers or in-process environment assignments.
        startInfo.Environment["RM_TEST_SECRET"] = "controlled-test-value";

        var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start isolated test child.");
        try
        {
            var ready = process.StandardOutput.ReadLineAsync()
                .WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            if (ready != "ready" || process.HasExited)
                throw new InvalidOperationException("Isolated child did not become ready.");
            return new IsolatedChild(process,
                new(process.Id, process.StartTime.ToFileTime(), process.ProcessName));
        }
        catch
        {
            process.StandardInput.Dispose();
            process.Dispose();
            throw;
        }
    }

    private sealed class IsolatedChild(Process process, ProcessIdentity identity) : IDisposable
    {
        public ProcessIdentity Identity { get; } = identity;

        public void Dispose()
        {
            try
            {
                process.StandardInput.Dispose();
                if (!process.WaitForExit(10000))
                    throw new InvalidOperationException("Isolated child did not exit after its input was closed.");
            }
            finally
            {
                process.Dispose();
            }
        }
    }
}
