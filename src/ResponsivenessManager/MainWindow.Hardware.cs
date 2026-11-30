using System.Collections.ObjectModel;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Hardware;
using ResponsivenessManager.ViewModels;

namespace ResponsivenessManager;

/// <summary>Hardware tab: every component with live sensors, since-start history, static details and measured observations.</summary>
public sealed partial class MainWindow
{
    private const int HardwareTab = 6;
    private static readonly TimeSpan InventoryInterval = TimeSpan.FromMinutes(5);

    private readonly ObservableCollection<HardwareItem> hardwareItems = [];
    private readonly ObservableCollection<HardwareReadingItem> hardwareReadings = [];
    private readonly ObservableCollection<HardwareFactItem> hardwareFacts = [];
    private readonly ObservableCollection<HardwareObservationItem> hardwareObservations = [];
    private readonly ObservableCollection<ProcessorPowerSetting> processorPowerSettings = [];
    private readonly HardwareModelBuilder hardwareBuilder = new();
    private HardwareCounters? hardwareCounters;
    private HardwareCounterSample latestHardwareCounters = HardwareCounterSample.Empty;
    private long latestHardwareCountersAt;
    private HardwareInventory hardwareInventory = HardwareInventory.Empty;
    private CpuPowerPolicy? hardwarePowerPolicy;
    private ProcessorPowerSettings? processorPowerConfiguration;
    private string? processorPowerError;
    private DateTime hardwareInventoryAt = DateTime.MinValue;
    private int hardwareBusy;
    private bool hardwareInventoryLoading;
    private string? hardwareSelectedId;
    private IReadOnlyList<HardwareComponent>? latestHardware;

    /// <summary>The component list is only refreshed while visible; catch it up when the tab is shown.</summary>
    private void HardwareVisibilityChanged(bool visible)
    {
        if (visible && latestHardware is { } components)
        {
            ShowHardware(components);
        }
    }

    private void BuildHardware()
    {
        HardwareList.ItemsSource = hardwareItems;
        HardwareReadingList.ItemsSource = hardwareReadings;
        HardwareFactList.ItemsSource = hardwareFacts;
        HardwareObservationList.ItemsSource = hardwareObservations;
        ProcessorPowerSettingsList.ItemsSource = processorPowerSettings;
    }

    private void HardwareRescan_Click(object sender, RoutedEventArgs e) => LoadHardwareInventory();

    private void LoadHardwareInventory()
    {
        if (hardwareInventoryLoading)
        {
            return;
        }

        hardwareInventoryLoading = true;
        hardwareInventoryAt = DateTime.UtcNow;
        HardwareStatus.Text = "Scanning hardware…";
        _ = Task.Run(() =>
        {
            var inventory = HardwareInventoryReader.Read();
            CpuPowerPolicy? policy = null;
            ProcessorPowerSettings? processorSettings = null;
            string? powerError = null;
            try
            {
                policy = SystemConfigurationReader.ReadCpuPowerPolicy();
            }
            catch (Exception exception) when (exception is InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                Trace.WriteLine($"Power policy unavailable: {exception.Message}");
            }

            try
            {
                processorSettings = ProcessorPowerSettingsReader.Read();
            }
            catch (Exception exception) when (exception is InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                powerError = exception.Message;
                Trace.WriteLine($"Processor power settings unavailable: {exception.Message}");
            }

            DispatcherQueue.TryEnqueue(() =>
            {
                hardwareInventoryLoading = false;
                if (closed)
                {
                    return;
                }

                hardwareInventory = inventory;
                hardwarePowerPolicy = policy;
                processorPowerConfiguration = processorSettings;
                processorPowerError = powerError;
                processorPowerSettings.Clear();
                if (processorSettings is not null)
                {
                    foreach (var setting in processorSettings.Settings)
                        processorPowerSettings.Add(setting);
                }
                HardwareStatus.Text = inventory.Errors.Count == 0
                    ? $"{inventory.Devices.Count} devices scanned {inventory.ReadAt:T}"
                    : $"Scanned {inventory.ReadAt:T}; unavailable: {string.Join("; ", inventory.Errors)}";
                if (lastSnapshot is { } snapshot)
                {
                    ApplyHardware(snapshot);
                }
            });
        });
    }

    private void ApplyHardware(MonitorSnapshot snapshot)
    {
        if (DateTime.UtcNow - hardwareInventoryAt >= InventoryInterval)
        {
            LoadHardwareInventory();
        }

        if (hardwareInventory.ReadAt == DateTime.MinValue || Interlocked.Exchange(ref hardwareBusy, 1) == 1)
        {
            return;
        }

        var inventory = hardwareInventory;
        var policy = hardwarePowerPolicy;
        _ = Task.Run(() =>
        {
            IReadOnlyList<HardwareComponent> components;
            HardwareCounterSample counters;
            try
            {
                hardwareCounters ??= new HardwareCounters(collectPerformance: false);
                var metadata = hardwareCounters.Sample(HardwareModelBuilder.LinkDevices(inventory));
                counters = (snapshot.HardwareCounters ?? HardwareCounterSample.Empty) with
                {
                    Reliability = metadata.Reliability,
                    Links = metadata.Links,
                };
                components = hardwareBuilder.Build(inventory, snapshot, counters, policy);
            }
            catch (Exception exception)
            {
                Trace.WriteLine($"Hardware sample failed: {exception}");
                Volatile.Write(ref hardwareBusy, 0);
                return;
            }

            DispatcherQueue.TryEnqueue(() =>
            {
                Volatile.Write(ref hardwareBusy, 0);
                if (!closed)
                {
                    latestHardwareCounters = counters;
                    latestHardwareCountersAt = snapshot.MonotonicMilliseconds;
                    ShowHardware(components);
                }
            });
        });
    }

