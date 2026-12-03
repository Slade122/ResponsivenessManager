using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using ResponsivenessManager.ViewModels;
using ResponsivenessManager.Services;
using Windows.Foundation;

namespace ResponsivenessManager.Controls;

/// <summary>One column: header, default width (0 = fit to content), cell text, sort key and optional heat brush.</summary>
public sealed record TableColumn(string Header, double Width, Func<object, string> Text, Func<object, IComparable?>? SortKey = null,
    Func<object, Brush?>? Foreground = null, bool AlignRight = true, string? ToolTip = null, double MinimumFitWidth = 0,
    Func<object, Brush?>? MarkerBrush = null, double MaximumFitWidth = double.PositiveInfinity)
{
    public static TableColumn Of<T>(string header, double width, Func<T, string> text, Func<T, IComparable?>? sortKey = null,
        Func<T, Brush?>? foreground = null, bool alignRight = true, string? toolTip = null, double minimumFitWidth = 0,
        Func<T, Brush?>? markerBrush = null, double maximumFitWidth = double.PositiveInfinity) =>
        new(header, width, row => text((T)row), sortKey is null ? null : row => sortKey((T)row),
            foreground is null ? null : row => foreground((T)row), alignRight, toolTip, minimumFitWidth,
            markerBrush is null ? null : row => markerBrush((T)row), maximumFitWidth);
}

/// <summary>
/// Virtualised, sortable table styled like the process list: compact headers, tabular numerals, 26 px rows.
/// Rows are matched by key so selection survives re-sorts; selectable tables toggle a check square on click.
/// </summary>
public sealed partial class DataTable : Grid
{
    private readonly double rowHeight;
    private readonly bool rowLines;
    private static readonly FontFamily CellFont = new("Segoe UI");
    private static readonly Brush HoverBrush = (Brush)Application.Current.Resources["FrozenHoverBrush"];

    private readonly IReadOnlyList<TableColumn> columns;
    private readonly Func<object, string> keyOf;
    private readonly bool selectable;
    private readonly bool singleSelection;
    private readonly int maximumRows;
    private readonly ObservableCollection<int> slots = [];
    private readonly Dictionary<Grid, int> realized = [];
    // Last values written to each row's cells: re-reading or re-writing XAML properties crosses WinRT for every cell
    // every tick, which dominated the Monitor tab's UI-thread cost. Rows are pooled, so this stays bounded.
    private readonly Dictionary<Grid, RowCache> written = [];
    private readonly List<Button> headerButtons = [];
    private readonly ItemsRepeater repeater;
    private readonly ScrollViewer scroller;
    private readonly ScrollViewer headerScroller;
    private readonly Grid header;
    private readonly ColumnSizer sizer;
    private readonly TextBlock emptyText;
    private readonly TextBlock limitText;
    private List<object> sourceRows = [];
    private List<object> rows = [];
    private int sortColumn;
    private bool sortDescending;
    private bool fitQueued;

