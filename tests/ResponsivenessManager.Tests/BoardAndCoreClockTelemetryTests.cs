using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Analysis;
using ResponsivenessManager.Core.Collectors;

namespace ResponsivenessManager.Tests;

public sealed class BoardAndCoreClockTelemetryTests
{
    // Captured from the live overlay on an ROG STRIX X870-A (NCT6701D), trimmed.
    private const string Live = """
        {"gpuFanRpm":1045,"gpuFanAvailable":true,"cpuCoreClocksAvailable":true,"cpuCoreBaseMHz":4300,"cpuCoreActiveMHz":[5520,0,5599],"cpuCoreEffectiveMHz":[1380,12,4100],
         "cpuCoreBusyPercent":[25,0.2,74],"cpuMaxActiveCoreMHz":5599,"cpuBusiestCore":2,"cpuBusiestCoreActiveMHz":5599,"cpuBusiestCoreBusyPercent":74,
         "boardSensorChip":"Nuvoton NCT6701D","boardName":"ASUSTeK COMPUTER INC. ROG STRIX X870-A GAMING WIFI",
         "boardMotherboardTemperatureCelsius":40,"boardMotherboardTemperatureAvailable":true,
         "boardCpuSocketTemperatureCelsius":44,"boardCpuSocketTemperatureAvailable":true,
         "boardFans":[{"name":"CPU_FAN","rpm":2446},{"name":"CHA_FAN1","rpm":0}],"boardStoppedFans":[],
         "boardVoltages":[{"name":"+12V","volts":12.096},{"name":"+5V","volts":5},{"name":"Vcore","volts":1.208},{"name":"+3.3V","volts":3.328}]}
        """;

    private static IReadOnlyList<Finding> Findings(OverlayTelemetry system, HardwareErrorSummary? hardware = null) =>
        VerdictEngine.Evaluate(new(null, null, system, 0, null, [], []) { HardwareErrors = hardware }).Findings;

    [Fact]
    public void LivePipeFieldsParseWithoutRaisingFindings()
    {
        var system = OverlayPipeClient.Parse(Live)!;
        Assert.Equal([5520, 0, 5599], system.CpuCoreActiveMHz!);
        Assert.Equal(2, system.CpuBusiestCore);
        Assert.True(system.GpuFanAvailable);
        Assert.Equal(1045, system.GpuFanRpm);
        Assert.Equal(2446, system.BoardFans!.Single(fan => fan.Name == "CPU_FAN").Rpm);
        Assert.Equal(12.096, system.BoardVoltages!.Single(rail => rail.Name == "+12V").Volts);
        Assert.Equal(40, system.BoardMotherboardTemperatureCelsius);
        Assert.Null(system.SaturatedCoreActiveMHz);
        Assert.Empty(system.BoardRailsOutOfTolerance);
        var findings = Findings(system);
        Assert.DoesNotContain(findings, finding => finding.Title.Contains("rail") || finding.Title.Contains("stopped") || finding.Title.Contains("base clock"));
    }

    [Fact]
    public void SaturatedCoreBelowBaseRaisesAWarning()
    {
        var system = new OverlayTelemetry { CpuCoreClocksAvailable = true, CpuCoreBaseMHz = 4300,
            CpuBusiestCore = 5, CpuBusiestCoreBusyPercent = 98, CpuBusiestCoreActiveMHz = 3000 };
        Assert.Equal(3000, system.SaturatedCoreActiveMHz);
        Assert.Contains(Findings(system), finding => finding.Severity == Severity.Warning && finding.Title.Contains("base"));

        var notSaturated = new OverlayTelemetry { CpuCoreClocksAvailable = true, CpuCoreBaseMHz = 4300,
            CpuBusiestCore = 5, CpuBusiestCoreBusyPercent = 40, CpuBusiestCoreActiveMHz = 3000 };
        Assert.Null(notSaturated.SaturatedCoreActiveMHz);
        Assert.DoesNotContain(Findings(notSaturated), finding => finding.Title.Contains("base"));
    }

    [Theory]
    [InlineData("CPU_FAN")]
    [InlineData("AIO_PUMP")]
    [InlineData("CHA_FAN2")]
    [InlineData("CHA FAN2")]
    public void ZeroFanTachometerAloneIsAnObservationRegardlessOfHeaderName(string header)
    {
        var system = new OverlayTelemetry { BoardSensorChip = "Nuvoton NCT6701D", BoardStoppedFans = [header] };
        var finding = Assert.Single(Findings(system), item => item.Title.StartsWith(header));
        Assert.Equal(Severity.Notice, finding.Severity);
        Assert.Equal($"{header} reports 0 RPM", finding.Title);
        Assert.Contains("does not establish a cooling failure", finding.Detail);
    }

    [Fact]
    public void SaggingRailIsFlaggedButVcoreIsIgnored()
    {
        var system = new OverlayTelemetry { BoardVoltages = [new("+12V", 11.0), new("+5V", 5.02), new("Vcore", 0.6)] };
        var rail = Assert.Single(system.BoardRailsOutOfTolerance);
        Assert.Equal("+12V", rail.Name);
        Assert.Contains(Findings(system), finding => finding.Title.StartsWith("+12V rail measured 11.00 V"));
    }

    private static string WheaXml(int id, string time, params (string Name, string Value)[] data) => $"""
        <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
          <System><Provider Name="Microsoft-Windows-WHEA-Logger"/><EventID>{id}</EventID><TimeCreated SystemTime="{time}"/></System>
          <EventData>{string.Concat(data.Select(item => $"<Data Name=\"{item.Name}\">{item.Value}</Data>"))}</EventData>
        </Event>
        """;