    private void ShowHardware(IReadOnlyList<HardwareComponent> components)
    {
        var attention = components.Count(component => component.Severity >= Severity.Warning);
        SetTabBadge(HardwareTab, attention, HeatBrushes.ForLevel(attention > 0 ? Heat.LevelOf(components.Max(component => component.Severity)) : 0));
        latestHardware = components;
        if (paused || minimized || currentTab != HardwareTab)
        {
            return;
        }

        var byId = hardwareItems.ToDictionary(item => item.Id);
        var ids = components.Select(component => component.Id).ToHashSet();
        for (var index = hardwareItems.Count - 1; index >= 0; index--)
        {
            if (!ids.Contains(hardwareItems[index].Id))
            {
                hardwareItems.RemoveAt(index);
            }
        }

        for (var index = 0; index < components.Count; index++)
        {
            var component = components[index];
            if (byId.TryGetValue(component.Id, out var item))
            {
                item.Update(component);
                var at = hardwareItems.IndexOf(item);
                if (at != index && index < hardwareItems.Count)
                {
                    hardwareItems.Move(at, index);
                }
            }
            else
            {
                hardwareItems.Insert(Math.Min(index, hardwareItems.Count), new HardwareItem(component));
            }
        }

        if (HardwareList.SelectedItem is null && hardwareItems.Count > 0)
        {
            HardwareList.SelectedItem = hardwareItems.FirstOrDefault(item => item.Id == hardwareSelectedId) ?? hardwareItems[0];
        }
        else
        {
            ShowHardwareDetail();
        }
    }

    private void HardwareList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (HardwareList.SelectedItem is HardwareItem item)
        {
            if (item.Id != hardwareSelectedId)
            {
                hardwareSelectedId = item.Id;
                hardwareReadings.Clear();
                hardwareFacts.Clear();
                hardwareObservations.Clear();
                HardwareDetailScroll.ChangeView(null, 0, null, true);
            }

            ShowHardwareDetail();
        }
    }

    private void ShowHardwareDetail()
    {
        if (HardwareList.SelectedItem is not HardwareItem { Component: var component })
        {
            return;
        }

        HardwareDetailCategory.Text = component.Category;
        HardwareDetailName.Text = component.Name;
        HardwareDetailSummary.Text = component.Summary;
        ProcessorPowerPanel.Visibility = component.Id == "cpu" ? Visibility.Visible : Visibility.Collapsed;
        ProcessorPowerStatus.Text = processorPowerConfiguration is { } power
            ? $"{power.Scheme} | {power.OnAcPower switch { true => "AC", false => "battery", null => "power source unknown" }} | {power.Settings.Count} read-only settings"
            : $"Processor power settings unavailable: {processorPowerError ?? "not yet scanned"}";
        ToolTipService.SetToolTip(ProcessorPowerStatus, "Includes hidden Windows power settings. Rescan to refresh; this panel does not change settings.");

        var observations = component.Observations.OrderByDescending(observation => observation.Severity).Select(HardwareObservationItem.From).ToList();
        if (!observations.SequenceEqual(hardwareObservations))
        {
            hardwareObservations.Clear();
            foreach (var observation in observations)
            {
                hardwareObservations.Add(observation);
            }
        }

        HardwareObservationList.Visibility = observations.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (!component.Readings.Select(reading => reading.Name).SequenceEqual(hardwareReadings.Select(item => item.Name)))
        {
            hardwareReadings.Clear();
            foreach (var reading in component.Readings)
            {
                hardwareReadings.Add(new HardwareReadingItem(reading.Name));
            }
        }

        for (var index = 0; index < component.Readings.Count; index++)
        {
            hardwareReadings[index].Update(component.Readings[index]);
        }

        HardwareSensorsPanel.Visibility = component.Readings.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        var facts = component.Facts.Select(fact => new HardwareFactItem(fact.Name, fact.Value)).ToList();
        if (!facts.SequenceEqual(hardwareFacts))
        {
            hardwareFacts.Clear();
            foreach (var fact in facts)
            {
                hardwareFacts.Add(fact);
            }
        }

        HardwareFactsPanel.Visibility = facts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShutDownHardware()
    {
        if (Interlocked.Exchange(ref hardwareBusy, 1) == 0)
        {
            hardwareCounters?.Dispose();
            hardwareCounters = null;
        }
    }
}
