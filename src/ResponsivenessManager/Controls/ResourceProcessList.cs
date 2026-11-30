using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using ResponsivenessManager.Core;
using ResponsivenessManager.ViewModels;

namespace ResponsivenessManager.Controls;

internal sealed partial class ResourceProcessList : Grid
{
    private const double IconSize = 28;
    private const double LineHeight = IconSize + 4;
    private const double Gap = 2;
    private readonly ObservableCollection<int> slots = [];
    private readonly Dictionary<Row, int> realized = [];
    private readonly ItemsRepeater repeater;
    private readonly TextBlock empty;
    private readonly Func<ProcessRow, ImageSource?> icon;
    private readonly Func<ProcessRow, double> usage;
    private readonly Func<double, string> format;
    private readonly Brush accent;
    private readonly Brush selectionAccent;
    private readonly Action<ProcessRow>? activate;
    private IReadOnlyList<ProcessRow> rows = [];
    private IReadOnlyList<ProcessRow> recentRows = [];
    private (int Pid, long Created)? selected;
    private double peak;
    private int capacity;

    public ResourceProcessList(string id, Brush accent, Func<ProcessRow, double> usage,
        Func<double, string> format, Func<ProcessRow, ImageSource?> icon, Action<ProcessRow>? activate = null,
        Brush? selectionAccent = null)
    {
        this.accent = accent;
        this.selectionAccent = selectionAccent ?? accent;
        this.usage = usage;
        this.format = format;
        this.icon = icon;
        this.activate = activate;
        AutomationProperties.SetAutomationId(this, id);
        repeater = new ItemsRepeater
        {
            ItemsSource = slots, ItemTemplate = new RowFactory(this), Layout = new StackLayout { Spacing = Gap },
            Visibility = Visibility.Collapsed,
        };
        repeater.ElementPrepared += (_, args) =>
        {
            var row = (Row)args.Element;
            realized[row] = args.Index;
            Fill(row, args.Index);
        };
        repeater.ElementClearing += (_, args) => realized.Remove((Row)args.Element);
        empty = ActivityReadings.Label("Waiting for process samples");
        Children.Add(repeater);
        Children.Add(empty);
    }

    public void SetRows(IReadOnlyList<ProcessRow> source, string emptyMessage, (int Pid, long Created)? selection = null,
        IReadOnlyList<ProcessRow>? recent = null)
    {
        rows = source;
        recentRows = recent ?? [];
        selected = selection;
        peak = rows.Count == 0 ? 0 : usage(rows[0]);
        if (empty.Text != emptyMessage) empty.Text = emptyMessage;
        UpdateVisibleRows();
    }

    public void SetAvailableHeight(double height)
    {
        var count = (int)Math.Max(0, Math.Floor((height + Gap) / (LineHeight + Gap)));
        if (count == capacity) return;
        capacity = count;
        UpdateVisibleRows();
    }

