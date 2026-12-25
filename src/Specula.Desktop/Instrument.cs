using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Specula.UiLab;
using Specula.Instruments;

namespace Specula.Desktop;

// F2/F3 use the same production surfaces, K5 frames and nameplate as the main panel.
internal static class Instrument
{
    internal static readonly Sources Files=new(Path.Combine(AppContext.BaseDirectory,"Art"),Path.Combine(AppContext.BaseDirectory,"Gauge"));
    internal static double CaseRadius=>Files.Layout.GetProperty("bodyRadius_DIP").GetInt32();
    internal static readonly Skin Metal=new(Files);
    // WindowChrome's uniform-corner path passes this to CreateRoundRectRgn
    // as the ellipse diameter. The WPF drawing uses the actual radius.
    internal static CornerRadius RimClip(double scale=1) => new(2 * CaseRadius * scale);
    static readonly ResourceDictionary Resources=new(){ Source=new Uri("/Specula.Pilot;component/InstrumentScroll.xaml",UriKind.Relative) };
    internal static readonly string Version=typeof(App).Assembly.GetName().Version!.ToString(3);
    internal static readonly string Date=DateTimeOffset.Parse(typeof(App).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .Single(x=>x.Key=="PilotBuiltUtc").Value!).ToOffset(TimeSpan.FromHours(3)).ToString("dd.MM.yyyy");
    internal static Image Stamp()=>new(){Source=Setup.MetalStamp.Strike($"v{Version}  ·  {Date}"),Width=235,Height=22,
        ToolTip=$"SPECULA {Version} · сборка {Date} МСК"};
    internal static Brush Ink(string color)=>Skin.Ink(color);
    internal static T Place<T>(this Canvas parent,T item,double x,double y,double w,double h) where T:FrameworkElement
    {
        Canvas.SetLeft(item,x);Canvas.SetTop(item,y);item.Width=w;item.Height=h;
        parent.Children.Add(item);return item;
    }
    internal static TextBlock Text(string text,double size=17,string color="#E5D6C1",bool phosphor=false)
    {
        var t=new TextBlock {Text=text,Foreground=Ink(color),FontFamily=new FontFamily(phosphor?"Cascadia Mono, Consolas":"Segoe UI Variable, Segoe UI"),
            FontSize=size,FontWeight=phosphor?FontWeights.Normal:FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap};
        if(phosphor)t.OpacityMask=Phosphor.Matrix;
        else t.Effect=new System.Windows.Media.Effects.DropShadowEffect{ShadowDepth=1.5,BlurRadius=1,Direction=270};
        return t;
    }
    internal static ScrollViewer Scroll(UIElement child)=>new(){Content=child,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,Style=(Style)Resources[typeof(ScrollViewer)]};
    internal static Button Key(string label,Action? command=null,bool bright=false,string? tip=null)
    {
        var key=new GlassKey{Content=label,ToolTip=tip??label,Bright=bright};
        AutomationProperties.SetName(key,tip??label);
        if(command!=null)key.Click+=(_,_)=>command();
        return key;
    }
    internal static void Chrome(Window window, FrameworkElement grip)
    {
        window.WindowStyle=WindowStyle.None;
        window.Background=Ink("#100F0F");
        grip.Cursor=Cursors.SizeAll;
        grip.MouseLeftButtonDown+=(_,e)=>{
            if(e.ClickCount==2 && window.ResizeMode==ResizeMode.CanResize)
                window.WindowState=window.WindowState==WindowState.Maximized?WindowState.Normal:WindowState.Maximized;
            else if(e.LeftButton==MouseButtonState.Pressed) window.DragMove();
            e.Handled=true;
        };
    }
    internal static PanelFace Header(Window w, string title, double width=980,double height=734)
    {
        w.Title=title;w.ResizeMode=ResizeMode.NoResize;w.ShowInTaskbar=false;
        w.WindowStartupLocation=WindowStartupLocation.CenterOwner;
        var area=SystemParameters.WorkArea;
        double scale=Math.Min(1,Math.Min((area.Width-12)/width,(area.Height-12)/height));
        w.Width=width*scale;w.Height=height*scale;
        var face=new PanelFace("body"){Width=width,Height=height};
        w.Content=new Viewbox{Child=face,Stretch=Stretch.Uniform};
        var grip=face.Place(new Canvas{Background=Brushes.Transparent},19,19,width-98,56);
        var brand=grip.Place(new Image{Source=Files.Image("brand-nameplate")},12,5,width*.467,46);
        var heading=grip.Place(Text(title.ToUpperInvariant(),width>880?20:16),width*.508,15,width*.47-122,32);
        heading.TextAlignment=TextAlignment.Center;
        heading.TextWrapping=TextWrapping.NoWrap;heading.TextTrimming=TextTrimming.CharacterEllipsis;
        grip.Place(new Border{Background=Ink("#938471")},width*.50,11,1,34);
        Chrome(w,grip);
        System.Windows.Shell.WindowChrome.SetWindowChrome(w,new System.Windows.Shell.WindowChrome{
            CaptionHeight=0,ResizeBorderThickness=new Thickness(0),GlassFrameThickness=new Thickness(0),
            CornerRadius=RimClip(scale),UseAeroCaptionButtons=false});
        var x=face.Place(Key("×",w.Close,false,"Закрыть · Esc"),width-114,13.5,KeyGeometry.UtilityWidth,KeyGeometry.Height);
        x.FontSize=25;
        w.PreviewKeyDown+=(_,e)=>{if(e.Key==System.Windows.Input.Key.Escape){e.Handled=true;w.Close();}};
        w.Closed+=(_,_)=>{if(w.Owner is { IsVisible:true } parent)parent.Dispatcher.BeginInvoke(new Action(()=>parent.Focus()));};
        return face;
    }
    internal static Button Footer(Canvas face,Window window)
    {
        double y=face.Height-106;
        face.Place(new PanelFace(),22,y,face.Width-44,86);
        face.Place(Text("Esc",16),face.Width-74,y+32,39,26);
        return face.Place(Key("Закрыть",window.Close),face.Width-364,y+10,KeyGeometry.FooterWidth,KeyGeometry.Height);
    }
    internal static void Dress(Window window,StackPanel body,string title,double width=830,double height=625)
    {
        window.Content=null;
        if(body.Parent is ScrollViewer old)old.Content=null;
        var face=Header(window,title,width,height);
        face.Place(new PanelFace(),22,74,width-44,height-96);
        foreach(var t in body.Children.OfType<TextBlock>()){
            t.Foreground=Ink("#DAEADD");t.FontSize=17;t.FontFamily=new FontFamily("Segoe UI Variable, Segoe UI");
        }
        face.Place(Scroll(body),40,92,width-80,height-132);
    }
    internal static void Field(System.Windows.Controls.Control field)
    {
        field.Background=Phosphor.Glass;field.Foreground=Ink("#98FFD0");field.BorderBrush=Ink("#756B59");
        field.FontSize=16;field.FontFamily=new FontFamily("Consolas");field.Padding=new Thickness(9,5,9,5);
        if(field is TextBox t)t.CaretBrush=field.Foreground;
        if(field is PasswordBox p)p.CaretBrush=field.Foreground;
    }
}

