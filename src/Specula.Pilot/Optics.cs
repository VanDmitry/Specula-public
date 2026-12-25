namespace Specula.UiLab;

internal readonly record struct Light(string State, double Brightness, int Level=-1, bool Focus=false)
{
    internal bool Lamp=>Level>=0;
    internal double? MovingArea {get;init;}
    internal double Area=>MovingArea??Level/6d;
}

// P6.2 arithmetic is in straight sRGB codes. Only the completed coverage is premultiplied.
// Workspaces are thread-confined. P5.3 integrates their pixels over the physical footprint.
internal sealed class Optics(Sources files) : IDisposable
{
    readonly Dictionary<bool,SKBitmap> buffers=[];
    readonly Dictionary<bool,Footprint> plans=[];
    static byte Byte(double v)=>(byte)Math.Clamp(Math.Round(v),0,255);

    internal static void Premultiply(Span<byte> pixels)
    {
        for(int p=0;p<pixels.Length;p+=4) {
            int a=pixels[p+3];
            if(a==255) continue;
            for(int j=p;j<p+3;j++) pixels[j]=(byte)((pixels[j]*a+127)/255);
        }
    }

    // Straight alpha source-over, retaining the original base alpha for light contributions.
    static void Over(Span<byte> dst,int p,int b,int g,int r,int a)
    {
        if(a==0) return;
        int remain=dst[p+3]*(255-a), weight=a*255, sum=weight+remain;
        dst[p]=(byte)((b*weight+dst[p]*remain+sum/2)/sum);
        dst[p+1]=(byte)((g*weight+dst[p+1]*remain+sum/2)/sum);
        dst[p+2]=(byte)((r*weight+dst[p+2]*remain+sum/2)/sum);
        dst[p+3]=(byte)((sum+127)/255);
    }

    readonly Instruments.LampOptics glass = new(files.Mask(true,"L6-0-base"),files.Mask(true,"L6-6-reflection"));
    readonly byte[] lampPlane = new byte[384*384*4];

    internal SKBitmap Native(Light pose,bool isolatedLens=false,bool qa2Rounding=false)
    {
        if(!double.IsFinite(pose.Brightness) || pose.Brightness<0 || pose.Brightness>1 ||
           pose.Level is <-1 or >6) throw new ArgumentOutOfRangeException(nameof(pose));
        bool l=pose.Lamp;
        if(!buffers.TryGetValue(l,out var result))
            buffers[l]=result=l?Raster.Buffer(384,384):Raster.Buffer(960,400);
        var bytes=result.GetPixelSpan();
        var key=l?default:files.Styles.GetProperty(pose.State);
        var color=SKColor.Parse(l?files.StatusColor(pose.State):key.GetProperty("color").GetString()!);
        var strength=pose.Brightness*(l?pose.Area:key.GetProperty("intensity").GetDouble());
        var spill=files.Mask(l,"spill-mask");
        if(isolatedLens) bytes.Clear();
        else {
            files.Mask(l,"shadow").CopyTo(bytes);
            // The input mask is a normalized alpha. Changing the operation order at
            // half codes changes round-to-even. The old order is for the audit only.
            for(int p=0;p<bytes.Length;p+=4) {
                int a=spill[p+3];
                if(a>0) Over(bytes,p,color.Blue,color.Green,color.Red,Byte(l || qa2Rounding?a*strength:a/255d*strength*255));
            }
        }
        byte[] channels=[color.Blue,color.Green,color.Red];
        if(l) {
            glass.Render(lampPlane,channels,pose.Area==0 ? 0 : pose.Brightness,pose.Area);
            if(isolatedLens) lampPlane.CopyTo(bytes);
            else for(int p=0;p<bytes.Length;p+=4)
                Over(bytes,p,lampPlane[p],lampPlane[p+1],lampPlane[p+2],lampPlane[p+3]);
        } else {
            ApplyKey(bytes,"well","fixed-reflection",strength,.90,0,channels);
            ApplyKey(bytes,"cap-unlit","cap-emission",strength,1.10,key.GetProperty("offset_px")[1].GetInt32(),channels);
            if(pose.Focus || key.GetProperty("focus_outline").GetBoolean()) {
                var outline=files.Mask(false,"focus-mask");
                var cyan=SKColor.Parse(files.Styles.GetProperty("focus").GetProperty("color").GetString()!);
                for(int p=0;p<bytes.Length;p+=4)
                    Over(bytes,p,cyan.Blue,cyan.Green,cyan.Red,Byte(outline[p+3]/255d*Math.Max(.65,pose.Brightness)*255));
            }
        }
        result.NotifyPixelsChanged();
        return result;
    }

