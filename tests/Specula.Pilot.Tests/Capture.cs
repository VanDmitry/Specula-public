using System;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Specula.UiLab;

internal static class Capture
{
    [StructLayout(LayoutKind.Sequential)] struct Bounds{public int L,T,R,B;}
    [DllImport("user32")] static extern bool GetWindowRect(nint h,out Bounds rect);
    [DllImport("user32")] static extern bool GetClientRect(nint h,out Bounds rect);
    [DllImport("user32")] static extern uint GetDpiForWindow(nint h);
    [DllImport("user32")] static extern bool PrintWindow(nint h,nint target,uint flags);
    [DllImport("user32")] static extern nint GetDC(nint h);
    [DllImport("user32")] static extern int ReleaseDC(nint h,nint dc);
    [DllImport("gdi32")] static extern nint CreateCompatibleBitmap(nint dc,int w,int h);
    [DllImport("gdi32")] static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32")] static extern bool DeleteDC(nint dc);
    [DllImport("gdi32")] static extern bool DeleteObject(nint handle);
    [DllImport("gdi32")] static extern nint SelectObject(nint dc,nint bitmap);
    [DllImport("dwmapi")] static extern int DwmFlush();
    [DllImport("user32")] static extern nint MonitorFromWindow(nint h,uint flags);

    internal static void Offscreen(nint handle)
    {
        if(!GetWindowRect(handle,out var pos)|| MonitorFromWindow(handle,0)!=0)
            throw new InvalidOperationException($"Audit window must stay outside desktop ({pos.L},{pos.T})");
    }
    internal static uint Dpi(Window w)=>GetDpiForWindow(new WindowInteropHelper(w).Handle);

    // Request just our own HWND. No capture of the user's desktop or any neighbouring window.
    internal static BitmapSource? WindowPixels(nint handle)
    {
        Offscreen(handle);
        if(!GetClientRect(handle,out var rect))return null;
        DwmFlush();
        var dc=GetDC(handle);
        var mem=CreateCompatibleDC(dc);
        var bitmap=CreateCompatibleBitmap(dc,rect.R,rect.B);
        var prev=SelectObject(mem,bitmap);
        try {
            if(!PrintWindow(handle,mem,3))return null;
            var image=Imaging.CreateBitmapSourceFromHBitmap(bitmap,0,Int32Rect.Empty,BitmapSizeOptions.FromEmptyOptions());
            var rgb=new FormatConvertedBitmap(image,PixelFormats.Bgr32,null,0);
            rgb.Freeze();
            return rgb;
        } finally {
            SelectObject(mem,prev);DeleteObject(bitmap);DeleteDC(mem);ReleaseDC(handle,dc);
        }
    }

    internal static BitmapSource Wpf(FrameworkElement element,double scale)
    {
        var b=new RenderTargetBitmap((int)Math.Round(element.ActualWidth*scale),
            (int)Math.Round(element.ActualHeight*scale),96*scale,96*scale,PixelFormats.Pbgra32);
        b.Render(element);b.Freeze();
        return b;
    }
    internal static byte[] Raw(BitmapSource b)
    {
        byte[] raw=new byte[b.PixelWidth*b.PixelHeight*4];
        b.CopyPixels(raw,b.PixelWidth*4,0);return raw;
    }
    internal static double Difference(BitmapSource a,BitmapSource? b)
    {
        if(b==null || a.PixelWidth!=b.PixelWidth || a.PixelHeight!=b.PixelHeight)return -1;
        var aa=Raw(a); var bb=Raw(b);long sum=0;
        for(int p=0;p<aa.Length;p++)if(p%4!=3)sum+=Math.Abs(aa[p]-bb[p]);
        return sum*4d/(aa.Length*3);
    }
}