    private void UpdateVisibleRows()
    {
        var count = Math.Min(capacity, rows.Count + recentRows.Count);
        while (slots.Count > count) slots.RemoveAt(slots.Count - 1);
        while (slots.Count < count) slots.Add(slots.Count);
        foreach (var (row, index) in realized)
            if (index < count) Fill(row, index);
        empty.Visibility = capacity > 0 && count == 0 ? Visibility.Visible : Visibility.Collapsed;
        repeater.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    public void RefreshRowIcons()
    {
        foreach (var (row, index) in realized)
            if (index < slots.Count) row.SetIcon(icon(ProcessAt(index)));
    }

    private ProcessRow ProcessAt(int index) => index < rows.Count ? rows[index] : recentRows[index - rows.Count];

    private void Fill(Row row, int index)
    {
        if (index >= slots.Count) return;
        var process = ProcessAt(index);
        var recent = index >= rows.Count;
        var current = recent ? 0 : usage(process);
        row.Update(process, recent ? "Recent" : format(current), peak > 0 ? current / peak : 0,
            selected == (process.ProcessId, process.CreateTime), recent, icon(process));
    }

    private sealed partial class Row : Grid
    {
        private readonly TextBlock name = ActivityReadings.Label();
        private readonly TextBlock value = ActivityReadings.Label();
        private readonly ColumnDefinition used = new();
        private readonly ColumnDefinition unused = new();
        private readonly FontIcon fallback = new() { Glyph = "\uE737", FontSize = 20, Foreground = HeatBrushes.Label };
        private readonly Image image = new() { Width = IconSize, Height = IconSize };
        private readonly Border marker;
        private readonly Brush selectionAccent;
        private readonly Brush selectionBackground = (Brush)Application.Current.Resources["FrozenSelectionBrush"];
        private readonly Brush outlineBrush = (Brush)Application.Current.Resources["GridLineBrush"];
        private readonly Button? button;
        private (int Pid, long Created) identity;
        private bool wasRecent;
        private int progress = -1;
        private string? accessibleName;

        public Row(ResourceProcessList owner)
        {
            Height = LineHeight;
            selectionAccent = owner.selectionAccent;
            var content = new Grid { ColumnSpacing = 8 };
            content.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            content.ColumnDefinitions.Add(new());
            var picture = new Grid { Width = IconSize, Height = IconSize, VerticalAlignment = VerticalAlignment.Center, Children = { fallback, image } };
            AutomationProperties.SetAccessibilityView(picture, AccessibilityView.Raw);
            marker = new Border
            {
                Child = picture, Padding = new(2, 0, 0, 0), BorderThickness = new(2, 0, 0, 0),
                BorderBrush = HeatBrushes.Transparent,
            };
            content.Children.Add(marker);

            var details = new Grid { RowSpacing = 2, VerticalAlignment = VerticalAlignment.Center };
            details.RowDefinitions.Add(new() { Height = GridLength.Auto });
            details.RowDefinitions.Add(new() { Height = GridLength.Auto });
            details.ColumnDefinitions.Add(new());
            details.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            details.ColumnSpacing = 7;
            name.TextWrapping = TextWrapping.NoWrap;
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            value.Foreground = HeatBrushes.Neutral;
            value.TextWrapping = TextWrapping.NoWrap;
            Typography.SetNumeralAlignment(value, FontNumeralAlignment.Tabular);
            SetColumn(value, 1);
            details.Children.Add(name);
            details.Children.Add(value);

            var track = new Grid { Height = 3, Background = outlineBrush };
            track.ColumnDefinitions.Add(used);
            track.ColumnDefinitions.Add(unused);
            track.Children.Add(new Border { Background = owner.accent });
            SetRow(track, 1);
            SetColumnSpan(track, 2);
            details.Children.Add(track);
            SetColumn(details, 1);
            content.Children.Add(details);

            if (owner.activate is { } activate)
            {
                button = new Button
                {
                    Content = content, Padding = new(0), BorderThickness = new(0), CornerRadius = new(3),
                    MinHeight = 0,
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Background = HeatBrushes.Transparent,
                };
                button.Click += (_, _) =>
                {
                    if (owner.realized.TryGetValue(this, out var index) && index < owner.rows.Count)
                        activate(owner.rows[index]);
                };
                Children.Add(button);
            }
            else Children.Add(content);
        }

        public void Update(ProcessRow process, string text, double ratio, bool selected, bool recent, ImageSource? source)
        {
            if (identity != (process.ProcessId, process.CreateTime) || wasRecent != recent)
            {
                identity = (process.ProcessId, process.CreateTime);
                wasRecent = recent;
                var tip = $"{process.Name} (PID {process.ProcessId})" + (recent ? " — activity observed in the last minute." : "");
                ToolTipService.SetToolTip(this, tip);
                if (button is not null) ToolTipService.SetToolTip(button, tip);
                value.Foreground = recent ? HeatBrushes.Label : HeatBrushes.Neutral;
                if (button is not null)
                {
                    button.IsEnabled = !recent;
                    AutomationProperties.SetAutomationId(button, $"{process.ProcessId}:{process.CreateTime}");
                }
            }
            if (name.Text != process.Name) name.Text = process.Name;
            if (value.Text != text) value.Text = text;
            var accessible = $"{process.Name}, {text}" + (selected ? ", overlay selected" : "");
            if (button is not null && accessibleName != accessible)
            {
                AutomationProperties.SetName(button, accessible);
                accessibleName = accessible;
            }
            var outline = selected ? selectionAccent : HeatBrushes.Transparent;
            if (marker.BorderBrush != outline) marker.BorderBrush = outline;
            if (button is not null)
            {
                var background = selected ? selectionBackground : HeatBrushes.Transparent;
                if (button.Background != background) button.Background = background;
            }
            var percent = (int)Math.Round(Math.Clamp(ratio, 0, 1) * 100);
            if (percent != progress)
            {
                progress = percent;
                used.Width = new(percent, GridUnitType.Star);
                unused.Width = new(100 - percent, GridUnitType.Star);
            }
            SetIcon(source);
        }

        public void SetIcon(ImageSource? source)
        {
            if (ReferenceEquals(image.Source, source)) return;
            image.Source = source;
            fallback.Visibility = source is null ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private sealed partial class RowFactory(ResourceProcessList owner) : IElementFactory
    {
        private readonly Stack<Row> pool = [];
        public UIElement GetElement(ElementFactoryGetArgs args) => pool.TryPop(out var row) ? row : new Row(owner);
        public void RecycleElement(ElementFactoryRecycleArgs args) { if (args.Element is Row row) pool.Push(row); }
    }
}
