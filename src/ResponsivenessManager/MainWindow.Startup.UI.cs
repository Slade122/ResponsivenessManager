using ResponsivenessManager.Services;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using ResponsivenessManager.Controls;
using ResponsivenessManager.Core.Startup;
using ResponsivenessManager.ViewModels;
using Windows.UI;

namespace ResponsivenessManager;

public sealed partial class MainWindow
{
    private static readonly Color StartupAccent = ThemePalette.SeriesCyan4;
    private readonly List<(TextBlock Text, Border Background, FrameworkElement View)> startupViews = [];
    private DataTable startupPhases = null!, startupApps = null!, startupHistory = null!, startupComparison = null!;
    private TextBox startupPhaseSearch = null!, startupAppSearch = null!, startupHistorySearch = null!;
    private TextBlock startupPhaseSummary = null!, startupAppSummary = null!, startupHistorySummary = null!;
    private TextBlock startupHeading = null!, startupRecordingText = null!, startupCoverage = null!, startupOrigin = null!,
        startupMainPath = null!, startupPostBoot = null!, startupSignInWait = null!, startupSettled = null!,
        startupPhaseBarText = null!, startupPhaseHeading = null!, startupTimelineAxis = null!, startupGraphAxis = null!, startupLifetimeText = null!, startupBaseline = null!,
        startupActivitySummary = null!, startupLastLaunch = null!, startupLastActivity = null!, startupUnclosed = null!,
        startupComparisonSummary = null!;
    private StackPanel startupPhaseList = null!, startupWindowsPanel = null!;
    private ToggleButton startupWindowsToggle = null!;
    private Border startupPhaseTail = null!;
    private TextBlock startupPhaseTailText = null!;
    private Grid startupPhaseBar = null!, startupBootTimelineRows = null!, startupLifetimeRows = null!, startupActivityRows = null!;
    private ResourceHistoryVisual startupCpuPlot = null!, startupDiskPlot = null!;
    private ComboBox startupRunPicker = null!, startupAppScope = null!, startupActivityMetric = null!, startupActivityWindow = null!,
        startupPostLogonWindow = null!, startupComparisonWindow = null!, startupActivityAnchor = null!;
    private Button startupRecordButton = null!, startupCancelButton = null!, startupRefreshButton = null!, startupActivityBack = null!,
        startupActivityPrevious = null!, startupActivityNext = null!, startupActivityEarlier = null!, startupActivityLater = null!;
    private string? startupActivityFocus;
    private int startupActivityPage;
    private double startupActivityStart;
    private int startupViewIndex;
    private CheckBox startupDetailedWaits = null!;
    private Button startupRecordingOptions = null!;
    private sealed record StartupRun(string Id, string Label, StartupBootRecord? Boot, StartupCaptureResult? Capture)
    {
        public StartupProcessCosts Costs { get; } = StartupHistory.ProcessCosts(Capture);
    }
    private sealed record StartupPhaseRow(string Id, string Name, double? Milliseconds, double? DegradationMilliseconds, string Scope, string Detail);
    private sealed record StartupAppRow(string Id, string Name, string Source, double? Launch, double? Cpu,
        long? Read, long? Write, long? DiskRequests, double? LongestDiskService, string Observation, string Detail,
        string Trigger = "Unproven");

