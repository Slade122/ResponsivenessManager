using ResponsivenessManager.Core.Hardware;

namespace ResponsivenessManager.Tests;

public sealed class DxCoreGpuTelemetryTests
{
    [Theory]
    [InlineData(0UL, 0UL, 1_000_000, 0)]
    [InlineData(100UL, 500_100UL, 1_000_000, 50)]
    [InlineData(0UL, 1_000_000UL, 1_000_000, 100)]
    [InlineData(1_844_674_402_258_253_392UL, 1_844_674_402_258_263_392UL, 1_000_000, 1)]
    public void EngineUsageUsesIntegerDeltasAndElapsedTime(ulong before, ulong after, double interval, double expected) =>
        Assert.Equal(expected, DxCoreGpuTelemetry.EnginePercent(before, after, interval));

    [Theory]
    [InlineData(100UL, 0UL, 1_000_000)]
    [InlineData(0UL, 1UL, 0)]
    [InlineData(0UL, 1UL, -1)]
    [InlineData(0UL, 1UL, double.NaN)]
    [InlineData(0UL, 1UL, double.PositiveInfinity)]
    [InlineData(0UL, 2_000_000UL, 1_000_000)]
    public void ResetsAndInvalidIntervalsRemainUnavailable(ulong before, ulong after, double interval) =>
        Assert.Null(DxCoreGpuTelemetry.EnginePercent(before, after, interval));

    [Fact]
    public void UnknownAdapterKeepsCounterReadingsAndExplainsFallback()
    {
        using var native = new DxCoreGpuTelemetry();
        var fallback = new WindowsGpuSample(new(ulong.MaxValue, "Unidentified test adapter", 1, 2, null, null),
            25, new Dictionary<string, double?> { ["3D"] = 25 }, 1, 2);
        var result = Assert.Single(native.Sample([fallback]));
        Assert.Equal(fallback.LoadPercent, result.LoadPercent);
        Assert.Same(fallback.Engines, result.Engines);
        Assert.Equal(fallback.DedicatedUsedBytes, result.DedicatedUsedBytes);
        Assert.Equal(fallback.SharedUsedBytes, result.SharedUsedBytes);
        Assert.Equal(fallback.EngineSource, result.EngineSource);
        Assert.False(string.IsNullOrWhiteSpace(result.TelemetryStatus));
    }

    [Fact]
    public async Task LiveNativeSamplesPreserveAdapterAndEngineIdentity()
    {
        using var native = new DxCoreGpuTelemetry();
        var adapters = WindowsGpuAdapters.Read().Where(adapter => !adapter.IsSoftware).ToArray();
        var fallback = adapters.Select(adapter => new WindowsGpuSample(adapter, null,
            new Dictionary<string, double?>(), null, null)).ToArray();
        var first = native.Sample(fallback);
        await Task.Delay(1100);
        var second = native.Sample(fallback);
        Assert.Equal(adapters.Select(adapter => adapter.Luid), second.Select(sample => sample.Adapter.Luid));
        foreach (var sample in second)
        {
            if (sample.EngineSource != "Windows DXCore")
            {
                Assert.False(string.IsNullOrWhiteSpace(sample.TelemetryStatus));
                continue;
            }
            Assert.NotEmpty(sample.Engines);
            Assert.Equal(first.Single(previous => previous.Adapter.Luid == sample.Adapter.Luid).Engines.Keys, sample.Engines.Keys);
            Assert.All(sample.Engines.Values.OfType<double>(), value => Assert.InRange(value, 0, 100));
            Assert.All(sample.Engines.Keys, key => Assert.NotNull(WindowsGpuSensors.ParseNode(key)));
            if (sample.MemorySource == "Windows DXCore")
            {
                Assert.True(sample.DedicatedUsedBytes >= 0);
                Assert.True(sample.SharedUsedBytes >= 0);
            }
        }
    }

    [Fact]
    public async Task LiveDxCoreFillsAnIndividualCounterGapEvenAfterAPrecedingHealthySample()
    {
        foreach (var hardware in WindowsGpuAdapters.Read().Where(adapter => !adapter.IsSoftware))
        {
            using var discovery = new DxCoreGpuTelemetry();
            var sample = new WindowsGpuSample(hardware, null, new Dictionary<string, double?>(), null, null);
            var node = Assert.Single(discovery.Sample([sample])).Engines.Keys.FirstOrDefault(key =>
                WindowsGpuSample.EngineLabel(key).StartsWith("3D", StringComparison.OrdinalIgnoreCase));
            if (node is null) continue;
            using var native = new DxCoreGpuTelemetry();
            var withGap = sample with
            {
                LoadPercent = 23,
                Engines = new Dictionary<string, double?> { [node] = null, ["Other counter"] = 23 },
                EngineSource = "Windows WDDM counters"
            };
            var healthy = withGap with
            {
                Engines = new Dictionary<string, double?> { [node] = 17, ["Other counter"] = 23 }
            };
            Assert.Equal(17, Assert.Single(native.Sample([healthy])).Engines[node]);
            await Task.Delay(1000);
            var recovered = Assert.Single(native.Sample([withGap]));
            Assert.Equal("Windows DXCore / WDDM counters", recovered.EngineSource);
            Assert.Equal(23, recovered.Engines["Other counter"]);
            Assert.InRange(Assert.IsType<double>(recovered.Engines[node]), 0, 100);
        }
    }
}
