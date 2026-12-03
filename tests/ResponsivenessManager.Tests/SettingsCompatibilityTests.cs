namespace ResponsivenessManager.Tests;

public sealed class SettingsCompatibilityTests
{
    [Fact]
    public void StartupResultsNavigationDoesNotChangeTheApplicationStartPage()
    {
        Assert.True(ResponsivenessManager.Services.AppSettings.TryImportJson(
            "{\"StartupView\":3}", out var settings, out _));
        Assert.Equal(3, settings!.StartupView);
        Assert.Equal(5, settings.StartupResultsView);
        settings.StartupResultsView = 1;
        var json = System.Text.Json.JsonSerializer.Serialize(settings, ResponsivenessManager.Services.SettingsJsonContext.Default.AppSettings);
        Assert.True(ResponsivenessManager.Services.AppSettings.TryImportJson(json, out var saved, out _));
        Assert.Equal(3, saved!.StartupView);
        Assert.Equal(1, saved.StartupResultsView);
    }

    [Fact]
    public void OldSettingsJsonLoadsNewAppearanceDefaults()
    {
        Assert.True(ResponsivenessManager.Services.AppSettings.TryImportJson("{\"Tab\":7}", out var settings, out var error));
        Assert.Null(error);
        Assert.Equal(7, settings!.Tab);
        Assert.Equal("Dark", settings.Theme);
        Assert.Equal("#91ABC4", settings.AccentColor);
        Assert.Equal("Default", settings.HeatPalette);
        Assert.Equal(1, settings.DefaultGraphHistoryMinutes);
    }

    [Fact]
    public void SettingsImportValidatesCpuMeasurement()
    {
        Assert.True(ResponsivenessManager.Services.AppSettings.TryImportJson("{\"CpuMeasurement\":\"Etw\"}", out var settings, out _));
        Assert.Equal("Etw", settings!.CpuMeasurement);
        Assert.True(ResponsivenessManager.Services.AppSettings.TryImportJson("{}", out settings, out _));
        Assert.Equal("Utility", settings!.CpuMeasurement);
        Assert.False(ResponsivenessManager.Services.AppSettings.TryImportJson("{\"CpuMeasurement\":\"Guess\"}", out _, out _));
    }

    [Theory]
    [InlineData(250)]
    [InlineData(500)]
    [InlineData(1000)]
    [InlineData(2000)]
    public void SettingsImportAcceptsSupportedSampleIntervals(int interval)
    {
        Assert.True(ResponsivenessManager.Services.AppSettings.TryImportJson(
            $"{{\"SampleIntervalMilliseconds\":{interval}}}", out var settings, out _));
        Assert.Equal(interval, settings!.SampleIntervalMilliseconds);
    }

    [Fact]
    public void InvalidSampleIntervalIsRejectedOnImportAndOldSettingsDefaultToOneSecond()
    {
        Assert.False(ResponsivenessManager.Services.AppSettings.TryImportJson(
            "{\"SampleIntervalMilliseconds\":300}", out _, out _));
        Assert.True(ResponsivenessManager.Services.AppSettings.TryImportJson("{}", out var settings, out _));
        Assert.Equal(1000, settings!.SampleIntervalMilliseconds);
    }

    [Fact]
    public void SampleIntervalSurvivesSettingsSerialization()
    {
        var original = new ResponsivenessManager.Services.AppSettings { SampleIntervalMilliseconds = 250 };
        var json = System.Text.Json.JsonSerializer.Serialize(original, ResponsivenessManager.Services.SettingsJsonContext.Default.AppSettings);
        Assert.True(ResponsivenessManager.Services.AppSettings.TryImportJson(json, out var settings, out _));
        Assert.Equal(250, settings!.SampleIntervalMilliseconds);
    }

    [Fact]
    public void InvalidSavedIntervalFallsBackWithoutLosingOtherSettings()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "{\"SampleIntervalMilliseconds\":300,\"Tab\":7}");
            var settings = ResponsivenessManager.Services.AppSettings.Load(path);
            Assert.Equal(1000, settings.SampleIntervalMilliseconds);
            Assert.Equal(7, settings.Tab);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task SampleTimerAppliesIntervalChanges()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        foreach (var interval in new[] { 250, 500, 1000, 2000, 250 })
        {
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            Assert.True(await ResponsivenessManager.Core.MonitorEngine.WaitForNextSample(timer, interval, timeout.Token));
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Assert.InRange(elapsed, interval * 0.6, interval * 4 + 1000);
            Assert.Equal(TimeSpan.FromMilliseconds(interval), timer.Period);
        }
    }

    [Fact]
    public void SettingsImportRejectsMalformedJson()
    {
        Assert.False(ResponsivenessManager.Services.AppSettings.TryImportJson("{bad json", out var settings, out var error));
        Assert.Null(settings);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }
}