    void ApplyKey(Span<byte> dst,string baseId,string maskId,double intensity,double k,int dy,byte[] channels)
    {
        var basis=files.Mask(false,baseId);
        var mask=files.Mask(false,maskId);
        int shift=dy*960*4;
        Span<double> lookup=stackalloc double[256*3];
        for(int index=0;index<=255;index++) {
            double a=index/255d,h=Math.Clamp((a-.74)/.26,0,1)*.32;
            for(int j=0;j<3;j++) lookup[3*index+j]=a*((1-h)*channels[j]+h*255)*intensity*k;
        }
        for(int p=0;p<dst.Length-shift;p+=4) {
            if(basis[p+3]==0) continue;
            int k0=3*mask[p+3];
            Over(dst,p+shift,Byte(basis[p]+lookup[k0]),Byte(basis[p+1]+lookup[k0+1]),
                 Byte(basis[p+2]+lookup[k0+2]),basis[p+3]);
        }
    }
    internal BitmapSource Render(Light pose,double scale)
    {
        int w=(int)Math.Round((pose.Lamp?96:160)*scale), h=(int)Math.Round((pose.Lamp?96:67)*scale);
        var bitmap=Native(pose);
        Premultiply(bitmap.GetPixelSpan());
        if(!plans.TryGetValue(pose.Lamp,out var plan)||plan.Width!=w||plan.Height!=h)
            plans[pose.Lamp]=plan=new(bitmap.Width,bitmap.Height,w,h);
        plan.Resolve(bitmap,new(0,0,bitmap.Width,bitmap.Height),1);
        return Sources.Pixels(w,h,plan.Bytes,scale);
    }
    public void Dispose(){foreach(var b in buffers.Values)b.Dispose();}
}

internal sealed class Bank : IDisposable
{
    readonly Raster baseline=new("area",1);
    readonly Raster.OpticalSlot t1,dial;
    readonly Optics[] workers;
    readonly Dictionary<Light,BitmapSource> images=[];
    readonly Queue<Light> order=[];
    double dpi;
    internal int Builds;
    internal Bank(Sources files)
    {
        workers=[new(files),new(files)];
        baseline.Prepare();
        t1=new(baseline);dial=new(baseline);
    }
    internal BitmapSource Original(Pose pose,int size,double scale)
    {
        int side=(int)Math.Round(size*scale);
        var plan=(pose.Group=="dial"?dial:t1).Update(pose,side,side);
        return Sources.Pixels(side,side,plan.Bytes,scale);
    }
    internal BitmapSource[] Request(Light[] list,double scale)
    {
        if(scale!=dpi) {images.Clear();order.Clear();dpi=scale;}
        var todo=list.Distinct().Where(x=>!images.ContainsKey(x)).ToArray();
        var fresh=new BitmapSource[todo.Length];
        if(todo.Length>0) Parallel.For(0,Math.Min(2,todo.Length),new ParallelOptions{MaxDegreeOfParallelism=2},lane=>{
            for(int i=lane;i<todo.Length;i+=2) fresh[i]=workers[lane].Render(todo[i],scale);
        });
        Builds+=todo.Length;
        for(int i=0;i<todo.Length;i++) {images.Add(todo[i],fresh[i]);order.Enqueue(todo[i]);}
        var frames=list.Select(x=>images[x]).ToArray();
        while(order.Count>42) images.Remove(order.Dequeue());
        return frames;
    }
    public void Dispose()
    {
        foreach(var w in workers)w.Dispose();
        t1.Dispose();dial.Dispose();baseline.Dispose();
    }
}
