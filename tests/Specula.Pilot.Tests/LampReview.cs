using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Specula.UiLab;

namespace Specula.Pilot.Tests;

internal static class LampReview
{
    internal static void Run(string output)
    {
        Directory.CreateDirectory(output);
        string root=AppContext.BaseDirectory;
        var files=new Sources(Path.Combine(root,"Art"),Path.Combine(root,"Gauge"));
        using var optics=new Optics(files);
        var rows=new List<string>{"state,level,drive,white_pixels_outside_window,centre_rgb,old_spot_rgb,peak_excess_12px"};
        foreach(var property in files.Palette.EnumerateObject())
        {
            string key=property.Name;
            double normal=key switch {"NoData" or "Disabled"=>0,"Stale" or "Skipped"=>.39,_=>.75};
            for(int level=0;level<=6;level++)
            foreach(double drive in new[]{0d,normal,1d}.Distinct())
            {
                var bmp=optics.Native(new Light(key,drive,level));
                var bytes=bmp.GetPixelSpan().ToArray();
                string Rgb(int i)=>$"{bytes[i+2]:X2}{bytes[i+1]:X2}{bytes[i]:X2}";
                int whites=0;
                for(int y=-104;y<=104;y++)
                for(int x=-104;x<=104;x++)
                {
                    if(x*x+y*y>104*104 || x<0 && y<0)continue;
                    int i=4*((219+y)*384+192+x);
                    if(Math.Min(bytes[i],Math.Min(bytes[i+1],bytes[i+2]))>=200)whites++;
                }
                if(whites!=0) throw new InvalidDataException(key+" white point");
                // Outside the reflected window, an isolated highlight would be
                // brighter than all four neighbours. Restrict to unobstructed glass.
                int peak=0;
                if(level==6)
                for(int y=-86;y<=86;y++)
                for(int x=-86;x<=86;x++)
                {
                    if(x*x+y*y>86*86 || x<0 && y<0)continue;
                    int i=4*((219+y)*384+192+x);
                    for(int j=i;j<i+3;j++)
                    {
                        int high=Math.Max(Math.Max(bytes[j-48],bytes[j+48]),
                            Math.Max(bytes[j-48*384],bytes[j+48*384]));
                        peak=Math.Max(peak,bytes[j]-high);
                    }
                }
                if(peak>10)throw new InvalidDataException(key+" isolated peak "+peak);
                rows.Add(FormattableString.Invariant($"{key},{level},{drive},{whites},{Rgb(4*(219*384+192))},{Rgb(4*(274*384+219))},{(level==6?peak.ToString():"")}"));
                if(level is 3 or 6 && (drive==1 || drive==normal))
                {
                    string mode=drive==1?"palette":"panel";
                    var png=new PngBitmapEncoder();
                    png.Frames.Add(BitmapFrame.Create(BitmapSource.Create(384,384,96,96,PixelFormats.Bgra32,null,bytes,1536)));
                    using var stream=File.Create(Path.Combine(output,$"{mode}-{key}-{level}.png"));
                    png.Save(stream);
                }
            }
        }
        File.WriteAllLines(Path.Combine(output,"lamps.csv"),rows);
    }
}
