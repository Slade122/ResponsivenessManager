using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;

namespace ResponsivenessManager.Core.Startup;

internal sealed record StartupCaptureTraceReadResult(
    StartupCaptureTraceData Trace,
    DateTime StartedUtc,
    DateTime EndedUtc,
    string[] Warnings,
    StartupEventStore Events) : IDisposable
{
    public void Dispose() => Events.Dispose();
}

/// <summary>Kernel sources configured by the archived WPR profile; null members fall back to observed events.</summary>
internal sealed record StartupCaptureSources(bool HardFaults, bool Scheduler)
{
    public static StartupCaptureSources? FromProfile(string profilePath, string profileName)
    {
        try
        {
            if (!File.Exists(profilePath)) return null;
            var document = System.Xml.Linq.XDocument.Load(profilePath);
            var profile = document.Descendants("Profile").FirstOrDefault(item =>
                (string?)item.Attribute("Id") is { } id && (id == profileName || id.StartsWith(profileName + ".", StringComparison.Ordinal)));
            if (profile is null) return null;
            var providers = profile.Descendants("SystemProviderId").Select(item => (string?)item.Attribute("Value")).ToHashSet(StringComparer.Ordinal);
            var keywords = document.Descendants("SystemProvider").Where(item => providers.Contains((string?)item.Attribute("Id")))
                .SelectMany(item => item.Descendants("Keyword")).Select(item => (string?)item.Attribute("Value"))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            return new(keywords.Contains("HardFaults"), keywords.Contains("CSwitch") && keywords.Contains("ReadyThread"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return null;
        }
    }
}

internal static class StartupCaptureTraceReader
{
    public static StartupCaptureTraceReadResult Read(string path, int analysisLimitSeconds, CancellationToken cancellationToken,
        StartupCaptureSources? sources = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))
            ?? throw new InvalidDataException("The startup trace directory is unavailable.");
        var events = new StartupEventStore(directory);
        try
        {
            return ReadCore(path, analysisLimitSeconds, events, sources, cancellationToken);
        }
        catch
        {
            events.Dispose();
            throw;
        }
    }

