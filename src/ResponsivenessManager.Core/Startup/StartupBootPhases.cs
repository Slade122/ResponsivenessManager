using System.Text.RegularExpressions;

namespace ResponsivenessManager.Core.Startup;

public sealed record StartupPhaseProcess(string ProcessId, string Name, double? CpuMilliseconds, long? ReadBytes, long? WriteBytes);
public sealed record StartupPhaseStep(string Name, string Source, double StartSeconds, double EndSeconds, int? ReportedLaunchPid = null)
{
    public double? OriginalStartSeconds { get; init; }
    public double? OriginalEndSeconds { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsExplorerWork => Source == StartupBootSteps.ShellSource;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsDriverMapping => Source == StartupBootSteps.LoaderSource;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsExplorerLaunch => IsExplorerWork &&
        (Name.StartsWith("Run key launch: ", StringComparison.Ordinal) ||
         Name.StartsWith("Run key job launch: ", StringComparison.Ordinal) ||
         Name.StartsWith("Startup folder launch: ", StringComparison.Ordinal));
}

public sealed record StartupBootPhase
{
    public required string Key { get; init; }
    public required string Name { get; init; }
    public string Detail { get; init; } = "";
    public double StartSeconds { get; init; }
    public double EndSeconds { get; init; }
    public string StartEvidence { get; init; } = "";
    public string EndEvidence { get; init; } = "";
    public bool UserWait { get; init; }
    public bool WaitMerged { get; init; }
    public bool OpenEnded { get; init; }
    public bool EndEstimated { get; init; }
    public double? CpuPercent { get; init; }
    public double? DiskActivePercent { get; init; }
    public long? HardFaultBytes { get; init; }
    public StartupPhaseProcess[] TopProcesses { get; init; } = [];
    public StartupPhaseStep[] Steps { get; init; } = [];
}

/// <summary>Windows-reported boot timings mapped into trace seconds; Event 100 excludes sign-in wait, so it is added back.</summary>
internal sealed record StartupBootReport(double MainPathEndSeconds, double PostBootEndSeconds);

internal readonly record struct StartupPhaseBoundary(string Key, double Start, string Evidence);

/// <summary>Turns ordered trace events into phase boundaries; holds no measurement state.</summary>
internal sealed class StartupBootSegmenter
{
    private readonly double? logonOffset;
    private readonly List<StartupPhaseBoundary> boundaries = [new("kernel", 0, "Trace start (observed before sessions)")];
    private int? targetSession;
    private int winlogonProcess = -1;
    private int explorerProcess = -1;
    private bool logonHandled;

    public StartupBootSegmenter(double? logonOffset, int? logonSession)
    {
        this.logonOffset = logonOffset;
        targetSession = logonSession;
    }

    public IReadOnlyList<StartupPhaseBoundary> Boundaries => boundaries;
    public StartupPhaseBoundary Current => boundaries[^1];
    public bool WinlogonMarkersPresent { get; private set; }
    public bool LogonIgnored { get; private set; }
    public double? WindowsIdleOffset { get; private set; }

