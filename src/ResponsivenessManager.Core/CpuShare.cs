using System.Globalization;

namespace ResponsivenessManager.Core;

/// <summary>
/// Converts single-CPU percentages (driver DPC/ISR load, busiest thread) to a share of the whole machine,
/// the same scale as Task Manager's CPU column. Thresholds stay on the single-CPU value; only display converts.
/// </summary>
public static class CpuShare
{
    /// <summary>Stored unit for single-CPU percentages; <see cref="ByteUnits.Quantity"/> displays it as machine share.</summary>
    public const string LogicalCpuUnit = "% logical CPU";

    /// <summary>Stored unit for the busiest CPU's own load, like Task Manager's per-CPU view.</summary>
    public const string BusiestCpuUnit = "% busiest CPU";

    public static int Processors { get; } = Math.Max(1, Environment.ProcessorCount);

    public static double ToMachine(double singleCpuPercent) => singleCpuPercent / Processors;

    /// <summary>"1.25%"; precision scales so small loads on many-CPU machines stay readable.</summary>
    public static string Format(double singleCpuPercent) => FormatMachine(ToMachine(singleCpuPercent));

    public static string FormatMachine(double machinePercent)
    {
        if (!double.IsFinite(machinePercent))
        {
            return "--";
        }

        if (machinePercent > 0 && machinePercent < 0.01)
        {
            return "<0.01%";
        }

        return machinePercent.ToString(machinePercent < 10 ? "0.00" : "0.0", CultureInfo.CurrentCulture) + "%";
    }
}
