using ResponsivenessManager.Core.Hardware;

namespace ResponsivenessManager.Tests;

public sealed class FanControlTests
{
    private static FanRule Curve(params FanCurvePoint[] points) => new("Curve", TemperatureId: "cpu", Points: points);
    private static readonly FanChannel Fan = new("fan", "CPU_FAN", "Board", true, 1400, 60, 0, 100);

    [Theory]
    [InlineData(20, 40)]
    [InlineData(30, 40)]
    [InlineData(50, 70)]
    [InlineData(70, 100)]
    [InlineData(90, 100)]
    public void CurveInterpolatesAndClampsEndpoints(double temperature, double expected)
    {
        Assert.Equal(expected, FanControlSession.Interpolate([new(30, 40), new(70, 100)], temperature));
    }

    [Fact]
    public void InvalidCurvesAndUnsafeManualRequestsAreRejectedBeforeWriting()
    {
        var hardware = new FakeHardware();
        var session = new FanControlSession(hardware);
        FanRule[] invalid =
        [
            new("Manual", 0), new("Manual", double.NaN), new("Manual", 101), new("Unknown"),
            Curve(new(50, 60), new(40, 100)),
            Curve(new(30, 70), new(60, 60), new(80, 100)),
            Curve(new(30, 40), new(80, 90)),
            Curve(new(double.NaN, 40), new(80, 100)),
            Curve(new(30, 10), new(80, 100)),
            Curve(new(30, 40), new(90, 100)),
            new("Curve", TemperatureId: "missing", Points: [new(30, 40), new(80, 100)])
        ];
        foreach (var rule in invalid) Assert.Throws<ArgumentException>(() => session.Apply("fan", rule));
        Assert.Empty(hardware.Writes);
        Assert.Empty(session.Rules);
    }

    [Fact]
    public void DeviceMinimumIsRespected()
    {
        var hardware = new FakeHardware { Fans = [Fan with { Minimum = 70 }] };
        var session = new FanControlSession(hardware);
        Assert.Throws<ArgumentException>(() => session.Apply("fan", new("Manual", 60)));
        session.Apply("fan", new("Manual", 70));
        Assert.Equal(70, hardware.Writes.Single());
    }

    [Fact]
    public void CurveSourceLossRestoresInsteadOfUsingZeroOrLastReading()
    {
        var hardware = new FakeHardware();
        var session = new FanControlSession(hardware);
        session.Apply("fan", Curve(new(30, 40), new(80, 100)));
        hardware.Temperatures = [new("cpu", "CPU package", null)];
        Assert.True(session.RefreshForMonitoring(telemetryVisible: false));
        session.Tick();
        Assert.Equal(["fan"], hardware.Restored);
        Assert.Empty(session.Rules);
        Assert.Single(hardware.Writes);
        Assert.Contains("unavailable", Assert.Single(session.Notices));
    }

    [Fact]
    public void HiddenIdleControllerStopsHardwarePollingAndRefreshesWhenVisible()
    {
        var hardware = new FakeHardware();
        hardware.Refreshed = () => hardware.Temperatures = [new("cpu", "CPU package", 55)];
        var session = new FanControlSession(hardware);
        Assert.False(session.RefreshForMonitoring(telemetryVisible: false));
        Assert.Equal(0, hardware.RefreshCalls);
        Assert.Equal(50, hardware.Temperatures.Single().Celsius);
        Assert.True(session.RefreshForMonitoring(telemetryVisible: true));
        Assert.Equal(55, hardware.Temperatures.Single().Celsius);
        Assert.Equal(1, hardware.RefreshCalls);
        Assert.False(session.RefreshForMonitoring(telemetryVisible: false));
        Assert.Equal(1, hardware.RefreshCalls);
        Assert.Empty(hardware.Writes);
    }

    [Fact]
    public void HiddenActiveControllerStillRefreshesSafetyAndOverridesHighTemperature()
    {
        var hardware = new FakeHardware();
        var session = new FanControlSession(hardware);
        session.Apply("fan", new("Manual", 60));
        hardware.Refreshed = () => hardware.Safety = 86;
        Assert.True(session.RefreshForMonitoring(telemetryVisible: false));
        session.Tick();
        Assert.Equal(100, hardware.Writes[^1]);
        Assert.Contains("safety override", Assert.Single(session.Notices));
        session.ReleaseAll();
        Assert.False(session.RefreshForMonitoring(telemetryVisible: false));
        Assert.Equal(1, hardware.RefreshCalls);
    }

    [Fact]
    public void ManualControlRequiresDeviceSafetyTemperature()
    {
        var hardware = new FakeHardware { Safety = null };
        var session = new FanControlSession(hardware);
        Assert.Throws<InvalidOperationException>(() => session.Apply("fan", new("Manual", 60)));
        Assert.Empty(hardware.Writes);
        hardware.Safety = 50;
        session.Apply("fan", new("Manual", 60));
        hardware.Safety = null;
        session.Tick();
        Assert.Equal(["fan"], hardware.Restored);
        Assert.Empty(session.Rules);
    }