    public DataTable(string id, IReadOnlyList<TableColumn> columns, Func<object, string> keyOf, int sortColumn, bool sortDescending,
        bool selectable = false, int maximumRows = 2000, bool singleSelection = false, double rowHeight = 26, bool rowLines = false)
    {
        this.columns = columns;
        this.keyOf = keyOf;
        this.selectable = selectable;
        this.singleSelection = singleSelection;
        this.rowHeight = rowHeight;
        this.rowLines = rowLines;
        this.maximumRows = maximumRows;
        this.sortColumn = sortColumn;
        this.sortDescending = sortDescending;
        Ui.ScaleChanged += (_, _) =>
        {
            foreach (var row in realized.Keys)
            {
                if (row.RowDefinitions.Count > 0) row.RowDefinitions[0].Height = new GridLength(Ui.RowHeight(this.rowHeight));
                if (double.IsFinite(row.Height)) row.Height = Ui.RowHeight(this.rowHeight);
                row.Padding = new Thickness(Ui.RowPadding(12), 0, Ui.RowPadding(28), 0);
            }
        };
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        header = CreateRowGrid();
        header.Padding = new Thickness(12, 2, 28, 4);
        header.BorderBrush = (Brush)Application.Current.Resources["GridLineBrush"];
        header.BorderThickness = new Thickness(0, 0, 0, 1);
        for (var index = 0; index < columns.Count; index++)
        {
            var column = columns[index];
            var button = new Button
            {
                Content = column.Header,
                Tag = index,
                Style = (Style)Application.Current.Resources["HeaderButtonStyle"],
                HorizontalContentAlignment = column.AlignRight ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            };
            if (column.ToolTip is { } tip)
            {
                ToolTipService.SetToolTip(button, tip);
            }

            button.Click += (sender, _) => Sort((int)((Button)sender).Tag);
            SetColumn(button, index + Offset);
            header.Children.Add(button);
            headerButtons.Add(button);
        }

        headerScroller = new ScrollViewer
        {
            Content = header,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollMode = ScrollMode.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        Children.Add(headerScroller);
        UpdateSortArrows();

        repeater = new ItemsRepeater { ItemsSource = slots, ItemTemplate = new RowFactory(this) };
        repeater.ElementPrepared += (_, args) =>
        {
            var element = (Grid)args.Element;
            realized[element] = args.Index;
            sizer?.ApplyTo(element);
            Fill(element, args.Index);
            if (args.Index >= 400) QueueVisibleFit();
        };
        repeater.ElementClearing += (_, args) => realized.Remove((Grid)args.Element);
        scroller = new ScrollViewer
        {
            Content = repeater,
            Padding = new Thickness(0, 0, 0, 6),
            HorizontalScrollMode = ScrollMode.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        scroller.ViewChanging += (_, args) => headerScroller.ChangeView(args.NextView.HorizontalOffset, null, null, true);
        scroller.ViewChanged += (_, _) => headerScroller.ChangeView(scroller.HorizontalOffset, null, null, true);
        scroller.SizeChanged += (_, _) => UpdateExtent();
        SetRow(scroller, 1);
        Children.Add(scroller);

        sizer = new ColumnSizer(id, header, Enumerable.Range(Offset, columns.Count), () => realized.Keys.Prepend(header), MeasureColumn, FillColumn());
        sizer.WidthsChanged += UpdateExtent;
        UpdateExtent();

        emptyText = new TextBlock
        {
            Style = (Style)Application.Current.Resources["EmptyStateStyle"],
            IsHitTestVisible = false,
        };
        SetRow(emptyText, 1);
        Children.Add(emptyText);
        limitText = new TextBlock
        {
            FontSize = ResponsivenessManager.Services.Ui.FontSize(11),
            Foreground = HeatBrushes.Label,
            Margin = new Thickness(12, 2, 12, 4),
            Visibility = Visibility.Collapsed
        };
        SetRow(limitText, 2);
        Children.Add(limitText);
    }

    private int Offset => selectable ? 1 : 0;

    /// <summary>Keys of checked rows (selectable tables only).</summary>
    public HashSet<string> Selected { get; } = [];

    public event Action? SelectionChanged;

    public event Action<object, UIElement, Point>? RowRightTapped;

    public event Action<object>? RowTapped;

    public event Action<int, bool>? SortChanged;

    /// <summary>Optional: rows for which this returns true sort above the rest (e.g. checked processes).</summary>
    public Func<object, bool>? PinToTop { get; set; }

    public string EmptyMessage { get; set; } = "Nothing to show.";
    public Func<object, string>? RowToolTip { get; set; }
    public Func<object, UIElement>? RowDetails { get; set; }

    public int Count => rows.Count;

    public bool MatchesSearch(object row, string query) =>
        columns.Any(column => column.Text(row).Contains(query, StringComparison.OrdinalIgnoreCase));

    public void SetRows(IEnumerable<object> source)
    {
        sourceRows = source.ToList();
        Refresh();
    }

    private void Refresh()
    {
        rows = Sorted(sourceRows);
        var total = rows.Count;
        if (rows.Count > maximumRows)
        {
            rows.RemoveRange(maximumRows, rows.Count - maximumRows);
        }

        while (slots.Count > rows.Count)
        {
            slots.RemoveAt(slots.Count - 1);
        }

        while (slots.Count < rows.Count)
        {
            slots.Add(slots.Count);
        }

        foreach (var (element, index) in realized)
        {
            Fill(element, index);
        }

        if (rows.Count > 0)
        {
            sizer.ContentChanged();
        }

        emptyText.Text = rows.Count == 0 ? EmptyMessage : "";
        emptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        limitText.Text = total > rows.Count ? $"Showing {rows.Count:N0} of {total:N0}" : "";
        limitText.Visibility = total > rows.Count ? Visibility.Visible : Visibility.Collapsed;
    }

    public void ClearSelection()
    {
        if (Selected.Count > 0)
        {
            Selected.Clear();
            Refresh();
            SelectionChanged?.Invoke();
        }
    }

    public void SelectRow(object row)
    {
        if (singleSelection)
        {
            var collapse = RowDetails is not null && Selected.Contains(keyOf(row));
            Selected.Clear();
            if (!collapse) Selected.Add(keyOf(row));
            if (RowDetails is null) foreach (var element in realized.Keys) Paint(element);
            else Refresh();
        }
        RowTapped?.Invoke(row);
    }

    /// <summary>Replaces the checked keys without raising <see cref="SelectionChanged"/> (used to mirror selection between tables).</summary>
    public void SetSelected(IEnumerable<string> keys)
    {
        Selected.Clear();
        Selected.UnionWith(keys);
        Refresh();
    }

    /// <summary>"Header value" pairs for clipboard copies.</summary>
    public string Describe(object row) =>
        string.Join("  ", columns.Select(column => (column.Header, Value: column.Text(row)))
            .Where(pair => pair.Value.Length > 0).Select(pair => $"{pair.Header} {pair.Value}"));

    public void SetSortAscending()
    {
        sortDescending = false;
        UpdateSortArrows();
    }

    private void QueueVisibleFit()
    {
        if (fitQueued) return;
        fitQueued = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            fitQueued = false;
            if (rows.Count > 0) sizer.ContentChanged();
        });
    }

