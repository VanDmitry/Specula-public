using Specula.Instruments;

namespace Specula.UiLab;

internal static class InstrumentText
{
    internal static void Well(DrawingContext dc, Rect box, double radius)
    {
        var bevel = new LinearGradientBrush {StartPoint=new(.1,0), EndPoint=new(.14,1)};
        bevel.GradientStops.Add(new(Color.FromRgb(201,184,152),0));
        bevel.GradientStops.Add(new(Color.FromRgb(74,66,59),.15));
        bevel.GradientStops.Add(new(Color.FromRgb(25,23,20),.77));
        bevel.GradientStops.Add(new(Color.FromRgb(145,133,111),1));
        dc.DrawRoundedRectangle(Skin.Ink("#030504"),new Pen(bevel,1.35),Rect.Inflate(box,-.675,-.675),radius,radius);
        var inner = Rect.Inflate(box,-3,-3);
        dc.DrawRoundedRectangle(Phosphor.Glass,new Pen(Skin.Ink("#102C21"),.7),inner,radius-2,radius-2);
        dc.DrawRoundedRectangle(Phosphor.Mesh,null,inner,radius-2,radius-2);
        dc.DrawLine(new Pen(Skin.Ink("#365447"),.65),new(inner.X+radius,inner.Y),new(inner.Right-radius,inner.Y));
    }

    // Seven strokes, in the order top, upper right, lower right, bottom,
    // lower left, upper left and centre. Missing samples have no clock digits.
    static readonly byte[] Numerals = [63,6,91,79,102,109,125,7,127,111];
    internal static void Clock(DrawingContext dc, Point center, string text, double height, bool dim = false)
    {
        double advance=height*.73;
        double Units(char c)=>c switch { ':' or '.' => .50, ' ' => .43, _ => 1 };
        double x = center.X - advance * text.Sum(Units) / 2;
        double y = center.Y - height/2;
        var ink=Skin.Ink(dim?"#7EAB99":"#A7FFBF");
        var stroke=new Pen(ink,height*.094) {StartLineCap=PenLineCap.Round,EndLineCap=PenLineCap.Round};
        var spill=new Pen(new SolidColorBrush(Color.FromArgb(22,61,237,135)),height*.234);
        var off=new Pen(Skin.Ink("#0C231A"),height*.075);
        foreach(char c in text)
        {
            double mid=x+advance*Units(c)/2;
            if(c is ':' or '.')
            {
                if(c==':') dc.DrawEllipse(ink,null,new(mid,y+height*.31),1,1);
                dc.DrawEllipse(ink,null,new(mid,y+height*(c==':'?.72:.98)),1,1);
            }
            else if(c=='—') dc.DrawLine(stroke,new(mid-6,center.Y),new(mid+6,center.Y));
            else if(char.IsAsciiDigit(c))
            {
                byte bits=Numerals[c-'0'];
                Point At(double a,double b)=>new(mid+height*(a-.23+.085*(.5-b)),y+height*b);
                void S(int bit,double a,double b,double d,double e)
                {
                    if((bits&(1<<bit))==0) { dc.DrawLine(off,At(a,b),At(d,e)); return; }
                    dc.DrawLine(spill,At(a,b),At(d,e));
                    dc.DrawLine(stroke,At(a,b),At(d,e));
                }
                S(0,.06,0,.4,0); S(1,.46,.07,.46,.43); S(2,.46,.57,.46,.93);
                S(3,.06,1,.4,1); S(4,0,.57,0,.93); S(5,0,.07,0,.43); S(6,.06,.5,.4,.5);
            }
            x+=advance*Units(c);
        }
    }

