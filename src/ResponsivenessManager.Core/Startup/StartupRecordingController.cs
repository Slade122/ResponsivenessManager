using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace ResponsivenessManager.Core.Startup;

public sealed class StartupRecordingController
{
    private const int MaximumInventoryEntries = 5_000;
    private const long MaximumManifestBytes = 10 * 1024 * 1024;
    private const string TaskNamePrefix = "ResponsivenessManager.StartupCapture.";
    private const string TaskDescriptionPrefix = "ResponsivenessManager Startup Capture;";
    private const int HistoryLimit = 10;
    private readonly string applicationDirectory;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public StartupRecordingController(string applicationDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationDirectory);
        this.applicationDirectory = Path.GetFullPath(applicationDirectory);
    }

    public StartupRecordingStatus ReadStatus()
    {
        try
        {
            EnsureWindows();
            var sid = CurrentUserSid();
            var isAdministrator = IsAdministrator();
            var root = UserRoot(sid);
            if (!DirectoryExists(root))
            {
                IReadOnlyList<StartupRecordingTaskInfo> existing = isAdministrator
                    ? StartupRecordingPlatform.FindTasks(TaskNamePrefix)
                    : Array.Empty<StartupRecordingTaskInfo>();
                if (existing.Count > 0)
                    return new StartupRecordingStatus(
                        "Failed",
                        "A next-boot recording coordinator exists without a readable owner manifest. Arm is blocked; use an administrator account to recover it.",
                        false,
                        false);
                if (isAdministrator && StartupRecordingPlatform.FindTasks("ResponsivenessManager.StartupObserver.").Count > 0)
                    return new StartupRecordingStatus("Failed", "Observation tasks exist without a readable owner manifest; arming is blocked. Exact-ownership recovery is required.", false, false);
                return new StartupRecordingStatus(
                    "Ready",
                    isAdministrator
                        ? "Ready. Arming and cancellation require this process to already be running as administrator; no elevation is attempted."
                        : "Ready. Administrator access is required to arm or cancel; no elevation is attempted.",
                    isAdministrator,
                    false);
            }

            var manifests = ReadManifests(root);
            var active = manifests
                .Where(item => item.Manifest.State is "Armed" or "Preparing" or "Recording" or "Failed")
                .OrderByDescending(item => item.Manifest.StartedUtc)
                .FirstOrDefault();
            IReadOnlyList<StartupRecordingTaskInfo> tasks = isAdministrator
                ? StartupRecordingPlatform.FindTasks(TaskNamePrefix)
                : Array.Empty<StartupRecordingTaskInfo>();
            if (active.Manifest is not null)
            {
                var task = tasks.SingleOrDefault(item =>
                    string.Equals(item.Name, active.Manifest.TaskName, StringComparison.OrdinalIgnoreCase));
                if (task is not null && !string.Equals(task.Description, active.Manifest.TaskDescription, StringComparison.Ordinal))
                    return new StartupRecordingStatus(
                        "Failed",
                        "The scheduled task name is occupied by a task without the exact recording ownership marker. It was not changed.",
                        false,
                        false);
                if (isAdministrator && active.Manifest.State == "Armed" && task is null)
                    return new StartupRecordingStatus(
                        "Failed",
                        "The manifest says recording is armed, but its exact coordinator task is missing. Administrator recovery is required.",
                        false,
                        isAdministrator);
                if (isAdministrator && active.Manifest.State == "Preparing" && task is null)
                    return new StartupRecordingStatus(
                        "Failed",
                        "Arming stopped before its coordinator task was verified. The exact WPR instance may still be configured; administrator recovery is required.",
                        false,
                        isAdministrator);
                if (active.Manifest.State == "Failed")
                    return new StartupRecordingStatus(
                        "Failed",
                        BoundDetail(active.Manifest.LastError ?? "The last capture failed; administrator recovery is available."),
                        false,
                        isAdministrator);
                var recording = active.Manifest.State != "Recording" &&
                    task?.State is not (2 or 4) &&
                    isAdministrator && IsWprInstanceRecording(active.Manifest.InstanceName);
                return ActiveStatus(active.Manifest.State, task?.State, isAdministrator, recording,
                    active.Manifest.MaximumDurationSeconds, active.Manifest.PostLogonDurationSeconds);
            }

            var staleOwnedTask = tasks.FirstOrDefault(task =>
                manifests.Any(item => string.Equals(item.Manifest.TaskName, task.Name, StringComparison.OrdinalIgnoreCase)));
            if (staleOwnedTask is not null)
            {
                var ownerManifest = manifests.Single(item =>
                    string.Equals(item.Manifest.TaskName, staleOwnedTask.Name, StringComparison.OrdinalIgnoreCase)).Manifest;
                if (!string.Equals(staleOwnedTask.Description, ownerManifest.TaskDescription, StringComparison.Ordinal))
                    return new StartupRecordingStatus(
                        "Failed",
                        "A task name associated with a completed capture no longer has its ownership marker. It was not changed.",
                        false,
                        false);
                return new StartupRecordingStatus(
                    "Failed",
                    "A completed capture left its exact coordinator task behind. Administrator cleanup is required before another capture.",
                    false,
                    isAdministrator);
            }

            var staleCancelledRun = manifests.FirstOrDefault(item => item.Manifest.State == "Cancelled");
            if (staleCancelledRun.Manifest is not null)
                return new StartupRecordingStatus(
                    "Failed",
                    "A cancelled capture left protected files that require exact cleanup before another capture.",
                    false,
                    isAdministrator);

            var otherTask = tasks.FirstOrDefault(task =>
                !manifests.Any(item => string.Equals(item.Manifest.TaskName, task.Name, StringComparison.OrdinalIgnoreCase)));
            if (otherTask is not null)
                return new StartupRecordingStatus(
                    "Failed",
                    "Another Responsiveness Manager boot coordinator exists. It was not changed; resolve that capture before arming another.",
                    false,
                    isAdministrator);

            var newestCompleted = manifests
                .Where(item => item.Manifest.State == "Completed")
                .OrderByDescending(item => item.Manifest.StartedUtc)
                .FirstOrDefault();
            var observerTasks = isAdministrator ? StartupRecordingPlatform.FindTasks("ResponsivenessManager.StartupObserver.") : [];
            if (observerTasks.Count > 0)
                return new StartupRecordingStatus("Failed",
                    "Startup observation tasks remain. Recover the exact owned helpers before another capture.", false,
                    observerTasks.All(task => manifests.Any(owner => owner.Manifest.ObservationHelpers &&
                        task.Description == StartupObservationTasks.Description(owner.Manifest) &&
                        (task.Name == StartupObservationTasks.Name(owner.Manifest, "memory") || task.Name == StartupObservationTasks.Name(owner.Manifest, "usability")))));
            if (newestCompleted.Manifest is not null)
                return new StartupRecordingStatus(
                    "Completed",
                    isAdministrator
                        ? $"Last capture completed at {newestCompleted.Manifest.EndedUtc?.ToLocalTime():g}. Arm a new capture when ready."
                        : $"Last capture completed at {newestCompleted.Manifest.EndedUtc?.ToLocalTime():g}. Administrator access is required to arm another.",
                    isAdministrator,
                    false);
            return new StartupRecordingStatus(
                "Ready",
                isAdministrator
                    ? "Ready. Arming and cancellation require this process to already be running as administrator; no elevation is attempted."
                    : "Ready. Administrator access is required to arm or cancel; no elevation is attempted.",
                isAdministrator,
                false);
        }
        catch (Exception exception)
        {
            return new StartupRecordingStatus("Failed", BoundDetail(exception.Message), false, false);
        }
    }

    internal static StartupRecordingStatus ActiveStatus(
        string manifestState,
        int? taskState,
        bool isAdministrator,
        bool wprRecording,
        int maximumDurationSeconds = 300,
        int postLogonDurationSeconds = 0)
    {
        var coordinatorActive = taskState is 2 or 4;
        if (manifestState == "Recording" && !coordinatorActive)
            return new StartupRecordingStatus(
                "Failed",
                "The boot capture coordinator stopped before finalizing its trace, possibly because it timed out. " +
                "Cancel recording to clean up this interrupted capture, then record another startup.",
                false,
                isAdministrator);

        var recording = coordinatorActive || wprRecording;
        return new StartupRecordingStatus(
            recording ? "Recording" : "Armed",
            recording
                ? "The protected SYSTEM coordinator is stopping the uniquely named boot trace."
                : postLogonDurationSeconds > 0
                    ? $"A capture is armed for the next boot. It stops {postLogonDurationSeconds / 60} minutes after the owner's sign-in, {maximumDurationSeconds / 60} minutes after boot, or early if the auxiliary event trace approaches its size limit."
                    : "A bounded capture is armed for the next boot. It will stop after five minutes or at the 2 GB sequential-file cap.",
            false,
            isAdministrator && !coordinatorActive);
    }

    public async Task<StartupRecordingStatus> ArmAsync(
        IReadOnlyList<StartupEntry> inventory,
        CancellationToken cancellationToken = default,
        int postLogonDurationSeconds = 600,
        bool detailedWaits = false)
    {
        ArgumentNullException.ThrowIfNull(inventory);
        if (!OperatingSystem.IsWindows())
            return new StartupRecordingStatus("Failed", "Next-boot recording is supported only on Windows.", false, false);
        if (!IsAdministrator())
            return new StartupRecordingStatus("Failed", "Administrator access is required to arm; this API never elevates itself.", false, false);
        if (inventory.Count > MaximumInventoryEntries)
            return new StartupRecordingStatus("Failed", $"Inventory exceeds the {MaximumInventoryEntries:N0}-entry recording limit.", false, false);
        if (postLogonDurationSeconds is not (300 or 600 or 900))
            throw new ArgumentOutOfRangeException(nameof(postLogonDurationSeconds));

        var sid = CurrentUserSid();
        var userRoot = UserRoot(sid);
        string? runDirectory = null;
        StartupRecordingManifest? manifest = null;
        var bootConfigurationMayExist = false;
        var taskCreated = false;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var operationLock = await AcquireOperationLockAsync(cancellationToken).ConfigureAwait(false);
            if (operationLock is null)
                return new StartupRecordingStatus("Failed", "Another capture operation is in progress.", false, false);
            var status = ReadStatus();
            if (!status.CanArm)
                return status;

            EnsureSecureDirectories(userRoot, sid);
            EnsureStorageHeadroom(userRoot);
            var armedBootRecordId = StartupRecordingPlatform.ReadLatestBootRecordId();
            var id = Guid.NewGuid().ToString("D");
            runDirectory = Path.Combine(userRoot, id);
            Directory.CreateDirectory(runDirectory);
            SetDirectoryAccess(runDirectory, sid, includeUserRead: true);

            var taskName = TaskNamePrefix + id;
            var taskDescription = $"{TaskDescriptionPrefix} Owner={sid}; Id={id}";
            var now = DateTime.UtcNow;
            manifest = new StartupRecordingManifest
            {
                Id = id,
                OwnerSid = sid,
                InstanceName = id,
                TaskName = taskName,
                TaskDescription = taskDescription,
                State = "Preparing",
                StartedUtc = now,
                MaximumDurationSeconds = StartupCaptureAnalyzer.MaximumDurationSeconds,
                PostLogonDurationSeconds = postLogonDurationSeconds,
                ArmedBootRecordId = armedBootRecordId,
                ObservationHelpers = true,
                ProfileName = detailedWaits ? "StartupBootDetailed.Light" : "StartupBoot.Light",
                Inventory = inventory.Select(entry => entry with { }).ToArray()
            };
            WriteManifest(runDirectory, manifest);
            StartupObservationTasks.Prepare(applicationDirectory, runDirectory);
            var profilePath = WriteEmbeddedProfile(runDirectory);
            var scriptPath = Path.Combine(runDirectory, "stop.ps1");
            File.WriteAllText(scriptPath, BuildCoordinatorScript(runDirectory, userRoot, manifest), new UTF8Encoding(false));
            if (new FileInfo(Path.Combine(runDirectory, "manifest.json")).Length > MaximumManifestBytes)
                throw new InvalidDataException("The startup inventory is too large to store safely.");

            await ValidateProfileAsync(profilePath, runDirectory, id, manifest.ProfileName, cancellationToken).ConfigureAwait(false);
            bootConfigurationMayExist = true;
            var addBoot = await RunWprAsync(
                [
                    "-addboot",
                    $"{profilePath}!{manifest.ProfileName}",
                    "-filemode",
                    "-recordtempto",
                    runDirectory,
                    "-instancename",
                    id
                ],
                cancellationToken).ConfigureAwait(false);
            EnsureWprSuccess(addBoot, "Arming the next-boot WPR profile");

            StartupRecordingPlatform.RegisterStopTask(
                taskName,
                taskDescription,
                runDirectory,
                sid,
                manifest.MaximumDurationSeconds,
                manifest.PostLogonDurationSeconds);
            taskCreated = true;
            StartupObservationTasks.Register(manifest, runDirectory);

            manifest.State = "Armed";
            WriteManifest(runDirectory, manifest);
            return new StartupRecordingStatus(
                "Armed",
                $"Armed for the next boot. Recording stops {postLogonDurationSeconds / 60} minutes after your sign-in, 20 minutes after boot, or early if the auxiliary event trace approaches its size limit. No reboot was initiated.",
                false,
                true);
        }
        catch (OperationCanceledException)
        {
            if (runDirectory is not null && manifest is not null)
                await RollBackArmAsync(runDirectory, manifest, bootConfigurationMayExist, taskCreated).ConfigureAwait(false);
            throw;
        }
        catch (Exception exception)
        {
            if (runDirectory is not null && manifest is not null)
            {
                var rollbackSucceeded = await RollBackArmAsync(
                    runDirectory,
                    manifest,
                    bootConfigurationMayExist,
                    taskCreated).ConfigureAwait(false);
                if (!rollbackSucceeded)
                    return new StartupRecordingStatus(
                        "Failed",
                        $"Arming failed: {BoundDetail(exception.Message)} Recovery is required; the exact owned WPR instance was not removed.",
                        false,
                        true);
            }
            return new StartupRecordingStatus("Failed", BoundDetail(exception.Message), false, false);
        }
    }

    public async Task CancelAsync(CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        if (!IsAdministrator())
            throw new UnauthorizedAccessException("Administrator access is required to cancel; this API never elevates itself.");
        cancellationToken.ThrowIfCancellationRequested();

        var sid = CurrentUserSid();
        var root = UserRoot(sid);
        if (!DirectoryExists(root))
            return;

        using var operationLock = await AcquireOperationLockAsync(cancellationToken).ConfigureAwait(false);
        if (operationLock is null)
            throw new InvalidOperationException("Another capture operation is in progress.");
        var manifests = ReadManifests(root);
        var tasks = StartupRecordingPlatform.FindTasks(TaskNamePrefix);
        var active = manifests
                .Where(item => item.Manifest.State is "Armed" or "Preparing" or "Recording" or "Failed")
                .OrderByDescending(item => item.Manifest.StartedUtc)
                .FirstOrDefault();
        if (active.Manifest is null)
        {
            foreach (var owner in manifests)
                StartupObservationTasks.Cleanup(owner.Manifest, owner.Directory);
            foreach (var staleTaskItem in tasks)
            {
                var completedOwner = manifests.SingleOrDefault(item =>
                    string.Equals(item.Manifest.TaskName, staleTaskItem.Name, StringComparison.OrdinalIgnoreCase));
                if (completedOwner.Manifest is null)
                    throw new InvalidOperationException("A coordinator task has no readable owner manifest; it was not changed.");
                if (!string.Equals(staleTaskItem.Description, completedOwner.Manifest.TaskDescription, StringComparison.Ordinal))
                    throw new InvalidOperationException("The task ownership marker does not match; it was not changed.");
                StartupRecordingPlatform.DeleteTask(staleTaskItem.Name, completedOwner.Manifest.TaskDescription);
                StartupObservationTasks.Cleanup(completedOwner.Manifest, completedOwner.Directory);
            }
            foreach (var cancelled in manifests.Where(item => item.Manifest.State == "Cancelled"))
                DeleteOwnedRunDirectory(root, cancelled.Directory, cancelled.Manifest);
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var task = tasks
                .SingleOrDefault(item => string.Equals(item.Name, active.Manifest.TaskName, StringComparison.OrdinalIgnoreCase));
        if (task is not null && !string.Equals(task.Description, active.Manifest.TaskDescription, StringComparison.Ordinal))
            throw new InvalidOperationException("The task ownership marker does not match; it was not changed.");
        if (!ActiveStatus(active.Manifest.State, task?.State, isAdministrator: true, wprRecording: false).CanCancel)
            throw new InvalidOperationException("The SYSTEM coordinator is stopping the boot trace; cancel is disabled until it finishes.");

        if (!active.Manifest.AutologgerDisarmed)
        {
            var cancel = await RunWprAsync(
                ["-cancelboot", "-instancename", active.Manifest.InstanceName],
                cancellationToken).ConfigureAwait(false);
            EnsureWprSuccess(cancel, "Canceling the owned boot trace");
            active.Manifest.AutologgerDisarmed = true;
        }
        if (task is not null)
            StartupRecordingPlatform.DeleteTask(active.Manifest.TaskName, active.Manifest.TaskDescription);
        StartupObservationTasks.Cleanup(active.Manifest, active.Directory);

        active.Manifest.State = "Cancelled";
        active.Manifest.EndedUtc = DateTime.UtcNow;
        active.Manifest.StopReason = "Cancelled by the original user in an administrator process.";
        active.Manifest.LastError = null;
        WriteManifest(active.Directory, active.Manifest);
        DeleteOwnedRunDirectory(root, active.Directory, active.Manifest);
    }

    /// <summary>Reads saved startup captures.</summary>
    /// <param name="progress">Receives the results so far after each capture that needed analysis, with completed and total counts.</param>
    public async Task<StartupCaptureResult[]> ReadResultsAsync(CancellationToken cancellationToken = default,
        IProgress<(StartupCaptureResult[] Results, int Done, int Total)>? progress = null)
    {
        EnsureWindows();
        cancellationToken.ThrowIfCancellationRequested();
        return await Task.Run(() => ReadResults(cancellationToken, progress), cancellationToken)
            .ConfigureAwait(false);
    }

    private static StartupCaptureResult[] ReadResults(CancellationToken cancellationToken,
        IProgress<(StartupCaptureResult[] Results, int Done, int Total)>? progress)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sid = CurrentUserSid();
        var root = UserRoot(sid);
        if (!DirectoryExists(root))
        {
            if (IsAdministrator() && StartupRecordingPlatform.FindTasks(TaskNamePrefix).Count > 0)
                throw new InvalidOperationException("A boot coordinator exists without a readable owner manifest; no result can be safely read.");
            return [];
        }

        var manifests = ReadManifests(root);
        var failed = manifests.FirstOrDefault(item => item.Manifest.State == "Failed");
        if (failed.Manifest is not null)
            throw new InvalidOperationException(
                $"Capture {failed.Manifest.Id} failed: {failed.Manifest.LastError ?? "No failure detail was saved."}");
        var preparing = manifests.FirstOrDefault(item => item.Manifest.State == "Preparing");
        if (preparing.Manifest is not null)
            throw new InvalidOperationException($"Capture {preparing.Manifest.Id} did not finish setup.");

        var completed = manifests
            .Where(item => item.Manifest.State == "Completed")
            .OrderByDescending(item => item.Manifest.StartedUtc)
            .Take(HistoryLimit)
            .ToArray();
        var results = new List<StartupCaptureResult>(completed.Length);
        var done = 0;
        foreach (var item in completed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            done++;
            var reportPath = Path.Combine(item.Directory, "analysis.json");
            if (FileExists(reportPath))
            {
                var cached = ReadJson<StartupCaptureResult>(reportPath);
                if (!string.Equals(cached.Id, item.Manifest.Id, StringComparison.Ordinal) ||
                    !string.Equals(cached.UserSid, item.Manifest.OwnerSid, StringComparison.Ordinal))
                    throw new InvalidDataException($"Saved report identity does not match capture {item.Manifest.Id}.");
                if (cached.AnalysisVersion == StartupCaptureAnalyzer.Version)
                {
                    results.Add(cached);
                    continue;
                }
            }

            var tracePath = Path.Combine(item.Directory, "capture.etl");
            if (!FileExists(tracePath))
                throw new InvalidDataException($"Completed capture {item.Manifest.Id} has no ETL file.");
            var traceLength = new FileInfo(tracePath).Length;
            if (traceLength <= 0)
                throw new InvalidDataException($"Capture {item.Manifest.Id} has an empty ETL file.");

            using var trace = StartupCaptureTraceReader.Read(tracePath, item.Manifest.MaximumDurationSeconds, cancellationToken,
                StartupCaptureSources.FromProfile(Path.Combine(item.Directory, "StartupBoot.wprp"), item.Manifest.ProfileName));
            cancellationToken.ThrowIfCancellationRequested();
            var bootSnapshot = StartupBootReader.Read();
            var boot = MatchBoot(trace.StartedUtc, bootSnapshot);
            var bootWarnings = boot is null
                ? ["No unique historical boot record matched this ETL start within five seconds; boot metadata was left uncorrelated."]
                : Array.Empty<string>();
            using var identity = WindowsIdentity.GetCurrent();
            var logon = boot?.BootStartUtc is { } bootStart &&
                Math.Abs((bootStart - trace.StartedUtc).TotalSeconds) <= 5 &&
                !string.IsNullOrWhiteSpace(identity.Name)
                    ? StartupLogonReader.Read(trace.StartedUtc,
                        trace.StartedUtc.AddSeconds(Math.Min(trace.Trace.DurationSeconds, trace.Trace.AnalysisLimitSeconds)), identity.Name)
                    : new StartupLogonReadResult(null, "Logon was not correlated because boot or account identity is unavailable.");
            var taskEvents = boot is null
                ? new StartupTaskLogResult([], "Task Scheduler launches were not correlated because the boot identity is unavailable.")
                : StartupTaskLogReader.Read(trace.StartedUtc,
                    trace.StartedUtc.AddSeconds(Math.Min(trace.Trace.DurationSeconds, trace.Trace.AnalysisLimitSeconds)));
            var analyzed = StartupCaptureAnalyzer.Analyze(
                trace.Trace,
                item.Manifest.Inventory,
                item.Manifest.Id,
                trace.StartedUtc,
                trace.EndedUtc,
                item.Manifest.StopReason,
                item.Manifest.OwnerSid,
                boot,
                cancellationToken,
                logon.Marker,
                trace.Events.ReadSorted(cancellationToken),
                taskEvents.Launches);
            var observed = StartupObservationReader.Read(item.Directory, analyzed);
            var result = observed with
            {
                Warnings = observed.Warnings
                    .Concat(trace.Warnings)
                    .Concat(bootWarnings)
                    .Concat(logon.Warning is null ? [] : [logon.Warning])
                    .Concat(taskEvents.Warning is null ? [] : [taskEvents.Warning])
                    .Distinct(StringComparer.Ordinal)
                    .ToArray()
            };

            cancellationToken.ThrowIfCancellationRequested();
            WriteJsonAtomically(reportPath, result, cancellationToken);
            results.Add(result);
            progress?.Report((results.ToArray(), done, completed.Length));
        }

        cancellationToken.ThrowIfCancellationRequested();
        PruneHistory(root, sid, manifests, cancellationToken);
        return results.ToArray();
    }

    private async Task ValidateProfileAsync(
        string profilePath,
        string runDirectory,
        string instanceName,
        string profileName,
        CancellationToken cancellationToken)
    {
        var profiles = await RunWprAsync(["-profiles", profilePath], cancellationToken).ConfigureAwait(false);
        EnsureWprSuccess(profiles, "Validating the embedded WPR profile");
        var details = await RunWprAsync(
            ["-profiledetails", $"{profilePath}!{profileName}", "-filemode"],
            cancellationToken).ConfigureAwait(false);
        EnsureWprSuccess(details, "Checking the bounded WPR profile");

        var exportPrefix = Path.Combine(runDirectory, "profile-validation");
        try
        {
            var exported = await RunWprAsync(
                [
                    "-addboot",
                    $"{profilePath}!{profileName}",
                    "-filemode",
                    "-recordtempto",
                    runDirectory,
                    "-export",
                    exportPrefix,
                    "-instancename",
                    instanceName
                ],
                cancellationToken).ConfigureAwait(false);
            EnsureWprSuccess(exported, "Validating WPR boot-profile export");
        }
        finally
        {
            DeleteExactFile(exportPrefix + ".SYSTEM");
            DeleteExactFile(exportPrefix + ".SOFTWARE");
        }
    }

    private static async Task<WprCommandResult> RunWprAsync(
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "wpr.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
            throw new InvalidOperationException("The trusted System32 wpr.exe process did not start.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        return new WprCommandResult(process.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
    }

    private static bool IsWprInstanceRecording(string instanceName)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "wpr.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "-status", "profiles", "collectors", "-details", "-instancename", instanceName + "_boottr" })
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("The trusted System32 wpr.exe status query did not start.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(5_000))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            throw new TimeoutException("The read-only WPR instance-status query timed out.");
        }
        var output = stdoutTask.GetAwaiter().GetResult();
        var error = stderrTask.GetAwaiter().GetResult();
        return ParseRecordingStatus(process.ExitCode, output, error);
    }

    internal static bool ParseRecordingStatus(int exitCode, string output, string error)
    {
        if (exitCode == unchecked((int)0xC5583000))
            return false;
        if (exitCode != 0)
            throw new IOException($"WPR instance-status query failed: {BoundDetail(error + " " + output)}");
        return IsRecordingOutput(output);
    }

    internal static bool IsRecordingOutput(string output) =>
        output.Contains("WPR is recording", StringComparison.OrdinalIgnoreCase) ||
        output.Contains("WPR recording is in progress", StringComparison.OrdinalIgnoreCase);

    private async Task<bool> RollBackArmAsync(
        string runDirectory,
        StartupRecordingManifest manifest,
        bool bootConfigurationMayExist,
        bool taskCreated)
    {
        try
        {
            if (bootConfigurationMayExist)
            {
                var cancel = await RunWprAsync(
                    ["-cancelboot", "-instancename", manifest.InstanceName],
                    CancellationToken.None).ConfigureAwait(false);
                EnsureWprSuccess(cancel, "Rolling back the owned boot trace");
            }
            manifest.AutologgerDisarmed = true;
            var registeredTask = StartupRecordingPlatform.FindTasks(TaskNamePrefix)
                .FirstOrDefault(task => string.Equals(task.Name, manifest.TaskName, StringComparison.OrdinalIgnoreCase));
            if (taskCreated || registeredTask is not null)
                StartupRecordingPlatform.DeleteTask(manifest.TaskName, manifest.TaskDescription);
            StartupObservationTasks.Cleanup(manifest, runDirectory);
            manifest.State = "Cancelled";
            manifest.EndedUtc = DateTime.UtcNow;
            manifest.StopReason = "Arming failed and the owned resources were rolled back.";
            WriteManifest(runDirectory, manifest);
            DeleteOwnedRunDirectory(Path.GetDirectoryName(runDirectory)!, runDirectory, manifest);
            return true;
        }
        catch (Exception cleanupException)
        {
            manifest.State = "Failed";
            manifest.LastError = BoundDetail(cleanupException.Message);
            manifest.EndedUtc = DateTime.UtcNow;
            TryWriteManifest(runDirectory, manifest);
            return false;
        }
    }

    private static StartupBootRecord? MatchBoot(DateTime traceStartUtc, StartupBootSnapshot snapshot)
    {
        var matches = snapshot.Boots
            .Where(boot => boot.BootStartUtc.HasValue &&
                Math.Abs((boot.BootStartUtc.Value.ToUniversalTime() - traceStartUtc.ToUniversalTime()).TotalSeconds) <= 5)
            .ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private static string WriteEmbeddedProfile(string runDirectory)
    {
        var resource = typeof(StartupRecordingController).Assembly
            .GetManifestResourceNames()
            .SingleOrDefault(name => name.EndsWith(".Startup.StartupBoot.wprp", StringComparison.Ordinal))
            ?? throw new InvalidOperationException("The embedded bounded WPR profile is missing.");
        var target = Path.Combine(runDirectory, "StartupBoot.wprp");
        using var input = typeof(StartupRecordingController).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException("The embedded WPR profile could not be opened.");
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
        output.Flush(flushToDisk: true);
        return target;
    }

    internal static string BuildCoordinatorScript(
        string runDirectory,
        string userRoot,
        StartupRecordingManifest manifest)
    {
        var wprPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "wpr.exe");
        var manifestPath = Path.Combine(runDirectory, "manifest.json");
        var tracePath = Path.Combine(runDirectory, "capture.etl");
        var stdoutPath = Path.Combine(runDirectory, "wpr-stdout.txt");
        var stderrPath = Path.Combine(runDirectory, "wpr-stderr.txt");
        var cancelStdoutPath = Path.Combine(runDirectory, "wpr-cancel-stdout.txt");
        var cancelStderrPath = Path.Combine(runDirectory, "wpr-cancel-stderr.txt");
        var taskDeleteLog = Path.Combine(runDirectory, "task-cleanup.txt");
        var builder = new StringBuilder();
        builder.AppendLine("$ErrorActionPreference = 'Stop'");
        builder.AppendLine("Set-StrictMode -Version Latest");
        builder.AppendLine($"$manifestPath = {Ps(manifestPath)}");
        builder.AppendLine($"$tracePath = {Ps(tracePath)}");
        builder.AppendLine($"$wprPath = {Ps(wprPath)}");
        builder.AppendLine($"$stdoutPath = {Ps(stdoutPath)}");
        builder.AppendLine($"$stderrPath = {Ps(stderrPath)}");
        builder.AppendLine($"$cancelStdoutPath = {Ps(cancelStdoutPath)}");
        builder.AppendLine($"$cancelStderrPath = {Ps(cancelStderrPath)}");
        builder.AppendLine($"$taskDeleteLog = {Ps(taskDeleteLog)}");
        builder.AppendLine($"$taskName = {Ps(manifest.TaskName)}");
        builder.AppendLine($"$taskDescription = {Ps(manifest.TaskDescription)}");
        builder.AppendLine($"$ownerSid = {Ps(manifest.OwnerSid)}");
        builder.AppendLine($"$ownerRoot = {Ps(userRoot)}");
        builder.AppendLine($"$captureId = {Ps(manifest.Id)}");
        builder.AppendLine("$bootInstanceName = $captureId + '_boottr'");
        if (manifest.ObservationHelpers)
        {
            builder.AppendLine("function Stop-ObservationHelpers {");
            builder.AppendLine($"  [IO.File]::WriteAllText({Ps(Path.Combine(runDirectory, "observation-stop"))}, $captureId)");
            builder.AppendLine("  $scheduler = New-Object -ComObject 'Schedule.Service'; $scheduler.Connect(); $folder = $scheduler.GetFolder('\\')");
            foreach (var kind in new[] { "memory", "usability" })
            {
                builder.AppendLine($"  $name = {Ps(StartupObservationTasks.Name(manifest, kind))}");
                builder.AppendLine("  $helper = $null");
                builder.AppendLine("  try { $helper = $folder.GetTask($name) } catch { $code = $_.Exception.HResult; if ($_.Exception.InnerException) { $code = $_.Exception.InnerException.HResult }; if ($code -ne -2147024894) { throw } }");
                builder.AppendLine("  if ($helper) {");
                builder.AppendLine($"    if ($helper.Definition.RegistrationInfo.Description -cne {Ps(StartupObservationTasks.Description(manifest))}) {{ throw 'Observation task ownership mismatch.' }}");
                builder.AppendLine("    $graceDeadline = [DateTime]::UtcNow.AddSeconds(3)");
                builder.AppendLine("    while ($helper.State -eq 4 -and [DateTime]::UtcNow -lt $graceDeadline) { Start-Sleep -Milliseconds 50 }");
                builder.AppendLine("    if ($helper.State -eq 4) { $helper.Stop(0) }");
                builder.AppendLine("    $deadline = [DateTime]::UtcNow.AddSeconds(10)");
                builder.AppendLine("    while ($helper.State -eq 4 -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 50 }");
                builder.AppendLine("    if ($helper.State -eq 4) { throw 'The exact observation helper did not stop.' }");
                builder.AppendLine("    $folder.DeleteTask($name, 0)");
                builder.AppendLine("  }");
            }
            builder.AppendLine("}");
        }
        builder.AppendLine("function Invoke-ScopedWpr([string[]]$Arguments, [string]$OutputPath, [string]$ErrorPath) {");
        builder.AppendLine("  $startInfo = New-Object Diagnostics.ProcessStartInfo");
        builder.AppendLine("  $startInfo.FileName = $wprPath");
        builder.AppendLine("  $startInfo.Arguments = ($Arguments | ForEach-Object { '\"' + $_.Replace('\"', '\\\"') + '\"' }) -join ' '");
        builder.AppendLine("  $startInfo.UseShellExecute = $false");
        builder.AppendLine("  $startInfo.CreateNoWindow = $true");
        builder.AppendLine("  $startInfo.RedirectStandardInput = $true");
        builder.AppendLine("  $startInfo.RedirectStandardOutput = $true");
        builder.AppendLine("  $startInfo.RedirectStandardError = $true");
        builder.AppendLine("  $process = [Diagnostics.Process]::Start($startInfo)");
        builder.AppendLine("  try {");
        builder.AppendLine("    $stdout = $process.StandardOutput.ReadToEndAsync()");
        builder.AppendLine("    $stderr = $process.StandardError.ReadToEndAsync()");
        builder.AppendLine("    $process.StandardInput.Close()");
        builder.AppendLine("    $timedOut = -not $process.WaitForExit(600000)");
        builder.AppendLine("    if ($timedOut) { $process.Kill(); $process.WaitForExit() }");
        builder.AppendLine("    [IO.File]::WriteAllText($OutputPath, $stdout.GetAwaiter().GetResult())");
        builder.AppendLine("    [IO.File]::WriteAllText($ErrorPath, $stderr.GetAwaiter().GetResult())");
        builder.AppendLine("    if ($timedOut) { throw 'The exact-instance WPR command exceeded its ten-minute limit.' }");
        builder.AppendLine("    return $process.ExitCode");
        builder.AppendLine("  } finally { $process.Dispose() }");
        builder.AppendLine("}");
        builder.AppendLine("function Get-TraceSizeStopReason([string]$Directory, [string]$Instance) {");
        builder.AppendLine("  $collector = 'ResponsivenessManagerStartupEvents'");
        builder.AppendLine("  $source = Join-Path $Directory ('WPR_initiated_' + $Instance + '_' + $collector + '.etl')");
        builder.AppendLine("  foreach ($candidate in @($source, ($source + '.001'))) {");
        builder.AppendLine("    if ((Test-Path -LiteralPath $candidate -PathType Leaf) -and (Get-Item -LiteralPath $candidate).Length -ge 64MB) {");
        builder.AppendLine("      return \"Stopped early because $collector was approaching its trace file size limit.\"");
        builder.AppendLine("    }");
        builder.AppendLine("  }");
        builder.AppendLine("}");
        builder.AppendLine($"$transcriptPath = {Ps(Path.Combine(runDirectory, "task-transcript.txt"))}");
        builder.AppendLine("try { Start-Transcript -Path $transcriptPath -Append -Force | Out-Null } catch { }");
        builder.AppendLine("$manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json");
        builder.AppendLine("if ($manifest.Id -cne $captureId -or $manifest.OwnerSid -cne $ownerSid -or $manifest.TaskName -cne $taskName -or $manifest.TaskDescription -cne $taskDescription) { throw 'Capture ownership marker mismatch.' }");
        builder.AppendLine("if ($manifest.AutologgerDisarmed) {");
        if (manifest.ObservationHelpers) builder.AppendLine("  Stop-ObservationHelpers");
        builder.AppendLine("  & (Join-Path $env:WINDIR 'System32\\schtasks.exe') /Delete /TN $taskName /F *> $taskDeleteLog");
        builder.AppendLine("  try { Stop-Transcript | Out-Null } catch { }");
        builder.AppendLine("  exit 0");
        builder.AppendLine("}");
        builder.AppendLine("if ($manifest.State -notin @('Armed', 'Recording')) { try { Stop-Transcript | Out-Null } catch { }; exit 0 }");
        builder.AppendLine("$earlyStop = $null");
        builder.AppendLine("if ($null -ne $manifest.ArmedBootRecordId) {");
        builder.AppendLine("  $newBoot = $null");
        builder.AppendLine("  $bootEvents = @(Get-WinEvent -FilterHashtable @{ LogName='System'; ProviderName='Microsoft-Windows-Kernel-Boot'; Id=27 } -MaxEvents 256 -ErrorAction Stop)");
        builder.AppendLine("  foreach ($event in $bootEvents) {");
        builder.AppendLine("    if ($event.RecordId -le [long]$manifest.ArmedBootRecordId) { break }");
        builder.AppendLine("    $xml = [xml]$event.ToXml()");
        builder.AppendLine("    $type = @($xml.Event.EventData.Data | Where-Object { $_.Name -eq 'BootType' } | ForEach-Object { $_.'#text' })");
        builder.AppendLine("    if ($type.Count -eq 1 -and $type[0] -in @('0', '1', '0x0', '0x1')) { $newBoot = $event; break }");
        builder.AppendLine("  }");
        builder.AppendLine("  if (-not $newBoot) { Write-Output 'No new boot since arming; capture remains armed.'; try { Stop-Transcript | Out-Null } catch { }; exit 0 }");
        builder.AppendLine("  $bootTime = $newBoot.TimeCreated.ToUniversalTime()");
        builder.AppendLine("  $elapsed = ([DateTime]::UtcNow - $bootTime).TotalSeconds");
        builder.AppendLine("  $earlyStop = Get-TraceSizeStopReason (Split-Path -Parent $tracePath) $bootInstanceName");
        builder.AppendLine("  if (-not $earlyStop -and $elapsed -lt ([int]$manifest.MaximumDurationSeconds - 3)) {");
        builder.AppendLine("    $ready = $false");
        builder.AppendLine("    try {");
        builder.AppendLine("      $account = ([Security.Principal.SecurityIdentifier]::new($ownerSid)).Translate([Security.Principal.NTAccount]).Value");
        builder.AppendLine("      $logons = @(Get-WinEvent -FilterHashtable @{ LogName='Microsoft-Windows-TerminalServices-LocalSessionManager/Operational'; Id=21; StartTime=$newBoot.TimeCreated } -MaxEvents 512 -ErrorAction Stop)");
        builder.AppendLine("      foreach ($logon in $logons) {");
        builder.AppendLine("        $logonXml = [xml]$logon.ToXml()");
        builder.AppendLine("        $user = [string]$logonXml.Event.UserData.EventXML.User");
        builder.AppendLine("        if ($user -ieq $account -and $logon.TimeCreated.ToUniversalTime() -ge $bootTime -and");
        builder.AppendLine("            ([DateTime]::UtcNow - $logon.TimeCreated.ToUniversalTime()).TotalSeconds -ge ([int]$manifest.PostLogonDurationSeconds - 3)) { $ready = $true; break }");
        builder.AppendLine("      }");
        builder.AppendLine("    } catch { Write-Warning ('Logon validation unavailable; boot deadline remains armed: ' + $_.Exception.Message) }");
        builder.AppendLine("    if (-not $ready) { Write-Output 'Post-logon interval has not been verified; boot deadline remains armed.'; try { Stop-Transcript | Out-Null } catch { }; exit 0 }");
        builder.AppendLine("  }");
        builder.AppendLine("}");
        builder.AppendLine("$manifest.State = 'Recording'");
        builder.AppendLine("$temporaryManifest = $manifestPath + '.next'");
        builder.AppendLine("$json = ConvertTo-Json -InputObject $manifest -Depth 20");
        builder.AppendLine("[IO.File]::WriteAllText($temporaryManifest, $json, [Text.UTF8Encoding]::new($false))");
        builder.AppendLine("Move-Item -LiteralPath $temporaryManifest -Destination $manifestPath -Force");
        builder.AppendLine("try {");
        if (manifest.ObservationHelpers) builder.AppendLine("  Stop-ObservationHelpers");
        // stopboot misparses the trailing instance name as the filename on some Windows builds.
        builder.AppendLine("  $wprArguments = @('-stop', $tracePath, 'Responsiveness Manager bounded startup capture', '-instancename', $bootInstanceName)");
        builder.AppendLine("  $exitCode = Invoke-ScopedWpr $wprArguments $stdoutPath $stderrPath");
        builder.AppendLine("  $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json");
        builder.AppendLine("  $manifest.EndedUtc = [DateTime]::UtcNow.ToString('o')");
        builder.AppendLine("  if ($exitCode -eq 0) {");
        builder.AppendLine("    if (-not (Test-Path -LiteralPath $tracePath) -or (Get-Item -LiteralPath $tracePath).Length -eq 0) { throw 'WPR did not produce a finalized boot trace.' }");
        builder.AppendLine("    foreach ($collectorSuffix in @('WPR System Collector', 'ResponsivenessManagerStartupEvents')) {");
        builder.AppendLine("    $autologgerName = 'WPR_initiated_' + $bootInstanceName + '_' + $collectorSuffix");
        builder.AppendLine("    $autologgerPath = 'HKLM:\\SYSTEM\\CurrentControlSet\\Control\\WMI\\Autologger\\' + $autologgerName");
        builder.AppendLine("    if (Test-Path -LiteralPath $autologgerPath) {");
        builder.AppendLine("      $autologger = Get-ItemProperty -LiteralPath $autologgerPath");
        builder.AppendLine("      $expectedFile = Join-Path (Split-Path -Parent $tracePath) ($autologgerName + '.etl')");
        builder.AppendLine("      if ($autologger.FileName -ine $expectedFile) { throw 'The exact boot autologger output path does not match this capture; it was not removed.' }");
        builder.AppendLine("      Remove-Item -LiteralPath $autologgerPath -Recurse -Force");
        builder.AppendLine("      if (Test-Path -LiteralPath $autologgerPath) { throw 'The exact boot autologger was not removed.' }");
        builder.AppendLine("    }");
        builder.AppendLine("    }");
        builder.AppendLine("    $manifest.State = 'Completed'");
        builder.AppendLine("    $manifest.AutologgerDisarmed = $true");
        builder.AppendLine($"    $manifest.StopReason = if ($earlyStop) {{ $earlyStop }} else {{ 'SYSTEM stop task: {manifest.PostLogonDurationSeconds / 60} minutes after owner logon or {manifest.MaximumDurationSeconds / 60} minutes after boot, whichever came first.' }}");
        builder.AppendLine("    $manifest.LastError = $null");
        builder.AppendLine("  } else {");
        builder.AppendLine("    $manifest.State = 'Failed'");
        builder.AppendLine("    $manifest.LastError = \"wpr.exe -stop exited with code $exitCode; see wpr-stderr.txt.\"");
        builder.AppendLine("    $manifest.AutologgerDisarmed = $false");
        builder.AppendLine("  }");
        builder.AppendLine("} catch {");
        builder.AppendLine("  $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json");
        builder.AppendLine("  $manifest.State = 'Failed'");
        builder.AppendLine("  $manifest.EndedUtc = [DateTime]::UtcNow.ToString('o')");
        builder.AppendLine("  $manifest.LastError = $_.Exception.Message");
        builder.AppendLine("  $manifest.AutologgerDisarmed = $false");
        builder.AppendLine("}");
        builder.AppendLine("if (-not $manifest.AutologgerDisarmed) {");
        builder.AppendLine("  try {");
        builder.AppendLine("    $cancelArguments = @('-cancelboot', '-instancename', $captureId)");
        builder.AppendLine("    $cancelExitCode = Invoke-ScopedWpr $cancelArguments $cancelStdoutPath $cancelStderrPath");
        builder.AppendLine("    if ($cancelExitCode -eq 0) {");
        builder.AppendLine("      $manifest.AutologgerDisarmed = $true");
        builder.AppendLine("      if ($manifest.State -ne 'Completed') { $manifest.StopReason = 'The stop failed; the exact owned autologger was canceled as recovery.' }");
        builder.AppendLine("    } else {");
        builder.AppendLine("      $manifest.State = 'Failed'");
        builder.AppendLine("      $manifest.LastError += ' Exact-instance cancelboot also failed; the hidden recovery task was retained.'");
        builder.AppendLine("    }");
        builder.AppendLine("  } catch { $manifest.State = 'Failed'; $manifest.LastError += ' Exact-instance cancelboot failed: ' + $_.Exception.Message }");
        builder.AppendLine("}");
        builder.AppendLine("$temporaryManifest = $manifestPath + '.next'");
        builder.AppendLine("$json = ConvertTo-Json -InputObject $manifest -Depth 20");
        builder.AppendLine("[IO.File]::WriteAllText($temporaryManifest, $json, [Text.UTF8Encoding]::new($false))");
        builder.AppendLine("Move-Item -LiteralPath $temporaryManifest -Destination $manifestPath -Force");
        builder.AppendLine("if ($manifest.AutologgerDisarmed) { & (Join-Path $env:WINDIR 'System32\\schtasks.exe') /Delete /TN $taskName /F *> $taskDeleteLog }");
        builder.AppendLine("if ($manifest.State -eq 'Completed' -and $manifest.AutologgerDisarmed) {");
        builder.AppendLine("  $completed = @()");
        builder.AppendLine("  foreach ($directory in Get-ChildItem -LiteralPath $ownerRoot -Directory -Force) {");
        builder.AppendLine("    if (($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { continue }");
        builder.AppendLine("    try {");
        builder.AppendLine("      $candidate = Get-Content -LiteralPath (Join-Path $directory.FullName 'manifest.json') -Raw | ConvertFrom-Json");
        builder.AppendLine("      if ($candidate.OwnerSid -ceq $ownerSid -and $candidate.Id -ceq $directory.Name -and $candidate.State -eq 'Completed') { $completed += [pscustomobject]@{ Directory = $directory.FullName; Started = [DateTime]$candidate.StartedUtc } }");
        builder.AppendLine("    } catch { }");
        builder.AppendLine("  }");
        builder.AppendLine("  foreach ($old in ($completed | Sort-Object Started -Descending | Select-Object -Skip 10)) {");
        builder.AppendLine("    $files = @(Get-ChildItem -LiteralPath $old.Directory -Force)");
        builder.AppendLine("    if ($files.Count -gt 32 -or ($files | Where-Object { $_.PSIsContainer -or ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 }).Count -gt 0) { continue }");
        builder.AppendLine("    foreach ($file in $files) { Remove-Item -LiteralPath $file.FullName -Force }");
        builder.AppendLine("    Remove-Item -LiteralPath $old.Directory -Force");
        builder.AppendLine("  }");
        builder.AppendLine("}");
        builder.AppendLine("try { Stop-Transcript | Out-Null } catch { }");
        return builder.ToString();
    }

    private static void EnsureSecureDirectories(string userRoot, string sid)
    {
        var common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var parent = Path.Combine(common, "ResponsivenessManager");
        var sharedRoot = Path.Combine(parent, "StartupCapture");
        EnsureNoReparsePoint(common);
        Directory.CreateDirectory(parent);
        EnsureNoReparsePoint(parent);
        Directory.CreateDirectory(sharedRoot);
        EnsureNoReparsePoint(sharedRoot);
        SetDirectoryAccess(sharedRoot, sid, includeUserRead: false);
        Directory.CreateDirectory(userRoot);
        EnsureNoReparsePoint(userRoot);
        SetDirectoryAccess(userRoot, sid, includeUserRead: true);
    }

    private static void EnsureStorageHeadroom(string userRoot)
    {
        var root = Path.GetPathRoot(userRoot);
        if (string.IsNullOrEmpty(root))
            throw new IOException("Unable to identify the startup capture storage volume.");
        var drive = new DriveInfo(root);
        const long minimumFreeBytes = 8L * 1024 * 1024 * 1024;
        if (drive.AvailableFreeSpace < minimumFreeBytes)
            throw new IOException("At least 8 GB of free space is required for bounded capture, merge, and analysis.");
    }

    private static void SetDirectoryAccess(string path, string userSid, bool includeUserRead)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        var inherited = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl,
            inherited,
            PropagationFlags.None,
            AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            FileSystemRights.FullControl,
            inherited,
            PropagationFlags.None,
            AccessControlType.Allow));
        if (includeUserRead)
        {
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(userSid),
                FileSystemRights.ReadAndExecute,
                inherited,
                PropagationFlags.None,
                AccessControlType.Allow));
        }
        else
        {
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                FileSystemRights.Traverse,
                InheritanceFlags.None,
                PropagationFlags.None,
                AccessControlType.Allow));
        }
        new DirectoryInfo(path).SetAccessControl(security);
    }

    private static void EnsureNoReparsePoint(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Refusing to use reparse-point storage: {path}");
    }

    private static string SharedRoot() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "ResponsivenessManager",
        "StartupCapture");

    private static string UserRoot(string sid) => Path.Combine(SharedRoot(), sid);

    private static string CurrentUserSid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value ?? throw new InvalidOperationException("The current Windows user SID is unavailable.");
    }

    private static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static void EnsureWindows()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Next-boot recording is supported only on Windows.");
    }

    private static bool DirectoryExists(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.Directory) != 0;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static bool FileExists(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) != 0)
                throw new InvalidDataException($"Refusing to read non-regular capture file: {path}");
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static List<(string Directory, StartupRecordingManifest Manifest)> ReadManifests(string root)
    {
        var manifests = new List<(string, StartupRecordingManifest)>();
        foreach (var directory in Directory.EnumerateDirectories(root, "*", SearchOption.TopDirectoryOnly))
        {
            EnsureNoReparsePoint(directory);
            var id = Path.GetFileName(directory);
            if (!Guid.TryParseExact(id, "D", out _))
                throw new InvalidDataException($"Unexpected directory in startup-capture storage: {id}");
            var path = Path.Combine(directory, "manifest.json");
            if (!FileExists(path))
                throw new InvalidDataException($"Capture directory {id} has no ownership manifest.");
            var manifest = ReadJson<StartupRecordingManifest>(path, MaximumManifestBytes);
            if (manifest.SchemaVersion != 1 ||
                !string.Equals(manifest.Id, id, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(manifest.OwnerSid, Path.GetFileName(root), StringComparison.Ordinal))
                throw new InvalidDataException($"Capture directory {id} has an invalid ownership manifest.");
            if (manifest.State is not ("Preparing" or "Armed" or "Recording" or "Completed" or "Failed" or "Cancelled"))
                throw new InvalidDataException($"Capture directory {id} has an unknown state.");
            if (manifest.Inventory.Length > MaximumInventoryEntries)
                throw new InvalidDataException($"Capture {id} inventory exceeds the bounded size.");
            if (manifest.MaximumDurationSeconds is <= 0 or > StartupCaptureAnalyzer.MaximumDurationSeconds)
                throw new InvalidDataException($"Capture {id} has an invalid analysis duration.");
            if (manifest.PostLogonDurationSeconds is not (0 or 300 or 600 or 900))
                throw new InvalidDataException($"Capture {id} has an invalid post-logon duration.");
            manifests.Add((directory, manifest));
        }
        return manifests;
    }

    internal static T ReadJson<T>(string path, long? maximumBytes = null)
    {
        if (!FileExists(path))
            throw new FileNotFoundException("Required capture metadata is missing.", path);
        var length = new FileInfo(path).Length;
        if (length <= 0 || (maximumBytes is { } limit && length > limit))
            throw new InvalidDataException($"Capture metadata exceeds its bounded size: {path}");
        using var stream = File.OpenRead(path);
        var value = JsonSerializer.Deserialize<T>(stream, JsonOptions);
        return value ?? throw new InvalidDataException($"Capture metadata is empty: {path}");
    }

    private static void WriteManifest(string runDirectory, StartupRecordingManifest manifest)
    {
        var json = JsonSerializer.Serialize(manifest, JsonOptions);
        if (Encoding.UTF8.GetByteCount(json) > MaximumManifestBytes)
            throw new InvalidDataException("Capture manifest exceeds the bounded size.");
        WriteJsonAtomically(Path.Combine(runDirectory, "manifest.json"), manifest);
    }

    private static void TryWriteManifest(string runDirectory, StartupRecordingManifest manifest)
    {
        try
        {
            WriteManifest(runDirectory, manifest);
        }
        catch
        {
        }
    }

    internal static void WriteJsonAtomically<T>(string path, T value, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".next";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                JsonSerializer.Serialize(stream, value, JsonOptions);
                stream.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private static void EnsureWprSuccess(WprCommandResult result, string operation)
    {
        if (result.ExitCode == 0)
            return;
        throw new IOException($"{operation} failed (wpr.exe exit {result.ExitCode}): {BoundDetail(result.StandardError + " " + result.StandardOutput)}");
    }

    private static string Ps(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static string BoundDetail(string value)
    {
        value = value.Trim();
        return value.Length <= 1_000 ? value : value[..1_000];
    }

    private static void DeleteExactFile(string path)
    {
        if (FileExists(path))
            File.Delete(path);
    }

    private static void DeleteOwnedRunDirectory(
        string root,
        string runDirectory,
        StartupRecordingManifest manifest)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullDirectory = Path.GetFullPath(runDirectory);
        if (!fullDirectory.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFileName(fullDirectory), manifest.Id, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Refusing to remove a directory outside the exact owned capture.");
        EnsureNoReparsePoint(fullDirectory);
        var children = Directory.GetFileSystemEntries(fullDirectory);
        foreach (var child in children)
        {
            var attributes = File.GetAttributes(child);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException($"Refusing to recursively remove capture content: {child}");
            File.Delete(child);
        }
        Directory.Delete(fullDirectory, recursive: false);
    }

    private static void PruneHistory(
        string root,
        string sid,
        IReadOnlyList<(string Directory, StartupRecordingManifest Manifest)> manifests,
        CancellationToken cancellationToken)
    {
        var keep = manifests
            .Where(item => item.Manifest.State == "Completed")
            .OrderByDescending(item => item.Manifest.StartedUtc)
            .Take(HistoryLimit)
            .Select(item => item.Manifest.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var item in manifests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.Manifest.State != "Completed" || keep.Contains(item.Manifest.Id))
                continue;
            if (!string.Equals(item.Manifest.OwnerSid, sid, StringComparison.Ordinal))
                throw new InvalidDataException("History ownership changed during retention.");
            DeleteOwnedRunDirectory(root, item.Directory, item.Manifest);
        }
    }

    private static async Task<SemaphoreLease?> AcquireOperationLockAsync(CancellationToken cancellationToken)
    {
        var semaphore = new Semaphore(1, 1, @"Global\ResponsivenessManager.StartupCapture.Arm");
        var acquired = false;
        try
        {
            var waitResult = await Task.Run(() =>
                WaitHandle.WaitAny(
                    new WaitHandle[] { semaphore, cancellationToken.WaitHandle },
                    TimeSpan.FromSeconds(10))).ConfigureAwait(false);
            if (waitResult == WaitHandle.WaitTimeout)
            {
                semaphore.Dispose();
                return null;
            }
            if (waitResult != 0)
                cancellationToken.ThrowIfCancellationRequested();

            acquired = true;
            cancellationToken.ThrowIfCancellationRequested();
            var lease = new SemaphoreLease(semaphore);
            acquired = false;
            return lease;
        }
        catch
        {
            if (acquired)
                semaphore.Release();
            semaphore.Dispose();
            throw;
        }
    }

    private sealed class SemaphoreLease(Semaphore semaphore) : IDisposable
    {
        private Semaphore? _semaphore = semaphore;

        public void Dispose()
        {
            var current = Interlocked.Exchange(ref _semaphore, null);
            if (current is null)
                return;
            current.Release();
            current.Dispose();
        }
    }

    private sealed record WprCommandResult(int ExitCode, string StandardOutput, string StandardError);
}
