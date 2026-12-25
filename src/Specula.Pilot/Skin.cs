using System.Globalization;
namespace Specula.UiLab;

internal sealed class Skin(Sources src)
{
    internal static readonly PrecisionArt Art=PrecisionWindow.Art;
    internal static Brush Ink(string color)=>Art.Tint(color);
    internal static readonly CultureInfo Culture=CultureInfo.GetCultureInfo("ru-RU");

    internal static void Text(DrawingContext dc,string text,double x,double y,double size,string color,
        double dpi,double limit=0,bool bold=false,bool mono=false,TextAlignment alignment=TextAlignment.Left)
    {
        var face=new Typeface(new FontFamily(mono?"Cascadia Mono, Consolas":"Segoe UI Variable, Segoe UI"),
            FontStyles.Normal,bold?FontWeights.SemiBold:FontWeights.Normal,FontStretches.Normal);
        var label=new FormattedText(text,Culture,FlowDirection.LeftToRight,face,size,Ink(color),dpi);
        if(limit>0) { label.MaxTextWidth=limit;label.MaxLineCount=1;label.Trimming=TextTrimming.CharacterEllipsis; }
        label.TextAlignment=alignment;
        dc.DrawText(label,new Point(x,y));
    }

    readonly Dictionary<string,BitmapSource[,]> cuts=[];
    internal void Nine(DrawingContext dc,string name,Rect r,int inset,double edge)
    {
        if(!cuts.TryGetValue(name,out var tiles)) {
            var b=src.Image(name);
            tiles=new BitmapSource[3,3];
            int[] x=[0,inset,b.PixelWidth-inset,b.PixelWidth],y=[0,inset,b.PixelHeight-inset,b.PixelHeight];
            for(int j=0;j<3;j++)
            for(int i=0;i<3;i++) {
                var cell=new CroppedBitmap(b,new(x[i],y[j],x[i+1]-x[i],y[j+1]-y[j]));
                cell.Freeze();tiles[j,i]=cell;
            }
            cuts.Add(name,tiles);
        }
        double[] xx=[r.X,r.X+edge,r.Right-edge,r.Right],yy=[r.Y,r.Y+edge,r.Bottom-edge,r.Bottom];
        for(int j=0;j<3;j++)
        for(int i=0;i<3;i++)
            dc.DrawImage(tiles[j,i],new Rect(xx[i],yy[j],xx[i+1]-xx[i],yy[j+1]-yy[j]));
    }

    readonly Dictionary<string,(int Side,byte[] Pixels)> textures=[];
    internal int MaterialBuilds;
    internal void Shell(DrawingContext dc,Rect rect,double scale,bool outer=false,bool footer=false,double? lightHeight=null)
    {
        string key=outer || footer?"body":"panel";
        int side=(int)Math.Round(256*scale);
        if(!textures.TryGetValue(key,out var tile) || tile.Side!=side) {
            var map=Sources.Area(src.Image(key),side,side,scale);
            tile=(side,new byte[side*side*4]);
            map.CopyPixels(tile.Pixels,4*side,0);
            textures[key]=tile;
        }
        int w=(int)Math.Round(rect.Width*scale),h=(int)Math.Round(rect.Height*scale);
        if(w<=0||h<=0) return;
        static int Reflect(int n,int width)=>n/width%2==0?n%width:width-1-n%width;
        static double Sq(double x)=>x*x;
        static byte Gain(double n)=>(byte)Math.Min(255,Math.Round(n));
        double[] light=Enumerable.Range(0,w).Select(x=>Math.Exp(-Sq((x/(double)w-.27)/.49))).ToArray();
        byte[] pixels=new byte[w*h*4];
        var add=src.Layout.GetProperty("ambientLight").GetProperty("body_rgb_add");
        int ar=outer?add[0].GetInt32():0,ag=outer?add[1].GetInt32():0,ab=outer?add[2].GetInt32():0;
        for(int y=0;y<h;y++) {
            double t=y/(lightHeight*scale??h);
            double ambient=outer?1.09+.18*Math.Exp(-Sq((t-.91)/.16)):.78+.14*(1-t);
            double grad=outer?.35*Math.Exp(-Sq((t-.04)/.28)):0;
            int row=Reflect(y,side)*side;
            for(int x=0;x<w;x++) {
                int a=(row+Reflect(x,side))*4,b=(y*w+x)*4;
                double gain=ambient+light[x]*grad;
                pixels[b]=Gain(tile.Pixels[a]*gain+ab);
                pixels[b+1]=Gain(tile.Pixels[a+1]*gain+ag);
                pixels[b+2]=Gain(tile.Pixels[a+2]*gain+ar);
                pixels[b+3]=255;
            }
        }
        var radius=outer?src.Layout.GetProperty("bodyRadius_DIP").GetInt32():12;
        dc.PushClip(new RectangleGeometry(rect,radius,radius));
        dc.DrawImage(Sources.Pixels(w,h,pixels,scale),rect);
        dc.Pop();
        int inset=src.Layout.GetProperty(outer?"rimNineSlicePx_at2x":"panelNineSlicePx_at2x").GetInt32();
        Nine(dc,outer?"body-rim":"panel-rim",rect,inset,inset/2d);
        MaterialBuilds++;
    }
    internal void Glass(DrawingContext dc,Rect r,bool optics)
    {
        var inside=Rect.Inflate(r,-15,-15);
        dc.PushClip(new RectangleGeometry(inside,32,32));
        dc.DrawImage(src.Image(optics?"glass-reflection":"glass"),inside);
        dc.Pop();
        if(!optics)return;
        dc.PushClip(new RectangleGeometry(inside,32,32));
        var shade = new RadialGradientBrush(Color.FromArgb(0,0,9,7),Color.FromArgb(61,0,8,7))
            { RadiusX=.66,RadiusY=.68 };
        dc.DrawRectangle(shade,null,inside);
        dc.DrawRectangle(Instruments.Phosphor.Mesh,null,inside);
        dc.DrawRectangle(Instruments.Phosphor.Scan,null,inside);
        dc.Pop();
        Nine(dc,"crt-top-reflection",r,68,68);
        Nine(dc,"crt-bezel_overlay",r,68,68);
    }
}

