using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using ResponsivenessManager.Core;
using ResponsivenessManager.Services;
using ResponsivenessManager.ViewModels;
using Windows.System;
using Windows.UI;
using Path = System.IO.Path;

namespace ResponsivenessManager;

/// <summary>Window chrome: title bar, menu, tabs, keyboard, process actions, overlay control, settings and help.</summary>
public sealed partial class MainWindow
{
    private const int TabCount = 15;
    private const int RecommendationsTab = 1;
    private const int HitchesTab = 2;
    private const int RecordingsTab = 4;
    // Appended so saved tab indices and Ctrl+number shortcuts keep their meaning; shown first.
    private const int OverviewTab = 12;
    private const int StartupTab = 13;
    private const int SettingsTab = 14;

    private static readonly (string Label, Color Accent)[] TabDefinitions =
    [
        ("Processes", ThemePalette.Accent),
        default,
        default,
        ("Drivers", ThemePalette.Accent),
        ("Recordings", ThemePalette.Accent),
        ("Monitor", ThemePalette.Accent),
        ("Hardware", ThemePalette.Accent),
        ("Defender", ThemePalette.Accent),
        ("Events", ThemePalette.Accent),
        ("Graphs", ThemePalette.GraphAccent),
        ("Fan control", ThemePalette.GraphAccent),
        ("LED control", ThemePalette.GraphAccent),
        ("Overview", ThemePalette.Accent),
        ("Startup", ThemePalette.Accent),
        ("Settings", ThemePalette.Accent),
    ];

    private static readonly SolidColorBrush OverlayOnBrush = HeatBrushes.Accent;

    private sealed record NavigationButton(Button Button, TextBlock Label, Rectangle Indicator, Border Background, Border Badge, TextBlock BadgeText);

    private readonly NavigationButton?[] tabs = new NavigationButton?[TabCount];
    private readonly Button[] tabButtons = new Button[TabCount];
    private int currentTab = -1;
    private Windows.Graphics.RectInt32? restoredBounds;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? placementSaveTimer;
    private string? notice;
    private DateTime noticeUntil;
    private bool dialogOpen;

    private IntPtr WindowHandle => WinRT.Interop.WindowNative.GetWindowHandle(this);

    private FrameworkElement?[] TabViews => [ProcessesView, null, null, DriversView, RecordingsView, MonitorView, HardwareView, DefenderView, EventsView, GraphsView, FanControlView, LedControlView, OverviewView, StartupView, SettingsView];

    private void BuildTabs()
    {
        foreach (var index in Enumerable.Range(0, TabCount).Where(index => index != OverviewTab).Prepend(OverviewTab))
        {
            if (index is RecommendationsTab or HitchesTab) continue;
            var (label, accent) = TabDefinitions[index];
            var item = CreateNavigationButton(label, accent, "Tab" + label.Replace(" ", ""), () => SelectTab(index),
                index < 10 ? $"Ctrl+{(index + 1) % 10}" : label);
            item.Button.Tag = index;
            TabStrip.Children.Add(item.Button);
            tabButtons[index] = item.Button;
            tabs[index] = item;
            if (index == MonitorTab) BuildMonitorNavigation();
            if (index == StartupTab) BuildStartupNavigation();
        }

        tabButtons[MonitorTab].Visibility = Visibility.Collapsed;
        tabButtons[DriversTab].Visibility = Visibility.Collapsed;
        tabButtons[SettingsTab].Visibility = Visibility.Collapsed;
        ApplyFeatureVisibility();
    }

    private const int DefenderTab = 7;

    private bool IsTabEnabled(int index) => index switch
    {
        RecommendationsTab or HitchesTab => false,
        RecordingsTab => settings.ShowExperimentalPages,
        FanControlTab => settings.FanControlEnabled,
        LedControlTab => settings.LedControlEnabled,
        DefenderTab => settings.DefenderPageEnabled,
        StartupTab => settings.StartupTracingEnabled,
        _ => true,
    };

    private void ApplyFeatureVisibility()
    {
        foreach (var index in new[] { RecordingsTab, LedControlTab, DefenderTab, StartupTab })
            if (tabButtons[index] is { } button) button.Visibility = IsTabEnabled(index) ? Visibility.Visible : Visibility.Collapsed;
        foreach (var menu in Menu.Items)
        {
            foreach (var entry in menu.Items)
                if (entry is MenuFlyoutItem { Tag: string tag } item && IsTabMenuItem(item) && int.TryParse(tag, out var tab))
                    item.Visibility = IsTabEnabled(tab) ? Visibility.Visible : Visibility.Collapsed;
            var previousIsSeparator = true;
            MenuFlyoutSeparator? lastVisibleSeparator = null;
            foreach (var entry in menu.Items)
            {
                if (entry is MenuFlyoutSeparator separator)
                {
                    separator.Visibility = previousIsSeparator ? Visibility.Collapsed : Visibility.Visible;
                    if (!previousIsSeparator) lastVisibleSeparator = separator;
                    previousIsSeparator = true;
                }
                else if (entry.Visibility == Visibility.Visible) previousIsSeparator = false;
            }
            if (previousIsSeparator && lastVisibleSeparator is not null) lastVisibleSeparator.Visibility = Visibility.Collapsed;
        }
        var verdictVisibility = settings.VerdictEnabled ? Visibility.Visible : Visibility.Collapsed;
        VerdictHeadline.Visibility = verdictVisibility;
        VerdictUpdated.Visibility = verdictVisibility;
        VerdictExplanation.Visibility = verdictVisibility;
        VerdictAccent.Visibility = verdictVisibility;
        if (currentTab is >= 0 and < TabCount && tabs[currentTab] is not null && !IsTabEnabled(currentTab)) SelectTab(OverviewTab);
    }

