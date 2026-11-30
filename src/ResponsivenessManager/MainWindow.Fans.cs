using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using ResponsivenessManager.Controls;
using ResponsivenessManager.Core.Hardware;
using ResponsivenessManager.Services;
using ResponsivenessManager.ViewModels;

namespace ResponsivenessManager;

public sealed partial class MainWindow
{
    private const int FanControlTab = 10;
    private FanControlClient? fanClient;
    private DispatcherTimer? fanHeartbeat;
    private bool fanHeartbeatBusy;
    private bool fanClosing;
    private bool fanShutdownComplete;
    private bool fanStarting;
    private bool fanPanelBuilt;
    private Action<FanControlState>? fanPanelUpdate;
    private Task<FanControlClient>? fanConnection;
    private string? fanSelectedId;
    private Action<string>? fanSelectionChanged;
    private bool fanCommandBusy;
    private bool fanTelemetryVisible;
    private bool fanTelemetryBusy;

    private void ApplyFanControlFeatureVisibility()
    {
        var visibility = settings.FanControlEnabled ? Visibility.Visible : Visibility.Collapsed;
        tabButtons[FanControlTab].Visibility = visibility;
        FanControlMenuItem.Visibility = visibility;
        FanControlsButton.Visibility = visibility;
        FanControlEnabledMenuItem.IsChecked = settings.FanControlEnabled;
        if (!settings.FanControlEnabled && currentTab == FanControlTab) SelectTab(0);
    }

    private async void FanControlEnabled_Click(object sender, RoutedEventArgs e) =>
        await SetFanControlEnabledAsync(FanControlEnabledMenuItem.IsChecked);

    private async Task SetFanControlEnabledAsync(bool enabled)
    {
        if (!FanControlEnabledMenuItem.IsEnabled) return;
        FanControlEnabledMenuItem.IsChecked = enabled;
        var previous = settings.FanControlEnabled;
        if (enabled == previous) return;
        if (!enabled && fanClient?.Latest?.Rules.Count > 0)
        {
            var result = await ShowDialogAsync(new ContentDialog
            {
                XamlRoot = Root.XamlRoot, Title = "Disable fan control?",
                Content = "Active cooling rules will be released to original automatic control. Corsair LED control stays available.",
                PrimaryButtonText = "Disable", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close
            });
            if (result != ContentDialogResult.Primary)
            {
                FanControlEnabledMenuItem.IsChecked = previous;
                return;
            }
        }
        FanControlEnabledMenuItem.IsEnabled = false;
        try
        {
            if (fanClient is not null)
                await fanClient.RequestAsync(new("SetCoolingEnabled", CoolingEnabled: enabled));
            settings.FanControlEnabled = enabled;
            settings.Save();
            if (AppSettings.Load().FanControlEnabled != enabled)
                throw new IOException("The fan-control preference could not be saved.");
            fanPanelBuilt = false;
            if (fanClient is not null && fanPanelUpdate is not null) fanClient.Updated -= fanPanelUpdate;
            fanPanelUpdate = null;
            ApplyFanControlFeatureVisibility();
            await UpdateFanTelemetryVisibilityAsync();
        }
        catch (Exception exception)
        {
            settings.FanControlEnabled = previous;
            settings.Save();
            FanControlEnabledMenuItem.IsChecked = previous;
            ApplyFanControlFeatureVisibility();
            // A timed-out request can still finish after its last published state.
            if (fanClient is { Failure: null })
            {
                try { await fanClient.RequestAsync(new("SetCoolingEnabled", CoolingEnabled: previous)); }
                catch (Exception rollback) { Notify($"Fan control rollback failed: {rollback.Message}. Inspect cooling."); }
            }
            Notify($"Fan control could not be {(enabled ? "enabled" : "disabled")}: {exception.Message}");
        }
        finally { FanControlEnabledMenuItem.IsEnabled = true; }
    }

    private void SetFanBusy(bool busy)
    {
        fanCommandBusy = busy;
        FanRefresh.IsEnabled = FanRestoreAll.IsEnabled = FanTargets.IsEnabled =
            FanTargetPicker.IsEnabled = FanEditor.IsEnabled = !busy;
    }

