using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Hardware;

namespace ResponsivenessManager.ViewModels;

public sealed class HardwareItem : Observable
{
    private string category = "";
    private string name = "";
    private string summary = "";
    private string headline = "";
    private SolidColorBrush dotBrush = HeatBrushes.Stale;
    private SolidColorBrush headlineBrush = HeatBrushes.Label;
    private Visibility headlineVisibility = Visibility.Collapsed;

    public HardwareItem(HardwareComponent component)
    {
        Id = component.Id;
        Update(component);
    }

    public string Id { get; }

    public HardwareComponent Component { get; private set; } = null!;

    public string Category { get => category; private set => Set(ref category, value); }

    public string Name { get => name; private set => Set(ref name, value); }

    public string Summary { get => summary; private set => Set(ref summary, value); }

    public string Headline { get => headline; private set => Set(ref headline, value); }

    public Visibility HeadlineVisibility { get => headlineVisibility; private set => Set(ref headlineVisibility, value); }

    public SolidColorBrush DotBrush { get => dotBrush; private set => Set(ref dotBrush, value); }

    public SolidColorBrush HeadlineBrush { get => headlineBrush; private set => Set(ref headlineBrush, value); }

    public override string ToString() => Name;

    public void Update(HardwareComponent component)
    {
        Component = component;
        Category = component.Category;
        Name = component.Name;
        Summary = component.Summary;
        Headline = component.Headline ?? "";
        DotBrush = HeatBrushes.ForLevel(component.Level);
        HeadlineVisibility = Headline.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        HeadlineBrush = HeatBrushes.ForLevel(Heat.LevelOf(component.Severity));
    }
}

public sealed class HardwareReadingItem : Observable
{
    private string now = "";
    private string minimum = "";
    private string average = "";
    private string maximum = "";
    private SolidColorBrush brush = HeatBrushes.Neutral;
    private PointCollection spark = new();
    private PointCollection sparkFill = new();
    private string sparkTip = "";

    public HardwareReadingItem(string name) => Name = name;

    public string Name { get; }

    public string Now { get => now; private set => Set(ref now, value); }

    public string Minimum { get => minimum; private set => Set(ref minimum, value); }

    public string Average { get => average; private set => Set(ref average, value); }

    public string Maximum { get => maximum; private set => Set(ref maximum, value); }

    public SolidColorBrush Brush { get => brush; private set => Set(ref brush, value); }

    /// <summary>Last two minutes as a 100×16 polyline with a zero baseline.</summary>
    public PointCollection Spark { get => spark; private set => Set(ref spark, value); }

    public PointCollection SparkFill { get => sparkFill; private set => Set(ref sparkFill, value); }

    public string SparkTip { get => sparkTip; private set => Set(ref sparkTip, value); }

    public override string ToString() => $"{Name} {Now}";

    public void Update(HardwareReading reading)
    {
        Now = reading.Text;
        Minimum = HardwareReading.Format(reading.Minimum, reading.Unit);
        Average = HardwareReading.Format(reading.Average, reading.Unit);
        Maximum = HardwareReading.Format(reading.Maximum, reading.Unit);
        Brush = reading.Level > 0 ? HeatBrushes.ForLevel(reading.Level) : HeatBrushes.Neutral;
        var recent = reading.Recent;
        var points = new PointCollection();
        var fill = new PointCollection();
        if (recent.Count >= 2)
        {
            var low = recent.Min();
            var high = recent.Max();
            var minimum = Math.Min(0, low);
            var maximum = ResponsivenessManager.Core.ResourceMonitor.GraphScale.Maximum(recent, reading.Unit == "%" ? 100 : null);
            var range = maximum - minimum;
            var zero = 15 - (0 - minimum) / range * 14;
            fill.Add(new Windows.Foundation.Point(0, zero));
            for (var index = 0; index < recent.Count; index++)
            {
                var y = 15 - (recent[index] - minimum) / range * 14;
                var point = new Windows.Foundation.Point(index * 100.0 / (recent.Count - 1), y);
                points.Add(point);
                fill.Add(point);
            }
            fill.Add(new Windows.Foundation.Point(100, zero));

            SparkTip = $"Last {recent.Count} samples: {low:G4} – {high:G4} {reading.Unit}. " +
                $"Scale: {minimum:G4} – {maximum:G4} {reading.Unit}" +
                (reading.Unit == "%" && maximum == 100 ? "." : " (automatic).");
        }
        else
        {
            SparkTip = "At least two samples are needed for a trend.";
        }

        Spark = points;
        SparkFill = fill;
    }
}

public sealed record HardwareFactItem(string Name, string Value)
{
    public override string ToString() => $"{Name}: {Value}";
}

public sealed record HardwareObservationItem(string Text, SolidColorBrush Brush, string Label)
{
    public static HardwareObservationItem From(HardwareObservation observation) => new(observation.Text,
        observation.Severity == Severity.Good ? HeatBrushes.Label : HeatBrushes.ForLevel(Heat.LevelOf(observation.Severity)),
        observation.Severity switch { Severity.Problem => "Problem", Severity.Warning => "Warning", Severity.Notice => "Notice", _ => "Info" });

    public override string ToString() => $"{Label}: {Text}";
}
