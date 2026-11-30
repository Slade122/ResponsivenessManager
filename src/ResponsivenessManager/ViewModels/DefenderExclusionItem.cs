namespace ResponsivenessManager.ViewModels;

public sealed record DefenderExclusionItem(string Category, string Value, string PowerShellParameter);

public sealed record DefenderAppAuditItem(string Name, string Path, string Coverage);

public sealed class DefenderScanCostItem(Core.Analysis.DefenderScanCost cost)
{
    public string Path => cost.Path;
    public string Timing => $"{cost.TotalMs:0.00} ms total | {cost.Count} events | {cost.MaximumMs:0.00} ms longest";
}
