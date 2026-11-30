using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using ResponsivenessManager.Core.Updates;

namespace ResponsivenessManager;

public sealed partial class MainWindow
{
    private readonly CancellationTokenSource updateLifetime = new();
    private bool updateBusy;
    private string? preparedUpdateScript;
    private ProtectedUpdateWorkspace? preparedWorkspace;
    private UpdatePathGuard? preparedTargetGuard;
    private Process? preparedHelper;
    private MenuFlyoutItem? updateMenuItem;
    private static string UpdateDirectory => ProtectedUpdateWorkspace.DefaultRoot;
    private static Version CurrentAppVersion => typeof(App).Assembly.GetName().Version ?? new Version(0, 0, 0);

    private void InitializeUpdates()
    {
        updateMenuItem = new MenuFlyoutItem { Text = $"Check for updates… (v{CurrentAppVersion.ToString(3)})" };
        updateMenuItem.Click += async (_, _) =>
        {
            if (preparedUpdateScript is not null)
            {
                var pendingJob = Path.GetDirectoryName(preparedUpdateScript)!;
                File.WriteAllText(Path.Combine(pendingJob, "cancel"), "cancel");
                if (preparedHelper is not null) await preparedHelper.WaitForExitAsync();
                preparedUpdateScript = null;
                preparedWorkspace?.Dispose();
                preparedWorkspace = null;
                preparedTargetGuard?.Dispose();
                preparedTargetGuard = null;
                preparedHelper?.Dispose();
                preparedHelper = null;
                updateMenuItem.Text = $"Check for updates… (v{CurrentAppVersion.ToString(3)})";
                try { Directory.Delete(pendingJob, true); Notify("Pending update cancelled. Nothing was installed."); }
                catch (Exception exception) { Notify($"Pending update cancelled; remove staging manually: {pendingJob}. {exception.Message}"); }
                return;
            }
            await CheckForUpdatesAsync(manual: true);
        };
        ((MenuBarItem)Menu.Items[0]).Items.Insert(6, updateMenuItem);
        Root.Loaded += UpdatesLoaded;
        Closed += (_, _) =>
        {
            updateLifetime.Cancel();
            // The helper has acknowledged that it owns its own guards before Close is requested.
            preparedWorkspace?.Dispose();
            preparedTargetGuard?.Dispose();
            preparedHelper?.Dispose();
        };
    }

