namespace Specula.UiLab;

internal sealed partial class Raster
{
    internal bool UseArea=>mode=="area";
    internal BitmapSource Placed(string group,double w,double h,double light)
    {
        int pw=(int)Math.Round(w*scale),ph=(int)Math.Round(h*scale);
        var key=(group,pw,ph,light);
        if(cache.TryGetValue(key,out var result)) return result;
        var (sw,sh)=Native(group);
        using var native=Draw(group,sw,sh,light,true);
        Rect target=new(0,0,pw,ph);
        if(group!="glass") target=PrecisionArt.Fit(target,(double)sw/sh);
        return cache[key]=Integrate(native,pw,ph,target);
    }

    // Exact rectangular pixel footprint in premultiplied 8-bit space. Empty margins stay transparent.
    internal static BitmapSource Integrate(SKBitmap native,int w,int h,Rect target)
    {
        int sw=native.Width,sh=native.Height;
        var src=native.Bytes;
        var data=new byte[4*w*h];
        double dx=sw/target.Width,dy=sh/target.Height;
        Span<double> acc=stackalloc double[4];
        for(int j=0;j<h;j++)
        for(int i=0;i<w;i++) {
            double left=(i-target.X)*dx,top=(j-target.Y)*dy;
            acc.Clear();
            for(int y=Math.Max(0,(int)Math.Floor(top));y<Math.Min(sh,top+dy);y++)
            for(int x=Math.Max(0,(int)Math.Floor(left));x<Math.Min(sw,left+dx);x++) {
                double area=(Math.Min(x+1,left+dx)-Math.Max(x,left))*(Math.Min(y+1,top+dy)-Math.Max(y,top));
                for(int c=0;c<4;c++) acc[c]+=src[(y*sw+x)*4+c]*area;
            }
            for(int c=0;c<4;c++) data[(j*w+i)*4+c]=(byte)Math.Round(acc[c]/(dx*dy));
        }
        var image=BitmapSource.Create(w,h,96,96,PixelFormats.Pbgra32,null,data,w*4);
        image.Freeze();
        return image;
    }
}
