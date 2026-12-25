using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Specula.Instruments;

// Shared by the instrument panel, the desktop dialogs and the setup shell.
public static class KeyGeometry
{
    // PRECISION 0.1.13, original 160 × 67 navigation keys.
    public const double Height = 67;
    public const double Travel = 2;
    public const double UtilityWidth = 92;
    public const double FooterWidth = 285;
    // K5 glass has a wider bezel at the fasteners. Keep its original
    // proportions on long keys by extending just the central strip.
    const double Lip = 18;
    static double Side(Size key) => key.Width == UtilityWidth ? Lip : 24;
    public static double Cap(double width) => Math.Min(width*.21,Height*.44);
    public static void Draw(DrawingContext dc, BitmapSource image, Size key)
    {
        double cap=Cap(key.Width);
        int edge=(int)Math.Round(image.PixelWidth*.44*400/960);
        void Slice(int left,int width,double x,double length)
        {
            var part=new CroppedBitmap(image,new Int32Rect(left,0,width,image.PixelHeight));
            dc.DrawImage(part,new Rect(x,0,length,key.Height));
        }
        Slice(0,edge,0,cap);
        Slice(edge,image.PixelWidth-2*edge,cap,key.Width-2*cap);
        Slice(image.PixelWidth-edge,edge,key.Width-cap,cap);
    }
    public static bool Fits(Rect ink, Size key) =>
        !ink.IsEmpty && ink.Top >= Lip && ink.Bottom <= key.Height-Lip &&
        Math.Min(ink.Left,key.Width-ink.Right)-Side(key) >= Math.Max(ink.Top,key.Height-ink.Bottom)-Lip;

    // Ink, rather than typographic line height, determines optical centering.
    // Leave room for the depressed pose, rasterization, shadow and side fittings.
    public static (FormattedText Text, Point Origin, Rect Ink) Layout(
        string caption, Size key, Typeface typeface, double fontSize, Brush brush, double dpi, bool pressed)
    {
        var text=new FormattedText(caption,CultureInfo.CurrentUICulture,FlowDirection.LeftToRight,
            typeface,fontSize,brush,dpi);
        Rect ink=text.BuildGeometry(new Point()).Bounds;
        if(ink.IsEmpty) return (text,new Point(),Rect.Empty);
        double reserve=2*(Side(key)-Lip+Travel)+4;
        double room=key.Width-key.Height-reserve;
        if(ink.Width-ink.Height>room && room>0)
        {
            text.SetFontSize(fontSize*room/(ink.Width-ink.Height));
            ink=text.BuildGeometry(new Point()).Bounds;
        }
        var origin=new Point((key.Width-ink.Width)/2-ink.Left,
            (key.Height-ink.Height)/2-ink.Top+(pressed?Travel:0));
        ink.Offset(origin.X,origin.Y);
        return (text,origin,ink);
    }
}