    private void BuildStartup()
    {
        startupViewIndex = Math.Clamp(settings.StartupView, 0, 4);
        for (var index = 0; index < 4; index++) StartupView.RowDefinitions.Add(new() { Height = GridLength.Auto });
        StartupView.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        var header = new Grid { Padding = new Thickness(12, 8, 12, 8), ColumnSpacing = 12 };
        header.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var heading = new StackPanel { Spacing = 3 };
        var title = StartupText("Startup", "StartupTitle", 20);
        title.FontWeight = FontWeights.SemiBold;
        heading.Children.Add(title);
        startupHeading = StartupCaption("Reading boot history...", "StartupHeading");
        heading.Children.Add(startupHeading);
        header.Children.Add(heading);
        startupRefreshButton = StartupButton("Refresh", "StartupRefresh", async (_, _) => await RefreshStartupAsync());
        Grid.SetColumn(startupRefreshButton, 1);
        header.Children.Add(startupRefreshButton);
        StartupView.Children.Add(header);
        var captureBar = new Controls.WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 6, Margin = new Thickness(12, 0, 12, 6) };
        startupRecordButton = StartupButton("Record next startup", "StartupRecord", async (_, _) => await ArmStartupAsync());
        startupCancelButton = StartupButton("Cancel recording", "StartupCancel", async (_, _) => await CancelStartupAsync());
        startupRecordButton.IsEnabled = startupCancelButton.IsEnabled = false;
        ToolTipService.SetToolTip(startupRecordButton, "Administrator access required. One boot only; no automatic reboot or startup-entry changes.");
        startupRecordingText = StartupText("Not recording.", "StartupRecordingStatus");
        startupRecordingText.VerticalAlignment = VerticalAlignment.Center;
        captureBar.Children.Add(startupRecordButton);
        captureBar.Children.Add(startupCancelButton);
        var recordingOptions = new StackPanel { Spacing = 12, MaxWidth = 340 };
        recordingOptions.Children.Add(StartupText("Next recording", size: 16));
        startupPostLogonWindow = StartupCombo();
        startupPostLogonWindow.Header = "Keep recording after sign-in";
        startupPostLogonWindow.HorizontalAlignment = HorizontalAlignment.Stretch;
        AutomationProperties.SetAutomationId(startupPostLogonWindow, "StartupPostLogonWindow");
        AutomationProperties.SetName(startupPostLogonWindow, "Recording time after sign-in");
        foreach (var name in new[] { "5 min after sign-in", "10 min after sign-in", "15 min after sign-in" })
            startupPostLogonWindow.Items.Add(name);
        startupPostLogonWindow.SelectedIndex = 1;
        ToolTipService.SetToolTip(startupPostLogonWindow, "Stops after sign-in, 20 minutes after boot, or if the auxiliary event trace nears its limit.");
        recordingOptions.Children.Add(startupPostLogonWindow);
        startupDetailedWaits = new CheckBox { Content = "Include detailed thread waits", FontSize = ResponsivenessManager.Services.Ui.FontSize(12) };
        AutomationProperties.SetAutomationId(startupDetailedWaits, "StartupDetailedWaits");
        ToolTipService.SetToolTip(startupDetailedWaits, "Adds scheduler waits; higher overhead and file growth may shorten coverage.");
        recordingOptions.Children.Add(startupDetailedWaits);
        recordingOptions.Children.Add(StartupCaption("Memory and shell response are included automatically. Detailed waits add recording overhead. No automatic reboot."));
        startupRecordingOptions = StartupButton("Recording options", "StartupRecordingOptions");
        startupRecordingOptions.Flyout = new Flyout { Content = recordingOptions };
        captureBar.Children.Add(startupRecordingOptions);
        captureBar.Children.Add(startupRecordingText);
        Grid.SetRow(captureBar, 1);
        StartupView.Children.Add(captureBar);
        var selection = new Grid { ColumnSpacing = 8, Margin = new Thickness(12, 0, 12, 4) };
        selection.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        selection.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        startupRunPicker = StartupCombo();
        startupRunPicker.HorizontalAlignment = HorizontalAlignment.Stretch;
        startupRunPicker.PlaceholderText = "No recorded boots";
        AutomationProperties.SetAutomationId(startupRunPicker, "StartupRun");
        AutomationProperties.SetName(startupRunPicker, "Selected startup");
        startupRunPicker.SelectionChanged += (_, _) =>
        {
            if (startupRunPicker.SelectedItem is ComboBoxItem { Tag: string id })
            {
                startupSelectedRun = id;
                startupActivityFocus = null;
                startupActivityPage = 0;
                startupSelectedInterval = startupTimelineDomain = null;
                startupTimelineFocus = null;
                startupFocusedPhaseKey = null;
                startupInspectedPhaseStep = null;
                startupTimelinePage = 0;
                startupActivityStart = startupActivityAnchor.SelectedIndex == 1 &&
                    SelectedStartup?.Capture?.LogonOffsetSeconds is { } logon
                        ? Math.Floor(logon / StartupCaptureAnalyzer.ActivityBucketSeconds) * StartupCaptureAnalyzer.ActivityBucketSeconds : 0;
                ApplyStartupSelection();
            }
        };
        selection.Children.Add(startupRunPicker);
        var details = StartupButton("Measurement details", "StartupDetails", async (_, _) =>
            await ShowDefenderDetailsAsync("Startup measurements", StartupMeasurementDetails()));
        Grid.SetColumn(details, 1);
        selection.Children.Add(details);
        Grid.SetRow(selection, 2);
        StartupView.Children.Add(selection);
        var strip = new Controls.WrapPanel { HorizontalSpacing = 2, VerticalSpacing = 2, Margin = new Thickness(10, 4, 10, 4) };
        Grid.SetRow(strip, 3);
        StartupView.Children.Add(strip);
        var views = new (string Name, FrameworkElement View)[]
        {
            ("Boot phases", BuildStartupTimeline()),
            ("Apps", BuildStartupApps()),
            ("History", BuildStartupHistory()),
            ("Compare boots", BuildStartupComparison()),
            ("Timeline", BuildSharedStartupTimeline()),
        };
        foreach (var (name, view) in views)
        {
            var text = MemoryText(name, 12);
            var background = new Border { CornerRadius = new CornerRadius(4), Padding = new Thickness(10, 4, 10, 4), Child = text };
            Grid.SetRow(view, 4);
            StartupView.Children.Add(view);
            startupViews.Add((text, background, view));
        }
        foreach (var index in new[] { 4, 0, 1, 3, 2 })
        {
            var button = new Button { Content = startupViews[index].Background, Style = (Style)Application.Current.Resources["TabButtonStyle"] };
            AutomationProperties.SetName(button, "Startup " + views[index].Name);
            button.Click += (_, _) => { startupViewIndex = index; SelectStartupView(); };
            strip.Children.Add(button);
        }
        StartupView.SizeChanged += (_, _) => startupRecordingText.MaxWidth = Math.Max(180, StartupView.ActualWidth - 36);
        SelectStartupView();
    }

    private void SelectStartupView()
    {
        settings.StartupView = startupViewIndex;
        for (var index = 0; index < startupViews.Count; index++)
        {
            var item = startupViews[index];
            var selected = index == startupViewIndex;
            item.View.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            item.Text.Foreground = selected ? HeatBrushes.Neutral : HeatBrushes.Label;
            item.Background.Background = selected ? (Brush)Application.Current.Resources["FrozenSelectionBrush"] : null;
        }
    }

    private FrameworkElement BuildStartupTimeline()
    {
        startupPhases = new DataTable("startup.phases", new TableColumn[]
        {
            TableColumn.Of<StartupPhaseRow>("Phase or item", 250, row => row.Name, alignRight: false, maximumFitWidth: 250),
            TableColumn.Of<StartupPhaseRow>("Reported duration", 150, row => StartupDuration(row.Milliseconds), row => row.Milliseconds),
            TableColumn.Of<StartupPhaseRow>("Extra time reported by Windows", 200, row => StartupDuration(row.DegradationMilliseconds), row => row.DegradationMilliseconds,
                toolTip: "Windows-reported excess time for selected slow items, not a complete list or proven cause."),
            TableColumn.Of<StartupPhaseRow>("Scope", ActivityReadings.WideWidth, row => row.Scope, alignRight: false),
        }, row => ((StartupPhaseRow)row).Id, 2, true, singleSelection: true);
        startupPhases.RowTapped += row => _ = ShowDefenderDetailsAsync(((StartupPhaseRow)row).Name, ((StartupPhaseRow)row).Detail);
        startupPhases.RowToolTip = row => ((StartupPhaseRow)row).Detail;
        var table = StartupSearchView(startupPhases, "StartupPhases", "phases and Windows delays", ApplyStartupPhases, out startupPhaseSearch, out startupPhaseSummary);
        var overview = new StackPanel { Spacing = 10, Padding = new Thickness(12, 8, 12, 0) };
        var metrics = new Grid { ColumnSpacing = 16, RowSpacing = 10 };
        void Metric(string title, string id, string help, out TextBlock value)
        {
            var group = new StackPanel { Spacing = 3 };
            group.Children.Add(StartupCaption(title));
            value = StartupText("--", id, 20);
            value.FontWeight = FontWeights.SemiBold;
            group.Children.Add(value);
            ToolTipService.SetToolTip(group, help);
            metrics.Children.Add(group);
        }
        Metric("Main boot work", "StartupMainPath", "Windows-reported main-path duration. Not power-button-to-desktop wall time.", out startupMainPath);
        Metric("Post-boot work", "StartupPostBoot", "Windows-reported post-boot duration; not proof every startup app finished.", out startupPostBoot);
        Metric("Sign-in wait", "StartupSignInWait", "Windows-reported user-logon waiting duration, kept separate.", out startupSignInWait);

        void ArrangeMetrics()
        {
            var columns = metrics.ActualWidth >= 540 ? 3 : metrics.ActualWidth >= 360 ? 2 : 1;
            if (metrics.ColumnDefinitions.Count == columns) return;
            metrics.ColumnDefinitions.Clear();
            metrics.RowDefinitions.Clear();
            for (var index = 0; index < columns; index++) metrics.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            for (var index = 0; index < (metrics.Children.Count + columns - 1) / columns; index++) metrics.RowDefinitions.Add(new() { Height = GridLength.Auto });
            for (var index = 0; index < metrics.Children.Count; index++)
            {
                Grid.SetColumn((FrameworkElement)metrics.Children[index], index % columns);
                Grid.SetRow((FrameworkElement)metrics.Children[index], index / columns);
            }
        }
        metrics.SizeChanged += (_, _) => ArrangeMetrics();
        ArrangeMetrics();
        startupCoverage = StartupCaption("No boot selected.", "StartupCoverage");
        overview.Children.Add(startupCoverage);
        var phaseGroup = new StackPanel { Spacing = 4 };
        startupPhaseHeading = StartupText("Windows-reported phases", size: 14);
        startupPhaseHeading.FontWeight = FontWeights.SemiBold;
        phaseGroup.Children.Add(startupPhaseHeading);
        var strip = new Grid { ColumnSpacing = 6 };
        strip.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        strip.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        startupPhaseBar = new Grid { Height = 16, ColumnSpacing = 2 };
        AutomationProperties.SetAutomationId(startupPhaseBar, "StartupPhaseBar");
        ToolTipService.SetToolTip(startupPhaseBar, "Recorded phases to scale, up to the last recorded boundary. Select a phase to zoom.");
        strip.Children.Add(startupPhaseBar);
        startupPhaseTailText = StartupCaption("", "StartupPhaseTail");
        startupPhaseTail = new Border
        {
            Child = startupPhaseTailText, Padding = new Thickness(6, 0, 6, 0), CornerRadius = new CornerRadius(2),
            BorderThickness = new Thickness(1), BorderBrush = ThemePalette.Brush(ThemePalette.SeriesCyan3), Visibility = Visibility.Collapsed
        };
        ToolTipService.SetToolTip(startupPhaseTail, "Recording stopped before this phase ended, so it is not drawn to scale.");
        Grid.SetColumn(startupPhaseTail, 1);
        strip.Children.Add(startupPhaseTail);
        phaseGroup.Children.Add(strip);
        startupPhaseBarText = StartupCaption("", "StartupPhaseBarText");
        phaseGroup.Children.Add(startupPhaseBarText);
        phaseGroup.Children.Add(StartupCaption("Select a recorded phase to zoom into its boot steps."));
        startupPhaseList = new StackPanel { Spacing = 2 };
        AutomationProperties.SetAutomationId(startupPhaseList, "StartupPhaseList");
        phaseGroup.Children.Add(startupPhaseList);
        var settled = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        settled.Children.Add(StartupCaption("Low activity first observed"));
        startupSettled = StartupText("--", "StartupSettled");
        settled.Children.Add(startupSettled);
        ToolTipService.SetToolTip(settled, "First 10 quiet seconds after matched launches, or sign-in when ETW is incomplete; not app readiness.");
        phaseGroup.Children.Add(settled);
        overview.Children.Add(phaseGroup);
        startupWindowsPanel = new StackPanel { Spacing = 4 };
        startupWindowsPanel.Children.Add(StartupCaption("Measured by Windows with different boundaries. Don't add these to the recorded phases."));
        startupWindowsPanel.Children.Add(metrics);
        startupBootTimelineRows = new Grid { RowSpacing = 2 };
        AutomationProperties.SetAutomationId(startupBootTimelineRows, "StartupBootTimeline");
        startupWindowsPanel.Children.Add(startupBootTimelineRows);
        startupTimelineAxis = StartupCaption("", "StartupTimelineAxis");
        startupWindowsPanel.Children.Add(startupTimelineAxis);
        ToolTipService.SetToolTip(startupBootTimelineRows, "Bars use only explicit Event 100 offsets; gaps are not inferred.");
        startupWindowsToggle = StartupDisclosure("Windows-reported timings", "StartupWindowsTimings", startupWindowsPanel);
        startupWindowsToggle.HorizontalAlignment = HorizontalAlignment.Left;
        startupWindowsToggle.Checked += (_, _) => { if (startupPhases is not null) ApplyStartupPhases(); };
        startupWindowsToggle.Unchecked += (_, _) => { if (startupPhases is not null) ApplyStartupPhases(); };
        overview.Children.Add(startupWindowsToggle);
        overview.Children.Add(startupWindowsPanel);
        var costActions = new Controls.WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 4 };
        costActions.Children.Add(StartupButton("Startup app costs", "StartupInspectMatchedCosts", (_, _) =>
        {
            startupViewIndex = 1;
            startupAppScope.SelectedIndex = 0;
            SelectStartupView();
            ApplyStartupApps();
        }));
        costActions.Children.Add(StartupButton("All process costs", "StartupInspectCosts", (_, _) =>
        {
            startupViewIndex = 1;
            startupAppScope.SelectedIndex = 1;
            SelectStartupView();
            ApplyStartupApps();
        }));
        overview.Children.Add(costActions);
        var activity = new StackPanel { Spacing = 8 };
        costActions.Children.Add(StartupDisclosure("Recording details", "StartupRecordedActivity", activity));
        startupOrigin = StartupCaption("Record the next startup for process timing and activity.", "StartupTimingOrigin");
        activity.Children.Add(startupOrigin);
        var plots = new Grid { ColumnSpacing = 16, RowSpacing = 10 };
        FrameworkElement Plot(string name, string id, out ResourceHistoryVisual plot)
        {
            var group = new StackPanel { Spacing = 4 };
            group.Children.Add(StartupText(name));
            plot = new ResourceHistoryVisual(StartupAccent, inspect: true)
            {
                Height = 90, InspectionLabel = name, FormatTime = time => $"+{time / 1000.0:0.0}s",
            };
            AutomationProperties.SetAutomationId(plot, id);
            group.Children.Add(plot);
            return group;
        }
        plots.Children.Add(Plot("CPU / machine", "StartupCpuPlot", out startupCpuPlot));
        plots.Children.Add(Plot("Busiest disk / active", "StartupDiskPlot", out startupDiskPlot));
        ArrangeResourceColumns(plots, 2);
        activity.Children.Add(plots);
        startupGraphAxis = StartupCaption("", "StartupGraphAxis");
        activity.Children.Add(startupGraphAxis);
        startupLifetimeText = StartupCaption("No process recording.", "StartupLifetimeSummary");
        activity.Children.Add(startupLifetimeText);
        startupLifetimeRows = new Grid { RowSpacing = 3 };
        activity.Children.Add(startupLifetimeRows);
        overview.Children.Add(activity);
        var root = new Grid();
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        root.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        var scroll = new ScrollViewer
        {
            Content = overview, MaxHeight = 350,
            HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        root.SizeChanged += (_, _) => scroll.MaxHeight = Math.Max(100, root.ActualHeight * 0.6);
        root.Children.Add(scroll);
        Grid.SetRow(table, 1);
        root.Children.Add(table);
        return root;
    }

    private FrameworkElement BuildStartupApps()
    {
        startupApps = new DataTable("startup.apps", new TableColumn[]
        {
            TableColumn.Of<StartupAppRow>("App / process", 190, row => row.Name, alignRight: false, maximumFitWidth: 240),
            TableColumn.Of<StartupAppRow>("Source", 125, row => row.Source, alignRight: false, maximumFitWidth: 130),
            TableColumn.Of<StartupAppRow>("Trigger", 110, row => row.Trigger, alignRight: false,
                toolTip: "Recorded task trigger or inherited attribution; other command matches are unverified.", maximumFitWidth: 120),
            TableColumn.Of<StartupAppRow>("Launch (m:ss)", 110, row => StartupClock(row.Launch), row => row.Launch,
                toolTip: "Minutes and seconds from trace start, not an app-ready duration. Select a row for precise timing."),
            TableColumn.Of<StartupAppRow>("CPU work", 100, row => StartupDuration(row.Cpu), row => row.Cpu,
                toolTip: "Sampled CPU cost where available. Never an app's initialization elapsed time."),
            TableColumn.Of<StartupAppRow>("Disk read", 100, row => row.Read is { } bytes ? Size(bytes) : "--", row => row.Read),
            TableColumn.Of<StartupAppRow>("Disk write", 100, row => row.Write is { } bytes ? Size(bytes) : "--", row => row.Write),
            TableColumn.Of<StartupAppRow>("Evidence", ActivityReadings.WideWidth, row => row.Observation, alignRight: false),
        }, row => ((StartupAppRow)row).Id, 4, true, maximumRows: 10000, singleSelection: true);
        startupApps.RowTapped += row =>
        {
            var item = (StartupAppRow)row;
            _ = ShowDefenderDetailsAsync(item.Name, item.Detail +
                $"\n\nDisk requests: {item.DiskRequests?.ToString("N0") ?? "--"}\nLongest disk service: {StartupDiskService(item.LongestDiskService)}");
        };
        startupApps.RowToolTip = row => ((StartupAppRow)row).Detail;
        startupAppScope = StartupCombo();
        AutomationProperties.SetAutomationId(startupAppScope, "StartupAppScope");
        AutomationProperties.SetName(startupAppScope, "Startup evidence filter");
        foreach (var name in new[] { "Matched startup processes", "All recorded processes", "Windows-reported slow items", "Configured entries not observed", "Current configuration (not this boot)" })
            startupAppScope.Items.Add(name);
        startupAppScope.SelectedIndex = 0;
        startupAppScope.SelectionChanged += (_, _) => { startupActivityFocus = null; startupActivityPage = 0; ApplyStartupApps(); };
        var overview = new StackPanel { Spacing = 8, Padding = new Thickness(12, 0, 12, 0) };
        var activityContent = new StackPanel { Spacing = 6 };
        var milestones = new Grid { ColumnSpacing = 16, RowSpacing = 6 };
        void Milestone(string title, string id, string help, out TextBlock value)
        {
            var group = new StackPanel { Spacing = 2 };
            group.Children.Add(StartupCaption(title));
            value = StartupText("--", id, 15);
            group.Children.Add(value);
            ToolTipService.SetToolTip(group, help);
            milestones.Children.Add(group);
        }
        Milestone("Last matched launch", "StartupLastLaunch",
            "Last observed candidate startup-process launch in the target session, not a complete list.", out startupLastLaunch);
        Milestone("Last observed work", "StartupLastActivity",
            "End of the last five-second bucket with sampled CPU or recorded disk activity from matched processes; at capture end means later work is unknown. Not app readiness.", out startupLastActivity);
        Milestone("No exit observed", "StartupUnclosed",
            "Matched process lifetimes with no recorded exit before capture ended; this does not establish whether an app is ready.", out startupUnclosed);
        ArrangeResourceColumns(milestones, 3);
        activityContent.Children.Add(milestones);
        var controls = new Controls.WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 4 };
        startupActivityBack = StartupButton("Back to startup entries", "StartupActivityBack", (_, _) =>
        {
            startupActivityFocus = null;
            startupActivityPage = 0;
            RenderStartupActivity();
        });
        startupActivityBack.Visibility = Visibility.Collapsed;
        controls.Children.Add(startupActivityBack);
        startupActivityMetric = StartupCombo();
        AutomationProperties.SetName(startupActivityMetric, "Activity metric");
        AutomationProperties.SetAutomationId(startupActivityMetric, "StartupActivityMetric");
        foreach (var name in new[] { "Sampled CPU work", "Disk reads", "Disk writes" }) startupActivityMetric.Items.Add(name);
        startupActivityMetric.SelectedIndex = 0;
        controls.Children.Add(startupActivityMetric);
        startupActivityWindow = StartupCombo();
        AutomationProperties.SetName(startupActivityWindow, "Activity time window");
        AutomationProperties.SetAutomationId(startupActivityWindow, "StartupActivityWindow");
        foreach (var name in new[] { "First minute", "First 2 minutes", "Full recorded window" }) startupActivityWindow.Items.Add(name);
        startupActivityWindow.SelectedIndex = 2;
        controls.Children.Add(startupActivityWindow);
        startupActivityAnchor = StartupCombo();
        AutomationProperties.SetName(startupActivityAnchor, "Activity timeline origin");
        AutomationProperties.SetAutomationId(startupActivityAnchor, "StartupActivityAnchor");
        foreach (var name in new[] { "From boot trace start", "Around sign-in" }) startupActivityAnchor.Items.Add(name);
        startupActivityAnchor.SelectedIndex = 0;
        controls.Children.Add(startupActivityAnchor);
        startupActivityEarlier = StartupButton("Earlier time", "StartupActivityEarlier", (_, _) =>
        {
            startupActivityStart = Math.Max(0, startupActivityStart - 60);
            startupActivityPage = 0;
            RenderStartupActivity();
        });
        startupActivityLater = StartupButton("Later time", "StartupActivityLater", (_, _) =>
        {
            startupActivityStart += 60;
            startupActivityPage = 0;
            RenderStartupActivity();
        });
        controls.Children.Add(startupActivityEarlier);
        controls.Children.Add(startupActivityLater);
        startupActivityPrevious = StartupButton("Previous", "StartupActivityPrevious", (_, _) =>
        {
            startupActivityPage--;
            RenderStartupActivity();
        });
        startupActivityNext = StartupButton("Next", "StartupActivityNext", (_, _) =>
        {
            startupActivityPage++;
            RenderStartupActivity();
        });
        controls.Children.Add(startupActivityPrevious);
        controls.Children.Add(startupActivityNext);
        activityContent.Children.Add(controls);
        startupActivitySummary = StartupCaption("", "StartupActivitySummary");
        activityContent.Children.Add(startupActivitySummary);
        startupActivityRows = new Grid { RowSpacing = 3 };
        AutomationProperties.SetAutomationId(startupActivityRows, "StartupActivityRows");
        activityContent.Children.Add(startupActivityRows);
        startupActivityMetric.SelectionChanged += (_, _) => { startupActivityPage = 0; RenderStartupActivity(); };
        void ResetActivityWindow()
        {
            startupActivityStart = startupActivityAnchor.SelectedIndex == 1 && SelectedStartup?.Capture?.LogonOffsetSeconds is { } logon
                ? Math.Floor(logon / StartupCaptureAnalyzer.ActivityBucketSeconds) * StartupCaptureAnalyzer.ActivityBucketSeconds : 0;
            startupActivityPage = 0;
            RenderStartupActivity();
        }
        startupActivityWindow.SelectionChanged += (_, _) => ResetActivityWindow();
        startupActivityAnchor.SelectionChanged += (_, _) => ResetActivityWindow();
        overview.Children.Add(activityContent);
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        tools.Children.Add(startupAppScope);
        tools.Children.Add(StartupDisclosure("Activity chart", "StartupAppActivity", activityContent));
        var table = StartupSearchView(startupApps, "StartupApps", "startup apps", ApplyStartupApps,
            out startupAppSearch, out startupAppSummary, tools);
        return DefenderOverviewTable(overview, table);
    }

    private FrameworkElement BuildStartupHistory()
    {
        startupHistory = new DataTable("startup.history", new TableColumn[]
        {
            TableColumn.Of<StartupRun>("Started", 170, row => StartupDate(row.Boot?.BootStartUtc ?? row.Capture?.StartedUtc ?? row.Boot?.ReportedUtc),
                row => row.Boot?.BootStartUtc ?? row.Capture?.StartedUtc ?? row.Boot?.ReportedUtc, alignRight: false),
            TableColumn.Of<StartupRun>("Transition", 120, row => row.Boot?.BootKind ?? row.Capture?.BootKind ?? "Unknown", alignRight: false),
            TableColumn.Of<StartupRun>("Main path", 110, row => StartupDuration(row.Boot?.MainPathMilliseconds), row => row.Boot?.MainPathMilliseconds),
            TableColumn.Of<StartupRun>("Post-boot", 110, row => StartupDuration(row.Boot?.PostBootMilliseconds), row => row.Boot?.PostBootMilliseconds),
            TableColumn.Of<StartupRun>("Sign-in wait", 115, row => StartupDuration(row.Boot?.SignInWaitMilliseconds), row => row.Boot?.SignInWaitMilliseconds),
            TableColumn.Of<StartupRun>("Recorded (m:ss)", 130, row => StartupClock(row.Capture?.DurationSeconds), row => row.Capture?.DurationSeconds,
                toolTip: "Recording duration, not time until startup completed."),
            TableColumn.Of<StartupRun>("Coverage", ActivityReadings.WideWidth, row => StartupCoverageLabel(row.Capture), alignRight: false),
        }, row => ((StartupRun)row).Id, 0, true, maximumRows: 1000, singleSelection: true);
        startupHistory.RowTapped += row =>
        {
            startupSelectedRun = ((StartupRun)row).Id;
            SelectStartupRunItem();
            startupViewIndex = 0;
            SelectStartupView();
            ApplyStartupSelection();
        };
        var table = StartupSearchView(startupHistory, "StartupHistory", "boot history", ApplyStartupHistory,
            out startupHistorySearch, out startupHistorySummary);
        startupBaseline = StartupCaption("Select a boot to compare matching transitions.", "StartupBaseline");
        var overview = new StackPanel { Padding = new Thickness(12, 8, 12, 0) };
        overview.Children.Add(startupBaseline);
        return DefenderOverviewTable(overview, table);
    }

    private FrameworkElement BuildStartupComparison()
    {
        startupComparison = new DataTable("startup.comparison", new TableColumn[]
        {
            TableColumn.Of<StartupEntryComparison>("Startup entry", 210, row => row.Name, alignRight: false, maximumFitWidth: 240),
            TableColumn.Of<StartupEntryComparison>("Previous CPU", 120, row => StartupDuration(row.Previous.CpuMilliseconds), row => row.Previous.CpuMilliseconds),
            TableColumn.Of<StartupEntryComparison>("Selected CPU", 120, row => StartupDuration(row.Current.CpuMilliseconds), row => row.Current.CpuMilliseconds),
            TableColumn.Of<StartupEntryComparison>("CPU change", 120,
                row => ComparisonDelta(row, row.Previous.CpuMilliseconds, row.Current.CpuMilliseconds),
                row => row.ConfigurationMatches ? row.Current.CpuMilliseconds - row.Previous.CpuMilliseconds : null),
            TableColumn.Of<StartupEntryComparison>("Evidence", ActivityReadings.WideWidth, row => row.Observation, alignRight: false),
        }, row => ((StartupEntryComparison)row).Id, 2, true, maximumRows: 10000, singleSelection: true);
        AutomationProperties.SetAutomationId(startupComparison, "StartupComparisonTable");
        startupComparison.EmptyMessage = "Two recordings with the same boot type, owner and verified sign-in are required.";
        startupComparison.RowTapped += row =>
        {
            var item = (StartupEntryComparison)row;
            static string Launch(double? seconds) => seconds is { } value ? $"{value:+0.000;-0.000;0.000} s" : "--";
            _ = ShowDefenderDetailsAsync(item.Name, $"{item.Id}\n{item.Observation}\n\n" +
                $"Disk reads: previous {StartupBytes(item.Previous.ReadBytes)}, selected {StartupBytes(item.Current.ReadBytes)}\n" +
                $"Disk writes: previous {StartupBytes(item.Previous.WriteBytes)}, selected {StartupBytes(item.Current.WriteBytes)}\n" +
                $"First launch relative to sign-in: previous {Launch(item.PreviousLaunchFromLogonSeconds)}, selected {Launch(item.CurrentLaunchFromLogonSeconds)}\n\n" +
                "Costs: attributed processes in complete 5-second buckets.\n" +
                "Negative launch offset: before sign-in.\n" +
                "Unknown matches stay blank; configuration changes suppress deltas.\n" +
                "Activity is not initialization time or app readiness.");
        };
        startupComparison.RowToolTip = row => ((StartupEntryComparison)row).Name + "\n" + ((StartupEntryComparison)row).Observation;
        var overview = new StackPanel { Spacing = 6, Padding = new Thickness(12, 8, 12, 6) };
        overview.Children.Add(StartupCaption("CPU work by startup app. Select a row for disk costs and launch timing."));
        startupComparisonWindow = StartupCombo();
        AutomationProperties.SetName(startupComparisonWindow, "Comparison interval after sign-in");
        AutomationProperties.SetAutomationId(startupComparisonWindow, "StartupComparisonWindow");
        foreach (var name in new[] { "First minute after sign-in", "First 2 minutes after sign-in", "Common post-sign-in coverage" })
            startupComparisonWindow.Items.Add(name);
        startupComparisonWindow.SelectedIndex = 1;
        startupComparisonWindow.SelectionChanged += (_, _) => ApplyStartupComparison();
        overview.Children.Add(startupComparisonWindow);
        startupComparisonSummary = StartupCaption("", "StartupComparisonSummary");
        overview.Children.Add(startupComparisonSummary);
        return DefenderOverviewTable(overview, startupComparison);
    }

    private static string ComparisonDelta(StartupEntryComparison row, double? previous, double? current)
    {
        if (!row.ConfigurationMatches || previous is null || current is null) return "--";
        var delta = (current.Value - previous.Value) / 1000;
        return $"{delta:+0.000;-0.000;0.000} s";
    }

    private FrameworkElement StartupSearchView(DataTable table, string id, string name, Action refresh,
        out TextBox search, out TextBlock summary, FrameworkElement? tools = null)
    {
        var view = new Grid { Padding = new Thickness(12, 8, 12, 8), RowSpacing = 8 };
        view.RowDefinitions.Add(new() { Height = GridLength.Auto });
        view.RowDefinitions.Add(new() { Height = GridLength.Auto });
        view.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        var toolbar = new Controls.WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 8 };
        var input = new TextBox { PlaceholderText = "Search " + name, Width = 260, FontSize = ResponsivenessManager.Services.Ui.FontSize(12), MinHeight = 32,
            Padding = new Thickness(10, 4, 10, 4), CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
        search = input;
        AutomationProperties.SetAutomationId(search, id + "Search");
        AutomationProperties.SetName(search, "Search " + name);
        AutomationProperties.SetHelpText(search, "Search displayed columns. Process selection does not apply.");
        search.TextChanged += (_, _) => refresh();
        view.SizeChanged += (_, _) => input.Width = Math.Min(260, Math.Max(0, view.ActualWidth - 24));
        toolbar.Children.Add(input);
        if (tools is not null) toolbar.Children.Add(tools);
        view.Children.Add(toolbar);
        summary = StartupCaption("", id + "Summary");
        Grid.SetRow(summary, 1);
        view.Children.Add(summary);
        Grid.SetRow(table, 2);
        view.Children.Add(table);
        AutomationProperties.SetAutomationId(table, id + "Table");
        AutomationProperties.SetName(table, name);
        return view;
    }

    private TextBlock StartupText(string text, string? id = null, double size = 12)
    {
        var block = MemoryText(text, size);
        block.TextWrapping = TextWrapping.Wrap;
        if (id is not null) AutomationProperties.SetAutomationId(block, id);
        return block;
    }

    private TextBlock StartupCaption(string text, string? id = null)
    {
        var block = StartupText(text, id, 11);
        block.Foreground = HeatBrushes.Label;
        return block;
    }

    private static ComboBox StartupCombo() => new()
    {
        FontSize = ResponsivenessManager.Services.Ui.FontSize(12), MinHeight = 32, Padding = new Thickness(10, 4, 8, 4),
        CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Center
    };

    private static Button StartupButton(string text, string id, RoutedEventHandler? action = null)
    {
        var button = new Button { Content = text, Style = (Style)Application.Current.Resources["FlatButtonStyle"],
            MinHeight = 32, CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAutomationId(button, id);
        if (action is not null) button.Click += action;
        return button;
    }

    private static ToggleButton StartupDisclosure(string text, string id, FrameworkElement content)
    {
        content.Visibility = Visibility.Collapsed;
        var toggle = new ToggleButton { Content = text, Style = (Style)Application.Current.Resources["FlatToggleStyle"],
            MinHeight = 32, CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAutomationId(toggle, id);
        AutomationProperties.SetHelpText(toggle, "Show or hide " + text.ToLowerInvariant() + ".");
        AutomationProperties.SetLabeledBy(content, toggle);
        toggle.Checked += (_, _) => content.Visibility = Visibility.Visible;
        toggle.Unchecked += (_, _) => content.Visibility = Visibility.Collapsed;
        return toggle;
    }

    private static string StartupClock(double? seconds) =>
        seconds is { } value && double.IsFinite(value) && value >= 0 ? StartupTimelineTime(value) : "--";

    private void RenderStartupLifetimes(StartupCaptureResult? capture)
    {
        startupLifetimeRows.Children.Clear();
        startupLifetimeRows.ColumnDefinitions.Clear();
        startupLifetimeRows.RowDefinitions.Clear();
        var processes = capture?.Processes.Where(process => process.StartupEntryId is not null)
            .OrderBy(process => process.LaunchSeconds).Take(12).ToArray() ?? [];
        if (processes.Length == 0)
        {
            startupLifetimeText.Text = capture is null ? "No process recording." : "No confidently matched startup-process lifetimes. See Startup apps for all recorded processes.";
            return;
        }
        startupLifetimeText.Text = "Matched process lifetimes / first 12. Bar end is exit or recording end, not readiness.";
        startupLifetimeRows.ColumnDefinitions.Add(new() { Width = new GridLength(160) });
        startupLifetimeRows.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        var end = Math.Max(1, capture!.DurationSeconds ??
            capture.Samples.Select(sample => sample.OffsetSeconds).DefaultIfEmpty(0).Max());
        for (var index = 0; index < processes.Length; index++)
        {
            var process = processes[index];
            startupLifetimeRows.RowDefinitions.Add(new() { Height = new GridLength(20) });
            var label = StartupText(System.IO.Path.GetFileName(process.Image), size: 11);
            label.TextWrapping = TextWrapping.NoWrap;
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            Grid.SetRow(label, index);
            startupLifetimeRows.Children.Add(label);
            var lane = new Grid { ColumnSpacing = 0, Margin = new Thickness(8, 3, 0, 3) };
            var start = Math.Clamp(process.LaunchSeconds / end, 0, 1);
            var stop = Math.Clamp((process.ExitSeconds ?? end) / end, start, 1);
            lane.ColumnDefinitions.Add(new() { Width = new GridLength(start, GridUnitType.Star) });
            lane.ColumnDefinitions.Add(new() { Width = new GridLength(Math.Max(0.001, stop - start), GridUnitType.Star) });
            lane.ColumnDefinitions.Add(new() { Width = new GridLength(Math.Max(0, 1 - stop), GridUnitType.Star) });
            var bar = new Border { Background = ThemePalette.Brush(StartupAccent), Opacity = 0.65, CornerRadius = new CornerRadius(2) };
            Grid.SetColumn(bar, 1);
            lane.Children.Add(bar);
            var detail = $"{process.Image}\nLaunch {StartupOffset(process.LaunchSeconds)}\n" +
                (process.ExitSeconds is { } exit ? $"Exit {StartupOffset(exit)}" : "No exit observed before recording ended");
            ToolTipService.SetToolTip(lane, detail);
            AutomationProperties.SetName(lane, detail);
            Grid.SetRow(lane, index);
            Grid.SetColumn(lane, 1);
            startupLifetimeRows.Children.Add(lane);
        }
    }
}