    /// <summary>Returns true when the event opened a new phase. Equal timestamps resolve in event order.</summary>
    public bool Advance(StartupCaptureTraceEvent item, int? emitterSession)
    {
        var began = false;
        if (!logonHandled && logonOffset is { } logon && item.OffsetSeconds >= logon && Current.Key is "winlogon" or "credentials")
        {
            logonHandled = true;
            if (logon >= Current.Start) began = Begin("logon", logon, "Sign-in recorded (LocalSessionManager event 21)");
            else LogonIgnored = true;
        }
        else if (!logonHandled && logonOffset is { } passed && item.OffsetSeconds >= passed && Current.Key is "logon" or "explorer" or "post")
            logonHandled = true;

        if (item.Kind == StartupCaptureEventKind.ProcessStart && !item.PresentAtTraceStart)
        {
            var name = Path.GetFileName(string.IsNullOrWhiteSpace(item.Image) ? item.ImageFileHint : item.Image);
            if (Current.Key == "kernel" && name.Equals("smss.exe", StringComparison.OrdinalIgnoreCase))
                return Begin("session", item.OffsetSeconds, $"smss.exe started (PID {item.ProcessId})") | began;
            if (Current.Key == "session" && item.SessionId > 0 && (targetSession is null || item.SessionId == targetSession) &&
                name.Equals("winlogon.exe", StringComparison.OrdinalIgnoreCase))
            {
                winlogonProcess = item.ProcessId;
                targetSession ??= item.SessionId;
                return Begin("winlogon", item.OffsetSeconds, $"winlogon.exe started (PID {item.ProcessId}, session {item.SessionId})") | began;
            }
            if (Current.Key is "winlogon" or "credentials" or "logon" && item.SessionId > 0 && item.SessionId == targetSession &&
                name.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase))
            {
                explorerProcess = item.ProcessId;
                return Begin("explorer", item.OffsetSeconds, $"explorer.exe started (PID {item.ProcessId})") | began;
            }
            return began;
        }
        if (item.Kind != StartupCaptureEventKind.BootMarker) return began;
        if (item.Image == StartupBootSteps.WinlogonSource && item.ProcessId == winlogonProcess)
        {
            WinlogonMarkersPresent = true;
            if (item.State == StartupBootSteps.CredentialsStart && Current.Key == "winlogon")
                return Begin("credentials", item.OffsetSeconds, "Credential request started (Winlogon 203)") | began;
            if (item.State == StartupBootSteps.CredentialsStart + 1 && Current.Key == "credentials")
                return Begin("logon", item.OffsetSeconds, "Credential request finished (Winlogon 204)") | began;
        }
        else if (item.Image == StartupBootSteps.ShellSource && item.State == StartupBootSteps.DesktopReady && Current.Key == "explorer" &&
            (item.ProcessId == explorerProcess || (emitterSession is { } session && session == targetSession)))
            return Begin("post", item.OffsetSeconds, "Desktop ready (Shell-Core 27231)") | began;
        else if (item.Image == StartupBootSteps.PerfTrackSource && StartupBootSteps.IsWindowsIdle(item.State) &&
            Current.Key is "explorer" or "post" && WindowsIdleOffset is null)
            WindowsIdleOffset = item.OffsetSeconds;
        return began;
    }

    private bool Begin(string key, double offset, string evidence)
    {
        boundaries.Add(new(key, Math.Max(Current.Start, offset), evidence));
        return true;
    }
}

/// <summary>Pairs start/stop boot markers by correlation id, then label, then thread; ambiguous pairs stay unmatched.</summary>
internal sealed class StartupBootSteps
{
    internal const string WinlogonSource = "Winlogon";
    internal const string ShellSource = "Shell-Core";
    internal const string SmssSource = "Session Manager";
    internal const string PnpSource = "Plug and Play";
    internal const string ProfilesSource = "User Profiles";
    internal const string PolicySource = "Group Policy";
    internal const string TasksSource = "Task Scheduler";
    internal const string PerfTrackSource = "PerfTrack";
    internal const string LoaderSource = "Kernel image loader";
    internal const int CredentialsStart = 203;
    internal const int DesktopReady = 27231;
    private const int MaximumSteps = 5000;
    private const int MaximumOpen = 4096;

    internal static readonly IReadOnlyDictionary<Guid, string> Providers = new Dictionary<Guid, string>
    {
        [new("dbe9b383-7cf3-4331-91cc-a3cb16a3b538")] = WinlogonSource,
        [new("30336ed4-e327-447c-9de0-51b652c86108")] = ShellSource,
        [new("43e63da5-41d1-4fbf-aded-1bbed98fdd1d")] = SmssSource,
        [new("9c205a39-1250-487d-abd7-e831c6290539")] = PnpSource,
        [new("89b1e9f0-5aff-44a6-9b44-0a07a7ce5845")] = ProfilesSource,
        [new("aea1b4fa-97d1-45f2-a64c-4d69fffd92c9")] = PolicySource,
        [new("de7b24ea-73c8-4a09-985d-5bdadcfa9017")] = TasksSource,
        [new("030f2f57-abd0-4427-bcf1-3a3587d7dc7d")] = PerfTrackSource
    };