    private void FanControlView_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var compact = e.NewSize.Width - FanControlView.Padding.Left - FanControlView.Padding.Right < 760;
        FanDevicesColumn.Width = new GridLength(compact ? 0 : 240);
        FanLayoutGrid.ColumnSpacing = compact ? 0 : 20;
        FanTargets.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        FanTargetPicker.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FanTarget_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.FirstOrDefault() is FrameworkElement { Tag: string id } && id != fanSelectedId)
            fanSelectionChanged?.Invoke(id);
    }

    private Task<FanControlClient> EnsureFanClientAsync()
    {
        if (fanClient is { Failure: not null, CanRestart: true }) fanConnection = null;
        return fanConnection ??= ConnectFanClientAsync();
    }

    private async Task<ICommanderLighting> OpenCommanderLightingAsync(string id)
    {
        var client = await EnsureFanClientAsync();
        var state = await client.RequestAsync(new("LightingOpen", Lighting: new(id)));
        return new CommanderLightingClient(client, id, state.Lighting?.Firmware ??
            throw new InvalidDataException("Commander CORE discovery acknowledgement is missing."));
    }

    private void FanControls_Click(object sender, RoutedEventArgs e) => SelectTab(FanControlTab);

    private void FanControlVisibilityChanged(bool visible)
    {
        fanTelemetryVisible = visible;
        if (visible && !fanPanelBuilt) _ = InitializeFanControlsAsync();
        _ = UpdateFanTelemetryVisibilityAsync();
    }

    private async Task UpdateFanTelemetryVisibilityAsync()
    {
        if (fanTelemetryBusy || fanClosing || fanClient?.Latest is null) return;
        fanTelemetryBusy = true;
        try
        {
            while (!fanClosing && fanClient is { Failure: null, Latest: { } state } client &&
                state.TelemetryVisible != fanTelemetryVisible)
                await client.RequestAsync(new("SetTelemetryVisible", TelemetryVisible: fanTelemetryVisible));
        }
        catch (Exception exception)
        {
            Notify($"Fan telemetry update failed: {exception.Message}");
        }
        finally { fanTelemetryBusy = false; }
    }

    private async void FanControlsRefresh_Click(object sender, RoutedEventArgs e) => await InitializeFanControlsAsync();

    private async Task InitializeFanControlsAsync()
    {
        if (!settings.FanControlEnabled)
        {
            Notify("Fan control is disabled. Enable it from Tools.");
            return;
        }
        if (fanStarting) return;
        fanStarting = true;
        SetFanBusy(true);
        FanControlStatus.Text = "Discovering fan controls...";
        try
        {
            var client = await EnsureFanClientAsync();
            if (!settings.FanControlEnabled) return;
            BuildFanControls(client);
            fanPanelBuilt = true;
            FanControlStatus.Text = $"{client.Latest!.Fans.Length} controls";
        }
        catch (Exception exception)
        {
            FanControlStatus.Text = $"Fan controls unavailable: {exception.Message}";
            Notify(FanControlStatus.Text);
        }
        finally { fanStarting = false; SetFanBusy(false); }
    }

    private async Task<FanControlClient> ConnectFanClientAsync()
    {
            if (fanClient is { Failure: not null, CanRestart: true })
            {
                await fanClient.StopAsync();
                fanHeartbeat?.Stop();
                fanClient = null;
                fanPanelUpdate = null;
            }
            if (fanClient is null)
            {
                fanClient = new FanControlClient(settings.FanControlEnabled);
                fanClient.Updated += state => DispatcherQueue.TryEnqueue(() =>
                {
                    FanControlsButton.Content = state.Rules.Count > 0 ? $"Fan controls ({state.Rules.Count} active)" : "Fan controls";
                    SetTabBadge(FanControlTab, state.Rules.Count, HeatBrushes.Accent);
                    FanControlSummary.Text = state.Rules.Count == 0 ? "Automatic" : $"{state.Rules.Count} active";
                    if (state.Error is not null) Notify(state.Error);
                    foreach (var notice in state.Notices ?? [])
                        if (notice != lastFanNotice) { lastFanNotice = notice; Notify(notice); }
                });
                fanClient.Failed += error => DispatcherQueue.TryEnqueue(() =>
                {
                    FanControlsButton.Content = "Fan controls: attention";
                    FanControlStatus.Text = $"Controller needs attention: {error}";
                    SetTabBadge(FanControlTab, 1, HeatBrushes.ForLevel(0.7));
                    Notify(error);
                });
                fanHeartbeat = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                fanHeartbeat.Tick += async (_, _) =>
                {
                    if (fanHeartbeatBusy || fanClient is null || fanClient.Failure is not null) return;
                    fanHeartbeatBusy = true;
                    try { await fanClient.HeartbeatAsync(); }
                    catch (Exception exception) { fanHeartbeat.Stop(); Notify($"Fan heartbeat failed: {exception.Message}"); }
                    finally { fanHeartbeatBusy = false; }
                };
                fanHeartbeat.Start();
                await fanClient.StartAsync();
                await UpdateFanTelemetryVisibilityAsync();
                fanShutdownComplete = false;
            }
            if (fanClient.Failure is not null)
                throw new InvalidOperationException(fanClient.Failure);
            return fanClient;
    }

    private string? lastFanNotice;

    private void BuildFanControls(FanControlClient client)
    {
        var state = client.Latest ?? throw new InvalidOperationException("Fan discovery is unavailable.");
        var panel = FanControlPanel;
        panel.Children.Clear();
        if (state.Fans.Length == 0) throw new InvalidOperationException("No supported writable fan or pump controls were detected.");
        var selector = FanTargetPicker;
        fanSelectionChanged = null;
        fanSelectedId = null;
        selector.Items.Clear();
        FanTargets.Items.Clear();
        var readings = new Dictionary<string, TextBlock>();
        foreach (var fan in state.Fans) selector.Items.Add(new ComboBoxItem { Content = $"{fan.Device} / {fan.Name}", Tag = fan.Id });
        foreach (var fan in state.Fans)
        {
            var item = new StackPanel { Spacing = 2 };
            var name = new TextBlock { Text = fan.Name, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis };
            ToolTipService.SetToolTip(name, fan.Name);
            item.Children.Add(name);
            item.Children.Add(new TextBlock { Text = fan.Motherboard ? "Motherboard" : fan.Device, FontSize = ResponsivenessManager.Services.Ui.FontSize(12),
                Foreground = HeatBrushes.Label, TextWrapping = TextWrapping.Wrap });
            var rpm = new TextBlock { FontSize = ResponsivenessManager.Services.Ui.FontSize(12), Foreground = HeatBrushes.Label };
            item.Children.Add(rpm);
            readings.Add(fan.Id, rpm);
            var entry = new ListViewItem { Content = item, Tag = fan.Id };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(entry, $"{fan.Device} / {fan.Name}");
            FanTargets.Items.Add(entry);
        }
        var title = new TextBlock { FontSize = ResponsivenessManager.Services.Ui.FontSize(18), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(title);
        var fanDetailsText = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        var body = new Grid { ColumnSpacing = 24, RowSpacing = 16 };
        body.ColumnDefinitions.Add(new ColumnDefinition());
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(280) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.Children.Add(ActivityReadings.Row(body, fanDetailsText));
        var settings = new StackPanel { Spacing = 12 };
        var options = new StackPanel { Spacing = 12 };
        body.Children.Add(settings);
        body.Children.Add(options);
        Grid.SetColumn(options, 1);
        body.SizeChanged += (_, e) =>
        {
            var compact = e.NewSize.Width < 640;
            body.ColumnDefinitions[1].Width = new GridLength(compact ? 0 : 280);
            Grid.SetColumn(options, compact ? 0 : 1);
            Grid.SetRow(options, compact ? 1 : 0);
        };
        var mode = new ComboBox { Header = "Control mode", HorizontalAlignment = HorizontalAlignment.Stretch };
        mode.Items.Add("Manual speed");
        mode.Items.Add("Temperature curve");
        settings.Children.Add(mode);
        var manual = new Slider { Header = "Duty (%)", Minimum = 30, Maximum = 100, Value = 100, StepFrequency = 1 };
        settings.Children.Add(manual);
        var curvePanel = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
        var source = new ComboBox { Header = "Temperature source", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var temperature in state.Temperatures.Where(sensor => sensor.Celsius.HasValue))
            source.Items.Add(new ComboBoxItem { Content = $"{temperature.Name} ({temperature.Celsius:0.#} C)", Tag = temperature.Id });
        source.SelectedIndex = source.Items.Count > 0 ? 0 : -1;
        curvePanel.Children.Add(source);
        var labels = new Grid { ColumnSpacing = 16 };
        labels.ColumnDefinitions.Add(new ColumnDefinition());
        labels.ColumnDefinitions.Add(new ColumnDefinition());
        labels.Children.Add(new TextBlock { Text = "Temperature (C)" });
        var dutyLabel = new TextBlock { Text = "Duty (%)" };
        Grid.SetColumn(dutyLabel, 1);
        labels.Children.Add(dutyLabel);
        curvePanel.Children.Add(labels);
        List<(NumberBox Temperature, NumberBox Speed)> points = [];
        FanCurvePoint[] defaults = [new(30, 40), new(50, 60), new(70, 80), new(85, 100)];
        foreach (var point in defaults)
        {
            var row = new Grid { ColumnSpacing = 16 };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition());
            var temperature = new NumberBox { Minimum = 0, Maximum = 85, Value = point.Celsius, MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
            var speed = new NumberBox { Minimum = 30, Maximum = 100, Value = point.Percent, MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
            Grid.SetColumn(speed, 1);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(temperature, $"Point {points.Count + 1} temperature");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(speed, $"Point {points.Count + 1} duty");
            points.Add((temperature, speed));
            row.Children.Add(temperature);
            row.Children.Add(speed);
            curvePanel.Children.Add(row);
        }
        settings.Children.Add(curvePanel);
        var takeover = new CheckBox
        {
            Content = new TextBlock { Text = "Temporarily take over ASUS fan control", TextWrapping = TextWrapping.Wrap },
            Visibility = Visibility.Collapsed
        };
        options.Children.Add(takeover);
        var safety = new TextBlock
        {
            Text = "Verify wiring and pump minimum duty; zero RPM is only a tach reading.\n85 C device/source or 60 C Corsair coolant forces full cooling; missing temperatures release control.\nFailure may leave the last duty until reboot.",
            TextWrapping = TextWrapping.Wrap, FontSize = ResponsivenessManager.Services.Ui.FontSize(12)
        };
        options.Children.Add(new Expander { Header = "Safety", Content = safety, HorizontalAlignment = HorizontalAlignment.Stretch });
        var consent = new CheckBox { Content = "Header and safe speed verified", IsThreeState = false };
        options.Children.Add(consent);
        var result = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        options.Children.Add(result);
        var apply = new Button { Content = "Apply" };
        var restore = new Button { Content = "Restore selected" };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        actions.Children.Add(apply);
        actions.Children.Add(restore);
        options.Children.Add(actions);
        string? SelectedId() => fanSelectedId;
        void ShowReading(FanControlState current)
        {
            foreach (var channel in current.Fans)
                if (readings.TryGetValue(channel.Id, out var label))
                    label.Text = channel.Rpm is { } rpm ? $"{rpm:0} RPM" : "RPM unavailable";
            var fan = current.Fans.SingleOrDefault(fan => fan.Id == SelectedId());
            if (fan is null)
            {
                fanDetailsText.Text = "This channel is unavailable.";
                return;
            }
            current.Rules.TryGetValue(fan.Id, out var activeRule);
            var temperature = activeRule?.TemperatureId is { } temperatureId
                ? current.Temperatures.FirstOrDefault(sensor => sensor.Id == temperatureId) : null;
            var source = activeRule?.Mode == "Curve"
                ? temperature is null ? "Unavailable" : temperature.Name +
                    (temperature.Celsius is { } celsius ? $" ({celsius:0.#} °C)" : " (reading unavailable)")
                : "Not used";
            fanDetailsText.Text = $"{fan.Device} / {fan.Name}\n\n" +
                $"Speed: {(fan.Rpm is { } speed ? $"{speed:0} RPM" : "Unavailable")}\n" +
                $"Duty: {(fan.Duty is { } dutyValue ? $"{dutyValue:0.#}% {(fan.DutyMeasured ? "measured" : "requested")}" : "Unavailable")}\n" +
                $"Active mode: {activeRule?.Mode ?? "Automatic"}\nTemperature source: {source}";
        }
        var drafts = new Dictionary<string, FanRule>();
        FanRule Draft() => mode.SelectedIndex == 0 ? new("Manual", manual.Value) :
            new("Curve", TemperatureId: (source.SelectedItem as ComboBoxItem)?.Tag as string,
                Points: points.Select(point => new FanCurvePoint(point.Temperature.Value, point.Speed.Value)).ToArray());
        void Changed()
        {
            var fan = state.Fans.SingleOrDefault(fan => fan.Id == SelectedId());
            if (fan is null) return;
            title.Text = $"{fan.Device} / {fan.Name}";
            consent.IsChecked = false;
            takeover.IsChecked = false;
            takeover.Visibility = fan.Motherboard ? Visibility.Visible : Visibility.Collapsed;
            manual.Minimum = Math.Max(30, fan.Minimum);
            manual.Maximum = fan.Maximum;
            var rule = drafts.GetValueOrDefault(fan.Id) ?? client.Latest?.Rules.GetValueOrDefault(fan.Id);
            manual.Value = rule?.Percent ?? 100;
            mode.SelectedIndex = rule?.Mode == "Curve" ? 1 : 0;
            if (rule?.TemperatureId is { } temperatureId)
                source.SelectedItem = source.Items.Cast<ComboBoxItem>().FirstOrDefault(item => (string)item.Tag == temperatureId);
            else
            {
                var preferred = state.Temperatures.FirstOrDefault(sensor => sensor.Celsius.HasValue &&
                    (fan.Motherboard
                        ? sensor.Name.Contains("Tctl/Tdie", StringComparison.OrdinalIgnoreCase) || sensor.Name.Contains("CPU Package", StringComparison.OrdinalIgnoreCase)
                        : fan.Id.StartsWith("/corsair/", StringComparison.Ordinal)
                            ? sensor.Id == fan.Id[..fan.Id.LastIndexOf("/fan/", StringComparison.Ordinal)] + "/temperature/0"
                            : sensor.Name == $"{fan.Device} / GPU Core"));
                source.SelectedItem = source.Items.Cast<ComboBoxItem>().FirstOrDefault(item => (string)item.Tag == preferred?.Id)
                    ?? source.Items.Cast<ComboBoxItem>().FirstOrDefault();
            }
            for (var index = 0; index < points.Count; index++)
            {
                points[index].Speed.Minimum = Math.Max(30, fan.Minimum);
                points[index].Speed.Maximum = fan.Maximum;
                FanCurvePoint[] liquidDefaults = [new(25, 35), new(35, 50), new(45, 75), new(55, 100)];
                var point = rule?.Points is { Length: 4 } saved ? saved[index] :
                    fan.Id.StartsWith("/corsair/", StringComparison.Ordinal) ? liquidDefaults[index] : defaults[index];
                points[index].Temperature.Value = point.Celsius;
                points[index].Speed.Value = Math.Clamp(point.Percent, Math.Max(30, fan.Minimum), fan.Maximum);
            }
            ShowReading(client.Latest!);
        }
        fanSelectionChanged = id =>
        {
            if (fanSelectedId is not null) drafts[fanSelectedId] = Draft();
            fanSelectedId = id;
            selector.SelectedItem = selector.Items.Cast<ComboBoxItem>().First(item => (string)item.Tag == id);
            FanTargets.SelectedItem = FanTargets.Items.Cast<ListViewItem>().First(item => (string)item.Tag == id);
            result.Text = "";
            Changed();
        };
        mode.SelectionChanged += (_, _) =>
        {
            manual.Visibility = mode.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
            curvePanel.Visibility = mode.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        };
        void Update(FanControlState current) => DispatcherQueue.TryEnqueue(() =>
        {
            ShowReading(current);
            if (current.Error is not null) result.Text = current.Error;
            else if (current.Notices is { Length: > 0 }) result.Text = string.Join("\n", current.Notices);
        });
        if (fanPanelUpdate is not null) client.Updated -= fanPanelUpdate;
        fanPanelUpdate = Update;
        client.Updated += fanPanelUpdate;
        async Task Run(FanControlRequest request)
        {
            if (fanCommandBusy) return;
            SetFanBusy(true);
            try
            {
                await client.RequestAsync(request);
                result.Text = request.Action == "Apply" ? "Rule active" : "Restored";
            }
            catch (Exception exception) { result.Text = exception.Message; }
            finally
            {
                SetFanBusy(false);
            }
        }
        apply.Click += async (_, _) =>
        {
            if (consent.IsChecked != true) { result.Text = "Verify the header and safe operating range first."; return; }
            var rule = Draft();
            await Run(new("Apply", SelectedId(), rule, takeover.IsChecked == true));
        };
        restore.Click += async (_, _) => await Run(new("Release", SelectedId()));
        fanSelectionChanged(state.Fans[0].Id);
    }

    private async void FanRestoreAll_Click(object sender, RoutedEventArgs e)
    {
        if (fanClient is null || fanCommandBusy) return;
        SetFanBusy(true);
        try { await fanClient.RequestAsync(new("ReleaseAll")); }
        catch (Exception exception) { Notify($"Fan restoration failed: {exception.Message}"); }
        finally { SetFanBusy(false); }
    }

    private async Task<bool> StopFanControlsAsync()
    {
        if (fanClient is null || fanShutdownComplete) return true;
        try
        {
            await fanClient.StopAsync();
            fanHeartbeat?.Stop();
            fanShutdownComplete = true;
            return true;
        }
        catch (Exception exception)
        {
            Notify($"Fan controller shutdown not verified: {exception.Message}. Inspect cooling; the app remains open.");
            return false;
        }
    }
}
