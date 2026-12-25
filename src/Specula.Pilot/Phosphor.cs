using System.Windows;
using System.Windows.Media;

namespace Specula.Instruments;

// The luminous elements are a coverage mask on live glyphs. The continuous
// component preserves fine strokes and diacritics on low-density screens.
internal static class Phosphor
{
    internal static readonly Brush Matrix = Pattern(.61, 2, false);
    internal static readonly Brush LargeMatrix = Pattern(.32, 2.35, false);
    internal static readonly Brush Mesh = Pattern(.018, 3, true);
    internal static readonly Brush Scan = Lines();
    internal static readonly Brush Glass = Surface();

    static Brush Tile(Drawing drawing, double step)
    {
        var b = new DrawingBrush(drawing)
        {
            ViewportUnits = BrushMappingMode.Absolute, Viewport = new Rect(0,0,step,step),
            ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(0,0,10,10), TileMode = TileMode.Tile
        };
        b.Freeze();
        return b;
    }

    static Brush Pattern(double floor, double step, bool substrate)
    {
        var d = new DrawingGroup();
        using (var dc = d.Open())
        {
            if (!substrate)
                dc.DrawRectangle(new SolidColorBrush(Color.FromArgb((byte)(255*floor),255,255,255)),null,new Rect(0,0,10,10));
            dc.DrawEllipse(substrate ? new SolidColorBrush(Color.FromArgb((byte)(255*floor),45,225,129)) :
                Brushes.White,null,new Point(5,5),3.7,3.7);
        }
        return Tile(d,step);
    }

    static Brush Lines()
    {
        var d = new GeometryDrawing(new SolidColorBrush(Color.FromArgb(30,1,13,9)),null,
            new RectangleGeometry(new Rect(0,6,10,4)));
        return Tile(d,3);
    }

    static Brush Surface()
    {
        var b = new LinearGradientBrush { StartPoint=new(0,0), EndPoint=new(0,1) };
        b.GradientStops.Add(new(Color.FromRgb(1,8,6),0));
        b.GradientStops.Add(new(Color.FromRgb(4,22,14),.16));
        b.GradientStops.Add(new(Color.FromRgb(1,17,12),.55));
        b.GradientStops.Add(new(Color.FromRgb(0,10,7),1));
        b.Freeze();
        return b;
    }
}