    // Fixed Cyrillic legends on a segmented grid. Unknown characters fall
    // back to the same Unicode matrix as the live values.
    static readonly Dictionary<char,string> Legends = new()
    {
        ['А']="0125 036 345 58", ['Б']="21036785 345", ['В']="012587630 345",
        ['Г']="21036", ['Д']="61258 678 69 8A", ['Е']="2103678 345", ['З']="0125876 345",
        ['И']="036 642 258", ['Й']="036 642 258 BC", ['К']="036 34 42 48",
        ['Л']="61258", ['Н']="036 258 345", ['О']="012587630", ['П']="6301258",
        ['Р']="63012543", ['С']="2103678", ['Т']="012 147", ['У']="035 25876",
        ['Ч']="0345 258", ['Ь']="03678543", ['Ю']="036 34 1258741", ['Я']="85430125 46", [' ']=""
    };
    internal static void Legend(DrawingContext dc,string text,Point origin,double width,double dpi)
    {
        if(!text.All(Legends.ContainsKey)) { Matrix(dc,text,origin,width,19,"#A6FFBC",dpi);return; }
        double step=Math.Min(16,width/text.Length), h=Math.Min(20,step*1.35);
        double x=origin.X+1.5;
        var pen=new Pen(Skin.Ink("#A6FFC2"),1.76){StartLineCap=PenLineCap.Round,EndLineCap=PenLineCap.Round};
        var halo=new Pen(new SolidColorBrush(Color.FromArgb(27,51,255,124)),5.15);
        Point Node(char n)
        {
            double u=n switch {'9'=>0,'A'=>2,'B'=>.58,'C'=>1.42,_=>(n-'0')%3};
            double v=n switch {'9' or 'A'=>2.24,'B' or 'C'=>-.31,_=>(n-'0')/3};
            return new(x+step*.335*u+1.35*(1-v),origin.Y+h*.5*v);
        }
        foreach(char c in text)
        {
            Point? previous=null;
            foreach(char node in Legends[c])
            {
                if(node==' ') { previous=null; continue; }
                Point p=Node(node);
                if(previous is Point q)
                {
                    Vector v=p-q; v.Normalize();
                    dc.DrawLine(halo,q,p);
                    dc.DrawLine(pen,q+v*1.20,p-v*1.20);
                }
                previous=p;
            }
            x+=step;
        }
    }

    internal static void Matrix(DrawingContext dc,string text,Point at,double width,double size,string color,double dpi)
    {
        var face = new Typeface(new FontFamily("Consolas, Segoe UI"),FontStyles.Normal,FontWeights.Normal,FontStretches.Normal);
        var line = new FormattedText(text,Skin.Culture,FlowDirection.LeftToRight,face,size,Skin.Ink(color),dpi);
        // Fit a single status line, keeping every timestamp and state visible.
        if (line.Width>width) line.SetFontSize(size*width/line.Width);
        if (size>=23)
        {
            dc.PushOpacity(.095);
            dc.DrawText(line,at+new Vector(.9,.65));
            dc.DrawText(line,at-new Vector(.9,.65));
            dc.Pop();
        }
        dc.PushOpacityMask(size>=23 ? Phosphor.LargeMatrix : Phosphor.Matrix);
        dc.DrawText(line,at);
        dc.Pop();
    }

    internal static void Label(DrawingContext dc,double x,double y,string text,double size,string color,double dpi,
        bool inset=false,TextAlignment alignment=TextAlignment.Left)
    {
        if (!inset && size>=20) Skin.Text(dc,text,x+.5,y+2.7,size,"#050403",dpi,0,true,false,alignment);
        Skin.Text(dc,text,x,y+(inset?1.15:1.4),size,inset?"#514B43":size>=20?"#544B40":"#000000",dpi,0,true,false,alignment);
        if(inset) Skin.Text(dc,text,x,y-1,size,"#030303",dpi,0,true,false,alignment);
        Skin.Text(dc,text,x,y,size,color,dpi,0,true,false,alignment);
    }

    internal static void Guide(DrawingContext dc,double x,double y,double sign,double length)
    {
        var p=new StreamGeometry();
        using(var path=p.Open())
        {
            path.BeginFigure(new(x,y),false,false);
            path.LineTo(new(x+length*.30,y),true,false);
            path.LineTo(new(x+length*.64,y+sign*11),true,false);
            path.LineTo(new(x+length,y+sign*11),true,false);
        }
        p.Freeze();
        dc.PushTransform(new TranslateTransform(.35,1.35));
        dc.DrawGeometry(null,new Pen(Skin.Ink("#83796C"),1.55),p);
        dc.Pop();
        dc.DrawGeometry(null,new Pen(Skin.Ink("#030303"),2.25),p);
        dc.DrawGeometry(null,new Pen(Skin.Ink("#1D1917"),.75),p);
    }
}
