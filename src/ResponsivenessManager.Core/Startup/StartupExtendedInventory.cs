using System.Runtime.InteropServices;
using System.Security;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;
using Windows.Management.Deployment;

namespace ResponsivenessManager.Core.Startup;

internal static class StartupExtendedInventory
{
    internal static void ReadServices(List<StartupEntry> entries, List<string> warnings, int maximumEntries)
    {
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
            if (root is null) { warnings.Add("Automatic service configuration key is unavailable."); return; }
            foreach (var name in root.GetSubKeyNames())
            {
                if (entries.Count >= maximumEntries) { warnings.Add("Automatic service inventory entry limit reached."); return; }
                try
                {
                    using var service = root.OpenSubKey(name);
                    if (service?.GetValue("Start") is not int start || start != 2 ||
                        service.GetValue("Type") is not int type || (type & 0x30) == 0)
                        continue;
                    var command = service.GetValue("ImagePath", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
                    var parsed = StartupAttribution.ParseCommand(Environment.ExpandEnvironmentVariables(command));
                    var dependencies = service.GetValue("DependOnService") as string[] ?? [];
                    var groups = service.GetValue("DependOnGroup") as string[] ?? [];
                    var delayed = service.GetValue("DelayedAutoStart") is int delay && delay == 1;
                    var display = service.GetValue("DisplayName") as string;
                    entries.Add(new StartupEntry
                    {
                        Id = $"service:{name}", Name = string.IsNullOrWhiteSpace(display) || display.StartsWith('@') ? name : display,
                        Source = "Automatic service", Command = command,
                        Executable = (type & 0x20) == 0 ? StartupAttribution.NormalizePath(parsed.Executable) : null,
                        Arguments = parsed.Arguments,
                        Enabled = true, SessionId = 0, Trigger = delayed ? "Automatic (delayed)" : "Automatic",
                        Details = $"Service: {name}. Account: {service.GetValue("ObjectName") as string ?? "Unknown"}. " +
                            $"Dependencies: {(dependencies.Length == 0 ? "None declared" : string.Join(", ", dependencies))}. " +
                            $"Dependency groups: {(groups.Length == 0 ? "None declared" : string.Join(", ", groups))}. " +
                            "Configuration only: dependencies do not establish waits or elapsed delay. " +
                            "Shared-host costs cannot be assigned to an individual service without service-specific evidence. " +
                            "Automatic configuration does not prove execution or readiness; unresolvable executable paths remain unmatched.",
                    });
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
                {
                    warnings.Add($"Service {name}: {exception.Message}");
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            warnings.Add($"Automatic services: {exception.Message}");
        }
    }

    internal static void ReadPackages(List<StartupEntry> entries, List<string> warnings, string? userSid, int maximumEntries)
    {
        if (userSid is null) { warnings.Add("Packaged startup inventory requires the current user's SID."); return; }
        try
        {
            var manager = new PackageManager();
            var count = 0;
            foreach (var package in manager.FindPackagesForUser(userSid))
            {
                if (++count > 2000 || entries.Count >= maximumEntries)
                {
                    warnings.Add("Packaged startup inventory limit reached; results are partial.");
                    return;
                }
                string packageName = "Unknown package";
                try
                {
                    if (package.IsFramework || package.IsResourcePackage) continue;
                    packageName = package.Id.Name;
                    var directory = package.InstalledLocation.Path;
                    var path = Path.Combine(directory, "AppxManifest.xml");
                    if (!StartupInventoryReader.CanReadFile(File.GetAttributes(directory)) ||
                        !StartupInventoryReader.CanReadFile(File.GetAttributes(path)))
                    {
                        warnings.Add($"Package {packageName}: offline, recall, or reparse manifest was not opened.");
                        continue;
                    }
                    using var stream = File.OpenRead(path);
                    if (stream.Length > 2 * 1024 * 1024)
                    {
                        warnings.Add($"Package {packageName}: manifest exceeds the read limit.");
                        continue;
                    }
                    using var xml = XmlReader.Create(stream, new XmlReaderSettings
                    {
                        DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 2 * 1024 * 1024
                    });
                    var declarations = ParsePackage(XElement.Load(xml), package.Id.FamilyName, directory, userSid);
                    foreach (var entry in declarations)
                    {
                        if (entries.Count >= maximumEntries)
                        {
                            warnings.Add("Packaged startup inventory entry limit reached.");
                            return;
                        }
                        entries.Add(entry);
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                    SecurityException or COMException or XmlException or ArgumentException)
                {
                    warnings.Add($"Package {packageName}: {exception.Message}");
                }
            }
        }
        catch (Exception exception) when (exception is COMException or UnauthorizedAccessException)
        {
            warnings.Add($"Packaged startup inventory: {exception.Message}");
        }
    }

    internal static StartupEntry[] ParsePackage(XElement manifest, string family, string directory, string sid)
    {
        var entries = new List<StartupEntry>();
        foreach (var application in manifest.Descendants().Where(element => element.Name.LocalName == "Application"))
        foreach (var extension in application.Descendants().Where(element => element.Name.LocalName == "Extension" &&
            (string?)element.Attribute("Category") == "windows.startupTask"))
        foreach (var task in extension.Elements().Where(element => element.Name.LocalName == "StartupTask"))
        {
            var id = (string?)task.Attribute("TaskId");
            if (string.IsNullOrWhiteSpace(id)) continue;
            var executable = (string?)extension.Attribute("Executable") ?? (string?)application.Attribute("Executable");
            var arguments = (string?)extension.Attribute("Arguments") ?? "";
            string? path = null;
            if (!string.IsNullOrWhiteSpace(executable) && !executable.Contains('$') && !Path.IsPathRooted(executable))
            {
                var normalized = StartupAttribution.NormalizePath(Path.Combine(directory, executable));
                if (normalized is not null && normalized.StartsWith(directory.TrimEnd('\\') + '\\', StringComparison.OrdinalIgnoreCase))
                    path = normalized;
            }
            var display = (string?)task.Attribute("DisplayName");
            entries.Add(new StartupEntry
            {
                Id = $"package:{family}:{(string?)application.Attribute("Id")}:{id}",
                Name = string.IsNullOrWhiteSpace(display) || display.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase)
                    ? $"{family} / {id}" : display,
                Source = "Packaged startup declaration", Executable = path, Arguments = arguments,
                Command = path is null ? executable ?? "(package activation)" : $"\"{path}\" {arguments}".TrimEnd(),
                UserSid = sid, Enabled = null, Trigger = "Sign-in (declaration)",
                Details = $"Package: {family}. Task: {id}. Manifest default Enabled: {(string?)task.Attribute("Enabled") ?? "Not specified"}. " +
                    "Declaration only; the user's actual StartupTask state and execution are not established. " +
                    "Version-specific paths are not stable identities. Command matching remains candidate attribution, not proof this task launched it.",
            });
        }
        return entries.ToArray();
    }
}