// The P6 face stays clean. All geometry is in the 1744 x 872 native space.
internal sealed class Meter(Sources files) : FrameworkElement
{
    MeterRange range=new(null,false,new LogAxis(10,200,true),1);
    internal double? Value=>range.Value;
    internal LogAxis Axis=>range.Axis;
    internal static double? Angle(double? v,LogAxis? axis=null)=>v is double n && double.IsFinite(n) && n>=0
        ? -65+(axis??MeterRange.Scale(n).Axis).Position(n)*130 : null;
    // The mechanical rest lies outside the calibrated -65°..65° scale.
    internal double NeedleAngle => Angle(Value,Axis) ?? -74;
    internal static double? Current(PrecisionReading reading)=>reading.HasCurrentResult
        ? MeterRange.ValidValue(reading.SlotObservation) : null;
    internal string FaceLabel=>"HTTPS мс";
    internal bool DirectPath=>range.Direct;
    internal string PathLabel=>DirectPath?"ПРЯМОЙ":"WORKING";
    // The legacy chart axis argument is deliberately ignored.
    internal void Set(PrecisionReading reading,bool directPath=false,LogAxis? axis=null,Model? history=null)
    {
        var next=MeterRange.Select(reading,directPath,history);
        if(next==range && ToolTip!=null)return;
        range=next;
        var text=(range.Direct?"Прямой HTTPS · ":"HTTPS рабочего туннеля · ")+(Value is double x
            ? x.ToString("R",Skin.Culture)+" мс" : "нет текущего значения · стрелка вне шкалы")+
            $" · шкала 0–{Axis.Top.ToString("G",Skin.Culture)} мс · деления {range.Factor} · логарифмическая от {Axis.Floor.ToString("G",Skin.Culture)} мс";
        ToolTip=text;
        System.Windows.Automation.AutomationProperties.SetName(this,text);
        InvalidateVisual();
    }
    BitmapSource? face;
    protected override void OnRender(DrawingContext dc)
    {
        var a=Skin.Art;
        var g=files.Gauge;
        var cal=g.GetProperty("reference_calibration");
        double s=cal.GetProperty("uniform_scale").GetDouble();
        double x=g.GetProperty("pivot_px")[0].GetDouble(),y=g.GetProperty("pivot_px")[1].GetDouble();
        var label=g.GetProperty("label");
        var old=cal.GetProperty("existing_p3_3_pivot_px");
        if(cal.GetProperty("max_ms").GetInt32()<=0 ||
           cal.GetProperty("min_angle_deg_from_up").GetInt32()!=Angle(0) ||
           cal.GetProperty("max_angle_deg_from_up").GetInt32()!=65)
            throw new InvalidDataException("Calibration mismatch");
        var r=PrecisionArt.Fit(new Rect(RenderSize),2);
        double dpi=VisualTreeHelper.GetDpi(this).DpiScaleX;
        int height=Math.Max(1,(int)Math.Round(r.Height*dpi));
        if(face==null || face.PixelHeight!=height)
            face=Sources.Area(files.Image("face"),2*height,height,dpi);
        dc.PushTransform(new TranslateTransform(r.X,r.Y));
        dc.PushTransform(new ScaleTransform(r.Width/1744,r.Width/1744));
        dc.DrawImage(face,new Rect(0,0,1744,872));
        var ink=a.Tint("#242018");
        Point Tick(double n,string radius)
        {
            double length=cal.GetProperty(radius).GetDouble();
            double angle=Angle(n,Axis)!.Value*Math.PI/180;
            return new Point(x+Math.Sin(angle)*length,y-Math.Cos(angle)*length);
        }
        // Reserve both ends, then 20 and 50 ms. Demote a crowded caption to
        // a tick instead of overwriting either neighbour on the small dial.
        var occupied=new List<Rect>();
        var font=new Typeface(new FontFamily("Segoe UI"),FontStyles.Normal,FontWeights.SemiBold,FontStretches.Normal);
        foreach(var (n,caption) in range.Marks().OrderBy(t=>t.Ms==0 || t.Ms==Axis.Top?0:
            t.Ms is 20 or 50?1:t.Ms==Axis.Floor?2:3)) {
            bool big=false;
            if(caption!=null) {
                var point=Tick(n,"number_center_radius_px");
                var text=new FormattedText(caption,Skin.Culture,FlowDirection.LeftToRight,font,34*s,ink,dpi);
                // The long right-hand label otherwise touches the last tick.
                var radial=point-new Point(x,y);
                radial.Normalize();
                double clearance=cal.GetProperty("outer_tick_radius_px").GetDouble()+12+
                    (Math.Abs(radial.X)*text.Width+Math.Abs(radial.Y)*text.Extent)/2;
                point+=radial*Math.Max(0,clearance-cal.GetProperty("number_center_radius_px").GetDouble());
                var origin=new Point(point.X-text.Width/2,point.Y-text.Height/2);
                var bounds=new Rect(origin.X-5,point.Y-text.Extent/2-4,text.Width+10,text.Extent+8);
                // On the ×100 range the decimals 0,2 and 0,5 can compete.
                // Keep their angles, staggering the second number radially.
                if(n is 20 or 50 && occupied.Any(b=>b.IntersectsWith(bounds))) {
                    origin+=radial*32;
                    bounds.Offset(radial*32);
                }
                if(!occupied.Any(b=>b.IntersectsWith(bounds))) {
                    occupied.Add(bounds);
                    dc.DrawText(text,origin);
                    big=true;
                }
            }
            dc.DrawLine(new Pen(ink,s*(big?5:3.2)),Tick(n,big?"major_tick_inner_radius_px":"minor_tick_inner_radius_px"),
                Tick(n,"outer_tick_radius_px"));
        }
        var center=label.GetProperty("center_px");
        PrecisionText.Center(dc,this,FaceLabel,new Point(center[0].GetDouble(),center[1].GetDouble()),
            label.GetProperty("preview_font_px").GetDouble(),ink,true);
        dc.PushTransform(new RotateTransform(NeedleAngle,x,y));
        a.Paint(dc,"gauge-needle_neutral",new Rect(x-s*old[0].GetDouble(),y-s*old[1].GetDouble(),1032*s,588*s));
        dc.Pop();
        double d=g.GetProperty("hub_cap").GetProperty("diameter_px").GetDouble();
        dc.DrawImage(files.Image("hub"),new Rect(x-d/2,y-d/2,d,d));
        dc.Pop();dc.Pop();
        // Board draws PathLabel in the middle of this same 244-DIP strip.
        InstrumentText.Label(dc,43,129,"Шкала "+range.Factor,range.Multiplier>=1000?11:13,"#F5EFE6",dpi,alignment:TextAlignment.Center);
        var number=range.Number;
        InstrumentText.Label(dc,202,129,number,number.Length>10?11:13,"#F5EFE6",dpi,alignment:TextAlignment.Center);
    }
}