internal sealed class PanelFace(string type="panel") : Canvas
{
    protected override void OnRender(DrawingContext dc)
    {
        var r=new Rect(RenderSize);if(r.Width<30 || r.Height<30)return;
        if(type=="header"){
            r.Height+=70;
            Instrument.Metal.Shell(dc,r,VisualTreeHelper.GetDpi(this).DpiScaleX,true,lightHeight:930);
        }else if(type=="crt"){
            if(r.Height>=140) {
                Instrument.Metal.Glass(dc,r,false);
                Instrument.Metal.Glass(dc,r,true);
            } else {
                dc.DrawRoundedRectangle(Phosphor.Glass,new Pen(Skin.Ink("#766246"),1.7),r,12,12);
                dc.DrawRoundedRectangle(Phosphor.Scan,null,r,12,12);
            }
        }else Instrument.Metal.Shell(dc,r,VisualTreeHelper.GetDpi(this).DpiScaleX,type=="body");
    }
}

internal sealed class GlassKey : Button
{
    static readonly System.Collections.Generic.Dictionary<string,BitmapSource> Frames=[];
    internal bool Caution;
    bool bright;
    internal bool Bright {get=>bright;set{if(bright!=value){bright=value;InvalidateVisual();}}}
    public GlassKey()
    {
        Template=new ControlTemplate(typeof(Button)){VisualTree=new FrameworkElementFactory(typeof(Grid))};
        FocusVisualStyle=null;Cursor=Cursors.Hand;FontSize=19;Height=KeyGeometry.Height;
    }
    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if(e.Property==IsPressedProperty||e.Property==IsEnabledProperty||e.Property==IsMouseOverProperty||
           e.Property==IsKeyboardFocusedProperty||e.Property==ContentProperty)InvalidateVisual();
    }
    protected override void OnRender(DrawingContext dc)
    {
        var rect=new Rect(RenderSize);if(rect.IsEmpty||rect.Width<1||rect.Height<1)return;
        var mode=!IsEnabled?"disabled":IsPressed?"pressed":Bright?"selected":IsMouseOver||IsKeyboardFocused?"hover":"rest";
        if(!Frames.TryGetValue(mode,out var image)){
            using var optics=new Optics(Instrument.Files);
            image=Frames[mode]=optics.Render(new Light(mode,mode=="selected"?1:mode=="rest"?.65:.83),3);
        }
        dc.DrawRectangle(Brushes.Transparent,null,rect);
        double cap=KeyGeometry.Cap(rect.Width);
        KeyGeometry.Draw(dc,image,RenderSize);
        if(Caution && IsEnabled){
            var edge=new Pen(Skin.Ink("#CB8B39"),1.8);
            foreach(var x0 in new[]{cap*.65,rect.Width-cap*.65})
                dc.DrawLine(edge,new(x0,rect.Height*.32),new(x0,rect.Height*.68));
        }
        var label=Content?.ToString()??"";
        var face=new Typeface(new FontFamily("Segoe UI Variable, Segoe UI"),FontStyles.Normal,FontWeights.SemiBold,FontStretches.Normal);
        double dpi=VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var (text,origin,_)=KeyGeometry.Layout(label,RenderSize,face,FontSize,Skin.Ink("#080808"),dpi,IsPressed);
        dc.DrawText(text,origin+new Vector(.4,1.3));
        text.SetForegroundBrush(Skin.Ink(!IsEnabled?"#898880":Bright?"#FFF0D0":Caution?"#BAAB94":"#CBE8F2"));
        dc.DrawText(text,origin);
        if(IsKeyboardFocused)dc.DrawRoundedRectangle(null,new Pen(Skin.Ink("#AAFFF1"),1.6),Rect.Inflate(rect,-6,-6),6,6);
    }
}
