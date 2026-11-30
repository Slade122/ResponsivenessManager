using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using ResponsivenessManager.Core;
using ResponsivenessManager.Services;
using ResponsivenessManager.ViewModels;
using Windows.Storage.Pickers;

namespace ResponsivenessManager;

public sealed partial class MainWindow
{
    private readonly List<DefenderExclusionItem> allDefenderExclusions = [];
    private readonly List<DefenderAppAuditItem> allDefenderAppAudits = [];
    private DefenderExclusionSnapshot? defenderSnapshot;
    private bool defenderSettingsBusy;

    private async Task RefreshDefenderExclusionsAsync()
    {
        if (defenderSettingsBusy) return;
        defenderSettingsBusy = true;
        UpdateDefenderSettingsControls();
        DefenderExclusionStatus.Text = "Reading Microsoft Defender settings...";
        try
        {
            var snapshot = await DefenderExclusionService.ReadAsync();
            if (closed) return;
            defenderSnapshot = snapshot;
            RenderDefenderExclusions();
            await AuditRunningApplicationsAsync();
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or
            System.Text.Json.JsonException or UnauthorizedAccessException or IOException)
        {
            defenderSnapshot = null;
            allDefenderExclusions.Clear();
            allDefenderAppAudits.Clear();
            RenderDefenderLists();
            DefenderExclusionStatus.Text = $"Defender settings could not be read: {exception.Message}";
        }
        finally
        {
            defenderSettingsBusy = false;
            if (!closed) UpdateDefenderSettingsControls();
        }
    }

    private void RenderDefenderExclusions()
    {
        if (defenderSnapshot is not { } snapshot) return;

        static string Flag(bool? value) => value switch { true => "on", false => "off", _ => "unavailable" };
        DefenderExclusionStatus.Text = $"Antivirus {Flag(snapshot.AntivirusEnabled)} · Real-time {Flag(snapshot.RealTimeProtectionEnabled)}" +
            (snapshot.Mode is { Length: > 0 } mode ? $" · {mode}" : "") +
            (snapshot.PreferenceError is not null ? " · Exclusions unavailable" : "");
        ToolTipService.SetToolTip(DefenderExclusionStatus,
            $"Source: Windows Defender CIM provider. Signature: {snapshot.SignatureVersion ?? "Unavailable"}\n" +
            string.Join("\n", new[] { snapshot.StatusError, snapshot.PreferenceError }.Where(value => value is not null)));
        allDefenderExclusions.Clear();
        allDefenderExclusions.AddRange(snapshot.Paths.Select(value => new DefenderExclusionItem("PATH", value, "ExclusionPath")));
        allDefenderExclusions.AddRange(snapshot.Processes.Select(value => new DefenderExclusionItem("PROCESS", value, "ExclusionProcess")));
        allDefenderExclusions.AddRange(snapshot.Extensions.Select(value => new DefenderExclusionItem("EXTENSION", value, "ExclusionExtension")));
        RenderDefenderLists();
    }

