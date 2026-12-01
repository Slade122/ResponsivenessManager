using ResponsivenessManager.Core.Collectors;

namespace ResponsivenessManager.Core.Analysis;

public sealed record DefenderProcessActivity(
    string Image, string Role, int ProcessId, long CreateTime, double? CpuPercent,
    double? ReadMBps, double? WriteMBps, double? ReceiveMbps, double? SendMbps, long WorkingSetBytes);

public sealed record DefenderDriverActivity(
    string Image, string Role, string State, double? LongestFilterMs,
    double? InterruptMsPerSecond, double? LongestInterruptMs)
{
    /// <summary>Kernel filter row behind the callback timings; null when callbacks were not measurable.</summary>
    public FilterRow? Filter { get; init; }
    public FilterStackEntry? Stack { get; init; }
    /// <summary>1-based rank in the altitude-sorted inventory, not a per-volume I/O position.</summary>
    public int StackPosition { get; init; }
    public int StackCount { get; init; }
}

public sealed record DefenderLiveEvidence(
    DateTime Time,
    string? TargetName,
    double? CpuPercent,
    double? ReadMBps,
    double? WriteMBps,
    double? LongestFilterMs,
    double? TargetResponseMs,
    bool TargetHung,
    int TargetHitches,
    bool DiagnosticCollectionActive)
{
    public IReadOnlyList<DefenderProcessActivity> Processes { get; init; } = [];
    public IReadOnlyList<DefenderDriverActivity> Drivers { get; init; } = [];
    public double? ReceiveMbps { get; init; }
    public double? SendMbps { get; init; }
    public double? InterruptMsPerSecond { get; init; }
    public double? CurrentInterruptMs { get; init; }
    public DefenderDriverInventorySnapshot? DriverInventory { get; init; }
    public bool IoWindowDelayed { get; init; }
    public bool InterruptWindowDelayed { get; init; }
    public bool ActivityObserved => CpuPercent > 0 || ReadMBps > 0 || WriteMBps > 0 ||
        ReceiveMbps > 0 || SendMbps > 0 || CurrentInterruptMs > 0 ||
        Processes.Any(process => process.CpuPercent > 0 || process.ReadMBps > 0 || process.WriteMBps > 0 ||
            process.ReceiveMbps > 0 || process.SendMbps > 0);
    public bool SlowdownObserved => TargetHung || TargetHitches > 0;
    public bool Coincided => SlowdownObserved &&
        (CpuPercent > 0 || Processes.Any(process => process.CpuPercent > 0) ||
         (!InterruptWindowDelayed && CurrentInterruptMs > 0) ||
         (!IoWindowDelayed && (ReadMBps > 0 || WriteMBps > 0 || ReceiveMbps > 0 || SendMbps > 0 ||
             Processes.Any(process => process.ReadMBps > 0 || process.WriteMBps > 0 ||
                 process.ReceiveMbps > 0 || process.SendMbps > 0))));
}

public static class DefenderPerformance
{
    public static string DescribeTarget(MonitorSnapshot snapshot, DefenderLiveEvidence evidence)
    {
        if (evidence.TargetName is not { } name) return "Select or follow an app to compare slowdowns.";
        if (evidence.TargetHung) return $"{name} · Not responding";
        var observed = $"{evidence.TargetHitches} observed frame hitches in sample";
        return snapshot.Target?.Frames is { Continuous: true } &&
            snapshot.Status.TraceHealth is { PresentConsumerAlive: true, NewPresentEventsLost: 0, Present.Error: null }
            ? $"{name} · {observed}"
            : $"{name} · {observed}; Present coverage incomplete";
    }