    private static StartupCaptureTraceReadResult ReadCore(string path, int analysisLimitSeconds,
        StartupEventStore events, StartupCaptureSources? sources, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var eventCount = 0;
        var profileTimeInterval = 0;
        var intervalMetadataSeen = false;
        var intervalMetadataChanged = false;
        var intervalValidFromSeconds = 0d;
        var fileNames = new StartupFileNameIndex();
        var servicesProvider = new Guid("0063715b-eeda-4007-9429-ad526f62696e");
        var invalidServiceEvent = false;
        void CheckLimit(TraceEvent data)
        {
            if (data.TimeStampRelativeMSec > analysisLimitSeconds * 1000d)
                throw new AnalysisWindowCompleteException();
        }
        // CollectionStart is a rundown of the interval already in force; SetInterval is a change at that moment.
        void RecordProfileTimeInterval(SampledProfileIntervalTraceData data, bool rundown)
        {
            CheckLimit(data);
            if (data.SampleSource != 0)
                return;
            if (data.NewInterval <= 0)
            {
                intervalMetadataChanged = true;
                return;
            }
            if (intervalMetadataSeen && profileTimeInterval != data.NewInterval)
                intervalMetadataChanged = true;
            if (!intervalMetadataSeen)
                intervalValidFromSeconds = rundown || data.OldInterval == data.NewInterval ? 0 : Math.Max(0, data.TimeStampRelativeMSec / 1000);
            profileTimeInterval = data.NewInterval;
            intervalMetadataSeen = true;
        }

        using var source = new ETWTraceEventSource(path);
        source.AllEvents += _ =>
        {
            if ((++eventCount & 4095) == 0 && cancellationToken.IsCancellationRequested)
                source.StopProcessing();
        };
        var kernel = source.Kernel;
        void RecordFileName(FileIONameTraceData data)
        {
            CheckLimit(data);
            fileNames.Add(data.FileKey, data.FileName);
        }
        kernel.FileIOName += RecordFileName;
        kernel.FileIOFileCreate += RecordFileName;
        kernel.FileIOFileRundown += RecordFileName;
        kernel.ProcessStart += data =>
        {
            CheckLimit(data);
            events.Add(new StartupCaptureTraceEvent
            {
                Kind = StartupCaptureEventKind.ProcessStart,
                OffsetSeconds = data.TimeStampRelativeMSec / 1000,
                ProcessId = data.ProcessID,
                ParentProcessId = data.ParentID,
                SessionId = data.SessionID,
                Image = ResolveImage(data.ImageFileName, data.CommandLine, data.KernelImageFileName),
                ImageFileHint = data.ImageFileName ?? data.KernelImageFileName ?? "",
                CommandLine = Bound(data.CommandLine, 32_768),
                CommandLineTruncated = data.CommandLine is { Length: > 32_768 },
                UserSid = ReadSid(data),
                PresentAtTraceStart = false
            });
        };
        kernel.ProcessDCStart += data =>
        {
            CheckLimit(data);
            events.Add(new StartupCaptureTraceEvent
            {
                Kind = StartupCaptureEventKind.ProcessStart,
                OffsetSeconds = Math.Max(0, data.TimeStampRelativeMSec / 1000),
                ProcessId = data.ProcessID,
                ParentProcessId = data.ParentID,
                SessionId = data.SessionID,
                Image = ResolveImage(data.ImageFileName, data.CommandLine, data.KernelImageFileName),
                ImageFileHint = data.ImageFileName ?? data.KernelImageFileName ?? "",
                CommandLine = Bound(data.CommandLine, 32_768),
                CommandLineTruncated = data.CommandLine is { Length: > 32_768 },
                UserSid = ReadSid(data),
                PresentAtTraceStart = true
            });
        };
        kernel.ProcessStop += data =>
        {
            CheckLimit(data);
            events.Add(new StartupCaptureTraceEvent
            {
                Kind = StartupCaptureEventKind.ProcessEnd,
                OffsetSeconds = data.TimeStampRelativeMSec / 1000,
                ProcessId = data.ProcessID
            });
        };
        kernel.ThreadStart += data =>
        {
            CheckLimit(data);
            events.Add(new StartupCaptureTraceEvent
            {
                Kind = StartupCaptureEventKind.ThreadStart,
                OffsetSeconds = data.TimeStampRelativeMSec / 1000,
                ProcessId = data.ProcessID,
                ThreadId = data.ThreadID
            });
        };
        kernel.ThreadDCStart += data =>
        {
            CheckLimit(data);
            events.Add(new StartupCaptureTraceEvent
            {
                Kind = StartupCaptureEventKind.ThreadStart,
                OffsetSeconds = Math.Max(0, data.TimeStampRelativeMSec / 1000),
                ProcessId = data.ProcessID,
                ThreadId = data.ThreadID, PresentAtTraceStart = true
            });
        };
        kernel.ThreadStop += data =>
        {
            CheckLimit(data);
            events.Add(new StartupCaptureTraceEvent
            {
                Kind = StartupCaptureEventKind.ThreadEnd,
                OffsetSeconds = data.TimeStampRelativeMSec / 1000,
                ProcessId = data.ProcessID,
                ThreadId = data.ThreadID
            });
        };
        kernel.ImageLoad += data => AddImageLoad(data, false);
        kernel.ImageDCStart += data => AddImageLoad(data, true);
        kernel.PerfInfoCollectionStart += data => RecordProfileTimeInterval(data, true);
        kernel.PerfInfoSetInterval += data => RecordProfileTimeInterval(data, false);
        kernel.PerfInfoSample += data =>
        {
            CheckLimit(data);
            events.Add(new StartupCaptureTraceEvent
            {
                Kind = StartupCaptureEventKind.Sample,
                OffsetSeconds = data.TimeStampRelativeMSec / 1000,
                ProcessId = data.ProcessID,
                ThreadId = data.ThreadID,
                ProcessorNumber = data.ProcessorNumber,
                ExecutingDpc = data.ExecutingDPC,
                ExecutingIsr = data.ExecutingISR
            });
        };
        kernel.DiskIOReadInit += data => AddDiskInitEvent(data);
        kernel.DiskIOWriteInit += data => AddDiskInitEvent(data);
        kernel.DiskIORead += data => AddDiskEvent(data, false);
        kernel.DiskIOWrite += data => AddDiskEvent(data, true);
        kernel.ThreadCSwitch += data =>
        {
            CheckLimit(data);
            events.Add(new StartupCaptureTraceEvent
            {
                Kind = StartupCaptureEventKind.ContextSwitch, OffsetSeconds = data.TimeStampRelativeMSec / 1000,
                ThreadId = data.OldThreadID, RelatedThreadId = data.NewThreadID,
                ProcessId = data.OldProcessID, RelatedProcessId = data.NewProcessID,
                State = (int)data.OldThreadState, Name = data.OldThreadWaitReason.ToString()
            });
        };
        kernel.DispatcherReadyThread += data =>
        {
            CheckLimit(data);
            events.Add(new StartupCaptureTraceEvent
            {
                Kind = StartupCaptureEventKind.ReadyThread, OffsetSeconds = data.TimeStampRelativeMSec / 1000,
                ThreadId = data.AwakenedThreadID, RelatedThreadId = data.ThreadID,
                ProcessId = data.AwakenedProcessID, RelatedProcessId = data.ProcessID
            });
        };
        kernel.MemoryHardFault += data =>
        {
            CheckLimit(data);
            if (!double.IsFinite(data.ElapsedTimeMSec) || data.ElapsedTimeMSec < 0) return;
            events.Add(new StartupCaptureTraceEvent
            {
                Kind = StartupCaptureEventKind.HardFault, OffsetSeconds = data.TimeStampRelativeMSec / 1000,
                ProcessId = data.ProcessID, ThreadId = data.ThreadID, DurationMilliseconds = data.ElapsedTimeMSec,
                TransferBytes = Math.Max(0, data.ByteCount), Name = Bound(data.FileName, 1024), RequestId = data.FileKey
            });
        };
        source.Dynamic.All += data =>
        {
            if (StartupBootPhaseTracker.IsMarker(data.ProviderGuid, (int)data.ID))
            {
                CheckLimit(data);
                var markerSource = StartupBootSteps.Providers[data.ProviderGuid];
                var launchPid = StartupBootSteps.ReportsShellLaunchPid(markerSource, (int)data.ID) &&
                    int.TryParse(data.PayloadByName("PID")?.ToString(), out var pid) ? pid : 0;
                events.Add(new StartupCaptureTraceEvent
                {
                    Kind = StartupCaptureEventKind.BootMarker, OffsetSeconds = data.TimeStampRelativeMSec / 1000,
                    ProcessId = data.ProcessID, ThreadId = data.ThreadID, State = (int)data.ID,
                    Image = markerSource, RelatedProcessId = launchPid,
                    Name = Bound(MarkerLabel(data), 256),
                    Correlation = Bound(MarkerCorrelation(data), 64)
                });
                return;
            }
            if (data.ProviderGuid != servicesProvider || (int)data.ID != 105) return;
            CheckLimit(data);
            if (!data.PayloadNames.Contains("ServiceName") || !data.PayloadNames.Contains("PID") || !data.PayloadNames.Contains("CurrentState"))
            { invalidServiceEvent = true; return; }
            var service = data.PayloadByName("ServiceName")?.ToString();
            if (string.IsNullOrWhiteSpace(service) || !int.TryParse(data.PayloadByName("PID")?.ToString(), out var servicePid) ||
                servicePid < 0 || !int.TryParse(data.PayloadByName("CurrentState")?.ToString(), out var serviceState) || serviceState is < 1 or > 7)
            { invalidServiceEvent = true; return; }
            events.Add(new StartupCaptureTraceEvent
            {
                Kind = StartupCaptureEventKind.ServiceTransition, OffsetSeconds = data.TimeStampRelativeMSec / 1000,
                ProcessId = servicePid,
                State = serviceState, Name = Bound(service, 512)
            });
        };

        void AddDiskEvent(DiskIOTraceData data, bool isWrite)
        {
            CheckLimit(data);
            events.Add(new StartupCaptureTraceEvent
            {
                Kind = StartupCaptureEventKind.DiskIo,
                OffsetSeconds = data.TimeStampRelativeMSec / 1000,
                ProcessId = data.ProcessID,
                RequestId = data.Irp,
                DiskNumber = data.DiskNumber,
                TransferBytes = Math.Max(0, data.TransferSize),
                DiskServiceTimeMilliseconds = data.DiskServiceTimeMSec,
                IsWrite = isWrite
            });
        }

        void AddDiskInitEvent(DiskIOInitTraceData data)
        {
            CheckLimit(data);
            events.Add(new StartupCaptureTraceEvent
            {
                Kind = StartupCaptureEventKind.DiskIoStart,
                OffsetSeconds = data.TimeStampRelativeMSec / 1000,
                ProcessId = data.ProcessID,
                ThreadId = data.ThreadID,
                RequestId = data.Irp
            });
        }

        void AddImageLoad(ImageLoadTraceData data, bool rundown)
        {
            CheckLimit(data);
            events.Add(new StartupCaptureTraceEvent
            {
                Kind = StartupCaptureEventKind.ImageLoad,
                OffsetSeconds = data.TimeStampRelativeMSec / 1000,
                ProcessId = data.ProcessID,
                PresentAtTraceStart = rundown,
                Image = ResolveImage(data.FileName, null, null)
            });
        }

        try
        {
            source.Process();
        }
        catch (AnalysisWindowCompleteException)
        {
        }

        cancellationToken.ThrowIfCancellationRequested();
        events.Complete();
        var started = source.SessionStartTime;
        if (started == DateTime.MinValue)
            throw new InvalidDataException("ETL has no usable trace start time.");
        started = started.ToUniversalTime();

        var duration = source.SessionEndTimeRelativeMSec / 1000;
        var warnings = new List<string>();
        if (fileNames.Limited) warnings.Add("The bounded file-name index reached its limit; some hard-fault backing files remain unknown.");
        if (invalidServiceEvent) warnings.Add("Some service-state events lacked verified PID/state fields and were not used.");
        if (duration <= 0)
        {
            duration = events.LastOffsetSeconds;
            warnings.Add("The ETL header did not provide a usable trace end offset; duration uses the last recorded event.");
        }
        var ended = source.SessionEndTime;
        if (ended == DateTime.MinValue || ended < started)
            ended = started.AddSeconds(duration);
        else
            ended = ended.ToUniversalTime();
        var verifiedSamplingIntervalMilliseconds = intervalMetadataSeen &&
            !intervalMetadataChanged
                ? profileTimeInterval / 10_000d
                : (double?)null;

        return new StartupCaptureTraceReadResult(
            new StartupCaptureTraceData
            {
                Events = [],
                AnalysisLimitSeconds = analysisLimitSeconds,
                DurationSeconds = duration,
                ProcessorCount = source.NumberOfProcessors,
                EventsLost = Math.Max(0, source.EventsLost),
                LastCapturedOffsetSeconds = events.LastOffsetSeconds,
                SamplingSourcePresent = events.HasSamples,
                SamplingIntervalMilliseconds = verifiedSamplingIntervalMilliseconds,
                SamplingIntervalValidFromSeconds = intervalValidFromSeconds,
                DiskIoSourcePresent = events.HasDiskIo,
                DiskIoStartSourcePresent = events.HasDiskIoStart,
                SchedulerSourcePresent = sources?.Scheduler ?? events.HasScheduler,
                HardFaultSourcePresent = sources?.HardFaults ?? events.HasHardFaults,
                FileNames = fileNames.Names
            },
            started,
            ended,
            warnings.ToArray(),
            events);
    }

