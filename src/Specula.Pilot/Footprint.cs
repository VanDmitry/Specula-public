using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Specula.UiLab;

// One plan per active native/output size. Accumulate in the P5.2 order, even at fractional edges.
internal sealed class Footprint
{
    readonly record struct Tap(int First,int End,int Offset);
    sealed class Axis
    {
        internal readonly Tap[] Taps;
        internal readonly double[] Coverage;
        internal Axis(int source,int output,double origin,double step)
        {
            Taps=new Tap[output];
            Coverage=new double[source+3*output];
            int pos=0;
            for(int i=0;i<output;i++) {
                double left=(i-origin)*step;
                int a=Math.Clamp((int)Math.Floor(left),0,source);
                int b=Math.Clamp((int)Math.Ceiling(left+step),0,source);
                Taps[i]=new(a,b,pos-a);
                for(int k=a;k<b;k++) Coverage[pos++]=Math.Min(k+1,left+step)-Math.Max(k,left);
            }
        }
    }

    readonly Axis xs,ys;
    readonly double area;
    internal readonly int Width,Height;
    internal readonly byte[] Bytes;
    internal Footprint(int sw,int sh,int w,int h)
    {
        Width=w; Height=h; Bytes=new byte[checked(4*w*h)];
        var box=PrecisionArt.Fit(new Rect(0,0,w,h),(double)sw/sh);
        double dx=sw/box.Width,dy=sh/box.Height;
        xs=new(sw,w,box.X,dx); ys=new(sh,h,box.Y,dy);
        area=dx*dy;
    }

    // The source is owned by this slot until completion. Each load consumes exactly one BGRA pixel.
    internal unsafe void Resolve(SKBitmap source,SKRectI dirty,double opacity)
    {
        byte* start=(byte*)source.GetPixels();
        int stride=source.RowBytes;
        for(int j=0;j<Height;j++) {
            var v=ys.Taps[j];
            if(v.First>=dirty.Bottom || v.End<=dirty.Top) continue;
            for(int i=0;i<Width;i++) {
                var u=xs.Taps[i];
                if(u.First>=dirty.Right || u.End<=dirty.Left) continue;
                var sum=Vector256<double>.Zero;
                for(int y=v.First;y<v.End;y++) {
                    var row=start+y*stride;
                    double dy=ys.Coverage[v.Offset+y];
                    for(int x=u.First;x<u.End;x++) {
                        var p=row+4*x;
                        var bgra=Avx2.IsSupported
                            ? Avx.ConvertToVector256Double(Avx2.ConvertToVector128Int32(p))
                            : Vector256.Create((double)p[0],p[1],p[2],p[3]);
                        sum+=bgra*(xs.Coverage[u.Offset+x]*dy);
                    }
                }
                var rounded=Vector256.Round(sum/area*opacity);
                int k=4*(j*Width+i);
                for(int c=0;c<4;c++) Bytes[k+c]=(byte)rounded[c];
            }
        }
        GC.KeepAlive(source);
    }
}