    public static DefenderLiveEvidence Observe(MonitorSnapshot snapshot)
    {
        var reliableKernel = snapshot.Status.KernelSampleComplete;
        var reliableInterrupts = reliableKernel && snapshot.KernelDriverSampleSeconds is > 0;
        var processes = snapshot.Processes
            .Select(process => (Row: process, Component: DefenderComponents.Process(process.Name)))
            .Where(item => item.Component is not null)
            .Select(item => new DefenderProcessActivity(item.Component!.Image, item.Component.Role,
                item.Row.ProcessId, item.Row.CreateTime,
                snapshot.SampleSeconds > 0 ? Valid(item.Row.CpuPercent) : null,
                reliableKernel ? item.Row.DiskReadRateMBps : null,
                reliableKernel ? item.Row.DiskWriteRateMBps : null,
                reliableKernel ? item.Row.NetworkReceiveRateMbps : null,
                reliableKernel ? item.Row.NetworkSendRateMbps : null,
                item.Row.WorkingSetBytes)).ToArray();
        var target = snapshot.Target is { } selected
            ? snapshot.Processes.FirstOrDefault(process => process.ProcessId == selected.ProcessId) : null;
        var inventory = snapshot.DefenderDriverInventory;
        IReadOnlyList<FilterStackEntry> stack = inventory?.FilterStack ?? [];
        var drivers = DefenderComponents.Drivers.Select(component =>
        {
            var filter = snapshot.FileSystemFilters.FirstOrDefault(row =>
                string.Equals(row.FileName, component.Image, StringComparison.OrdinalIgnoreCase));
            var interrupt = snapshot.Drivers.FirstOrDefault(row =>
                string.Equals(row.FileName, component.Image, StringComparison.OrdinalIgnoreCase));
            var state = inventory?.Drivers.FirstOrDefault(driver =>
                string.Equals(driver.Image, component.Image, StringComparison.OrdinalIgnoreCase))?.State;
            var observed = filter is not null || interrupt is not null;
            var running = string.Equals(state, "Running", StringComparison.OrdinalIgnoreCase) || observed;
            var callbacksAvailable = component.FileCallbacks && snapshot.FilterTracing && running;
            var service = Path.GetFileNameWithoutExtension(component.Image);
            var stackIndex = StackIndex(stack, service);
            return new DefenderDriverActivity(component.Image, component.Role,
                observed ? "Observed" : state ?? (inventory is { Time: not null, Error: null } ? "Not registered" : "Unknown"),
                callbacksAvailable && filter is not null ? Valid(filter.LongestMs) : null,
                reliableInterrupts && running ? Valid((interrupt?.CorePercent ?? 0) * 10) : null,
                reliableInterrupts && running && interrupt is not null ? Valid(interrupt.LongestMs) : null)
            {
                Filter = callbacksAvailable ? filter : null,
                Stack = stackIndex >= 0 ? stack[stackIndex] : null,
                StackPosition = stackIndex + 1,
                StackCount = stack.Count,
            };
        }).ToArray();
        var fileDrivers = drivers.Where(driver => DefenderComponents.Driver(driver.Image)?.FileCallbacks == true &&
            driver.State is "Running" or "Observed").ToArray();

        return new(snapshot.Time, snapshot.Target?.Name, Sum(processes.Select(process => process.CpuPercent)),
            Sum(processes.Select(process => process.ReadMBps)), Sum(processes.Select(process => process.WriteMBps)),
            fileDrivers.Length > 0 && fileDrivers.All(driver => driver.LongestFilterMs is not null)
                ? fileDrivers.Max(driver => driver.LongestFilterMs) : null,
            target?.UiResponseMs, target?.Hung ?? false,
            snapshot.NewHitches.Count(hitch => hitch.ProcessId == snapshot.Target?.ProcessId),
            snapshot.DiagnosticCollectionActive)
        {
            Processes = processes,
            Drivers = drivers,
            ReceiveMbps = Sum(processes.Select(process => process.ReceiveMbps)),
            SendMbps = Sum(processes.Select(process => process.SendMbps)),
            InterruptMsPerSecond = Sum(drivers.Where(driver => driver.State is "Running" or "Observed")
                .Select(driver => driver.InterruptMsPerSecond)),
            CurrentInterruptMs = reliableInterrupts
                ? Sum(snapshot.DefenderInterruptDrivers.Select(driver => (double?)driver.TotalMs)) ?? 0 : null,
            IoWindowDelayed = snapshot.KernelEventWindowEndTicks.HasValue,
            InterruptWindowDelayed = snapshot.KernelDriverWindowEndTicks.HasValue,
            DriverInventory = inventory,
        };
    }

    private static int StackIndex(IReadOnlyList<FilterStackEntry> stack, string service)
    {
        for (var index = 0; index < stack.Count; index++)
            if (string.Equals(stack[index].Name, service, StringComparison.OrdinalIgnoreCase)) return index;
        return -1;
    }

    private static double? Valid(double value) => double.IsFinite(value) && value >= 0 ? value : null;

    private static double? Sum(IEnumerable<double?> source)
    {
        var values = source.ToArray();
        return values.Length > 0 && values.All(value => value is not null && Valid(value.Value) is not null)
            ? values.Sum(value => value!.Value) : null;
    }
}
