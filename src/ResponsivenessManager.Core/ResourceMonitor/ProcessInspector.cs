using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Recording;

namespace ResponsivenessManager.Core.ResourceMonitor;

public sealed record InspectorEntry(string Item, string Value, string Detail = "", ulong? HandleObject = null)
{
    public long? ThreadCreated { get; init; }
    public InspectorMemoryRegion? MemoryRegion { get; init; }
    public ulong? ModuleImageBytes { get; init; }
    public IReadOnlyList<string>? Fields { get; init; }

    public string Field(int index) => Fields is { } fields
        ? index >= 0 && index < fields.Count ? fields[index] : ""
        : index switch { 0 => Item, 1 => Value, 2 => Detail, _ => "" };
}
public sealed record InspectorMemoryRegion(ulong Address, ulong Length, uint State, uint Type, uint Protection);
public sealed record InspectorResult(IReadOnlyList<InspectorEntry> Rows, string Status)
{
    public bool IsCompleteMemoryMap { get; init; }
    public DateTime? MemoryMapTime { get; init; }
    public bool IsCompleteModuleList { get; init; }
    public bool IsCompleteHandleInventory { get; init; }
    public bool IsIdentityVerified { get; init; }
    public IReadOnlyList<MemoryTypeSummary> MemoryTypes { get; init; } = [];
}

/// <summary>On-demand, read-only inspection. The process handle pins the identity for the whole collection.</summary>
public static class ProcessInspector
{
    private const uint QueryLimited = 0x1000;
    private const uint QueryInformation = 0x0400;
    private const uint VmRead = 0x0010;
    private const uint TokenQuery = 0x0008;
    private static readonly SemaphoreSlim gpuInspectionGate = new(1, 1);

    public static InspectorResult Collect(ProcessIdentity identity, string section, ProcessRow? snapshot,
        ThreadInspector? threads, CancellationToken cancellationToken, IReadOnlyList<ProcessRow>? processes = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var process = OpenProcess(QueryLimited, false, (uint)identity.ProcessId);
        if (process.IsInvalid)
            return new([], $"Cannot open process (Windows error {Marshal.GetLastWin32Error()}); it may have exited or be protected.");
        if (!GetProcessTimes(process, out var created, out _, out _, out _) || created != identity.CreateTime)
            return new([], "Process exited or its PID was reused; details withheld.");
        if (snapshot is not null && (snapshot.ProcessId != identity.ProcessId || snapshot.CreateTime != identity.CreateTime))
            snapshot = null;

        try
        {
            var result = section switch
            {
                "Overview" => Overview(identity, process, snapshot),
                "Family" => Family(identity, snapshot, processes),
                "Threads" => threads?.Collect(identity, cancellationToken) ?? new([], "Thread sampler unavailable."),
                "Security" => Security(process, cancellationToken),
                "Environment" => EnvironmentDetails(identity, cancellationToken),
                "Services" => ServiceDetails(identity, cancellationToken),
                "Memory" => Memory(identity, cancellationToken),
                "Modules" => Modules(identity, cancellationToken),
                "Handles" => Handles(identity, cancellationToken),
                "GPU" => Gpu(snapshot),
                "Network" => Network(identity, snapshot, cancellationToken),
                "Windows" => Windows(identity, cancellationToken),
                _ => new InspectorResult([], "Unknown section.")
            };
            if (!GetProcessTimes(process, out var after, out var exited, out _, out _) ||
                after != identity.CreateTime || exited != 0)
                return new([], "Process exited while collecting; details withheld.");
            return result with { IsIdentityVerified = true };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or
            UnauthorizedAccessException or ArgumentException or IOException)
        {
            return new([], $"Details unavailable: {exception.Message}");
        }
    }

    private static InspectorResult Overview(ProcessIdentity identity, Microsoft.Win32.SafeHandles.SafeProcessHandle handle, ProcessRow? sample)
    {
        var rows = new List<InspectorEntry>
        {
            new("Name", identity.Name), new("PID", identity.ProcessId.ToString()),
            new("Started", DateTime.FromFileTime(identity.CreateTime).ToString("G")),
        };
        if (sample is not null && sample.ProcessId == identity.ProcessId && sample.CreateTime == identity.CreateTime)
        {
            rows.AddRange([
                new("CPU", $"{sample.CpuPercent:F2}%", "Share of all logical processors"),
                new("CPU time", TimeSpan.FromTicks(sample.CpuTime).ToString()),
                new("Threads", sample.ThreadCount.ToString()), new("Handles", sample.HandleCount.ToString()),
                new("Context switches/s", $"{sample.ContextSwitchesPerSecond:F0}"),
                new("Working set", ByteUnits.Size(sample.WorkingSetBytes)),
                new("Private working set", ByteUnits.Size(sample.PrivateWorkingSetBytes)),
                new("Private committed", ByteUnits.Size(sample.PrivateBytes)),
                new("Hard faults/s", $"{sample.HardFaultsPerSecond:F1}"),
                new("Disk read", Rate(sample.DiskReadRateMBps, "MB/s")),
                new("Disk write", Rate(sample.DiskWriteRateMBps, "MB/s")),
                new("Network receive", Rate(sample.NetworkReceiveRateMbps, "Mbps")),
                new("Network send", Rate(sample.NetworkSendRateMbps, "Mbps")),
                new("Parent PID", sample.ParentProcessId.ToString()),
            ]);
        }
        rows.Add(ProcessImagePath(handle));
        rows.Add(new("Command line", ProcessDetails.CommandLine(handle.DangerousGetHandle()) ?? "Unavailable"));
        if (GetProcessAffinityMask(handle, out var affinity, out _))
            rows.Add(new("Affinity mask", $"0x{affinity.ToUInt64():X}", "Allowed processors, not proof of actual placement"));
        else
            rows.Add(new("Affinity", "Unavailable", $"Windows error {Marshal.GetLastWin32Error()}"));
        return new(rows, sample is null || sample.ProcessId != identity.ProcessId || sample.CreateTime != identity.CreateTime
            ? "Live sample unavailable; static details shown." : "Live values use the existing monitor sample.");
    }

