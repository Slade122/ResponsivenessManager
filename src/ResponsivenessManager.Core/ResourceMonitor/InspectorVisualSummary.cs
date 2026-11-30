namespace ResponsivenessManager.Core.ResourceMonitor;

public sealed record InspectorVisualMetric(string Label, string Value, string Detail, double? Fraction = null);

public static class InspectorVisualSummary
{
    public static IReadOnlyList<InspectorVisualMetric> Create(string section, InspectorResult result,
        InspectorSample? sample, IReadOnlyList<InspectorSample>? history = null)
    {
        var rows = result.Rows;
        InspectorVisualMetric Count(string label, int count, string detail) => new(label, rows.Count == 0 ? "—" : count.ToString("N0"), detail);
        static string Value(InspectorEntry? row) => row?.Value is { Length: > 0 } value ? value : "Unavailable";
        static double? Fraction(int part, int total) => total > 0 ? (double)part / total : null;
        var live = rows.Count > 0 ? sample?.Row : null;
        switch (section)
        {
            case "Overview":
                return
                [
                    new("CPU", live is null ? "Unavailable" : $"{live.CpuPercent:F1}%", "Share of all logical processors",
                        live?.CpuPercent is >= 0 and <= 100 ? live.CpuPercent / 100 : null),
                    new("Working set", live is null ? "Unavailable" : ByteUnits.Size(live.WorkingSetBytes), "Resident memory"),
                    new("Private commit", live is null ? "Unavailable" : ByteUnits.Size(live.PrivateBytes), "Private committed memory"),
                    new("Threads / handles", live is null ? "Unavailable" : $"{live.ThreadCount:N0} / {live.HandleCount:N0}", "Latest monitor sample")
                ];
            case "Family":
                return
                [
                    Count("Parent", rows.Count(row => row.Field(0) == "Parent"), "Reported in current inventory"),
                    Count("Children", rows.Count(row => row.Field(0) == "Child"), "Reported in current inventory")
                ];
            case "Timeline":
            case "Performance":
                var span = history is { Count: > 1 } ? TimeSpan.FromMilliseconds(history[^1].MonotonicMilliseconds - history[0].MonotonicMilliseconds) : TimeSpan.Zero;
                return
                [
                    new("Samples", (history?.Count ?? 0).ToString("N0"), "Since this window opened"),
                    new("History", $"{span.TotalSeconds:0.#} s", "Up to 10 minutes"),
                    new("CPU peak", history is { Count: > 0 } ? $"{history.Max(item => item.Row.CpuPercent):F1}%" : "Unavailable", "Share of all logical processors"),
                    new("Working set", history is { Count: > 0 } ? ByteUnits.Size(history[^1].Row.WorkingSetBytes) : "Unavailable", "Latest retained sample")
                ];
            case "Threads":
                var running = rows.Count(row => row.Field(2) == "Running");
                var waiting = rows.Count(row => row.Field(2) == "Wait");
                return
                [
                    Count("Threads", rows.Count, "Reported in snapshot"),
                    new("Running", rows.Count == 0 ? "—" : running.ToString("N0"), "At snapshot", Fraction(running, rows.Count)),
                    new("Waiting", rows.Count == 0 ? "—" : waiting.ToString("N0"), "At snapshot", Fraction(waiting, rows.Count)),
                    Count("State unavailable", rows.Count(row => row.Field(2).Length == 0), "Exited or inaccessible")
                ];
            case "Security":
                return
                [
                    new("Account", Value(rows.FirstOrDefault(row => row.Item == "Account")), "Process token"),
                    new("Integrity", Value(rows.FirstOrDefault(row => row.Item == "Integrity")), "Process token"),
                    Count("Groups", rows.Count(row => row.Item == "Group"), "Reported memberships"),
                    Count("Enabled privileges", rows.Count(row => row.Item == "Privilege" && row.Detail == "Enabled"), "Reported token privileges")
                ];
            case "Environment":
                return [Count("Variables", rows.Count, "Reported in process environment"),
                    new("Values", "Private", "Select a row to inspect")];
            case "Services":
                var active = rows.Count(row => row.Field(2) == "Running");
                return [Count("Services", rows.Count, "Reported in this process"),
                    new("Running", rows.Count == 0 ? "—" : active.ToString("N0"), "Reported services", Fraction(active, rows.Count)),
                    Count("Paused", rows.Count(row => row.Field(2) == "Paused"), "Reported services")];
            case "Memory":
                var regions = rows.Where(row => row.MemoryRegion is not null).Select(row => row.MemoryRegion!).ToArray();
                var committed = regions.Where(region => region.State == 0x1000).Sum(region => (decimal)region.Length);
                var reserved = regions.Where(region => region.State == 0x2000).Sum(region => (decimal)region.Length);
                string Bytes(decimal value) => value <= long.MaxValue ? ByteUnits.Size((long)value) : "Unavailable";
                return
                [
                    new("Regions", regions.Length == 0 ? "—" : $"{regions.Length:N0}{(result.IsCompleteMemoryMap ? "" : " partial")}",
                        result.IsCompleteMemoryMap ? "Memory map snapshot" : "Reported regions; map incomplete"),
                    new("Committed", regions.Length == 0 ? "Unavailable" : Bytes(committed), "Virtual address space",
                        committed + reserved > 0 ? (double)(committed / (committed + reserved)) : null),
                    new("Reserved", regions.Length == 0 ? "Unavailable" : Bytes(reserved), "Virtual address space",
                        committed + reserved > 0 ? (double)(reserved / (committed + reserved)) : null),
                    .. result.MemoryTypes.LastOrDefault() is { Type: "Total" } total
                        ? new InspectorVisualMetric[]
                        {
                            new("Working set", ByteUnits.Size(total.WorkingSet), "Resident in RAM"),
                            new("Private WS", ByteUnits.Size(total.PrivateWorkingSet), "Resident, this process only",
                                total.WorkingSet > 0 ? (double)total.PrivateWorkingSet / total.WorkingSet : null)
                        }
                        : []
                ];
            case "Modules":
                var moduleCount = rows.Count(row => row.Item == "Module");
                return [new("Modules", rows.Count == 0 ? "—" : $"{moduleCount:N0}{(result.IsCompleteModuleList ? "" : " partial")}",
                    result.IsCompleteModuleList ? "Loaded at snapshot" : "Reported; list may be incomplete")];
            case "Handles":
                var handles = rows.Where(row => row.HandleObject is not null).ToArray();
                var top = handles.GroupBy(row => row.Value).OrderByDescending(group => group.Count()).FirstOrDefault();
                return [Count("Handles", handles.Length, result.IsCompleteHandleInventory ? "Reported in snapshot" : "Inventory unavailable"),
                    new("Most common type", top?.Key ?? "Unavailable", top is null ? "No reported handles" : $"{top.Count():N0} reported")];
            case "GPU":
                return
                [
                    new("Busiest engine", live?.GpuAvailable == true ? $"{live.GpuPercent:F1}%" : "Unavailable",
                        "Process engine, not total GPU", live is { GpuAvailable: true, GpuPercent: >= 0 and <= 100 } ? live.GpuPercent / 100 : null),
                    new("Dedicated allocation", live?.GpuMemoryAvailable == true ? ByteUnits.Size(live.GpuDedicatedBytes) : "Unavailable", "Process allocations, not residency"),
                    new("Engine", live?.GpuEngine ?? "Unavailable", "Latest reported process engine")
                ];
            case "Network":
                var network = rows.Where(row => row.Field(0) != "Process total").ToArray();
                return [Count("Connections / ports", network.Length, "Reported for this process"),
                    Count("TCP", network.Count(row => row.Field(0).StartsWith("TCP", StringComparison.OrdinalIgnoreCase)), "Connections and listening ports"),
                    Count("UDP", network.Count(row => row.Field(0).StartsWith("UDP", StringComparison.OrdinalIgnoreCase)), "Bound endpoints"),
                    new("Receive / send", live is null ? "Unavailable" : $"{Rate(live.NetworkReceiveRateMbps)} / {Rate(live.NetworkSendRateMbps)}", "Process total, Mbps")];
            case "Windows":
                var visible = rows.Count(row => row.Field(3) == "Visible");
                return [Count("Windows", rows.Count, "Top-level, current desktop"),
                    new("Visible", rows.Count == 0 ? "—" : visible.ToString("N0"), "Reported windows", Fraction(visible, rows.Count)),
                    Count("Hidden", rows.Count(row => row.Field(3) == "Hidden"), "Reported windows")];
            default:
                return [];
        }
    }

    private static string Rate(double? value) => value is >= 0 and { } number && double.IsFinite(number) ? number.ToString("F1") : "—";
}