    private void RenderDefenderLists()
    {
        if (defenderAuditTable is null) return;
        var appFilter = DefenderAppFilter.Text.Trim();
        var matchingApps = allDefenderAppAudits
            .Where(item => appFilter.Length == 0 || item.Name.Contains(appFilter, StringComparison.OrdinalIgnoreCase) ||
                item.Path.Contains(appFilter, StringComparison.OrdinalIgnoreCase) ||
                item.Coverage.Contains(appFilter, StringComparison.OrdinalIgnoreCase))
            .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        defenderAuditTable.EmptyMessage = defenderSnapshot?.PreferenceError is not null ? "App checks unavailable: exclusions could not be read."
            : appFilter.Length > 0 ? "No matching apps." : "No apps checked.";
        defenderAuditTable.SetRows(matchingApps);
        defenderAuditSection.SetSummary($"{matchingApps.Length:N0} of {allDefenderAppAudits.Count:N0} checked paths");

        var exclusionFilter = DefenderExclusionFilter.Text.Trim();
        var matchingExclusions = allDefenderExclusions
            .Where(item => exclusionFilter.Length == 0 || item.Category.Contains(exclusionFilter, StringComparison.OrdinalIgnoreCase) ||
                item.Value.Contains(exclusionFilter, StringComparison.OrdinalIgnoreCase))
            .OrderBy(item => item.Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Value, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        defenderExclusionTable.EmptyMessage = defenderSnapshot is null ? "Reading Defender settings."
            : defenderSnapshot.PreferenceError is not null ? "Exclusions unavailable."
            : exclusionFilter.Length > 0 ? "No matching exclusions." : "No exclusions reported.";
        defenderExclusionTable.SetRows(matchingExclusions);
        defenderExclusionSection.SetSummary(defenderSnapshot is null || defenderSnapshot.PreferenceError is not null
            ? "Reported exclusions unavailable" : $"{matchingExclusions.Length:N0} of {allDefenderExclusions.Count:N0} reported exclusions");
    }

    private async Task AuditRunningApplicationsAsync()
    {
        if (defenderSnapshot is not { } snapshot) return;
        if (snapshot.PreferenceError is not null)
        {
            allDefenderAppAudits.Clear();
            RenderDefenderLists();
            return;
        }
        for (var index = 0; index < allDefenderAppAudits.Count; index++)
        {
            var existing = allDefenderAppAudits[index];
            allDefenderAppAudits[index] = CreateAuditItem(existing.Name, existing.Path, snapshot);
        }
        var known = allDefenderAppAudits.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Limited-query image paths: no module walk, no access-denied exceptions, and off the UI thread.
        var running = await Task.Run(() =>
        {
            var found = new List<(string Name, string Path)>();
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    if (Core.ResourceMonitor.ProcessDetails.ImagePath(process.Id, "") is { } path && Path.IsPathFullyQualified(path))
                    {
                        found.Add((Path.GetFileNameWithoutExtension(path), path));
                    }
                }
            }

            return found;
        });
        if (closed || !ReferenceEquals(snapshot, defenderSnapshot)) return;
        foreach (var (name, path) in running)
        {
            if (known.Add(path))
            {
                allDefenderAppAudits.Add(CreateAuditItem(name, path, snapshot));
            }
        }

