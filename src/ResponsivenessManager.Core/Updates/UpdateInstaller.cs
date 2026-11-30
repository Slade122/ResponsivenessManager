using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ResponsivenessManager.Core.Updates;

/// <summary>Prepares a detached Windows PowerShell helper. No installed file changes until the parent has exited.</summary>
public static class UpdateInstaller
{
    // Compilation/system-module cold start is separate from the authorization protocol.
    public const int HelperBootstrapTimeoutSeconds = 90;
    public const int InstallerReadyTimeoutSeconds = 2 * HelperBootstrapTimeoutSeconds + 15;
    public static string Prepare(string stage, string target, string jobDirectory, string resultPath, CancellationToken cancellationToken = default)
    {
        UpdatePackage.ValidateInstallDirectory(target);
        using var protectedJob = UpdatePathGuard.LockTree(jobDirectory, true);
        using var protectedStage = UpdatePathGuard.LockTree(stage, true);
        using var protectedTarget = UpdatePathGuard.LockInstallation(target);
        if (!Path.GetFullPath(stage).StartsWith(Path.GetFullPath(jobDirectory) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFullPath(resultPath).StartsWith(Path.GetFullPath(jobDirectory) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Staging and diagnostics must be inside the protected job.");
        // Check write access while the UI is still available. No elevation or forced process termination.
        var probe = Path.Combine(target, $".rm-update-probe-{Guid.NewGuid():N}");
        using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
        var files = Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories).Select(path =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new
            {
                Path = UpdatePackage.SafeRelativePath(Path.GetRelativePath(stage, path)),
                Hash = HashFile(path)
            };
        }).ToArray();
        using var parent = Process.GetCurrentProcess();
        var plan = new
        {
            Target = Path.GetFullPath(target),
            Stage = Path.GetFullPath(stage),
            Backup = Path.Combine(Path.GetFullPath(jobDirectory), "backup"),
            ParentId = parent.Id,
            ParentStarted = parent.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ResultPath = Path.GetFullPath(resultPath),
            Files = files
        };
        var scriptPath = Path.Combine(jobDirectory, "install.ps1");
        File.WriteAllText(Path.Combine(jobDirectory, "plan.json"), JsonSerializer.Serialize(plan), Encoding.UTF8);
        File.WriteAllText(scriptPath, Script, Encoding.UTF8);
        File.WriteAllText(Path.Combine(jobDirectory, "recover.ps1"), BuildScript(recover: true), Encoding.UTF8);
        File.WriteAllText(Path.Combine(jobDirectory, "RECOVERY.txt"),
            "Recovery does not require the application or its .NET runtime to start.\r\n" +
            "From a trusted Windows PowerShell administrator session, run:\r\n& '" +
            Path.Combine(jobDirectory, "recover.ps1").Replace("'", "''") +
            "'\r\nClose all application instances first. Do not edit the plan, journal, or backups. " +
            "Recovery verifies protected paths and backup hashes, retains backups, and can be retried after interruption.\r\n",
            Encoding.UTF8);
        return scriptPath;
    }

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    public static ProcessStartInfo CreateStartInfo(string scriptPath)
    {
        using var verifiedScript = UpdatePathGuard.LockPath(scriptPath, true, true);
        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(scriptPath)!
        };
        // Do not let medium-writable module paths, compiler temp paths, or CLR profiler variables
        // become code inputs to an elevated PowerShell process.
        start.Environment.Clear();
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var powershell = Path.GetDirectoryName(start.FileName)!;
        start.Environment["SystemRoot"] = windows;
        start.Environment["WINDIR"] = windows;
        start.Environment["SystemDrive"] = Path.GetPathRoot(windows);
        start.Environment["ComSpec"] = Path.Combine(system, "cmd.exe");
        start.Environment["PATH"] = system + ";" + powershell;
        start.Environment["PSModulePath"] = Path.Combine(powershell, "Modules");
        // PowerShell documents NUL as the Windows opt-out for its asynchronous per-user module cache.
        start.Environment["PSModuleAnalysisCachePath"] = "NUL";
        start.Environment["TEMP"] = start.WorkingDirectory;
        start.Environment["TMP"] = start.WorkingDirectory;
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", scriptPath })
            start.ArgumentList.Add(argument);
        return start;
    }

