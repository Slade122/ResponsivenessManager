using System.Runtime.InteropServices;
using ResponsivenessManager.Core.Analysis;
using ResponsivenessManager.Core.ResourceMonitor;

namespace ResponsivenessManager.Core.Collectors;

public sealed record DefenderDriverState(string Image, string State);
public sealed record DefenderDriverInventorySnapshot(DateTime? Time, IReadOnlyList<DefenderDriverState> Drivers, string? Error)
{
    /// <summary>Loaded minifilters ordered by altitude; not a per-volume I/O stack.</summary>
    public IReadOnlyList<FilterStackEntry> FilterStack { get; init; } = [];
    public string? FilterStackError { get; init; }
}

internal sealed class DefenderDriverInventory
{
    private Task<DefenderDriverInventorySnapshot>? pending;
    private long nextRead;
    private DefenderDriverInventorySnapshot latest = new(null, [], "Reading driver inventory.");

    public DefenderDriverInventorySnapshot Snapshot()
    {
        if (pending is { IsCompleted: true })
        {
            latest = pending.GetAwaiter().GetResult();
            pending = null;
        }
        if (pending is null && Environment.TickCount64 >= nextRead)
        {
            nextRead = Environment.TickCount64 + 30_000;
            pending = Task.Run(Read);
        }
        return latest;
    }

    private static DefenderDriverInventorySnapshot Read()
    {
        var errors = new List<string>();
        var drivers = DefenderComponents.Drivers.Select(component =>
        {
            var (state, error) = ServiceCollector.ReadState(Path.GetFileNameWithoutExtension(component.Image));
            if (error is not null) errors.Add($"{component.Image}: {error}");
            return new DefenderDriverState(component.Image, state);
        }).ToArray();
        IReadOnlyList<FilterStackEntry> stack = [];
        string? stackError = null;
        try { stack = FilterStackReader.Read(); }
        catch (Exception exception) when (exception is COMException or UnauthorizedAccessException or DllNotFoundException)
        {
            stackError = exception.Message;
        }
        return new(DateTime.Now, drivers, errors.Count == 0 ? null : string.Join("\n", errors))
            { FilterStack = stack, FilterStackError = stackError };
    }
}
