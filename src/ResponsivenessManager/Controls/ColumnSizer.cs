using ResponsivenessManager.Services;
using Microsoft.UI.Input;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI.Text;

namespace ResponsivenessManager.Controls;

/// <summary>
/// Pixel-width table columns shared by a header grid and every row grid: drag the header edge to resize, double-click it to fit,
/// right-click the header to fit or reset all. Automatic columns track content; individually resized widths persist in <see cref="Store"/>.
/// </summary>
public sealed class ColumnSizer
{
    public const double MinimumWidth = 32;
    private const double MaximumFitWidth = 560;
    private const long RefitIntervalMs = 4000;
    // Columns grow at once but shrink only after content stays narrower this long, so a brief wide value
    // doesn't push the table past the window for the rest of the session, and widths don't jitter per tick.
    private const long ShrinkDelayMs = 30_000;

    private readonly string key;
    private readonly Grid header;
    private readonly double[] widths;
    private readonly double[] defaults;
    private readonly long[] narrowSince;
    private readonly bool[] userSized;
    private readonly double[] pendingGrowth;
    private readonly int[] resizable;
    private readonly int fillColumn;
    private double availableWidth;
    private double fillExtra;
    private readonly Func<IEnumerable<Grid>> targets;
    private readonly Func<int, double> measureContent;
    private long lastFit = -1;
    private DispatcherQueueTimer? pendingFit;
    private bool growthQueued;
    private bool unloaded;
    private long pendingFitAt;
    private ColumnGrip? dragging;
    private double dragStartX;
    private double dragStartWidth;
    private long lastPress;
    private ColumnGrip? lastPressed;
    private UIElement? dragRoot;
    private readonly PointerEventHandler rootMoved;
    private readonly PointerEventHandler rootReleased;

    /// <param name="key">Persistence key; unique per table.</param>
    /// <param name="header">Header grid whose column definitions give default widths (star columns default to their MinWidth or 200).</param>
    /// <param name="resizableColumns">Grid column indexes that get a resize grip; others (separators, check boxes) keep their width.</param>
    /// <param name="targets">Every grid that shares the columns: header(s) plus realized rows.</param>
    /// <param name="measureContent">Widest content of a grid column in device-independent pixels, margins included.</param>
    /// <param name="fillColumn">Grid column that stretches to fill unused viewport width (-1 for none); still resizable and content-tracked.</param>
    public ColumnSizer(string key, Grid header, IEnumerable<int> resizableColumns, Func<IEnumerable<Grid>> targets, Func<int, double> measureContent, int fillColumn = -1)
    {
        this.key = key;
        this.header = header;
        this.targets = targets;
        this.measureContent = measureContent;
        this.fillColumn = fillColumn;
        rootMoved = DragMoved;
        rootReleased = DragReleased;
        header.Loaded += (_, _) =>
        {
            if (!unloaded) return;
            unloaded = false;
            ContentChanged();
        };
        header.Unloaded += (_, _) =>
        {
            unloaded = true;
            pendingFit?.Stop();
            Array.Clear(pendingGrowth);
            EndDrag();
        };
        resizable = [.. resizableColumns];
        defaults = [.. header.ColumnDefinitions.Select(column =>
            column.Width.IsAbsolute ? column.Width.Value : column.MinWidth > 0 ? column.MinWidth : 200)];
        widths = [.. defaults];
        narrowSince = new long[widths.Length];
        userSized = new bool[widths.Length];
        pendingGrowth = new double[widths.Length];
        if (Store.TryGetValue(key, out var saved) && saved.Length == widths.Length)
        {
            for (var index = 0; index < widths.Length; index++)
            {
                if (resizable.Contains(index) && double.IsFinite(saved[index]) && saved[index] > 0)
                {
                    widths[index] = Math.Max(MinimumWidth, saved[index]);
                    userSized[index] = true;
                }
            }
        }

        foreach (var column in resizable)
        {
            var grip = new ColumnGrip(column);
            Grid.SetColumn(grip, column);
            grip.PointerPressed += GripPressed;
            header.Children.Add(grip);
        }

        header.ContextFlyout = BuildMenu();
        Apply();
    }

    /// <summary>Saved widths by table key (AppSettings.ColumnWidths).</summary>
    public static Dictionary<string, double[]> Store { get; set; } = [];

    /// <summary>Raised after any width changes (used to resize scroll extents).</summary>
    public event Action? WidthsChanged;

