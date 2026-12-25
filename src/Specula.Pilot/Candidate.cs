using System.Runtime.Intrinsics;
namespace Specula.UiLab;

internal readonly record struct Pose(string Group,int Value=0,double Light=.75,string State="Normal",double Dial=0)
{
    internal static readonly string[] Keys=["rest","hover","selected","pressed","focus","disabled","unlit"];
    internal (int W,int H) Native => Group switch {
        "lamp" => (384,384), "key" => (960,400), "dial" or "switch" => (512,512),
        _=>throw new ArgumentOutOfRangeException(nameof(Group))
    };

    internal IEnumerable<Layer> Recipe()
    {
        const string amber="#FFB52C";
        switch(Group) {
        case "lamp":
            string color=Raster.Pack.GetProperty("palette").GetProperty(State).GetString()!;
            string p=$"lamp-{Value}-";
            yield return new("lamp-shadow");
            if(Value>0) yield return new(p+"spill",Light,color);
            yield return new(p+"base");
            if(Value>0) {
                yield return new(p+"emission",Light,color);
                yield return new(p+"highlight",Light);
            }
            break;
        case "key":
            var (tint,gain)=State switch {
                "selected"=>(amber,1d), "pressed"=>(amber,.85),
                "hover"=>("#00DFFF",.65), "focus"=>("#00DFFF",.35),
                "rest"=>("#3F8CFF",.35), "unlit" or "disabled"=>("#3F8CFF",0d),
                _=>throw new ArgumentOutOfRangeException(nameof(State))
            };
            double flux=gain*Light;
            yield return new("key-shadow");
            yield return new("key-well");
            yield return new("key-reflection_fixed",flux,tint);
            yield return new("key-cap_unlit");
            yield return new("key-reflection_cap",flux,tint);
            yield return new("key-emission",flux,tint);
            yield return new("key-highlight",flux);
            break;
        case "switch":
            yield return new("switch-shadow");
            yield return new("switch-plate");
            if(Value==1) yield return new("switch-spill",Light,"#04D8FF");
            yield return new(Value==1?"switch-lever_on":"switch-lever_off");
            if(Value==1) yield return new("switch-tip_lit_rgba",Light);
            break;
        case "dial":
            yield return new("rotary-shadow");
            yield return new("rotary-chassis_unlit");
            int count=PrecisionDial.LitCount(Dial);
            for(int i=1;i<=count;i++) yield return new($"track-{i}-spill",.8,amber);
            for(int i=1;i<=count;i++) {
                yield return new($"track-{i}-emission",.96,amber);
                yield return new($"track-{i}-highlight",.96);
            }
            yield return new("rotary-knob_face",1,null,-135+Dial*2.7);
            break;
        }
    }
}

internal sealed partial class Raster : IDisposable
{
    readonly Dictionary<(int,int),SKBitmap> buffers=[];
    readonly Dictionary<string,SKColorFilter> tints=[];
    public int Decoded=>images.Count;
    public void Dispose()
    {
        foreach(var b in buffers.Values) b.Dispose();
        foreach(var image in images.Values) image.Dispose();
        foreach(var filter in tints.Values) filter.Dispose();
        buffers.Clear(); images.Clear(); tints.Clear();
    }
    internal void Prepare()
    {
        foreach(var kv in Pack.GetProperty("images").EnumerateObject())
            if(kv.Value.GetProperty("file").GetString()!=null) Source(kv.Name);
    }

