namespace Specula.UiLab;

internal record Layer(string Id,double Alpha=1,string? Tint=null,double Rotation=0);
internal sealed partial class Raster(string mode,double scale,string? masters=null)
{
    internal static readonly string Root=Path.Combine(AppContext.BaseDirectory,"PrecisionAssets");
    internal static readonly JsonElement Pack=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Root,"pack.json"))).RootElement;
    readonly Dictionary<string,SKImage> images=[];
    readonly Dictionary<(string,int,int,double),BitmapSource> cache=[];
    readonly SKSamplingOptions filter=new(SKFilterMode.Linear,SKMipmapMode.Linear);

    internal static IEnumerable<Layer> Layers(string group,double light)
    {
        const string amber="#FFB52C";
        switch(group) {
        case "L3": case "L6":
            var prefix="lamp-"+group[1]+"-";
            yield return new("lamp-shadow");
            yield return new(prefix+"spill",light,"#B4FF18");
            yield return new(prefix+"base");
            yield return new(prefix+"emission",light,"#B4FF18");
            yield return new(prefix+"highlight",light);
            break;
        case "K5":
            yield return new("key-shadow");
            yield return new("key-well");
            yield return new("key-reflection_fixed",light,amber);
            yield return new("key-cap_unlit");
            yield return new("key-reflection_cap",light,amber);
            yield return new("key-emission",light,amber);
            yield return new("key-highlight",light);
            break;
        case "T1":
            yield return new("switch-shadow");
            yield return new("switch-plate");
            yield return new("switch-spill",light,"#04D8FF");
            yield return new("switch-lever_on");
            yield return new("switch-tip_lit_rgba",light);
            break;
        case "dial":
            yield return new("rotary-shadow");
            yield return new("rotary-chassis_unlit");
            for(int i=1;i<=15;i++) yield return new($"track-{i}-spill",.8,amber);
            for(int i=1;i<=15;i++) {
                yield return new($"track-{i}-emission",.96,amber);
                yield return new($"track-{i}-highlight",.96);
            }
            yield return new("rotary-knob_face",1,null,67.5);
            break;
        case "glass":
            yield return new("glass");
            yield return new("glass-reflection",.4);
            break;
        default: yield return new(group);break;
        }
    }

    SKImage Source(string key)
    {
        if(images.TryGetValue(key,out var image)) return image;
        var meta=Pack.GetProperty("images").GetProperty(key);
        string path=masters==null?Path.Combine(Root,meta.GetProperty("file").GetString()!):
            Path.Combine(masters,meta.GetProperty("source").GetString()!);
        using var bitmap=SKBitmap.Decode(path)??throw new InvalidDataException(path);
        return images[key]=SKImage.FromBitmap(bitmap);
    }

    internal static SKBitmap Buffer(int w,int h)
    {
        var b=new SKBitmap(w,h,SKColorType.Bgra8888,SKAlphaType.Premul);
        b.Erase(SKColors.Transparent);
        return b;
    }
    internal static BitmapSource Freeze(SKBitmap b)
    {
        var src=BitmapSource.Create(b.Width,b.Height,96,96,PixelFormats.Pbgra32,null,b.GetPixels(),b.ByteCount,b.RowBytes);
        src.Freeze();
        return src;
    }

    internal SKBitmap Draw(string group,int w,int h,double light,bool native=false)
    {
        var bitmap=Buffer(w,h);
        using var canvas=new SKCanvas(bitmap);
        using var paint=new SKPaint{IsAntialias=true};
        foreach(var layer in Layers(group,light)) {
            var meta=Pack.GetProperty("images").GetProperty(layer.Id);
            var sz=meta.GetProperty("canvas");
            var b=meta.GetProperty("bounds");
            float sx=(float)w/sz[0].GetInt32(),sy=(float)h/sz[1].GetInt32();
            var img=Source(layer.Id);
            if(group=="crt-bezel_overlay" && !native) {
                float edge=(float)(35*scale);
                float[] xs=[0,68,681,749],ys=[0,68,408,476],xx=[0,edge,w-edge,w],yy=[0,edge,h-edge,h];
                for(int j=0;j<3;j++)
                for(int i=0;i<3;i++)
                    canvas.DrawImage(img,new SKRect(xs[i],ys[j],xs[i+1],ys[j+1]),new(xx[i],yy[j],xx[i+1],yy[j+1]),filter,paint);
                continue;
            }
            using var tint=layer.Tint==null?null:SKColorFilter.CreateBlendMode(SKColor.Parse(layer.Tint),SKBlendMode.SrcIn);
            paint.ColorFilter=tint;
            paint.Color=SKColors.White.WithAlpha((byte)Math.Round(255*layer.Alpha));
            canvas.Save();
            if(layer.Rotation!=0) canvas.RotateDegrees((float)layer.Rotation,w/2f,h/2f);
            var dest=masters!=null?SKRect.Create(w,h):new SKRect(sx*b[0].GetInt32(),sy*b[1].GetInt32(),sx*b[2].GetInt32(),sy*b[3].GetInt32());
            canvas.DrawImage(img,dest,filter,paint);
            canvas.Restore();
        }
        return bitmap;
    }

    internal static (int W,int H) Native(string group)
    {
        var size=Pack.GetProperty("images").GetProperty(Layers(group,.75).First().Id).GetProperty("canvas");
        return (size[0].GetInt32(),size[1].GetInt32());
    }

    public BitmapSource Render(string group,double w,double h,double light=.75)
    {
        int pw=(int)Math.Round(w*scale),ph=(int)Math.Round(h*scale);
        var key=(group,pw,ph,light);
        if(cache.TryGetValue(key,out var value)) return value;
        if(UseArea && group!="crt-bezel_overlay") return Placed(group,w,h,light);
        if(mode=="pre" && group is "L3" or "L6" or "K5" or "T1" or "dial" or "glass") {
            var size=Native(group);
            using var source=Draw(group,size.W,size.H,light,true);
            using var img=SKImage.FromBitmap(source);
            using var output=Buffer(pw,ph);
            using var dc=new SKCanvas(output);
            dc.DrawImage(img,SKRect.Create(pw,ph),filter);
            return cache[key]=Freeze(output);
        }
        using var direct=Draw(group,pw,ph,light);
        return cache[key]=Freeze(direct);
    }

    public static BitmapSource Trace(double dpi,bool probe=false)
    {
        using var b=Buffer((int)(640*dpi),(int)(352*dpi));
        using var dc=new SKCanvas(b);
        dc.Scale((float)dpi);
        using var pen=new SKPaint { IsAntialias=true,Style=SKPaintStyle.Stroke };
        pen.Color=SKColor.Parse("#193E37");
        pen.StrokeWidth=1;
        for(int i=0;i<=16;i++) dc.DrawLine(i*40,0,i*40,352,pen);
        for(int i=0;i<=11;i++) dc.DrawLine(0,i*32,640,i*32,pen);
        using var data=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Root,"demo-records.json")));
        string[] colors=["#00F0FF","#B4FF18","#FFD13B","#FF40D4"];
        int k=0;
        foreach(var lane in data.RootElement.GetProperty("records").EnumerateObject()) {
            using var line=new SKPath();
            bool move=true;
            foreach(var item in lane.Value.EnumerateArray()) {
                if(item[2].ValueKind!=JsonValueKind.Number || item[1].GetString()!="ok") {move=true;continue;}
                float x=8+item[0].GetInt32()*624f/36,y=342-item[2].GetSingle()*1.93f;
                if(move) line.MoveTo(x,y); else line.LineTo(x,y);
                move=false;
            }
            if(line.IsEmpty) continue;
            var color=SKColor.Parse(colors[k++]);
            if(probe) {
                using var blur=SKMaskFilter.CreateBlur(SKBlurStyle.Normal,4);
                pen.MaskFilter=blur;pen.Color=color.WithAlpha(115);pen.StrokeWidth=7;
                dc.DrawPath(line,pen);
                pen.MaskFilter=null;
            }
            pen.Color=color.WithAlpha(37);pen.StrokeWidth=5;dc.DrawPath(line,pen);
            pen.Color=color;pen.StrokeWidth=1.55f;dc.DrawPath(line,pen);
        }
        return Freeze(b);
    }
}