    private async void UpdatesLoaded(object sender, RoutedEventArgs args)
    {
        Root.Loaded -= UpdatesLoaded;
        try
        {
            if (Directory.Exists(UpdateDirectory))
            {
                using var anchor = UpdatePathGuard.LockAnchor(Path.GetDirectoryName(UpdateDirectory)!);
                using var rootGuard = UpdatePathGuard.LockBoundary(UpdateDirectory);
                foreach (var directory in Directory.GetDirectories(UpdateDirectory).OrderByDescending(Directory.GetLastWriteTimeUtc).Take(20))
                {
                    using var jobGuard = UpdatePathGuard.LockBoundary(directory);
                    var resultPath = Path.Combine(directory, "result.json");
                    if (!File.Exists(resultPath)) continue;
                    string json;
                    using (var resultGuard = UpdatePathGuard.LockPath(resultPath, true, true))
                        json = await File.ReadAllTextAsync(resultPath, updateLifetime.Token);
                    using var result = JsonDocument.Parse(json);
                    var message = result.RootElement.GetProperty("Message").GetString() ?? "Update completed.";
                    if (result.RootElement.GetProperty("Success").GetBoolean()) Notify(message);
                    else await ShowUpdateMessageAsync("Previous update needs attention", message);
                    File.Delete(resultPath);
                }
            }
            await Task.Delay(TimeSpan.FromSeconds(4), updateLifetime.Token);
            await CheckForUpdatesAsync(manual: false);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { if (!closed) Notify($"Update check could not start: {exception.Message}"); }
    }

    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (closed || updateBusy || preparedUpdateScript is not null) return;
        updateBusy = true;
        string? job = null;
        ProtectedUpdateWorkspace? workspace = null;
        UpdatePathGuard? targetGuard = null;
        Process? helper = null;
        var retainJobForDiagnostics = false;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(updateLifetime.Token);
        // Bound slow metadata requests separately from the much larger asset download.
        cancellation.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            using var http = GitHubReleaseClient.CreateHttpClient();
            var client = new GitHubReleaseClient(http);
            if (manual) Notify("Checking GitHub for stable releases…");
            var update = await client.CheckAsync(CurrentAppVersion, cancellation.Token);
            cancellation.CancelAfter(Timeout.InfiniteTimeSpan);
            if (closed) return;
            if (update is null)
            {
                if (manual) await ShowUpdateMessageAsync("No updates available", $"Current version: {CurrentAppVersion.ToString(3)}. No newer stable release is available.");
                return;
            }
            if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
                throw new NotSupportedException("Automatic installation is available only for x64. No files have been downloaded.");
            UpdatePackage.ValidateInstallDirectory(AppContext.BaseDirectory);
            targetGuard = await Task.Run(() => UpdatePathGuard.LockInstallation(AppContext.BaseDirectory), cancellation.Token);
            var consent = NewDialog($"Update available: v{update.Version}");
            consent.Content = $"Current version: v{CurrentAppVersion.ToString(3)}\n\n" +
                $"Download {GitHubReleaseClient.AssetName} ({update.Size / 1024d / 1024d:F1} MiB) from {GitHubReleaseClient.Repository}?\n\n" +
                "These binaries are UNSIGNED: there is no code-signing certificate. HTTPS and the SHA-256 digest supplied by GitHub " +
                "will be verified, but a digest is not a publisher signature.\n\n" +
                "This framework-dependent package requires the .NET 11 Desktop Runtime (x64), installed separately.\n\n" +
                "Downloading does not install. You will be asked again before closing the app, replacing application files, and restarting. " +
                "Settings and recordings are preserved; replaced application files are backed up.";
            consent.PrimaryButtonText = "Download unsigned update";
            consent.CloseButtonText = "Not now";
            consent.DefaultButton = ContentDialogButton.Close;
            if (await ShowDialogAsync(consent) != ContentDialogResult.Primary || closed) return;
            // Establish the ACL/owner/integrity boundary before creating even the ZIP or extraction directory.
            workspace = ProtectedUpdateWorkspace.CreateDefault();
            job = workspace.DirectoryPath;
            var archive = Path.Combine(job, "release.zip");
            var stage = Path.Combine(job, "stage");
            var progress = NewDialog("Downloading and verifying update");
            progress.Content = "Downloading over HTTPS, checking GitHub's SHA-256 digest, and safely extracting. The installed app has not changed.";
            progress.CloseButtonText = "Cancel";
            progress.Closing += (_, _) => cancellation.Cancel();
            // Start the modal first; the operation hides it once finished. Closing it cancels all remaining staging work.
            var progressTask = ShowDialogAsync(progress);
            try
            {
                await Task.Run(async () =>
                {
                    await client.DownloadAsync(update, archive, cancellation.Token);
                    UpdatePackage.Extract(archive, stage, cancellation.Token);
                    var assemblyVersion = AssemblyName.GetAssemblyName(Path.Combine(stage, "ResponsivenessManager.dll")).Version;
                    if (assemblyVersion is null || new Version(assemblyVersion.Major, assemblyVersion.Minor, Math.Max(0, assemblyVersion.Build)) != update.Version)
                        throw new InvalidDataException("The downloaded application's assembly version does not match the release tag.");
                    File.Delete(archive);
                }, cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
            }
            finally
            {
                progress.Hide();
                await progressTask;
            }
            if (closed) return;
            // Hide triggers Closing too, so use the lifetime token after successful download.
            var install = NewDialog("Install update and restart?");
            install.Content = $"v{update.Version} passed SHA-256 verification. The binaries remain UNSIGNED.\n\n" +
                "Save any work before continuing. The app will shut down normally; the installer waits for the process to exit " +
                "and will not force-stop workers. Application files are backed up and restored if replacement fails. " +
                "User settings and recordings are not deleted. A write-protected installation must be updated manually.";
            install.PrimaryButtonText = "Install and restart";
            install.CloseButtonText = "Cancel";
            install.DefaultButton = ContentDialogButton.Close;
            if (await ShowDialogAsync(install) != ContentDialogResult.Primary || closed) return;
            Notify("Preparing the verified update installer…");
            var script = await Task.Run(() => UpdateInstaller.Prepare(stage, AppContext.BaseDirectory, job,
                Path.Combine(job, "result.json"), updateLifetime.Token), updateLifetime.Token);
            if (closed) return;
            workspace.Seal();
            var startInfo = UpdateInstaller.CreateStartInfo(script);
            startInfo.RedirectStandardError = true;
            retainJobForDiagnostics = true;
            helper = Process.Start(startInfo)
                ?? throw new IOException("Windows did not start the protected update helper.");
            var helperErrors = helper.StandardError.ReadToEndAsync(); // Drain immediately; compiler/policy errors must not block startup.
            // No guard-release / executable-script bootstrap race: require the helper's acknowledgement
            // before closing the parent or releasing its immutable-file and ancestor handles.
            var ready = Path.Combine(job, "ready");
            var deadline = DateTime.UtcNow.AddSeconds(UpdateInstaller.InstallerReadyTimeoutSeconds);
            while (!File.Exists(ready))
            {
                if (helper.HasExited)
                {
                    var error = await helperErrors;
                    var resultPath = Path.Combine(job, "result.json");
                    if (File.Exists(resultPath))
                    {
                        using var resultGuard = UpdatePathGuard.LockPath(resultPath, true, true);
                        using var result = JsonDocument.Parse(await File.ReadAllTextAsync(resultPath));
                        error = result.RootElement.GetProperty("Message").GetString() + "\n" + error;
                    }
                    if (error.Length > 8192) error = error[^8192..];
                    File.WriteAllText(Path.Combine(job, "bootstrap-error.txt"), error);
                    throw new IOException($"The protected updater exited before readiness. No files were replaced. {error}\nDiagnostics: {job}");
                }
                if (DateTime.UtcNow > deadline)
                    throw new IOException($"The protected updater did not become ready. No files were replaced. Diagnostics: {job}");
                await Task.Delay(100, updateLifetime.Token);
            }
            preparedUpdateScript = script;
            preparedWorkspace = workspace;
            workspace = null;
            preparedTargetGuard = targetGuard;
            targetGuard = null;
            preparedHelper = helper;
            helper = null;
            job = null; // Installer owns staging from here, but starts only if normal window shutdown completes.
            if (updateMenuItem is not null) updateMenuItem.Text = "Cancel pending update";
            Notify("Update prepared. Waiting for normal shutdown before installing and restarting…");
            Close();
        }
        catch (OperationCanceledException)
        {
            if (!closed) Notify("Update check or download cancelled/timed out. Nothing was installed.");
        }
        catch (Exception exception)
        {
            if (!closed)
            {
                var message = $"Update unavailable: {exception.Message}";
                if (manual || job is not null) await ShowUpdateMessageAsync("Update could not be completed", message);
                else Notify(message);
            }
        }
        finally
        {
            if (helper is not null && job is not null)
            {
                try
                {
                    File.WriteAllText(Path.Combine(job, "cancel"), "cancel");
                    // Keep the guards alive until the helper exits; do not kill an elevated process during a transaction.
                    await helper.WaitForExitAsync();
                }
                catch (Exception exception) { Debug.WriteLine(exception); }
                helper.Dispose();
            }
            workspace?.Dispose();
            targetGuard?.Dispose();
            if (job is not null && !retainJobForDiagnostics)
            {
                try { Directory.Delete(job, true); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    if (!closed) Notify($"Update staging could not be removed: {job}. {exception.Message}");
                }
            }
            updateBusy = false;
        }
    }

    private async Task ShowUpdateMessageAsync(string title, string message)
    {
        if (closed) return;
        Notify(message);
        var dialog = NewDialog(title);
        dialog.Content = message;
        dialog.CloseButtonText = "Close";
        await ShowDialogAsync(dialog);
    }
}
