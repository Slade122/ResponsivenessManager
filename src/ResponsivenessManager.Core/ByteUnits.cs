using System.Globalization;

namespace ResponsivenessManager.Core;

/// <summary>
/// Human-readable data sizes and rates. Raw byte counts and bit rates are never shown; values scale through
/// KB, MB, GB and TB (1024-based, like Explorer and Task Manager) and keep at most three significant digits.
/// </summary>
public static class ByteUnits
{
    private static readonly string[] Units = ["KB", "MB", "GB", "TB"];

    public static double FromMebibytes(double mebibytes) => mebibytes * 1_048_576;

    public static double FromMegabytes(double megabytes) => megabytes * 1_000_000;

    public static double FromMegabits(double megabits) => megabits * 125_000;

    public static string Size(double bytes)
    {
        if (!double.IsFinite(bytes))
        {
            return "--";
        }

        var sign = bytes < 0 ? "-" : "";
        var value = Math.Abs(bytes) / 1024;
        if (value == 0)
        {
            return "0 KB";
        }

        var unit = 0;
        while (value >= 1000 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        if (value < 0.1)
        {
            return $"{sign}<0.1 {Units[unit]}";
        }

        return $"{sign}{value.ToString(value < 100 ? "0.0" : "0", CultureInfo.CurrentCulture)} {Units[unit]}";
    }

    public static string Rate(double bytesPerSecond) => $"{Size(bytesPerSecond)}/s";

    /// <summary>"before -> after unit"; data units are scaled per value, other units keep the original layout.</summary>
    public static string Change(double? before, double after, string unit, string format = "0.00") => IsData(unit) || unit is "ms/sample" or "ms/s" or CpuShare.LogicalCpuUnit or CpuShare.BusiestCpuUnit
        ? $"{(before is { } value ? Quantity(value, unit, format) : "")} -> {Quantity(after, unit, format)}"
        : $"{before?.ToString(format, CultureInfo.CurrentCulture)} -> {Quantity(after, unit, format)}";

    private static bool IsData(string unit) => unit is "MB" or "MiB" or "MB/sample" or "MiB/sample" or "Mb/sample";

    /// <summary>Formats a measured value in its stored unit, scaling data units; other units use <paramref name="format"/>.</summary>
    public static string Quantity(double value, string unit, string format = "0.00") => unit switch
    {
        "MB" or "MiB" => Size(FromMebibytes(value)),
        // Stored "per sample" units come from roughly one-second samples, so they display as plain rates.
        "MB/sample" or "MiB/sample" => Rate(FromMebibytes(value)),
        "Mb/sample" => Rate(FromMegabits(value)),
        "ms/sample" => $"{(value / 10).ToString(value < 10 ? "0.00" : "0.0", CultureInfo.CurrentCulture)}% of time waiting",
        // Legacy saved filter-wait findings and comparisons only.
        "ms/s" => $"{(value / 10).ToString("0.00", CultureInfo.CurrentCulture)}% aggregate callback load",
        // Stored as a share of one logical CPU; shown as a share of the whole machine.
        CpuShare.LogicalCpuUnit => CpuShare.Format(value),
        CpuShare.BusiestCpuUnit => $"{value.ToString("0.0", CultureInfo.CurrentCulture)}% on the busiest CPU",
        "" => value.ToString(format, CultureInfo.CurrentCulture),
        _ => $"{value.ToString(format, CultureInfo.CurrentCulture)} {unit}",
    };
}
