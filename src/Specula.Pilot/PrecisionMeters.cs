using System.Windows;
using System.Globalization;
using System.Windows.Input;
using System.Windows.Media;

namespace Specula.UiLab;

internal sealed class PrecisionDial(PrecisionArt art) : FrameworkElement
{
    private double value;
    private Point? previous;
    public event Action<double>? Changed;
    public static int LitCount(double percent) => (int)Math.Floor(Math.Clamp(percent, 0, 100)/5);

    public double Value
    {
        get => value;
        set
        {
            double next = Math.Clamp(value, 0, 100);
            if (next == this.value || !double.IsFinite(next)) return;
            this.value = next;
            InvalidateVisual();
            Changed?.Invoke(next);
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        var rect = PrecisionArt.Fit(new Rect(RenderSize), 1);
        dc.DrawRectangle(Brushes.Transparent, null, rect);
        art.Paint(dc, "rotary-shadow", rect);
        art.Paint(dc, "rotary-chassis_unlit", rect);
        var amber = PrecisionArt.ColorOf("#FFB52C");
        int count = LitCount(Value);
        for (int i=1;i<=count;i++) art.Paint(dc, $"track-{i}-spill", rect, .8, amber);
        for (int i=1;i<=count;i++)
        {
            art.Paint(dc, $"track-{i}-emission", rect, .96, amber);
            art.Paint(dc, $"track-{i}-highlight", rect, .96);
        }
        var center = new Point(rect.X+rect.Width/2, rect.Y+rect.Height/2);
        dc.PushTransform(new RotateTransform(-135 + Value*2.7, center.X, center.Y));
        art.Paint(dc, "rotary-knob_face", rect);
        dc.Pop();
        if (IsKeyboardFocused) dc.DrawEllipse(null, new Pen(art.Tint("#B8F4FC"),1),center,rect.Width*.485,rect.Height*.485);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        if (CaptureMouse()) previous = e.GetPosition(this);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!IsMouseCaptured || previous is not Point p) return;
        var next = e.GetPosition(this);
        Value += Math.Round(next.X-p.X + p.Y-next.Y, 1);
        previous = next;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) => ReleaseMouseCapture();
    protected override void OnIsKeyboardFocusedChanged(DependencyPropertyChangedEventArgs e) => InvalidateVisual();
    protected override void OnKeyDown(KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Left or Key.Down: Value--; break;
            case Key.Right or Key.Up: Value++; break;
            case Key.Home: Value=0; break;
            case Key.End: Value=100; break;
            case Key.PageUp: Value+=5; break;
            case Key.PageDown: Value-=5; break;
            default: return;
        }
        e.Handled = true;
    }
}

internal sealed class PrecisionGauge(PrecisionArt art) : FrameworkElement
{
    private double? value;
    public void Show(double? measured)
    {
        if (measured is double n && (!double.IsFinite(n) || n<0)) measured=null;
        if (value == measured) return;
        value = measured;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        const double w=1032, h=588;
        var rect = PrecisionArt.Fit(new Rect(RenderSize), w/h);
        if (rect.Width < 1) return;
        const double x=516, y=399;
        var canvas = new Rect(0,0,w,h);
        dc.PushTransform(new TranslateTransform(rect.X,rect.Y));
        dc.PushTransform(new ScaleTransform(rect.Width/w,rect.Height/h));
        art.Paint(dc, "gauge-frame_blank", canvas);
        var ink = art.Tint("#242018");
        var axis=LogAxis.Dial;
        Point At(double tick, double radius)
        {
            double a = Meter.Angle(tick,axis)!.Value*Math.PI/180;
            return new Point(x+Math.Sin(a)*radius, y-Math.Cos(a)*radius);
        }
        foreach(var (tick,major) in axis.Ticks())
        {
            dc.DrawLine(new Pen(ink, major ? 5 : 3.2), At(tick,major ? 219 : 235), At(tick,249));
            if (major) PrecisionText.Center(dc, this, LogAxis.DialLabel(tick), At(tick,280), 32, ink, bold:true);
        }
        if (value is double number)
        {
            dc.PushTransform(new RotateTransform(Meter.Angle(number,axis)!.Value,x,y));
            art.Paint(dc,"gauge-needle_neutral",canvas);
            dc.Pop();
        }
        art.Paint(dc,"gauge-hub",canvas);
        string reading=value is double exact
            ? $"{exact.ToString("0.0",CultureInfo.GetCultureInfo("ru-RU"))} мс"
            : "Нет данных";
        PrecisionText.Center(dc,this,reading,new Point(x,506),43,art.Tint("#FFDB9B"),bold:true);
        dc.Pop();
        dc.Pop();
    }
}
