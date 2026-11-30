using ResponsivenessManager.Services;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using ResponsivenessManager.Core.ResourceMonitor;
using ResponsivenessManager.ViewModels;
using Windows.Foundation;
using Windows.UI;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace ResponsivenessManager.Controls;

/// <summary>Retained compositor visuals for resource history; no per-frame UI-thread drawing or render loop.</summary>
internal sealed class ResourceHistoryVisual : Grid
{
    private readonly ContainerVisual root;
    private readonly ContainerVisual historyLayer;
    private readonly ContainerVisual lineLayer;
    private readonly CompositionColorBrush lineBrush;
    private readonly LinearGradientBrush areaBrush;
    private readonly Path area = new() { IsHitTestVisible = false };
    private readonly List<SpriteVisual> lines = [];
    private IReadOnlyList<(long Timestamp, bool Idle)> idle = [];
    private readonly SpriteVisual[] guides;
    private readonly SpriteVisual marker;
    private IReadOnlyList<(long Timestamp, double? Value)> samples = [];
    private long end;
    private double maximum = 100;
    private double seconds = 60;
    private readonly bool animateScroll;
    private readonly bool fillArea;
    private readonly Windows.UI.ViewManagement.AccessibilitySettings accessibility = new();
    private readonly Canvas inspection = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly Border cursor = new() { Width = 1, Background = HeatBrushes.Label, Opacity = 0.7 };
    private readonly Border inspectedPoint = new() { Width = 6, Height = 6, CornerRadius = new CornerRadius(3) };
    private readonly TextBlock inspectionReading = new()
    {
        FontSize = ResponsivenessManager.Services.Ui.FontSize(10),
        Foreground = HeatBrushes.Neutral,
        TextTrimming = TextTrimming.CharacterEllipsis
    };
    private double? hoverFraction;
    private DateTime endTime;

    public string InspectionLabel { get; set; } = "Usage";
    public Func<double, string> FormatValue { get; set; } = value => $"{value:0.#}%";
    public Func<long, string>? FormatSample { get; set; }
    public Func<long, string>? FormatTime { get; set; }

    public ResourceHistoryVisual(Color accent, bool showGuides = true, bool fill = true, bool animateScroll = false, bool inspect = false)
    {
        this.animateScroll = animateScroll && new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
        fillArea = fill;
        IsHitTestVisible = inspect;
        if (inspect) Background = ThemePalette.Brush(Microsoft.UI.Colors.Transparent);
        var compositor = ElementCompositionPreview.GetElementVisual(this).Compositor;
        root = compositor.CreateContainerVisual();
        root.Clip = compositor.CreateInsetClip();
        // Graph geometry must not feed its previous pixel extent back into layout.
        var surface = new Canvas { IsHitTestVisible = false };
        surface.Children.Add(area);
        Children.Add(surface);
        ElementCompositionPreview.SetElementChildVisual(surface, root);
        var guideBrush = ThemePalette.CompositionBrush(compositor, ThemePalette.WithAlpha(ThemePalette.TextEmphasis, 18));
        var timeGuideBrush = ThemePalette.CompositionBrush(compositor, ThemePalette.WithAlpha(ThemePalette.TextEmphasis, 9));
        guides = new SpriteVisual[6];
        for (var index = 0; index < guides.Length; index++)
        {
            guides[index] = compositor.CreateSpriteVisual();
            guides[index].Brush = index < 3 ? guideBrush : timeGuideBrush;
            guides[index].IsVisible = showGuides;
            root.Children.InsertAtTop(guides[index]);
        }
        lineLayer = compositor.CreateContainerVisual();
        historyLayer = compositor.CreateContainerVisual();
        root.Children.InsertAtTop(historyLayer);
        historyLayer.Children.InsertAtTop(lineLayer);
        lineBrush = ThemePalette.CompositionBrush(compositor, accent);
        areaBrush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        areaBrush.GradientStops.Add(ThemePalette.Gradient(0, ThemePalette.WithAlpha(accent, 72)));
        areaBrush.GradientStops.Add(ThemePalette.Gradient(1, ThemePalette.WithAlpha(accent, 5)));
        area.Fill = areaBrush;
        marker = compositor.CreateSpriteVisual();
        marker.Brush = lineBrush;
        marker.Size = new Vector2(5);
        historyLayer.Children.InsertAtTop(marker);
        inspectedPoint.Background = ThemePalette.Brush(accent);
        if (inspect)
        {
            inspection.Children.Add(cursor);
            inspection.Children.Add(inspectedPoint);
            var label = new Border
            {
                Child = inspectionReading,
                Padding = new Thickness(4, 2, 4, 2),
                CornerRadius = new CornerRadius(3),
                Background = (Brush)Application.Current.Resources["PanelBrush"]
            };
            inspection.Children.Add(label);
            Canvas.SetLeft(label, 4);
            Canvas.SetTop(label, 3);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(inspectionReading, "GraphInspectionReading");
            Children.Add(inspection);
            PointerMoved += (_, args) =>
            {
                hoverFraction = Math.Clamp(args.GetCurrentPoint(this).Position.X / Math.Max(1, ActualWidth), 0, 1);
                UpdateInspection();
            };
            PointerExited += (_, _) => EndInspection();
            Unloaded += (_, _) => EndInspection();
        }
        SizeChanged += (_, _) => Render();
    }

