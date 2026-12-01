using ResponsivenessManager.Core.Analysis;

namespace ResponsivenessManager.Tests;

public class VerdictDisplayCadenceTests
{
    [Fact]
    public void LimitsUpdatesByElapsedTimeRatherThanSampleCount()
    {
        var cadence = new VerdictDisplayCadence();
        Assert.True(cadence.ShouldUpdate(1000, 1, 10, false));
        for (var time = 1250; time < 3000; time += 250)
            Assert.False(cadence.ShouldUpdate(time, 1, 10, false));
        Assert.True(cadence.ShouldUpdate(3000, 1, 10, false));
        Assert.False(cadence.ShouldUpdate(3000, 1, 10, false));
    }

    [Fact]
    public void TargetChangesAndNewHangAppearImmediately()
    {
        var cadence = new VerdictDisplayCadence();
        Assert.True(cadence.ShouldUpdate(1000, 1, 10, false));
        Assert.True(cadence.ShouldUpdate(1250, 2, 20, false));
        Assert.True(cadence.ShouldUpdate(1500, 2, 20, true));
        Assert.False(cadence.ShouldUpdate(1750, 2, 20, true));
        Assert.True(cadence.ShouldUpdate(2000, 2, 21, false));
        Assert.True(cadence.ShouldUpdate(2250, null, null, false));
    }

    [Fact]
    public void ClockResetDoesNotFreezeTheDisplay()
    {
        var cadence = new VerdictDisplayCadence();
        Assert.True(cadence.ShouldUpdate(5000, 1, 10, false));
        Assert.True(cadence.ShouldUpdate(100, 1, 10, false));
    }
}
