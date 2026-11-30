using System.Diagnostics;
using System.Runtime.InteropServices;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Recording;
using ResponsivenessManager.Core.Improvements;
using Xunit.Abstractions;

namespace ResponsivenessManager.Tests;

[Collection("Native wait probes")]
public sealed class WaitChainTests(ITestOutputHelper output)
{
    [Fact]
    public async Task NativeWaitProbeIsBoundedAndDoesNotInventAHealthyApp()
    {
        using var process = Process.GetCurrentProcess();
        var identity = new ProcessIdentity(process.Id, process.StartTime.ToFileTime(), process.ProcessName + ".exe");
        var result = await WaitChainProbe.CollectAsync(identity);
        Assert.Equal(identity, result.Subject);
        Assert.InRange(result.Threads.Count, 0, WaitChainProbe.MaximumThreads);
        Assert.All(result.Threads, thread => Assert.InRange(thread.Nodes.Count, 0, WaitChainProbe.MaximumNodes));
        Assert.NotNull(result.Limitation);
        output.WriteLine($"Native wait inspection: {result.Threads.Count} threads, {result.Threads.Count(thread => thread.Error is null)} successful chains. {result.Limitation}");
        if (result.Threads.Count > 0)
        {
            Assert.Contains("unsupported wait", result.Limitation);
            Assert.All(result.Threads.Where(thread => thread.Error is null),
                thread => Assert.Contains(thread.Nodes, node => node.Type == 8 && node.ProcessId == process.Id && node.ThreadId == thread.ThreadId));
        }
    }

    [Fact]
    public async Task NativeWaitChainFindsAnIsolatedMutexDependency()
    {
        using var mutex = new Mutex(false, "Local\\rm-wct-test-" + Guid.NewGuid().ToString("N"));
        using var owned = new ManualResetEventSlim();
        using var waiting = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        uint waiterId = 0;
        var owner = new Thread(() =>
        {
            WaitForSingleObject(mutex.SafeWaitHandle.DangerousGetHandle(), uint.MaxValue);
            owned.Set();
            release.Wait();
            ReleaseMutex(mutex.SafeWaitHandle.DangerousGetHandle());
        }) { IsBackground = true };
        var waiter = new Thread(() =>
        {
            waiterId = GetCurrentThreadId();
            waiting.Set();
            WaitForSingleObject(mutex.SafeWaitHandle.DangerousGetHandle(), uint.MaxValue);
            ReleaseMutex(mutex.SafeWaitHandle.DangerousGetHandle());
        }) { IsBackground = true };
        owner.Start();
        Assert.True(owned.Wait(TimeSpan.FromSeconds(5)));
        waiter.Start();
        try
        {
            Assert.True(waiting.Wait(TimeSpan.FromSeconds(5)));
            await Task.Delay(100);
            using var process = Process.GetCurrentProcess();
            var identity = new ProcessIdentity(process.Id, process.StartTime.ToFileTime(), process.ProcessName + ".exe");
            var result = await WaitChainProbe.CollectAsync(identity, (int)waiterId);
            var chain = Assert.Single(result.Threads, thread => thread.ThreadId == waiterId);
            Assert.Null(chain.Error);
            Assert.Contains(chain.Nodes, node => node.Type == 3);
            Assert.True(chain.Nodes.Count(node => node.Type == 8 && node.ProcessId == process.Id) >= 2);
            var waiterIdentity = RollingEventHistory.Verify(identity, (int)waiterId)!;
            var exact = await WaitChainProbe.CollectThreadAsync(waiterIdentity);
            Assert.True(exact.IsValid());
            Assert.Equal(waiterIdentity, exact.Thread);
            Assert.Null(exact.Chain.Error);
            Assert.Contains(exact.Chain.Nodes, node => node.Type == 3);
            Assert.NotEmpty(exact.Owners);
            var wrongThreadLifetime = await WaitChainProbe.CollectThreadAsync(waiterIdentity with
                { ThreadCreated = waiterIdentity.ThreadCreated + 1 });
            Assert.NotNull(wrongThreadLifetime.Chain.Error);
            Assert.Empty(wrongThreadLifetime.Chain.Nodes);
            output.WriteLine($"Verified current mutex dependency: {chain.Nodes.Count} nodes. No object names retained.");
        }
        finally
        {
            release.Set();
            await Task.Run(() =>
            {
                Assert.True(waiter.Join(TimeSpan.FromSeconds(5)));
                Assert.True(owner.Join(TimeSpan.FromSeconds(5)));
            });
        }
    }

    [Fact]
    public async Task ChangedProcessLifetimeIsRejectedBeforeAttributingWaits()
    {
        using var process = Process.GetCurrentProcess();
        var identity = new ProcessIdentity(process.Id, process.StartTime.ToFileTime() + 1, "unseen.exe");
        var result = await WaitChainProbe.CollectAsync(identity);
        Assert.Empty(result.Threads);
        Assert.Contains("PID was reused", result.Limitation);
    }

    [Fact]
    public void NativeWaitNodeMatchesWindowsSdkX64AndArm64Layout()
    {
        Assert.Equal(280, Marshal.SizeOf<WaitChainProbe.NativeNode>());
        Assert.Equal(8, Marshal.OffsetOf<WaitChainProbe.NativeNode>(nameof(WaitChainProbe.NativeNode.ProcessId)).ToInt32());
        Assert.Equal(12, Marshal.OffsetOf<WaitChainProbe.NativeNode>(nameof(WaitChainProbe.NativeNode.ThreadId)).ToInt32());
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(nint handle, uint milliseconds);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseMutex(nint mutex);
}
