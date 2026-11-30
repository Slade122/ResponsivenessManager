using System.Security.Principal;
using System.Text.Json;
using ResponsivenessManager.Core.ResourceMonitor;
using Xunit.Abstractions;

namespace ResponsivenessManager.Tests;

[Collection("Native wait probes")]
public sealed class LivePhysicalMemoryScanTests(ITestOutputHelper output)
{
    [Fact]
    public void NativePageUsesReconcileWithoutChangingCallerIdentity()
    {
        using var before = WindowsIdentity.GetCurrent();
        var scan = PhysicalMemoryUse.Scan();
        using var after = WindowsIdentity.GetCurrent();

        Assert.True(scan.Error is null, scan.Error);
        Assert.Equal(before.ImpersonationLevel, after.ImpersonationLevel);
        Assert.Equal(before.User, after.User);
        Assert.True(scan.TotalBytes > 0);
        Assert.NotEmpty(scan.Uses);
        Assert.Equal(scan.TotalBytes,
            scan.Uses.Sum(row => row.TotalBytes) + scan.ZeroBytes + scan.FreeBytes + scan.BadBytes);
        Assert.Equal(scan.TotalBytes, MemoryBarBreakdown.PfnRows(scan).Sum(row => row.TotalBytes));
        Assert.Equal(scan.TotalBytes, MemoryBarBreakdown.Pfn(scan).Sum(part => part.Bytes));
        Assert.All(scan.Uses, row =>
        {
            Assert.True(row.ActiveBytes >= 0 && row.StandbyBytes >= 0 &&
                row.ModifiedBytes >= 0 && row.TransitionBytes >= 0);
            Assert.Equal(0, row.TotalBytes % 4096);
        });
        output.WriteLine(JsonSerializer.Serialize(new { scan.Duration, scan.TotalBytes, scan.Uses, scan.ZeroBytes, scan.FreeBytes, scan.BadBytes }));
    }
}
