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
    private readonly List<FrameworkElement> startupViews = [];
    private readonly Dictionary<int, NavigationButton> startupNavigation = [];
    private DataTable startupPhases = null!, startupApps = null!, startupHistory = null!, startupComparison = null!;
    private TextBox startupPhaseSearch = null!, startupAppSearch = null!, startupHistorySearch = null!;
    private TextBlock startupPhaseSummary = null!, startupAppSummary = null!, startupHistorySummary = null!;
    private TextBlock startupTitle = null!, startupRecordingText = null!, startupCoverage = null!, startupOrigin = null!,
        startupMainPath = null!, startupPostBoot = null!, startupSignInWait = null!, startupSettled = null!,
        startupPhaseBarText = null!, startupPhaseHeading = null!, startupTimelineAxis = null!, startupGraphAxis = null!, startupLifetimeText = null!, startupBaseline = null!,
        startupActivitySummary = null!, startupLastLaunch = null!, startupLastActivity = null!, startupUnclosed = null!,
        startupComparisonSummary = null!;
    private TextBlock startupOverviewTime = null!, startupOverviewComparison = null!,
        startupOverviewFindings = null!, startupOverviewCoverage = null!, startupOverviewTimelineDescription = null!,
        startupOverviewSignInWait = null!;
    private Grid startupOverviewTimelineBar = null!, startupOverviewTimelineAxis = null!;
    private Controls.WrapPanel startupOverviewTimelineStages = null!;
    private StackPanel startupOverviewFlaggedList = null!, startupOverviewProcesses = null!;
    private TextBlock startupOverviewRecordingSummary = null!, startupOverviewProcessesDescription = null!;
    private Button startupOverviewReportsAction = null!, startupOverviewAppsAction = null!, startupOverviewProcessesAction = null!,
        startupAppsClearFocus = null!;
    private StackPanel startupRecordingPanel = null!;
    private TextBlock startupHistorySelected = null!, startupHistoryPrevious = null!,
        startupHistoryDifference = null!;
    private readonly ProgressBar[] startupHistoryBars = new ProgressBar[6];
    private readonly TextBlock[] startupHistoryBarValues = new TextBlock[6];
    private ComboBox startupHistoryReference = null!;
    private bool startupHistoryReferenceUpdating;
    private string? startupHistoryReferenceId, startupAppScopeRunId;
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
        string Trigger = "Unproven", long? Memory = null, StartupProcessObservation? Process = null,
        StartupActivityGroup? Group = null);

    private void BuildStartupNavigation()
    {
        foreach (var (index, label) in new[] { (5, "Overview"), (1, "Startup apps"), (2, "History"), (4, "Advanced") })
        {
            var item = CreateNavigationButton(label, StartupAccent, "StartupNavigation" + index, () =>
            {
                startupViewIndex = index;
                SelectStartupView();
                SelectTab(StartupTab);
            });
            item.Button.Margin = new Thickness(12, 0, 0, 0);
            item.Button.Visibility = Visibility.Collapsed;
            startupNavigation.Add(index, item);
            TabStrip.Children.Add(item.Button);
        }
    }

    private void UpdateStartupNavigation()
    {
        foreach (var (index, item) in startupNavigation)
        {
            item.Button.Visibility = currentTab == StartupTab ? Visibility.Visible : Visibility.Collapsed;
            SetNavigationSelected(item, currentTab == StartupTab &&
                (index == startupViewIndex || index == 2 && startupViewIndex == 3 || index == 4 && startupViewIndex == 0));
        }
    }

    private void BuildStartup()
    {
        startupViewIndex = settings.StartupResultsView is >= 0 and <= 5 ? settings.StartupResultsView : 5;
        StartupView.RowDefinitions.Add(new() { Height = GridLength.Auto });
        StartupView.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        var header = new Grid { Padding = new Thickness(12, 8, 12, 8), ColumnSpacing = 12 };
        header.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var heading = new StackPanel { Spacing = 3 };
        startupTitle = StartupText("Startup Overview", "StartupTitle", 24);
        startupTitle.FontWeight = FontWeights.SemiBold;
        heading.Children.Add(startupTitle);
        header.Children.Add(heading);
        var headerActions = new Controls.WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 4,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(headerActions, 1);
        header.Children.Add(headerActions);
        startupRefreshButton = StartupButton("Refresh", "StartupRefresh", async (_, _) => await RefreshStartupAsync());
        StartupView.Children.Add(header);
        startupRecordingPanel = new StackPanel { Spacing = 8 };
        var captureBar = new Controls.WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 6 };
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
        startupRecordingOptions = StartupButton("Recording options", "StartupRecordingOptions");
        startupRecordingOptions.Flyout = new Flyout { Content = recordingOptions };
        captureBar.Children.Add(startupRecordingOptions);
        captureBar.Children.Add(startupRecordingText);
        startupRecordingPanel.Children.Add(captureBar);
        startupRunPicker = StartupCombo();
        startupRunPicker.Width = 280;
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
        headerActions.Children.Add(startupRunPicker);
        headerActions.Children.Add(startupRefreshButton);
        var views = new (string Name, FrameworkElement View)[]
        {
            ("Boot phases", BuildStartupTimeline()),
            ("Startup apps", BuildStartupApps()),
            ("History", BuildStartupHistory()),
            ("Compare", BuildStartupComparison()),
            ("Timeline", BuildSharedStartupTimeline()),
            ("Overview", BuildStartupOverview()),
        };
        foreach (var (_, view) in views)
        {
            Grid.SetRow(view, 1);
            StartupView.Children.Add(view);
            startupViews.Add(view);
        }
        var detailsMenu = new MenuFlyout();
        foreach (var index in new[] { 0, 4 })
        {
            var item = new MenuFlyoutItem { Text = views[index].Name };
            item.Click += (_, _) => { startupViewIndex = index; SelectStartupView(); };
            detailsMenu.Items.Add(item);
        }
        var measurements = new MenuFlyoutItem { Text = "Measurement details" };
        measurements.Click += async (_, _) => await ShowDefenderDetailsAsync("Startup measurements", StartupMeasurementDetails());
        detailsMenu.Items.Add(measurements);
        var advancedOptions = StartupButton("Options", "StartupAdvancedOptions");
        advancedOptions.Flyout = detailsMenu;
        headerActions.Children.Add(advancedOptions);
        StartupView.SizeChanged += (_, _) =>
        {
            startupRecordingText.MaxWidth = Math.Max(180, StartupView.ActualWidth - 36);
            startupRunPicker.Width = Math.Clamp(StartupView.ActualWidth * 0.26, 140, 280);
        };
        SelectStartupView();
    }

    private void SelectStartupView()
    {
        settings.StartupResultsView = startupViewIndex;
        UpdateStartupNavigation();
        startupTitle.Text = startupViewIndex switch
        {
            1 => "Startup apps", 2 or 3 => "History and compare", 0 or 4 => "Advanced startup analysis",
            _ => "Startup Overview"
        };
        for (var index = 0; index < startupViews.Count; index++)
            startupViews[index].Visibility = index == startupViewIndex ? Visibility.Visible : Visibility.Collapsed;
    }

    private FrameworkElement BuildStartupOverview()
    {
        var content = new Grid { ColumnSpacing = 10, RowSpacing = 10, Padding = new Thickness(12, 8, 12, 16),
            VerticalAlignment = VerticalAlignment.Top };
        Border Panel(UIElement child) => new()
        {
            Style = (Style)Application.Current.Resources["ActivityReadingsSurfaceStyle"], Child = child,
            VerticalAlignment = VerticalAlignment.Top, Padding = new Thickness(14)
        };
        var left = new StackPanel { Spacing = 12 };
        var center = new StackPanel { Spacing = 12 };
        var right = new StackPanel { Spacing = 10 };
        var leftPanel = Panel(left);
        var centerPanel = Panel(center);
        var rightPanel = Panel(right);
        content.Children.Add(leftPanel);
        content.Children.Add(centerPanel);
        content.Children.Add(rightPanel);
        void Arrange()
        {
            var wide = content.ActualWidth >= 850;
            if (content.ColumnDefinitions.Count == (wide ? 3 : 1)) return;
            content.ColumnDefinitions.Clear();
            content.RowDefinitions.Clear();
            if (wide)
            {
                content.ColumnDefinitions.Add(new() { Width = new GridLength(200) });
                content.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
                content.ColumnDefinitions.Add(new() { Width = new GridLength(300) });
                content.RowDefinitions.Add(new() { Height = GridLength.Auto });
                Grid.SetRow(leftPanel, 0); Grid.SetColumn(leftPanel, 0);
                Grid.SetRow(centerPanel, 0); Grid.SetColumn(centerPanel, 1);
                Grid.SetRow(rightPanel, 0); Grid.SetColumn(rightPanel, 2);
            }
            else
            {
                content.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
                for (var index = 0; index < 3; index++) content.RowDefinitions.Add(new() { Height = GridLength.Auto });
                Grid.SetRow(leftPanel, 0); Grid.SetColumn(leftPanel, 0);
                Grid.SetRow(centerPanel, 1); Grid.SetColumn(centerPanel, 0);
                Grid.SetRow(rightPanel, 2); Grid.SetColumn(rightPanel, 0);
            }
        }
        content.SizeChanged += (_, _) => Arrange();
        Arrange();
        void Heading(Panel host, string title, string? id = null)
        {
            var heading = StartupText(title, id, 14);
            heading.FontWeight = FontWeights.SemiBold;
            host.Children.Add(heading);
        }
        Heading(left, "Windows startup", "StartupOverviewTitle");
        startupOverviewTime = StartupText("Unavailable", "StartupOverviewTime", 26);
        startupOverviewTime.FontWeight = FontWeights.SemiBold;
        startupOverviewTime.Foreground = ThemePalette.Brush(StartupAccent);
        left.Children.Add(startupOverviewTime);
        left.Children.Add(new Border { Height = 1, Background = (Brush)Application.Current.Resources["GridLineBrush"], Margin = new Thickness(0, 4, 0, 4) });
        Heading(left, "Recent comparison");
        startupOverviewComparison = StartupText("", "StartupOverviewComparison", 12);
        left.Children.Add(startupOverviewComparison);
        left.Children.Add(new Border { Height = 1, Background = (Brush)Application.Current.Resources["GridLineBrush"], Margin = new Thickness(0, 4, 0, 4) });
        Heading(left, "Evidence available");
        startupOverviewCoverage = StartupCaption("", "StartupOverviewCoverage");
        left.Children.Add(startupOverviewCoverage);
        Heading(right, "What Windows flagged");
        startupOverviewFindings = StartupText("", "StartupOverviewFindings", 13);
        right.Children.Add(startupOverviewFindings);
        startupOverviewFlaggedList = new StackPanel { Spacing = 3 };
        right.Children.Add(startupOverviewFlaggedList);
        var findingsActions = new Controls.WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 6 };
        startupOverviewReportsAction = StartupButton("See Windows reports", "StartupOverviewWindowsReports", (_, _) =>
        {
            startupViewIndex = 0;
            startupWindowsToggle.IsChecked = true;
            SelectStartupView();
        });
        findingsActions.Children.Add(startupOverviewReportsAction);
        startupOverviewAppsAction = StartupButton("Inspect observed apps", "StartupOverviewObservedApps", (_, _) =>
        {
            ClearStartupAppFilters();
            startupViewIndex = 1;
            startupAppScope.SelectedIndex = 0;
            ApplyStartupApps();
            SelectStartupView();
        });
        findingsActions.Children.Add(startupOverviewAppsAction);
        right.Children.Add(findingsActions);
        var timelineHeading = new StackPanel { Spacing = 4 };
        Heading(timelineHeading, "Startup timeline");
        startupOverviewTimelineDescription = StartupCaption("", "StartupOverviewTimelineDescription");
        timelineHeading.Children.Add(startupOverviewTimelineDescription);
        center.Children.Add(timelineHeading);
        var timeline = new StackPanel { Spacing = 8 };
        startupOverviewTimelineBar = new Grid { Height = 18, ColumnSpacing = 1 };
        AutomationProperties.SetAutomationId(startupOverviewTimelineBar, "StartupOverviewTimeline");
        timeline.Children.Add(startupOverviewTimelineBar);
        startupOverviewTimelineAxis = new Grid();
        AutomationProperties.SetAutomationId(startupOverviewTimelineAxis, "StartupOverviewTimelineAxis");
        timeline.Children.Add(startupOverviewTimelineAxis);
        startupOverviewTimelineStages = new Controls.WrapPanel { HorizontalSpacing = 16, VerticalSpacing = 8 };
        timeline.Children.Add(startupOverviewTimelineStages);
        startupOverviewSignInWait = StartupCaption("", "StartupOverviewSignInWait");
        timeline.Children.Add(startupOverviewSignInWait);
        center.Children.Add(timeline);
        center.Children.Add(new Border { Height = 1, Background = (Brush)Application.Current.Resources["GridLineBrush"] });
        Heading(center, "Recorded activity");
        startupOverviewRecordingSummary = StartupText("", "StartupOverviewRecordingSummary", 13);
        center.Children.Add(startupOverviewRecordingSummary);
        startupOverviewProcessesDescription = StartupCaption("", "StartupOverviewProcessesDescription");
        center.Children.Add(startupOverviewProcessesDescription);
        startupOverviewProcesses = new StackPanel { Spacing = 4 };
        center.Children.Add(startupOverviewProcesses);
        startupOverviewProcessesAction = StartupButton("Explore recorded processes", "StartupOverviewProcesses", (_, _) =>
        {
            ClearStartupAppFilters();
            startupViewIndex = 1;
            startupAppScope.SelectedIndex = 1;
            ApplyStartupApps();
            SelectStartupView();
        });
        center.Children.Add(startupOverviewProcessesAction);
        var footer = new StackPanel { Spacing = 10 };
        footer.Children.Add(new Border { Height = 1, Background = (Brush)Application.Current.Resources["GridLineBrush"] });
        footer.Children.Add(startupRecordingPanel);
        center.Children.Add(footer);
        var scroll = new ScrollViewer { Content = content, HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalContentAlignment = HorizontalAlignment.Stretch };
        return scroll;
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
        var windowsScope = StartupCaption("Windows-reported · separate measurement");
        ToolTipService.SetToolTip(windowsScope, "Windows uses different boundaries. Do not add these to the recorded phases.");
        startupWindowsPanel.Children.Add(windowsScope);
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
            TableColumn.Of<StartupAppRow>("App / process", 210, row => row.Name, alignRight: false, maximumFitWidth: 260),
            TableColumn.Of<StartupAppRow>("What we know", 230, row => row.Observation, alignRight: false),
            TableColumn.Of<StartupAppRow>("Source", 150, row => row.Source, alignRight: false, maximumFitWidth: 160),
            TableColumn.Of<StartupAppRow>("CPU work", 100, row => StartupDuration(row.Cpu), row => row.Cpu,
                toolTip: "CPU time, not startup delay or app readiness."),
            TableColumn.Of<StartupAppRow>("First launch", 130, row => StartupOffset(row.Launch), row => row.Launch,
                toolTip: "First observed launch from trace start. Not app readiness."),
            TableColumn.Of<StartupAppRow>("Sampled RAM / process", 160, row => StartupBytes(row.Memory), row => row.Memory,
                toolTip: "Largest sampled private working set of one process, not app total or an exact peak."),
            TableColumn.Of<StartupAppRow>("Disk read", 110, row => StartupBytes(row.Read), row => row.Read),
            TableColumn.Of<StartupAppRow>("Disk write", 110, row => StartupBytes(row.Write), row => row.Write),
        }, row => ((StartupAppRow)row).Id, 0, false, maximumRows: 10000, singleSelection: true, rowHeight: 36, rowLines: true);
        startupApps.RowDetails = row => BuildStartupAppDetails((StartupAppRow)row);
        startupApps.RowToolTip = row => ((StartupAppRow)row).Detail;
        startupAppScope = StartupCombo();
        AutomationProperties.SetAutomationId(startupAppScope, "StartupAppScope");
        AutomationProperties.SetName(startupAppScope, "Startup evidence filter");
        startupAppScope.Header = "Show";
        foreach (var name in new[] { "Observed startup apps", "All recorded processes", "Windows-flagged items", "Configured at recording, not matched", "Currently configured apps" })
            startupAppScope.Items.Add(name);
        startupAppScope.SelectedIndex = 0;
        startupAppScope.SelectionChanged += (_, _) => { startupActivityFocus = null; startupActivityPage = 0; ApplyStartupApps(); };
        var overview = new StackPanel { Spacing = 8, Padding = new Thickness(12, 0, 12, 0) };
        var tabs = new Controls.WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 4 };
        var selectedTab = new ToggleButton { Content = "Selected startup", Style = (Style)Application.Current.Resources["FlatToggleStyle"] };
        var currentTab = new ToggleButton { Content = "Current configuration", Style = (Style)Application.Current.Resources["FlatToggleStyle"] };
        tabs.Children.Add(selectedTab);
        tabs.Children.Add(currentTab);
        var updatingTabs = false;
        void UpdateTabs()
        {
            updatingTabs = true;
            selectedTab.IsChecked = startupAppScope.SelectedIndex != 4;
            currentTab.IsChecked = startupAppScope.SelectedIndex == 4;
            updatingTabs = false;
        }
        selectedTab.Click += (_, _) =>
        {
            if (updatingTabs) return;
            startupAppScope.SelectedIndex = (int)StartupSummary.InitialAppScope(SelectedStartup?.Boot, SelectedStartup?.Capture);
            UpdateTabs();
        };
        currentTab.Click += (_, _) =>
        {
            if (updatingTabs) return;
            startupAppScope.SelectedIndex = 4;
            UpdateTabs();
        };
        startupAppScope.SelectionChanged += (_, _) => UpdateTabs();
        UpdateTabs();
        overview.Children.Add(tabs);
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
        foreach (var name in new[] { "Sampled CPU work", "Disk reads", "Disk writes", "Process launches", "Sampled private RAM" }) startupActivityMetric.Items.Add(name);
        startupActivityMetric.SelectedIndex = 3;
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
        startupAppsClearFocus = StartupButton("Clear app filter", "StartupAppsClearFocus", (_, _) =>
        {
            startupTimelineFocus = null;
            ApplyStartupApps();
            RenderSharedStartupTimeline();
        });
        startupAppsClearFocus.Visibility = Visibility.Collapsed;
        tools.Children.Add(startupAppsClearFocus);
        var activityToggle = StartupDisclosure("Activity chart", "StartupAppActivity", activityContent);
        tools.Children.Add(activityToggle);
        var table = StartupSearchView(startupApps, "StartupApps", "startup apps", ApplyStartupApps,
            out startupAppSearch, out startupAppSummary, tools);
        return DefenderOverviewTable(overview, table);
    }

    private FrameworkElement BuildStartupAppDetails(StartupAppRow item)
    {
        var content = new StackPanel { Spacing = 8, Padding = new Thickness(12) };
        var title = StartupText(item.Name, size: 15);
        title.FontWeight = FontWeights.SemiBold;
        content.Children.Add(title);
        content.Children.Add(StartupCaption(item.Observation + " · " + item.Source));
        var columns = new Grid { ColumnSpacing = 16, RowSpacing = 12 };
        StackPanel Section(string heading)
        {
            var group = new StackPanel { Spacing = 5 };
            var label = StartupText(heading, size: 12);
            label.FontWeight = FontWeights.SemiBold;
            group.Children.Add(label);
            columns.Children.Add(group);
            return group;
        }
        var observed = Section("What was observed");
        observed.Children.Add(StartupCaption($"Source: {item.Source}"));
        observed.Children.Add(StartupCaption($"First observed launch: {StartupOffset(item.Launch)} from trace start"));
        observed.Children.Add(StartupCaption($"CPU work: {StartupDuration(item.Cpu)}"));
        observed.Children.Add(StartupCaption($"Largest sampled private RAM per process: {StartupBytes(item.Memory)}"));
        observed.Children.Add(StartupCaption($"Disk read / write: {StartupBytes(item.Read)} / {StartupBytes(item.Write)}"));
        var evidence = Section("Evidence");
        evidence.Children.Add(StartupCaption(item.Observation));
        if (item.Process is { } recorded)
            evidence.Children.Add(StartupCaption($"PID {recorded.ProcessId} · {recorded.Attribution}"));
        if (item.Group is { } group)
        {
            evidence.Children.Add(StartupCaption($"{group.Processes.Length:N0} recorded process lifetimes"));
            var inspectProcesses = StartupButton("Show recorded processes", "StartupAppProcesses", (_, _) =>
            {
                startupAppSearch.Text = "";
                startupTimelineFocus = "entry:" + group.Id;
                startupAppScope.SelectedIndex = 1;
                ApplyStartupApps();
                RenderSharedStartupTimeline();
            });
            evidence.Children.Add(inspectProcesses);
        }
        var details = StartupButton("View evidence", "StartupAppEvidence",
            async (_, _) => await ShowDefenderDetailsAsync(item.Name, item.Detail +
                $"\n\nDisk requests: {item.DiskRequests?.ToString("N0") ?? "--"}\nLongest disk service: {StartupDiskService(item.LongestDiskService)}"));
        details.HorizontalAlignment = HorizontalAlignment.Left;
        evidence.Children.Add(details);
        ArrangeStartupDetailColumns(columns);
        content.Children.Add(columns);
        if (item.Group is { } recordedGroup)
        {
            var processNames = recordedGroup.Processes.OrderBy(process => process.LaunchSeconds).Take(5)
                .Select(process => $"{StartupProcessName(process)} (PID {process.ProcessId})");
            content.Children.Add(StartupCaption("Recorded processes: " + string.Join(", ", processNames) +
                (recordedGroup.Processes.Length > 5 ? $" and {recordedGroup.Processes.Length - 5:N0} more." : ".")));
        }
        if ((item.Process is not null || item.Group is not null) &&
            SelectedStartup?.Capture is { DurationSeconds: > 0 } capture &&
            double.IsFinite(capture.DurationSeconds.Value))
        {
            var duration = capture.DurationSeconds.Value;
            var alreadyRunning = item.Group?.Processes.Count(process => process.PresentAtTraceStart) ??
                (item.Process!.PresentAtTraceStart ? 1 : 0);
            if (alreadyRunning > 0)
                content.Children.Add(StartupCaption($"{alreadyRunning:N0} already running at trace start"));
            if (item.Launch is { } launch && double.IsFinite(launch) && launch >= 0 && launch <= duration)
            {
                var track = new Grid { Height = 8 };
                track.ColumnDefinitions.Add(new() { Width = new GridLength(launch, GridUnitType.Star) });
                track.ColumnDefinitions.Add(new() { Width = new GridLength(Math.Max(0.001, duration - launch), GridUnitType.Star) });
                var background = new Border { Background = ThemePalette.Brush(ThemePalette.WithAlpha(StartupAccent, 40)),
                    CornerRadius = new CornerRadius(4) };
                Grid.SetColumnSpan(background, 2);
                track.Children.Add(background);
                var marker = new Border { Width = 3, Background = ThemePalette.Brush(StartupAccent),
                    HorizontalAlignment = HorizontalAlignment.Left };
                Grid.SetColumn(marker, 1);
                track.Children.Add(marker);
                content.Children.Add(track);
                content.Children.Add(StartupCaption($"Trace start 0:00 · recording ends {StartupClock(duration)}"));
            }
            var charts = new Grid { ColumnSpacing = 12, RowSpacing = 8 };
            void Chart(string label, Color color, (long Timestamp, double? Value)[] values)
            {
                var group = new StackPanel { Spacing = 3 };
                group.Children.Add(StartupText(label));
                var available = values.Where(value => value.Timestamp >= 0 &&
                    value.Timestamp <= duration * 1000 && value.Value is >= 0 &&
                    double.IsFinite(value.Value.Value)).ToArray();
                if (available.Length == 0)
                    group.Children.Add(StartupCaption("Not recorded"));
                else if (available.Length == 1)
                    group.Children.Add(StartupCaption(
                        $"One sample: {Size((long)available[0].Value!.Value)} at +{available[0].Timestamp / 1000.0:0.0} s"));
                else
                {
                    var plot = new ResourceHistoryVisual(color, inspect: true)
                    {
                        Height = 60, InspectionLabel = label,
                        FormatTime = time => $"+{time / 1000.0:0.0}s",
                        FormatValue = value => Size((long)value)
                    };
                    group.Children.Add(plot);
                    plot.Update(values, (long)Math.Ceiling(duration * 1000),
                        Math.Max(1, available.Max(value => value.Value!.Value)), duration);
                    group.Children.Add(StartupCaption($"Maximum recorded: {Size((long)available.Max(value => value.Value!.Value))}"));
                }
                charts.Children.Add(group);
            }
            (long Timestamp, double? Value)[] Points(StartupActivityMetric metric)
            {
                if (item.Group is { } group)
                    return StartupActivityChart.Points(group, metric)
                        .Select(point => ((long)(point.Offset * 1000), point.Value)).ToArray();
                var process = item.Process!;
                if (metric == StartupActivityMetric.PrivateMemory)
                    return process.Memory.Where(sample => double.IsFinite(sample.OffsetSeconds) && sample.OffsetSeconds >= 0)
                        .Select(sample => ((long)(sample.OffsetSeconds * 1000), (double?)sample.PrivateWorkingSetBytes)).ToArray();
                return process.Activity.Where(sample => double.IsFinite(sample.OffsetSeconds) && sample.OffsetSeconds >= 0)
                    .Select(sample => ((long)(sample.OffsetSeconds * 1000),
                        (double?)(metric == StartupActivityMetric.Read ? sample.ReadBytes : sample.WriteBytes))).ToArray();
            }
            Chart(item.Group is null ? "Private RAM · sampled" : "Largest sampled RAM per process",
                ThemePalette.SeriesPurple2, Points(StartupActivityMetric.PrivateMemory));
            Chart("Disk reads · per 5 seconds", StartupAccent, Points(StartupActivityMetric.Read));
            Chart("Disk writes · per 5 seconds", ThemePalette.SeriesTeal1, Points(StartupActivityMetric.Write));
            ArrangeStartupDetailColumns(charts);
            content.Children.Add(charts);
            if (startupSelectedInterval is not null)
                content.Children.Add(StartupCaption("Charts: full recording · Values: selected interval"));
        }
        else
            content.Children.Add(StartupCaption(item.Process is not null || item.Group is not null
                ? "Charts are unavailable because the recording duration is missing."
                : "Launch, memory and disk activity were not recorded for this item."));
        return new Border { Child = content, BorderBrush = ThemePalette.Brush(StartupAccent),
            BorderThickness = new Thickness(2, 0, 0, 0), Margin = new Thickness(0, 0, 0, 8) };
    }

    private static void ArrangeStartupDetailColumns(Grid grid)
    {
        void Arrange()
        {
            var count = Math.Min(grid.Children.Count, grid.ActualWidth >= 720 ? 3 : grid.ActualWidth >= 440 ? 2 : 1);
            if (grid.ColumnDefinitions.Count == count) return;
            grid.ColumnDefinitions.Clear();
            grid.RowDefinitions.Clear();
            for (var index = 0; index < count; index++)
                grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            for (var index = 0; index < (grid.Children.Count + count - 1) / count; index++)
                grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            for (var index = 0; index < grid.Children.Count; index++)
            {
                Grid.SetColumn((FrameworkElement)grid.Children[index], index % count);
                Grid.SetRow((FrameworkElement)grid.Children[index], index / count);
            }
        }
        grid.SizeChanged += (_, _) => Arrange();
        Arrange();
    }

    private FrameworkElement BuildStartupHistory()
    {
        startupHistory = new DataTable("startup.history", new TableColumn[]
        {
            TableColumn.Of<StartupRun>("Started", 170, row => StartupDate(row.Boot?.BootStartUtc ?? row.Capture?.StartedUtc ?? row.Boot?.ReportedUtc),
                row => row.Boot?.BootStartUtc ?? row.Capture?.StartedUtc ?? row.Boot?.ReportedUtc, alignRight: false),
            TableColumn.Of<StartupRun>("Transition", 120, row => row.Boot?.BootKind ?? row.Capture?.BootKind ?? "Unknown", alignRight: false),
            TableColumn.Of<StartupRun>("Windows timings", 220,
                row => $"Main {StartupHeadlineDuration(row.Boot?.MainPathMilliseconds)} / Post {StartupHeadlineDuration(row.Boot?.PostBootMilliseconds)}",
                row => row.Boot?.BootMilliseconds,
                toolTip: "Windows-reported intervals; not power-button-to-ready time."),
            TableColumn.Of<StartupRun>("Coverage", ActivityReadings.WideWidth, row => StartupCoverageLabel(row.Capture), alignRight: false),
        }, row => ((StartupRun)row).Id, 0, true, maximumRows: 1000, singleSelection: true, rowHeight: 36, rowLines: true);
        startupHistory.RowTapped += row =>
        {
            startupSelectedRun = ((StartupRun)row).Id;
            SelectStartupRunItem();
            ApplyStartupSelection();
        };
        var table = StartupSearchView(startupHistory, "StartupHistory", "boot history", ApplyStartupHistory,
            out startupHistorySearch, out startupHistorySummary);
        startupBaseline = StartupCaption("Select a boot to compare matching transitions.", "StartupBaseline");
        var overview = new StackPanel { Spacing = 12, Padding = new Thickness(8) };
        var title = StartupText("Comparison inspector", size: 16);
        title.FontWeight = FontWeights.SemiBold;
        overview.Children.Add(title);
        startupHistoryReference = StartupCombo();
        startupHistoryReference.Header = "Compare with an earlier startup";
        startupHistoryReference.HorizontalAlignment = HorizontalAlignment.Stretch;
        startupHistoryReference.PlaceholderText = "No earlier comparable startup";
        AutomationProperties.SetAutomationId(startupHistoryReference, "StartupHistoryReference");
        startupHistoryReference.SelectionChanged += (_, _) =>
        {
            if (startupHistoryReferenceUpdating) return;
            startupHistoryReferenceId = (startupHistoryReference.SelectedItem as ComboBoxItem)?.Tag as string;
            RenderStartupHistoryComparison();
        };
        var values = new Grid { ColumnSpacing = 16, RowSpacing = 6 };
        values.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        values.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        var selectedValue = new StackPanel { Spacing = 2 };
        selectedValue.Children.Add(StartupCaption("Selected startup"));
        startupHistorySelected = StartupText("--", "StartupHistorySelected", 12);
        selectedValue.Children.Add(startupHistorySelected);
        values.Children.Add(selectedValue);
        var previousValue = new StackPanel { Spacing = 2 };
        previousValue.Children.Add(StartupCaption("Earlier startup"));
        startupHistoryPrevious = StartupText("--", "StartupHistoryPrevious", 12);
        previousValue.Children.Add(startupHistoryPrevious);
        Grid.SetColumn(previousValue, 1);
        values.Children.Add(previousValue);
        overview.Children.Add(values);
        overview.Children.Add(new Border { Height = 1, Background = (Brush)Application.Current.Resources["GridLineBrush"] });
        var comparisonTitle = StartupText("Windows-reported timings", size: 14);
        comparisonTitle.FontWeight = FontWeights.SemiBold;
        overview.Children.Add(comparisonTitle);
        var chart = new Grid { ColumnSpacing = 8, RowSpacing = 14 };
        chart.ColumnDefinitions.Add(new() { Width = new GridLength(110) });
        chart.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        chart.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        var metricNames = new[] { "Main boot", "Post-boot", "Sign-in wait" };
        for (var metric = 0; metric < metricNames.Length; metric++)
        {
            chart.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var label = StartupText(metricNames[metric]);
            Grid.SetRow(label, metric);
            chart.Children.Add(label);
            for (var side = 0; side < 2; side++)
            {
                var cell = new StackPanel { Spacing = 4 };
                var index = metric * 2 + side;
                startupHistoryBars[index] = new ProgressBar { Height = 8, Minimum = 0, Maximum = 1,
                    Foreground = ThemePalette.Brush(StartupAccent) };
                startupHistoryBarValues[index] = StartupCaption("--");
                cell.Children.Add(startupHistoryBars[index]);
                cell.Children.Add(startupHistoryBarValues[index]);
                Grid.SetRow(cell, metric);
                Grid.SetColumn(cell, side + 1);
                chart.Children.Add(cell);
            }
        }
        overview.Children.Add(chart);
        startupHistoryDifference = StartupCaption("", "StartupHistoryDifference");
        overview.Children.Add(startupHistoryDifference);
        overview.Children.Add(startupHistoryReference);
        var actions = new Controls.WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 4 };
        actions.Children.Add(StartupButton("Compare recorded app CPU work", "StartupCompareApps", (_, _) =>
        {
            startupViewIndex = 3;
            SelectStartupView();
        }));
        var details = StartupButton("Baseline details", "StartupHistoryBaselineDetails");
        details.Flyout = new Flyout { Content = startupBaseline };
        actions.Children.Add(details);
        overview.Children.Add(actions);
        var root = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        root.Children.Add(table);
        var inspector = new ScrollViewer { Content = overview, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollMode = ScrollMode.Disabled };
        root.Children.Add(new Border { Style = (Style)Application.Current.Resources["ActivityReadingsSurfaceStyle"],
            VerticalAlignment = VerticalAlignment.Stretch, Child = inspector });
        void Arrange()
        {
            var wide = root.ActualWidth >= 850;
            if (root.ColumnDefinitions.Count == (wide ? 2 : 1)) return;
            root.ColumnDefinitions.Clear();
            root.RowDefinitions.Clear();
            inspector.MaxHeight = wide ? double.PositiveInfinity : 260;
            if (wide)
            {
                root.ColumnDefinitions.Add(new() { Width = new GridLength(3, GridUnitType.Star) });
                root.ColumnDefinitions.Add(new() { Width = new GridLength(2, GridUnitType.Star) });
                root.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
                Grid.SetRow(table, 0); Grid.SetColumn(table, 0);
                Grid.SetRow((FrameworkElement)root.Children[1], 0); Grid.SetColumn((FrameworkElement)root.Children[1], 1);
            }
            else
            {
                root.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
                root.RowDefinitions.Add(new() { Height = GridLength.Auto });
                root.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
                Grid.SetRow((FrameworkElement)root.Children[1], 0); Grid.SetColumn((FrameworkElement)root.Children[1], 0);
                Grid.SetRow(table, 1); Grid.SetColumn(table, 0);
            }
        }
        root.SizeChanged += (_, _) => Arrange();
        Arrange();
        return root;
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
        overview.Children.Add(StartupButton("Back to history", "StartupComparisonBack", (_, _) =>
        {
            startupViewIndex = 2;
            SelectStartupView();
        }));
        var comparisonScope = StartupCaption("Most recent compatible recording · CPU work");
        ToolTipService.SetToolTip(comparisonScope, "CPU work is not startup delay. Select a row for disk costs and launch timing.");
        overview.Children.Add(comparisonScope);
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
            startupLifetimeText.Text = capture is null ? "No process recording." : "No matched startup processes.";
            return;
        }
        startupLifetimeText.Text = "Matched process lifetimes · first 12";
        ToolTipService.SetToolTip(startupLifetimeText, "Bar end is exit or recording end, not readiness.");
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
