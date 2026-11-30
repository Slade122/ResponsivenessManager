using ResponsivenessManager.Core.Analysis;
using ResponsivenessManager.Core.Collectors;

namespace ResponsivenessManager.Tests;

public sealed class CpuSensorTelemetryTests
{
    private const string LivePbo = """
        {"cpuTemperatureCelsius":61.25,"cpuTemperatureAvailable":true,"cpuTemperatureSource":"AMD SMN Tctl/Tdie via PawnIO",
         "cpuCcdTemperatureMaxCelsius":50.6,"cpuCcdTemperatureAvailable":true,"cpuThermalLimitCelsius":90,"cpuThermalLimitAvailable":true,
         "cpuPackagePowerWatts":95.2,"cpuPackagePowerAvailable":true,"cpuPptWatts":95.4,"cpuPptLimitWatts":1000.0000610351562,
         "cpuTdcAmps":43.6,"cpuTdcLimitAmps":1000.0000610351562,"cpuEdcAmps":58,"cpuEdcLimitAmps":1000.0000610351562,
         "cpuPowerLimitsAvailable":true,"cpuPowerLimitSource":"AMD SMU PM table 0x00620205 via PawnIO",
         "cpuPerformanceLimitFlags":0,"cpuPerformanceLimitFlagsAvailable":true}
        """;

    [Fact]
    public void PipeFieldsParseAndBoardUnlimitedLimitsAreNotTreatedAsCaps()
    {
        var system = OverlayPipeClient.Parse(LivePbo)!;
        Assert.Equal(95.2, system.CpuPackagePowerWatts);
        Assert.Equal(50.6, system.CpuCcdTemperatureMaxCelsius);
        Assert.Equal("AMD SMU PM table 0x00620205 via PawnIO", system.CpuPowerLimitSource);
        Assert.Equal(28.75, system.CpuThermalHeadroomCelsius);
        Assert.Null(system.CpuPowerLimitUse);
        Assert.True(system.CpuPowerLimitsBoardUnlimited);
        Assert.DoesNotContain(VerdictEngine.Evaluate(new(null, null, system, 0, null, [], [])).Findings,
            finding => finding.Title.Contains("firmware"));
    }

    [Fact]
    public void RealLimitsReportTheHighestUseAndRaiseAFinding()
    {
        var system = new OverlayTelemetry { CpuPowerLimitsAvailable = true,
            CpuPptWatts = 190, CpuPptLimitWatts = 200, CpuTdcAmps = 100, CpuTdcLimitAmps = 160,
            CpuEdcAmps = 150, CpuEdcLimitAmps = 1000 };
        Assert.Equal(("PPT", 95.0), system.CpuPowerLimitUse);
        Assert.False(system.CpuPowerLimitsBoardUnlimited);
        Assert.Contains(VerdictEngine.Evaluate(new(null, null, system, 0, null, [], [])).Findings,
            finding => finding.Title == "CPU PPT at 95% of its firmware limit");
    }

    [Fact]
    public void NearThermalLimitRaisesAFindingButUnknownLimitDoesNot()
    {
        var hot = new OverlayTelemetry { CpuTemperatureAvailable = true, CpuTemperatureCelsius = 88,
            CpuThermalLimitAvailable = true, CpuThermalLimitCelsius = 90 };
        Assert.Contains(VerdictEngine.Evaluate(new(null, null, hot, 0, null, [], [])).Findings,
            finding => finding.Title.Contains("below its 90 C firmware limit"));
        var unknownLimit = new OverlayTelemetry { CpuTemperatureAvailable = true, CpuTemperatureCelsius = 88 };
        Assert.Null(unknownLimit.CpuThermalHeadroomCelsius);
        Assert.DoesNotContain(VerdictEngine.Evaluate(new(null, null, unknownLimit, 0, null, [], [])).Findings,
            finding => finding.Title.Contains("firmware limit"));
    }

    [Fact]
    public void MissingLimitsAreUnavailableRatherThanUnlimited()
    {
        var system = OverlayPipeClient.Parse("""{"cpuPowerLimitsAvailable":false,"cpuSensorStatus":"CPU temperature requires the PawnIO driver"}""")!;
        Assert.Null(system.CpuPowerLimitUse);
        Assert.False(system.CpuPowerLimitsBoardUnlimited);
        Assert.Equal("CPU temperature requires the PawnIO driver", system.CpuSensorStatus);
    }
}
