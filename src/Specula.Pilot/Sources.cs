global using System.IO;
global using System.Windows;
global using System.Windows.Media;
global using System.Windows.Media.Imaging;
global using System.Windows.Controls;
global using System.Text.Json;
global using SkiaSharp;
using System.Security.Cryptography;

namespace Specula.UiLab;

// Adapter for the original P5 controls. No reference to Desktop or its local profile.
internal static class PrecisionWindow
{
    internal static readonly PrecisionArt Art=new();
}

internal sealed class Sources
{
    const string Panel="SPECULA-P6.1-art", Lens="SPECULA-P6.2-L6-art", Keys="SPECULA-P6.2-K5-art", Rim="SPECULA-P6.3";
    readonly Dictionary<string,string> paths=[];
    internal readonly Dictionary<string,string> Verified=[];
    readonly Dictionary<string,BitmapSource> images=[];
    readonly Dictionary<string,byte[]> planes=[];
    internal readonly JsonElement Styles;
    internal readonly JsonElement Layout;
    internal readonly JsonElement Palette;
    internal string StatusColor(string state)=>Palette.GetProperty(state).GetString()!;
    internal readonly JsonElement Gauge;
    internal Sources(string root,string gauge)
    {
        void Register(string key,string file,string hash) {
            using var stream=File.OpenRead(file);
            string actual=Convert.ToHexString(SHA256.HashData(stream));
            if(!actual.Equals(hash,StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException(key);
            paths.Add(key,file); Verified.Add(key,actual);
        }
        foreach(var (folder,pin) in new[]{
            (Panel,"46A1BC6631F03BDF836BF259C164096E69153E95A9AFF3C5096980087B44033E"),
            (Lens,"6AEDA9B5936E29CE7023A2E5BA013619369E6EC215BDF1FEAD561E404E6F4915"),
            (Keys,"E8113C1EDA08B2AFBDB4537093FDF2DADEC9A3EB3EB3EE77D549104FF07AA413"),
            (Rim,"0527C1F657581111A42D646635562BB63FD80FAA2FDC62BA83204BA163939885")})
        {
            string folderPath=Path.Combine(root,folder);
            string index=Path.Combine(folderPath,"SHA256SUMS.txt");
            Register(folder,index,pin);
            foreach(string row in File.ReadLines(index)) {
                if(row.Length<67) continue;
                string file=row[66..].Trim();
                if(file is "manifest.json" or "layout.json" || file.StartsWith("assets/") ||
                   file.StartsWith("layers/") || file.StartsWith("review/") && (folder==Lens && file.EndsWith("-384.png") ||
                   folder==Keys && file!="review/overview.png"))
                    Register(folder+"/"+file,Path.Combine(folderPath,file),row[..64]);
            }
        }
        JsonElement Doc(string k)=>JsonDocument.Parse(File.ReadAllBytes(paths[k])).RootElement;
        Register("face",Path.Combine(gauge,"frame_blank.png"),"298c0fba70f4c6b88a297b32ef81d819cd2eb755742fc015951747295cf60ac4");
        Register("hub",Path.Combine(gauge,"hub_cap.png"),"348eacf945fb9130162d3e6c6288a700a6cd0dd3c25aa6f30923ae4f38b153cf");
        Register("geometry",Path.Combine(gauge,"geometry.json"),"b9e7f179ddc3b2a4c4d970a0069a5c83684ed2025262d8b5f8198260aed7ed61");
        Gauge=Doc("geometry");
        Palette=Doc(Lens+"/manifest.json").GetProperty("palette");
        Styles=Doc(Keys+"/manifest.json").GetProperty("states");
        Layout=Doc(Rim+"/layout.json");
        Register("pack",Path.Combine(Raster.Root,"pack.json"),"EB7F2C3B1DCC7529FA0D8F4627C35D761FE2397D243A30CAB30B0D326FCC0FC7");
        foreach(var kv in Raster.Pack.GetProperty("images").EnumerateObject()) {
            if(kv.Value.GetProperty("file").GetString() is not string file) continue;
            Register("p5/"+kv.Name,Path.Combine(Raster.Root,file),kv.Value.GetProperty("runtimeSha256").GetString()!);
        }
        foreach(var kv in paths.Where(p=>p.Key.Contains("/layers/")))
            planes[kv.Key]=Read(kv.Key);
    }
    byte[] Read(string k)
    {
        var b=Decode(k);
        var straight=new FormatConvertedBitmap(b,PixelFormats.Bgra32,null,0);
        byte[] bytes=new byte[4*b.PixelWidth*b.PixelHeight];
        straight.CopyPixels(bytes,4*b.PixelWidth,0);
        return bytes;
    }
    BitmapSource Decode(string k)
    {
        using var s=File.OpenRead(paths[k]);
        var b=BitmapFrame.Create(s,BitmapCreateOptions.PreservePixelFormat|BitmapCreateOptions.IgnoreColorProfile,BitmapCacheOption.OnLoad);
        b.Freeze();
        return b;
    }
    internal BitmapSource Image(string key)
    {
        string k=key switch{
            "face" or "hub"=>key,
            "body" or "glass" or "glass-reflection" or "status-body"=>"p5/"+key,
            "body-rim" or "panel-rim"=>Rim+"/assets/"+key+"-2x.png",
            _=>Panel+"/assets/"+key+".png"
        };
        return images.TryGetValue(k,out var b)?b:images[k]=Decode(k);
    }
    internal byte[] Mask(bool lamp,string id)=>planes[(lamp?Lens:Keys)+"/layers/"+id+".png"];
    internal byte[] Reference(bool lamp,string name)=>Read((lamp?Lens:Keys)+"/review/"+name+(lamp?"-384":"")+".png");
    internal static BitmapSource Pixels(int w,int h,byte[] premul,double scale)
    {
        var b=BitmapSource.Create(w,h,96*scale,96*scale,PixelFormats.Pbgra32,null,premul,4*w);
        b.Freeze();
        return b;
    }
    internal static BitmapSource Area(BitmapSource source,int w,int h,double scale)
    {
        using var native=Raster.Buffer(source.PixelWidth,source.PixelHeight);
        var data=new FormatConvertedBitmap(source,PixelFormats.Pbgra32,null,0);
        data.CopyPixels(Int32Rect.Empty,native.GetPixels(),native.ByteCount,native.RowBytes);
        var target=new Footprint(native.Width,native.Height,w,h);
        target.Resolve(native,new(0,0,native.Width,native.Height),1);
        return Pixels(w,h,target.Bytes,scale);
    }
}