    private static string Rate(double? value, string unit) => value is { } number ? $"{number:F2} {unit}" : "Unavailable";

    private static InspectorResult Family(ProcessIdentity identity, ProcessRow? sample, IReadOnlyList<ProcessRow>? processes)
    {
        if (sample is null || processes is null || !processes.Any(row =>
                row.ProcessId == identity.ProcessId && row.CreateTime == identity.CreateTime))
            return new([], "Live process inventory unavailable; family details withheld.");

        var rows = new List<InspectorEntry>();
        var parent = processes.FirstOrDefault(row => row.ProcessId == sample.ParentProcessId &&
            row.ProcessId != identity.ProcessId && row.CreateTime > 0 && row.CreateTime <= identity.CreateTime);
        if (parent is not null) rows.Add(FamilyEntry("Parent", parent));
        foreach (var child in processes)
        {
            if (child.ProcessId != identity.ProcessId && child.ParentProcessId == identity.ProcessId &&
                child.CreateTime >= identity.CreateTime)
                rows.Add(FamilyEntry("Child", child));
        }
        return new(rows, "Live inventory only. Exited relatives and unavailable creation times are omitted.");
    }

    private static InspectorEntry FamilyEntry(string relationship, ProcessRow process)
    {
        var pid = process.ProcessId.ToString();
        var started = DateTime.FromFileTime(process.CreateTime).ToString("G");
        return new($"{relationship} {pid}", process.Name, $"Started {started}")
        {
            Fields = [relationship, pid, process.Name, started]
        };
    }

    private static InspectorResult EnvironmentDetails(ProcessIdentity identity, CancellationToken cancellationToken)
    {
        var result = ProcessProperties.CollectEnvironment(identity, cancellationToken);
        return new(result.Items.Select(item => new InspectorEntry(item.Name, item.Value)).ToArray(), result.Detail);
    }

    private static InspectorResult ServiceDetails(ProcessIdentity identity, CancellationToken cancellationToken)
    {
        var result = ProcessProperties.CollectHostedServices(identity, cancellationToken);
        return new(result.Items.Select(item => new InspectorEntry(item.Name, item.DisplayName, item.State)).ToArray(), result.Detail);
    }

    private static InspectorEntry ProcessImagePath(Microsoft.Win32.SafeHandles.SafeProcessHandle process)
    {
        for (var capacity = 512; capacity <= 32768; capacity *= 2)
        {
            var path = new StringBuilder(capacity);
            var length = capacity;
            if (QueryFullProcessImageName(process, 0, path, ref length)) return new("Image path", path.ToString());
            var error = Marshal.GetLastWin32Error();
            if (error != 122) return new("Image path", "Unavailable", $"Windows error {error}");
        }
        return new("Image path", "Unavailable", "Path exceeded 32,768 characters");
    }

    private static InspectorResult Security(Microsoft.Win32.SafeHandles.SafeProcessHandle process, CancellationToken cancellationToken)
    {
        if (!OpenProcessToken(process, TokenQuery, out var token))
            return new([], $"Token unavailable (Windows error {Marshal.GetLastWin32Error()}).");
        using (token)
        {
            var rows = new List<InspectorEntry>();
            using var identity = new WindowsIdentity(token.DangerousGetHandle());
            rows.Add(new("Account", identity.Name));
            rows.Add(new("User SID", identity.User?.Value ?? "Unavailable"));
            rows.Add(new("Authentication", identity.AuthenticationType ?? "Unavailable"));
            var elevation = TokenBuffer(token, 20);
            if (elevation is not null && elevation.Length >= 4)
                rows.Add(new("Elevated", BitConverter.ToInt32(elevation) != 0 ? "Yes" : "No"));
            else rows.Add(new("Elevation", "Unavailable"));

            var (integrity, integritySid) = TokenIntegrity(token);
            rows.Add(new("Integrity", integrity, integritySid));

            foreach (var group in identity.Groups ?? [])
            {
                cancellationToken.ThrowIfCancellationRequested();
                string label;
                try { label = group.Translate(typeof(NTAccount)).Value; }
                catch (IdentityNotMappedException) { label = group.Value; }
                rows.Add(new("Group", label, group.Value));
            }
            rows.AddRange(TokenPrivileges(token, cancellationToken));
            return new(rows, "Token metadata only; no credentials or token contents are exposed.");
        }
    }