    private static bool IsTabMenuItem(MenuFlyoutItem item) => item.Name != "FanControlMenuItem" && Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(item) != "MonitorPage";

    private NavigationButton CreateNavigationButton(string label, Color accent, string automationId, Action select, string? toolTip = null)
    {
        var text = new TextBlock { Text = label, FontSize = ResponsivenessManager.Services.Ui.FontSize(12), FontWeight = FontWeights.Normal, VerticalAlignment = VerticalAlignment.Center };
        var badgeText = new TextBlock { FontSize = ResponsivenessManager.Services.Ui.FontSize(10), FontWeight = FontWeights.SemiBold, Foreground = ThemePalette.Brush(ThemePalette.BadgeForeground), TextAlignment = TextAlignment.Center };
        var badge = new Border { MinWidth = 30, Padding = new Thickness(5, 0, 5, 0), CornerRadius = new CornerRadius(3), VerticalAlignment = VerticalAlignment.Center, Opacity = 0, IsHitTestVisible = false, Child = badgeText };
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Padding = new Thickness(12, 7, 8, 7) };
        header.Children.Add(text);
        header.Children.Add(badge);
        var indicator = new Rectangle
        {
            Width = 3,
            Height = 18,
            RadiusX = 1.5,
            RadiusY = 1.5,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Fill = ThemePalette.Brush(accent),
            Opacity = 0
        };
        var content = new Grid();
        content.Children.Add(indicator);
        content.Children.Add(header);
        var body = new Border { CornerRadius = new CornerRadius(6), Child = content };
        var button = new Button
        {
            Content = body,
            Style = (Style)Application.Current.Resources["TabButtonStyle"],
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        ToolTipService.SetToolTip(button, toolTip ?? label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(button, automationId);
        button.Click += (_, _) => select();
        return new(button, text, indicator, body, badge, badgeText);
    }

    private static void SetNavigationSelected(NavigationButton item, bool selected)
    {
        item.Label.Foreground = selected ? HeatBrushes.Neutral : HeatBrushes.Label;
        item.Indicator.Opacity = selected ? 1 : 0;
        item.Background.Background = selected ? (Brush)Application.Current.Resources["FrozenSelectionBrush"] : null;
    }

    private void SelectTab(int index)
    {
        index = Math.Clamp(index, 0, TabCount - 1);
        if (index == DriversTab)
        {
            index = MonitorTab;
            if (monitorPages.Count > DriversPage) SelectMonitorPage(DriversPage);
        }
        if (index != SettingsTab && !IsTabEnabled(index))
        {
            if (currentTab is >= 0 and < TabCount && IsTabEnabled(currentTab)) return;
            index = OverviewTab;
        }
        var views = TabViews;
        for (var i = 0; i < TabCount; i++)
        {
            var selected = i == index;
            if (views[i] is { } view) view.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            if (tabs[i] is { } tab) SetNavigationSelected(tab, selected);
        }

        var overview = index == OverviewTab;
        VerdictPanel.Visibility = overview ? Visibility.Visible : Visibility.Collapsed;
        ResourceScroll.Visibility = overview ? Visibility.Visible : Visibility.Collapsed;
        TabContent.Visibility = overview ? Visibility.Collapsed : Visibility.Visible;
        ResourceRow.Height = overview ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        ContentRow.Height = overview ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        var changed = currentTab != index;
        currentTab = index;
        UpdateMonitorNavigation();
        UpdateStartupNavigation();
        machineOverview.Active = !minimized && overview;
        if (changed)
        {
            MonitorVisibilityChanged(index == MonitorTab);
            if (!paused && lastSnapshot is { } snapshot)
            {
                ApplyVisibleTables(snapshot);
            }

            HardwareVisibilityChanged(index == HardwareTab);
            FanControlVisibilityChanged(index == FanControlTab);
            LedControlVisibilityChanged(index == LedControlTab);
            if (index == GraphsTab) RenderGraphs();
            if (index == DefenderTab) RefreshDefenderView();
            if (index == SettingsTab) BuildSettingsPage();
            StartupVisibilityChanged(index == StartupTab);
        }

        if (changed && views[index] == RecordingsView)
        {
            LoadRecordings();
        }
    }

    private void SetTabBadge(int index, int count, Brush brush)
    {
        if (tabs[index] is not { } tab) return;
        tab.Badge.Opacity = count > 0 ? 1 : 0;
        tab.Badge.Background = brush;
        tab.BadgeText.Text = count > 0 ? count.ToString(CultureInfo.InvariantCulture) : "";
    }

    private void SetUpTitleBar()
    {
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(DragArea);
        var bar = AppWindow.TitleBar;
        bar.ButtonBackgroundColor = Colors.Transparent;
        bar.ButtonInactiveBackgroundColor = Colors.Transparent;
        bar.ButtonForegroundColor = ThemePalette.TextPrimary;
        bar.ButtonInactiveForegroundColor = ThemePalette.TextSecondary;
        bar.ButtonHoverBackgroundColor = ThemePalette.HoverSurface;
        bar.ButtonHoverForegroundColor = ThemePalette.TextEmphasis;
        bar.ButtonPressedBackgroundColor = ThemePalette.PressedSurface;
        bar.ButtonPressedForegroundColor = ThemePalette.TextEmphasis;
    }

    internal FrameworkElement RootElement => Root;

    internal bool ThemeIsLight => Root.ActualTheme == ElementTheme.Light;

    internal void ApplyElementTheme(ElementTheme theme) => Root.RequestedTheme = theme;

    internal void ApplyThemeChrome(bool light)
    {
        var bar = AppWindow.TitleBar;
        foreach (var item in tabs)
            if (item is not null) item.Indicator.Fill = ThemePalette.Brush(ThemePalette.Accent);
        var foreground = ThemePalette.PrimaryText;
        var secondary = ThemePalette.SecondaryText;
        var hover = ThemePalette.TitleBarHover;
        var pressed = ThemePalette.TitleBarPressed;
        bar.ButtonBackgroundColor = Colors.Transparent;
        bar.ButtonInactiveBackgroundColor = Colors.Transparent;
        bar.ButtonForegroundColor = foreground;
        bar.ButtonInactiveForegroundColor = secondary;
        bar.ButtonHoverBackgroundColor = hover;
        bar.ButtonHoverForegroundColor = foreground;
        bar.ButtonPressedBackgroundColor = pressed;
        bar.ButtonPressedForegroundColor = foreground;
    }

    internal void ApplyBackdrop(string kind)
    {
        SystemBackdrop = kind switch
        {
            "Mica" => new MicaBackdrop(),
            "Mica Alt" => new MicaBackdrop { Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt },
            "Acrylic" => new DesktopAcrylicBackdrop(),
            _ => null,
        };
        Root.Background = kind == "None" ? (Brush)Application.Current.Resources["PanelAltBrush"] : ThemePalette.Brush(Colors.Transparent);
    }

    private OverlappedPresenter? Presenter => AppWindow.Presenter as OverlappedPresenter;

    private void RestoreSettings()
    {
        sortColumn = settings.SortColumn;
        sortDescending = settings.SortDescending;
        UpdateSortArrows();
        ShowAllBox.IsChecked = settings.ShowAllProcesses;
        ShowAllMenuItem.IsChecked = settings.ShowAllProcesses;
        ShowResourcesMenuItem.IsChecked = settings.ShowResources;
        ResourceStrip.Visibility = settings.ShowResources ? Visibility.Visible : Visibility.Collapsed;
        TopmostMenuItem.IsChecked = settings.AlwaysOnTop;
        OverlayAutoStartMenuItem.IsChecked = settings.StartOverlay;
        ApplyAppTheme();
        ApplyFanControlFeatureVisibility();
        if (Presenter is { } presenter)
        {
            presenter.IsAlwaysOnTop = settings.AlwaysOnTop;
        }

        if (settings is { X: { } x, Y: { } y, Width: { } width, Height: { } height } && width >= 640 && height >= 400 &&
            DisplayArea.GetFromRect(new Windows.Graphics.RectInt32(x, y, width, height), DisplayAreaFallback.None) is not null)
        {
            // Move first so a monitor DPI change rescales the window before the saved physical size is applied.
            AppWindow.Move(new Windows.Graphics.PointInt32(x, y));
            AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(x, y, width, height));
        }
        else
        {
            FitToDisplay();
        }

        restoredBounds = new Windows.Graphics.RectInt32(AppWindow.Position.X, AppWindow.Position.Y, AppWindow.Size.Width, AppWindow.Size.Height);
        if (settings.Maximized)
        {
            Presenter?.Maximize();
        }

        placementSaveTimer = DispatcherQueue.CreateTimer();
        placementSaveTimer.Interval = TimeSpan.FromSeconds(1);
        placementSaveTimer.IsRepeating = false;
        placementSaveTimer.Tick += (_, _) => SavePlacement();
        AppWindow.Changed += (sender, args) =>
        {
            if ((args.DidPositionChange || args.DidSizeChange) && Presenter?.State == OverlappedPresenterState.Restored)
            {
                restoredBounds = new Windows.Graphics.RectInt32(sender.Position.X, sender.Position.Y, sender.Size.Width, sender.Size.Height);
            }

            if (args.DidPositionChange || args.DidSizeChange || args.DidPresenterChange)
            {
                placementSaveTimer.Stop();
                placementSaveTimer.Start();
            }

            if (args.DidPresenterChange || args.DidSizeChange || args.DidVisibilityChange)
            {
                SetMinimized(Presenter?.State == OverlappedPresenterState.Minimized || !sender.IsVisible);
            }
        };

        SelectMonitorPage(Math.Clamp(settings.MonitorPage, 0, MonitorPages.Length - 1));
        if (settings.StartupView == 3) SelectMonitorPage(0);
        var startupTab = settings.StartupView switch { 1 => 12, 2 => 0, 3 => MonitorTab, 4 => 9, _ => settings.Tab };
        SelectTab(startupTab);
        UpdateProcessCommands();
    }

