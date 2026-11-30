namespace ResponsivenessManager.Core.Startup;

internal sealed class StartupWaitTracker
{
    private const int MaximumHardFaultDetails = 20_000;
    private const int MaximumHardFaultCosts = 500_000;
    private readonly double duration;
    private readonly IReadOnlyDictionary<ulong, string?> fileNames;
    private readonly Dictionary<(int Bucket, string Kind), PriorityQueue<StartupThreadInterval, double>> details = [];
    private readonly Dictionary<(string Process, int Bucket), double[]> summaries = [];
    private readonly Dictionary<int, (string Process, double Started, int NativePid)> threads = [];
    private readonly Dictionary<int, (double Start, string Kind, string Reason, int? WakerPid, int? WakerTid)> pending = [];
    public IReadOnlyList<StartupThreadInterval> Intervals => details.Values.SelectMany(queue => queue.UnorderedItems)
        .Select(item => item.Element).OrderBy(item => item.StartSeconds).ThenBy(item => item.ThreadId).ToArray();
    public List<StartupHardFault> HardFaults { get; } = [];
    public List<StartupHardFaultCost> HardFaultCosts { get; } = [];
    public List<StartupServiceTransition> Services { get; } = [];
    public bool Truncated { get; private set; }
    public bool DetailsLimited { get; private set; }
    public bool HardFaultDetailsLimited { get; private set; }

    public StartupWaitTracker(double duration = 1200, IReadOnlyDictionary<ulong, string?>? fileNames = null)
    {
        this.duration = Math.Clamp(duration, 0, 1200);
        this.fileNames = fileNames ?? new Dictionary<ulong, string?>();
    }
    public Dictionary<string, StartupSchedulerActivity[]> Activity() => summaries.GroupBy(item => item.Key.Process)
        .ToDictionary(group => group.Key, group => group.OrderBy(item => item.Key.Bucket)
            .Select(item => new StartupSchedulerActivity(item.Key.Bucket * 5, item.Value[0], item.Value[1], item.Value[2])).ToArray());

    public void Register(int thread, string process, double offset, int nativePid = 0, bool initialStateUnknown = false)
    {
        Finish(thread, offset, incomplete: true);
        threads[thread] = (process, offset, nativePid);
        if (initialStateUnknown) pending[thread] = (offset, "Initial state unknown", "", null, null);
    }

    public void End(int thread, double offset, int nativePid = 0)
    {
        if (!Matches(thread, nativePid)) return;
        Finish(thread, offset, incomplete: true, rightCensored: true);
        threads.Remove(thread);
    }

    public void EndProcess(string process, double offset)
    {
        foreach (var thread in threads.Where(item => item.Value.Process == process).Select(item => item.Key).ToArray())
            End(thread, offset);
    }

    private bool Matches(int thread, int pid) => threads.TryGetValue(thread, out var owner) &&
        (pid <= 0 || owner.NativePid <= 0 || pid == owner.NativePid);

    public void Observe(StartupCaptureTraceEvent item)
    {
        if (item.Kind == StartupCaptureEventKind.ContextSwitch)
        {
            if (Matches(item.RelatedThreadId, item.RelatedProcessId))
                Finish(item.RelatedThreadId, item.OffsetSeconds, incomplete: false);
            if (Matches(item.ThreadId, item.ProcessId) && item.ThreadId != item.RelatedThreadId && item.State is 1 or 3 or 5)
            {
                Finish(item.ThreadId, item.OffsetSeconds, incomplete: true);
                pending[item.ThreadId] = (item.OffsetSeconds, item.State == 5 ? "Blocked" : "Ready",
                    item.Name, null, null);
            }
        }
        else if (item.Kind == StartupCaptureEventKind.ReadyThread && Matches(item.ThreadId, item.ProcessId))
        {
            if (pending.TryGetValue(item.ThreadId, out var prior) && prior.Kind == "Ready") return;
            Finish(item.ThreadId, item.OffsetSeconds, incomplete: false, readyEvent: true);
            pending[item.ThreadId] = (item.OffsetSeconds, "Ready", "",
                item.RelatedProcessId > 0 ? item.RelatedProcessId : null,
                item.RelatedThreadId > 0 ? item.RelatedThreadId : null);
        }
        else if (item.Kind == StartupCaptureEventKind.HardFault)
        {
            if (HardFaultCosts.Count >= MaximumHardFaultCosts) { Truncated = true; return; }
            threads.TryGetValue(item.ThreadId, out var owner);
            var start = Math.Max(0, item.OffsetSeconds - item.DurationMilliseconds / 1000);
            var processId = owner.Process is not null && start >= owner.Started && Matches(item.ThreadId, item.ProcessId)
                ? owner.Process : null;
            HardFaultCosts.Add(new(processId, item.OffsetSeconds, item.TransferBytes));
            if (HardFaults.Count >= MaximumHardFaultDetails)
            {
                HardFaultDetailsLimited = true;
                return;
            }
            HardFaults.Add(new(processId, item.ThreadId, start, item.OffsetSeconds, item.TransferBytes,
                string.IsNullOrWhiteSpace(item.Name) ? fileNames.GetValueOrDefault(item.RequestId) ?? "" : item.Name));
        }
        else if (item.Kind == StartupCaptureEventKind.ServiceTransition)
        {
            if (Services.Count >= 5000) { Truncated = true; return; }
            Services.Add(new(item.Name, item.ProcessId, item.OffsetSeconds, item.State));
        }
    }

    public void Complete(double end)
    {
        foreach (var thread in pending.Keys.ToArray()) Finish(thread, end, incomplete: true, rightCensored: true);
    }

    private void Finish(int thread, double end, bool incomplete, bool readyEvent = false, bool rightCensored = false)
    {
        if (!pending.Remove(thread, out var state) || !threads.TryGetValue(thread, out var owner) || end <= state.Start)
            return;
        var kind = state.Kind == "Blocked" && !readyEvent && !rightCensored ? "Off CPU / wake-up missing" : state.Kind;
        var column = (incomplete && !rightCensored) || kind is not ("Ready" or "Blocked") ? 2 : kind == "Ready" ? 0 : 1;
        var clippedEnd = Math.Min(end, duration);
        for (var start = Math.Max(0, state.Start); start < clippedEnd;)
        {
            var bucket = (int)Math.Floor(start / 5);
            var limit = Math.Min(clippedEnd, (bucket + 1) * 5);
            if (!summaries.TryGetValue((owner.Process, bucket), out var values))
            {
                if (summaries.Count >= 100_000) { Truncated = true; break; }
                summaries[(owner.Process, bucket)] = values = new double[3];
            }
            values[column] += (limit - start) * 1000;
            start = limit;
        }
        var length = end - state.Start;
        if (length * 1000 < 1 || state.Start >= duration) return;
        var detailBucket = Math.Max(0, (int)Math.Floor(Math.Min(end, Math.Max(0, duration - 0.000001)) / 5));
        var detailKind = kind is "Ready" or "Blocked" ? kind : "Unknown";
        if (!details.TryGetValue((detailBucket, detailKind), out var queue)) details[(detailBucket, detailKind)] = queue = new();
        var interval = new StartupThreadInterval(owner.Process, thread, state.Start, end, kind, state.Reason,
            state.WakerPid, state.WakerTid, incomplete);
        if (queue.Count < (detailKind == "Unknown" ? 10 : 50)) queue.Enqueue(interval, length);
        else
        {
            DetailsLimited = true;
            if (queue.TryPeek(out _, out var smallest) && length > smallest) queue.EnqueueDequeue(interval, length);
        }
    }
}