    private static (string Level, string Sid) TokenIntegrity(Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token)
    {
        _ = GetTokenInformation(token, 25, 0, 0, out var needed);
        if (needed == 0) return ("Unavailable", "");
        var buffer = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!GetTokenInformation(token, 25, buffer, needed, out _)) return ("Unavailable", "");
            var sid = Marshal.ReadIntPtr(buffer);
            if (sid == 0) return ("Unavailable", "");
            var text = new SecurityIdentifier(sid).Value;
            var rid = uint.TryParse(text[(text.LastIndexOf('-') + 1)..], out var value) ? value : 0;
            return (rid switch { >= 0x4000 => "System", >= 0x3000 => "High", >= 0x2000 => "Medium",
                >= 0x1000 => "Low", _ => "Untrusted" }, text);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static byte[]? TokenBuffer(Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token, int kind)
    {
        _ = GetTokenInformation(token, kind, 0, 0, out var needed);
        if (needed == 0 || needed > 1024 * 1024) return null;
        var buffer = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!GetTokenInformation(token, kind, buffer, needed, out _)) return null;
            var bytes = new byte[needed];
            Marshal.Copy(buffer, bytes, 0, bytes.Length);
            return bytes;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static IEnumerable<InspectorEntry> TokenPrivileges(Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token, CancellationToken cancellationToken)
    {
        var bytes = TokenBuffer(token, 3);
        if (bytes is null || bytes.Length < 4)
            return [new("Privileges", "Unavailable")];
        var count = BitConverter.ToUInt32(bytes);
        var rows = new List<InspectorEntry>();
        for (var index = 0; index < count && 4L + (index + 1L) * 12 <= bytes.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var offset = 4 + (int)index * 12;
            var luid = new Luid { Low = BitConverter.ToUInt32(bytes, offset), High = BitConverter.ToInt32(bytes, offset + 4) };
            var attributes = BitConverter.ToUInt32(bytes, offset + 8);
            var length = 256;
            var name = new StringBuilder(length);
            rows.Add(new("Privilege", LookupPrivilegeName(null, ref luid, name, ref length) ? name.ToString() : $"{luid.High:X8}:{luid.Low:X8}",
                (attributes & 2) != 0 ? "Enabled" : "Disabled"));
        }
        return rows;
    }

