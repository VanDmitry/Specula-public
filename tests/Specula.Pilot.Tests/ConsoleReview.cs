using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Threading.Tasks;
using Specula.Desktop;
using Specula.UiLab;
using Specula.Instruments;
using System.Windows.Media;

namespace Specula.Pilot.Tests;
internal static class ConsoleReview
{
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] static extern IntPtr CreateRectRgn(int x,int y,int r,int b);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr region);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] static extern bool PtInRegion(IntPtr region,int x,int y);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern int GetWindowRgn(IntPtr window,IntPtr region);
    internal static void CheckKeys(DependencyObject container,Action<bool,string> check)
    {
        static System.Collections.Generic.IEnumerable<GlassKey> Find(DependencyObject element)
        {
            if(element is GlassKey key && key.IsVisible)yield return key;
            for(int i=0;i<VisualTreeHelper.GetChildrenCount(element);i++)
                foreach(var k in Find(VisualTreeHelper.GetChild(element,i)))yield return k;
        }
        var keys=Find(container).ToArray();
        // The title strip combines navigation with separate window controls.
        foreach(var group in keys.GroupBy(k=>(k.Parent,Canvas.GetTop(k),k.FontSize)))
            check(group.All(k=>k.RenderSize==group.First().RenderSize && k.ActualHeight==67),
                  "button dimensions "+group.First().Content);
        foreach(var column in keys.Where(k=>Canvas.GetTop(k)>210 && Canvas.GetTop(k)<600)
            .GroupBy(k=>(k.Parent,Canvas.GetLeft(k))).Where(g=>g.Count()>1))
            check(column.All(k=>k.RenderSize==column.First().RenderSize),"column dimensions "+column.First().Content);
        if(container is PanelFace {Width:780,Height:397} box)
            check(Math.Abs(keys.Where(k=>Canvas.GetTop(k)>300).Average(k=>Canvas.GetLeft(k)+k.ActualWidth/2)-box.Width/2)<.5,
                "confirmation actions centered");
        foreach(var k in keys)
            CheckInk(k.Content?.ToString()??"",k.RenderSize,k.FontSize,check);
    }
    internal static void CheckInk(string caption,Size key,double font,Action<bool,string> check)
    {
        var face=new Typeface(new FontFamily("Segoe UI Variable, Segoe UI"),FontStyles.Normal,FontWeights.SemiBold,FontStretches.Normal);
        foreach(double dpi in new[]{1d,1.25,1.5,2})
        foreach(bool pressed in new[]{false,true})
        {
            var (_,_,ink)=KeyGeometry.Layout(caption,key,face,font,Brushes.White,dpi,pressed);
            if(!KeyGeometry.Fits(ink,key))
                throw new InvalidDataException($"gap {caption} {key} {ink} {dpi} {pressed}");
        }
        check(true,"caption inset "+caption);
    }

    internal static void CheckFrame(Window window,Action<bool,string> check)
    {
        var handle=new System.Windows.Interop.WindowInteropHelper(window).Handle;
        var region=CreateRectRgn(0,0,1,1);
        try{
            int shape=GetWindowRgn(handle,region);
            double dpi=Capture.Dpi(window)/96d;
            int x=(int)Math.Round(window.ActualWidth*dpi)-1,y=(int)Math.Round(window.ActualHeight*dpi)-1;
            check(shape==3 && !PtInRegion(region,1,1) && !PtInRegion(region,x-1,1)
                && !PtInRegion(region,1,y-1) && !PtInRegion(region,x-1,y-1) && PtInRegion(region,x/2,y/2)
                && PtInRegion(region,x/2,1) && PtInRegion(region,1,y/2),"native rounded corners "+window.Title.Split('·')[0]+" shape "+shape);
            // Check every boundary pixel in all four quadrants, not just
            // the extreme points. The outer metal rim is a 28 DIP arc.
            double scale=window.Content is Viewbox {Child:PanelFace body}
                ? Math.Min(window.ActualWidth/body.Width,window.ActualHeight/body.Height) : 1;
            double radius=28*scale*dpi,spill=0,cut=0;
            for(int j=0;j<Math.Ceiling(radius);j++)
            for(int i=0;i<Math.Ceiling(radius);i++){
                double distance=Math.Sqrt(Math.Pow(radius-i-.5,2)+Math.Pow(radius-j-.5,2))-radius;
                for(int corner=0;corner<4;corner++){
                    bool inside=PtInRegion(region,(corner&1)==0?i:x-i,(corner&2)==0?j:y-j);
                    if(inside)spill=Math.Max(spill,distance);
                    else cut=Math.Max(cut,-distance);
                }
            }
            check(spill<=1.5 && cut<=1.5,FormattableString.Invariant(
                $"rim contour {window.Title.Split('·')[0]} spill={spill:F2}px cut={cut:F2}px"));
        }finally{DeleteObject(region);}
        if(window.Content is Viewbox {Child:PanelFace panel}){
            CheckKeys(panel,check);
            var header=panel.Children.OfType<Canvas>().First();
            var badge=header.Children.OfType<Image>().Single();
            var heading=header.Children.OfType<TextBlock>().Single();
            var close=panel.Children.OfType<Button>().First();
            double Middle(FrameworkElement el)=>el.TranslatePoint(new Point(0,el.ActualHeight/2),panel).Y;
            check(Math.Abs(Middle(badge)-Middle(close))<=1 && Math.Abs(Middle(heading)-Middle(close))<=3 &&
                Canvas.GetLeft(badge)+badge.Width<Canvas.GetLeft(heading) &&
                Canvas.GetLeft(header)+Canvas.GetLeft(heading)+heading.Width<Canvas.GetLeft(close),
                "header clearance "+window.Title);
            Rect Bounds(FrameworkElement el)=>new(Canvas.GetLeft(el),Canvas.GetTop(el),el.Width,el.Height);
            var sockets=panel.Children.OfType<PanelFace>().ToArray();
            foreach(var child in panel.Children.OfType<FrameworkElement>()
                .Where(e=>e.Visibility==Visibility.Visible && (e is GlassKey || e is PanelFace || e is ScrollViewer))){
                var box=Bounds(child);
                foreach(var socket in sockets.Where(s=>s!=child)){
                    var regionBox=Bounds(socket);
                    if(box.Contains(regionBox)||!regionBox.Contains(new Point(box.X+box.Width/2,box.Y+box.Height/2)))continue;
                    // Key sprites include transparent space around their hardware.
                    int gap=child is GlassKey?9:16;
                    check(Rect.Inflate(regionBox,-gap,-gap).Contains(box),
                        $"mounted inset {child.GetType().Name} in {window.Title}");
                }
            }
            foreach(var frame in panel.Children.OfType<PanelFace>()){
                var rect=new Rect(Canvas.GetLeft(frame),Canvas.GetTop(frame),frame.Width,frame.Height);
                check(new Rect(20,20,panel.Width-40,panel.Height-40).Contains(rect),"case inset "+window.Title);
            }
        }
    }

    internal static async Task Exercise(MainWindow owner, string output,Action<bool,string> check)
    {
        async Task Record(Window window,string name,Action? action=null)
        {
            window.Owner=owner;window.WindowStartupLocation=WindowStartupLocation.Manual;
            window.ShowActivated=false;window.Left=owner.Left;window.Top=owner.Top;
            window.Show();
            action?.Invoke();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            CheckFrame(window,check);
            var image=Capture.Wpf((FrameworkElement)window.Content,1);
            var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(image));
            using(var file=File.Create(Path.Combine(output,name+".png")))png.Save(file);
            var args=new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(window)!,0,Key.Escape)
                {RoutedEvent=UIElement.PreviewKeyDownEvent};
            window.RaiseEvent(args);
            check(args.Handled && !window.IsVisible && owner.IsVisible,"Esc "+name);
        }
        var local=new RuntimeState(Path.Combine(output,"dialog-stand"));
        local.Initialize();local.EnsureProfile();
        void Modal(Action open,string name,string expected){
            string? captured=null;
            owner.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,new Action(()=>{
                var dialog=Application.Current.Windows.OfType<Window>().Single(w=>w.IsVisible && w!=owner);
                captured=dialog.Title;
                CheckFrame(dialog,check);
                var png=new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(Capture.Wpf((FrameworkElement)dialog.Content,1)));
                using(var stream=File.Create(Path.Combine(output,name+".png")))png.Save(stream);
                var escape=new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(dialog)!,0,Key.Escape)
                    {RoutedEvent=UIElement.PreviewKeyDownEvent};
                dialog.RaiseEvent(escape);
                if(dialog.IsVisible){captured=null;dialog.Close();}
            }));
            open();
            check(captured==expected,"modal Esc "+name);
        }
        Modal(()=>owner.ShowChannelEditor(local),"bench-channels","Настройка каналов");
        Modal(()=>Enrollment.Open(owner,local),"bench-lan","Локальная сеть");
        MessageBoxResult decision=MessageBoxResult.Yes;
        Modal(()=>decision=Notice.Show(owner,"Остановить наблюдение? Участие и история сохранятся.",
            "SPECULA",MessageBoxButton.YesNo),"bench-confirm","SPECULA");
        check(decision==MessageBoxResult.Cancel && local.Consent==null && !local.CanTransmit,"dismiss does not grant consent");
        var bar=(PanelFace)((DockPanel)owner.Content).Children[0];
        var keys=bar.Children.OfType<GlassKey>().ToArray();
        CheckKeys(bar,check);
        CheckInk("УПРАВЛЕНИЕ",new Size(160,KeyGeometry.Height),17,check);
        CheckInk("❐",new Size(KeyGeometry.UtilityWidth,KeyGeometry.Height),23,check);
        check(keys.All(b=>Canvas.GetTop(b)>=16 && Canvas.GetTop(b)+b.Height<=bar.Height) &&
            keys.Take(3).All(k=>k.RenderSize==keys[0].RenderSize) &&
            keys.Skip(3).All(k=>k.RenderSize==keys[3].RenderSize),"header key margins and sizing");
        var logo=bar.Children.OfType<Image>().Single();
        check(Math.Abs(Canvas.GetTop(logo)+logo.Height/2-57)<=.5 &&
              keys.All(k=>Math.Abs(Canvas.GetTop(k)+k.Height/2-57)<=.5) &&
              Canvas.GetTop(bar.Children.OfType<StackPanel>().Single())+25==57,"inner rail center");
        var dies=bar.Children.OfType<StackPanel>().Single().Children.OfType<Image>().ToArray();
        check(dies.Length==2 && dies.All(i=>Capture.Raw((BitmapSource)i.Source).Count(v=>v>40)>1000),"visible version and date relief");
        await Record(owner.Management(new("НА ПАУЗЕ","16.12.2026 16:23:27","",true,false,true,"Возобновить")),"bench-paused");
        await Record(owner.Management(new("ОСТАНОВЛЕНО","—","",true,false,false)),"bench-stopped");
        await Record(owner.Management(new("АКТИВНО","16.12 16:23:27","",false,true,true,"Начать",true)),"bench-active");
        var p=ObservationParameters.For(new Settings());
        var at=owner.Precision.Board.State.Time(owner.Precision.Board.State.Index);
        await Record(new ObservationDialog(p,false,at,false,()=>{}),"bench-snapshot");
        var grid=new ObservationDialog(p,false,at,true);
        await Record(grid,"bench-diagnostics",()=>grid.Select(1));
        await Record(new ObservationDialog(null,true,at,true),"bench-history");
        var journal=new ObservationDialog(p,false,at,false,()=>{},()=>{},()=>{});
        await Record(journal,"bench-journal",()=>journal.Select(2));
        var ui=new ObservationDialog(p,false,at,false,()=>{},()=>{},()=>{});
        await Record(ui,"bench-precision",()=>ui.Select(3));
    }
}
