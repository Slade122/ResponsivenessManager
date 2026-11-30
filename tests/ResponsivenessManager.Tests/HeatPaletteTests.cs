using ResponsivenessManager.Core;

namespace ResponsivenessManager.Tests;

public sealed class HeatPaletteTests
{
    [Theory]
    [InlineData("Default")]
    [InlineData("Colorblind-safe")]
    [InlineData("High contrast")]
    public void PaletteHasDistinctGoodWarningAndProblemColors(string palette)
    {
        var colors = new[] { HeatPalette.Color(0.05, palette), HeatPalette.Color(0.5, palette), HeatPalette.Color(0.95, palette) };
        Assert.Equal(3, colors.Distinct().Count());
    }
    [Theory]
    [InlineData(0.25)]
    [InlineData(0.5)]
    [InlineData(0.75)]
    public void DefaultPreservesExistingSeverityRamp(double level)
    {
        Assert.Equal(Heat.Color(level), HeatPalette.Color(level));
    }
}