    private static InspectorResult Memory(ProcessIdentity identity, CancellationToken cancellationToken)
    {
        var capturedAt = DateTime.Now;
        using var process = OpenProcess(QueryInformation | VmRead, false, (uint)identity.ProcessId);
        if (process.IsInvalid) return new([], $"Memory map unavailable (Windows error {Marshal.GetLastWin32Error()}).");
        if (!GetProcessTimes(process, out var created, out _, out _, out _) || created != identity.CreateTime)
            return new([], "Process identity changed; details withheld.");
        var regions = new List<ProcessMemoryMap.Region>();
        ulong address = 0;
        var size = (nuint)Marshal.SizeOf<MemoryBasicInformation>();
        const int limit = 100_000;
        var partial = new List<string>();
        while (regions.Count < limit)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (VirtualQueryEx(process, unchecked((nint)address), out var region, size) == 0)
            {
                var error = Marshal.GetLastWin32Error();
                if (error != 87) partial.Add($"Memory map incomplete (Windows error {error})");
                break;
            }
            var start = (ulong)region.BaseAddress;
            var length = (ulong)region.RegionSize;
            if (length == 0 || start + length <= address)
            {
                partial.Add("Memory map ended unexpectedly");
                break;
            }
            if (region.State != 0x10000)
                regions.Add(new(start, length, (ulong)region.AllocationBase, region.State, region.Type, region.Protect));
            address = start + length;
        }
        if (regions.Count >= limit) partial.Add("Memory map limited to 100,000 regions");
        var (usage, types, unclassified) = ProcessMemoryMap.Classify(process.DangerousGetHandle(), identity.ProcessId, regions, cancellationToken);
        var rows = new List<InspectorEntry>(regions.Count);
        for (var index = 0; index < regions.Count; index++)
        {
            var (start, length, _, regionState, regionType, protection) = regions[index];
            var state = regionState == 0x1000 ? "Committed" : regionState == 0x2000 ? "Reserved" : $"0x{regionState:X}";
            var use = usage[index];
            var workingSet = regionState == 0x1000 ? ByteUnits.Size(use.WorkingSet) : "";
            var privateSet = regionState == 0x1000 ? ByteUnits.Size(use.PrivateWorkingSet) : "";
            rows.Add(new InspectorEntry($"0x{start:X}", ByteUnits.Size((long)length), $"{state} {use.Kind} protection 0x{protection:X}")
            {
                MemoryRegion = new(start, length, regionState, regionType, protection),
                Fields = [$"0x{start:X}", ByteUnits.Size((long)length), state, use.Kind, $"0x{protection:X}", "", "", "",
                    workingSet, privateSet, use.Details]
            });
        }
        partial.AddRange(unclassified);
        var status = "Snapshot; select a region for its mapped file and page sample.";
        if (partial.Count > 0) status += " Partial: " + string.Join("; ", partial) + ".";
        return new(rows, status) { IsCompleteMemoryMap = !partial.Any(item => item.StartsWith("Memory map", StringComparison.Ordinal)),
            MemoryMapTime = capturedAt, MemoryTypes = types };
    }

    private static InspectorResult Modules(ProcessIdentity identity, CancellationToken cancellationToken)
    {
        using var process = OpenProcess(QueryInformation | VmRead, false, (uint)identity.ProcessId);
        if (process.IsInvalid) return new([], $"Modules unavailable (Windows error {Marshal.GetLastWin32Error()}).");
        if (!GetProcessTimes(process, out var created, out _, out _, out _) || created != identity.CreateTime)
            return new([], "Process identity changed; details withheld.");
        var rows = new List<InspectorEntry>();
        var partial = new List<string>();
        AddModules(process, rows, partial, cancellationToken);
        var status = "Loaded modules are a point-in-time snapshot.";
        if (partial.Count > 0) status += " Partial: " + string.Join("; ", partial) + ".";
        return new(rows, status) { IsCompleteModuleList = partial.Count == 0 };
    }

    public static InspectorResult InspectMemoryRegion(ProcessIdentity identity, InspectorMemoryRegion selected, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var process = OpenProcess(QueryInformation | VmRead, false, (uint)identity.ProcessId);
        if (process.IsInvalid) return new([], $"Cannot inspect region (Windows error {Marshal.GetLastWin32Error()}).");
        if (!GetProcessTimes(process, out var created, out var exited, out _, out _) || created != identity.CreateTime || exited != 0)
            return new([], "Process exited or its PID was reused; details withheld.");
        if (VirtualQueryEx(process, unchecked((nint)selected.Address), out var region, (nuint)Marshal.SizeOf<MemoryBasicInformation>()) == 0 ||
            (ulong)region.BaseAddress != selected.Address || (ulong)region.RegionSize != selected.Length ||
            region.State != selected.State || region.Type != selected.Type || region.Protect != selected.Protection)
            return new([], "Region changed since the memory snapshot; refresh and select it again.");

        var rows = new List<InspectorEntry>();
        if (selected.Type is 0x40000 or 0x1000000)
        {
            var path = new StringBuilder(32768);
            var length = GetMappedFileName(process, unchecked((nint)selected.Address), path, path.Capacity);
            rows.Add(new("Mapped file", length > 0 && length < path.Capacity ? path.ToString() : "Unavailable",
                length == 0 ? $"Windows error {Marshal.GetLastWin32Error()}" : "Device path; may not be a DOS path."));
        }
        else rows.Add(new("Mapped file", "Not mapped"));

        if (selected.State == 0x1000)
        {
            var pageSize = (ulong)Environment.SystemPageSize;
            var pageCount = (selected.Length + pageSize - 1) / pageSize;
            var count = (int)Math.Min(pageCount, 1024);
            var pages = new WorkingSetEntry[count];
            for (var index = 0; index < count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var page = count == 1 ? 0UL : (ulong)index * (pageCount - 1) / (ulong)(count - 1);
                pages[index].Address = unchecked((nint)(selected.Address + page * pageSize));
            }
            if (count > 0 && QueryWorkingSetEx(process, pages, (uint)(count * Marshal.SizeOf<WorkingSetEntry>())))
            {
                var resident = pages.Count(page => (page.Attributes.ToUInt64() & 1) != 0);
                var shared = pages.Count(page => (page.Attributes.ToUInt64() & 0x8001) == 0x8001);
                rows.Add(new("Resident sampled pages", resident.ToString()));
                rows.Add(new("Shared resident sampled pages", shared.ToString()));
                rows.Add(new("Pages sampled", count.ToString()));
                rows.Add(new("Pages in region", pageCount.ToString()));
            }
            else rows.Add(new("Working set sample", "Unavailable", $"Windows error {Marshal.GetLastWin32Error()}"));
        }
        else rows.Add(new("Working set sample", "Not committed"));
        cancellationToken.ThrowIfCancellationRequested();
        if (!GetProcessTimes(process, out var after, out exited, out _, out _) || after != identity.CreateTime || exited != 0 ||
            VirtualQueryEx(process, unchecked((nint)selected.Address), out region, (nuint)Marshal.SizeOf<MemoryBasicInformation>()) == 0 ||
            (ulong)region.BaseAddress != selected.Address || (ulong)region.RegionSize != selected.Length ||
            region.State != selected.State || region.Type != selected.Type || region.Protect != selected.Protection)
            return new([], "Process or region changed during inspection; details withheld.");
        return new(rows, "Evenly spaced page sample, not a byte total. The region may be replaced between checks; no process memory is read.");
    }

    private static void AddModules(Microsoft.Win32.SafeHandles.SafeProcessHandle process, List<InspectorEntry> rows,
        List<string> partial, CancellationToken cancellationToken)
    {
        var modules = new nint[1024];
        uint needed;
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!EnumProcessModulesEx(process, modules, (uint)(modules.Length * IntPtr.Size), out needed, 3))
            {
                partial.Add($"Modules unavailable (Windows error {Marshal.GetLastWin32Error()})");
                return;
            }
            if (needed <= modules.Length * IntPtr.Size) break;
            if (attempt >= 3 || needed > 32768 * IntPtr.Size)
            {
                partial.Add("Module inventory changed repeatedly or exceeded 32,768 entries");
                break;
            }
            modules = new nint[(needed + (uint)IntPtr.Size - 1) / (uint)IntPtr.Size];
        }

        var failed = 0;
        for (var index = 0; index < Math.Min(modules.Length, needed / IntPtr.Size); index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var capacity = 512;
            string? fullPath = null;
            while (capacity <= 32768)
            {
                var path = new StringBuilder(capacity);
                var length = GetModuleFileNameEx(process, modules[index], path, path.Capacity);
                if (length == 0) break;
                if (length < capacity) { fullPath = path.ToString(); break; }
                capacity *= 2;
            }
            if (fullPath is null) { failed++; continue; }
            var size = GetModuleInformation(process, modules[index], out var information, (uint)Marshal.SizeOf<ModuleInformation>())
                ? (uint?)information.SizeOfImage : null;
            rows.Add(new InspectorEntry("Module", Path.GetFileName(fullPath), fullPath)
                { Fields = [Path.GetFileName(fullPath), fullPath, $"0x{modules[index].ToInt64():X}", "", size is { } bytes ? ByteUnits.Size(bytes) : "Unavailable"],
                    ModuleImageBytes = size });
        }
        if (failed > 0) partial.Add($"{failed} module paths unavailable");
    }

    private static InspectorResult Handles(ProcessIdentity identity, CancellationToken cancellationToken)
    {
        using var collector = new HandleCollector();
        var inventory = collector.CollectInventory(identity.ProcessId, cancellationToken);
        return new(inventory.Select(row => new InspectorEntry($"0x{row.Handle:X}", row.Type,
            $"Access 0x{row.Access:X8}", row.ObjectAddress)
            { Fields = [$"0x{row.Handle:X}", row.Type, $"0x{row.Access:X8}", "", ""] }).ToArray(),
            "All reported handle types. Handle names resolve automatically.") { IsCompleteHandleInventory = true };
    }

    public static InspectorResult ResolveHandleNames(ProcessIdentity identity, IReadOnlyList<InspectorEntry> page,
        CancellationToken cancellationToken)
    {
        using var process = OpenProcess(QueryLimited | 0x0040, false, (uint)identity.ProcessId);
        if (process.IsInvalid)
            return new([], $"Cannot duplicate handles (Windows error {Marshal.GetLastWin32Error()}).");
        if (!GetProcessTimes(process, out var created, out _, out _, out _) || created != identity.CreateTime)
            return new([], "Process exited or its PID was reused; details withheld.");
        var requested = new Dictionary<ulong, ulong>();
        foreach (var row in page)
            if (row.HandleObject is { } address && row.Item.StartsWith("0x", StringComparison.Ordinal) &&
                ulong.TryParse(row.Item.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out var handle))
                requested[handle] = address;
        using var collector = new HandleCollector();
        var names = collector.ResolveInventoryNames(process.DangerousGetHandle(), identity.ProcessId, requested, cancellationToken);
        if (!GetProcessTimes(process, out var after, out var exited, out _, out _) || after != identity.CreateTime || exited != 0)
            return new([], "Process exited while collecting; details withheld.");
        var rows = page.Select(row =>
        {
            if (row.HandleObject is null || !row.Item.StartsWith("0x", StringComparison.Ordinal) || !ulong.TryParse(row.Item.AsSpan(2),
                    System.Globalization.NumberStyles.HexNumber, null, out var handle) || !names.TryGetValue(handle, out var name))
                return row;
            return row with
            {
                Detail = name,
                Fields = [row.Field(0), row.Field(1), row.Field(2), name, row.Field(4)]
            };
        }).ToArray();
        return new(rows, "Names are point-in-time results. Queries are bounded; closed, changed, or blocked handles may be unavailable.");
    }

    private static InspectorResult Gpu(ProcessRow? sample)
    {
        if (sample is null) return new([], "GPU sample unavailable.");
        var engine = sample.GpuEngine ?? "Unavailable";
        var separator = engine.LastIndexOf(": ", StringComparison.Ordinal);
        var adapter = separator >= 0 ? engine[..separator] : "";
        if (separator >= 0) engine = engine[(separator + 2)..];
        var rows = new List<InspectorEntry>
        {
            new("Busiest engine", sample.GpuAvailable == true ? $"{sample.GpuPercent:F1}%" : "Unavailable",
                sample.GpuEngine ?? "Engine not reported")
                { Fields = ["Busiest engine", sample.GpuAvailable == true ? $"{sample.GpuPercent:F1}%" : "Unavailable",
                    engine, adapter, sample.GpuAdapterLuid is { } luid ? $"0x{luid:X}" : ""] },
            new("Dedicated memory", sample.GpuMemoryAvailable == true ? ByteUnits.Size(sample.GpuDedicatedBytes) : "Unavailable")
        };
        rows.AddRange(sample.GpuMemoryAllocations.Select(a => new InspectorEntry(a.AdapterName,
            a.DedicatedBytes is { } bytes ? ByteUnits.Size(bytes) : "Unavailable",
            a.AdapterLuid is { } luid ? $"0x{luid:X}" : "")
            { Fields = ["Dedicated memory", a.DedicatedBytes is { } size ? ByteUnits.Size(size) : "Unavailable",
                "", a.AdapterName, a.AdapterLuid is { } id ? $"0x{id:X}" : ""] }));
        return new(rows, "Process busiest engine is not total GPU usage. Dedicated allocations are not physical residency.");
    }

    public static async Task MonitorGpuEnginesAsync(ProcessIdentity identity, Action<InspectorResult> publish,
        CancellationToken cancellationToken)
    {
        await gpuInspectionGate.WaitAsync(cancellationToken);
        try
        {
            await Task.Run(async () =>
            {
                using var process = OpenProcess(QueryLimited, false, (uint)identity.ProcessId);
                if (process.IsInvalid)
                {
                    publish(new([], $"Cannot open process (Windows error {Marshal.GetLastWin32Error()})."));
                    return;
                }
                if (!GetProcessTimes(process, out var created, out var exited, out _, out _) || created != identity.CreateTime || exited != 0)
                {
                    publish(new([], "Process exited or its PID was reused; GPU engine details withheld."));
                    return;
                }
                using var counters = new GpuProcessCounters(enginesOnly: true);
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var engines = counters.ReadProcessEngines(identity.ProcessId);
                    if (!GetProcessTimes(process, out var after, out exited, out _, out _) || after != identity.CreateTime || exited != 0)
                    {
                        publish(new([], "Process exited while sampling GPU engines; details withheld."));
                        return;
                    }
                    var rows = engines.Select(engine => new InspectorEntry($"GPU engine: {GpuEngineLabel(engine.Engine)}",
                        engine.Percent is { } percent ? $"{percent:F1}%" : "Unavailable", engine.Engine)
                    {
                        Fields = ["Process engine", engine.Percent is { } measured ? $"{measured:F1}%" : "Unavailable",
                            GpuEngineLabel(engine.Engine), engine.AdapterName,
                            engine.AdapterLuid is { } id ? $"0x{id:X}" : "Unavailable"]
                    }).ToArray();
                    publish(new(rows, rows.Length == 0
                        ? "No process engine instances reported; idle or unavailable."
                        : "Process engines update every 3 seconds; PDH attributes by PID and may lag."));
                    await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
                }
            }, cancellationToken);
        }
        finally { gpuInspectionGate.Release(); }
    }

    public static async Task<InspectorResult> InspectGpuEnginesAsync(ProcessIdentity identity, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!gpuInspectionGate.Wait(0)) return new([], "Another GPU engine inspection is still finishing.");
        var work = Task.Run(async () =>
        {
            try
            {
                using var process = OpenProcess(QueryLimited, false, (uint)identity.ProcessId);
                if (process.IsInvalid) return new InspectorResult([], $"Cannot open process (Windows error {Marshal.GetLastWin32Error()}).");
                if (!GetProcessTimes(process, out var created, out var exited, out _, out _) || created != identity.CreateTime || exited != 0)
                    return new InspectorResult([], "Process exited or its PID was reused; details withheld.");
                using var counters = new GpuProcessCounters();
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
                var engines = counters.ReadProcessEngines(identity.ProcessId);
                if (!GetProcessTimes(process, out var after, out exited, out _, out _) || after != identity.CreateTime || exited != 0)
                    return new InspectorResult([], "Process exited while sampling GPU engines; details withheld.");
                var rows = engines.Select(engine => new InspectorEntry(GpuEngineLabel(engine.Engine),
                    engine.Percent is { } percent ? $"{percent:F1}%" : "Unavailable",
                    $"{engine.AdapterName}; " + (engine.AdapterLuid is { } luid ? $"LUID 0x{luid:X}" : "adapter LUID unavailable") +
                    $"; counter {engine.Engine}")
                    { Fields = [GpuProcessCounters.EngineType(engine.Engine) ?? "Unavailable",
                        GpuEngineIndex(engine.Engine)?.ToString() ?? "Unavailable",
                        GpuProcessCounters.PhysicalIndex(engine.Engine)?.ToString() ?? "Unavailable",
                        engine.Percent is { } measured ? $"{measured:F1}%" : "Unavailable",
                        engine.AdapterName, engine.AdapterLuid is { } id ? $"0x{id:X}" : "Unavailable"] }).ToArray();
                return new InspectorResult(rows, rows.Length == 0
                    ? "No GPU engine instances reported for this process during the sample; idle or unavailable."
                    : "One-second WDDM counter sample per reported engine; not total GPU utilization. PDH attributes by PID and may lag.");
            }

            finally { gpuInspectionGate.Release(); }
        });
        try { return await work.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken); }
        catch (TimeoutException)
        {
            ObserveGpuFailure(work);
            return new([], "GPU sampling exceeded five seconds; another inspection cannot start until it finishes.");
        }
        catch (OperationCanceledException)
        {
            ObserveGpuFailure(work);
            throw;
        }
    }

    private static void ObserveGpuFailure(Task work) => _ = work.ContinueWith(
        task => Trace.WriteLine($"GPU inspection finished with an error after its caller stopped waiting: {task.Exception}"),
        CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

    internal static string GpuEngineLabel(string engine)
    {
        var type = GpuProcessCounters.EngineType(engine) ?? engine;
        var physical = GpuProcessCounters.PhysicalIndex(engine);
        var number = GpuEngineIndex(engine);
        return $"{type}" + (number is { } index ? $" · engine {index}" : "") +
            (physical is { } known ? $" (physical {known})" : "");
    }

    private static int? GpuEngineIndex(string engine)
    {
        var index = engine.IndexOf("eng_", StringComparison.Ordinal);
        if (index < 0) return null;
        var value = engine.AsSpan(index + 4);
        var end = value.IndexOf('_');
        return int.TryParse(end < 0 ? value : value[..end], out var parsed) && parsed >= 0 ? parsed : null;
    }

    private static InspectorResult Network(ProcessIdentity identity, ProcessRow? sample, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var collector = new NetworkTableCollector();
        var (connections, listening) = collector.CollectForProcess(identity.ProcessId);
        var rows = new List<InspectorEntry>();
        if (sample is not null)
            rows.Add(new InspectorEntry("Process total", "", "")
                { Fields = ["Process total", "", "", "", "", "", "", "", Rate(sample.NetworkReceiveRateMbps, "Mbps"), Rate(sample.NetworkSendRateMbps, "Mbps")] });
        rows.AddRange(connections.Where(c => c.ProcessId == identity.ProcessId).Select(c =>
            new InspectorEntry("TCP", $"{c.LocalAddress}:{c.LocalPort} → {c.RemoteAddress}:{c.RemotePort}",
                c.State) { Fields = ["TCP", c.LocalAddress, c.LocalPort.ToString(), c.RemoteAddress, c.RemotePort.ToString(),
                    c.State, c.LatencyMs is { } ms ? $"{ms:F1} ms" : "Unavailable",
                    c.PacketLossPercent is { } loss ? $"{loss:F1}%" : "Unavailable"] }));
        rows.AddRange(listening.Where(p => p.ProcessId == identity.ProcessId).Select(p =>
            new InspectorEntry(p.Protocol, $"{p.Address}:{p.Port}", "Listening / bound")
                { Fields = [p.Protocol, p.Address, p.Port.ToString(), "", "", ListeningState(p.Protocol)] }));
        var status = "TCP connections and bound TCP/UDP ports; per-connection throughput is not inferred.";
        if (collector.LastReadErrors.Count > 0)
            status += " " + string.Join(" ", collector.LastReadErrors);
        return new(rows, status);
    }

    internal static string ListeningState(string protocol) => protocol is "TCP" or "TCPv6" ? "Listening" : "Bound";

    private static InspectorResult Windows(ProcessIdentity identity, CancellationToken cancellationToken)
    {
        var rows = new List<InspectorEntry>();
        var enumerated = EnumWindows((window, _) =>
        {
            if (cancellationToken.IsCancellationRequested) return false;
            var thread = GetWindowThreadProcessId(window, out var owner);
            if (owner != identity.ProcessId) return true;
            var title = new StringBuilder(1024);
            var className = new StringBuilder(256);
            _ = GetWindowText(window, title, title.Capacity);
            _ = GetClassName(window, className, className.Capacity);
            rows.Add(new InspectorEntry(title.Length == 0 ? "(untitled)" : title.ToString(), $"0x{window.ToInt64():X}",
                "") { Fields = [title.Length == 0 ? "(untitled)" : title.ToString(), $"0x{window.ToInt64():X}",
                    thread.ToString(), IsWindowVisible(window) ? "Visible" : "Hidden", className.ToString()] });
            return true;
        }, 0);
        cancellationToken.ThrowIfCancellationRequested();
        if (!enumerated) throw new Win32Exception(Marshal.GetLastWin32Error(), "Window enumeration failed.");
        return new(rows, "Top-level windows on the current desktop; other sessions/desktops are not enumerated.");
    }

    [StructLayout(LayoutKind.Sequential)] private struct ModuleInformation { public nint Base; public uint SizeOfImage; public nint EntryPoint; }
    [StructLayout(LayoutKind.Sequential)] private struct Luid { public uint Low; public int High; }
    [StructLayout(LayoutKind.Sequential)] private struct MemoryBasicInformation
    {
        public nint BaseAddress, AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public nuint RegionSize;
        public uint State, Protect, Type;
    }
    private delegate bool EnumWindowsCallback(nint hwnd, nint parameter);
    [StructLayout(LayoutKind.Sequential)] private struct WorkingSetEntry { public nint Address; public UIntPtr Attributes; }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern Microsoft.Win32.SafeHandles.SafeProcessHandle OpenProcess(uint access, bool inherit, uint id);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessTimes(Microsoft.Win32.SafeHandles.SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessAffinityMask(Microsoft.Win32.SafeHandles.SafeProcessHandle process, out UIntPtr affinity, out UIntPtr system);
    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool QueryFullProcessImageName(Microsoft.Win32.SafeHandles.SafeProcessHandle process, uint flags, StringBuilder path, ref int length);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nuint VirtualQueryEx(Microsoft.Win32.SafeHandles.SafeProcessHandle process, nint address, out MemoryBasicInformation info, nuint length);
    [DllImport("psapi.dll", SetLastError = true)] private static extern bool EnumProcessModulesEx(Microsoft.Win32.SafeHandles.SafeProcessHandle process, [Out] nint[] modules, uint size, out uint needed, uint filter);
    [DllImport("psapi.dll", EntryPoint = "GetModuleFileNameExW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint GetModuleFileNameEx(Microsoft.Win32.SafeHandles.SafeProcessHandle process, nint module, StringBuilder path, int size);
    [DllImport("psapi.dll", SetLastError = true)] private static extern bool GetModuleInformation(Microsoft.Win32.SafeHandles.SafeProcessHandle process, nint module, out ModuleInformation information, uint size);
    [DllImport("psapi.dll", EntryPoint = "GetMappedFileNameW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint GetMappedFileName(Microsoft.Win32.SafeHandles.SafeProcessHandle process, nint address, StringBuilder path, int size);
    [DllImport("psapi.dll", SetLastError = true)] private static extern bool QueryWorkingSetEx(Microsoft.Win32.SafeHandles.SafeProcessHandle process, [In, Out] WorkingSetEntry[] pages, uint size);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(Microsoft.Win32.SafeHandles.SafeProcessHandle process, uint access, out Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool GetTokenInformation(Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token, int type, nint buffer, uint size, out uint needed);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool LookupPrivilegeName(string? system, ref Luid luid, StringBuilder name, ref int length);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool EnumWindows(EnumWindowsCallback callback, nint parameter);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out int processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint window, StringBuilder text, int length);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint window, StringBuilder text, int length);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
}

public sealed class ThreadInspector
{
    private readonly Dictionary<int, (DateTime Start, TimeSpan Cpu)> previous = [];
    private long timestamp;

    public InspectorResult Collect(ProcessIdentity identity, CancellationToken cancellationToken)
    {
        using var process = Process.GetProcessById(identity.ProcessId);
        var now = Stopwatch.GetTimestamp();
        var elapsed = timestamp == 0 ? 0 : Stopwatch.GetElapsedTime(timestamp, now).TotalSeconds;
        var next = new Dictionary<int, (DateTime, TimeSpan)>();
        var rows = new List<InspectorEntry>();
        foreach (ProcessThread thread in process.Threads)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using (thread)
            {
                try
                {
                    var start = thread.StartTime;
                    var cpu = thread.TotalProcessorTime;
                    var percent = elapsed > 0 && previous.TryGetValue(thread.Id, out var old) && old.Start == start
                        ? $"{Math.Max(0, (cpu - old.Cpu).TotalSeconds / elapsed * 100):F1}%" : "Warming up";
                    next[thread.Id] = (start, cpu);
                    var state = thread.ThreadState.ToString();
                    var wait = thread.ThreadState == System.Diagnostics.ThreadState.Wait ? thread.WaitReason.ToString() : "";
                    var (qos, address, error) = ThreadDetails(identity.ProcessId, thread.Id, start.ToFileTime());
                    rows.Add(new InspectorEntry(thread.Id.ToString(), percent,
                        $"{state} {wait}; priority {thread.CurrentPriority}; CPU {cpu}; start {address}")
                    {
                        ThreadCreated = start.ToFileTime(),
                        Fields = [thread.Id.ToString(), percent, state, wait, thread.CurrentPriority.ToString(),
                            thread.BasePriority.ToString(), qos, cpu.ToString(), address, error]
                    });
                }
                catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or NotSupportedException)
                {
                    rows.Add(new InspectorEntry(thread.Id.ToString(), "Unavailable", exception.Message)
                        { Fields = [thread.Id.ToString(), "Unavailable", "", "", "", "", "Unavailable", "", "", exception.Message] });
                }
            }
        }
        previous.Clear();
        foreach (var pair in next) previous.Add(pair.Key, pair.Value);
        timestamp = now;
        return new(rows, "CPU: one logical processor. QoS: requested policy. Start: Win32 entry point; wrappers may be shared.");
    }

    private static (string Qos, string Address, string Error) ThreadDetails(int processId, int threadId, long creationTime)
    {
        using var handle = OpenThread(0x0040, false, (uint)threadId);
        if (handle.IsInvalid)
            return ("Unavailable", "", $"Cannot open thread (Windows error {Marshal.GetLastWin32Error()}).");
        if (GetProcessIdOfThread(handle) != processId ||
            !GetThreadTimes(handle, out var created, out var exited, out _, out _) ||
            created != creationTime || exited != 0)
            return ("Unavailable", "", "Thread exited or its identity changed.");

        var state = new ThreadPowerState { Version = 1 };
        var qos = NtQueryInformationThread(handle, 49, ref state, (uint)Marshal.SizeOf<ThreadPowerState>(), out _) < 0
            ? "Unavailable" : (state.ControlMask & 1) == 0 ? "System managed" :
                (state.StateMask & 1) != 0 ? "Eco requested" : "Throttling disabled";
        var status = NtQueryInformationThread(handle, 9, out nint address, (uint)IntPtr.Size, out _);
        if (!GetThreadTimes(handle, out created, out exited, out _, out _) || created != creationTime || exited != 0)
            return ("Unavailable", "", "Thread exited or its identity changed.");
        return status < 0 ? (qos, "", $"Thread start address unavailable (NTSTATUS 0x{status:X8}).") :
            address == 0 ? (qos, "", "Thread start address unavailable.") :
            (qos, $"0x{unchecked((ulong)address.ToInt64()):X}", "");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ThreadPowerState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeWaitHandle OpenThread(uint access, bool inherit, uint id);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int GetProcessIdOfThread(Microsoft.Win32.SafeHandles.SafeWaitHandle thread);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetThreadTimes(Microsoft.Win32.SafeHandles.SafeWaitHandle thread, out long creation, out long exit,
        out long kernel, out long user);
    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationThread(Microsoft.Win32.SafeHandles.SafeWaitHandle thread, int infoClass,
        ref ThreadPowerState state, uint length, out uint returnLength);
    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationThread(Microsoft.Win32.SafeHandles.SafeWaitHandle thread, int infoClass,
        out nint address, uint length, out uint returnLength);
}