    public static ProcessStartInfo CreateRecoveryStartInfo(string jobDirectory, int waitProcess = 0, string waitStarted = "")
    {
        var start = CreateStartInfo(Path.Combine(jobDirectory, "recover.ps1"));
        if (waitProcess > 0)
        {
            start.ArgumentList.Add("-WatchProcess");
            start.ArgumentList.Add(waitProcess.ToString(System.Globalization.CultureInfo.InvariantCulture));
            start.ArgumentList.Add("-WatchStarted");
            start.ArgumentList.Add(waitStarted);
        }
        return start;
    }

    /// <summary>Called before constructing the GUI. A recovery worker waits for this process to exit before restoring files.</summary>
    public static bool StartPendingRecovery(string installation) =>
        StartPendingRecovery(installation, ProtectedUpdateWorkspace.DefaultRoot, TimeSpan.FromSeconds(30));

    // Explicit protected root/timeout keep startup handoff tests off real installation/job paths.
    internal static bool StartPendingRecovery(string installation, string protectedRoot, TimeSpan readinessTimeout, TimeSpan? bootstrapTimeout = null)
    {
        if (readinessTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(readinessTimeout));
        var initializationTimeout = bootstrapTimeout ?? TimeSpan.FromSeconds(HelperBootstrapTimeoutSeconds);
        if (initializationTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(bootstrapTimeout));
        string job = "";
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            try { job = UpdateTransaction.FindActiveJob(installation); break; }
            catch (Exception exception) when (UpdateTransaction.IsSharingViolation(exception) && DateTime.UtcNow < deadline)
            {
                // A just-restarted app may arrive before the installer finishes releasing its commit lock.
                Thread.Sleep(100);
            }
        }
        if (string.IsNullOrEmpty(job)) return false;
        using var root = UpdatePathGuard.LockAnchor(Path.GetDirectoryName(protectedRoot)!);
        using var boundary = UpdatePathGuard.LockBoundary(protectedRoot);
        if (!Path.GetFullPath(job).StartsWith(Path.GetFullPath(protectedRoot) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            Path.GetDirectoryName(Path.GetFullPath(job)) != Path.GetFullPath(protectedRoot))
            throw new IOException("The active recovery job is outside the protected updater directory.");
        using var inputs = UpdatePathGuard.LockBoundary(job);
        using var script = UpdatePathGuard.LockPath(Path.Combine(job, "recover.ps1"), true, true);
        using var current = Process.GetCurrentProcess();
        var token = Guid.NewGuid().ToString("N");
        var attempt = Path.Combine(job, "startup-" + token);
        var start = CreateRecoveryStartInfo(job, current.Id,
            current.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
        start.ArgumentList.Add("-StartupToken");
        start.ArgumentList.Add(token);
        start.RedirectStandardError = true;
        using var worker = Process.Start(start)
            ?? throw new IOException("Could not start standalone update recovery. See " + Path.Combine(job, "RECOVERY.txt"));
        var diagnostics = new StringBuilder();
        worker.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is null) return;
            lock (diagnostics)
            {
                diagnostics.AppendLine(args.Data);
                if (diagnostics.Length > 8192) diagnostics.Remove(0, diagnostics.Length - 8192);
            }
        };
        worker.BeginErrorReadLine();
        string DiagnosticText() { lock (diagnostics) return diagnostics.ToString(); }
        try
        {
            File.WriteAllText(attempt + ".worker", JsonSerializer.Serialize(new
            {
                worker.Id,
                Started = worker.StartTime.ToUniversalTime().Ticks
            }));
            var elapsed = Stopwatch.StartNew();
            var identity = worker.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            string WaitForAcknowledgment(string phase, string? expected = null)
            {
                while (true)
                {
                    if (worker.HasExited)
                    {
                        worker.WaitForExit(200); // Never wait indefinitely for an inherited stderr pipe.
                        throw new IOException($"Recovery helper exited before startup handoff completed (exit code {worker.ExitCode}, phase {phase}). See {Path.Combine(job, "RECOVERY.txt")}\n{DiagnosticText()}");
                    }
                    var budget = phase == "bootstrapped" ? initializationTimeout : readinessTimeout;
                    if (elapsed.Elapsed >= budget)
                        throw new IOException($"Recovery helper startup acknowledgment timed out ({phase}). No recovery was authorized. See {Path.Combine(job, "RECOVERY.txt")}\n{DiagnosticText()}");
                    var path = attempt + "." + phase;
                    if (File.Exists(path))
                    {
                        try
                        {
                            using var acknowledgment = UpdatePathGuard.LockPath(path, true, true);
                            var value = File.ReadAllText(path);
                            if (phase == "bootstrapped" && value == identity) return value;
                            if (phase != "bootstrapped" && (value == identity + ":recover" || value == identity + ":continue") &&
                                (expected is null || value == expected)) return value;
                        }
                        catch (Exception exception) when (UpdateTransaction.IsSharingViolation(exception)) { }
                    }
                    Thread.Sleep(50);
                }
            }
            WaitForAcknowledgment("bootstrapped");
            elapsed.Restart();
            var decision = WaitForAcknowledgment("ready");
            File.WriteAllText(attempt + ".request", identity);
            WaitForAcknowledgment("accepted", decision);
            if (worker.HasExited) throw new IOException("Recovery helper exited before startup authorization.");
            // Only a positively acknowledged launch receives authorization. On any earlier failure
            // the helper must exit without recovery, even if cancellation cannot be written.
            File.WriteAllText(attempt + ".authorized", identity);
            return decision == identity + ":recover";
        }
        catch
        {
            try { File.WriteAllText(attempt + ".cancel", "cancel"); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    // Kept here rather than requiring another runtime, worker project, or installed dependency.
    // The helper never kills any process. A blocked shutdown times out without touching the installation.
    internal static string Script => BuildScript(recover: false);

    private static string BuildScript(bool recover)
    {
        var source = new StringBuilder();
        foreach (var name in new[] { "UpdatePathGuard", "UpdateTransaction" })
        {
            using var stream = typeof(UpdatePathGuard).Assembly.GetManifestResourceStream($"ResponsivenessManager.Core.Updates.{name}.cs")
                ?? throw new IOException("Update security guard resource is missing.");
            using var reader = new StreamReader(stream);
            source.AppendLine(reader.ReadToEnd());
        }
        return "param([switch]$Recover = $" + (recover ? "true" : "false") +
            ", [int]$WatchProcess = 0, [string]$WatchStarted = '', " +
            "[ValidatePattern('^[0-9a-f]{32}$')][string]$StartupToken = '')\n" +
            "function Write-HelperTrace([string] $phase) { $line = '[{0:o}] helper {1}: {2}' -f [DateTime]::UtcNow, $PID, $phase; " +
            "try { [Console]::Error.WriteLine($line) } catch { }; " +
            "if ($script:helperTracePath) { try { [IO.File]::AppendAllText($script:helperTracePath, $line + [Environment]::NewLine) } catch { } } }\n" +
            "Write-HelperTrace 'compile-start'\n" +
            "$guardSource = @'\n" + source + "\n'@\nAdd-Type -TypeDefinition $guardSource " +
            "-ReferencedAssemblies 'System.dll','System.Core.dll','System.Xml.dll','System.Runtime.Serialization.dll' -ErrorAction Stop\n" +
            "Write-HelperTrace 'compile-complete'\n" +
            ScriptBody.Replace("__BOOTSTRAP_TIMEOUT__", HelperBootstrapTimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private const string ScriptBody = """
        $ErrorActionPreference = 'Stop'
        $jobGuard = [ResponsivenessManager.Core.Updates.UpdatePathGuard]::LockBoundary($PSScriptRoot)
        $planGuard = [ResponsivenessManager.Core.Updates.UpdatePathGuard]::LockPath((Join-Path $PSScriptRoot 'plan.json'), $true, $true)
        $plan = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'plan.json') -Raw | ConvertFrom-Json
        # Disk diagnostics start only AFTER the job and immutable plan are protected and verified.
        $script:helperTracePath = Join-Path $PSScriptRoot ('helper-' + $PID + '.log')
        Write-HelperTrace 'protected-inputs-verified'
        if ($StartupToken) {
            # This is initialization progress, NOT readiness or permission to modify installed files.
            [IO.File]::WriteAllText((Join-Path $PSScriptRoot ('startup-' + $StartupToken + '.bootstrapped')), $PID.ToString([Globalization.CultureInfo]::InvariantCulture))
        }
        $transaction = $null
        $exited = $false
        $installed = $false
        $treeGuard = $null
        $installGuard = $null
        $recoveryGuard = $null
        $targetGuard = $null
        $restartTrusted = $false
        $suppressRestart = $false
        function Test-WatchedExited([int] $processId, [string] $started) {
            $watched = Get-Process -Id $processId -ErrorAction SilentlyContinue
            if (-not $watched) { return $true }
            try { return $watched.StartTime.ToUniversalTime().Ticks.ToString() -ne $started -or $watched.HasExited }
            catch { return $watched.HasExited }
        }
        function Test-ParentExited {
            $parent = Get-Process -Id $plan.ParentId -ErrorAction SilentlyContinue
            if (-not $parent) { return $true }
            try { return $parent.StartTime.ToUniversalTime().Ticks.ToString() -ne $plan.ParentStarted -or $parent.HasExited }
            catch { return $parent.HasExited }
        }
        function Test-StartupCancelled {
            return $StartupToken -and (Test-Path -LiteralPath (Join-Path $PSScriptRoot ('startup-' + $StartupToken + '.cancel')))
        }
        function Wait-StartupHandoff([bool] $continueStartup) {
            if (-not $StartupToken) { return $true }
            if ($WatchProcess -le 0 -or -not $WatchStarted) { throw 'Startup recovery requires an exact parent process identity.' }
            $attempt = Join-Path $PSScriptRoot ('startup-' + $StartupToken)
            $identity = $PID.ToString([Globalization.CultureInfo]::InvariantCulture)
            $acknowledgment = $identity + $(if ($continueStartup) { ':continue' } else { ':recover' })
            $deadline = [DateTime]::UtcNow.AddSeconds(35)
            if (Test-StartupCancelled) { return $false }
            # Called only after compilation, plan, installation and recovery-script guards succeed.
            [IO.File]::WriteAllText(($attempt + '.ready'), $acknowledgment)
            Write-HelperTrace ('startup-ready ' + $acknowledgment)
            foreach ($phase in @('request', 'authorized')) {
                while ($true) {
                    if ((Test-StartupCancelled) -or [DateTime]::UtcNow -gt $deadline) { return $false }
                    $path = $attempt + '.' + $phase
                    if ([IO.File]::Exists($path) -and [IO.File]::ReadAllText($path) -eq $identity) { break }
                    if (Test-WatchedExited $WatchProcess $WatchStarted) {
                        # The parent can publish authorization and exit between the preceding read
                        # and the process check. Re-read once after observing exit.
                        if ($phase -eq 'authorized' -and [IO.File]::Exists($path) -and [IO.File]::ReadAllText($path) -eq $identity) { break }
                        return $false
                    }
                    Start-Sleep -Milliseconds 50
                }
                if ($phase -eq 'request') { [IO.File]::WriteAllText(($attempt + '.accepted'), $acknowledgment) }
            }
            return $true
        }
        function Assert-PlainPath([string] $path) {
            $item = $path
            while ($item) {
                if (Test-Path -LiteralPath $item) {
                    if ((Get-Item -LiteralPath $item -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
                        throw "Linked update path refused: $item"
                    }
                }
                $item = [IO.Path]::GetDirectoryName($item)
            }
        }
        function Assert-Target {
            Assert-PlainPath $plan.Target
            $item = $plan.Target
            while ($item) {
                if ((Test-Path -LiteralPath (Join-Path $item '.git')) -or
                    (Get-ChildItem -LiteralPath $item -File -Force | Where-Object { $_.Name -like '*.sln*' -or $_.Name -like '*.*proj' })) {
                    throw 'Automatic installation is forbidden in source checkouts and build trees.'
                }
                $item = [IO.Path]::GetDirectoryName($item)
            }
        }
        function Start-App {
            Start-Process -FilePath (Join-Path $plan.Target 'ResponsivenessManager.exe') -WorkingDirectory $plan.Target -ErrorAction Stop | Out-Null
        }
        function Write-Result($success, [string] $message) {
            $json = @{ Success = $success; Message = $message } | ConvertTo-Json
            try { Set-Content -LiteralPath $plan.ResultPath -Value $json -Encoding UTF8 }
            catch { try { Set-Content -LiteralPath (Join-Path $PSScriptRoot 'result.json') -Value $json -Encoding UTF8 } catch { } }
        }
        function Get-Sha256([string] $path) {
            $stream = [IO.File]::OpenRead($path)
            $hash = [Security.Cryptography.SHA256]::Create()
            try { return [BitConverter]::ToString($hash.ComputeHash($stream)).Replace('-', '') }
            finally { $hash.Dispose(); $stream.Dispose() }
        }
        function Show-Error([string] $message) {
            try {
                Add-Type -AssemblyName System.Windows.Forms
                [Windows.Forms.MessageBox]::Show($message, 'Responsiveness Manager update', 'OK', 'Error') | Out-Null
            } catch { }
        }
        function Test-AppRunning {
            foreach ($process in Get-Process -Name 'ResponsivenessManager*','FrameOverlay' -ErrorAction SilentlyContinue) {
                if ($process.Path -and $process.Path.StartsWith($plan.Target + '\', [StringComparison]::OrdinalIgnoreCase)) { return $true }
            }
            return $false
        }
        function Test-OverlayRunning {
            $overlayPath = Join-Path $plan.Target 'FrameOverlay.exe'
            foreach ($process in Get-Process -Name 'FrameOverlay' -ErrorAction SilentlyContinue) {
                if ([string]::Equals($process.Path, $overlayPath, [StringComparison]::OrdinalIgnoreCase)) { return $true }
            }
            return $false
        }
        function Wait-OverlayExit {
            $overlayDeadline = [DateTime]::UtcNow.AddSeconds(30)
            while (Test-OverlayRunning) {
                if (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'cancel')) {
                    $script:suppressRestart = $true
                    throw 'Pending update cancelled while waiting for FrameOverlay to exit. Nothing was installed.'
                }
                if ([DateTime]::UtcNow -gt $overlayDeadline) {
                    throw 'FrameOverlay did not exit within 30 seconds. No update was installed. Close the overlay and retry; it was not force-killed.'
                }
                Start-Sleep -Milliseconds 100
            }
        }
        function Start-Watchdog {
            $start = New-Object Diagnostics.ProcessStartInfo
            $start.FileName = Join-Path ([Environment]::GetFolderPath('System')) 'WindowsPowerShell\v1.0\powershell.exe'
            $start.UseShellExecute = $false
            $start.CreateNoWindow = $true
            $start.WorkingDirectory = $PSScriptRoot
            $started = (Get-Process -Id $PID).StartTime.ToUniversalTime().Ticks.ToString()
            $start.Arguments = '-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' +
                (Join-Path $PSScriptRoot 'recover.ps1') + '" -WatchProcess ' + $PID + ' -WatchStarted ' + $started
            $start.EnvironmentVariables.Clear()
            foreach ($name in @('SystemRoot','WINDIR','SystemDrive','ComSpec','PATH','PSModulePath','PSModuleAnalysisCachePath','TEMP','TMP')) {
                $start.EnvironmentVariables[$name] = [Environment]::GetEnvironmentVariable($name)
            }
            $watchdog = [Diagnostics.Process]::Start($start)
            Write-HelperTrace ('watchdog-launched ' + $watchdog.Id)
            [IO.File]::WriteAllText((Join-Path $PSScriptRoot 'watchdog-id'), $watchdog.Id.ToString())
            [IO.File]::WriteAllText((Join-Path $PSScriptRoot 'watchdog-started'), $watchdog.StartTime.ToUniversalTime().Ticks.ToString())
            $deadline = [DateTime]::UtcNow.AddSeconds(__BOOTSTRAP_TIMEOUT__)
            while (-not (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'watchdog-ready'))) {
                if ($watchdog.HasExited -or [DateTime]::UtcNow -gt $deadline) {
                    throw 'The independent recovery watchdog did not become ready. No application files were changed.'
                }
                Start-Sleep -Milliseconds 50
            }
            $watchdog.Dispose()
        }
        try {
            Write-HelperTrace 'target-validation-start'
            if ($StartupToken) {
                # Full validation is serialized by OpenStartupRecovery's transaction lock.
                $targetGuard = [ResponsivenessManager.Core.Updates.UpdatePathGuard]::LockPath($plan.Target, $true, $false)
            }
            else { $targetGuard = [ResponsivenessManager.Core.Updates.UpdatePathGuard]::LockInstallation($plan.Target) }
            $restartTrusted = $true
            if ($Recover) {
                # Only immutable recovery inputs are pinned. The durable journal must remain atomically writable.
                $scriptGuard = [ResponsivenessManager.Core.Updates.UpdatePathGuard]::LockPath((Join-Path $PSScriptRoot 'recover.ps1'), $true, $true)
                try {
                    $continueStartup = $false
                    if ($StartupToken) {
                        $targetGuard.Dispose()
                        $targetGuard = $null
                        $transaction = [ResponsivenessManager.Core.Updates.UpdateTransaction]::OpenStartupRecovery($PSScriptRoot, $plan.Target)
                        $continueStartup = $transaction.CanContinueStartup()
                        if ($continueStartup) { $transaction.Complete() }
                        # The transaction lock remains held through the decision/acknowledgment.
                        # No installer or other recovery worker can supersede a partial job here.
                    }
                    if (-not (Wait-StartupHandoff $continueStartup)) { return }
                    if ($continueStartup) { return }
                    if ($WatchProcess -gt 0) {
                        [IO.File]::WriteAllText((Join-Path $PSScriptRoot 'watchdog-ready'), 'ready')
                        while (-not (Test-WatchedExited $WatchProcess $WatchStarted)) {
                            if (Test-StartupCancelled) { return }
                            Start-Sleep -Milliseconds 100
                        }
                    }
                    if (Test-StartupCancelled) { return }
                    if ($targetGuard) { $targetGuard.Dispose() }
                    $targetGuard = $null
                    $appRunning = Test-AppRunning
                    # Completed jobs must not overwrite the successful install result just because
                    # the newly launched app is running. Partial jobs cannot roll back under a live app.
                    if ($transaction) {
                        if ($appRunning) { throw 'Recovery deferred because another application instance is running.' }
                        $transaction.Rollback()
                    }
                    else { $transaction = [ResponsivenessManager.Core.Updates.UpdateTransaction]::OpenRecovery($PSScriptRoot, $plan.Target, $appRunning) }
                    if ($transaction.NeedsRestart) {
                        $restored = $transaction.State -eq 'RolledBackPendingRestart'
                        if (-not $appRunning) { Start-App }
                        $transaction.Complete()
                        Write-Result (-not $restored) $(if ($restored) { 'Interrupted update recovered. Previous application files restored and restarted.' } else { 'Completed update recovered and restarted.' })
                    }
                    elseif ($transaction.RecoveredUnchanged -and -not $appRunning -and (Test-ParentExited)) {
                        Start-App
                        $transaction.Complete()
                        Write-Result $false 'Interrupted update preparation recovered. No application files were changed; the previous app was restarted.'
                    }
                    else { $transaction.Complete() }
                    return
                } finally { $scriptGuard.Dispose() }
            }
            # Only immutable inputs, never compiler temporaries or the mutable journal.
            $treeGuard = [ResponsivenessManager.Core.Updates.UpdatePathGuard]::LockTree($plan.Stage, $true)
            $installGuard = [ResponsivenessManager.Core.Updates.UpdatePathGuard]::LockPath((Join-Path $PSScriptRoot 'install.ps1'), $true, $true)
            $recoveryGuard = [ResponsivenessManager.Core.Updates.UpdatePathGuard]::LockPath((Join-Path $PSScriptRoot 'recover.ps1'), $true, $true)
            Start-Watchdog
            # Ready is written only while both processes hold their path/artifact guards.
            [IO.File]::WriteAllText((Join-Path $PSScriptRoot 'ready'), 'ready')
            Write-HelperTrace 'installer-ready'
            $deadline = [DateTime]::UtcNow.AddMilliseconds(120000)
            while (-not (Test-ParentExited)) {
                if (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'cancel')) {
                    $suppressRestart = $true
                    throw 'Pending update cancelled. Nothing was installed.'
                }
                if ([DateTime]::UtcNow -gt $deadline) { throw 'Application shutdown timed out. No update was installed. Close all application windows and try again.' }
                Start-Sleep -Milliseconds 100
            }
            $exited = $true
            if (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'cancel')) {
                $suppressRestart = $true
                throw 'Pending update cancelled. Nothing was installed.'
            }
            Assert-Target
            # Do not replace files under another running instance, or kill workers belonging to any instance.
            foreach ($process in Get-Process -Name 'ResponsivenessManager*' -ErrorAction SilentlyContinue) {
                if ($process.Path -and $process.Path.StartsWith($plan.Target + '\', [StringComparison]::OrdinalIgnoreCase)) {
                    $suppressRestart = $true
                    throw 'Another application instance or worker is still running. Close it and retry.'
                }
            }
            Wait-OverlayExit
            if (Test-Path -LiteralPath $plan.Backup) { throw 'The update backup directory already exists.' }
            foreach ($file in $plan.Files) {
                $relative = [string] $file.Path
                if ([IO.Path]::IsPathRooted($relative) -or $relative -match '(^|[\\/])\.{1,2}([\\/]|$)' -or $relative.Contains(':')) {
                    throw 'Unsafe update plan path.'
                }
                $source = Join-Path $plan.Stage $relative
                $destination = Join-Path $plan.Target $relative
                Assert-PlainPath $source
                Assert-PlainPath $destination
                if ((Get-Sha256 $source) -ne $file.Hash) {
                    throw "Staged file verification failed: $relative"
                }
            }
            $targetGuard.Dispose()
            $targetGuard = $null
            $transaction = [ResponsivenessManager.Core.Updates.UpdateTransaction]::Begin($PSScriptRoot, $plan.Target,
                [string[]]@($plan.Files | ForEach-Object { $_.Path }), [string[]]@($plan.Files | ForEach-Object { $_.Hash }))
            for ($fileIndex = 0; $fileIndex -lt $plan.Files.Count; $fileIndex++) {
                $transaction.Install($fileIndex, $plan.Stage)
            }
            $transaction.CommitFiles()
            # A launch failure is still transactional: restore old files and try the old app.
            try { Start-App } catch { throw "Restart of installed update failed: $($_.Exception.Message)" }
            $transaction.Complete()
            $installed = $true
            # Backups deliberately survive success for manual recovery if the app later proves unhealthy.
            $message = "Update installed. Previous application files are retained in $($plan.Backup)."
            Write-Result $true $message
        } catch {
            $message = "Update failed: $($_.Exception.Message)"
            # The verified installation and all ancestors deny medium-integrity mutation through their
            # permanent ACLs. Release directory enumeration handles before Win32 rollback renames.
            if ($targetGuard) { $targetGuard.Dispose(); $targetGuard = $null }
            $rollbackErrors = [Collections.Generic.List[string]]::new()
            if ($transaction -and -not $Recover) {
                try { $transaction.Rollback(); $message += ' Previous application files restored.' }
                catch { $rollbackErrors.Add($_.Exception.Message) }
            }
            if ($Recover) { $rollbackErrors.Add('Recovery is incomplete; the durable journal and backups are retained. Run recover.ps1 again after resolving the error.') }
            if ($Recover) {
                try {
                    $previous = Get-Content -LiteralPath $plan.ResultPath -Raw | ConvertFrom-Json
                    if ($previous.Message) { $message = $previous.Message + ' Recovery attempt failed: ' + $message }
                } catch { }
            }
            if (-not $transaction -and (Test-Path -LiteralPath (Join-Path $plan.Target '.rm-update-transaction.json'))) {
                $suppressRestart = $true
                $message += ' An active recovery claim is retained. The independent recovery worker must resolve it before restart.'
            }
            if ($rollbackErrors.Count -gt 0) { $message += " ROLLBACK INCOMPLETE. See $($plan.Backup): " + ($rollbackErrors -join '; ') }
            $message += " Details and staging: $PSScriptRoot"
            $exited = Test-ParentExited
            if ($exited -and $restartTrusted -and -not $suppressRestart -and $rollbackErrors.Count -eq 0) {
                try {
                    Start-App
                    if ($transaction -and $transaction.NeedsRestart) { $transaction.Complete() }
                } catch { $message += " Restart failed: $($_.Exception.Message). Start ResponsivenessManager.exe manually or run recover.ps1." }
            }
            elseif ($exited -and -not $restartTrusted) { $message += ' Restart withheld because the installation could not be verified as protected. Restart manually from a trusted installation.' }
            Write-Result $false $message
            # A native message box remains available even when replacement/restart could not run.
            if ($exited -and -not $suppressRestart) { Show-Error $message }
        } finally {
            if ($transaction) { $transaction.Dispose() }
            if ($treeGuard) { $treeGuard.Dispose() }
            if ($installGuard) { $installGuard.Dispose() }
            if ($recoveryGuard) { $recoveryGuard.Dispose() }
            if ($targetGuard) { $targetGuard.Dispose() }
            $planGuard.Dispose()
            $jobGuard.Dispose()
            if ($installed) {
                try { Remove-Item -LiteralPath $plan.Stage -Recurse -Force } catch { }
            }
        }
        """;
}