    public void Update(IReadOnlyList<(long Timestamp, double? Value)> values, long endMilliseconds, double scale, double duration)
    {
        samples = values;
        end = endMilliseconds;
        endTime = DateTime.Now.AddMilliseconds(endMilliseconds - Environment.TickCount64);
        maximum = Math.Max(1e-9, scale);
        seconds = duration;
        historyLayer.StopAnimation("Offset.X");
        historyLayer.Offset = Vector3.Zero;
        if (animateScroll)
        {
            var visual = ElementCompositionPreview.GetElementVisual(area);
            visual.StopAnimation("Offset.X");
            visual.Offset = Vector3.Zero;
        }
        Render();
        if (animateScroll && ActualWidth > 0 && seconds > 0)
        {
            var scroll = root.Compositor.CreateScalarKeyFrameAnimation();
            scroll.Duration = TimeSpan.FromSeconds(seconds);
            scroll.InsertKeyFrame(0, 0);
            scroll.InsertKeyFrame(1, -(float)ActualWidth, root.Compositor.CreateLinearEasingFunction());
            historyLayer.StartAnimation("Offset.X", scroll);
            ElementCompositionPreview.GetElementVisual(area).StartAnimation("Offset.X", scroll);
        }
    }

    /// <summary>Marks samples with no activity to measure. The line connects through them at the baseline; hover text stays the caller's.</summary>
    public void SetIdle(IReadOnlyList<(long Timestamp, bool Idle)> values) => idle = values;

    private IReadOnlyList<(long Timestamp, double? Value)> Plotted()
    {
        if (idle.Count == 0) return samples;
        var idleTimes = new HashSet<long>();
        foreach (var (timestamp, isIdle) in idle) if (isIdle) idleTimes.Add(timestamp);
        if (idleTimes.Count == 0) return samples;
        var plotted = new (long Timestamp, double? Value)[samples.Count];
        for (var index = 0; index < samples.Count; index++)
            plotted[index] = samples[index].Value is null && idleTimes.Contains(samples[index].Timestamp) ? (samples[index].Timestamp, 0) : samples[index];
        return plotted;
    }

    public void StopScrolling()
    {
        historyLayer.StopAnimation("Offset.X");
        if (animateScroll) ElementCompositionPreview.GetElementVisual(area).StopAnimation("Offset.X");
    }

    public void SetAccent(Color accent, bool themeAware = true)
    {
        ThemePalette.SetColor(lineBrush, accent, themeAware);
        ThemePalette.SetColor(areaBrush.GradientStops[0], ThemePalette.WithAlpha(accent, 72), themeAware);
        ThemePalette.SetColor(areaBrush.GradientStops[1], ThemePalette.WithAlpha(accent, 5), themeAware);
        inspectedPoint.Background = themeAware ? ThemePalette.Brush(accent) : ThemePalette.FixedBrush(accent);
    }

    private SpriteVisual Get(List<SpriteVisual> pool, ContainerVisual layer, int index, CompositionBrush brush)
    {
        if (index == pool.Count)
        {
            var visual = root.Compositor.CreateSpriteVisual();
            visual.Brush = brush;
            layer.Children.InsertAtTop(visual);
            pool.Add(visual);
        }
        return pool[index];
    }

