using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace ResponsivenessManager.Controls;

internal sealed class FilledGraphGeometry(double baseline, bool showIsolatedPoints = false)
{
    private PathFigure? line;
    private PathFigure? area;
    private PointCollection? linePoints;
    private PointCollection? areaPoints;
    private double lastX;

    public PathGeometry Lines { get; } = new();
    public PathGeometry Areas { get; } = new();

    public void Add(Point point)
    {
        if (line is null)
        {
            line = new PathFigure { StartPoint = point, IsFilled = false };
            Lines.Figures.Add(line);
            var lineSegment = new PolyLineSegment();
            line.Segments.Add(lineSegment);
            linePoints = lineSegment.Points;
            if (showIsolatedPoints)
                linePoints.Add(new Point(point.X + 0.5, point.Y));
            area = new PathFigure { StartPoint = new Point(point.X, baseline), IsClosed = true, IsFilled = true };
            var areaSegment = new PolyLineSegment();
            area.Segments.Add(areaSegment);
            areaPoints = areaSegment.Points;
            areaPoints.Add(point);
            Areas.Figures.Add(area);
        }
        else
        {
            linePoints!.Add(point);
            areaPoints!.Add(point);
        }
        lastX = point.X;
    }

    public void Break()
    {
        if (area is not null) areaPoints!.Add(new Point(lastX, baseline));
        line = null;
        area = null;
        linePoints = null;
        areaPoints = null;
    }
}
