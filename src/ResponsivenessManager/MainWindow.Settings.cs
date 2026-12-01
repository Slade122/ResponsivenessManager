using System.Text.Json;
using System.Diagnostics;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Path = System.IO.Path;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Services;
using Windows.Storage.Pickers;
using Windows.UI;

namespace ResponsivenessManager;

public sealed partial class MainWindow
{
    private StackPanel settingsContent = new();
    private readonly ScrollViewer settingsScroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly Grid settingsSectionLayout = new();
    private readonly TextBlock settingsSectionHelp = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(16, 16, 24, 16),
        Foreground = ViewModels.HeatBrushes.Label, FontSize = Ui.FontSize(12) };
    private readonly SelectorBar settingsSections = new() { Margin = new Thickness(16, 8, 16, 0) };
    private string settingsSection = "Appearance";
    private TextBlock? symbolErrorText;
    private ComboBox? themePicker;
    private ComboBox? heatPicker;
    private readonly Rectangle[] heatPreview = new Rectangle[3];
    private readonly TextBox[] symbolEditors = new TextBox[3];
    private readonly CheckBox[] symbolOptions = new CheckBox[2];

    private void BuildSettingsPage()
    {
        SettingsView.Children.Clear();
        SettingsView.RowDefinitions.Clear();
        SettingsView.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        SettingsView.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        settingsSections.SelectionChanged -= SettingsSectionChanged;
        settingsSections.Items.Clear();
        settingsScroll.SizeChanged -= SettingsScrollSizeChanged;
        settingsScroll.SizeChanged += SettingsScrollSizeChanged;
        settingsSectionLayout.Children.Clear();
        if (!ReferenceEquals(settingsScroll.Content, settingsSectionLayout))
            settingsScroll.Content = settingsSectionLayout;
        Grid.SetRow(settingsScroll, 1);
        SettingsView.Children.Add(settingsSections);
        SettingsView.Children.Add(settingsScroll);
        AddSection("Appearance");
        themePicker = AddCombo("Theme", ["Dark", "Light", "Use Windows setting"], ThemeLabel(settings.Theme), value =>
        {
            settings.Theme = value == "Use Windows setting" ? "Windows" : value;
            SaveSettings(); ApplyAppTheme();
        });
        AddAccentSettings();
        var restartNotice = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        restartNotice.Children.Add(new TextBlock { Text = "Some views update after restart", VerticalAlignment = VerticalAlignment.Center });
        AddButton(restartNotice, "Restart now", RestartElevated_Click);
        settingsContent.Children.Add(restartNotice);
        heatPicker = AddCombo("Heat colors", ["Default", "Colorblind-safe", "High contrast"], settings.HeatPalette, value =>
        {
            settings.HeatPalette = value; UpdateHeatPreview(); SaveSettings(); ApplyAppTheme();
        });
        var preview = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        for (var index = 0; index < heatPreview.Length; index++)
        {
            var bar = new Rectangle { Width = 52, Height = 10, RadiusX = 3, RadiusY = 3 };
            heatPreview[index] = bar;
            preview.Children.Add(bar);
        }
        settingsContent.Children.Add(preview);
        UpdateHeatPreview();
        AddCombo("Text size", ["Small", "Normal", "Large"], settings.TextSize, value => { settings.TextSize = value; SaveSettings(); ApplyAppTheme(); });
        AddCombo("Row density", ["Compact", "Normal", "Comfortable"], settings.RowDensity, value => { settings.RowDensity = value; SaveSettings(); ApplyAppTheme(); });
        AddCombo("Backdrop", ["None", "Mica", "Mica Alt", "Acrylic"], settings.Backdrop, value => { settings.Backdrop = value; SaveSettings(); ApplyAppTheme(); });

        AddSection("General");
        string[] intervalLabels = ["0.25 seconds", "0.5 seconds", "1 second", "2 seconds"];
        int[] intervalValues = [250, 500, 1000, 2000];
        ComboBox? intervalPicker = null;
        intervalPicker = AddCombo("Live calculation interval", intervalLabels,
            intervalLabels[Math.Max(0, Array.IndexOf(intervalValues, settings.SampleIntervalMilliseconds))], value =>
        {
            var interval = intervalValues[Array.IndexOf(intervalLabels, value)];
            if (interval != settings.SampleIntervalMilliseconds && (engine.Recorder.IsRecording || defenderRecordingActive))
            {
                Notify("Stop recording before changing the calculation interval.");
                intervalPicker!.SelectedIndex = Array.IndexOf(intervalValues, settings.SampleIntervalMilliseconds);
                return;
            }
            settings.SampleIntervalMilliseconds = interval;
            ApplySampleInterval();
            SaveSettings();
        });
        settingsContent.Children.Add(new TextBlock
        {
            Text = "Some sensors and safety controls use separate intervals. ETW CPU readings use one-second windows. Stop recording before changing this setting.",
            TextWrapping = TextWrapping.Wrap, Foreground = ViewModels.HeatBrushes.Label,
        });
        string[] measurementLabels = ["Busy time", "Windows utility", "Clock capacity", "ETW scheduler"];
        string[] measurementValues = ["Time", "Utility", "Capacity", "Etw"];
        AddCombo("CPU measurement", measurementLabels,
            measurementLabels[Math.Max(0, Array.IndexOf(measurementValues, settings.CpuMeasurement))], value =>
        {
            settings.CpuMeasurement = measurementValues[Array.IndexOf(measurementLabels, value)];
            ApplyCpuMeasurement(); SaveSettings();
        });
        AddCombo("Start page", ["Last used", "Overview", "Processes", "CPU", "Graphs"], StartupPageLabel(settings.StartupView), value =>
        {
            settings.StartupView = value switch { "Overview" => 1, "Processes" => 2, "CPU" => 3, "Graphs" => 4, _ => 0 };
            if (value == "CPU") settings.MonitorPage = 0;
            SaveSettings();
        });
        AddToggle("Always on top", settings.AlwaysOnTop, enabled =>
        {
            if (Presenter is { } presenter) presenter.IsAlwaysOnTop = enabled;
            TopmostMenuItem.IsChecked = enabled; settings.AlwaysOnTop = enabled; SaveSettings();
        });
        AddCombo("Default graph history", ["1 min", "5 min", "15 min"], $"{settings.DefaultGraphHistoryMinutes} min", value =>
        {
            var minutes = int.Parse(value[..value.IndexOf(' ')]);
            settings.DefaultGraphHistoryMinutes = minutes;
            settings.OverviewHistoryMinutes = settings.MemoryHistoryMinutes = settings.GpuHistoryMinutes =
                settings.StorageHistoryMinutes = settings.NetworkHistoryMinutes = settings.DriverHistoryMinutes = minutes;
            var pageRangeIndex = minutes switch { 5 => 1, 15 => 2, _ => 0 };
            var rangeIndex = pageRangeIndex + 1;
            OverviewHistoryRange.SelectedIndex = pageRangeIndex;
            foreach (var automationId in new[] { "MemoryHistoryRange", "GpuHistoryRange", "StorageHistoryRange", "NetworkHistoryRange", "DriverHistoryRange" })
                if (FindComboByAutomationId(RootElement, automationId) is { } range) range.SelectedIndex = pageRangeIndex;
            settings.GraphRangeSeconds = minutes * 60;
            if (graphRange.Items.Count > 0) graphRange.SelectedIndex = rangeIndex;
            SaveSettings();
        });
        AddSection("Features");
        AddToggle("Start overlay with app", settings.StartOverlay, enabled =>
        {
            settings.StartOverlay = enabled; OverlayAutoStartMenuItem.IsChecked = enabled; SaveSettings();
            if (enabled && OverlayController.State == OverlayState.NotRunning) StartOverlay(prompt: false);
        });
        AddToggle("Show overlay", OverlayController.State == OverlayState.Visible, enabled =>
        {
            if ((OverlayController.State == OverlayState.Visible) != enabled) ToggleOverlay();
        });
        AddToggle("Fan control", settings.FanControlEnabled, enabled =>
        {
            if (FanControlEnabledMenuItem.IsChecked == enabled) return;
            FanControlEnabledMenuItem.IsChecked = enabled;
            FanControlEnabled_Click(FanControlEnabledMenuItem, new RoutedEventArgs());
        });
        AddToggle("LED control", settings.LedControlEnabled, async enabled =>
        {
            settings.LedControlEnabled = enabled; SaveSettings(); ApplyFeatureVisibility();
            if (!enabled && lightingLoaded && await StopLightingAsync()) ClearLightingControls();
        });
        AddToggle("Defender", settings.DefenderPageEnabled, enabled => { settings.DefenderPageEnabled = enabled; SaveSettings(); ApplyFeatureVisibility(); });
        AddToggle("Startup tracing", settings.StartupTracingEnabled, enabled => { settings.StartupTracingEnabled = enabled; SaveSettings(); ApplyFeatureVisibility(); });


        AddSection("Experiments");
        AddToggle("Verdict", settings.VerdictEnabled, enabled => { settings.VerdictEnabled = enabled; SaveSettings(); ApplyFeatureVisibility(); });
        AddToggle("Recordings page", settings.ShowExperimentalPages, enabled => { settings.ShowExperimentalPages = enabled; SaveSettings(); ApplyFeatureVisibility(); });

        AddSection("Symbols");
        AddSymbolSettings();

        AddSection("Data");
        var dataActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        AddButton(dataActions, "Export settings…", ExportSettings_Click);
        AddButton(dataActions, "Import settings…", ImportSettings_Click);
        AddButton(dataActions, "Reset all settings", ResetSettings_Click);
        settingsContent.Children.Add(dataActions);

        settingsSections.SelectionChanged += SettingsSectionChanged;
        settingsSections.SelectedItem = settingsSections.Items.FirstOrDefault(item => item.Text == settingsSection) ?? settingsSections.Items[0];
        ShowSettingsSection();
    }

    private void SettingsSectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (sender.SelectedItem is { Text: { } text }) settingsSection = text;
        ShowSettingsSection();
    }

    private void ShowSettingsSection()
    {
        if (settingsSections.SelectedItem is { Tag: StackPanel panel })
        {
            settingsSectionLayout.Children.Clear();
            settingsSectionLayout.Children.Add(panel);
            settingsSectionLayout.Children.Add(settingsSectionHelp);
            settingsScroll.ChangeView(null, 0, null, true);
        }
        settingsSectionHelp.Text = settingsSection switch
        {
            "Appearance" => "Some changes require a restart.",
            "Experiments" => "Experimental features may be incomplete.",
            "Symbols" => "Downloads use network access and disk space.",
            "Data" => "Import applies immediately.",
            _ => "",
        };
        settingsSectionHelp.Visibility = settingsSectionHelp.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ArrangeSettingsSection();
    }

    private void SettingsScrollSizeChanged(object sender, SizeChangedEventArgs e) => ArrangeSettingsSection();

    private void ArrangeSettingsSection()
    {
        var width = settingsSectionHelp.Visibility == Visibility.Collapsed ? 0 : Controls.ActivityReadings.WidthFor(settingsScroll.ActualWidth);
        settingsSectionLayout.ColumnDefinitions.Clear();
        settingsSectionLayout.RowDefinitions.Clear();
        settingsSectionLayout.ColumnDefinitions.Add(new ColumnDefinition());
        settingsSectionLayout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width) });
        settingsSectionLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        settingsSectionLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        if (settingsSectionLayout.Children.OfType<FrameworkElement>().FirstOrDefault(child => !ReferenceEquals(child, settingsSectionHelp)) is { } panel)
        {
            Grid.SetRow(panel, width > 0 ? 0 : 1);
            Grid.SetColumn(panel, 0);
        }
        Grid.SetRow(settingsSectionHelp, 0);
        Grid.SetColumn(settingsSectionHelp, width > 0 ? 1 : 0);
    }

    private static string ThemeLabel(string value) => value == "Windows" ? "Use Windows setting" : value;
    private static string StartupPageLabel(int value) => value switch { 1 => "Overview", 2 => "Processes", 3 => "CPU", 4 => "Graphs", _ => "Last used" };

    private void AddSection(string title)
    {
        settingsContent = new StackPanel { Spacing = 18, Margin = new Thickness(24, 16, 24, 24) };
        settingsSections.Items.Add(new SelectorBarItem { Text = title, Tag = settingsContent });
    }

    private ComboBox AddCombo(string label, string[] options, string selected, Action<string> changed)
    {
        var combo = new ComboBox { Header = label, Width = 280, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var item in options) combo.Items.Add(new ComboBoxItem { Content = item });
        combo.SelectedIndex = Array.IndexOf(options, selected);
        if (combo.SelectedIndex < 0) combo.SelectedIndex = 0;
        combo.SelectionChanged += (_, _) => { if (combo.SelectedItem is ComboBoxItem { Content: string value }) changed(value); };
        settingsContent.Children.Add(combo);
        return combo;
    }

    private void AddToggle(string label, bool initial, Action<bool> changed)
    {
        var toggle = new ToggleSwitch { Header = label, IsOn = initial, HorizontalAlignment = HorizontalAlignment.Left };
        toggle.Toggled += (_, _) => changed(toggle.IsOn);
        settingsContent.Children.Add(toggle);
    }

    private static void AddButton(Panel panel, string text, RoutedEventHandler action)
    {
        var button = new Button { Content = text };
        button.Click += action;
        panel.Children.Add(button);
    }

    private void AddAccentSettings()
    {
        settingsContent.Children.Add(new TextBlock { Text = "Accent color", FontSize = Ui.FontSize(13) });
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var color in ThemePalette.AccentPresets)
        {
            var swatch = new Button { Width = 28, Height = 28, Padding = new Thickness(0), Background = ThemePalette.FixedBrush(ThemePalette.ParseAccent(color)), Tag = color };
            ToolTipService.SetToolTip(swatch, color);
            swatch.Click += (_, _) => { settings.AccentColor = color; SaveSettings(); ApplyAppTheme(); };
            panel.Children.Add(swatch);
        }
        AddButton(panel, "Use Windows accent", (_, _) => { settings.AccentColor = "Windows"; SaveSettings(); ApplyAppTheme(); });
        AddButton(panel, "Custom…", CustomAccent_Click);
        settingsContent.Children.Add(panel);
    }

    private async void CustomAccent_Click(object sender, RoutedEventArgs e)
    {
        var picker = new ColorPicker { IsMoreButtonVisible = false, IsColorSliderVisible = true, IsAlphaEnabled = false, Color = ThemePalette.ParseAccent(settings.AccentColor == "Windows" ? ThemePalette.DefaultAccentHex : settings.AccentColor) };
        var dialog = NewDialog("Accent color");
        dialog.Content = picker; dialog.PrimaryButtonText = "Use color"; dialog.CloseButtonText = "Cancel";
        if (await ShowDialogAsync(dialog) == ContentDialogResult.Primary)
        {
            settings.AccentColor = $"#{picker.Color.R:X2}{picker.Color.G:X2}{picker.Color.B:X2}";
            SaveSettings(); ApplyAppTheme();
        }
    }

    private void UpdateHeatPreview()
    {
        if (heatPicker is null) return;
        ThemePalette.ConfigureHeat(settings.HeatPalette);
        var levels = new[] { 0.1, 0.5, 0.95 };
        for (var index = 0; index < heatPreview.Length; index++)
        {
            heatPreview[index].Fill = ThemePalette.HeatBrush(levels[index]);
        }
    }

    private void AddSymbolSettings()
    {

        var current = settings.Symbols ?? SymbolSettings.Default();
        symbolEditors[0] = AddSymbolEditor("Cache folder", current.CacheDirectory);
        symbolEditors[1] = AddSymbolEditor("Local folders (one per line)", string.Join(Environment.NewLine, current.LocalDirectories));
        symbolEditors[2] = AddSymbolEditor("Custom servers (one URL per line)", string.Join(Environment.NewLine, current.CustomServers));
        symbolOptions[0] = new CheckBox { Content = "Download missing symbols", IsChecked = current.DownloadSymbols };
        symbolOptions[1] = new CheckBox { Content = "Microsoft public symbol server", IsChecked = current.MicrosoftServer };
        foreach (var option in symbolOptions) { option.Checked += SymbolOptionChanged; option.Unchecked += SymbolOptionChanged; settingsContent.Children.Add(option); }
        foreach (var editor in symbolEditors) editor.TextChanged += SymbolEditorChanged;
        symbolErrorText = new TextBlock { Foreground = ViewModels.HeatBrushes.ForLevel(1), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        settingsContent.Children.Add(symbolErrorText);
    }

    private TextBox AddSymbolEditor(string header, string value)
    {
        var editor = new TextBox { Header = header, Text = value, Width = 520, AcceptsReturn = header.Contains("line"), MinHeight = header.Contains("line") ? 56 : 32 };
        settingsContent.Children.Add(editor);
        return editor;
    }

    private void SymbolOptionChanged(object sender, RoutedEventArgs e) => SaveSymbolSettings();
    private void SymbolEditorChanged(object sender, TextChangedEventArgs e) => SaveSymbolSettings();

    private void SaveSymbolSettings()
    {
        if (symbolErrorText is null || symbolEditors.Any(editor => editor is null)) return;
        static string[] Lines(string text) => text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var next = new SymbolSettings
        {
            CacheDirectory = symbolEditors[0].Text.Trim(), LocalDirectories = Lines(symbolEditors[1].Text), CustomServers = Lines(symbolEditors[2].Text),
            DownloadSymbols = symbolOptions[0].IsChecked == true, MicrosoftServer = symbolOptions[1].IsChecked == true
        };
        var error = next.Validate();
        symbolErrorText.Text = error ?? "";
        symbolErrorText.Visibility = error is null ? Visibility.Collapsed : Visibility.Visible;
        if (error is not null) return;
        settings.Symbols = next; Volatile.Write(ref symbolConfiguration, next); SaveSettings();
    }

    private async void ExportSettings_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileSavePicker { SuggestedFileName = "ResponsivenessManager-settings" };
        picker.FileTypeChoices.Add("JSON settings", [".json"]);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WindowHandle);
        var file = await picker.PickSaveFileAsync();
        if (file is null) return;
        try { await File.WriteAllTextAsync(file.Path, JsonSerializer.Serialize(settings, SettingsJsonContext.Default.AppSettings)); Notify("Settings exported."); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { Notify("Settings export failed."); }
    }

    private async void ImportSettings_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker(); picker.FileTypeFilter.Add(".json");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WindowHandle);
        var file = await picker.PickSingleFileAsync();
        if (file is null) return;
        try
        {
            var json = await File.ReadAllTextAsync(file.Path);
            if (!AppSettings.TryImportJson(json, out var imported, out _)) { Notify("Settings file is invalid."); return; }
            if ((engine.Recorder.IsRecording || defenderRecordingActive) && imported!.SampleIntervalMilliseconds != settings.SampleIntervalMilliseconds)
            {
                Notify("Stop recording before changing the calculation interval.");
                return;
            }
            if (!FanControlEnabledMenuItem.IsEnabled)
            {
                Notify("Wait for the current change to finish.");
                return;
            }
            var requestedFans = imported!.FanControlEnabled;
            var fanEnabled = settings.FanControlEnabled;
            settings = imported!;
            settings.FanControlEnabled = fanEnabled;
            symbolConfiguration = settings.Symbols;
            ApplyCpuMeasurement();
            ApplySampleInterval();
            TopmostMenuItem.IsChecked = settings.AlwaysOnTop;
            if (Presenter is { } presenter) presenter.IsAlwaysOnTop = settings.AlwaysOnTop;
            OverlayAutoStartMenuItem.IsChecked = settings.StartOverlay;
            ApplyFanControlFeatureVisibility(); ApplyFeatureVisibility();
            ApplyAppTheme();
            SaveSettings();
            await SetFanControlEnabledAsync(requestedFans);
            BuildSettingsPage();
            Notify(settings.FanControlEnabled == requestedFans
                ? "Settings imported." : "Settings imported; some controls were not changed.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { Notify("Settings import failed."); }
    }

    private void ApplyCpuMeasurement() => engine.CpuMeasurement = settings.CpuMeasurement switch
    {
        "Time" => CpuMeasurement.Time,
        "Etw" => CpuMeasurement.Etw,
        "Capacity" => CpuMeasurement.Capacity,
        _ => CpuMeasurement.Utility,
    };

    private void ApplySampleInterval()
    {
        engine.SampleIntervalMilliseconds = settings.SampleIntervalMilliseconds;
        if (monitorTimer is not null)
            monitorTimer.Interval = TimeSpan.FromMilliseconds(settings.SampleIntervalMilliseconds);
        processInspector?.SetSampleInterval(settings.SampleIntervalMilliseconds);
    }

    private async void ResetSettings_Click(object sender, RoutedEventArgs e)
    {
        var dialog = NewDialog("Reset all settings?");
        dialog.Content = "This restores defaults and keeps the current fan-control state.";
        dialog.PrimaryButtonText = "Reset"; dialog.CloseButtonText = "Cancel";
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;
        if ((engine.Recorder.IsRecording || defenderRecordingActive) && settings.SampleIntervalMilliseconds != 1000)
        {
            Notify("Stop recording before resetting the calculation interval.");
            return;
        }
        var defaults = new AppSettings
        {
            FanControlEnabled = settings.FanControlEnabled,
        };
        settings = defaults;
        symbolConfiguration = null;
        ApplyCpuMeasurement();
        ApplySampleInterval();
        if (Presenter is { } presenter) presenter.IsAlwaysOnTop = false;
        TopmostMenuItem.IsChecked = false;
        OverlayAutoStartMenuItem.IsChecked = false;
        ApplyFanControlFeatureVisibility(); ApplyFeatureVisibility();
        ApplyAppTheme(); SaveSettings(); BuildSettingsPage();
    }

    private static ComboBox? FindComboByAutomationId(DependencyObject parent, string automationId)
    {
        if (parent is ComboBox combo && Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(combo) == automationId) return combo;
        var children = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent);
        for (var index = 0; index < children; index++)
            if (FindComboByAutomationId(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, index), automationId) is { } found) return found;
        return null;
    }

    private void ApplyAppTheme() => ThemePalette.Apply(this, settings);

    private void RestartElevated_Click(object sender, RoutedEventArgs e)
    {
        SaveSettings();
        try
        {
            var executable = Process.GetCurrentProcess().MainModule?.FileName ?? throw new InvalidOperationException("Application path is unavailable.");
            Process.Start(new ProcessStartInfo(executable) { UseShellExecute = true, Verb = "runas", WorkingDirectory = AppContext.BaseDirectory });
            Close();
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Notify("Restart was canceled or failed.");
        }
    }

}