    /// <summary>Sum of every column, fixed ones included, plus any stretch applied to the fill column.</summary>
    public double Total => widths.Sum() + fillExtra;

    public double this[int column] => widths[column];

    public bool IsAutomatic(int column) => !userSized[column];

    /// <summary>Grow promptly for newly visible content without overriding manual sizes.</summary>
    public void OfferContentWidth(int column, double contentWidth)
    {
        if (unloaded || userSized[column]) return;
        var width = Math.Clamp(Math.Ceiling(contentWidth) + ColumnGrip.GripWidth, MinimumWidth, MaximumFitWidth);
        if (width <= widths[column]) return;
        pendingGrowth[column] = Math.Max(pendingGrowth[column], width);
        if (growthQueued) return;
        growthQueued = header.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            growthQueued = false;
            if (unloaded) return;
            var changed = false;
            foreach (var index in resizable)
            {
                if (!userSized[index] && pendingGrowth[index] > widths[index])
                {
                    widths[index] = pendingGrowth[index];
                    narrowSince[index] = 0;
                    changed = true;
                }
                pendingGrowth[index] = 0;
            }
            if (changed) Apply();
        });
    }

    public void SetFixedWidth(int column, double width)
    {
        if (resizable.Contains(column)) throw new InvalidOperationException("Column is resizable.");
        if (widths[column] == width) return;
        widths[column] = width;
        Apply();
        WidthsChanged?.Invoke();
    }

    /// <summary>Applies the current widths to a newly realized or recycled row.</summary>
    public void ApplyTo(Grid grid)
    {
        var count = Math.Min(widths.Length, grid.ColumnDefinitions.Count);
        for (var index = 0; index < count; index++)
        {
            var definition = grid.ColumnDefinitions[index];
            var target = widths[index] + (index == fillColumn ? fillExtra : 0);
            if (!definition.Width.IsAbsolute || definition.Width.Value != target)
            {
                definition.Width = new GridLength(target);
            }

            definition.MinWidth = 0;
        }
    }

    /// <summary>Viewport width available to the row content (excluding padding); lets the fill column stretch to it.</summary>
    public void SetAvailableWidth(double available)
    {
        availableWidth = available;
        RecomputeFill();
    }

    private void RecomputeFill()
    {
        double extra = 0;
        if (fillColumn >= 0 && !userSized[fillColumn] && availableWidth > 0
            && (dragging is null || dragging.Column != fillColumn))
        {
            var others = widths.Sum() - widths[fillColumn];
            extra = Math.Floor(Math.Max(0, availableWidth - others - widths[fillColumn]));
        }

        if (extra != fillExtra)
        {
            fillExtra = extra;
            Apply();
        }
    }

    /// <summary>Call after rows change to fit automatic columns, growing first and shrinking after a delay.</summary>
    public void ContentChanged()
    {
        if (unloaded) return;
        if (!resizable.Any(column => !userSized[column]))
        {
            return;
        }

        var now = Environment.TickCount64;
        if (lastFit >= 0 && now - lastFit < RefitIntervalMs)
        {
            ScheduleFit(now, lastFit + RefitIntervalMs);
            return;
        }

        pendingFit?.Stop();
        var first = lastFit < 0;
        lastFit = now;
        Fit(resizable.Where(column => !userSized[column]), growOnly: !first, now);
        var nextShrink = resizable.Where(column => !userSized[column] && narrowSince[column] != 0)
            .Select(column => narrowSince[column] + ShrinkDelayMs).DefaultIfEmpty(long.MaxValue).Min();
        if (nextShrink != long.MaxValue) ScheduleFit(now, nextShrink);
    }

    private void ScheduleFit(long now, long due)
    {
        pendingFit ??= CreatePendingFit();
        if (pendingFit.IsRunning && pendingFitAt <= due) return;
        pendingFit.Stop();
        pendingFitAt = due;
        pendingFit.Interval = TimeSpan.FromMilliseconds(Math.Max(1, due - now));
        pendingFit.Start();
    }

    private DispatcherQueueTimer CreatePendingFit()
    {
        var timer = header.DispatcherQueue.CreateTimer();
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            ContentChanged();
        };
        return timer;
    }

    private void Fit(IEnumerable<int> columns, bool growOnly, long now = 0)
    {
        var changed = false;
        var headerWidths = HeaderWidths();
        foreach (var column in columns)
        {
            var width = Math.Clamp(Math.Ceiling(Math.Max(headerWidths.GetValueOrDefault(column), measureContent(column))) + ColumnGrip.GripWidth, MinimumWidth, MaximumFitWidth);
            if (growOnly && width < widths[column])
            {
                if (narrowSince[column] == 0)
                {
                    narrowSince[column] = now;
                    continue;
                }

                if (now - narrowSince[column] < ShrinkDelayMs)
                {
                    continue;
                }
            }

            narrowSince[column] = 0;
            if (width != widths[column])
            {
                widths[column] = width;
                changed = true;
            }
        }

        if (changed)
        {
            Apply();
        }
    }

    private Dictionary<int, double> HeaderWidths()
    {
        var widths = new Dictionary<int, double>();
        foreach (var child in header.Children)
        {
            if (child is ColumnGrip || child is not FrameworkElement element || element.Visibility != Visibility.Visible || Grid.GetColumnSpan(element) != 1)
            {
                continue;
            }

            var column = Grid.GetColumn(element);
            widths[column] = Math.Max(widths.GetValueOrDefault(column), MeasureHeaderCell(element));
        }

        return widths;
    }

    // Header cells on unvisited tabs have no template yet and measure as zero, so text headers are measured directly.
    private static double MeasureHeaderCell(FrameworkElement cell)
    {
        const double SortArrowWidth = 14;
        var margin = cell.Margin.Left + cell.Margin.Right;
        switch (cell)
        {
            case Button { Content: string text } button:
                var label = text.TrimEnd(' ', '\u25B4', '\u25BE');
                return TextMeasure.Width(label, button.FontSize, button.FontFamily, button.FontWeight) + button.Padding.Left + button.Padding.Right + SortArrowWidth + margin;
            case TextBlock block:
                return TextMeasure.Width(block.Text, block.FontSize, block.FontFamily, block.FontWeight) + margin;
            default:
                cell.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                return cell.DesiredSize.Width;
        }
    }

    private void Apply()
    {
        foreach (var grid in targets())
        {
            ApplyTo(grid);
        }

        WidthsChanged?.Invoke();
    }

    private void Save(int column)
    {
        userSized[column] = true;
        Store[key] = widths.Select((width, index) => userSized[index] ? width : 0).ToArray();
    }

    private MenuFlyout BuildMenu()
    {
        var menu = new MenuFlyout();
        var fit = new MenuFlyoutItem { Text = "Size all columns to fit" };
        fit.Click += (_, _) =>
        {
            Array.Clear(userSized);
            Store.Remove(key);
            Array.Clear(narrowSince);
            Fit(resizable, growOnly: false);
            lastFit = Environment.TickCount64;
        };
        var reset = new MenuFlyoutItem { Text = "Reset column widths" };
        reset.Click += (_, _) =>
        {
            Store.Remove(key);
            Array.Clear(userSized);
            lastFit = -1;
            Array.Clear(narrowSince);
            Array.Copy(defaults, widths, widths.Length);
            ContentChanged();
            Apply();
        };
        menu.Items.Add(fit);
        menu.Items.Add(reset);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(new MenuFlyoutItem { Text = "Drag a column edge to resize; double-click it to fit", IsEnabled = false });
        return menu;
    }

    private void GripPressed(object sender, PointerRoutedEventArgs args)
    {
        var grip = (ColumnGrip)sender;
        var point = args.GetCurrentPoint(null);
        if (!point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        args.Handled = true;
        var now = Environment.TickCount64;
        if (lastPressed == grip && now - lastPress < 450)
        {
            lastPressed = null;
            Fit([grip.Column], growOnly: false);
            userSized[grip.Column] = false;
            narrowSince[grip.Column] = 0;
            Store[key] = widths.Select((width, index) => userSized[index] ? width : 0).ToArray();
            return;
        }

        lastPressed = grip;
        lastPress = now;
        EndDrag();
        if (grip.XamlRoot?.Content is not UIElement root)
        {
            return;
        }

        // Track at the window root, including handled events: enclosing scroll viewers take pointer capture
        // from the grip as soon as it is pressed, so grip-level move events stop arriving.
        dragging = grip;
        dragRoot = root;
        dragStartX = point.Position.X;
        dragStartWidth = widths[grip.Column];
        root.AddHandler(UIElement.PointerMovedEvent, rootMoved, true);
        root.AddHandler(UIElement.PointerReleasedEvent, rootReleased, true);
        grip.CapturePointer(args.Pointer);
        grip.SetActive(true);
    }

    private void DragMoved(object sender, PointerRoutedEventArgs args)
    {
        if (dragging is null)
        {
            return;
        }

        var point = args.GetCurrentPoint(null);
        if (!point.Properties.IsLeftButtonPressed)
        {
            FinishDrag();
            return;
        }

        var width = Math.Max(MinimumWidth, Math.Round(dragStartWidth + point.Position.X - dragStartX));
        if (width != widths[dragging.Column])
        {
            widths[dragging.Column] = width;
            Apply();
        }
    }

    private void DragReleased(object sender, PointerRoutedEventArgs args)
    {
        if (dragging is not null)
        {
            dragging.ReleasePointerCapture(args.Pointer);
            FinishDrag();
        }
    }

    private void FinishDrag()
    {
        if (dragging is not null && widths[dragging.Column] != dragStartWidth)
        {
            Save(dragging.Column);
        }

        EndDrag();
    }

    private void EndDrag()
    {
        dragRoot?.RemoveHandler(UIElement.PointerMovedEvent, rootMoved);
        dragRoot?.RemoveHandler(UIElement.PointerReleasedEvent, rootReleased);
        dragRoot = null;
        dragging?.SetActive(false);
        dragging = null;
    }
}

