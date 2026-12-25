using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Specula.Setup;

internal sealed class Aperture
{
    const int N=384;
    readonly Instruments.LampOptics optics=InitiumOptics.NewLens();
    readonly byte[] output=new byte[N*N*4], closed=InitiumOptics.Housing(InitiumOptics.Cyan,.18),
        open=InitiumOptics.Housing(InitiumOptics.Cyan,1);
    readonly WriteableBitmap bitmap=new(N,N,96,96,PixelFormats.Bgra32,null);
    internal double Fraction {get; private set;}
    internal double Position => optics.Position;
    internal int ExposedPixels => optics.ExposedPixels;

    internal BitmapSource Draw(double fraction)
    {
        Fraction=fraction;
        int gain=(int)Math.Round(fraction*256);
        for(int i=0;i<output.Length;i++)
            output[i]=(byte)((closed[i]*(256-gain)+open[i]*gain+128)>>8);
        optics.Render(output,InitiumOptics.Cyan,1,fraction);
        bitmap.WritePixels(new Int32Rect(0,0,N,N),output,N*4,0);
        return bitmap;
    }
}