    private static readonly Dictionary<(string Source, int Start), (int Stop, string Label)> Definitions = Build(
        (WinlogonSource, 1, "Authenticate user"), (WinlogonSource, 9, "Run userinit shell commands"),
        (WinlogonSource, 11, "Themes before sign-in"), (WinlogonSource, 13, "Themes after sign-in"),
        (WinlogonSource, 67, "DWM sign-in notification"), (WinlogonSource, 103, "Start LogonUI"),
        (WinlogonSource, CredentialsStart, "Credential request"), (WinlogonSource, 805, "Winlogon notification"),
        (ShellSource, 9601, "Explorer initialization"), (ShellSource, 9648, "Explorer startup step"),
        (ShellSource, 9650, "Explorer startup serialization wait"), (ShellSource, 9652, "Explorer parallel startup step"),
        (ShellSource, 9701, "Process RunOnceEx"), (ShellSource, 9703, "Process RunOnce"),
        (ShellSource, 9705, "Enumerate Run key"), (ShellSource, 9707, "Run key launch"), (ShellSource, 9709, "Run key job launch"),
        (ShellSource, 9711, "Startup folder launch"), (ShellSource, 27230, "Explorer start to desktop ready"),
        (ShellSource, 62170, "Sign-in task"),
        (SmssSource, 23, "Load subsystem"),
        (PnpSource, 200, "Boot-start drivers"), (PnpSource, 202, "System-start drivers"),
        (PnpSource, 205, "Early launch antimalware driver"), (PnpSource, 207, "Early launch antimalware initialization"),
        (PnpSource, 210, "Init boot driver"), (PnpSource, 212, "Load driver"), (PnpSource, 226, "Driver init routine"),
        (ProfilesSource, 3009, "Load user profile"),
        (TasksSource, 200, "Task action"))
        .Concat(new Dictionary<(string, int), (int, string)>
        {
            [(PnpSource, 216)] = (218, "Start device"),
            [(PnpSource, 220)] = (222, "Enumerate devices"),
            [(TasksSource, 100)] = (102, "Task"),
            [(PolicySource, 4000)] = (8000, "Computer policy"),
            [(PolicySource, 4001)] = (8001, "User policy"),
            [(PolicySource, 4016)] = (5016, "Policy extension")
        }).ToDictionary(item => item.Key, item => item.Value);

    private static readonly Dictionary<(string Source, int Stop), int> Stops =
        Definitions.ToDictionary(item => (item.Key.Source, item.Value.Stop), item => item.Key.Start);

    private readonly List<StartupPhaseStep> steps = [];
    private readonly Dictionary<string, (double Start, string Label, string Prefix, string Name, int Process)> open = new(StringComparer.Ordinal);

    public IReadOnlyList<StartupPhaseStep> Steps => steps;
    public bool Limited { get; private set; }
    public int Unmatched { get; private set; }
    public bool PnpMarkerSeen { get; private set; }

    internal static bool IsWindowsIdle(int id) => id is 1103 or 1104 or 1105;

    internal static bool ReportsShellLaunchPid(string source, int id) => source == ShellSource && id is 9708 or 9710;

    internal static bool IsMarker(Guid provider, int id) =>
        Providers.TryGetValue(provider, out var source) &&
        (Definitions.ContainsKey((source, id)) || Stops.ContainsKey((source, id)) ||
         (source == PerfTrackSource && IsWindowsIdle(id)));