    private void SaveSettings()
    {
        settings.GraphMetrics = graphSelection.ToArray();
        settings.GraphRangeSeconds = graphRange.SelectedItem is ComboBoxItem { Tag: int seconds } ? seconds : 60;
        settings.Tab = currentTab;
        settings.MonitorPage = monitorPage;
        settings.SortColumn = sortColumn;
        settings.SortDescending = sortDescending;
        settings.ShowAllProcesses = ShowAllBox.IsChecked == true;
        settings.ShowResources = ResourceStrip.Visibility == Visibility.Visible;
        settings.AlwaysOnTop = TopmostMenuItem.IsChecked;
        placementSaveTimer?.Stop();
        CapturePlacement();
        settings.Save();
    }

    /// <summary>Persists window placement shortly after it changes, so it survives crashes and forced exits.</summary>
    private void SavePlacement()
    {
        if (closed) return;
        CapturePlacement();
        settings.Save();
    }

    private void CapturePlacement()
    {
        if (Presenter?.State is { } state && state != OverlappedPresenterState.Minimized)
        {
            settings.Maximized = state == OverlappedPresenterState.Maximized;
        }

        if (restoredBounds is { } bounds)
        {
            (settings.X, settings.Y, settings.Width, settings.Height) = (bounds.X, bounds.Y, bounds.Width, bounds.Height);
        }
    }

