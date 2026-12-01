using ResponsivenessManager.Core.Collectors;

namespace ResponsivenessManager.Core.Analysis;

/// <summary>Consumes each delivered second once; discontinuities invalidate rolling estimates.</summary>
internal sealed class DelayedDriverFilterRollup
{
    private const long MaxAge = 5 * TimeSpan.TicksPerSecond;
    private readonly DriverAggregator drivers = new();
    private readonly FilterAggregator filters = new();
    private readonly Queue<Dictionary<int, double>> cores = new();
    private long? driverEnd, filterEnd, lastDriverSeen, lastFilterSeen;

    public IReadOnlyList<DriverRow> DriverRows { get; private set; } = [];
    public IReadOnlyList<FilterRow> FilterRows { get; private set; } = [];
    public IReadOnlyList<Recording.InterruptDriverEvidence> LastSecond => drivers.LastSecond;
    public IReadOnlyList<Recording.InterruptDriverEvidence> DefenderLastSecond => drivers.DefenderLastSecond;
    public long? DriverEnd => driverEnd;
    public long? FilterEnd => filterEnd;

    public void Update(long now, bool driverHealthy, IReadOnlyList<DriverFilterSecond> driverSeconds,
        bool filterHealthy, IReadOnlyList<DriverFilterSecond> filterSeconds, Func<ulong, DriverInfo> resolve)
    {
        if (!driverHealthy) ClearDrivers();
        else
        {
            foreach (var second in driverSeconds)
            {
                if (lastDriverSeen is long seen && second.EndTicks <= seen) continue;
                lastDriverSeen = second.EndTicks;
                if (second.IsPartial || second.EndTicks - second.StartTicks != TimeSpan.TicksPerSecond)
                {
                    ClearDrivers();
                    continue;
                }
                if (driverEnd is long end && second.StartTicks != end) ClearDrivers();
                DriverRows = drivers.Add(second.Window.Routines, resolve, 1);
                cores.Enqueue(new(second.Window.CoreInterruptMs));
                while (cores.Count > 10) cores.Dequeue();
                driverEnd = second.EndTicks;
            }
        }

        if (!filterHealthy) ClearFilters();
        else
        {
            foreach (var second in filterSeconds)
            {
                if (lastFilterSeen is long seen && second.EndTicks <= seen) continue;
                lastFilterSeen = second.EndTicks;
                if (second.IsPartial || second.EndTicks - second.StartTicks != TimeSpan.TicksPerSecond)
                {
                    ClearFilters();
                    continue;
                }
                if (filterEnd is long end && second.StartTicks != end) ClearFilters();
                FilterRows = filters.Add(second.Window.FilterRoutines, resolve, 1);
                filterEnd = second.EndTicks;
            }
        }
        if (driverEnd is long driverTime && (now < driverTime || now - driverTime > MaxAge)) ClearDrivers();
        if (filterEnd is long filterTime && (now < filterTime || now - filterTime > MaxAge)) ClearFilters();
    }

    public double[]? CorePercent(int processorCount)
    {
        if (driverEnd is null || cores.Count == 0) return null;
        var result = new double[processorCount];
        foreach (var values in cores)
            foreach (var (cpu, ms) in values)
                if (cpu >= 0 && cpu < result.Length) result[cpu] += ms;
        for (var i = 0; i < result.Length; i++)
            result[i] = Math.Clamp(result[i] / (cores.Count * 10), 0, 100);
        return result;
    }

    private void ClearDrivers()
    {
        drivers.ClearRolling();
        cores.Clear();
        DriverRows = [];
        driverEnd = null;
    }

    private void ClearFilters()
    {
        filters.Clear();
        FilterRows = [];
        filterEnd = null;
    }
}