    public void Record(StartupCaptureTraceEvent item)
    {
        if (item.Kind == StartupCaptureEventKind.ImageLoad)
        {
            if (!item.PresentAtTraceStart && item.ProcessId is 0 or 4 && item.Image.EndsWith(".sys", StringComparison.OrdinalIgnoreCase))
                Add(new($"Driver image mapped: {Path.GetFileName(item.Image)}", LoaderSource, item.OffsetSeconds, item.OffsetSeconds));
            return;
        }
        if (item.Image == PnpSource) PnpMarkerSeen = true;
        if (Definitions.TryGetValue((item.Image, item.State), out var definition))
        {
            var prefix = $"{item.Image}|{item.State}|";
            var key = prefix + Correlation(item);
            if (!open.ContainsKey(key) && open.Count >= MaximumOpen) { Limited = true; return; }
            if (open.ContainsKey(key)) Unmatched++;
            open[key] = (item.OffsetSeconds, string.IsNullOrWhiteSpace(item.Name) ? definition.Label : $"{definition.Label}: {item.Name}",
                prefix, item.Name, item.ProcessId);
            return;
        }
        if (!Stops.TryGetValue((item.Image, item.State), out var start)) return;
        var startPrefix = $"{item.Image}|{start}|";
        string? match = null;
        foreach (var candidate in new[] { item.Correlation, item.Name, $"T{item.ThreadId}" })
            if (!string.IsNullOrWhiteSpace(candidate) && open.ContainsKey(startPrefix + candidate)) { match = startPrefix + candidate; break; }
        if (match is null)
        {
            var candidates = open.Where(pair => pair.Value.Prefix == startPrefix && pair.Value.Process == item.ProcessId &&
                (string.IsNullOrWhiteSpace(item.Name) || string.IsNullOrWhiteSpace(pair.Value.Name) ||
                    string.Equals(item.Name, pair.Value.Name, StringComparison.OrdinalIgnoreCase)))
                .Take(2).Select(pair => pair.Key).ToArray();
            if (candidates.Length != 1) { Unmatched++; return; }
            match = candidates[0];
        }
        open.Remove(match, out var opened);
        var launchPid = ReportsShellLaunchPid(item.Image, item.State) && item.RelatedProcessId > 0
            ? (int?)item.RelatedProcessId : null;
        Add(new(opened.Label, item.Image, opened.Start, Math.Max(opened.Start, item.OffsetSeconds), launchPid));
    }

    private void Add(StartupPhaseStep step)
    {
        if (steps.Count >= MaximumSteps) { Limited = true; return; }
        steps.Add(step);
    }

    private static string Correlation(StartupCaptureTraceEvent item) =>
        !string.IsNullOrWhiteSpace(item.Correlation) ? item.Correlation
        : !string.IsNullOrWhiteSpace(item.Name) ? item.Name
        : $"T{item.ThreadId}";

    private static Dictionary<(string, int), (int, string)> Build(params (string Source, int Start, string Label)[] items) =>
        items.ToDictionary(item => (item.Source, item.Start), item => (item.Start + 1, item.Label));
}

/// <summary>Accumulates per-phase CPU samples and disk bytes by integer process index.</summary>
internal sealed class StartupBootPhaseAccumulator
{
    private readonly List<Bucket> phases = [];
    private readonly List<Dictionary<int, Counters>?> seconds = [];
    private readonly List<long> secondActive = [];
    private int secondBase;
    private bool tracking;
    private int cachedSecond = int.MinValue;
    private Dictionary<int, Counters>? cachedOwners;

    public void Begin(string key, double start)
    {
        phases.Add(new Bucket());
        seconds.Clear();
        secondActive.Clear();
        cachedSecond = int.MinValue;
        cachedOwners = null;
        tracking = key is "explorer" or "post";
        secondBase = (int)Math.Floor(start);
    }

    public void Sample(double offset, bool active, int owner)
    {
        if (phases.Count == 0) return;
        var phase = phases[^1];
        if (active) phase.Active++;
        if (owner >= 0) phase.Get(owner).Samples++;
        if (!tracking) return;
        var index = SecondIndex(offset);
        if (index < 0) return;
        if (active) secondActive[index]++;
        if (owner >= 0) SecondCounters(index, owner).Samples++;
    }

    public void Disk(double offset, int owner, bool write, long bytes)
    {
        if (bytes <= 0 || owner < 0 || phases.Count == 0) return;
        phases[^1].Get(owner).Add(write, bytes);
        if (!tracking) return;
        var index = SecondIndex(offset);
        if (index >= 0) SecondCounters(index, owner).Add(write, bytes);
    }

    public (Dictionary<int, Counters> Processes, long Active) Totals(int phase) => (phases[phase].Processes, phases[phase].Active);

