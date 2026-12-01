using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Hardware;

namespace ResponsivenessManager.Tests;

public class CpuDiagnosticsTests
{
    [Fact]
    public void CounterInstancesUseNumaRelativeOrdinalsWithoutChangingWindowsCpuIdentity()
    {
        var identities = Enumerable.Range(0, 32).Select(number =>
            (new CpuLogicalProcessorId(0, (byte)number), (ushort?)(number < 16 ? 0 : 1)));
        var instances = CpuPerformanceCounters.CounterInstances(identities.Reverse());
        Assert.Equal("0,15", instances[new(0, 15)]);
        Assert.Equal("1,0", instances[new(0, 16)]);
        Assert.Equal("1,15", instances[new(0, 31)]);
        Assert.Equal(32, instances.Values.Distinct().Count());
    }

    [Fact]
    public void CounterInstancesKeepSparseGroupsAndNodesIndependentAndRejectUnknownNumaIdentity()
    {
        var instances = CpuPerformanceCounters.CounterInstances(
        [
            (new(2, 5), 7), (new(0, 9), 7), (new(0, 1), 3),
            (new(2, 1), 3),
        ]);
        Assert.Equal("3,0", instances[new(0, 1)]);
        Assert.Equal("3,1", instances[new(2, 1)]);
        Assert.Equal("7,0", instances[new(0, 9)]);
        Assert.Equal("7,1", instances[new(2, 5)]);
        Assert.Empty(CpuPerformanceCounters.CounterInstances([(new(0, 0), null), (new(0, 1), 0)]));
    }

    [Fact]
    public void BusiestProcessorUsesLoadRatherThanClockAndIgnoresUnavailableLoad()
    {
        var busy = new CpuProcessorReading("0,7", 99, 5100, 120, 100, 0);
        var snapshot = new CpuPerformanceSnapshot(DateTime.Now,
            [new("0,0", 12, 5400, 126, 100, 0), busy, new("0,8", null, 5500, 128, 100, 0)], null);

        Assert.Same(busy, snapshot.BusiestProcessor);
        Assert.Null(new CpuPerformanceSnapshot(DateTime.Now, [new("0,0", null, null, null, null, null)], "Unavailable").BusiestProcessor);
    }

    [Theory]
    [InlineData(null, "Not exposed")]
    [InlineData(0d, "Not above nominal")]
    [InlineData(99d, "Not above nominal")]
    [InlineData(100d, "Not above nominal")]
    [InlineData(100.5, "Above nominal")]
    [InlineData(126d, "Above nominal")]
    public void BoostDescriptionUsesPerformanceNotLoad(double? performance, string expected)
    {
        var reading = new CpuProcessorReading("0,0", 100, null, performance, 100, null);
        Assert.Equal(expected, reading.Boost);
        Assert.Null(reading.ActualMHz);
        Assert.Null(reading.LimitFlags);
    }

    [Theory]
    [InlineData(null, "Not exposed")]
    [InlineData(0u, "Disabled")]
    [InlineData(2u, "Aggressive")]
    [InlineData(6u, "Efficient aggressive at guaranteed")]
    [InlineData(42u, "Mode 42")]
    public void BoostPolicyPreservesUnknownValues(uint? mode, string expected) =>
        Assert.Equal(expected, new CpuPowerPolicy(null, null, mode, null).BoostModeText);

    [Fact]
    public void NativeCpuCountersExposeIndividualProcessorsAndActualClocks()
    {
        using var counters = new CpuPerformanceCounters();
        Thread.Sleep(1100);
        var snapshot = counters.Sample();

        Assert.NotEmpty(snapshot.Processors);
        Assert.Equal(snapshot.Processors.Count, snapshot.Processors.Select(processor => processor.Processor).Distinct().Count());
        Assert.DoesNotContain(snapshot.Processors, processor => processor.Processor.Contains("Total", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(snapshot.Processors, processor => processor.ActualMHz > 0 && processor.PerformancePercent > 0);
        Assert.Contains(snapshot.Processors, processor => processor.LoadPercent.HasValue);
        Assert.Contains(snapshot.Processors, processor => processor.UserPercent.HasValue);
        Assert.Contains(snapshot.Processors, processor => processor.PrivilegedPercent.HasValue);
        Assert.Contains(snapshot.Processors, processor => processor.DpcPercent.HasValue);
        Assert.Contains(snapshot.Processors, processor => processor.InterruptPercent.HasValue);
        Assert.All(snapshot.Processors, processor =>
        {
            AssertUsage(processor.LoadPercent, CpuPerformanceCounters.MaximumLoadPercent);
            Assert.True(processor.LimitPercent >= 0);
            Assert.NotNull(processor.LimitFlags);
            AssertUsage(processor.UserPercent, CpuPerformanceCounters.MaximumLoadPercent);
            AssertUsage(processor.PrivilegedPercent, CpuPerformanceCounters.MaximumLoadPercent);
            AssertUsage(processor.DpcPercent, 100);
            AssertUsage(processor.InterruptPercent, 100);
        });

        void AssertUsage(double? value, double maximum)
        {
            if (value is { } usage) Assert.InRange(usage, 0, maximum);
            else Assert.NotNull(snapshot.Error);
        }
    }

    [Fact]
    public void RapidCpuSamplesWaitForACompleteCounterInterval()
    {
        using var counters = new CpuPerformanceCounters();
        counters.Sample();
        var first = counters.Sample();
        var second = counters.Sample();

        Assert.True(second.MonotonicMilliseconds - first.MonotonicMilliseconds >= CpuPerformanceCounters.MinimumIntervalMilliseconds);
        Assert.Contains(first.Processors, processor => processor.LoadPercent.HasValue);
        Assert.Contains(second.Processors, processor => processor.LoadPercent.HasValue);
    }

    [Fact]
    public void CpuPowerPolicyReadsActivePowerSource()
    {
        var policy = SystemConfigurationReader.ReadCpuPowerPolicy();

        Assert.False(string.IsNullOrWhiteSpace(policy.Scheme));
        Assert.NotNull(policy.OnAcPower);
        Assert.NotNull(policy.BoostMode);
        Assert.InRange(policy.MaximumState!.Value, 0u, 100u);
    }
}
