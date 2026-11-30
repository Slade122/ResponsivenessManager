namespace ResponsivenessManager.Core.Analysis;

public sealed record DefenderComponent(string Image, string Role);
public sealed record DefenderDriverComponent(string Image, string Role, bool FileCallbacks);

public static class DefenderComponents
{
    public static IReadOnlyList<DefenderComponent> Processes { get; } = Array.AsReadOnly<DefenderComponent>(
    [
        new("MsMpEng.exe", "Antivirus"),
        new("NisSrv.exe", "Network inspection"),
        new("MpDefenderCoreService.exe", "Core service"),
        new("MsSense.exe", "Endpoint detection"),
        new("MsSenseS.exe", "Endpoint detection"),
        new("SenseIR.exe", "Endpoint response"),
        new("SenseNdr.exe", "Endpoint network detection"),
        new("SenseCncProxy.exe", "Endpoint connectivity"),
        new("SenseSampleUploader.exe", "Sample submission"),
        new("SenseCM.exe", "Endpoint configuration"),
        new("SenseDlpProcessor.exe", "Endpoint DLP"),
        new("SenseDlpService.exe", "Endpoint DLP"),
        new("SenseFx.exe", "Endpoint protection"),
        new("SenseGPParser.exe", "Endpoint policy"),
        new("SenseIdentity.exe", "Endpoint identity"),
        new("SenseImdsCollector.exe", "Endpoint metadata"),
        new("SenseNAS.exe", "Endpoint assessment"),
        new("SenseTracer.exe", "Endpoint tracing"),
        new("SenseTVM.exe", "Vulnerability management"),
        new("MpCmdRun.exe", "Antivirus command"),
        new("MpDlpService.exe", "Data loss prevention"),
        new("MpDlpCmd.exe", "DLP command"),
        new("DlpUserAgent.exe", "User DLP"),
        new("MipDlp.exe", "Information protection"),
        new("DefenderAgentScan.exe", "Agent scan"),
        new("DefenderAiPlatformHost.exe", "AI protection host"),
        new("DefenderSessionHelper.exe", "Session helper"),
        new("MdOdrMcpFilter.exe", "On-device protection"),
        new("MpCopyAccelerator.exe", "Copy helper"),
        new("mpextms.exe", "Protection extension"),
        new("ConfigSecurityPolicy.exe", "Security policy"),
        new("smartscreen.exe", "Reputation protection"),
        new("SecurityHealthService.exe", "Security health (supporting)"),
        new("SecurityHealthSystray.exe", "Security UI (supporting)"),
        new("SecurityHealthHost.exe", "Security UI (supporting)"),
    ]);

    public static IReadOnlyList<DefenderDriverComponent> Drivers { get; } = Array.AsReadOnly<DefenderDriverComponent>(
    [
        new("WdFilter.sys", "Antivirus file filter", true),
        new("WdNisDrv.sys", "Network inspection", false),
        new("WdAiNisDrv.sys", "AI network inspection", false),
        new("MsSecFlt.sys", "Endpoint file filter", true),
        new("MsSecWfp.sys", "Endpoint network filter", false),
        new("MsSecCore.sys", "Endpoint core", false),
        new("WdBoot.sys", "Early-launch protection", false),
    ]);

    private static readonly Dictionary<string, DefenderComponent> processes =
        Processes.ToDictionary(component => Path.GetFileNameWithoutExtension(component.Image), StringComparer.OrdinalIgnoreCase);

    public static DefenderComponent? Process(string image)
    {
        var name = image.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? image[..^4] : image;
        return processes.GetValueOrDefault(name);
    }

    public static DefenderDriverComponent? Driver(string image) =>
        Drivers.FirstOrDefault(component => string.Equals(component.Image, image, StringComparison.OrdinalIgnoreCase));
}