    /// <summary>Totals for the last phase up to (not including) the second containing <paramref name="end"/>.</summary>
    public (Dictionary<int, Counters> Processes, long Active) ClipLast(double end, CancellationToken cancellationToken)
    {
        var limit = Math.Min(seconds.Count, (int)Math.Floor(end) - secondBase);
        var processes = new Dictionary<int, Counters>();
        long active = 0;
        for (var index = 0; index < limit; index++)
        {
            if ((index & 63) == 0) cancellationToken.ThrowIfCancellationRequested();
            active += secondActive[index];
            if (seconds[index] is not { } owners) continue;
            foreach (var (id, counters) in owners)
            {
                if (!processes.TryGetValue(id, out var total)) processes[id] = total = new Counters();
                total.Samples += counters.Samples;
                total.ReadBytes += counters.ReadBytes;
                total.WriteBytes += counters.WriteBytes;
            }
        }
        return (processes, active);
    }

    private int SecondIndex(double offset)
    {
        var index = (int)Math.Floor(offset) - secondBase;
        if (index < 0 || index > StartupCaptureAnalyzer.MaximumDurationSeconds) return -1;
        while (seconds.Count <= index) { seconds.Add(null); secondActive.Add(0); }
        return index;
    }

    private Counters SecondCounters(int index, int owner)
    {
        if (index != cachedSecond)
        {
            cachedOwners = seconds[index] ??= [];
            cachedSecond = index;
        }
        if (!cachedOwners!.TryGetValue(owner, out var counters)) cachedOwners[owner] = counters = new Counters();
        return counters;
    }

    private sealed class Bucket
    {
        public long Active;
        public Dictionary<int, Counters> Processes { get; } = [];

        public Counters Get(int id)
        {
            if (!Processes.TryGetValue(id, out var counters)) Processes[id] = counters = new Counters();
            return counters;
        }
    }

    internal sealed class Counters
    {
        public long Samples;
        public long ReadBytes;
        public long WriteBytes;
        public long Bytes => ReadBytes + WriteBytes;

        public void Add(bool write, long bytes)
        {
            if (write) WriteBytes += bytes;
            else ReadBytes += bytes;
        }
    }
}

/// <summary>Chooses where the last, open phase ends: Windows idle marker, Windows boot report, low-activity estimate, capture end.</summary>
internal static class StartupBootEndPolicy
{
    internal static (double End, string Evidence, bool Estimated, bool Open) Resolve(
        double start, double duration, double? windowsIdle, StartupBootReport? report, double? explorerStart, Func<double, double?> idleAfter)
    {
        if (windowsIdle is { } idle && idle > start && idle <= duration)
            return (idle, "Windows marked startup idle (PerfTrack)", false, false);
        if (report is { } windows && explorerStart is { } explorer &&
            windows.MainPathEndSeconds >= explorer - 15 && windows.MainPathEndSeconds <= explorer + 60 &&
            windows.PostBootEndSeconds > start && windows.PostBootEndSeconds <= duration)
            return (windows.PostBootEndSeconds, "Windows boot report end (Diagnostics-Performance event 100)", false, false);
        if (idleAfter(start) is { } settle && settle > start)
            return (settle, "Low activity first observed: 10 s under 20% CPU and disk (estimate)", true, false);
        return (duration, "Capture end", false, true);
    }
}

internal sealed partial class StartupBootPhaseTracker
{
    internal static readonly Dictionary<string, (string Name, string Detail)> PhaseNames = new(StringComparer.Ordinal)
    {
        ["kernel"] = ("Starting Windows", "Kernel init: trace start to smss.exe"),
        ["session"] = ("Preparing Windows", "Session init: smss.exe to winlogon.exe"),
        ["winlogon"] = ("Preparing sign-in", "Winlogon init: winlogon.exe to the credential request"),
        ["credentials"] = ("Waiting for sign-in", "Winlogon RequestCredentials 203 to 204; time at the sign-in screen, not a Windows delay"),
        ["logon"] = ("Signing you in", "Credential request finished to explorer.exe start"),
        ["explorer"] = ("Starting desktop", "explorer.exe start to desktop ready (Shell-Core 27231)"),
        ["post"] = ("Background startup", "Desktop ready until startup activity settles")
    };

