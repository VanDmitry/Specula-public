using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Specula.Setup;

internal static class Art
{
    internal static Stream Open(string relativePath) =>
        typeof(Art).Assembly.GetManifestResourceStream("Initium." + relativePath.Replace('/', '\\'))
        ?? throw new InvalidDataException(relativePath);

    static BitmapSource Read(string path)
    {
        using var stream = Open(path);
        var image = BitmapFrame.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        image.Freeze();
        return image;
    }

    // R1 viewport in source pixels, including transparent margin. The master stays intact.
    static BitmapSource Plate()
    {
        var image = new CroppedBitmap(Read("Nameplate.png"), new Int32Rect(64,228,2044,270));
        image.Freeze();
        return image;
    }
    internal static BitmapSource Close { get; } = new CroppedBitmap(Read("04_Close-master.png"), new Int32Rect(178,178,898,898));
    internal static BitmapSource Icon { get; } = Read("SPECULA-INITIUM.ico");
    internal static BitmapSource Nameplate { get; } = Plate();

    // P6.3 mirrored 256 DIP metal, PANEL-2 and nine-slice corners. Only the rim spans
    // change length. Never rescale a screenshot or draw the title over an opaque patch.
    static void Nine(DrawingContext dc, Rect box, string id, int inset)
    {
        var b = Read($"SPECULA-P6.3/assets/{id}-rim-2x.png");
        int[] x = [0,inset,b.PixelWidth-inset,b.PixelWidth], y = [0,inset,b.PixelHeight-inset,b.PixelHeight];
        double edge = inset / 2d;
        double[] xx = [box.Left,box.Left+edge,box.Right-edge,box.Right],
                 yy = [box.Top,box.Top+edge,box.Bottom-edge,box.Bottom];
        for (int j=0;j<3;j++)
        for (int i=0;i<3;i++)
        {
            var part = new CroppedBitmap(b,new(x[i],y[j],x[i+1]-x[i],y[j+1]-y[j]));
            part.Freeze();
            dc.DrawImage(part, new Rect(xx[i],yy[j],xx[i+1]-xx[i],yy[j+1]-yy[j]));
        }
    }

    static void Surface(DrawingContext dc, string id, Rect rect, bool outer)
    {
        var map = new FormatConvertedBitmap(Read(id),PixelFormats.Bgra32,null,0);
        if (map.PixelHeight != map.PixelWidth || map.PixelWidth % 512 != 0) throw new InvalidDataException(id);
        var texture = new byte[map.PixelWidth * map.PixelHeight * 4];
        map.CopyPixels(texture,4*map.PixelWidth,0);
        const int period=512;
        int n=map.PixelWidth/period, w=(int)rect.Width*2,h=(int)rect.Height*2;
        var pixels=new byte[w*h*4];
        static int Reflect(int x) => x/period%2==0?x%period:period-1-x%period;
        static double Sq(double x)=>x*x;
        double[] light=Enumerable.Range(0,w).Select(x=>Math.Exp(-Sq((x/(double)w-.27)/.49))).ToArray();
        for(int y=0;y<h;y++)
        {
            double t=y/(double)h;
            double ambient=outer?1.34+.18*Math.Exp(-Sq((t-.91)/.16)):.83+.15*(1-t);
            double grad=outer?.35*Math.Exp(-Sq((t-.04)/.28)):0;
            for(int x=0;x<w;x++)
            {
                double gain=ambient+light[x]*grad;
                int a=(Reflect(y)*map.PixelWidth+Reflect(x))*n*4, b=(y*w+x)*4;
                for(int c=0;c<3;c++)
                {
                    int sum=0;
                    for(int j=0;j<n;j++)
                    for(int i=0;i<n;i++) sum+=texture[a+4*(j*map.PixelWidth+i)+c];
                    pixels[b+c]=(byte)Math.Clamp(Math.Round(gain*sum/(n*n)+(outer?2+c:0)),0,255);
                }
                pixels[b+3]=255;
            }
        }
        var image=BitmapSource.Create(w,h,192,192,PixelFormats.Bgra32,null,pixels,w*4);
        image.Freeze();
        dc.DrawImage(image,rect);
    }

    static ImageSource Housing()
    {
        var drawing = new DrawingGroup();
        using(var dc = drawing.Open())
        {
            Rect r=new(0,0,780,474);
            dc.PushClip(new RectangleGeometry(r,28,28));
            Surface(dc,"PrecisionAssets/body.png",r,true);
            Rect panel=new(2,78,776,394);
            Surface(dc,"SPECULA-P6.1-art/assets/panel.png",panel,false);
            Nine(dc,panel,"panel",40);
            dc.Pop();
            Nine(dc,r,"body",72);
        }
        var image=new DrawingImage(drawing);
        image.Freeze();
        return image;
    }
    internal static ImageSource Body { get; } = Housing();
}