    private static string ResolveImage(string? image, string? commandLine, string? kernelImage)
    {
        var candidate = image;
        if (string.IsNullOrWhiteSpace(candidate) || !Path.IsPathFullyQualified(candidate))
            candidate = StartupAttribution.ParseCommand(commandLine ?? "").Executable;
        if (string.IsNullOrWhiteSpace(candidate) || !Path.IsPathFullyQualified(candidate))
            candidate = kernelImage;
        if (string.IsNullOrWhiteSpace(candidate))
            return "";

        candidate = Environment.ExpandEnvironmentVariables(candidate.Trim().Trim('"'));
        if (candidate.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
            candidate = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), candidate[@"\SystemRoot\".Length..]);
        if (candidate.StartsWith(@"\??\", StringComparison.Ordinal) || candidate.StartsWith(@"\\?\", StringComparison.Ordinal))
            candidate = candidate[4..];
        if (candidate.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase))
            candidate = ConvertDevicePath(candidate);
        if (!Path.IsPathFullyQualified(candidate))
            return "";
        try
        {
            return Path.GetFullPath(candidate);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return "";
        }
    }

    private static string ConvertDevicePath(string path)
    {
        foreach (var drive in DriveInfo.GetDrives())
        {
            var name = drive.Name.TrimEnd('\\');
            var buffer = new char[1024];
            var length = QueryDosDevice(name, buffer, buffer.Length);
            if (length == 0)
                continue;
            var device = new string(buffer, 0, Array.IndexOf(buffer, '\0'));
            if (path.StartsWith(device, StringComparison.OrdinalIgnoreCase))
                return name + path[device.Length..];
        }
        return path;
    }

    private static string? ReadSid(ProcessTraceData data)
    {
        foreach (var name in data.PayloadNames ?? [])
        {
            if (!name.Contains("sid", StringComparison.OrdinalIgnoreCase))
                continue;
            var value = data.PayloadByName(name);
            if (value is string text && text.StartsWith("S-", StringComparison.OrdinalIgnoreCase))
                return text;
            if (value is byte[] bytes)
            {
                try
                {
                    return new System.Security.Principal.SecurityIdentifier(bytes, 0).Value;
                }
                catch (ArgumentException)
                {
                    return null;
                }
            }
        }
        return null;
    }

    private static readonly string[] LabelPayloads = ["TaskName", "CSEExtensionName", "DriverName", "ElamDriverName",
        "ImageName", "KeyName", "Command", "psz", "UserName", "ServiceName"];
    private static readonly string[] CorrelationPayloads = ["InstanceId", "TaskInstanceId", "PolicyActivityId", "CSEExtensionId"];

    private static string MarkerCorrelation(TraceEvent data)
    {
        try
        {
            var names = data.PayloadNames ?? [];
            foreach (var name in CorrelationPayloads)
                if (names.Contains(name) && data.PayloadByName(name) is { } value && NormalizeId(value.ToString()) is { Length: > 0 } id)
                    return id;
        }
        catch (Exception exception) when (exception is InvalidOperationException or IndexOutOfRangeException or ArgumentException)
        {
        }
        return data.ActivityID == Guid.Empty ? "" : data.ActivityID.ToString("N");
    }

    private static string NormalizeId(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "" : Guid.TryParse(value, out var guid) ? guid.ToString("N") : value.Trim();

    private static string MarkerLabel(TraceEvent data)
    {
        try
        {
            var names = data.PayloadNames ?? [];
            foreach (var name in LabelPayloads)
                if (names.Contains(name) && data.PayloadByName(name) is string preferred && !string.IsNullOrWhiteSpace(preferred))
                    return preferred.Trim();
            foreach (var name in names)
                if (data.PayloadByName(name) is string text && !string.IsNullOrWhiteSpace(text))
                    return text.Trim();
        }
        catch (Exception exception) when (exception is InvalidOperationException or IndexOutOfRangeException or ArgumentException)
        {
        }
        return "";
    }

    private static string Bound(string? value, int maximumLength)
    {
        if (string.IsNullOrEmpty(value))
            return "";
        return value.Length <= maximumLength ? value : value[..maximumLength];
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDevice(string deviceName, [System.Runtime.InteropServices.Out] char[] targetPath, int maximumLength);

    private sealed class AnalysisWindowCompleteException : Exception { }
}

internal sealed class StartupFileNameIndex
{
    private readonly Dictionary<ulong, string?> names = [];
    public IReadOnlyDictionary<ulong, string?> Names => names;
    public bool Limited { get; private set; }

    public void Add(ulong key, string name)
    {
        if (key == 0 || string.IsNullOrWhiteSpace(name)) return;
        if (name.Length > 1024) { Limited = true; return; }
        if (names.TryGetValue(key, out var previous))
        {
            if (!string.Equals(previous, name, StringComparison.OrdinalIgnoreCase)) names[key] = null;
        }
        else if (names.Count < 20_000) names.Add(key, name);
        else Limited = true;
    }
}