    /// <summary>Widest cell text over the first rows and currently visible rows (plus the 4 px cell margins).</summary>
    private double MeasureColumn(int gridColumn)
    {
        var index = gridColumn - Offset;
        if (index < 0 || index >= columns.Count)
        {
            return 0;
        }

        var column = columns[index];
        var font = column.AlignRight ? CellFont : null;
        var widest = 0.0;
        foreach (var row in rows.Take(400))
        {
            widest = Math.Max(widest, TextMeasure.Width(column.Text(row), 13, font));
        }

        foreach (var rowIndex in realized.Values)
        {
            if (rowIndex >= 400 && rowIndex < rows.Count)
                widest = Math.Max(widest, TextMeasure.Width(column.Text(rows[rowIndex]), 13, font));
        }

        return Math.Min(column.MaximumFitWidth, Math.Max(column.MinimumFitWidth, widest + 8 + (column.MarkerBrush is not null ? 12 : 0)));
    }

    private void UpdateExtent()
    {
        var padding = header.Padding.Left + header.Padding.Right;
        var viewport = scroller.ViewportWidth > 0 ? scroller.ViewportWidth : scroller.ActualWidth;
        sizer.SetAvailableWidth(viewport > 0 ? viewport - padding : 0);
        var width = Math.Max(sizer.Total + padding, viewport);
        header.Width = width;
        repeater.Width = width;
    }

    // The primary name/description column (declared width 0, left-aligned) stretches to fill unused width;
    // falls back to the first left-aligned column so sparse tables still span the viewport instead of packing left.
    private int FillColumn()
    {
        for (var index = 0; index < columns.Count; index++)
        {
            if (columns[index].Width == 0 && !columns[index].AlignRight)
            {
                return index + Offset;
            }
        }

        for (var index = 0; index < columns.Count; index++)
        {
            if (!columns[index].AlignRight)
            {
                return index + Offset;
            }
        }

        return -1;
    }