        RenderDefenderLists();
    }

    private static DefenderAppAuditItem CreateAuditItem(string name, string path, DefenderExclusionSnapshot snapshot) =>
        new(name, path, (DefenderExclusionAudit.MatchesPathExclusion(path, snapshot.Paths),
            DefenderExclusionAudit.MatchesProcessExclusion(path, snapshot.Processes)) switch
        {
            (true, true) => "Path + process match",
            (true, false) => "Path match",
            (false, true) => "Process match",
            _ => "No exact match",
        });

    private async void RefreshDefenderExclusions_Click(object sender, RoutedEventArgs e) =>
        await RefreshDefenderExclusionsAsync();

    private async void AuditDefenderApp_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".exe");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WindowHandle);
        var file = await picker.PickSingleFileAsync();
        if (file is null) return;

        var existing = allDefenderAppAudits.FirstOrDefault(item =>
            string.Equals(item.Path, file.Path, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) allDefenderAppAudits.Remove(existing);
        if (defenderSnapshot is { } snapshot)
            allDefenderAppAudits.Insert(0, CreateAuditItem(Path.GetFileNameWithoutExtension(file.Name), file.Path, snapshot));
        RenderDefenderLists();
    }

    private async void AddDefenderAppExclusion_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".exe");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WindowHandle);
        var file = await picker.PickSingleFileAsync();
        if (file is null) return;

        var confirmation = NewDialog("Exclude app from Defender scanning");
        confirmation.Content = $"{file.Path}\n\nDefender may skip scanning files this process opens. Only exclude a trusted app with verified scan impact.";
        confirmation.PrimaryButtonText = "Add process exclusion";
        confirmation.CloseButtonText = "Cancel";
        confirmation.DefaultButton = ContentDialogButton.Close;
        if (await ShowDialogAsync(confirmation) != ContentDialogResult.Primary) return;

        await ChangeDefenderExclusionAsync("ExclusionProcess", file.Path, add: true);
    }

    private async void AddDefenderFolderExclusion_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker();
        picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.ComputerFolder;
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WindowHandle);
        var folder = await picker.PickSingleFolderAsync();
        if (folder is null) return;

        var confirmation = NewDialog("Exclude folder from Defender scanning");
        confirmation.Content = $"{folder.Path}\n\nReduces protection for this folder and its contents. Avoid broad folders and untrusted files.";
        confirmation.PrimaryButtonText = "Add folder exclusion";
        confirmation.CloseButtonText = "Cancel";
        confirmation.DefaultButton = ContentDialogButton.Close;
        if (await ShowDialogAsync(confirmation) != ContentDialogResult.Primary) return;

        await ChangeDefenderExclusionAsync("ExclusionPath", folder.Path, add: true);
    }

    private async Task ShowDefenderExclusionAsync(DefenderExclusionItem item)
    {
        var confirmation = NewDialog("Remove Defender exclusion");
        confirmation.Content = $"{item.Category}: {item.Value}\n\nRestores scanning for this exclusion.";
        confirmation.PrimaryButtonText = "Remove exclusion";
        confirmation.CloseButtonText = "Keep exclusion";
        confirmation.DefaultButton = ContentDialogButton.Close;
        if (await ShowDialogAsync(confirmation) != ContentDialogResult.Primary) return;

        await ChangeDefenderExclusionAsync(item.PowerShellParameter, item.Value, add: false);
    }

    private async Task ChangeDefenderExclusionAsync(string parameter, string value, bool add)
    {
        if (defenderSettingsBusy) { Notify("Wait for the current Defender settings request."); return; }
        defenderSettingsBusy = true;
        UpdateDefenderSettingsControls();
        DefenderExclusionStatus.Text = add ? "Adding exclusion..." : "Removing exclusion...";
        try
        {
            if (add) await DefenderExclusionService.AddAsync(parameter, value);
            else await DefenderExclusionService.RemoveAsync(parameter, value);

            var updated = await DefenderExclusionService.ReadAsync();
            if (closed) return;
            if (updated.PreferenceError is { } readError)
                throw new InvalidOperationException($"Could not verify exclusion settings: {readError}");
            var values = parameter switch
            {
                "ExclusionPath" => updated.Paths,
                "ExclusionProcess" => updated.Processes,
                "ExclusionExtension" => updated.Extensions,
                _ => throw new ArgumentOutOfRangeException(nameof(parameter)),
            };
            var present = values.Any(existing => string.Equals(
                Environment.ExpandEnvironmentVariables(existing),
                Environment.ExpandEnvironmentVariables(value),
                StringComparison.OrdinalIgnoreCase));
            if (present != add)
                throw new InvalidOperationException("Defender returned success, but the requested exclusion change was not visible after refresh.");

            defenderSnapshot = updated;
            RenderDefenderExclusions();
            await AuditRunningApplicationsAsync();
            DefenderExclusionStatus.Text = add ? "Exclusion added and verified." : "Exclusion removed and verified.";
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or
            System.Text.Json.JsonException or UnauthorizedAccessException or IOException)
        {
            DefenderExclusionStatus.Text = $"Defender change failed: {exception.Message}";
        }
        finally
        {
            defenderSettingsBusy = false;
            if (!closed) UpdateDefenderSettingsControls();
        }
    }

    private void UpdateDefenderSettingsControls()
    {
        defenderRefreshButton.IsEnabled = !defenderSettingsBusy;
        var available = !defenderSettingsBusy && defenderSnapshot is { PreferenceError: null };
        defenderAddAppButton.IsEnabled = defenderAddFolderButton.IsEnabled = defenderChooseAppButton.IsEnabled = available;
    }
}
