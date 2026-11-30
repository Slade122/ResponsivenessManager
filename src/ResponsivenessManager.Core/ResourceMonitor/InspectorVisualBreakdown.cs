namespace ResponsivenessManager.Core.ResourceMonitor;

public sealed record InspectorVisualSegment(string Name, decimal Amount)
{
    public IReadOnlyList<string> Categories { get; init; } = [Name];
}

public sealed record InspectorVisualBreakdown(string Label, bool Partial, bool Bytes, IReadOnlyList<InspectorVisualSegment> Segments)
{
    public static InspectorVisualBreakdown? Create(string section, InspectorResult result)
    {
        var counts = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        void Add(string name, decimal amount = 1)
        {
            if (amount <= 0) return;
            name = string.IsNullOrWhiteSpace(name) ? "Unknown" : name;
            counts[name] = counts.GetValueOrDefault(name) + amount;
        }

        var label = section switch
        {
            "Family" => "Relationships",
            "Threads" => "Thread states",
            "Security" => "Privilege states",
            "Services" => "Service states",
            "Memory" => "Committed virtual memory by type",
            "Modules" => "Module image sizes",
            "Handles" => "Handle types",
            "Network" => "Endpoint states",
            "Windows" => "Window visibility",
            _ => ""
        };
        if (label.Length == 0) return null;

        foreach (var row in result.Rows)
        {
            if (CategoryFor(section, row) is not { } category) continue;
            switch (section)
            {
                case "Memory":
                    Add(category, row.MemoryRegion!.Length);
                    break;
                case "Modules":
                    Add(category, row.ModuleImageBytes!.Value);
                    break;
                default:
                    Add(category);
                    break;
            }
        }

        if (counts.Count == 0) return null;
        var ordered = counts.OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase).ToArray();
        var segments = ordered.Take(5).Select(pair => new InspectorVisualSegment(pair.Key, pair.Value)).ToList();
        if (ordered.Length > 5)
            segments.Add(new("Remaining", ordered.Skip(5).Sum(pair => pair.Value))
            {
                Categories = ordered.Skip(5).Select(pair => pair.Key).ToArray(),
            });
        var partial = section switch
        {
            "Memory" => !result.IsCompleteMemoryMap,
            "Handles" => !result.IsCompleteHandleInventory,
            "Modules" => !result.IsCompleteModuleList || result.Rows.Any(row => row.Item == "Module" && row.ModuleImageBytes is null),
            _ => false
        };
        return new(label, partial, section is "Memory" or "Modules", segments);
    }

    public static string? CategoryFor(string section, InspectorEntry row)
    {
        var category = section switch
        {
            "Family" when row.Field(0) is "Parent" or "Child" => row.Field(0),
            "Threads" or "Services" => row.Field(2),
            "Security" when row.Item == "Privilege" => row.Field(2),
            "Memory" when row.MemoryRegion is { State: 0x1000 } => row.Field(3),
            "Modules" when row.Item == "Module" && row.ModuleImageBytes is not null => row.Value,
            "Handles" when row.HandleObject is not null => row.Field(1),
            "Network" when row.Field(0) != "Process total" => row.Field(5),
            "Windows" => row.Field(3),
            _ => null,
        };
        return category is null ? null : string.IsNullOrWhiteSpace(category) ? "Unknown" : category;
    }
}