/// <summary>Resize handle on a header column's right edge, with a visible divider so it is discoverable.</summary>
public sealed partial class ColumnGrip : Grid
{
    public const double GripWidth = 8;
    private static readonly Brush Idle = ThemePalette.Brush(ThemePalette.HoverSurface);
    private static readonly Brush Hot = ThemePalette.Brush(ThemePalette.DefaultAccent);
    private readonly Rectangle line;
    private bool active;

    public ColumnGrip(int column)
    {
        Column = column;
        Width = GripWidth;
        HorizontalAlignment = HorizontalAlignment.Right;
        Background = ThemePalette.Brush(Microsoft.UI.Colors.Transparent);
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
        ToolTipService.SetToolTip(this, "Drag to resize, double-click to fit");
        line = new Rectangle { Width = 1, Height = 14, Fill = Idle, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        Children.Add(line);
        Canvas.SetZIndex(this, 10);
        PointerEntered += (_, _) => line.Fill = Hot;
        PointerExited += (_, _) => line.Fill = active ? Hot : Idle;
    }

    public int Column { get; }

    public void SetActive(bool value)
    {
        active = value;
        line.Fill = value ? Hot : Idle;
        line.Height = value ? double.NaN : 14;
        line.VerticalAlignment = value ? VerticalAlignment.Stretch : VerticalAlignment.Center;
    }
}

/// <summary>Off-tree text measurement for fitting columns. Consolas is monospaced, so its widths are computed per character.</summary>
public static class TextMeasure
{
    private static readonly Dictionary<(double Size, string Family, ushort Weight), TextBlock> Blocks = [];
    private static readonly Dictionary<(double Size, string Family, ushort Weight, string Text), double> Cache = [];