    // Only the source bitmaps, tint filters and three reusable native canvases survive a frame.
    // Result pixels depend on the exact pose. No cache indexed by a continuous brightness.
    internal BitmapSource Candidate(Pose pose,int w,int h)
    {
        var size=pose.Native;
        if(!buffers.TryGetValue(size,out var b)) buffers[size]=b=Buffer(size.W,size.H);
        using var c=new SKCanvas(b);
        c.Clear(SKColors.Transparent);
        using var paint=new SKPaint{IsAntialias=true};
        foreach(var layer in pose.Recipe()) {
            if(layer.Alpha<=0) continue;
            var img=Source(layer.Id);
            var meta=Pack.GetProperty("images").GetProperty(layer.Id);
            var bounds=meta.GetProperty("bounds");
            int x=masters==null?bounds[0].GetInt32():0;
            int y=masters==null?bounds[1].GetInt32():0;
            if(pose.State=="pressed" && layer.Id is "key-cap_unlit" or "key-reflection_cap" or "key-emission" or "key-highlight") y+=10;
            SKColorFilter? tint=null;
            if(layer.Tint is string color && !tints.TryGetValue(color,out tint))
                tints[color]=tint=SKColorFilter.CreateBlendMode(SKColor.Parse(color),SKBlendMode.SrcIn);
            paint.ColorFilter=tint;
            paint.Color=SKColors.White.WithAlpha((byte)Math.Round(layer.Alpha*255));
            c.Save();
            if(layer.Rotation!=0) c.RotateDegrees((float)layer.Rotation,size.W/2f,size.H/2f);
            c.DrawImage(img,x,y,filter,paint);
            c.Restore();
        }
        c.Flush();
        var dest=PrecisionArt.Fit(new Rect(0,0,w,h),(double)size.W/size.H);
        return AreaPixels(b,w,h,dest,pose.State=="disabled"?.55:1);
    }

    // Same physical pixel footprint as P5.1. Accumulate all four premultiplied channels in double.
    static BitmapSource AreaPixels(SKBitmap b,int w,int h,Rect target,double opacity)
    {
        var src=b.GetPixelSpan();
        var data=new byte[4*w*h];
        double dx=b.Width/target.Width,dy=b.Height/target.Height;
        for(int j=0;j<h;j++)
        for(int i=0;i<w;i++) {
            double left=(i-target.X)*dx,top=(j-target.Y)*dy;
            int x0=Math.Max(0,(int)Math.Floor(left)),x1=Math.Min(b.Width,(int)Math.Ceiling(left+dx));
            int y0=Math.Max(0,(int)Math.Floor(top)),y1=Math.Min(b.Height,(int)Math.Ceiling(top+dy));
            var sum=Vector256<double>.Zero;
            for(int y=y0;y<y1;y++) {
                double vy=Math.Min(y+1,top+dy)-Math.Max(y,top);
                for(int x=x0;x<x1;x++) {
                    double a=(Math.Min(x+1,left+dx)-Math.Max(x,left))*vy;
                    int k=y*b.RowBytes+4*x;
                    sum+=Vector256.Create((double)src[k],src[k+1],src[k+2],src[k+3])*a;
                }
            }
            for(int k=0;k<4;k++) data[4*(j*w+i)+k]=(byte)Math.Round(sum[k]/(dx*dy)*opacity);
        }
        var image=BitmapSource.Create(w,h,96,96,PixelFormats.Pbgra32,null,data,4*w);
        image.Freeze();
        return image;
    }
}

internal sealed class Device : FrameworkElement
{
    internal BitmapSource? Frame;
    internal Pose Pose;
    internal int Draws;
    internal void Place(Raster r,Pose next,int w,int h,double scale)
    {
        Frame=r.Candidate(next,w,h);
        Width=w/scale; Height=h/scale; Pose=next;
        InvalidateVisual();
    }
    protected override void OnRender(DrawingContext dc)
    {
        Draws++;
        if(Frame==null) return;
        var box=new Rect(RenderSize);
        dc.DrawImage(Frame,box);
        if(Pose.State=="focus") {
            var a=PrecisionArt.Fit(box,2.4);
            var outline=new Rect(a.X+.12*a.Width,a.Y+.21*a.Height,.76*a.Width,.57*a.Height);
            dc.DrawRoundedRectangle(null,new Pen(PrecisionWindow.Art.Tint("#B8F4FC"),1.3),outline,4,4);
        }
        if(Pose.State=="dial-focus") {
            double radius=.485*Math.Min(box.Width,box.Height);
            dc.DrawEllipse(null,new Pen(PrecisionWindow.Art.Tint("#B8F4FC"),1),new Point(box.Width/2,box.Height/2),radius,radius);
        }
    }
}
