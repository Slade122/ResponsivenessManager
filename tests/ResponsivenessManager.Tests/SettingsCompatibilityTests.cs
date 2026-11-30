namespace ResponsivenessManager.Tests;

public sealed class SettingsCompatibilityTests
{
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

    [Fact]
    public void SettingsImportRejectsMalformedJson()
    {
        Assert.False(ResponsivenessManager.Services.AppSettings.TryImportJson("{bad json", out var settings, out var error));
        Assert.Null(settings);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }
}