    public static double Width(string text, double fontSize, FontFamily? family = null, FontWeight? weight = null)
    {
        if (text.Length == 0)
        {
            return 0;
        }

        var familyName = family?.Source ?? "";
        var weightValue = (weight ?? FontWeights.Normal).Weight;
        if (familyName == "Consolas")
        {
            return Measure(fontSize, familyName, weightValue, "0", family) * text.Length;
        }

        return Measure(fontSize, familyName, weightValue, text, family);
    }

    private static double Measure(double fontSize, string familyName, ushort weightValue, string text, FontFamily? family)
    {
        var cacheKey = (fontSize, familyName, weightValue, text);
        if (Cache.TryGetValue(cacheKey, out var width))
        {
            return width;
        }

        if (!Blocks.TryGetValue((fontSize, familyName, weightValue), out var block))
        {
            block = new TextBlock { FontSize = fontSize, FontWeight = new FontWeight { Weight = weightValue } };
            if (family is not null)
            {
                block.FontFamily = family;
            }

            Blocks[(fontSize, familyName, weightValue)] = block;
        }

        block.Text = text;
        block.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        width = block.DesiredSize.Width;
        if (Cache.Count > 20_000)
        {
            Cache.Clear();
        }

        Cache[cacheKey] = width;
        return width;
    }
}
