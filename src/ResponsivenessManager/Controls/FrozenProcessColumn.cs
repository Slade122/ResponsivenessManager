using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace ResponsivenessManager.Controls;

/// <summary>Keeps the process identity visible inside the horizontally scrolling table.</summary>
public sealed class FrozenProcessColumn : Grid
{
    private readonly TranslateTransform translation = new();
    private ScrollViewer? scroller;
    private ListViewItem? container;
    private long selectionToken;
    private bool pointerOver;

    public FrozenProcessColumn()
    {
        RenderTransform = translation;
        // Cover the table inset and scrolling resize grips without shifting the identity text.
        Margin = new Thickness(-12, 0, 0, 0);
        Padding = new Thickness(12, 0, 0, 0);
        Canvas.SetZIndex(this, 20);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        for (DependencyObject? parent = VisualTreeHelper.GetParent(this); parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is ListViewItem item) container = item;
            if (parent is ScrollViewer { Name: "ProcessHorizontalScroll" } scroll)
            {
                scroller = scroll;
                break;
            }
        }
        if (scroller is not null)
        {
            scroller.ViewChanged += OnViewChanged;
            translation.X = scroller.HorizontalOffset;
        }
        if (container is not null)
        {
            selectionToken = container.RegisterPropertyChangedCallback(ListViewItem.IsSelectedProperty, (_, _) => Paint());
            container.PointerEntered += OnPointerEntered;
            container.PointerExited += OnPointerExited;
        }
        Paint();
    }

    private void OnViewChanged(object? sender, ScrollViewerViewChangedEventArgs e) =>
        translation.X = scroller?.HorizontalOffset ?? 0;

    private void OnPointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        pointerOver = true;
        Paint();
    }

    private void OnPointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        pointerOver = false;
        Paint();
    }

    private void Paint() => Background = (Brush)Application.Current.Resources[
        container?.IsSelected == true ? "FrozenSelectionBrush" : pointerOver ? "FrozenHoverBrush" : "PanelBrush"];

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (scroller is not null) scroller.ViewChanged -= OnViewChanged;
        if (container is not null)
        {
            container.UnregisterPropertyChangedCallback(ListViewItem.IsSelectedProperty, selectionToken);
            container.PointerEntered -= OnPointerEntered;
            container.PointerExited -= OnPointerExited;
        }
        scroller = null;
        container = null;
        pointerOver = false;
    }
}
