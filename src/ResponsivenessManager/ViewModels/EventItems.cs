using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Collectors;

namespace ResponsivenessManager.ViewModels;

public sealed class EventAreaItem
{
    public EventAreaItem(SystemEventAreaHealth? area, string name, string headline, string counts, Severity severity, int meaningfulCount = 0)
    {
        Area = area?.Area;
        Name = name;
        Headline = headline;
        Counts = counts;
        DotBrush = HeatBrushes.ForLevel(Heat.LevelOf(severity));
        SharePercent = area is not null && meaningfulCount > 0 ? 100.0 * area.Count / meaningfulCount : 0;
        ShareDescription = area is not null ? $"{area.Count:N0} of {meaningfulCount:N0} non-noise entries" : "";
        ShareVisibility = area is not null && meaningfulCount > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    public SystemEventArea? Area { get; }

    public string Name { get; }

    public string Headline { get; }

    public string Counts { get; }

    public SolidColorBrush DotBrush { get; }

    public double SharePercent { get; }

    public string ShareDescription { get; }

    public Visibility ShareVisibility { get; }

    public override string ToString() => Name;
}

public sealed class EventSignatureItem
{
    public EventSignatureItem(SystemEventSignature signature, int windowDays)
    {
        Signature = signature;
        Title = signature.Title;
        var latest = signature.Latest;
        Source = $"{SystemEventSummary.AreaName(signature.Area)} · {latest.LevelText} · {latest.Source}" +
            (signature.Weight == SystemEventWeight.Noise ? " · Routine noise" : "");
        Counts = signature.CountText(windowDays) + (latest.Detail is { } detail ? $" · {detail}" : "");
        Advice = latest.Advice;
        DotBrush = signature.Weight == SystemEventWeight.Noise ? HeatBrushes.Stale : HeatBrushes.ForLevel(Heat.LevelOf(signature.Severity));
    }

    public SystemEventSignature Signature { get; }

    public string Title { get; }

    public string Source { get; }

    public string Counts { get; }

    public string Advice { get; }

    public SolidColorBrush DotBrush { get; }

    public override string ToString() => Title;
}