    private List<object> Sorted(IEnumerable<object> source)
    {
        var key = columns[sortColumn].SortKey ?? (row => columns[sortColumn].Text(row));
        var pin = PinToTop;
        var entries = new List<SortEntry>(source.TryGetNonEnumeratedCount(out var count) ? count : 0);
        foreach (var row in source)
        {
            entries.Add(new SortEntry(row, key(row), keyOf(row), pin?.Invoke(row) ?? false, entries.Count));
        }
        entries.Sort(sortDescending ? RowOrder.Descending : RowOrder.Ascending);
        return entries.Select(entry => entry.Row).ToList();
    }

    private void Sort(int column)
    {
        sortDescending = column == sortColumn ? !sortDescending : columns[column].AlignRight;
        sortColumn = column;
        UpdateSortArrows();
        Refresh();
        SortChanged?.Invoke(sortColumn, sortDescending);
    }

    private void UpdateSortArrows()
    {
        for (var index = 0; index < headerButtons.Count; index++)
        {
            var sorted = index == sortColumn;
            headerButtons[index].Content = sorted
                ? $"{columns[index].Header} {(sortDescending ? "\u25BE" : "\u25B4")}"
                : columns[index].Header;
            headerButtons[index].Foreground = sorted ? HeatBrushes.Neutral : HeatBrushes.Label;
            headerButtons[index].FontWeight = sorted ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(headerButtons[index],
                sorted ? $"Sorted {(sortDescending ? "descending" : "ascending")}. Activate to reverse."
                    : "Activate to sort this column.");
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => singleSelection ? new FrameworkElementAutomationPeer(this) : base.OnCreateAutomationPeer();

    private Grid CreateRowGrid(bool interactive = false)
    {
        Grid grid = interactive && singleSelection ? new InvokableRow(this) : new Grid();
        if (selectable)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
        }

        foreach (var column in columns)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(column.Width > 0 ? column.Width : 200) });
        }

        return grid;
    }

    private Grid CreateRow()
    {
        var grid = CreateRowGrid(true);
        grid.Height = Ui.RowHeight(rowHeight);
        if (rowLines)
        {
            grid.BorderBrush = (Brush)Application.Current.Resources["GridLineBrush"];
            grid.BorderThickness = new Thickness(0, 0, 0, 1);
        }
        if (RowDetails is not null)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(Ui.RowHeight(rowHeight)) });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }
        grid.Padding = new Thickness(Ui.RowPadding(12), 0, Ui.RowPadding(28), 0);
        grid.Background = HeatBrushes.Transparent;
        if (selectable)
        {
            grid.Children.Add(new Border
            {
                Width = 10,
                Height = 10,
                BorderThickness = new Thickness(1),
                BorderBrush = HeatBrushes.Label,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }

        for (var index = 0; index < columns.Count; index++)
        {
            var text = new TextBlock
            {
                FontSize = ResponsivenessManager.Services.Ui.FontSize(13),
                FontFamily = columns[index].AlignRight ? CellFont : FontFamily.XamlAutoFontFamily,
                HorizontalAlignment = columns[index].AlignRight ? HorizontalAlignment.Right : HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(4, 0, 4, 0),
            };
            Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(text, Microsoft.UI.Xaml.FontNumeralAlignment.Tabular);
            SetColumn(text, index + Offset);
            grid.Children.Add(text);
        }

        if (RowDetails is not null)
        {
            var details = new Border();
            SetRow(details, 1);
            SetColumnSpan(details, columns.Count + Offset);
            details.Tapped += (_, args) => args.Handled = true;
            grid.Children.Add(details);
            CacheOf(grid).Details = details;
        }

        grid.PointerEntered += (sender, _) =>
        {
            var row = (Grid)sender;
            if (!IsSelected(row))
            {
                row.Background = HoverBrush;
                CacheOf(row).Selected = null;
            }
        };
        grid.PointerExited += (sender, _) => Paint((Grid)sender);
        grid.Tapped += (sender, _) => Toggle((Grid)sender);
        grid.RightTapped += (sender, args) =>
        {
            if (RowAt((Grid)sender) is { } row)
            {
                RowRightTapped?.Invoke(row, (UIElement)sender, args.GetPosition((UIElement)sender));
                args.Handled = true;
            }
        };
        return grid;
    }


    private object? RowAt(Grid element) =>
        realized.TryGetValue(element, out var index) && index < rows.Count ? rows[index] : null;

    private bool IsSelected(Grid element) => (selectable || singleSelection) && RowAt(element) is { } row && Selected.Contains(keyOf(row));

    private void Toggle(Grid element)
    {
        if (RowAt(element) is { } tapped)
        {
            if (singleSelection)
            {
                var collapse = RowDetails is not null && Selected.Contains(keyOf(tapped));
                Selected.Clear();
                if (!collapse) Selected.Add(keyOf(tapped));
                if (RowDetails is null) foreach (var realizedRow in realized.Keys) Paint(realizedRow);
                else Refresh();
            }
            RowTapped?.Invoke(tapped);
        }
        if (!selectable || RowAt(element) is not { } row)
        {
            return;
        }

        var key = keyOf(row);
        if (!Selected.Remove(key))
        {
            Selected.Add(key);
        }

        Refresh();
        SelectionChanged?.Invoke();
    }

    private void Paint(Grid element)
    {
        var selected = IsSelected(element);
        var cache = CacheOf(element);
        if (cache.Selected == selected)
        {
            return;
        }

        cache.Selected = selected;
        element.Background = selected ? HeatBrushes.TargetRow : HeatBrushes.Transparent;
        if (selectable && element.Children[0] is Border check)
        {
            check.Background = selected ? HeatBrushes.Neutral : HeatBrushes.Transparent;
        }
    }

    private RowCache CacheOf(Grid element)
    {
        if (!written.TryGetValue(element, out var cache))
        {
            cache = new RowCache(columns.Count, columns.Any(column => column.MarkerBrush is not null));
            written[element] = cache;
        }

        return cache;
    }

    private void Fill(Grid element, int index)
    {
        if (index >= rows.Count)
        {
            return;
        }

        var row = rows[index];
        var cache = CacheOf(element);
        if (RowToolTip is { } describe && describe(row) is { } tip && cache.ToolTip != tip)
        {
            ToolTipService.SetToolTip(element, tip);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(element.Children[Offset], tip);
            cache.ToolTip = tip;
        }
        for (var column = 0; column < columns.Count; column++)
        {
            var value = columns[column].Text(row);
            var brush = columns[column].Foreground?.Invoke(row) ?? HeatBrushes.Neutral;
            if (columns[column].MarkerBrush is { } marker)
                FillMarker(element, cache, column, marker(row), value);
            if (cache.Text[column] == value && ReferenceEquals(cache.Brush[column], brush))
            {
                continue;
            }

            var text = (TextBlock)element.Children[column + Offset];
            if (cache.Text[column] != value)
            {
                text.Text = value;
                cache.Text[column] = value;
                var gridColumn = column + Offset;
                if (sizer is not null && sizer.IsAutomatic(gridColumn) && value.Length * 26 + 16 > sizer[gridColumn])
                {
                    sizer.OfferContentWidth(gridColumn,
                        Math.Min(columns[column].MaximumFitWidth,
                            TextMeasure.Width(value, 13, columns[column].AlignRight ? CellFont : null) + 8 +
                            (columns[column].MarkerBrush is not null ? 12 : 0)));
                }
            }

            if (!ReferenceEquals(cache.Brush[column], brush))
            {
                text.Foreground = brush;
                cache.Brush[column] = brush;
            }
        }

        if (cache.Details is { } details)
        {
            var expanded = Selected.Contains(keyOf(row));
            if (expanded && !ReferenceEquals(cache.DetailsRow, row))
            {
                details.Child = RowDetails!(row);
                cache.DetailsRow = row;
            }
            else if (!expanded && cache.DetailsRow is not null)
            {
                details.Child = null;
                cache.DetailsRow = null;
            }
            details.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            element.Height = expanded ? double.NaN : Ui.RowHeight(rowHeight);
        }
        Paint(element);
    }

    private void FillMarker(Grid element, RowCache cache, int column, Brush? brush, string value)
    {
        var marker = cache.Markers[column];
        var text = (TextBlock)element.Children[column + Offset];
        if (brush is null)
        {
            if (marker is not null && cache.MarkerBrushes[column] is not null)
            {
                marker.Visibility = Visibility.Collapsed;
                text.Margin = new Thickness(4, 0, 4, 0);
                cache.MarkerBrushes[column] = null;
            }
            return;
        }
        if (marker is null)
        {
            marker = new Border
            {
                Width = 6, Height = 6, CornerRadius = new CornerRadius(3),
                HorizontalAlignment = columns[column].AlignRight ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false,
            };
            SetColumn(marker, column + Offset);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAccessibilityView(marker, AccessibilityView.Raw);
            element.Children.Add(marker);
            cache.Markers[column] = marker;
        }
        if (!ReferenceEquals(cache.MarkerBrushes[column], brush) || cache.Text[column] != value)
        {
            marker.Background = brush;
            marker.Visibility = Visibility.Visible;
            marker.Margin = columns[column].AlignRight
                ? new Thickness(0, 0, TextMeasure.Width(value, 13, CellFont) + 10, 0)
                : new Thickness(4, 0, 0, 0);
            text.Margin = new Thickness(columns[column].AlignRight ? 4 : 16, 0, 4, 0);
            cache.MarkerBrushes[column] = brush;
        }
    }

    private sealed class RowCache(int columns, bool markers)
    {
        public string?[] Text { get; } = new string?[columns];
        public Brush?[] Brush { get; } = new Brush?[columns];
        public bool? Selected { get; set; }
        public string? ToolTip { get; set; }
        public Border? Details { get; set; }
        public object? DetailsRow { get; set; }
        public Border?[] Markers { get; } = markers ? new Border?[columns] : [];
        public Brush?[] MarkerBrushes { get; } = markers ? new Brush?[columns] : [];
    }

    private sealed partial class InvokableRow(DataTable table) : Grid
    {
        protected override AutomationPeer OnCreateAutomationPeer() => new RowPeer(this, table);
    }

    private sealed partial class RowPeer(InvokableRow row, DataTable table) : FrameworkElementAutomationPeer(row), IInvokeProvider
    {
        protected override string GetClassNameCore() => "DataTableRow";
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.DataItem;
        protected override string GetNameCore() => table.RowAt(row) is { } item ? table.Describe(item) : "";
        protected override string GetAutomationIdCore() => table.RowAt(row) is { } item ? table.keyOf(item) : "";
        protected override object GetPatternCore(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.Invoke ? this : base.GetPatternCore(patternInterface);
        public void Invoke()
        {
            var item = table.RowAt(row) ?? throw new InvalidOperationException("This row is no longer available.");
            if (!row.DispatcherQueue.TryEnqueue(() => table.SelectRow(item)))
                throw new InvalidOperationException("The table is no longer accepting input.");
        }
    }

    private sealed partial class RowFactory(DataTable owner) : IElementFactory
    {
        private readonly Stack<Grid> pool = new();

        public UIElement GetElement(ElementFactoryGetArgs args) => pool.Count > 0 ? pool.Pop() : owner.CreateRow();

        public void RecycleElement(ElementFactoryRecycleArgs args)
        {
            if (args.Element is Grid grid)
            {
                pool.Push(grid);
            }
        }
    }

    private readonly record struct SortEntry(object Row, IComparable? Key, string Identity, bool Pinned, int Index);

    private sealed class RowOrder(bool descending) : IComparer<SortEntry>
    {
        public static readonly RowOrder Ascending = new(false);
        public static readonly RowOrder Descending = new(true);

        public int Compare(SortEntry x, SortEntry y)
        {
            var result = y.Pinned.CompareTo(x.Pinned);
            if (result != 0) return result;
            result = (x.Key is null).CompareTo(y.Key is null);
            if (result != 0) return result;
            result = descending ? CompareKeys(y.Key, x.Key) : CompareKeys(x.Key, y.Key);
            if (result != 0) return result;
            result = StringComparer.Ordinal.Compare(x.Identity, y.Identity);
            return result != 0 ? result : x.Index.CompareTo(y.Index);
        }

        private static int CompareKeys(IComparable? x, IComparable? y) =>
            x is null ? 0 : x is string a && y is string b
                ? StringComparer.OrdinalIgnoreCase.Compare(a, b)
                : x.CompareTo(y);
    }
}