    /// <summary>Shows a short message at the start of the status bar for a few seconds.</summary>
    private void Notify(string message)
    {
        notice = message;
        noticeUntil = DateTime.Now.AddSeconds(6);
        StatusText.Text = message;
    }

    private string NoticePrefix => notice is not null && DateTime.Now < noticeUntil ? $"{notice}   ·   " : "";

    // ---- Menu: File / View ----

    private void RecordMenu_Click(object sender, RoutedEventArgs e) => SetRecording(!engine.Recorder.IsRecording);

    private void Exit_Click(object sender, RoutedEventArgs e) => Close();

    private void SettingsMenu_Click(object sender, RoutedEventArgs e) => SelectTab(SettingsTab);

    private void TabMenu_Click(object sender, RoutedEventArgs e) => SelectTab(int.Parse((string)((FrameworkElement)sender).Tag, CultureInfo.InvariantCulture));

    private void ShowResources_Click(object sender, RoutedEventArgs e)
    {
        var show = ResourceStrip.Visibility != Visibility.Visible;
        ResourceStrip.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        ShowResourcesMenuItem.IsChecked = show;
    }

    private void ShowAllMenu_Click(object sender, RoutedEventArgs e) => SetShowAll(ShowAllBox.IsChecked != true);

    private void ShowAll_Click(object sender, RoutedEventArgs e) => SetShowAll(ShowAllBox.IsChecked == true);

    private void SetShowAll(bool showAll)
    {
        ShowAllBox.IsChecked = showAll;
        ShowAllMenuItem.IsChecked = showAll;
        RefreshProcesses();
    }

