using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using static Specula.Desktop.Instrument;

namespace Specula.Desktop;

internal sealed class IndicatorCheck:CheckBox
{
    internal IndicatorCheck()
    {
        Template=new ControlTemplate(typeof(CheckBox)){VisualTree=new FrameworkElementFactory(typeof(Grid))};
        MinHeight=30;Cursor=Cursors.Hand;Foreground=Ink("#EDE1CA");
    }
    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if(e.Property==IsCheckedProperty || e.Property==IsEnabledProperty || e.Property==IsKeyboardFocusedProperty)InvalidateVisual();
    }
    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent,null,new Rect(RenderSize));
        dc.DrawRoundedRectangle(Ink("#100F0C"),new Pen(Ink(IsKeyboardFocused?"#90FFF4":"#B69767"),1.5),new Rect(2,2,25,25),3,3);
        if(IsChecked==true){
            var pen=new Pen(Ink("#FFCA44"),3);
            dc.DrawLine(pen,new Point(6,14),new Point(12,21));dc.DrawLine(pen,new Point(12,21),new Point(24,7));
        }
        UiLab.Skin.Text(dc,Content?.ToString()??"",37,2,17,IsEnabled?"#EBE0CF":"#94918D",VisualTreeHelper.GetDpi(this).DpiScaleX,Math.Max(1,ActualWidth-39));
    }
}

internal static class Notice
{
    internal static MessageBoxResult Show(string text,string title="SPECULA",MessageBoxButton buttons=MessageBoxButton.OK,
        MessageBoxImage image=MessageBoxImage.None,MessageBoxResult fallback=MessageBoxResult.Cancel)=>
        Show(null,text,title,buttons,image,fallback);
    internal static MessageBoxResult Show(Window? owner,string text,string title="SPECULA",MessageBoxButton buttons=MessageBoxButton.OK,
        MessageBoxImage image=MessageBoxImage.None,MessageBoxResult fallback=MessageBoxResult.Cancel)
    {
        var dialog=new Window();
        owner=Application.Current.Windows.OfType<Window>().FirstOrDefault(w=>w.IsActive && w.IsVisible)??owner;
        if(owner is {IsVisible:true})dialog.Owner=owner;
        var face=Header(dialog,title,780,397);
        if(dialog.Owner==null){dialog.WindowStartupLocation=WindowStartupLocation.CenterScreen;dialog.ShowInTaskbar=true;}
        face.Place(new PanelFace("crt"),22,74,736,228);
        var message=Text(text,17,"#B4FFCA",true);
        message.VerticalAlignment=VerticalAlignment.Center;
        var body=new Grid{MinHeight=158};
        body.Children.Add(message);
        face.Place(Scroll(body),63,109,654,158);
        var result=MessageBoxResult.Cancel;
        void Choice(string label,int x,MessageBoxResult value,bool primary=false)
        {
            var key=face.Place(Key(label,()=>{result=value;dialog.Close();},primary),x,307,210,Specula.Instruments.KeyGeometry.Height);
            if(value==MessageBoxResult.Yes)key.PreviewKeyDown+=(_,e)=>{if(e.Key==System.Windows.Input.Key.Enter)e.Handled=true;};
            else if(value is MessageBoxResult.OK or MessageBoxResult.Cancel)dialog.Loaded+=(_,_)=>key.Focus();
        }
        if(buttons==MessageBoxButton.OK)Choice("Закрыть",285,MessageBoxResult.OK,true);
        else{
            Choice("Да",75,MessageBoxResult.Yes);
            Choice("Нет",285,MessageBoxResult.No);
            Choice("Отмена",495,MessageBoxResult.Cancel,true);
        }
        dialog.ShowDialog();return result;
    }
}
