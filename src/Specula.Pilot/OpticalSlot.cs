namespace Specula.UiLab;

internal sealed partial class Raster
{
    // One workspace per distinct instrument in the batch. The owner outlives all borrowed SKImages.
    internal sealed class OpticalSlot : IDisposable
    {
        readonly Raster local=new("area",1);
        SKBitmap? prefix,work;
        Footprint? plan;
        Pose? previous;
        int previousGain;
        SKRectI active;
        internal long PrefixBuilds,Compositions,Resolves,Hits;
        internal OpticalSlot(Raster source)
        {
            foreach(var pair in source.images) local.images.Add(pair.Key,pair.Value);
        }

        static int Prefix(Pose p)=>p.Group switch {
            "lamp"=>p.Value==0 ? 2 : 1,
            "key"=>2,
            "switch"=>p.Value==0 ? 3 : 2,
            "dial"=>2+3*PrecisionDial.LitCount(p.Dial),
            _=>throw new ArgumentException(p.Group)
        };

        // quantize only the opacity byte actually sent to Skia by P5.2
        static int Gain(Pose p)
        {
            if(p.Group=="dial" || (p.Group is "switch" or "lamp" && p.Value==0)) return 0;
            double gain=p.Group=="key" ? p.State switch {
                "selected"=>1,"pressed"=>.85,"hover"=>.65,"focus" or "rest"=>.35,_=>0
            }:1;
            return (int)Math.Round(gain*p.Light*255);
        }

        static bool SameBase(Pose a,Pose b)=>a.Group==b.Group && a.Value==b.Value &&
            (a.Group!="dial" || Prefix(a)==Prefix(b));

        internal Footprint Update(Pose p,int width,int height)
        {
            var (sw,sh)=p.Native;
            var full=new SKRectI(0,0,sw,sh);
            int gain=Gain(p);
            bool reset=previous==null || !SameBase(previous.Value,p);
            bool structural=reset || previous!.Value.State!=p.State;
            bool resize=reset || plan==null || plan.Width!=width || plan.Height!=height;
            bool change=structural || previousGain!=gain || previous!.Value.Dial!=p.Dial;
            if(reset) {
                if(prefix==null || prefix.Width!=sw || prefix.Height!=sh) {
                    prefix?.Dispose();work?.Dispose();
                    prefix=Buffer(sw,sh); work=Buffer(sw,sh);
                }
                prefix.Erase(SKColors.Transparent);
                Draw(prefix,p,p.Recipe().Take(Prefix(p)),full);
                PrefixBuilds++;
            }
            if(change) {
                // All potentially varying layers, including layers whose opacity is currently zero.
                // Keep intervening static occluders in their original Porter-Duff order.
                if(structural) active=Region(p,full);
                var rect=structural ? full : active;
                if(!rect.IsEmpty) {
                    var src=prefix!.GetPixelSpan();
                    var dst=work!.GetPixelSpan();
                    for(int y=rect.Top;y<rect.Bottom;y++) {
                        int k=y*work.RowBytes+rect.Left*4;
                        src.Slice(k,rect.Width*4).CopyTo(dst.Slice(k));
                    }
                    work.NotifyPixelsChanged();
                    Draw(work,p,p.Recipe().Skip(Prefix(p)),rect);
                    Compositions++;
                }
            }
            if(resize) plan=new(sw,sh,width,height);
            if(change || resize) {
                plan!.Resolve(work!,resize || structural ? full : active,p.State=="disabled"?.55:1);
                Resolves++;
            } else Hits++;
            previous=p; previousGain=gain;
            return plan!;
        }

        static SKRectI Region(Pose p,SKRectI full)
        {
            // Rotation samples the whole native canvas. Never clip to the unrotated knob box.
            if(p.Group=="dial") return full;
            int left=full.Right,top=full.Bottom,right=0,bottom=0;
            foreach(var layer in p.Recipe().Skip(Prefix(p))) {
                if(layer.Id.EndsWith("-base") || layer.Id is "key-cap_unlit" or "switch-lever_on") continue;
                var b=Pack.GetProperty("images").GetProperty(layer.Id).GetProperty("bounds");
                int shift=Offset(p,layer);
                left=Math.Min(left,b[0].GetInt32());top=Math.Min(top,b[1].GetInt32()+shift);
                right=Math.Max(right,b[2].GetInt32());bottom=Math.Max(bottom,b[3].GetInt32()+shift);
            }
            return right==0 ? SKRectI.Empty : new(left,top,Math.Min(right,full.Right),Math.Min(bottom,full.Bottom));
        }

        static int Offset(Pose p,Layer l)=>p.State=="pressed" &&
            l.Id is "key-cap_unlit" or "key-reflection_cap" or "key-emission" or "key-highlight" ? 10 : 0;

        void Draw(SKBitmap target,Pose pose,IEnumerable<Layer> layers,SKRectI rect)
        {
            using var c=new SKCanvas(target);
            c.ClipRect(rect);
            using var paint=new SKPaint{IsAntialias=true};
            foreach(var layer in layers) {
                if(layer.Alpha<=0) continue;
                var b=Pack.GetProperty("images").GetProperty(layer.Id).GetProperty("bounds");
                SKColorFilter? tint=null;
                if(layer.Tint is string color && !local.tints.TryGetValue(color,out tint))
                    local.tints[color]=tint=SKColorFilter.CreateBlendMode(SKColor.Parse(color),SKBlendMode.SrcIn);
                paint.ColorFilter=tint;
                paint.Color=SKColors.White.WithAlpha((byte)Math.Round(layer.Alpha*255));
                c.Save();
                if(layer.Rotation!=0) c.RotateDegrees((float)layer.Rotation,target.Width/2f,target.Height/2f);
                c.DrawImage(local.Source(layer.Id),b[0].GetInt32(),b[1].GetInt32()+Offset(pose,layer),local.filter,paint);
                c.Restore();
            }
            c.Flush();
        }

        public void Dispose()
        {
            prefix?.Dispose();work?.Dispose();
            local.images.Clear();local.Dispose();
        }
    }
}