    private void RefreshProcesses()
    {
        if (lastSnapshot is not null)
        {
            ApplyProcesses(lastSnapshot);
        }
    }

    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        paused = !paused;
        snapshotPauseTimeline.Change(Environment.TickCount64, paused);
        pausedMonitorSnapshot = paused ? lastSnapshot : null;
        RefreshCpuMap();
        PauseMenuItem.IsChecked = paused;
        if (lastSnapshot is { } snapshot)
        {
            if (paused)
            {
                storageDrawEnd = snapshot.MonotonicMilliseconds;
                networkDrawEnd = snapshot.MonotonicMilliseconds;
                driverFrozenInventory = monitorData.DriverInventory;
                driverDisplayedSnapshot = snapshot;
                defenderDisplayedSnapshot = snapshot;
                defenderFrozenHistory = defenderHistory.ToArray();
            }
            if (!paused)
            {
                if (!lastSnapshotWasPaused)
                {
                    ApplyVerdict(snapshot);
                    ApplyResources(snapshot);
                }
                ApplyVisibleTables(snapshot);
            }

            ApplyMonitor(snapshot);
            ApplyStatus(snapshot);
        }
    }

    /// <summary>A minimized window keeps collecting and recording history but skips drawing; restore catches the view up.</summary>
    private void SetMinimized(bool value)
    {
        if (minimized == value)
        {
            return;
        }

        minimized = value;
        RefreshCpuMap();
        machineOverview.Active = !value && currentTab == OverviewTab;

        if (value || paused || closed)
        {
            return;
        }

        if (lastSnapshot is { } snapshot)
        {
            if (!lastSnapshotWasPaused) ApplyVerdict(snapshot);
            ApplyVisibleTables(snapshot);
            ApplyMonitor(snapshot);
            ApplyStatus(snapshot);
        }

        if (currentTab == GraphsTab)
        {
            RenderGraphs();
        }

        if (latestHardware is { } components)
        {
            ShowHardware(components);
        }
    }

    private void Topmost_Click(object sender, RoutedEventArgs e)
    {
        var topmost = Presenter?.IsAlwaysOnTop != true;
        if (Presenter is { } presenter)
        {
            presenter.IsAlwaysOnTop = topmost;
        }

        TopmostMenuItem.IsChecked = topmost;
        settings.AlwaysOnTop = topmost;
        settings.Save();
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (lastSnapshot is not { } snapshot)
        {
            return;
        }

        var path = NativeFileDialog.Save(WindowHandle, "Export process table", $"processes-{DateTime.Now:yyyyMMdd-HHmmss}.csv", "CSV files|*.csv|All files|*.*", "csv");
        if (path is null)
        {
            return;
        }

        var csv = new StringBuilder("Name,PID,Target,CPU %,Busy %,Busiest thread %,Threads,Context switches/s,CPU time s,CPU 1 min avg %,CPU wait p99 ms,Longest CPU wait ms,UI message ms,Hung,DXGI Present calls/s,GPU %,GPU engine,GPU dedicated allocation MB,GPU dedicated allocations by adapter,RAM MB,Private MB,Hard faults/s,Handles,Disk read MB/s,Disk write MB/s,Disk request latency ms,Net down MB/s,Net up MB/s\r\n");
        foreach (var row in Sort(snapshot.Processes))
        {
            csv.AppendJoin(',', [
                Csv(row.Name), Number(row.ProcessId), row.IsTarget ? "yes" : "", Number(row.CpuPercent), Number(row.BusyCpuPercent), Number(row.BusiestThreadPercent), Number(row.ThreadCount),
                Number(row.ContextSwitchesPerSecond), Number(row.CpuTime / (double)TimeSpan.TicksPerSecond), Number(row.CpuMinuteAverage),
                Number(row.CpuWaitP99Ms), Number(row.CpuWaitLongestMs),
                Number(row.UiResponseMs), row.Hung ? "yes" : "", Number(row.PresentsPerSecond),
                Number(row.GpuAvailable == false ? null : row.GpuPercent),
                Csv(row.GpuEngine ?? ""), Number(row.GpuMemoryAvailable == false ? null : row.GpuDedicatedBytes / 1_048_576.0),
                Csv(GpuMemoryDisplay.Format(row, detailed: true)),
                Number(row.WorkingSetBytes / 1_048_576.0), Number(row.PrivateBytes / 1_048_576.0),
                Number(row.HardFaultsPerSecond), Number(row.HandleCount), Number(row.DiskReadRateMBps), Number(row.DiskWriteRateMBps), Number(row.DiskLatencyMs),
                Number(row.NetworkReceiveRateMbps * 125_000 / 1_048_576), Number(row.NetworkSendRateMbps * 125_000 / 1_048_576)]);
            csv.Append("\r\n");
        }

        try
        {
            File.WriteAllText(path, csv.ToString(), new UTF8Encoding(true));
            Notify($"Exported {snapshot.Processes.Count} processes to {Path.GetFileName(path)}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Notify($"Export failed: {exception.Message}");
        }

        static string Csv(string value) => value.Contains(',') || value.Contains('"') ? $"\"{value.Replace("\"", "\"\"")}\"" : value;
        static string Number(double? value) => value is { } number ? number.ToString("0.###", CultureInfo.InvariantCulture) : "";
    }

    // ---- Keyboard ----

    private void Root_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape && (engine.PinnedProcessId is not null || UnpinButton.Visibility == Visibility.Visible))
        {
            Unpin();
            e.Handled = true;
        }
    }

    private static bool ControlDown => InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    private void Find_Click(object sender, RoutedEventArgs e)
    {
        SelectTab(0);
        FilterBox.Focus(FocusState.Keyboard);
        FilterBox.SelectAll();
    }

    private void FilterBox_TextChanged(object sender, TextChangedEventArgs e) => RefreshProcesses();

    private void FilterBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        var filter = FilterBox.Text.Trim();
        var firstProcess = processes.FirstOrDefault(item => item.Row is { } row &&
            (filter.Length == 0 || MatchesFilter(row, filter)));
        switch (e.Key)
        {
            case VirtualKey.Escape:
                if (FilterBox.Text.Length > 0)
                {
                    FilterBox.Text = "";
                }
                else
                {
                    ProcessList.Focus(FocusState.Keyboard);
                }

                e.Handled = true;
                break;
            case VirtualKey.Enter when firstProcess is { } first:
                Pin(first);
                e.Handled = true;
                break;
            case VirtualKey.Down when processes.Count > 0:
                selectedProcessId ??= firstProcess?.ProcessId;
                RefreshProcesses();
                ProcessList.Focus(FocusState.Keyboard);
                e.Handled = true;
                break;
        }
    }

    // ---- Process actions ----

    private ProcessItem? SelectedProcess => ProcessList.SelectedItem is ProcessItem { Row: not null } item ? item : null;

    /// <summary>The process list only refreshes while visible; menu commands can run from any tab, so bring it current first.</summary>
    private ProcessItem? FreshSelectedProcess()
    {
        if (currentTab != 0 && !paused)
        {
            RefreshProcesses();
        }

        return SelectedProcess;
    }

    private void ProcessList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!suppressSelection)
        {
            selectedProcessId = SelectedProcess?.ProcessId;
        }

        UpdateProcessCommands();
    }

    private void UpdateProcessCommands()
    {
        var hasSelection = SelectedProcess is not null;
        PinMenuItem.IsEnabled = hasSelection;
        CopyMenuItem.IsEnabled = hasSelection;
        LocateMenuItem.IsEnabled = hasSelection;
        EndMenuItem.IsEnabled = hasSelection;
        FollowMenuItem.IsEnabled = engine.PinnedProcessId is not null;
    }

    private void ProcessList_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (SelectedProcess is not { } item)
        {
            return;
        }

        switch (e.Key)
        {
            case VirtualKey.Enter:
                Pin(item);
                e.Handled = true;
                break;
            case VirtualKey.Delete:
                _ = EndProcessAsync(item);
                e.Handled = true;
                break;
            case VirtualKey.C when ControlDown:
                Copy(item);
                e.Handled = true;
                break;
        }
    }

    private void ProcessList_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is not ProcessItem { Row: not null } item)
        {
            return;
        }

        selectedProcessId = item.ProcessId;
        ProcessList.SelectedItem = item;
        ShowProcessContextMenu(item, ProcessList, e.GetPosition(ProcessList));
        e.Handled = true;
    }

    private void ShowProcessContextMenu(ProcessItem item, FrameworkElement target, Windows.Foundation.Point position)
    {
        var inspected = item.Row;
        if (inspected is null) return;
        var selected = new ProcessItem();
        selected.Update(inspected, false, impacts.GetValueOrDefault(inspected.ProcessId));
        var menu = new MenuFlyout();
        Add("Process details", () => OpenProcessInspector(inspected));
        AddProcessCaptureMenu(menu, inspected, OpenProcessCapture);
        menu.Items.Add(new MenuFlyoutSeparator());
        Add("Pin as target", () => Pin(selected));
        Add("Copy row", () => Copy(selected));
        Add("Copy name", () => SetClipboard(selected.Name));
        menu.Items.Add(new MenuFlyoutSeparator());
        Add("Open file location", () => OpenLocation(selected));
        menu.Items.Add(new MenuFlyoutSeparator());
        if (selected.ProcessId > 4)
        {
            Add(inspected.Suspended ? "Resume process" : "Suspend process",
                () => _ = SuspendMonitorProcessAsync(inspected, !inspected.Suspended));
            Add("Analyze wait chain", () => _ = AnalyzeWaitChainAsync(inspected));
            Add("End process tree", () => _ = EndMonitorProcessAsync(inspected, tree: true));
        }
        Add("End process", () => _ = EndProcessAsync(selected));
        menu.ShowAt(target, new FlyoutShowOptions { Position = position });

        void Add(string text, Action action)
        {
            var entry = new MenuFlyoutItem { Text = text };
            entry.Click += (_, _) => action();
            menu.Items.Add(entry);
        }
    }

    private void PinSelected_Click(object sender, RoutedEventArgs e)
    {
        if (FreshSelectedProcess() is { } item)
        {
            Pin(item);
        }
    }

    private void CopySelected_Click(object sender, RoutedEventArgs e)
    {
        if (FreshSelectedProcess() is { } item)
        {
            Copy(item);
        }
    }

    private void OpenLocation_Click(object sender, RoutedEventArgs e)
    {
        if (FreshSelectedProcess() is { } item)
        {
            OpenLocation(item);
        }
    }

    private void EndProcess_Click(object sender, RoutedEventArgs e)
    {
        if (FreshSelectedProcess() is { } item)
        {
            _ = EndProcessAsync(item);
        }
    }

    private void Copy(ProcessItem item)
    {
        var parts = new List<string> { $"{item.Name} (PID {item.ProcessId})" };
        void Part(string label, string value)
        {
            if (value.Length > 0 && value != "·")
            {
                parts.Add($"{label} {value}");
            }
        }

        Part("Input", item.InputText);
        Part("Presents/s", item.FramesText);
        Part("CPU", item.CpuText);
        Part("Top thread", item.ThreadText);
        Part("Threads", item.ThreadsText);
        Part("Switches/s", item.SwitchesText);
        Part("CPU 1 min", item.CpuShareText);
        Part("CPU wait p99 ms", item.CpuWaitText);
        Part("GPU", item.GpuText);
        Part("VRAM", item.VramText);
        Part("RAM", item.MemoryText);
        Part("Private", item.PrivateText);
        Part("Page-ins/s", item.FaultsText);
        Part("Handles", item.HandlesText);
        Part("Read/s", item.ReadText);
        Part("Write/s", item.WriteText);
        Part("Disk ms", item.DiskText);
        Part("Down/s", item.DownText);
        Part("Up/s", item.UpText);
        SetClipboard(string.Join("  ", parts));
    }

    private void SetClipboard(string text)
    {
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        package.SetText(text);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
        Notify("Copied");
    }

    private void OpenLocation(ProcessItem item)
    {
        if (ImagePath(item.ProcessId) is { } path && File.Exists(path))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true })?.Dispose();
        }
        else
        {
            Notify($"No file location for {item.Name}");
        }
    }

    private async Task EndProcessAsync(ProcessItem item)
    {
        var processId = item.ProcessId;
        var name = item.Name;
        if (processId <= 4 || processId == Environment.ProcessId)
        {
            Notify($"Won't end {name}");
            return;
        }

        if (dialogOpen)
        {
            return;
        }

        var dialog = NewDialog($"End {name}?");
        dialog.Content = new TextBlock { Text = $"PID {processId}. Anything unsaved in it is lost.", TextWrapping = TextWrapping.Wrap };
        dialog.PrimaryButtonText = "End process";
        dialog.CloseButtonText = "Cancel";
        dialog.DefaultButton = ContentDialogButton.Close;
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary)
        {
            return;
        }

        try
        {
            using var process = Process.GetProcessById(processId);
            process.Kill();
            Notify($"Ended {name}");
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Notify($"Couldn't end {name}: {exception.Message}");
        }
    }

    private static string? ImagePath(int processId)
    {
        var handle = OpenProcess(0x1000, false, processId);
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var buffer = new char[1024];
            var length = buffer.Length;
            return QueryFullProcessImageNameW(handle, 0, buffer, ref length) ? new string(buffer, 0, length) : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    // ---- Overlay ----

    private bool overlayTransitionInProgress;

    private void RefreshOverlayState()
    {
        var state = OverlayController.State;
        OverlayDot.Fill = state switch
        {
            OverlayState.Visible => OverlayOnBrush,
            OverlayState.Hidden => HeatBrushes.Label,
            _ => HeatBrushes.Stale,
        };
        OverlayText.Text = state switch
        {
            OverlayState.Visible => "Overlay on",
            OverlayState.Hidden => "Overlay hidden",
            _ => "Overlay off",
        };
        OverlayButton.IsChecked = state == OverlayState.Visible;
        OverlayVisibleMenuItem.IsChecked = state == OverlayState.Visible;
        OverlayButton.IsEnabled = !overlayTransitionInProgress;
        OverlayVisibleMenuItem.IsEnabled = !overlayTransitionInProgress;
        OverlayNetworkMenuItem.IsEnabled = !overlayTransitionInProgress;
        OverlayStartMenuItem.IsEnabled = !overlayTransitionInProgress && state == OverlayState.NotRunning;
        OverlayExitMenuItem.IsEnabled = !overlayTransitionInProgress && state != OverlayState.NotRunning;
        FollowMenuItem.IsEnabled = engine.PinnedProcessId is not null;
    }

    private void OverlayButton_Click(object sender, RoutedEventArgs e) => ToggleOverlay();

    private void OverlayVisibleMenu_Click(object sender, RoutedEventArgs e) => ToggleOverlay();

    private void ToggleOverlay()
    {
        if (overlayTransitionInProgress) return;
        switch (OverlayController.State)
        {
            case OverlayState.NotRunning:
                StartOverlay(prompt: true);
                break;
            case OverlayState.Visible:
                OverlayController.SetVisible(false);
                break;
            case OverlayState.Hidden:
                OverlayController.SetVisible(true);
                break;
        }

        RefreshOverlaySoon();
    }

    private void RefreshOverlaySoon()
    {
        RefreshOverlayState();
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(250);
        timer.IsRepeating = false;
        timer.Tick += (_, _) => RefreshOverlayState();
        timer.Start();
    }

    private void StartOverlay(bool prompt)
    {
        if (overlayTransitionInProgress || stoppingInvestigations || closed) return;
        var path = OverlayController.Locate(settings.OverlayPath) ?? (prompt ? PickOverlay() : null);
        if (path is null)
        {
            Notify("FrameOverlay.exe not found. Use Overlay > Locate FrameOverlay.exe.");
            return;
        }

        _ = StartOverlayAsync(path);
    }

    private async Task StartOverlayAsync(string path)
    {
        overlayTransitionInProgress = true;
        RefreshOverlayState();
        using var diagnostic = MonitorEngine.BeginDiagnosticActivity();
        try
        {
            await OverlayController.StartAsync(path);
            settings.OverlayPath = path;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or TimeoutException or IOException or ArgumentException)
        {
            Notify($"Couldn't start FrameOverlay: {exception.Message}");
        }
        finally
        {
            overlayTransitionInProgress = false;
            if (!closed) RefreshOverlaySoon();
        }
    }

    private string? PickOverlay()
    {
        var current = OverlayController.Locate(settings.OverlayPath);
        var path = NativeFileDialog.Open(WindowHandle, "Locate FrameOverlay.exe", "FrameOverlay|FrameOverlay.exe|Programs|*.exe",
            current is null ? null : Path.GetDirectoryName(current));
        if (path is not null)
        {
            settings.OverlayPath = path;
            settings.Save();
        }

        return path;
    }

    private void OverlayStart_Click(object sender, RoutedEventArgs e)
    {
        StartOverlay(prompt: true);
        RefreshOverlaySoon();
    }

    private async void OverlayNetworkStart_Click(object sender, RoutedEventArgs e)
    {
        if (dialogOpen || closed || stoppingInvestigations) return;
        await ShowDialogAsync(NewNativeNetworkInformation());
    }

    private ContentDialog NewNativeNetworkInformation()
    {
        var dialog = NewDialog("Native network collection");
        dialog.Content = "Network shows interface and app traffic, not peer latency or packet loss.";
        dialog.CloseButtonText = "Close";
        return dialog;
    }

    private void OverlayExit_Click(object sender, RoutedEventArgs e)
    {
        if (overlayTransitionInProgress) return;
        OverlayController.Quit();
        RefreshOverlaySoon();
    }

    private void OverlayAutoStart_Click(object sender, RoutedEventArgs e)
    {
        settings.StartOverlay = !settings.StartOverlay;
        OverlayAutoStartMenuItem.IsChecked = settings.StartOverlay;
        settings.Save();
    }

    private void OverlayLocate_Click(object sender, RoutedEventArgs e)
    {
        if (PickOverlay() is { } path)
        {
            Notify($"Overlay: {path}");
        }
    }

    // ---- Tools / Help ----

    private void Tool_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string { Length: > 0 } target)
        {
            return;
        }

        if (target == "app:cpu-details")
        {
            _ = ShowCpuDetailsAsync();
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Notify($"Couldn't open {target}: {exception.Message}");
        }
    }

    private void HelpNumbers_Click(object sender, RoutedEventArgs e)
    {
        var dialog = NewDialog("Reading the numbers");
        dialog.Content = new ScrollViewer { Content = BuildNumbersHelp(), MaxHeight = 520, Padding = new Thickness(0, 0, 16, 0) };
        dialog.CloseButtonText = "Close";
        _ = ShowDialogAsync(dialog);
    }

    private static Grid BuildNumbersHelp()
    {
        var rows = new (string Term, string Text)[]
        {
            ("Verdict", "Shows response symptoms and serious recent errors; other observations remain in Details. UI response, CPU-ready p99 and supported latency are compared with the preceding 60 s when available. The display summarizes up to 5 s and refreshes every 2 s; signals use different measurement windows."),
            ("PRESENTS/S / 1% LOW", "Present calls/s, not displayed frames. 1% low converts the mean slowest 1% of intervals to calls/s."),
            ("LATENCY", "Source-specific FrameOverlay timing (ms), not a physical input/display measurement."),
            ("HITCHES", "Slow Present intervals, last 10 s. Evidence is not proof of cause."),
            ("INPUT", "Window-message response (ms), not click-to-display latency. HUNG = unanswered probe or Windows hung status."),
            ("THREAD", "Busiest thread, as a share of the whole machine. High use alone proves neither useful work nor a bottleneck."),
            ("CTX/S", "Context switches/s: scheduling activity, not a lock-wait measurement."),
            ("PF/S", "Hard faults/s: page-ins from backing storage, not all page faults."),
            ("DPC / ISR", "Driver interrupt work. Long events can delay work on the same core; duration alone does not establish cause."),
        };

        var grid = new Grid { ColumnSpacing = 16, RowSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        foreach (var (term, text) in rows)
        {
            AddRow(grid, new TextBlock { Text = term, FontSize = ResponsivenessManager.Services.Ui.FontSize(11), FontWeight = FontWeights.SemiBold, Foreground = HeatBrushes.Label },
                new TextBlock { Text = text, FontSize = ResponsivenessManager.Services.Ui.FontSize(13), TextWrapping = TextWrapping.Wrap });
        }

        var legend = new StackPanel { Spacing = 6 };
        var colors = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var level in new[] { 0, 0.25, 0.5, 0.75, 1 })
        {
            colors.Children.Add(new Rectangle { Width = 28, Height = 8, Fill = HeatBrushes.ForLevel(level) });
        }

        legend.Children.Add(colors);
        legend.Children.Add(new TextBlock
        {
            Text = "Signal intensity; dimmed = unmeasured.",
            FontSize = ResponsivenessManager.Services.Ui.FontSize(12),
            Foreground = HeatBrushes.Label,
            TextWrapping = TextWrapping.Wrap
        });
        AddRow(grid, new TextBlock { Text = "Colors", FontSize = ResponsivenessManager.Services.Ui.FontSize(11), FontWeight = FontWeights.SemiBold, Foreground = HeatBrushes.Label }, legend);

        return grid;
    }

    private void HelpShortcuts_Click(object sender, RoutedEventArgs e)
    {
        var dialog = NewDialog("Keyboard shortcuts");
        dialog.Content = new ScrollViewer { Content = BuildShortcutsHelp(), MaxHeight = 520, Padding = new Thickness(0, 0, 16, 0) };
        dialog.CloseButtonText = "Close";
        _ = ShowDialogAsync(dialog);
    }

    private static Grid BuildShortcutsHelp()
    {
        var rows = new (string Keys, string Text)[]
        {
            ("Ctrl+1 to 9", "Switch tab"),
            ("Ctrl+,", "Settings"),
            ("Ctrl+F", "Filter processes"),
            ("Enter", "Pin selection; in search, pin the top match"),
            ("Esc", "Clear/leave search; elsewhere, unpin target"),
            ("Ctrl+C", "Copy selected row"),
            ("Del", "End selected process"),
            ("Ctrl+R", "Start or stop recording"),
            ("Ctrl+E", "Export process table"),
            ("Ctrl+P", "Pause updates"),
            ("Ctrl+T", "Always on top"),
            ("Ctrl+Shift+O", "Show or hide FrameOverlay"),
            ("Ctrl+Alt+O", "Toggle FrameOverlay globally (requires overlay)"),
            ("F1", "Reading the numbers"),
        };

        var grid = new Grid { ColumnSpacing = 16, RowSpacing = 6 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        foreach (var (keys, text) in rows)
        {
            AddRow(grid, new TextBlock { Text = keys, FontSize = ResponsivenessManager.Services.Ui.FontSize(13), FontFamily = new FontFamily("Consolas"), Foreground = OverlayOnBrush },
                new TextBlock { Text = text, FontSize = ResponsivenessManager.Services.Ui.FontSize(13), TextWrapping = TextWrapping.Wrap });
        }

        return grid;
    }

    private void HelpAbout_Click(object sender, RoutedEventArgs e)
    {
        var version = typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "";
        var dialog = NewDialog("Responsiveness Manager");
        dialog.Content = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = ResponsivenessManager.Services.Ui.FontSize(13),
            Text = $"Version {version}\n\nProcess responsiveness, frame pacing and system diagnostics.\n\n" +
                "Monitoring is read-only. Cooling, lighting and guided setting comparisons can change settings.",
        };
        dialog.CloseButtonText = "Close";
        _ = ShowDialogAsync(dialog);
    }

    private static void AddRow(Grid grid, FrameworkElement left, FrameworkElement right)
    {
        var row = grid.RowDefinitions.Count;
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(left, row);
        Grid.SetRow(right, row);
        Grid.SetColumn(right, 1);
        left.VerticalAlignment = VerticalAlignment.Top;
        grid.Children.Add(left);
        grid.Children.Add(right);
    }

    private ContentDialog NewDialog(string title) => new()
    {
        XamlRoot = Content.XamlRoot,
        Title = title,
        RequestedTheme = ElementTheme.Dark,
        Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"],
    };

    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
    {
        if (dialogOpen)
        {
            return ContentDialogResult.None;
        }

        dialogOpen = true;
        RefreshCpuMap();
        try
        {
            return await dialog.ShowAsync();
        }
        finally
        {
            dialogOpen = false;
            RefreshCpuMap();
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(int access, bool inherit, int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, int flags, char[] buffer, ref int size);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
