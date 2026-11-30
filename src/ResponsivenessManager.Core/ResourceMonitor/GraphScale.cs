namespace ResponsivenessManager.Core.ResourceMonitor;

public static class GraphScale
{
    public static double FixedMaximum(string unit, double? referenceMaximum = null) =>
        referenceMaximum is > 0 && double.IsFinite(referenceMaximum.Value) ? referenceMaximum.Value : unit switch
        {
            "%" => 100,
            "C" => 120,
            "W" => 1000,
            "GHz" => 8,
            "MHz" => 8000,
            "GB" => 256,
            "B/s" => 125_000_000,
            "MB/s" or "Mbps" => 10_000,
            "ms" => 100,
            "/s" => 1000,
            "RPM" => 10_000,
            "V" => 16,
            _ => 1,
        };

    public static double Maximum(IEnumerable<double> values, double? referenceMaximum = null)
    {
        var observed = values.Where(value => double.IsFinite(value) && value >= 0).DefaultIfEmpty(0).Max();
        if (referenceMaximum is > 0 && double.IsFinite(referenceMaximum.Value) && observed <= referenceMaximum.Value)
            return referenceMaximum.Value;
        if (observed <= 0) return 1;
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(observed)));
        var normalized = observed / magnitude;
        var step = normalized <= 1 ? 1 : normalized <= 2 ? 2 : normalized <= 5 ? 5 : 10;
        var maximum = step * magnitude;
        return double.IsFinite(maximum) && maximum >= observed ? maximum : observed;
    }
}
