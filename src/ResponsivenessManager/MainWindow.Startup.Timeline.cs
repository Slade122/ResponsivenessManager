using ResponsivenessManager.Services;
using System.Text;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using ResponsivenessManager.Controls;
using ResponsivenessManager.Core.Startup;
using ResponsivenessManager.ViewModels;
using Windows.UI;
using Rectangle = Microsoft.UI.Xaml.Shapes.Rectangle;

namespace ResponsivenessManager;

public sealed partial class MainWindow
{
    private Canvas startupSharedCanvas = null!;
    private StackPanel startupSharedLabels = null!;
    private StackPanel startupAdvancedPhaseList = null!;
    private StackPanel startupAdvancedDiagramRows = null!;
    private TextBlock startupAdvancedDetail = null!, startupAdvancedDiagramSummary = null!;
    private ComboBox startupAdvancedSource = null!;
    private FrameworkElement startupAdvancedActivity = null!, startupAdvancedDiagram = null!;
    private Button startupAdvancedOpenPhase = null!;
    private StartupBootPhase? startupAdvancedSelectedPhase;
    private bool startupAdvancedSourceUpdating;
    private bool startupAdvancedCompact;
    private string? startupAdvancedSourceRunId;
    private TextBlock startupSharedSummary = null!;
    private TextBlock startupSharedCoverage = null!, startupSharedLegend = null!, startupSharedTableTitle = null!;
    private Border startupIntervalHost = null!;
    private Button startupTimelinePrevious = null!, startupTimelineNext = null!, startupTimelineAllGroups = null!, startupTimelineSignIn = null!;
    private int startupIntervalMetric = -1;
    private ComboBox startupSharedMetric = null!;
    private NumberBox startupRangeStart = null!, startupRangeEnd = null!;
    private DataTable startupIntervalProcesses = null!;
    private StartupTimeRange? startupSelectedInterval, startupTimelineDomain;
    private string? startupTimelineFocus;
    private string? startupFocusedPhaseKey;
    private StartupPhaseStep? startupInspectedPhaseStep;
    private StackPanel startupTimelineOverview = null!, startupPhaseFocusOverview = null!;
    private FrameworkElement startupTimelineProcessView = null!;
    private RowDefinition startupTimelineProcessRow = null!;
    private ScrollViewer startupTimelineChart = null!;
    private ComboBox startupPhasePicker = null!;
    private StartupBootPhase[]? startupPhasePickerPhases;
    private Button startupPhaseSearchButton = null!, startupClearInspectedStep = null!;
    private ToggleButton startupExplorerLane = null!, startupShellWork = null!;
    private TextBlock startupPhaseFocusSummary = null!;
    private bool startupPhaseControlsUpdating;
    private int startupTimelinePage;
    private bool startupRangeUpdating;
    private double? startupDragStart;
    private Border? startupDragBand;
    private sealed record StartupIntervalRow(StartupProcessObservation Process, StartupIntervalCosts Costs);
    private sealed partial class StartupTimelineCanvas : Canvas
    {
        protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);
    }

    private FrameworkElement BuildSharedStartupTimeline()
    {
        var overview = new StackPanel { Spacing = 8, Padding = new Thickness(12, 8, 12, 4) };
        startupTimelineOverview = overview;
        var controls = new Controls.WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 4 };
        controls.Children.Add(StartupButton("Boot phases and Windows reports", "StartupAdvancedPhases", (_, _) =>
        {
            startupViewIndex = 0;
            SelectStartupView();
        }));
        controls.Children.Add(StartupButton("Measurement details", "StartupAdvancedMeasurements",
            async (_, _) => await ShowDefenderDetailsAsync("Startup measurements", StartupMeasurementDetails())));
        startupSharedMetric = StartupCombo();
        foreach (var name in new[] { "CPU work", "Disk reads", "Disk writes", "Private commit", "Private RAM",
            "Waiting for CPU", "Blocked thread time", "Hard-fault reads" })
            startupSharedMetric.Items.Add(name);
        startupSharedMetric.SelectedIndex = 0;
        AutomationProperties.SetAutomationId(startupSharedMetric, "StartupSharedMetric");
        AutomationProperties.SetName(startupSharedMetric, "Application timeline metric");
        controls.Children.Add(startupSharedMetric);
        var rangeControls = new Controls.WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 4 };
        startupRangeStart = new NumberBox { Header = "From (seconds)", Minimum = 0, SmallChange = 5, Width = 120,
            FontSize = ResponsivenessManager.Services.Ui.FontSize(12),
            NumberFormatter = new Windows.Globalization.NumberFormatting.DecimalFormatter { FractionDigits = 1,
                NumberRounder = new Windows.Globalization.NumberFormatting.IncrementNumberRounder { Increment = 0.1 } } };
        startupRangeEnd = new NumberBox { Header = "To (seconds)", Minimum = 0, SmallChange = 5, Width = 120,
            FontSize = ResponsivenessManager.Services.Ui.FontSize(12),
            NumberFormatter = new Windows.Globalization.NumberFormatting.DecimalFormatter { FractionDigits = 1,
                NumberRounder = new Windows.Globalization.NumberFormatting.IncrementNumberRounder { Increment = 0.1 } } };
        AutomationProperties.SetAutomationId(startupRangeStart, "StartupRangeStart");
        AutomationProperties.SetAutomationId(startupRangeEnd, "StartupRangeEnd");
        rangeControls.Children.Add(startupRangeStart);
        rangeControls.Children.Add(startupRangeEnd);
        controls.Children.Add(StartupButton("Zoom to selection", "StartupTimelineZoom", (_, _) =>
        {
            if (startupSelectedInterval is { DurationSeconds: >= 5 } range) startupTimelineDomain = range;
            RenderSharedStartupTimeline();
        }));
        controls.Children.Add(StartupButton("Full recording", "StartupTimelineReset", (_, _) =>
        {
            startupTimelineDomain = startupSelectedInterval = null;
            startupTimelineFocus = null;
            startupTimelinePage = 0;
            ApplyStartupApps();
            RenderSharedStartupTimeline();
        }));
        startupTimelineSignIn = StartupButton("Around sign-in", "StartupTimelineSignIn", (_, _) =>
        {
            if (SelectedStartup?.Capture is not { LogonOffsetSeconds: { } logon } capture) return;
            var start = Math.Max(0, Math.Floor((logon - 10) / 5) * 5);
            startupTimelineDomain = StartupTimeline.Range(capture, start, start + 120);
            SetStartupInterval(startupTimelineDomain);
        });
        controls.Children.Add(startupTimelineSignIn);
        var rangeButton = StartupButton("Set time range", "StartupTimelineRange");
        rangeButton.Flyout = new Flyout { Content = rangeControls };
        controls.Children.Add(rangeButton);
        overview.Children.Add(controls);
        startupSharedSummary = StartupText("", "StartupSharedSummary", 12);
        startupSharedSummary.VerticalAlignment = VerticalAlignment.Center;
        startupSharedCoverage = StartupCaption("", "StartupSharedCoverage");
        var appControls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        startupTimelineAllGroups = StartupButton("Clear app filter", "StartupTimelineAllGroups", (_, _) =>
        {
            startupTimelineFocus = null;
            ApplyStartupApps();
            RenderSharedStartupTimeline();
        });
        appControls.Children.Add(startupTimelineAllGroups);
        startupTimelinePrevious = StartupButton("Previous apps", "StartupTimelinePrevious", (_, _) =>
        {
            startupTimelinePage = Math.Max(0, startupTimelinePage - 1);
            RenderSharedStartupTimeline();
        });
        appControls.Children.Add(startupTimelinePrevious);
        startupTimelineNext = StartupButton("Next apps", "StartupTimelineNext", (_, _) =>
        {
            startupTimelinePage++;
            RenderSharedStartupTimeline();
        });
        appControls.Children.Add(startupTimelineNext);
        var selectionBar = new Grid { ColumnSpacing = 8 };
        selectionBar.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        selectionBar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        selectionBar.Children.Add(startupSharedSummary);
        Grid.SetColumn(appControls, 1);
        selectionBar.Children.Add(appControls);
        overview.Children.Add(selectionBar);
        overview.Children.Add(startupSharedCoverage);
        startupSharedLegend = StartupCaption("");
        overview.Children.Add(startupSharedLegend);
        var lanes = new Grid { ColumnSpacing = 8 };
        lanes.ColumnDefinitions.Add(new() { Width = new GridLength(210) });
        lanes.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        startupSharedLabels = new StackPanel();
        lanes.Children.Add(startupSharedLabels);
        startupSharedCanvas = new StartupTimelineCanvas { Background = ThemePalette.Brush(Microsoft.UI.Colors.Transparent),
            MinHeight = 120, VerticalAlignment = VerticalAlignment.Top };
        AutomationProperties.SetAutomationId(startupSharedCanvas, "StartupSharedTimeline");
        AutomationProperties.SetName(startupSharedCanvas, "Shared startup timeline. Drag to select an interval, or use the From and To controls.");
        ToolTipService.SetToolTip(startupSharedCanvas,
            "Drag across time to select. Click an app to filter. Thin line: process lifetime. Brighter blocks: more activity.");
        Grid.SetColumn(startupSharedCanvas, 1);
        lanes.Children.Add(startupSharedCanvas);
        startupSharedCanvas.SizeChanged += (_, args) =>
        {
            if (Math.Abs(args.NewSize.Width - args.PreviousSize.Width) > 0.5) RenderSharedStartupTimeline();
        };
        startupSharedMetric.SelectionChanged += (_, _) => RenderSharedStartupTimeline();
        startupRangeStart.ValueChanged += (_, _) => ApplyStartupRangeInputs();
        startupRangeEnd.ValueChanged += (_, _) => ApplyStartupRangeInputs();
        startupSharedCanvas.PointerPressed += (_, args) =>
        {
            if (startupFocusedPhaseKey is not null || SelectedStartup?.Capture is null) return;
            startupDragStart = Math.Clamp(args.GetCurrentPoint(startupSharedCanvas).Position.X, 0, startupSharedCanvas.ActualWidth);
            startupSharedCanvas.CapturePointer(args.Pointer);
            startupDragBand = new Border
            {
                Height = startupSharedCanvas.Height, Background = ThemePalette.Brush(ThemePalette.WithAlpha(ThemePalette.SeriesCyan4, 45)),
                BorderBrush = ThemePalette.Brush(StartupAccent), BorderThickness = new Thickness(1), IsHitTestVisible = false
            };
            startupSharedCanvas.Children.Add(startupDragBand);
        };
        startupSharedCanvas.PointerMoved += (_, args) =>
        {
            if (startupDragStart is not { } start || startupDragBand is null) return;
            var end = Math.Clamp(args.GetCurrentPoint(startupSharedCanvas).Position.X, 0, startupSharedCanvas.ActualWidth);
            Canvas.SetLeft(startupDragBand, Math.Min(start, end));
            startupDragBand.Width = Math.Abs(end - start);
        };
        startupSharedCanvas.PointerReleased += (_, args) =>
        {
            if (startupDragStart is not { } start || SelectedStartup?.Capture is not { } capture) return;
            var end = Math.Clamp(args.GetCurrentPoint(startupSharedCanvas).Position.X, 0, startupSharedCanvas.ActualWidth);
            var domain = startupTimelineDomain ?? StartupTimeline.Range(capture, 0, capture.DurationSeconds ?? 0);
            var width = Math.Max(1, startupSharedCanvas.ActualWidth);
            var from = Math.Floor((domain.StartSeconds + Math.Min(start, end) / width * domain.DurationSeconds) / 5) * 5;
            var to = Math.Ceiling((domain.StartSeconds + Math.Max(start, end) / width * domain.DurationSeconds) / 5) * 5;
            startupDragStart = null;
            startupSharedCanvas.ReleasePointerCapture(args.Pointer);
            startupDragBand = null;
            SetStartupInterval(StartupTimeline.Range(capture, from, Math.Max(from + 5, to)));
        };
        startupSharedCanvas.PointerCaptureLost += (_, _) =>
        {
            startupDragStart = null;
            if (startupDragBand is not null) startupSharedCanvas.Children.Remove(startupDragBand);
            startupDragBand = null;
        };
        startupIntervalHost = new Border();
        UpdateStartupIntervalColumns();
        var root = new Grid();
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        root.RowDefinitions.Add(new() { Height = new GridLength(3, GridUnitType.Star), MinHeight = 180 });
        startupTimelineProcessRow = new RowDefinition { Height = new GridLength(2, GridUnitType.Star), MinHeight = 120 };
        root.RowDefinitions.Add(startupTimelineProcessRow);
        var header = new Grid();
        header.Children.Add(overview);
        header.Children.Add(BuildStartupPhaseFocusOverview());
        root.Children.Add(header);
        var chart = new ScrollViewer { Content = lanes, Padding = new Thickness(12, 0, 12, 4), VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalContentAlignment = HorizontalAlignment.Stretch };
        startupTimelineChart = chart;
        Grid.SetRow(chart, 1);
        root.Children.Add(chart);
        var processView = new Grid { RowSpacing = 4 };
        startupTimelineProcessView = processView;
        processView.RowDefinitions.Add(new() { Height = GridLength.Auto });
        processView.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        startupSharedTableTitle = StartupText("Processes in selected time", "StartupIntervalTitle", 13);
        startupSharedTableTitle.FontWeight = FontWeights.SemiBold;
        ToolTipService.SetToolTip(startupSharedTableTitle, "Select a process row for detailed measurements and evidence.");
        startupSharedTableTitle.Margin = new Thickness(12, 8, 12, 0);
        processView.Children.Add(startupSharedTableTitle);
        Grid.SetRow(startupIntervalHost, 1);
        processView.Children.Add(startupIntervalHost);
        Grid.SetRow(processView, 2);
        root.Children.Add(processView);
        var explorer = new Grid { ColumnSpacing = 8, Padding = new Thickness(12, 8, 12, 12) };
        var phaseList = new StackPanel { Spacing = 4, Padding = new Thickness(8) };
        var phaseTitle = StartupText("Boot analysis", size: 14);
        phaseTitle.FontWeight = FontWeights.SemiBold;
        phaseList.Children.Add(phaseTitle);
        startupAdvancedPhaseList = new StackPanel { Spacing = 3 };
        phaseList.Children.Add(startupAdvancedPhaseList);
        var phasePanel = new ScrollViewer { Content = phaseList, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollMode = ScrollMode.Disabled };
        var detailPanel = new StackPanel { Spacing = 6, Padding = new Thickness(8) };
        var detailTitle = StartupText("Evidence details", size: 14);
        detailTitle.FontWeight = FontWeights.SemiBold;
        detailPanel.Children.Add(detailTitle);
        startupAdvancedDetail = StartupText("Select a recorded phase to inspect its evidence.");
        detailPanel.Children.Add(startupAdvancedDetail);
        startupAdvancedOpenPhase = StartupButton("Explore recorded phase", "StartupAdvancedOpenPhase", (_, _) =>
        {
            if (startupAdvancedSelectedPhase is { } phase) FocusStartupPhase(phase);
        });
        startupAdvancedOpenPhase.Visibility = Visibility.Collapsed;
        detailPanel.Children.Add(startupAdvancedOpenPhase);
        var detailScroll = new ScrollViewer { Content = detailPanel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollMode = ScrollMode.Disabled };
        var center = new Grid();
        center.RowDefinitions.Add(new() { Height = GridLength.Auto });
        center.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        var diagramToolbar = new Controls.WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 4, Margin = new Thickness(8) };
        var diagramButton = StartupButton("Phase diagram", "StartupAdvancedDiagram");
        var activityButton = StartupButton("Activity timeline", "StartupAdvancedActivity");
        diagramToolbar.Children.Add(diagramButton);
        diagramToolbar.Children.Add(activityButton);
        startupAdvancedSource = StartupCombo();
        startupAdvancedSource.Items.Add("Recorded phases");
        startupAdvancedSource.Items.Add("Windows-reported intervals");
        AutomationProperties.SetName(startupAdvancedSource, "Phase diagram source");
        diagramToolbar.Children.Add(startupAdvancedSource);
        center.Children.Add(diagramToolbar);
        var diagramContent = new StackPanel { Spacing = 8, Padding = new Thickness(8) };
        var diagramTitle = StartupText("Boot analysis · phase diagram", size: 14);
        diagramTitle.FontWeight = FontWeights.SemiBold;
        diagramContent.Children.Add(diagramTitle);
        startupAdvancedDiagramSummary = StartupCaption("");
        diagramContent.Children.Add(startupAdvancedDiagramSummary);
        startupAdvancedDiagramRows = new StackPanel { Spacing = 4 };
        diagramContent.Children.Add(startupAdvancedDiagramRows);
        var diagram = new ScrollViewer { Content = diagramContent, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalContentAlignment = HorizontalAlignment.Stretch };
        startupAdvancedDiagram = diagram;
        startupAdvancedActivity = root;
        Grid.SetRow(diagram, 1);
        center.Children.Add(diagram);
        Grid.SetRow(root, 1);
        root.Visibility = Visibility.Collapsed;
        center.Children.Add(root);
        void ShowActivity(bool activity)
        {
            diagram.Visibility = activity ? Visibility.Collapsed : Visibility.Visible;
            root.Visibility = activity ? Visibility.Visible : Visibility.Collapsed;
            startupAdvancedSource.Visibility = activity ? Visibility.Collapsed : Visibility.Visible;
        }
        diagramButton.Click += (_, _) => ShowActivity(false);
        activityButton.Click += (_, _) => ShowActivity(true);
        startupAdvancedSource.SelectionChanged += (_, _) =>
        {
            if (!startupAdvancedSourceUpdating) RenderStartupAdvancedDiagram();
        };
        Border Surface(UIElement child) => new() { Child = child, BorderThickness = new Thickness(1),
            BorderBrush = (Brush)Application.Current.Resources["GridLineBrush"],
            Background = (Brush)Application.Current.Resources["PanelBrush"], CornerRadius = new CornerRadius(5) };
        var phaseSurface = Surface(phasePanel);
        var centerSurface = Surface(center);
        var detailSurface = Surface(detailScroll);
        explorer.Children.Add(phaseSurface);
        explorer.Children.Add(centerSurface);
        explorer.Children.Add(detailSurface);
        void Arrange()
        {
            var wide = explorer.ActualWidth >= 1050;
            startupAdvancedCompact = !wide;
            if (explorer.ColumnDefinitions.Count == (wide ? 3 : 1)) return;
            explorer.ColumnDefinitions.Clear();
            if (wide)
            {
                explorer.ColumnDefinitions.Add(new() { Width = new GridLength(210) });
                explorer.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
                explorer.ColumnDefinitions.Add(new() { Width = new GridLength(260) });
                Grid.SetColumn(phaseSurface, 0); Grid.SetColumn(centerSurface, 1); Grid.SetColumn(detailSurface, 2);
            }
            else
            {
                explorer.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
                Grid.SetColumn(centerSurface, 0);
            }
            phaseSurface.Visibility = detailSurface.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
        }
        explorer.SizeChanged += (_, _) => Arrange();
        Arrange();
        return explorer;
    }

    private void RenderStartupAdvanced(StartupBootRecord? boot, StartupCaptureResult? capture)
    {
        startupAdvancedPhaseList.Children.Clear();
        if (startupAdvancedSourceRunId != SelectedStartup?.Id)
        {
            startupAdvancedSourceRunId = SelectedStartup?.Id;
            startupAdvancedSourceUpdating = true;
            startupAdvancedSource.SelectedIndex = capture?.BootPhases.Length > 0 ? 0 : 1;
            startupAdvancedSourceUpdating = false;
        }
        if (capture?.BootPhases.Length > 0)
        {
            startupAdvancedPhaseList.Children.Add(StartupCaption("Recorded phases · trace time"));
            foreach (var phase in capture.BootPhases)
            {
                var button = StartupButton($"{phase.Name} · {StartupPhaseLength(phase)}", "StartupAdvancedPhase",
                    (_, _) => SelectAdvancedPhase(phase));
                button.HorizontalAlignment = HorizontalAlignment.Stretch;
                ToolTipService.SetToolTip(button, StartupPhaseSummary(phase));
                startupAdvancedPhaseList.Children.Add(button);
            }
        }
        else
            startupAdvancedPhaseList.Children.Add(StartupCaption("No recorded phases. Windows reports are available under Boot phases."));
        if (boot?.Diagnostics.Length > 0)
        {
            startupAdvancedPhaseList.Children.Add(StartupCaption($"Windows-reported items · {boot.Diagnostics.Length:N0}"));
            foreach (var diagnostic in boot.Diagnostics.Take(20))
            {
                var button = StartupButton(diagnostic.FriendlyName, "StartupAdvancedDiagnostic", (_, _) =>
                {
                    startupAdvancedSelectedPhase = null;
                    startupAdvancedOpenPhase.Visibility = Visibility.Collapsed;
                    startupAdvancedDetail.Text = StartupDiagnosticDetails(diagnostic);
                    if (startupAdvancedCompact) _ = ShowDefenderDetailsAsync(diagnostic.FriendlyName, startupAdvancedDetail.Text);
                });
                button.HorizontalAlignment = HorizontalAlignment.Stretch;
                startupAdvancedPhaseList.Children.Add(button);
            }
        }
        else startupAdvancedPhaseList.Children.Add(StartupCaption(boot is null
            ? "Windows startup report unavailable."
            : "No Windows-flagged items in the available report."));
        startupAdvancedSelectedPhase = null;
        startupAdvancedOpenPhase.Visibility = Visibility.Collapsed;
        startupAdvancedDetail.Text = "Select a phase or event.";
        RenderStartupAdvancedDiagram();
    }

    private void SelectAdvancedPhase(StartupBootPhase phase)
    {
        startupAdvancedSelectedPhase = phase;
        startupAdvancedOpenPhase.Visibility = Visibility.Visible;
        startupAdvancedDetail.Text = StartupPhaseDetail(phase);
        if (startupAdvancedCompact) FocusStartupPhase(phase);
    }

    private void RenderStartupAdvancedDiagram()
    {
        if (startupAdvancedDiagramRows is null) return;
        startupAdvancedDiagramRows.Children.Clear();
        var run = SelectedStartup;
        var recorded = startupAdvancedSource.SelectedIndex == 0;
        var capture = run?.Capture;
        var boot = run?.Boot;
        var phases = recorded ? capture?.BootPhases ?? [] : [];
        var windows = recorded ? [] : boot?.Timeline ?? [];
        var duration = recorded ? capture?.DurationSeconds : boot?.BootMilliseconds / 1000;
        startupAdvancedDiagramSummary.Text = recorded ? "Recorded trace time" : "Windows event 100";
        ToolTipService.SetToolTip(startupAdvancedDiagramSummary, recorded
            ? "Gaps are unmeasured; the phase end may be estimated or open."
            : "Intervals can overlap and do not include firmware or app readiness.");
        if (duration is not > 0 || !double.IsFinite(duration.Value) || phases.Length + windows.Length == 0)
        {
            startupAdvancedDiagramRows.Children.Add(StartupCaption(recorded
                ? "No recorded phase diagram for this startup."
                : "This Windows report does not include usable phase offsets."));
            return;
        }
        var axis = new Grid { ColumnSpacing = 8 };
        axis.ColumnDefinitions.Add(new() { Width = new GridLength(170) });
        axis.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        axis.ColumnDefinitions.Add(new() { Width = new GridLength(65) });
        var ticks = new Grid();
        for (var index = 0; index < 4; index++)
            ticks.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        for (var index = 0; index < 5; index++)
        {
            var tick = StartupCaption($"{duration.Value * index / 4:0.#} s");
            tick.HorizontalAlignment = index == 4 ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            Grid.SetColumn(tick, Math.Min(index, 3));
            ticks.Children.Add(tick);
        }
        Grid.SetColumn(ticks, 1);
        axis.Children.Add(ticks);
        startupAdvancedDiagramRows.Children.Add(axis);
        void Lane(string name, double start, double end, string shownDuration, Color color, string detail, Action selected)
        {
            if (!double.IsFinite(start) || !double.IsFinite(end) || end <= start) return;
            var first = Math.Clamp(start / duration.Value, 0, 1);
            var last = Math.Clamp(end / duration.Value, first, 1);
            if (last <= first) return;
            var row = new Grid { ColumnSpacing = 8, MinHeight = 28 };
            row.ColumnDefinitions.Add(new() { Width = new GridLength(170) });
            row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new() { Width = new GridLength(65) });
            var label = StartupText(name, size: 11);
            label.TextWrapping = TextWrapping.NoWrap;
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            label.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(label);
            var lane = new Grid { Height = 14, VerticalAlignment = VerticalAlignment.Center };
            lane.ColumnDefinitions.Add(new() { Width = new GridLength(first, GridUnitType.Star) });
            lane.ColumnDefinitions.Add(new() { Width = new GridLength(Math.Max(0.0001, last - first), GridUnitType.Star) });
            lane.ColumnDefinitions.Add(new() { Width = new GridLength(1 - last, GridUnitType.Star) });
            var bar = new Border { Background = ThemePalette.Brush(color), CornerRadius = new CornerRadius(2) };
            Grid.SetColumn(bar, 1);
            lane.Children.Add(bar);
            Grid.SetColumn(lane, 1);
            row.Children.Add(lane);
            var value = StartupCaption(shownDuration);
            Grid.SetColumn(value, 2);
            row.Children.Add(value);
            var button = new Button { Content = row, Style = (Style)Application.Current.Resources["TabButtonStyle"],
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            ToolTipService.SetToolTip(button, detail);
            button.Click += (_, _) => selected();
            startupAdvancedDiagramRows.Children.Add(button);
        }
        foreach (var phase in phases)
            Lane(phase.Name, phase.StartSeconds, phase.EndSeconds, StartupPhaseLength(phase), StartupPhaseColor(phase.Key),
                StartupPhaseSummary(phase), () => SelectAdvancedPhase(phase));
        foreach (var segment in windows)
            Lane(segment.Name, segment.StartMilliseconds / 1000, (segment.StartMilliseconds + segment.DurationMilliseconds) / 1000,
                StartupDuration(segment.DurationMilliseconds), StartupAccent,
                $"{segment.Name}: Windows-reported duration {StartupDuration(segment.DurationMilliseconds)}.",
                () =>
                {
                    startupAdvancedSelectedPhase = null;
                    startupAdvancedOpenPhase.Visibility = Visibility.Collapsed;
                    startupAdvancedDetail.Text = $"{segment.Name}\nWindows event 100\nStart {StartupDuration(segment.StartMilliseconds)}\n" +
                        $"Duration {StartupDuration(segment.DurationMilliseconds)}\n\nIntervals may overlap; this is not app readiness.";
                    if (startupAdvancedCompact) _ = ShowDefenderDetailsAsync(segment.Name, startupAdvancedDetail.Text);
                });
    }

    private FrameworkElement BuildStartupPhaseFocusOverview()
    {
        var overview = new StackPanel { Spacing = 4, Padding = new Thickness(12, 8, 12, 4), Visibility = Visibility.Collapsed };
        startupPhaseFocusOverview = overview;
        var toolbar = new Controls.WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 4 };
        toolbar.Children.Add(StartupButton("Back to boot phases", "StartupPhaseBack", (_, _) =>
        {
            var key = startupFocusedPhaseKey;
            ClearStartupPhaseFocus();
            startupViewIndex = 0;
            SelectStartupView();
            var phase = startupPhaseList.Children.OfType<Button>().FirstOrDefault(button =>
                AutomationProperties.GetAutomationId(button) == "StartupPhase_" + key);
            phase?.Focus(FocusState.Programmatic);
        }));
        startupPhasePicker = StartupCombo();
        AutomationProperties.SetAutomationId(startupPhasePicker, "StartupPhasePicker");
        AutomationProperties.SetName(startupPhasePicker, "Focused boot phase");
        startupPhasePicker.SelectionChanged += (_, _) =>
        {
            if (!startupPhaseControlsUpdating && startupPhasePicker.SelectedItem is ComboBoxItem { Tag: StartupBootPhase phase })
                FocusStartupPhase(phase);
        };
        toolbar.Children.Add(startupPhasePicker);
        startupPhaseSearchButton = StartupButton("Search phase steps", "StartupPhaseSearch", async (_, _) =>
        {
            if (startupPhasePicker.SelectedItem is ComboBoxItem { Tag: StartupBootPhase phase })
                await ShowStartupPhaseStepsAsync(phase);
        });
        toolbar.Children.Add(startupPhaseSearchButton);
        startupClearInspectedStep = StartupButton("Clear highlighted step", "StartupPhaseClearStep", (_, _) =>
        {
            startupInspectedPhaseStep = null;
            RenderSharedStartupTimeline();
            startupPhaseSearchButton.Focus(FocusState.Programmatic);
        });
        toolbar.Children.Add(startupClearInspectedStep);
        toolbar.Children.Add(StartupButton("Phase measurements", "StartupPhaseMeasurements", async (_, _) =>
        {
            if (startupPhasePicker.SelectedItem is ComboBoxItem { Tag: StartupBootPhase phase })
                await ShowDefenderDetailsAsync(phase.Name, StartupPhaseDetail(phase));
        }));
        toolbar.Children.Add(StartupButton("Exit phase zoom", "StartupPhaseFullRecording", (_, _) =>
        {
            ClearStartupPhaseFocus();
            startupSharedMetric.Focus(FocusState.Programmatic);
        }));
        overview.Children.Add(toolbar);
        startupPhaseFocusSummary = StartupCaption("", "StartupPhaseFocusSummary");
        overview.Children.Add(startupPhaseFocusSummary);
        var disclosures = new Controls.WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 4 };
        ToggleButton Disclosure(string id)
        {
            var toggle = new ToggleButton { Style = (Style)Application.Current.Resources["FlatToggleStyle"], MinHeight = 32 };
            AutomationProperties.SetAutomationId(toggle, id);
            toggle.Checked += (_, _) => { if (!startupPhaseControlsUpdating) RenderSharedStartupTimeline(); };
            toggle.Unchecked += (_, _) => { if (!startupPhaseControlsUpdating) RenderSharedStartupTimeline(); };
            disclosures.Children.Add(toggle);
            return toggle;
        }
        startupExplorerLane = Disclosure("StartupExplorerLane");
        startupShellWork = Disclosure("StartupExplorerShellWork");
        overview.Children.Add(disclosures);
        return overview;
    }

    private void FocusStartupPhase(StartupBootPhase phase)
    {
        if (startupFocusedPhaseKey != phase.Key)
        {
            startupPhaseControlsUpdating = true;
            startupExplorerLane.IsChecked = startupShellWork.IsChecked = false;
            startupPhaseControlsUpdating = false;
            startupInspectedPhaseStep = null;
        }
        startupFocusedPhaseKey = phase.Key;
        startupAdvancedDetail.Text = StartupPhaseDetail(phase);
        startupAdvancedDiagram.Visibility = Visibility.Collapsed;
        startupAdvancedActivity.Visibility = Visibility.Visible;
        startupAdvancedSource.Visibility = Visibility.Collapsed;
        startupViewIndex = 4;
        SelectStartupView();
        RenderSharedStartupTimeline();
        startupTimelineChart.ChangeView(null, 0, null, true);
        startupPhasePicker.Focus(FocusState.Programmatic);
    }

    private void ClearStartupPhaseFocus()
    {
        startupFocusedPhaseKey = null;
        startupAdvancedDetail.Text = "Select a phase or event.";
        startupInspectedPhaseStep = null;
        RenderSharedStartupTimeline();
        startupTimelineChart.ChangeView(null, 0, null, true);
    }

    private async Task ShowStartupPhaseStepsAsync(StartupBootPhase phase, string initialQuery = "")
    {
        var dialog = NewDialog($"{phase.Name}: recorded steps");
        dialog.CloseButtonText = "Close";
        dialog.PrimaryButtonText = "Show on timeline";
        dialog.IsPrimaryButtonEnabled = false;
        var layout = new StackPanel { Spacing = 6 };
        var search = new TextBox { PlaceholderText = "Search name, source, or PID", Text = initialQuery };
        AutomationProperties.SetName(search, "Search phase steps by name, source, or PID");
        AutomationProperties.SetAutomationId(search, "StartupPhaseStepSearch");
        var count = StartupCaption("");
        var details = StartupCaption("");
        details.IsTextSelectionEnabled = true;
        var list = new ListView { Height = 290, SelectionMode = ListViewSelectionMode.Single };
        AutomationProperties.SetName(list, "Matching recorded boot steps");
        var entries = phase.Steps.Select((step, index) =>
        {
            var searchable = $"{step.Name} ({step.Source}" + (step.ReportedLaunchPid is int pid ? $", PID {pid})" : ")");
            return (Step: step, QueryText: searchable, Label: $"{index + 1}. +{step.StartSeconds:0.000} s  {searchable}");
        }).ToArray();
        StartupPhaseStep? selected = null;
        StartupPhaseStep[] matches = [];
        void Filter()
        {
            var query = search.Text.Trim();
            var filtered = entries.Where(entry => entry.QueryText.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
            list.SelectedIndex = -1;
            matches = filtered.Select(entry => entry.Step).ToArray();
            list.ItemsSource = filtered.Select(entry => entry.Label).ToArray();
            count.Text = filtered.Length == 0 ? "No matching steps." : $"{filtered.Length:N0} of {entries.Length:N0} steps";
        }
        list.SelectionChanged += (_, _) =>
        {
            selected = list.SelectedIndex >= 0 && list.SelectedIndex < matches.Length ? matches[list.SelectedIndex] : null;
            dialog.IsPrimaryButtonEnabled = selected is not null;
            details.Text = selected is null ? "" : StartupPhaseStepDetail(selected);
        };
        search.TextChanged += (_, _) => Filter();
        layout.Children.Add(search);
        layout.Children.Add(count);
        layout.Children.Add(list);
        layout.Children.Add(new ScrollViewer { Content = details, MaxHeight = 95 });
        dialog.Content = layout;
        Filter();
        if (await ShowDialogAsync(dialog) == ContentDialogResult.Primary && selected is not null && startupFocusedPhaseKey == phase.Key)
        {
            startupInspectedPhaseStep = selected;
            RenderSharedStartupTimeline();
            startupTimelineChart.ChangeView(null, 0, null, true);
            startupPhaseSearchButton.Focus(FocusState.Programmatic);
        }
    }

    private void UpdateStartupIntervalColumns()
    {
        var metric = startupSharedMetric.SelectedIndex;
        if (startupIntervalMetric == metric) return;
        startupIntervalMetric = metric;
        var cpu = TableColumn.Of<StartupIntervalRow>("CPU work", 100, row => StartupDuration(row.Costs.CpuMilliseconds), row => row.Costs.CpuMilliseconds);
        var read = TableColumn.Of<StartupIntervalRow>("Disk read", 100, row => StartupBytes(row.Costs.ReadBytes), row => row.Costs.ReadBytes);
        var write = TableColumn.Of<StartupIntervalRow>("Disk write", 100, row => StartupBytes(row.Costs.WriteBytes), row => row.Costs.WriteBytes);
        var commit = TableColumn.Of<StartupIntervalRow>("Peak private commit", 150, row => StartupBytes(row.Costs.PeakPrivateCommitBytes), row => row.Costs.PeakPrivateCommitBytes);
        var ram = TableColumn.Of<StartupIntervalRow>("Peak private RAM", 140, row => StartupBytes(row.Costs.PeakPrivateWorkingSetBytes), row => row.Costs.PeakPrivateWorkingSetBytes,
            toolTip: "Largest observed private working-set sample in this selection. Not a true lifetime peak; shared pages excluded.");
        var working = TableColumn.Of<StartupIntervalRow>("Peak RAM incl. shared", 160, row => StartupBytes(row.Costs.PeakWorkingSetBytes), row => row.Costs.PeakWorkingSetBytes);
        var samples = TableColumn.Of<StartupIntervalRow>("Memory samples", 125, row => row.Costs.MemorySamples == 0 ? "--" : row.Costs.MemorySamples.ToString(), row => row.Costs.MemorySamples);
        var ready = TableColumn.Of<StartupIntervalRow>("Waiting for CPU", 140, row => StartupDuration(row.Costs.ReadyMilliseconds), row => row.Costs.ReadyMilliseconds,
            toolTip: "Summed runnable-but-unscheduled thread time. Threads overlap; this is not elapsed startup delay.");
        var blocked = TableColumn.Of<StartupIntervalRow>("Blocked thread time", 155, row => StartupDuration(row.Costs.BlockedMilliseconds), row => row.Costs.BlockedMilliseconds,
            toolTip: "Summed observed blocked thread time. Threads overlap; this does not prove a startup bottleneck.");
        var faults = TableColumn.Of<StartupIntervalRow>("Hard-fault reads", 135, row => StartupBytes(row.Costs.HardFaultBytes), row => row.Costs.HardFaultBytes);
        TableColumn[] costs = metric switch
        {
            1 => [read, cpu, write, ram],
            2 => [write, cpu, read, ram],
            3 => [commit, ram, working, samples],
            4 => [ram, commit, working, samples],
            5 => [ready, blocked, cpu, faults],
            6 => [blocked, ready, cpu, faults],
            7 => [faults, read, ram, cpu],
            _ => [cpu, read, write, ram]
        };
        startupIntervalProcesses = new DataTable("startup.interval." + metric, new TableColumn[]
        {
            TableColumn.Of<StartupIntervalRow>("Process", 200, row => StartupProcessName(row.Process), alignRight: false, maximumFitWidth: 260),
            TableColumn.Of<StartupIntervalRow>("PID", 65, row => row.Process.ProcessId.ToString(), row => row.Process.ProcessId),
        }.Concat(costs).ToArray(), row => ((StartupIntervalRow)row).Process.Id, 2, true, maximumRows: 10000, singleSelection: true);
        startupIntervalProcesses.RowTapped += row =>
        {
            var item = (StartupIntervalRow)row;
            _ = ShowDefenderDetailsAsync(StartupProcessName(item.Process), StartupIntervalDetails(item.Process));
        };
        AutomationProperties.SetAutomationId(startupIntervalProcesses, "StartupIntervalProcesses");
        startupIntervalProcesses.EmptyMessage = "No recorded processes in this selection.";
        startupIntervalHost.Child = startupIntervalProcesses;
    }

    private static string StartupTimelineTime(double seconds) =>
        TimeSpan.FromSeconds(Math.Max(0, seconds)).ToString(seconds >= 3600 ? @"h\:mm\:ss" : @"m\:ss");

    private string StartupBytes(long? value) => value is { } bytes ? Size(bytes) : "--";
    private static string StartupProcessName(StartupProcessObservation process) =>
        string.IsNullOrWhiteSpace(process.Image) ? $"PID {process.ProcessId}" : System.IO.Path.GetFileName(process.Image);
    private static string StartupGroupId(StartupProcessObservation process) => process.StartupEntryId is { } entry
        ? "entry:" + entry : string.IsNullOrWhiteSpace(process.Image) ? "process:" + process.Id : "image:" + process.Image;
    private bool StartupFocusMatches(StartupProcessObservation process) => startupTimelineFocus is null ||
        StartupGroupId(process) == startupTimelineFocus;

    private void ApplyStartupRangeInputs()
    {
        if (startupRangeUpdating || SelectedStartup?.Capture is not { } capture ||
            !double.IsFinite(startupRangeStart.Value) || !double.IsFinite(startupRangeEnd.Value) ||
            startupRangeEnd.Value <= startupRangeStart.Value) return;
        SetStartupInterval(StartupTimeline.Range(capture, Math.Floor(startupRangeStart.Value / 5) * 5,
            Math.Ceiling(startupRangeEnd.Value / 5) * 5));
    }

    private void SetStartupInterval(StartupTimeRange? range)
    {
        startupSelectedInterval = range;
        ApplyStartupApps();
        RenderSharedStartupTimeline();
    }

    private void RenderSharedStartupTimeline()
    {
        if (startupSharedCanvas is null || startupIntervalProcesses is null || startupTimelineProcessView is null || startupDragStart is not null) return;
        startupSharedCanvas.Children.Clear();
        startupSharedLabels.Children.Clear();
        var capture = SelectedStartup?.Capture;
        var focusedPhase = capture?.BootPhases.FirstOrDefault(phase => phase.Key == startupFocusedPhaseKey &&
            phase.EndSeconds > phase.StartSeconds);
        var focused = focusedPhase is not null;
        if (!focused) startupFocusedPhaseKey = null;
        startupTimelineOverview.Visibility = startupTimelineProcessView.Visibility = focused ? Visibility.Collapsed : Visibility.Visible;
        startupPhaseFocusOverview.Visibility = focused ? Visibility.Visible : Visibility.Collapsed;
        startupTimelineProcessRow.MinHeight = focused ? 0 : 120;
        startupTimelineProcessRow.Height = focused ? new GridLength(0) : new GridLength(2, GridUnitType.Star);
        if (capture is null || capture.DurationSeconds is not > 0)
        {
            startupSharedSummary.Text = "No process recording for this boot.";
            startupSharedCoverage.Visibility = Visibility.Collapsed;
            startupSharedLegend.Visibility = Visibility.Collapsed;
            startupTimelinePrevious.IsEnabled = startupTimelineNext.IsEnabled = startupTimelineSignIn.IsEnabled = false;
            startupTimelineAllGroups.Visibility = Visibility.Collapsed;
            startupSharedTableTitle.Text = "No recorded processes";
            startupSharedCanvas.Height = 0;
            startupIntervalProcesses.SetRows(Array.Empty<StartupIntervalRow>());
            return;
        }
        var full = StartupTimeline.Range(capture, 0, capture.DurationSeconds.Value);
        startupTimelineSignIn.IsEnabled = capture.LogonOffsetSeconds is not null;
        startupTimelineAllGroups.Visibility = startupTimelineFocus is null ? Visibility.Collapsed : Visibility.Visible;
        var domain = focusedPhase is null ? startupTimelineDomain ?? full : new StartupTimeRange(focusedPhase.StartSeconds, focusedPhase.EndSeconds);
        var range = startupSelectedInterval ?? full;
        if (!focused)
        {
            startupRangeUpdating = true;
            startupRangeStart.Maximum = startupRangeEnd.Maximum = capture.DurationSeconds.Value;
            startupRangeStart.Value = range.StartSeconds;
            startupRangeEnd.Value = range.EndSeconds;
            startupRangeUpdating = false;
        }
        var width = Math.Max(1, startupSharedCanvas.ActualWidth);
        double X(double seconds) => Math.Clamp((seconds - domain.StartSeconds) / Math.Max(0.001, domain.DurationSeconds), 0, 1) * width;
        var y = 0d;
        var amber = ThemePalette.SeriesOrange4;
        var purple = ThemePalette.SeriesPurple2;
        var green = ThemePalette.SeriesTeal1;
        void Text(string text, double left, double top)
        {
            var label = StartupText(text, size: 10);
            label.MaxWidth = Math.Max(0, width - left);
            label.TextWrapping = TextWrapping.NoWrap;
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            Canvas.SetLeft(label, left); Canvas.SetTop(label, top);
            startupSharedCanvas.Children.Add(label);
        }
        void Bar(double start, double end, double top, double height, Color color, string detail, double opacity = 0.7)
        {
            if (!domain.Overlaps(start, Math.Max(start + 0.001, end))) return;
            var rectangle = new Rectangle { Width = Math.Max(2, X(end) - X(start)), Height = height,
                Fill = ThemePalette.Brush(color), Opacity = opacity };
            ToolTipService.SetToolTip(rectangle, detail);
            AutomationProperties.SetName(rectangle, detail);
            Canvas.SetLeft(rectangle, X(start)); Canvas.SetTop(rectangle, top);
            startupSharedCanvas.Children.Add(rectangle);
        }
        void Label(string text, Action? clicked = null)
        {
            var label = StartupText(text, size: 11);
            label.TextWrapping = TextWrapping.NoWrap;
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            FrameworkElement item = label;
            if (clicked is not null)
            {
                var button = new Button { Content = label, Style = (Style)Application.Current.Resources["TabButtonStyle"],
                    HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(4, 0, 4, 0), MinHeight = 0 };
                AutomationProperties.SetAutomationId(button, "StartupTimelineGroup" + startupSharedLabels.Children.Count);
                button.Click += (_, _) => clicked();
                item = button;
            }
            item.Height = 26;
            item.HorizontalAlignment = HorizontalAlignment.Stretch;
            ToolTipService.SetToolTip(item, text);
            startupSharedLabels.Children.Add(item);
        }
        void Section(string name)
        {
            Label(name);
            ((TextBlock)startupSharedLabels.Children[^1]).FontWeight = FontWeights.SemiBold;
            var line = new Rectangle { Width = width, Height = 1, Fill = HeatBrushes.Label, Opacity = 0.25, IsHitTestVisible = false };
            Canvas.SetTop(line, y + 20);
            startupSharedCanvas.Children.Add(line);
            y += 26;
        }
        Label(focused ? "Trace time (seconds)" : "Elapsed time (m:ss)");
        var ticks = focused ? Math.Clamp((int)(width / 90), 1, 5) : 5;
        for (var tick = 0; tick <= ticks; tick++)
        {
            var seconds = domain.StartSeconds + domain.DurationSeconds * tick / ticks;
            Text(focused ? $"{seconds:0.000} s" : StartupTimelineTime(seconds),
                Math.Max(0, width * tick / ticks - (tick == ticks ? focused ? 70 : 46 : 0)), y);
        }
        y += 26;
        if (focusedPhase is not null)
        {
            RenderFocusedPhase();
            startupSharedCanvas.Height = Math.Max(120, y);
            return;
        }

        void RenderFocusedPhase()
        {
            var phase = focusedPhase!;
            var steps = phase.Steps;
            var launches = steps.Where(step => step.IsExplorerLaunch).ToArray();
            var shellWork = steps.Where(step => step.IsExplorerWork && !step.IsExplorerLaunch).ToArray();
            var mappings = steps.Where(step => step.IsDriverMapping).ToArray();
            var timed = steps.Where(step => !step.IsExplorerWork && !step.IsDriverMapping && step.EndSeconds > step.StartSeconds).ToArray();
            const int previewCount = 5, launchPreviewCount = 8;
            startupPhaseControlsUpdating = true;
            if (!ReferenceEquals(startupPhasePickerPhases, capture.BootPhases))
            {
                startupPhasePickerPhases = capture.BootPhases;
                startupPhasePicker.ItemsSource = capture.BootPhases.Select(item => new ComboBoxItem
                    { Content = item.Name, Tag = item }).ToArray();
            }
            if (startupPhasePicker.SelectedItem is not ComboBoxItem { Tag: StartupBootPhase current } || current.Key != phase.Key)
                startupPhasePicker.SelectedIndex = Array.IndexOf(capture.BootPhases, phase);
            startupPhaseControlsUpdating = false;
            startupPhaseSearchButton.Content = $"Search {steps.Length:N0} phase steps";
            startupPhaseSearchButton.IsEnabled = steps.Length > 0;
            var inspected = startupInspectedPhaseStep is { } candidate && Array.IndexOf(steps, candidate) >= 0 ? candidate : null;
            startupClearInspectedStep.Visibility = inspected is null ? Visibility.Collapsed : Visibility.Visible;
            startupExplorerLane.Content = $"Explorer: {launches.Length:N0} launches, {shellWork.Length:N0} shell steps";
            startupExplorerLane.Visibility = launches.Length + shellWork.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            startupShellWork.Content = $"Shell internals ({shellWork.Length:N0})";
            startupShellWork.Visibility = startupExplorerLane.IsChecked == true && shellWork.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            var coverage = capture.EventsLost > 0 || capture.EvidenceTruncated ||
                capture.Warnings.Any(warning => warning.StartsWith("Boot-step evidence reached", StringComparison.Ordinal))
                ? " Evidence may be incomplete." : "";
            startupPhaseFocusSummary.Text = $"{phase.Name}: +{phase.StartSeconds:0.000} to +{phase.EndSeconds:0.000} s · " +
                $"{Math.Min(previewCount, timed.Length)} of {timed.Length:N0} timed non-Explorer steps." +
                (phase.OpenEnded ? " Phase end not recorded." : phase.EndEstimated ? " Phase end estimated." : "") + coverage;
            ToolTipService.SetToolTip(startupPhaseFocusSummary, "Bars show overlapping spans; dots are timestamps." +
                (phase.UserWait ? " Sign-in wait is not a Windows delay." : ""));

            void Dot(double offset, string detail, Color color, double size = 6)
            {
                var dot = new Ellipse { Width = size, Height = size, Fill = ThemePalette.Brush(color) };
                Canvas.SetLeft(dot, Math.Clamp(X(offset) - size / 2, 0, Math.Max(0, width - size)));
                Canvas.SetTop(dot, y + (26 - size) / 2);
                ToolTipService.SetToolTip(dot, detail);
                startupSharedCanvas.Children.Add(dot);
            }

            void DrawStep(StartupPhaseStep step, Color color)
            {
                var detail = StartupPhaseStepDetail(step);
                var label = step.IsExplorerLaunch ? $"Launched: {step.Name[(step.Name.IndexOf(": ", StringComparison.Ordinal) + 2)..]}" : step.Name;
                Label(label, () => _ = ShowDefenderDetailsAsync("Recorded boot step", detail));
                if (step.EndSeconds > step.StartSeconds)
                    Bar(step.StartSeconds, step.EndSeconds, y + 5, 16, color, detail);
                else Dot(step.StartSeconds, detail, color, 8);
                y += 26;
            }

            if (inspected is not null)
            {
                Section("Selected search result");
                DrawStep(inspected, amber);
            }
            if (timed.Length > 0)
            {
                Section("Longest timed steps");
                foreach (var step in StartupTimeline.LongestPhaseSteps(timed, previewCount)) DrawStep(step, StartupAccent);
            }
            if (startupExplorerLane.IsChecked == true && launches.Length + shellWork.Length > 0)
            {
                Section("Explorer launches (not readiness)");
                foreach (var step in launches.Take(launchPreviewCount)) DrawStep(step, green);
                if (launches.Length == 0 || launches.Length > launchPreviewCount)
                {
                    Label(launches.Length == 0 ? "No named launches recorded" : $"Showing first {launchPreviewCount} launches");
                    y += 26;
                }
                if (startupShellWork.IsChecked == true && shellWork.Length > 0)
                {
                    Section($"Shell internals: {Math.Min(previewCount, shellWork.Length)} longest timed");
                    foreach (var step in StartupTimeline.LongestPhaseSteps(shellWork, previewCount)) DrawStep(step, purple);
                }
            }
            if (mappings.Length > 0)
            {
                Label($"Driver mappings ({mappings.Length:N0})", () => _ = ShowStartupPhaseStepsAsync(phase, "Kernel image loader"));
                foreach (var group in mappings.GroupBy(step => (int)(X(step.StartSeconds) / 8)))
                {
                    var first = group.First();
                    var count = group.Count();
                    Dot(first.StartSeconds, count == 1 ? StartupPhaseStepDetail(first) :
                        $"{count:N0} driver mappings near +{first.StartSeconds:0.000} s. No measured duration.", amber);
                }
                y += 26;
            }
            if (steps.Length == 0)
            {
                Label("No recorded steps for this phase");
                y += 26;
            }
        }

        UpdateStartupIntervalColumns();
        var milestones = StartupTimeline.Milestones(capture).Where(item => item.OffsetSeconds >= domain.StartSeconds && item.OffsetSeconds <= domain.EndSeconds).ToArray();
        if (milestones.Length > 0) Section("Milestones");
        foreach (var marker in milestones)
        {
            Label(marker.Name);
            Bar(marker.OffsetSeconds, marker.OffsetSeconds + domain.DurationSeconds / width * 2, y, 22, amber,
                $"{marker.Name} {StartupOffset(marker.OffsetSeconds)}\n{marker.Source}\n{marker.Detail}", 1);
            Text(StartupTimelineTime(marker.OffsetSeconds), Math.Max(0, Math.Min(width - 46, X(marker.OffsetSeconds) + 6)), y + 3);
            y += 26;
        }
        if (capture.BootPhases.Length > 0)
        {
            Label("Boot phases");
            foreach (var phase in capture.BootPhases)
            {
                Bar(phase.StartSeconds, phase.EndSeconds, y, 22, StartupPhaseColor(phase.Key), StartupPhaseSummary(phase), phase.UserWait ? 0.35 : 0.85);
                if (X(phase.EndSeconds) - X(phase.StartSeconds) > 60)
                    Text(StartupPhaseShortName(phase), X(Math.Max(domain.StartSeconds, phase.StartSeconds)) + 4, y + 3);
            }
            y += 26;
        }
        void Plot(string name, IEnumerable<(double Offset, double? Fraction, string Detail)> values, Color color)
        {
            Label(name);
            var known = false;
            var observations = values.Where(item => item.Offset >= domain.StartSeconds && item.Offset < domain.EndSeconds).ToArray();
            foreach (var item in observations.Where(item => item.Fraction is not null))
            {
                known = true;
                var fraction = Math.Clamp(item.Fraction!.Value, 0, 1);
                Bar(item.Offset, Math.Min(domain.EndSeconds, item.Offset + 1), y + 22 * (1 - fraction),
                    Math.Max(1, fraction * 22), color, item.Detail);
            }
            if (!known) Text("No successful samples in this time range", 4, y + 3);
            y += 26;
        }
        var hasCpu = capture.SystemMemory.Any(item => item.CpuPercent is not null) || capture.Samples.Any(item => item.CpuPercent is not null);
        var hasDisk = capture.Samples.Any(item => item.DiskActivePercent is not null);
        if (hasCpu || hasDisk || capture.SystemMemory.Length > 0 || capture.ShellResponses.Length > 0) Section("System resources");
        if (hasCpu) Plot("CPU used",
            capture.SystemMemory.Any(item => item.CpuPercent is not null)
                ? capture.SystemMemory.Select(item => (item.OffsetSeconds, item.CpuPercent / 100, $"GetSystemTimes CPU: {item.CpuPercent:0.0}% / includes diagnostic overhead."))
                : capture.Samples.Select(item => (item.OffsetSeconds - 0.5, item.CpuPercent / 100, $"ETW CPU: {item.CpuPercent:0.0}%")),
            StartupAccent);
        if (hasDisk) Plot("Busiest disk active", capture.Samples.Select(item => (item.OffsetSeconds - 0.5, item.DiskActivePercent / 100, $"Disk active {item.DiskActivePercent:0.0}%")), green);
        if (capture.SystemMemory.Any(item => item.CommitLimitBytes is > 0 && item.CommitBytes is not null))
            Plot("Committed / limit", capture.SystemMemory.Select(item => (item.OffsetSeconds,
            item.CommitLimitBytes is > 0 ? (double?)item.CommitBytes / item.CommitLimitBytes : null,
            $"Commit {StartupBytes(item.CommitBytes)} / limit {StartupBytes(item.CommitLimitBytes)}. Commit is not resident RAM.")), purple);
        if (capture.SystemMemory.Any(item => item.PhysicalTotalBytes is > 0 && item.AvailableBytes is not null))
            Plot("RAM available", capture.SystemMemory.Select(item => (item.OffsetSeconds,
            item.PhysicalTotalBytes is > 0 ? (double?)item.AvailableBytes / item.PhysicalTotalBytes : null,
            $"Available {StartupBytes(item.AvailableBytes)} / physical {StartupBytes(item.PhysicalTotalBytes)}. Higher means more available.")), green);
        if (capture.ShellResponses.Length > 0) Plot("Shell response (0-200 ms)", capture.ShellResponses.Select(item => (item.OffsetSeconds,
            item.Milliseconds / 200, $"{item.Milliseconds:0.0} ms / {item.Detail}")), amber);
        foreach (var failure in capture.ShellResponses.Where(item => item.Milliseconds is null))
            Bar(failure.OffsetSeconds, failure.OffsetSeconds + 0.2, y - 23, 20, ThemePalette.SeriesRed3, failure.Detail, 1);
        var entries = capture.Inventory.DistinctBy(item => item.Id).ToDictionary(item => item.Id);
        var groups = capture.Processes.Where(process => domain.Overlaps(process.LaunchSeconds, process.ExitSeconds ?? full.EndSeconds))
            .GroupBy(StartupGroupId).OrderByDescending(group => group.Any(process => process.StartupEntryId is not null))
            .ThenByDescending(group => group.Sum(process => process.CpuMilliseconds ?? 0)).ToArray();
        startupTimelinePage = Math.Clamp(startupTimelinePage, 0, Math.Max(0, (groups.Length - 1) / 12));
        startupTimelinePrevious.IsEnabled = startupTimelinePage > 0;
        startupTimelineNext.IsEnabled = (startupTimelinePage + 1) * 12 < groups.Length;
        Section("App activity");
        var selectedMetric = startupSharedMetric.SelectedIndex;
        var metricRecorded = selectedMetric switch
        {
            3 or 4 => capture.Processes.Any(process => process.Memory.Length > 0),
            5 or 6 => capture.SchedulerEvidencePresent,
            7 => capture.HardFaultEvidencePresent,
            _ => capture.Processes.Any(process => process.Activity.Length > 0)
        };
        startupSharedLegend.Text = metricRecorded ? "" : $"{startupSharedMetric.SelectedItem} unavailable · lifetimes only";
        startupSharedLegend.Visibility = metricRecorded ? Visibility.Collapsed : Visibility.Visible;
        foreach (var group in groups.Skip(startupTimelinePage * 12).Take(12))
        {
            var processes = group.ToArray();
            var first = processes[0];
            var name = first.StartupEntryId is { } id && entries.TryGetValue(id, out var entry) ? entry.Name : StartupProcessName(first);
            Label((startupTimelineFocus == group.Key ? "> " : "") + name, () =>
            {
                startupTimelineFocus = startupTimelineFocus == group.Key ? null : group.Key;
                ApplyStartupApps();
                RenderSharedStartupTimeline();
            });
            foreach (var process in processes)
                Bar(process.LaunchSeconds, process.ExitSeconds ?? full.EndSeconds, y + 9, 7, StartupAccent,
                    $"{name} / PID {process.ProcessId}: {StartupOffset(process.LaunchSeconds)} to {StartupOffset(process.ExitSeconds ?? full.EndSeconds)}. Lifetime, not readiness.", 0.15);
            var metric = startupSharedMetric.SelectedIndex;
            var values = metric is 5 or 6
                ? processes.SelectMany(process => process.SchedulerActivity).GroupBy(item => item.OffsetSeconds)
                    .Select(items => (Offset: items.Key, Value: items.Any(item => item.UnknownMilliseconds > 0) ? null :
                        (double?)items.Sum(item => metric == 5 ? item.ReadyMilliseconds : item.BlockedMilliseconds))).ToArray()
                : metric == 7
                ? capture.HardFaultBuckets.Length > 0
                    ? capture.HardFaultBuckets.Where(bucket => processes.Any(process => process.Id == bucket.ProcessId))
                        .GroupBy(bucket => bucket.OffsetSeconds)
                        .Select(items => (Offset: items.Key, Value: (double?)items.Sum(item => item.Bytes))).ToArray()
                    : capture.HardFaults.Where(fault => processes.Any(process => process.Id == fault.ProcessId))
                        .GroupBy(fault => Math.Floor(fault.EndSeconds / StartupCaptureAnalyzer.ActivityBucketSeconds) *
                            StartupCaptureAnalyzer.ActivityBucketSeconds)
                        .Select(items => (Offset: items.Key, Value: (double?)items.Sum(item => item.Bytes))).ToArray()
                : metric < 3
                ? processes.SelectMany(process => process.Activity).GroupBy(item => item.OffsetSeconds)
                    .Select(items => (Offset: items.Key, Value: metric switch
                    {
                        1 => items.All(item => item.ReadBytes is not null) ? (double?)items.Sum(item => item.ReadBytes!.Value) : null,
                        2 => items.All(item => item.WriteBytes is not null) ? (double?)items.Sum(item => item.WriteBytes!.Value) : null,
                        _ => items.All(item => item.CpuMilliseconds is not null) ? items.Sum(item => item.CpuMilliseconds) : null
                    })).ToArray()
                : processes.SelectMany(process => process.Memory).Select(item => item.OffsetSeconds).Distinct()
                    .Select(offset =>
                    {
                        var active = processes.Where(process => process.LaunchSeconds <= offset && (process.ExitSeconds is null || process.ExitSeconds >= offset)).ToArray();
                        var samples = active.Select(process => process.Memory.FirstOrDefault(item => item.OffsetSeconds == offset)).ToArray();
                        var values = samples.Select(item => metric == 3 ? item?.PrivateCommitBytes : item?.PrivateWorkingSetBytes).ToArray();
                        return (Offset: offset, Value: values.Length > 0 && values.All(value => value is not null) ? values.Sum(value => (double?)value) : null);
                    }).ToArray();
            var maximum = values.Where(item => item.Offset >= domain.StartSeconds && item.Offset < domain.EndSeconds)
                .Select(item => item.Value ?? 0).DefaultIfEmpty(0).Max();
            foreach (var item in values.Where(item => item.Value is > 0))
                Bar(item.Offset, item.Offset + 5, y + 3, 20, metric >= 3 ? purple : StartupAccent,
                    $"{name} {StartupOffset(item.Offset)}: {(metric is 0 or 5 or 6 ? StartupDuration(item.Value) : Size((long)item.Value!.Value))}. " +
                    (metric is 3 or 4 ? "Observed private-memory sample; shared pages are not summed." :
                        metric == 7 ? "Observed hard-fault reads completed in this bucket; not automatically pagefile traffic." :
                        metric is 5 or 6 ? "Recorded thread-time sum; threads overlap. Not elapsed startup delay." : "Five-second work bucket, not elapsed delay."),
                    maximum <= 0 ? 0.2 : Math.Clamp(Math.Sqrt(item.Value!.Value / maximum), 0.2, 1));
            if (metricRecorded && (values.All(item => item.Value is null) || (metric >= 3 && values.Length == 0))) Text("Not measured", 4, y + 3);
            y += 26;
        }
        var visibleProcesses = capture.Processes.Where(StartupFocusMatches).Select(process => process.Id).ToHashSet(StringComparer.Ordinal);
        var intervals = capture.ThreadIntervals.Where(item => visibleProcesses.Contains(item.ProcessId) &&
            range.Overlaps(item.StartSeconds, item.EndSeconds) && domain.Overlaps(item.StartSeconds, item.EndSeconds))
            .OrderByDescending(item => Math.Min(range.EndSeconds, item.EndSeconds) - Math.Max(range.StartSeconds, item.StartSeconds)).Take(6).ToArray();
        if (intervals.Length > 0) Section("Longest thread intervals");
        foreach (var interval in intervals)
        {
            var owner = capture.Processes.FirstOrDefault(process => process.Id == interval.ProcessId);
            Label($"{(owner is null ? "Unknown process" : StartupProcessName(owner))} / TID {interval.ThreadId} / {interval.Kind}",
                () => _ = ShowDefenderDetailsAsync("Thread interval evidence", StartupWaitDetails(interval)));
            Bar(interval.StartSeconds, interval.EndSeconds, y + 3, 20, interval.Kind == "Ready" ? amber : purple, StartupWaitDetails(interval));
            y += 26;
        }
        var services = capture.ServiceTransitions.GroupBy(item => item.Service).Where(group => group.Any(item =>
            item.OffsetSeconds >= domain.StartSeconds && item.OffsetSeconds <= domain.EndSeconds)).Take(6).ToArray();
        if (services.Length > 0) Section("Service-reported states");
        foreach (var service in services)
        {
            Label("Service / " + service.Key);
            var ordered = service.OrderBy(item => item.OffsetSeconds).ToArray();
            for (var index = 0; index < ordered.Length; index++)
            {
                var transition = ordered[index];
                var end = transition.State == 2 && index + 1 < ordered.Length ? ordered[index + 1].OffsetSeconds : transition.OffsetSeconds + 0.1;
                Bar(transition.OffsetSeconds, end, y + 3, 20, transition.State == 2 ? amber : green,
                    $"Service {service.Key} state {transition.State} at {StartupOffset(transition.OffsetSeconds)} / PID {transition.ProcessId}. " +
                    "\n2=pending, 4=running, 1=stopped. Pending ends at the next recorded transition; not app readiness.", 1);
            }
            y += 26;
        }
        startupSharedCanvas.Height = Math.Max(120, y);
        if (startupSelectedInterval is not null && range.Overlaps(domain.StartSeconds, domain.EndSeconds))
        {
            var selection = new Rectangle { Width = Math.Max(1, X(range.EndSeconds) - X(range.StartSeconds)),
                Height = y - 26, Fill = ThemePalette.Brush(ThemePalette.WithAlpha(StartupAccent, 20)),
                Stroke = ThemePalette.Brush(StartupAccent), StrokeThickness = 1, IsHitTestVisible = false };
            Canvas.SetLeft(selection, X(range.StartSeconds)); Canvas.SetTop(selection, 26);
            startupSharedCanvas.Children.Add(selection);
        }
        var selectedMemory = capture.SystemMemory.Where(item => item.OffsetSeconds >= range.StartSeconds && item.OffsetSeconds < range.EndSeconds).ToArray();
        var available = selectedMemory.Select(item => item.AvailableBytes).OfType<long>().Select(value => (long?)value).Min();
        var headroom = selectedMemory.Where(item => item.CommitLimitBytes is not null && item.CommitBytes is not null)
            .Select(item => item.CommitLimitBytes - item.CommitBytes).Min();
        startupSharedSummary.Text = (startupSelectedInterval is null ? $"Entire recording ({StartupTimelineTime(full.DurationSeconds)})" :
            $"Selected {StartupTimelineTime(range.StartSeconds)} - {StartupTimelineTime(range.EndSeconds)} ({StartupTimelineTime(range.DurationSeconds)})") +
            $" | Apps {(groups.Length == 0 ? 0 : startupTimelinePage * 12 + 1)}-{Math.Min(groups.Length, startupTimelinePage * 12 + 12)} of {groups.Length}" +
            (selectedMemory.Length > 0 ? $" | Lowest available RAM {StartupBytes(available)} | Commit headroom {StartupBytes(headroom)}" : "");
        var missing = new List<string>();
        if (!hasCpu) missing.Add("system CPU");
        if (capture.SystemMemory.Length == 0) missing.Add("memory");
        if (!capture.SchedulerEvidencePresent) missing.Add("thread waits");
        if (capture.ShellResponses.Length == 0) missing.Add("shell response");
        startupSharedCoverage.Text = (missing.Count > 0 ? "Not recorded / unavailable: " + string.Join(", ", missing) + "." : "") +
            (capture.EventsLost > 0 || capture.EvidenceTruncated ? " Incomplete recording; some costs are unknown." : "") +
            (capture.SchedulerDetailsLimited ? " Thread drilldowns are limited; full summaries are retained." : "");
        startupSharedCoverage.Visibility = startupSharedCoverage.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        startupSharedCoverage.Foreground = ThemePalette.Brush(amber);
        startupSharedTableTitle.Text = $"Processes in {(startupSelectedInterval is null ? "entire recording" : "selected time")}" +
            (startupTimelineFocus is not null ? " (app filter active)" : "");
        ToolTipService.SetToolTip(startupSharedSummary,
            $"Trace time: {StartupOffset(domain.StartSeconds)} to {StartupOffset(domain.EndSeconds)}.\n" +
            "CPU/disk: complete 5-second buckets; memory: sampled peaks.\n" +
            "Wait details are limited; overlapping thread times are not boot delay.");
        startupIntervalProcesses.SetRows(capture.Processes.Where(process => StartupFocusMatches(process) &&
            range.Overlaps(process.LaunchSeconds, process.ExitSeconds ?? full.EndSeconds))
            .Select(process => new StartupIntervalRow(process, StartupTimeline.Costs(capture, process, range))).ToArray());
    }

    private string StartupIntervalDetails(StartupProcessObservation process)
    {
        var capture = SelectedStartup!.Capture!;
        var range = startupSelectedInterval ?? StartupTimeline.Range(capture, 0, capture.DurationSeconds ?? 0);
        var text = new StringBuilder($"{process.Image}\nPID {process.ProcessId} / session {process.SessionId}\n{process.Attribution}\n\n" +
            $"Selected: {StartupOffset(range.StartSeconds)} to {StartupOffset(range.EndSeconds)}.\n" +
            "CPU/disk: complete 5-second buckets; memory: 5-second samples.\n" +
            "Commit is not resident RAM; working sets include shared pages.\n\n");
        if (!process.PresentAtTraceStart && process.StartupTriggerSeconds is { } trigger && trigger <= process.LaunchSeconds)
            text.AppendLine($"Recorded {process.StartupTriggerKind} task trigger {StartupOffset(trigger)} to process launch {StartupOffset(process.LaunchSeconds)}: " +
                $"{process.LaunchSeconds - trigger:0.000} s. Observed trigger-to-launch span, not a proven resource bottleneck.\n");
        var memory = process.Memory.Where(item => item.OffsetSeconds >= range.StartSeconds && item.OffsetSeconds < range.EndSeconds).ToArray();
        if (memory.Length > 1 && memory[0].PrivateCommitBytes is { } first && memory[^1].PrivateCommitBytes is { } last)
            text.AppendLine($"Private commit change between first/last observed sample: {(last >= first ? "+" : "-")}{Size(Math.Abs(last - first))}. Not total allocations.");
        foreach (var wait in capture.ThreadIntervals.Where(item => item.ProcessId == process.Id && range.Overlaps(item.StartSeconds, item.EndSeconds))
            .OrderByDescending(item => item.EndSeconds - item.StartSeconds).Take(12))
            text.AppendLine("\n" + StartupWaitDetails(wait));
        foreach (var fault in capture.HardFaults.Where(item => item.ProcessId == process.Id && range.Overlaps(item.StartSeconds, item.EndSeconds)).Take(12))
            text.AppendLine($"\nHard fault TID {fault.ThreadId}: {StartupOffset(fault.StartSeconds)} to {StartupOffset(fault.EndSeconds)}, {Size(fault.Bytes)}, backing file {(string.IsNullOrWhiteSpace(fault.File) ? "unknown / not resolved" : fault.File)}. " +
                "A hard fault may load executable/file-backed pages; it does not by itself prove paging or memory pressure.");
        return text.ToString();
    }

    private string StartupWaitDetails(StartupThreadInterval interval)
    {
        var capture = SelectedStartup?.Capture;
        var owner = capture?.Processes.FirstOrDefault(process => process.Id == interval.ProcessId);
        var wakers = capture?.Processes.Where(process => process.ProcessId == interval.ReadyingProcessId &&
            process.LaunchSeconds <= interval.StartSeconds && (process.ExitSeconds is null || process.ExitSeconds >= interval.StartSeconds)).ToArray();
        var waker = wakers?.Length == 1 ? StartupProcessName(wakers[0]) : "Unknown process";
        var text = new StringBuilder($"{(owner is null ? "Unknown process" : StartupProcessName(owner))} / TID {interval.ThreadId} / {interval.Kind}\n" +
            $"{StartupOffset(interval.StartSeconds)} to {StartupOffset(interval.EndSeconds)}\n" +
            $"Switch-out wait reason: {interval.WaitReason}\nReadying context: {waker} / PID {interval.ReadyingProcessId?.ToString() ?? "--"} / TID {interval.ReadyingThreadId?.ToString() ?? "--"}\n" +
            $"Incomplete boundary: {interval.Incomplete} (wait may continue).\n\n" +
            "Ready: runnable, not scheduled. Blocked: waiting until readied.\n" +
            "Readying context is not a verified dependency owner or cause.");
        if (capture is not null)
            foreach (var fault in capture.HardFaults.Where(fault => fault.ProcessId == interval.ProcessId &&
                fault.ThreadId == interval.ThreadId && fault.StartSeconds < interval.EndSeconds && fault.EndSeconds > interval.StartSeconds).Take(8))
                text.Append($"\n\nOverlapping hard fault on the same thread: {StartupOffset(fault.StartSeconds)} to {StartupOffset(fault.EndSeconds)}, " +
                    $"{Size(fault.Bytes)} / {(string.IsNullOrWhiteSpace(fault.File) ? "backing file unknown / not resolved" : fault.File)}. Corroborating page-in evidence; not proof of RAM shortage or the whole wait.");
        return text.ToString();
    }
}
