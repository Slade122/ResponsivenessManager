using System.Globalization;
using System.Text.RegularExpressions;

namespace ResponsivenessManager.Core.Collectors;

/// <summary>Event data by position (as Windows stores it) and, when parsed from XML, by name.</summary>
public readonly record struct SystemEventFields(IReadOnlyList<string> Values, IReadOnlyDictionary<string, string>? Names)
{
    public string? At(int index) => index < Values.Count && !string.IsNullOrWhiteSpace(Values[index]) ? Values[index].Trim() : null;

    public string? Named(string name) => Names is not null && Names.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;
}

/// <summary>Plain-language meaning of the Windows events that say something about system health.</summary>
public static class SystemEventCatalog
{
    private sealed record Entry(
        SystemEventArea Area,
        SystemEventWeight Weight,
        bool Responsiveness,
        string Meaning,
        string Advice,
        Func<SystemEventFields, string?>? Subject = null,
        Func<SystemEventFields, string?>? Detail = null);

    private static readonly Regex NetRuntimeApplication = new(@"Application:\s*(\S+)", RegexOptions.CultureInvariant);
    private static readonly Regex IntelEthernet = new(@"^(e1\w*express|e2f\w*|e1[dirkq]\w*|i40e\w*|ixgbe\w*|ixn\w*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex OtherEthernet = new(@"^(rt\w*64\w*|rtux64w10|rtcx\w*|mlx\w*|b57nd\w*|bxnd\w*|aqnic\w*|athw\w*|netwtw\w*|mrvl\w*|kille?r\w*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> StorageMiniports = new(StringComparer.OrdinalIgnoreCase)
    {
        "stornvme", "storahci", "storport", "nvme", "secnvme", "iaStorAC", "iaStorA", "iaStorAV", "iaStorAVC", "iaStorVD", "iaStorV",
        "amdsata", "amd_sata", "amdsbs", "rcraid", "rcbottom", "megasas", "megasas2i", "megasas35i", "LSI_SAS", "LSI_SAS2i", "LSI_SAS3i", "percsas2i", "percsas3i",
        "UASPStor", "USBSTOR", "spaceport",
    };

    private static readonly Dictionary<string, Entry> NoiseProviders = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Microsoft-Windows-DistributedCOM"] = Noise(SystemEventArea.Services, "COM permission/launch notice", "Logged constantly by healthy Windows installs; Microsoft documents most DCOM 10016/10010 entries as safe to ignore."),
        ["VBScriptDeprecationAlert"] = Noise(SystemEventArea.Other, "VBScript deprecation notice", "Something ran a VBScript; Windows warns that VBScript is being retired. Harmless."),
        ["Universal Print"] = Noise(SystemEventArea.Other, "Universal Print notice", "Cloud printing service chatter; harmless unless printing to Universal Print fails."),
        ["Microsoft-Windows-RestartManager"] = Noise(SystemEventArea.Updates, "Installer could not close an app", "An installer asked an app to close for an update. Routine."),
        ["Microsoft-Windows-Perflib"] = Noise(SystemEventArea.Other, "Performance counter provider notice", "A performance counter library failed to load. Affects only counter readers; harmless."),
        ["Microsoft-Windows-PerfNet"] = Noise(SystemEventArea.Other, "Network performance counter notice", "A network performance counter could not open. Harmless."),
        ["Microsoft-Windows-WMI"] = Noise(SystemEventArea.Other, "WMI provider registration notice", "A WMI provider registered with broad rights. Routine for many vendor tools."),
        ["Microsoft-Windows-Kernel-EventTracing"] = Noise(SystemEventArea.Other, "Tracing session notice", "An event tracing session started or filled up. Routine diagnostics chatter."),
        ["Microsoft-Windows-Security-SPP"] = Noise(SystemEventArea.Other, "Licensing service notice", "Software Protection scheduling chatter. Harmless."),
        ["Microsoft-Windows-User Profiles Service"] = Noise(SystemEventArea.Other, "Profile unload notice", "An app held the registry briefly while you signed out. Routine."),
        ["Schannel"] = Noise(SystemEventArea.Network, "TLS handshake notice", "A secure connection attempt was refused by one side. Logged constantly; harmless unless a specific site fails."),
        ["Microsoft-Windows-Smartcard-Server"] = Noise(SystemEventArea.Other, "Smart card service notice", "Smart card service chatter. Harmless without a smart card."),
        ["Microsoft-Windows-DeviceSetupManager"] = Noise(SystemEventArea.Drivers, "Device metadata download notice", "Windows could not fetch device metadata. Harmless."),
        ["Microsoft-Windows-WLAN-AutoConfig"] = Noise(SystemEventArea.Network, "Wi-Fi extension notice", "The Wi-Fi extensibility module stopped; usually logged at shutdown or when Wi-Fi is unused."),
        ["Microsoft-Windows-DeviceAssociationService"] = Noise(SystemEventArea.Drivers, "Device pairing notice", "Device association chatter. Harmless."),
    };

    private static readonly Dictionary<(string Provider, int Id), Entry> Known = new(new ProviderIdComparer())
    {
        // Storage: these stall every thread waiting on the disk.
        [("disk", 7)] = new(SystemEventArea.Storage, SystemEventWeight.Critical, true, "Disk reported a bad block",
            "The drive could not read part of its surface. Back up now and check the drive's SMART health; bad blocks usually multiply.", f => f.At(0)),
        [("disk", 11)] = new(SystemEventArea.Storage, SystemEventWeight.Critical, true, "Disk controller error",
            "The storage controller reported an error talking to the drive. Check the cable/slot and the controller driver.", f => f.At(0)),
        [("disk", 51)] = new(SystemEventArea.Storage, SystemEventWeight.Significant, true, "Error while paging to disk",
            "Windows hit an error writing memory pages to disk. Repeats point at a failing drive, cable or controller.", f => f.At(0)),
        [("disk", 153)] = new(SystemEventArea.Storage, SystemEventWeight.Significant, true, "Disk I/O had to be retried",
            "A read or write took so long Windows retried it; apps waiting on the disk freeze meanwhile. Check drive health, firmware and cabling.", f => f.At(0)),
        [("disk", 157)] = new(SystemEventArea.Storage, SystemEventWeight.Significant, true, "Disk was surprise-removed",
            "A drive disappeared while in use. Common for USB drives; for internal drives it points at power or cabling.", f => f.At(0)),
        [("volmgr", 161)] = new(SystemEventArea.Storage, SystemEventWeight.Minor, false, "Crash dump could not be written",
            "Windows could not set up the crash dump file. Only matters when diagnosing blue screens."),
        // File system.
        [("Microsoft-Windows-Ntfs", 55)] = new(SystemEventArea.FileSystem, SystemEventWeight.Critical, true, "File system corruption",
            "NTFS found corruption on a volume. Run chkdsk and check the drive's health.", f => f.Named("DriveName") ?? f.At(1)),
        [("Ntfs", 55)] = new(SystemEventArea.FileSystem, SystemEventWeight.Critical, true, "File system corruption",
            "NTFS found corruption on a volume. Run chkdsk and check the drive's health.", f => f.At(1)),
        [("Microsoft-Windows-Ntfs", 98)] = new(SystemEventArea.FileSystem, SystemEventWeight.Significant, false, "Volume needs a file system scan",
            "NTFS found something to check on this volume. Windows' maintenance will scan it, or run chkdsk /scan now.", f => f.Named("DriveName") ?? f.At(1)),
        [("Microsoft-Windows-Ntfs", 137)] = new(SystemEventArea.FileSystem, SystemEventWeight.Minor, false, "Transaction log reset failed",
            "NTFS could not reset a transaction log. Usually harmless; repeats suggest volume trouble."),
        [("Microsoft-Windows-Ntfs", 140)] = new(SystemEventArea.FileSystem, SystemEventWeight.Significant, true, "Write to the volume failed",
            "NTFS failed to flush data to the disk. Points at the drive, controller or a removed device.", f => f.Named("DriveName") ?? f.At(1)),
        [("Ntfs", 50)] = new(SystemEventArea.FileSystem, SystemEventWeight.Significant, true, "Delayed write failed",
            "Data could not be written to disk and may be lost. Points at the drive, controller or a removed device."),
        [("Ntfs", 57)] = new(SystemEventArea.FileSystem, SystemEventWeight.Significant, true, "Delayed write failed",
            "Data could not be written to disk and may be lost. Points at the drive, controller or a removed device."),
        // Crashes and power.
        [("Microsoft-Windows-Kernel-Power", 41)] = new(SystemEventArea.Power, SystemEventWeight.Critical, false, "PC restarted without shutting down cleanly",
            "Windows rebooted after losing power, a hard hang or a crash. Look for a matching blue screen; otherwise suspect PSU, overclock or thermals."),
        [("EventLog", 6008)] = new(SystemEventArea.Power, SystemEventWeight.Significant, false, "Previous shutdown was unexpected",
            "The last shutdown did not complete normally. Pair with Kernel-Power 41 and any bugcheck entries."),
        [("Microsoft-Windows-WER-SystemErrorReporting", 1001)] = new(SystemEventArea.Power, SystemEventWeight.Critical, false, "Blue screen (bugcheck)",
            "Windows crashed. The bugcheck code and dump point at the driver or hardware responsible.", null, f => f.Named("param1") ?? f.At(0)),
        [("BugCheck", 1001)] = new(SystemEventArea.Power, SystemEventWeight.Critical, false, "Blue screen (bugcheck)",
            "Windows crashed. The bugcheck code and dump point at the driver or hardware responsible.", null, f => f.At(0)),
        [("Microsoft-Windows-Kernel-Processor-Power", 37)] = new(SystemEventArea.Power, SystemEventWeight.Significant, true, "Firmware limited CPU speed",
            "The firmware capped processor speed, usually for heat or power. Expect slowdowns while capped; check cooling and BIOS power limits."),
        [("Microsoft-Windows-Kernel-Power", 125)] = new(SystemEventArea.Power, SystemEventWeight.Minor, false, "Thermal zone reported",
            "Firmware reported a thermal zone. Informational unless paired with throttling."),
        [("Microsoft-Windows-Kernel-Power", 86)] = new(SystemEventArea.Power, SystemEventWeight.Minor, false, "Thermal zone trip point reached",
            "A thermal sensor crossed a trip point. Check cooling if it repeats."),
        // Hardware errors (detailed separately by the WHEA collector).
        [("Microsoft-Windows-WHEA-Logger", 1)] = new(SystemEventArea.Hardware, SystemEventWeight.Critical, true, "Uncorrected hardware error",
            "The CPU, memory or PCIe reported an error it could not correct. Return overclocks to stock and test memory."),
        [("Microsoft-Windows-WHEA-Logger", 18)] = new(SystemEventArea.Hardware, SystemEventWeight.Critical, true, "Fatal hardware error",
            "The CPU reported a fatal machine check. Return overclocks to stock and test memory and power delivery."),
        [("Microsoft-Windows-WHEA-Logger", 17)] = new(SystemEventArea.Hardware, SystemEventWeight.Significant, true, "Corrected PCIe hardware error",
            "A PCIe link needed error correction; each costs an interrupt. Reseat the device or set the slot to a lower link speed."),
        [("Microsoft-Windows-WHEA-Logger", 19)] = new(SystemEventArea.Hardware, SystemEventWeight.Significant, true, "Corrected CPU/memory hardware error",
            "The CPU or memory needed error correction. Usually unstable overclock or memory timings."),
        [("Microsoft-Windows-WHEA-Logger", 47)] = new(SystemEventArea.Hardware, SystemEventWeight.Significant, true, "Corrected memory error",
            "Memory needed error correction. Test RAM and return XMP/EXPO to stock if it repeats."),
        // Graphics.
        [("Display", 4101)] = new(SystemEventArea.Graphics, SystemEventWeight.Significant, true, "Display driver stopped responding and recovered",
            "A GPU timeout (TDR): the screen froze for a few seconds while the driver reset. Check GPU overclock, driver version and temperatures."),
        [("nvlddmkm", 13)] = new(SystemEventArea.Graphics, SystemEventWeight.Significant, true, "NVIDIA graphics exception",
            "The GPU reported an engine error (Xid). Check GPU overclock, driver version and power."),
        [("nvlddmkm", 14)] = new(SystemEventArea.Graphics, SystemEventWeight.Significant, true, "NVIDIA graphics exception",
            "The GPU reported an engine error. Check GPU overclock, driver version and power."),
        [("nvlddmkm", 153)] = new(SystemEventArea.Graphics, SystemEventWeight.Significant, true, "NVIDIA driver reset the GPU",
            "The GPU stopped responding and the driver reset it; the screen froze meanwhile."),
        // Drivers and devices.
        [("Microsoft-Windows-Kernel-PnP", 219)] = new(SystemEventArea.Drivers, SystemEventWeight.Minor, false, "Driver failed to load for a device",
            "A device's driver did not start at boot. Often harmless (virtual or absent devices); matters if a device is missing.", f => DriverName(f.At(4))),
        [("Microsoft-Windows-Kernel-PnP", 225)] = Noise(SystemEventArea.Drivers, "App delayed a device removal",
            "An app held a device open while Windows tried to remove it. Routine."),
        [("Service Control Manager", 7026)] = new(SystemEventArea.Drivers, SystemEventWeight.Minor, false, "Boot driver failed to load",
            "A boot-time driver did not load. Often a leftover from uninstalled software.", f => f.At(0)),
        // Applications.
        [("Application Error", 1000)] = new(SystemEventArea.Applications, SystemEventWeight.Significant, false, "App crashed",
            "The app closed unexpectedly. Repeats with the same faulting module point at that module (plugin, overlay or driver DLL).",
            f => f.At(0), f => f.At(3) is { } module ? $"faulting module {module}" : null),
        [("Application Hang", 1002)] = new(SystemEventArea.Applications, SystemEventWeight.Significant, true, "App stopped responding and was closed",
            "Windows marked the app as hung and it was closed. Open the matching slowdown in Improvements for the waits behind it.", f => f.At(0)),
        [(".NET Runtime", 1026)] = new(SystemEventArea.Applications, SystemEventWeight.Significant, false, ".NET app crashed",
            "A .NET app closed on an unhandled exception.", f => f.At(0) is { } text && NetRuntimeApplication.Match(text) is { Success: true } match ? match.Groups[1].Value : null),
        [("Windows Error Reporting", 1001)] = new(SystemEventArea.Applications, SystemEventWeight.Minor, false, "Problem report filed",
            "Windows Error Reporting recorded a problem report.", f => f.Named("EventName") ?? f.At(2)),
        [("Application Popup", 26)] = new(SystemEventArea.Applications, SystemEventWeight.Minor, false, "System error popup",
            "Windows showed an error popup to an app or the user."),
        // Services.
        [("Service Control Manager", 7031)] = new(SystemEventArea.Services, SystemEventWeight.Significant, false, "Service crashed and was restarted",
            "A Windows service terminated unexpectedly; Windows restarted it.", f => f.At(0)),
        [("Service Control Manager", 7034)] = new(SystemEventArea.Services, SystemEventWeight.Significant, false, "Service crashed",
            "A service terminated unexpectedly. Repeats point at that service or the software that installed it.", f => f.At(0)),
        [("Service Control Manager", 7000)] = new(SystemEventArea.Services, SystemEventWeight.Minor, false, "Service failed to start",
            "A service did not start. Matters only if its feature is broken.", f => f.At(0)),
        [("Service Control Manager", 7009)] = new(SystemEventArea.Services, SystemEventWeight.Minor, true, "Service start timed out",
            "A service took too long to start, which can slow startup.", f => f.At(1)),
        [("Service Control Manager", 7011)] = new(SystemEventArea.Services, SystemEventWeight.Minor, true, "Service did not respond in time",
            "A service did not answer the Service Control Manager in time; it may have been hung.", f => f.At(1)),
        [("Service Control Manager", 7022)] = new(SystemEventArea.Services, SystemEventWeight.Minor, false, "Service hung on starting",
            "A service never finished starting.", f => f.At(0)),
        [("Service Control Manager", 7023)] = new(SystemEventArea.Services, SystemEventWeight.Minor, false, "Service stopped with an error",
            "A service exited with an error code.", f => f.At(0)),
        [("Service Control Manager", 7024)] = new(SystemEventArea.Services, SystemEventWeight.Minor, false, "Service stopped with an error",
            "A service exited with a service-specific error.", f => f.At(0)),
        [("Service Control Manager", 7043)] = new(SystemEventArea.Services, SystemEventWeight.Minor, true, "Service delayed shutdown",
            "A service did not shut down in time, slowing shutdown.", f => f.At(0)),
        [("Service Control Manager", 7030)] = Noise(SystemEventArea.Services, "Interactive service notice",
            "A service is marked interactive, which Windows no longer supports. Harmless."),
        // Memory and resources.
        [("Microsoft-Windows-Resource-Exhaustion-Detector", 2004)] = new(SystemEventArea.Memory, SystemEventWeight.Critical, true, "Windows ran low on memory",
            "Committed memory nearly ran out; Windows named the largest consumers. Expect heavy paging and freezes. Close the top consumer or add page file/RAM.",
            null, f => f.Named("ProcessName1") is { } top ? $"largest: {top}" : null),
        // Network.
        [("Microsoft-Windows-DNS-Client", 1014)] = new(SystemEventArea.Network, SystemEventWeight.Minor, true, "DNS lookup timed out",
            "Name resolution did not answer in time. Apps waiting on a lookup can pause; repeats point at the DNS server or link.", null, f => f.At(0)),
        [("Tcpip", 4199)] = new(SystemEventArea.Network, SystemEventWeight.Significant, false, "IP address conflict",
            "Another device is using this PC's IP address. Fix the DHCP reservation or static address."),
        [("Microsoft-Windows-Dhcp-Client", 1001)] = new(SystemEventArea.Network, SystemEventWeight.Minor, false, "Could not get an IP address",
            "DHCP did not answer for an adapter."),
        [("Microsoft-Windows-Time-Service", 129)] = new(SystemEventArea.Network, SystemEventWeight.Minor, false, "Time sync source unreachable",
            "The clock could not reach its time server. Harmless short term."),
        [("Microsoft-Windows-Time-Service", 130)] = new(SystemEventArea.Network, SystemEventWeight.Minor, false, "Time sync source unreachable",
            "The clock could not reach its time server. Harmless short term."),
        [("Microsoft-Windows-Time-Service", 134)] = new(SystemEventArea.Network, SystemEventWeight.Minor, false, "Time server name not resolved",
            "The time server name could not be resolved. Harmless short term."),
        [("Microsoft-Windows-Time-Service", 159)] = new(SystemEventArea.Network, SystemEventWeight.Minor, false, "Time sync not available",
            "No usable time source responded. Harmless short term."),
        // Updates and maintenance.
        [("Microsoft-Windows-WindowsUpdateClient", 20)] = new(SystemEventArea.Updates, SystemEventWeight.Minor, false, "Update failed to install",
            "Windows Update will retry. Repeats for the same update may need a manual install.", null, f => f.At(1)),
        [("MsiInstaller", 11708)] = new(SystemEventArea.Updates, SystemEventWeight.Minor, false, "Installation failed",
            "A Windows Installer package failed.", null, f => f.At(0)),
        [("MsiInstaller", 11706)] = Noise(SystemEventArea.Updates, "Installer repair notice", "Windows Installer checked a product's components. Routine."),
        [("MsiInstaller", 11722)] = Noise(SystemEventArea.Updates, "Installer custom action notice", "An installer step returned an error it tolerates. Routine."),
        [("MsiInstaller", 1030)] = Noise(SystemEventArea.Updates, "Installer notice", "Windows Installer chatter. Routine."),
        [("VSS", 13)] = new(SystemEventArea.Updates, SystemEventWeight.Minor, false, "Shadow copy provider notice",
            "Volume Shadow Copy could not query a writer. Matters only if backups or restore points fail."),
        [("VSS", 8193)] = new(SystemEventArea.Updates, SystemEventWeight.Minor, false, "Shadow copy service error",
            "Volume Shadow Copy hit an error. Matters only if backups or restore points fail."),
        [("Microsoft-Windows-Search", 10024)] = Noise(SystemEventArea.Other, "Search filter restarted", "Windows Search restarted a document filter. Routine."),
        [("Microsoft-Windows-Search", 1015)] = Noise(SystemEventArea.Other, "Search protocol handler notice", "Windows Search could not load a protocol handler. Routine."),
        // Diagnostics-Performance: Windows' own responsiveness diagnosis.
        [("Microsoft-Windows-Diagnostics-Performance", 100)] = new(SystemEventArea.StartupShutdown, SystemEventWeight.Minor, false, "Startup was slower than usual",
            "Windows timed this startup and flagged it as slower than its baseline.", null, f => Milliseconds(f.Named("BootTime"), "total")),
        [("Microsoft-Windows-Diagnostics-Performance", 200)] = new(SystemEventArea.StartupShutdown, SystemEventWeight.Minor, false, "Shutdown was slower than usual",
            "Windows timed this shutdown and flagged it as slower than its baseline.", null, f => Milliseconds(f.Named("ShutdownTime"), "total")),
        [("Microsoft-Windows-Diagnostics-Performance", 500)] = new(SystemEventArea.Graphics, SystemEventWeight.Significant, true, "Desktop Window Manager under heavy contention",
            "Windows saw the desktop compositor starved for GPU memory or bandwidth; windows and animations stutter meanwhile. Close GPU-heavy apps.",
            f => f.Named("DisplayDeviceFriendlyName")),
    };

    public static SystemLogEvent? Classify(string log, string provider, int eventId, int level, DateTime time, long recordId, SystemEventFields fields)
    {
        var entry = Lookup(provider, eventId, fields);
        if (entry is null)
        {
            if (provider.Equals("Microsoft-Windows-Diagnostics-Performance", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            if (level is < 1 or > 3)
            {
                return null;
            }
            entry = new Entry(SystemEventArea.Other, SystemEventWeight.Minor, false, $"{provider} {(level == 3 ? "warning" : "error")} {eventId}",
                "Not in this app's catalog of health-relevant events. Look it up only if it repeats or lines up with a slowdown.");
        }
        else if (provider.Equals("Microsoft-Windows-Diagnostics-Performance", StringComparison.OrdinalIgnoreCase) && eventId is 100 or 200 &&
            !string.Equals(fields.Named(eventId == 100 ? "BootIsDegradation" : "ShutdownIsDegradation"), "true", StringComparison.OrdinalIgnoreCase))
        {
            // Every boot is timed; only flagged degradations are health entries (the timing itself feeds the boot history).
            return null;
        }
        else if (provider.Equals("Microsoft-Windows-Ntfs", StringComparison.OrdinalIgnoreCase) && eventId == 98 && level > 3)
        {
            return null;
        }

        return new SystemLogEvent(time, log, recordId, provider, eventId, level, entry.Area, entry.Weight, entry.Responsiveness, entry.Meaning, entry.Advice,
            Clean(entry.Subject?.Invoke(fields)), Clean(entry.Detail?.Invoke(fields)));
    }

    private static Entry? Lookup(string provider, int eventId, SystemEventFields fields)
    {
        if (Known.TryGetValue((provider, eventId), out var known))
        {
            return known;
        }
        if (NoiseProviders.TryGetValue(provider, out var noise))
        {
            return noise;
        }
        if (StorageMiniports.Contains(provider))
        {
            return eventId switch
            {
                129 => new(SystemEventArea.Storage, SystemEventWeight.Significant, true, "Storage controller reset a stuck request",
                    "A disk request took over 30 s and the controller was reset; everything waiting on that drive froze. Check drive firmware, cable/slot and power settings (APST/link power management).", _ => provider),
                11 => new(SystemEventArea.Storage, SystemEventWeight.Critical, true, "Storage controller error",
                    "The storage controller reported an error. Check cable/slot, drive firmware and the controller driver.", _ => provider),
                _ => new(SystemEventArea.Storage, SystemEventWeight.Minor, false, $"Storage driver notice {eventId}",
                    "The storage driver logged a warning. Matters if it repeats or lines up with slowdowns.", _ => provider),
            };
        }
        if (IntelEthernet.IsMatch(provider) || OtherEthernet.IsMatch(provider))
        {
            return eventId == 27 && IntelEthernet.IsMatch(provider)
                ? new(SystemEventArea.Network, SystemEventWeight.Significant, true, "Network link went down",
                    "The wired adapter lost its link. Network apps stall until it returns. Check the cable, switch port and adapter power saving (Energy Efficient Ethernet).", _ => provider)
                : new(SystemEventArea.Network, SystemEventWeight.Minor, false, $"Network adapter notice {eventId}",
                    "The network adapter driver logged a warning.", _ => provider);
        }
        if (provider.Equals("nvlddmkm", StringComparison.OrdinalIgnoreCase) || provider.Equals("Microsoft-Windows-DxgKrnl", StringComparison.OrdinalIgnoreCase))
        {
            return new(SystemEventArea.Graphics, SystemEventWeight.Significant, true, "Graphics driver error",
                "The graphics driver logged an error. Check driver version, GPU overclock and temperatures.");
        }
        if (provider.Equals("Microsoft-Windows-Diagnostics-Performance", StringComparison.OrdinalIgnoreCase))
        {
            return eventId switch
            {
                >= 101 and <= 110 => new(SystemEventArea.StartupShutdown, SystemEventWeight.Minor, false, "Slowed startup",
                    "Windows measured this component delaying startup.", f => f.Named("FriendlyName") ?? f.Named("Name"), f => Milliseconds(f.Named("DegradationTime"), "extra")),
                >= 201 and <= 210 => new(SystemEventArea.StartupShutdown, SystemEventWeight.Minor, false, "Slowed shutdown",
                    "Windows measured this component delaying shutdown.", f => f.Named("FriendlyName") ?? f.Named("Name"), f => Milliseconds(f.Named("DegradationTime"), "extra")),
                >= 300 and <= 399 => new(SystemEventArea.StartupShutdown, SystemEventWeight.Minor, false, "Slow sleep or resume",
                    "Windows measured standby or resume taking longer than usual.", f => f.Named("FriendlyName") ?? f.Named("Name")),
                >= 400 and <= 499 => new(SystemEventArea.Applications, SystemEventWeight.Significant, true, "Windows detected degraded responsiveness",
                    "Windows' own performance diagnostics saw the shell or an app become slow.", f => f.Named("FriendlyName") ?? f.Named("Name")),
                _ => null,
            };
        }
        return null;
    }

    private static Entry Noise(SystemEventArea area, string meaning, string advice) => new(area, SystemEventWeight.Noise, false, meaning, advice);

    private static string? DriverName(string? value) => value is null ? null : value.StartsWith(@"\Driver\", StringComparison.OrdinalIgnoreCase) ? value[8..] : value;

    private static string? Milliseconds(string? value, string label) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var milliseconds) ? $"{milliseconds / 1000.0:0.0} s {label}" : null;

    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        value = value.Trim();
        return value.Length > 80 ? value[..77] + "..." : value;
    }

    private sealed class ProviderIdComparer : IEqualityComparer<(string Provider, int Id)>
    {
        public bool Equals((string Provider, int Id) x, (string Provider, int Id) y) => x.Id == y.Id && string.Equals(x.Provider, y.Provider, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Provider, int Id) obj) => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Provider), obj.Id);
    }
}
