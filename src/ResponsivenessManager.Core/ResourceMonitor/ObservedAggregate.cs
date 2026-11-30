namespace ResponsivenessManager.Core.ResourceMonitor;

/// <summary>
/// Aggregates the components that reported. A missing minority does not erase the aggregate;
/// fewer than half reporting leaves it unknown rather than zero.
/// </summary>
public static class ObservedAggregate
{
    public static double? Mean(IEnumerable<double?> values) =>
        Observed(values) is { Length: > 0 } observed ? observed.Average() : null;

    public static double? Sum(IEnumerable<double?> values) =>
        Observed(values) is { Length: > 0 } observed && double.IsFinite(observed.Sum()) ? observed.Sum() : null;

    public static double? Max(IEnumerable<double?> values) =>
        Observed(values) is { Length: > 0 } observed ? observed.Max() : null;

    private static double[]? Observed(IEnumerable<double?> values)
    {
        var total = 0;
        var observed = new List<double>();
        foreach (var value in values)
        {
            total++;
            if (value is { } number && double.IsFinite(number) && number >= 0) observed.Add(number);
        }
        return total > 0 && observed.Count * 2 >= total ? observed.ToArray() : null;
    }
}