    [Fact]
    public void WheaEventsParseIntoKindsAndMcaStatusBits()
    {
        var machineCheck = HardwareErrorCollector.Parse(WheaXml(19, "2025-01-02T03:04:05.000Z",
            ("ErrorSource", "1"), ("ApicId", "14"), ("MCABank", "5"), ("MciStat", "0x9c2040000000011b"), ("ErrorType", "9")))!;
        Assert.Equal(HardwareErrorKind.CorrectedMachineCheck, machineCheck.Kind);
        Assert.Equal("Corrected Machine Check", machineCheck.Source);
        Assert.Equal(14, machineCheck.ApicId);
        Assert.Equal(5, machineCheck.McaBank);
        Assert.False(machineCheck.Uncorrected);
        Assert.True(machineCheck.Corrected);

        var uncorrected = HardwareErrorCollector.Parse(WheaXml(19, "2025-01-02T03:04:05.000Z",
            ("ErrorSource", "1"), ("MCABank", "1"), ("MciStat", "0xBE00000000800400")))!;
        Assert.True(uncorrected.Uncorrected);
        Assert.True(uncorrected.ContextCorrupt);

        Assert.Equal(HardwareErrorKind.CorrectedPcie, HardwareErrorCollector.Parse(WheaXml(17, "2025-01-02T03:04:05Z", ("ErrorSource", "4")))!.Kind);
        Assert.Equal(HardwareErrorKind.CorrectedMemory, HardwareErrorCollector.Parse(WheaXml(47, "2025-01-02T03:04:05Z", ("ErrorSource", "2")))!.Kind);
        Assert.Equal(HardwareErrorKind.Fatal, HardwareErrorCollector.Parse(WheaXml(18, "2025-01-02T03:04:05Z", ("ErrorSource", "0")))!.Kind);
        Assert.Null(HardwareErrorCollector.Parse(WheaXml(46, "2025-01-02T03:04:05Z")));
        Assert.Null(HardwareErrorCollector.Parse("not xml"));
    }

    [Fact]
    public void WheaSummaryDrivesSeverity()
    {
        var old = new HardwareErrorEvent(DateTime.Now.AddDays(-5), 19, HardwareErrorKind.CorrectedMachineCheck, "Corrected Machine Check", null, 2, 5, 0x9c2040000000011b);
        var corrected = new HardwareErrorSummary(true, null, 30, [old]);
        Assert.Contains(Findings(new OverlayTelemetry(), corrected), finding => finding.Severity == Severity.Warning && finding.Title.Contains("corrected hardware error"));

        var oldVerdict = VerdictEngine.Evaluate(new(null, null, new OverlayTelemetry(), 0, null, [], []) { HardwareErrors = corrected });
        Assert.DoesNotContain("hardware error", oldVerdict.Headline);
        Assert.Contains(oldVerdict.Findings, finding => finding.History && finding.Title.Contains("corrected hardware error"));

        var recent = new HardwareErrorSummary(true, null, 30, [old, old with { Time = DateTime.Now.AddHours(-1) }]);
        var recentVerdict = VerdictEngine.Evaluate(new(null, null, new OverlayTelemetry(), 0, null, [], []) { HardwareErrors = recent });
        Assert.DoesNotContain("hardware error", recentVerdict.Headline);
        Assert.Contains(recentVerdict.Findings, finding => finding.Title.Contains("corrected hardware error"));
        Assert.Contains(Findings(new OverlayTelemetry(), recent), finding => finding.Severity == Severity.Problem && finding.Title.Contains("1 in the last 24 h"));

        var fatal = new HardwareErrorSummary(true, null, 30, [old with { Kind = HardwareErrorKind.Fatal }]);
        Assert.Equal(1, fatal.Fatal);
        Assert.Contains(Findings(new OverlayTelemetry(), fatal), finding => finding.Severity == Severity.Problem && finding.Title.Contains("uncorrected"));
        var recentFatal = new HardwareErrorSummary(true, null, 30, [old with { Kind = HardwareErrorKind.Fatal, Time = DateTime.Now.AddMinutes(-1) }]);
        var fatalVerdict = VerdictEngine.Evaluate(new(null, null, new OverlayTelemetry(), 0, null, [], []) { HardwareErrors = recentFatal });
        Assert.Equal(Severity.Problem, fatalVerdict.Severity);
        Assert.Contains("uncorrected hardware error", fatalVerdict.Headline);

        Assert.DoesNotContain(Findings(new OverlayTelemetry(), new HardwareErrorSummary(true, null, 30, [])), finding => finding.Title.Contains("WHEA"));
        Assert.DoesNotContain(Findings(new OverlayTelemetry(), HardwareErrorSummary.Unavailable("denied")), finding => finding.Title.Contains("WHEA"));
    }

    [Fact]
    public void WheaWatcherFailureIsUnavailableNotAnErrorFreeObservation()
    {
        using var collector = new HardwareErrorCollector();
        collector.SetUnavailable(new InvalidOperationException("event stream stopped"));
        var summary = collector.Snapshot();
        Assert.False(summary.Available);
        Assert.Contains("event stream stopped", summary.Breakdown());
        Assert.DoesNotContain("No WHEA", summary.Breakdown());
        Assert.Equal("access denied", HardwareErrorSummary.Unavailable("access denied").Breakdown());
    }

    [Fact]
    public void LiveWheaLogIsReadable()
    {
        using var collector = new HardwareErrorCollector();
        collector.Start();
        var summary = collector.Snapshot();
        Assert.True(summary.Available, summary.Status);
        Assert.NotEmpty(summary.Breakdown());
    }
}