    private readonly StartupBootSegmenter segmenter;
    private readonly StartupBootSteps stepRecorder = new();
    private readonly StartupBootPhaseAccumulator accumulator = new();

    public StartupBootPhaseTracker(double? logonOffset, int? logonSession)
    {
        segmenter = new StartupBootSegmenter(logonOffset, logonSession);
        accumulator.Begin("kernel", 0);
    }

    public bool MarkersPresent => segmenter.WinlogonMarkersPresent;
    public bool LogonIgnored => segmenter.LogonIgnored;
    public bool StepsLimited => stepRecorder.Limited;
    public int StepsUnmatched => stepRecorder.Unmatched;
    public bool PnpMarkerSeen => stepRecorder.PnpMarkerSeen;

    internal static bool IsMarker(Guid provider, int id) => StartupBootSteps.IsMarker(provider, id);

    public void Advance(StartupCaptureTraceEvent item, int? emitterSession = null)
    {
        if (item.Kind is StartupCaptureEventKind.BootMarker or StartupCaptureEventKind.ImageLoad) stepRecorder.Record(item);
        if (segmenter.Advance(item, emitterSession)) accumulator.Begin(segmenter.Current.Key, segmenter.Current.Start);
    }

    public void Sample(double offset, bool active, int owner) => accumulator.Sample(offset, active, owner);

    public void Disk(double offset, int owner, bool write, long bytes) => accumulator.Disk(offset, owner, write, bytes);

    public StartupBootPhase[] Build(
        double duration,
        Func<double, double?> idleAfter,
        StartupBootReport? report,
        double? samplingInterval,
        int processorCount,
        double samplingValidFrom,
        bool cpuValid,
        bool diskBytesValid,
        Func<double, double, double>? diskActive,
        IReadOnlyList<StartupHardFaultCost>? hardFaults,
        IReadOnlyList<StartupServiceTransition> services,
        Func<int, (string Id, string Image, string CommandLine)> describe,
        CancellationToken cancellationToken = default)
    {
        var segments = segmenter.Boundaries;
        if (segments.Count < 2) return [];
        var allSteps = stepRecorder.Steps.Concat(ServiceSteps(services)).ToArray();
        var explorerStart = segments.Where(segment => segment.Key == "explorer").Select(segment => (double?)segment.Start).FirstOrDefault();
        var result = new List<StartupBootPhase>(segments.Count);
        for (var index = 0; index < segments.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var segment = segments[index];
            var last = index == segments.Count - 1;
            var (name, detail) = PhaseNames[segment.Key];
            var (processes, active) = accumulator.Totals(index);
            double end;
            string endEvidence;
            bool estimated = false, open = false;
            if (!last)
            {
                end = segments[index + 1].Start;
                endEvidence = segments[index + 1].Evidence;
            }
            else if (segment.Key is "explorer" or "post")
            {
                (end, endEvidence, estimated, open) = StartupBootEndPolicy.Resolve(segment.Start, duration, segmenter.WindowsIdleOffset,
                    report, explorerStart, idleAfter);
                if (!open)
                {
                    (processes, active) = accumulator.ClipLast(end, cancellationToken);
                    if (segment.Key == "explorer") (name, detail) = ("Starting desktop + background", "explorer.exe start until startup activity settles; desktop-ready marker not recorded");
                }
            }
            else
            {
                (end, endEvidence, open) = (duration, "Capture end", true);
            }
            if (end <= segment.Start) continue;
            var merged = segment.Key == "winlogon" && !MarkersPresent && index + 1 < segments.Count && segments[index + 1].Key == "logon";
            if (merged)
                (name, detail) = ("Preparing sign-in + waiting", "winlogon.exe start to sign-in; waiting time not separated (Winlogon markers not recorded)");
            var span = end - segment.Start;
            var cpuKnown = cpuValid && samplingInterval is not null && segment.Start >= samplingValidFrom && processorCount > 0;
            var top = processes
                .Select(item => (Id: item.Key, item.Value, Cpu: cpuKnown ? item.Value.Samples * samplingInterval!.Value : (double?)null))
                .ToArray();
            var chosen = top.OrderByDescending(item => item.Cpu ?? 0).ThenByDescending(item => item.Value.Bytes).Take(5)
                .Concat(diskBytesValid ? top.OrderByDescending(item => item.Value.Bytes).Take(3) : [])
                .Where(item => item.Cpu > 0 || (diskBytesValid && item.Value.Bytes > 0))
                .DistinctBy(item => item.Id)
                .OrderByDescending(item => item.Cpu ?? 0).ThenByDescending(item => item.Value.Bytes)
                .Select(item =>
                {
                    var (id, image, command) = describe(item.Id);
                    return new StartupPhaseProcess(id, ProcessName(image, command, id), item.Cpu,
                        diskBytesValid ? item.Value.ReadBytes : null, diskBytesValid ? item.Value.WriteBytes : null);
                }).ToArray();
            var start = segment.Start;
            result.Add(new StartupBootPhase
            {
                Key = segment.Key,
                Name = name,
                Detail = detail,
                StartSeconds = start,
                EndSeconds = end,
                StartEvidence = segment.Evidence,
                EndEvidence = endEvidence,
                UserWait = segment.Key == "credentials",
                WaitMerged = merged,
                OpenEnded = open,
                EndEstimated = estimated,
                CpuPercent = cpuKnown && span > 0
                    ? Math.Clamp(active * samplingInterval!.Value / (span * 1000 * processorCount) * 100, 0, 100) : null,
                DiskActivePercent = diskActive is null || span <= 0 ? null : diskActive(start, end),
                HardFaultBytes = hardFaults?.Where(fault => fault.EndSeconds >= start && fault.EndSeconds < end)
                    .Sum(fault => Math.Max(0, fault.Bytes)),
                TopProcesses = chosen,
                Steps = allSteps.Where(step => step.StartSeconds < end &&
                        (step.EndSeconds > start || (step.EndSeconds == start && step.StartSeconds == start)))
                    .Select(step => step with
                    {
                        StartSeconds = Math.Max(start, step.StartSeconds),
                        EndSeconds = Math.Min(end, step.EndSeconds),
                        OriginalStartSeconds = step.StartSeconds < start ? step.StartSeconds : null,
                        OriginalEndSeconds = step.EndSeconds > end ? step.EndSeconds : null
                    })
                    .OrderBy(step => step.StartSeconds).ThenBy(step => step.Source, StringComparer.Ordinal)
                    .ThenBy(step => step.Name, StringComparer.Ordinal).ToArray()
            });
        }
        return result.ToArray();
    }