    [Fact]
    public void CorsairCoolantLimitOverridesBeforeCpuTemperatureLimit()
    {
        var hardware = new FakeHardware { Fans = [Fan with { SafetyLimit = 60, Minimum = 50 }], Safety = 61 };
        var session = new FanControlSession(hardware);
        session.Apply("fan", new("Manual", 50));
        Assert.Equal(100, hardware.Writes.Single());
        Assert.Contains("safety override", Assert.Single(session.Notices));
    }

    [Fact]
    public void HighDeviceTemperatureOverridesBothManualAndRemoteSensorCurves()
    {
        var hardware = new FakeHardware { Safety = 86 };
        var session = new FanControlSession(hardware);
        session.Apply("fan", new("Manual", 40));
        Assert.Equal(100, hardware.Writes[^1]);
        session.Apply("fan", Curve(new(30, 40), new(80, 100)));
        Assert.Equal(100, hardware.Writes[^1]);
        Assert.Contains("safety override", Assert.Single(session.Notices));
    }

    [Fact]
    public void ReductionsAreSmoothedButCoolingIncreasesAreImmediate()
    {
        var hardware = new FakeHardware();
        var session = new FanControlSession(hardware);
        session.Apply("fan", Curve(new(30, 40), new(80, 100)));
        hardware.Temperatures = [new("cpu", "CPU package", 80)];
        session.Tick();
        Assert.Equal(100, hardware.Writes[^1]);
        hardware.Temperatures = [new("cpu", "CPU package", 30)];
        session.Tick();
        Assert.Equal(98, hardware.Writes[^1]);
    }

    [Fact]
    public void ReapplyingManualSpeedCannotBypassDownwardRateLimit()
    {
        var hardware = new FakeHardware { Fans = [Fan with { Duty = 100 }] };
        var session = new FanControlSession(hardware);
        session.Apply("fan", new("Manual", 40));
        Assert.Equal(100, hardware.Writes[^1]);
        session.Tick();
        Assert.Equal(98, hardware.Writes[^1]);
        session.Apply("fan", new("Manual", 30));
        Assert.Equal(98, hardware.Writes[^1]);
    }

    [Fact]
    public void MissingFanStillAttemptsRestorationOfItsOwnedControl()
    {
        var hardware = new FakeHardware();
        var session = new FanControlSession(hardware);
        session.Apply("fan", new("Manual", 60));
        hardware.Fans = [];
        session.Tick();
        Assert.Equal(["fan"], hardware.Restored);
        Assert.Empty(session.Rules);
    }

    [Fact]
    public void FailedRestorationRemainsOwnedAndCanBeRetried()
    {
        var hardware = new FakeHardware();
        var session = new FanControlSession(hardware);
        session.Apply("fan", new("Manual", 60));
        hardware.FailRestore = true;
        Assert.Throws<AggregateException>(session.ReleaseAll);
        Assert.Single(session.Rules);
        Assert.True(session.RefreshForMonitoring(telemetryVisible: false));
        hardware.FailRestore = false;
        session.ReleaseAll();
        Assert.Empty(session.Rules);
        Assert.False(session.RefreshForMonitoring(telemetryVisible: false));
    }

    [Fact]
    public void FailedWriteRetainsRestorationResponsibility()
    {
        var hardware = new FakeHardware { FailWrite = true };
        var session = new FanControlSession(hardware);
        Assert.Throws<InvalidOperationException>(() => session.Apply("fan", new("Manual", 60)));
        Assert.Single(session.Rules);
        session.ReleaseAll();
        Assert.Equal(["fan"], hardware.Restored);
    }

    private sealed class FakeHardware : IFanHardware
    {
        public FanChannel[] Fans { get; set; } = [Fan];
        public FanTemperature[] Temperatures { get; set; } = [new("cpu", "CPU package", 50)];
        public double? Safety { get; set; } = 50;
        public bool FailRestore { get; set; }
        public bool FailWrite { get; set; }
        public int RefreshCalls { get; private set; }
        public Action? Refreshed { get; set; }
        public List<double> Writes { get; } = [];
        public List<string> Restored { get; } = [];
        public void Refresh()
        {
            RefreshCalls++;
            Refreshed?.Invoke();
        }
        public double? SafetyTemperature(string id) => Safety;
        public void Set(string id, double percent)
        {
            if (FailWrite) throw new InvalidOperationException("Driver write failed.");
            Writes.Add(percent);
        }
        public void Restore(string id)
        {
            if (FailRestore) throw new InvalidOperationException("Driver restoration failed.");
            Restored.Add(id);
        }
        public void Dispose() { }
    }
}
