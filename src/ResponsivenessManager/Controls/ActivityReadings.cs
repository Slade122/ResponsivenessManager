using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using ResponsivenessManager.Services;

namespace ResponsivenessManager.Controls;

internal static class ActivityReadings
{
    public const double WideWidth = 260;
    public static double WidthFor(double availableWidth) => availableWidth >= 760 ? WideWidth : 0;

    public static Grid Row(FrameworkElement main, FrameworkElement readings, bool inset = true)
    {
        var row = new ActivityReadingRow();
        if (inset) readings = Surface(readings);
        Grid.SetColumn(readings, 1);
        row.Children.Add(main);
        row.Children.Add(readings);
        return row;
    }

    public static Border Surface(FrameworkElement child) => new()
    {
        Style = (Style)Application.Current.Resources["ActivityReadingsSurfaceStyle"], Child = child
    };

    public static TextBlock Label(string text = "") => new()
    {
        Style = (Style)Application.Current.Resources["ActivityReadingLabelStyle"], FontSize = Ui.FontSize(11), Text = text
    };

    public static TextBlock Caption(string text)
    {
        var caption = Label(text);
        caption.FontWeight = FontWeights.SemiBold;
        return caption;
    }

    public static TextBlock Value(string text = "") => new()
    {
        Style = (Style)Application.Current.Resources["ActivityReadingValueStyle"], FontSize = Ui.FontSize(13), Text = text
    };

    public static Grid Metric(string label, TextBlock value)
    {
        var line = new Grid { ColumnSpacing = 8 };
        line.ColumnDefinitions.Add(new ColumnDefinition());
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MaxWidth = 144 });
        var name = Label(label);
        name.VerticalAlignment = VerticalAlignment.Center;
        value.TextAlignment = TextAlignment.Right;
        Grid.SetColumn(value, 1);
        line.Children.Add(name);
        line.Children.Add(value);
        return line;
    }
}

public sealed partial class ActivityReadingRow : Grid
{
    public ActivityReadingRow()
    {
        ColumnDefinitions.Add(new ColumnDefinition());
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ActivityReadings.WideWidth) });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        ColumnSpacing = 16;
        SizeChanged += (_, e) =>
        {
            if (Children.Count != 2 || Children[1] is not FrameworkElement readings ||
                e.NewSize.Width == e.PreviousSize.Width) return;
            var width = ActivityReadings.WidthFor(e.NewSize.Width);
            ColumnDefinitions[1].Width = new GridLength(width);
            ColumnSpacing = width > 0 ? 16 : 0;
            RowSpacing = width > 0 ? 0 : 6;
            SetColumn(readings, width > 0 ? 1 : 0);
            SetRow(readings, width > 0 ? 0 : 1);
        };
    }
}