    internal static string ProcessName(string image, string commandLine, string lifetimeId = "")
    {
        var file = Path.GetFileName(image);
        if (string.IsNullOrWhiteSpace(file))
            file = lifetimeId.Split('@')[0] switch { "4" => "System", "" => "Unknown process", var pid => $"PID {pid}" };
        if (!file.Equals("svchost.exe", StringComparison.OrdinalIgnoreCase)) return file;
        var service = SvchostService().Match(commandLine);
        if (service.Success) return $"{file} ({service.Groups[1].Value})";
        var group = SvchostGroup().Match(commandLine);
        return group.Success ? $"{file} ({group.Groups[1].Value})" : file;
    }

    private static IEnumerable<StartupPhaseStep> ServiceSteps(IReadOnlyList<StartupServiceTransition> services)
    {
        foreach (var group in services.GroupBy(item => item.Service, StringComparer.OrdinalIgnoreCase))
        {
            double? pending = null;
            foreach (var transition in group.OrderBy(item => item.OffsetSeconds))
            {
                if (transition.State == 2 && pending is null) pending = transition.OffsetSeconds;
                else if (transition.State == 4 && pending is { } start)
                {
                    yield return new($"Service start: {group.Key}", "Service Control Manager", start, transition.OffsetSeconds);
                    break;
                }
                else if (transition.State is 1 or 3) pending = null;
            }
        }
    }

    [GeneratedRegex(@"(?:^|\s)-s\s+(\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex SvchostService();

    [GeneratedRegex(@"(?:^|\s)-k\s+(\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex SvchostGroup();
}
