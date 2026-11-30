namespace ResponsivenessManager.Core.ResourceMonitor;

public sealed class InspectorInventoryComparison
{
    private const int MaximumChanges = 5000;
    private readonly Dictionary<string, InspectorEntry> items;
    private readonly string label;

    private InspectorInventoryComparison(Dictionary<string, InspectorEntry> items, string label)
    {
        this.items = items;
        this.label = label;
    }

    public static InspectorInventoryComparison? Handles(InspectorResult result) =>
        result.IsCompleteHandleInventory
            ? new(result.Rows.Where(row => row.HandleObject is not null && row.Item.StartsWith("0x", StringComparison.Ordinal))
                .ToDictionary(row => $"{row.Item}:{row.HandleObject:X}:{row.Value}", StringComparer.Ordinal), "Handle")
            : null;

    public static InspectorInventoryComparison? Modules(InspectorResult result) =>
        result.IsCompleteModuleList
            ? new(result.Rows.Where(row => row.Item == "Module")
                .GroupBy(row => row.Detail, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase), "Module")
            : null;

    public InspectorResult Compare(InspectorInventoryComparison current)
    {
        if (current.label != label) throw new ArgumentException("Inventory types differ.", nameof(current));
        var added = current.items.Where(pair => !items.ContainsKey(pair.Key)).ToArray();
        var removed = items.Where(pair => !current.items.ContainsKey(pair.Key)).ToArray();
        var changes = added.Select(pair => Change(pair.Value, "Added"))
            .Concat(removed.Select(pair => Change(pair.Value, "Removed"))).Take(MaximumChanges).ToArray();
        return new(changes, $"{label} snapshots: {added.Length} added, {removed.Length} removed" +
            (added.Length + removed.Length > MaximumChanges ? $"; showing first {MaximumChanges} changes" : "") +
            ". Changes between snapshots and reuse of identical values can be missed.");
    }

    private InspectorEntry Change(InspectorEntry item, string change) =>
        label == "Handle"
            ? new InspectorEntry($"{change} handle {item.Item}", item.Value, item.Detail)
                { Fields = [item.Field(0), item.Field(1), item.Field(2), item.Field(3), change] }
            : new InspectorEntry($"{change} module", item.Value, item.Detail)
                { Fields = [item.Field(0), item.Field(1), item.Field(2), change, item.Field(4)] };
}