    private void Render()
    {
        var width = (float)ActualWidth;
        var height = (float)ActualHeight;
        if (width <= 0 || height <= 0) return;
        root.Size = new Vector2(width, height);
        for (var index = 0; index < guides.Length; index++)
        {
            guides[index].Size = index < 3 ? new Vector2(width, 1) : new Vector2(1, height);
            guides[index].Offset = index < 3 ? new Vector3(0, 1.5f + (height - 4) * index / 2, 0)
                : new Vector3(width * (index - 2) / 4, 0, 0);
        }
        var lineCount = 0;
        var geometry = fillArea && !accessibility.HighContrast ? new FilledGraphGeometry(height - 2) : null;
        Vector2? previousPoint = null;
        long previousTime = 0;
        marker.IsVisible = false;
        var plotted = Plotted();
        var envelope = LiveGraph.Envelope(plotted, end, TimeSpan.FromSeconds(seconds), Math.Clamp((int)(width / 8), 24, 80));
        foreach (var sample in envelope)
        {
            if (sample.Value is not { } value || !double.IsFinite(value) || value < 0)
            {
                previousPoint = null;
                geometry?.Break();
                continue;
            }
            var point = new Vector2(
                (float)(width * (1 - (end - sample.Timestamp) / (seconds * 1000))),
                (float)(2 + (height - 4) * (1 - Math.Clamp(value / maximum, 0, 1))));
            geometry?.Add(new Point(point.X, point.Y));
            if (previousPoint is { } previous)
            {
                var delta = point - previous;
                var angle = MathF.Atan2(delta.Y, delta.X);
                var line = Get(lines, lineLayer, lineCount++, lineBrush);
                line.Size = new Vector2(delta.Length(), 1.6f);
                line.Offset = new Vector3(previous.X + MathF.Sin(angle) * 0.8f, previous.Y - MathF.Cos(angle) * 0.8f, 0);
                line.RotationAngle = angle;
                line.IsVisible = true;
            }
            previousPoint = point;
            previousTime = sample.Timestamp;
        }
        geometry?.Break();
        area.Data = geometry?.Areas;
        for (var index = lineCount; index < lines.Count; index++) lines[index].IsVisible = false;
        if (previousPoint is { } latest && plotted.Count > 0 && plotted[^1].Value is >= 0 && end - previousTime <= 3000)
        {
            marker.Offset = new Vector3(latest.X - 2.5f, latest.Y - 2.5f, 0);
            marker.IsVisible = true;
        }
        UpdateInspection();
    }

    private void EndInspection()
    {
        hoverFraction = null;
        inspection.Visibility = Visibility.Collapsed;
    }

    private void UpdateInspection()
    {
        if (hoverFraction is not { } fraction || ActualWidth <= 0 || ActualHeight <= 0) return;
        var timestamp = end - seconds * 1000 * (1 - fraction);
        var sample = LiveGraph.NearestSample(samples, timestamp);
        var value = sample?.Value;
        var time = endTime.AddMilliseconds((sample?.Timestamp ?? timestamp) - end);
        inspectionReading.Text = $"{FormatTime?.Invoke((long)(sample?.Timestamp ?? timestamp)) ?? time.ToString("HH:mm:ss")}  {InspectionLabel}: " +
            (FormatSample?.Invoke((long)(sample?.Timestamp ?? timestamp)) ??
                (value is >= 0 && double.IsFinite(value.Value) ? FormatValue(value.Value) : "No sample"));
        inspectionReading.MaxWidth = Math.Max(0, ActualWidth - 16);
        cursor.Height = ActualHeight;
        Canvas.SetLeft(cursor, Math.Clamp(ActualWidth * fraction, 0, Math.Max(0, ActualWidth - 1)));
        inspectedPoint.Visibility = value is >= 0 && double.IsFinite(value.Value) ? Visibility.Visible : Visibility.Collapsed;
        if (inspectedPoint.Visibility == Visibility.Visible)
        {
            Canvas.SetLeft(inspectedPoint, Math.Clamp(ActualWidth * (1 - (end - sample!.Value.Timestamp) / (seconds * 1000)) - 3,
                0, Math.Max(0, ActualWidth - 6)));
            Canvas.SetTop(inspectedPoint, Math.Clamp(2 + (ActualHeight - 4) * (1 - Math.Clamp(value!.Value / maximum, 0, 1)) - 3,
                0, Math.Max(0, ActualHeight - 6)));
        }
        inspection.Visibility = Visibility.Visible;
    }
}
