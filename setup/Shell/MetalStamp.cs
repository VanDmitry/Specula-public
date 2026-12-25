using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Specula.Setup;

internal static class MetalStamp
{
    // Stamp the actual release string into the existing brushed surface.
    // The supersampled die supplies depth only. Its gradient under the
    // top-left key light produces the opposing shoulders of the impression.
    internal static BitmapSource Strike(string label, bool stacked = false)
    {
        const int scale=5, width=260*scale, height=22*scale;
        var glyphs=new FormattedText(label,CultureInfo.InvariantCulture,FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Consolas"),FontStyles.Normal,FontWeights.Bold,FontStretches.Normal),
            (stacked ? 16.4 : 19)*scale,Brushes.White,1);
        var die=new DrawingVisual();
        using(var dc=die.RenderOpen())
            dc.DrawGeometry(Brushes.White,null,glyphs.BuildGeometry(
                new Point((width-glyphs.Width)/2,(height-glyphs.Height)/2)));
        var mask=new RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);
        mask.Render(die);
        byte[] pixels=new byte[width*height*4];
        mask.CopyPixels(pixels,width*4,0);
        var depth=new double[width*height];
        for(int i=2*width+2;i<depth.Length-2*width-2;i++)
        {
            int sum=0;
            for(int y=-2;y<=2;y++)
            for(int x=-2;x<=2;x++)
                sum+=pixels[4*(i+y*width+x)+3];
            depth[i]=sum/(25d*255);
        }
        // Satin recess (approved sample 1). Light catches the lower bevel.
        Array.Clear(pixels);
        for(int i=6*width;i<depth.Length-6*width;i++)
        {
            double face=depth[i], upper=depth[i-5*width-2], lower=depth[i+5*width+2];
            double bevel=upper-lower;
            double light=.60*face+.67*bevel;
            int a=(int)Math.Round(255*Math.Min(1,Math.Abs(light)));
            int j=i*4;
            const double warmth=.16;
            pixels[j]=(byte)(light>0?a*(1-warmth):0);
            pixels[j+1]=(byte)(light>0?a*(1-warmth*.39):0);
            pixels[j+2]=(byte)(light>0?a:0);
            pixels[j+3]=(byte)a;
        }
        var relief=BitmapSource.Create(width,height,96*scale,96*scale,PixelFormats.Pbgra32,null,pixels,width*4);
        relief.Freeze();
        return relief;
    }
}
