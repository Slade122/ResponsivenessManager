using ResponsivenessManager.Core.Collectors;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace ResponsivenessManager.Tests;

public class ProcessorPowerSettingsTests
{
    [Fact]
    public void FormatsChoicesAndRangesWithoutLosingTheirValues()
    {
        Assert.Equal("Aggressive (2)", ProcessorPowerSettingsReader.FormatValue(2, "Aggressive", null));
        Assert.Equal("75 %", ProcessorPowerSettingsReader.FormatValue(75, null, "%"));
        Assert.Equal("42", ProcessorPowerSettingsReader.FormatValue(42, null, null));
    }

    [Fact]
    public void ReadsActivePlanIncludingHiddenProcessorSettings()
    {
        var configuration = ProcessorPowerSettingsReader.Read();
        using var powercfg = Process.Start(new ProcessStartInfo("powercfg.exe", "/QH SCHEME_CURRENT SUB_PROCESSOR")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        var output = powercfg.StandardOutput.ReadToEnd();
        powercfg.WaitForExit();
        Assert.Equal(0, powercfg.ExitCode);
        var expected = Regex.Matches(output, @"(?m)^ {4}\S[^\r\n]*?\b([0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12})\b")
            .Select(match => Guid.Parse(match.Groups[1].Value)).Order().ToArray();
        Assert.False(string.IsNullOrWhiteSpace(configuration.Scheme));
        Assert.NotEmpty(expected);
        Assert.Equal(expected, configuration.Settings.Select(setting => setting.Id).Order().ToArray());
        Assert.Equal(configuration.Settings.Count, configuration.Settings.Select(setting => setting.Id).Distinct().Count());
        var minimum = Assert.Single(configuration.Settings, setting => setting.Id == new Guid("893dee8e-2bef-41e0-89c6-b55d0929964c"));
        Assert.DoesNotContain("Unavailable", minimum.AcValue);
        Assert.DoesNotContain("Unavailable", minimum.DcValue);
        Assert.EndsWith(" %", minimum.AcValue);
        Assert.EndsWith(" %", minimum.DcValue);
    }
}
