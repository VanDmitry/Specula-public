using System.IO;
using System.Windows.Media.Imaging;
using Specula.Setup;

internal static class MotionReview
{
    internal static void Run(string dir)
    {
        Directory.CreateDirectory(dir);
        var iris=new Aperture();
        var last=-1;
        double max=0;
        var clock=System.Diagnostics.Stopwatch.StartNew();
        var log=new List<string>{"step,area_px,mean_abs_delta,render_ms,command,position,area_fraction,error_pp"};
        byte[] previous=new byte[384*384*4],current=new byte[previous.Length];
        var hashes=new byte[201][];
        var areas=new int[201];
        for(int i=0;i<=200;i++)
        {
            clock.Restart();
            var img=iris.Draw(i/200d);
            clock.Stop();
            if(iris.ExposedPixels<=last || (i==0 && iris.ExposedPixels!=0) || (i==200 && iris.ExposedPixels!=37285))throw new Exception("closing at "+i);
            last=iris.ExposedPixels;
            img.CopyPixels(current,1536,0);
            areas[i]=last;
            hashes[i]=System.Security.Cryptography.SHA256.HashData(current);
            long sum=0;
            if(i!=0)for(int j=0;j<current.Length;j+=4)sum+=Math.Abs(current[j+1]-previous[j+1]);
            double mae=sum/(384d*384);
            max=Math.Max(max,mae);
            log.Add(FormattableString.Invariant($"{i},{last},{mae:F4},{clock.Elapsed.TotalMilliseconds:F3}"));
            double area=iris.ExposedPixels/37285d;
            if(Math.Abs(area-i/200d)>.001)throw new Exception("calibration "+i);
            log[^1]+=FormattableString.Invariant($",{i/200d:F3},{iris.Position:F8},{area:F8},{(area-i/200d)*100:F5}");
            (previous,current)=(current,previous);
            if(i%20==0 || i is 1 or 5 or 50 or 150 or 190 or 199)
            {
                var png=new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(img));
                using var stream=File.Create(Path.Combine(dir,$"iris-{i:000}.png"));
                png.Save(stream);
            }
        }
        // Revisit each position after a direction change, including both stops.
        for(int i=200;i>=0;i--)
        {
            iris.Draw(i/200d).CopyPixels(current,1536,0);
            if(iris.ExposedPixels!=areas[i] ||
                !System.Security.Cryptography.SHA256.HashData(current).SequenceEqual(hashes[i]))
                throw new Exception("reverse differs at "+i);
        }
        Console.WriteLine("201 reverse positions: identical BGRA and area");
        foreach(var (name,state,level) in new (string,string,int)[]{
            ("01","error",3),("02","cyan",3),("03","amber",3),("04","lime",3),
            ("05","cyan",6),("06","lime",6),("07","stopped",3)})
        {
            var png=new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(InitiumOptics.Lamp(state,level)));
            using var stream=File.Create(Path.Combine(dir,"setup-"+name+".png"));
            png.Save(stream);
        }
        File.WriteAllLines(Path.Combine(dir,"motion.csv"),log);
        Console.WriteLine($"201 positions, final area {last}, peak delta {max:F3}");
    }
}
