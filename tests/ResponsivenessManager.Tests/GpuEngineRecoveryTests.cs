using System.Diagnostics;
using ResponsivenessManager.Core.Hardware;
using ResponsivenessManager.Core.ResourceMonitor;

namespace ResponsivenessManager.Tests;

public sealed class GpuEngineRecoveryTests
{
    private static readonly string[] Keys =
    [
        "phys_0_eng_0_engtype_3D",
        "phys_0_eng_1_engtype_Copy",
        "phys_0_eng_2_engtype_Compute",
        "phys_0_eng_3_engtype_VideoDecode",
    ];

    [Theory]
    [InlineData(250)]
    [InlineData(500)]
    public void FirstCounterGapRecoversAllEnginesFromThePrecedingInterval(int intervalMilliseconds)
    {
        var recovery = new DxCoreGpuTelemetry.EngineRecovery();
        var inventory = Keys.Select((key, index) =>
            (new DxCoreGpuTelemetry.EngineIndex { Physical = 0, Engine = (uint)index }, key)).ToArray();
        var errors = new List<string>();
        long microseconds = 0;
        (int Status, ulong Running, long Time) Query(DxCoreGpuTelemetry.EngineIndex index) =>
            (0, (ulong)(microseconds * (index.Engine + 1) / 10),
                microseconds * Stopwatch.Frequency / 1_000_000);
        var healthy = Keys.ToDictionary(key => key, _ => (double?)25);
        Assert.Null(recovery.Sample(healthy, _ => inventory, Query, errors));
        microseconds += intervalMilliseconds * 1000;
        Assert.Null(recovery.Sample(healthy, _ => inventory, Query, errors));

        microseconds += intervalMilliseconds * 1000;
        var gap = Keys.ToDictionary(key => key, _ => (double?)null);
        var recovered = recovery.Sample(gap, _ => inventory, Query, errors);

        Assert.NotNull(recovered);
        Assert.Equal(40, ObservedAggregate.Max(recovered.Values)!.Value, 5);
        for (var index = 0; index < Keys.Length; index++)
            Assert.Equal((index + 1) * 10, recovered[Keys[index]]!.Value, 5);
        Assert.Empty(errors);
    }

    [Fact]
    public void MixedAndMissingCounterInstancesKeepValidPdhValues()
    {
        var fixture = new Fixture();
        var healthy = Keys.ToDictionary(key => key, _ => (double?)25);
        Assert.Null(fixture.Sample(healthy));
        fixture.Microseconds = 250_000;
        var gap = new Dictionary<string, double?>
        {
            [Keys[0]] = 90, [Keys[1]] = null, [Keys[2]] = 25, [Keys[3]] = 25,
        };
        var recovered = fixture.Sample(gap)!;
        Assert.Equal(90, recovered[Keys[0]]);
        Assert.Equal(20, recovered[Keys[1]]!.Value, 5);
        Assert.Equal(25, recovered[Keys[2]]);
        Assert.Equal(25, recovered[Keys[3]]);

        fixture.Microseconds = 500_000;
        gap.Remove(Keys[1]);
        recovered = fixture.Sample(gap)!;
        Assert.Equal(20, recovered[Keys[1]]!.Value, 5);
        Assert.Equal(90, recovered[Keys[0]]);
        Assert.Empty(fixture.Errors);
    }

    [Fact]
    public void FailedNativeQueryRequiresANewBaselineBeforeRecovery()
    {
        var fixture = new Fixture();
        var healthy = Keys.ToDictionary(key => key, _ => (double?)25);
        var gap = Keys.ToDictionary(key => key, _ => (double?)null);
        Assert.Null(fixture.Sample(healthy));
        fixture.Microseconds = 250_000;
        fixture.FailedEngine = 1;
        var failed = fixture.Sample(gap)!;
        Assert.Null(failed[Keys[1]]);
        Assert.Equal(40, ObservedAggregate.Max(failed.Values)!.Value, 5);
        Assert.Contains(fixture.Errors, error => error.Contains("query unavailable"));

        fixture.FailedEngine = null;
        fixture.Microseconds = 500_000;
        var priming = fixture.Sample(gap)!;
        Assert.Null(priming[Keys[1]]);
        fixture.Microseconds = 750_000;
        var recovered = fixture.Sample(gap)!;
        Assert.Equal(20, recovered[Keys[1]]!.Value, 5);
    }

    [Fact]
    public void ColdStartAndUnsupportedNativeTelemetryStayUnavailable()
    {
        var fixture = new Fixture();
        var gap = Keys.ToDictionary(key => key, _ => (double?)null);
        Assert.Null(fixture.Sample(gap));
        Assert.All(gap.Values, value => Assert.Null(value));

        var recovery = new DxCoreGpuTelemetry.EngineRecovery();
        var errors = new List<string>();
        var result = recovery.Sample(gap, _ => null, _ => throw new InvalidOperationException(), errors);
        Assert.Null(result);
        Assert.Contains(errors, error => error.Contains("timing unavailable"));
    }

    [Fact]
    public void InconsistentNativeTimingIsWithheldAndCanRecoverAfterReset()
    {
        var fixture = new Fixture();
        var healthy = Keys.ToDictionary(key => key, _ => (double?)25);
        var gap = Keys.ToDictionary(key => key, _ => (double?)null);
        Assert.Null(fixture.Sample(healthy));
        fixture.Microseconds = 250_000;
        fixture.RunningOverride[1] = 300_000;
        var invalid = fixture.Sample(gap)!;
        Assert.Null(invalid[Keys[1]]);
        Assert.Contains(fixture.Errors, error => error.Contains("Inconsistent"));

        fixture.RunningOverride.Clear();
        fixture.Microseconds = 500_000;
        var reset = fixture.Sample(gap)!;
        Assert.Null(reset[Keys[1]]);
        fixture.Microseconds = 750_000;
        var recovered = fixture.Sample(gap)!;
        Assert.Equal(20, recovered[Keys[1]]!.Value, 5);
    }

    private sealed class Fixture
    {
        private readonly DxCoreGpuTelemetry.EngineRecovery recovery = new();
        private readonly (DxCoreGpuTelemetry.EngineIndex, string)[] inventory = Keys.Select((key, index) =>
            (new DxCoreGpuTelemetry.EngineIndex { Physical = 0, Engine = (uint)index }, key)).ToArray();

        public long Microseconds { get; set; }
        public uint? FailedEngine { get; set; }
        public List<string> Errors { get; } = [];
        public Dictionary<uint, ulong> RunningOverride { get; } = [];

        public Dictionary<string, double?>? Sample(IReadOnlyDictionary<string, double?> counters) =>
            recovery.Sample(counters, _ => inventory, index => FailedEngine == index.Engine
                ? (-1, 0, 0)
                : (0, RunningOverride.GetValueOrDefault(index.Engine, (ulong)(Microseconds * (index.Engine + 1) / 10)),
                    Microseconds * Stopwatch.Frequency / 1_000_000), Errors);
    }
}
