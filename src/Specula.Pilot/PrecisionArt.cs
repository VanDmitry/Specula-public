using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Specula.UiLab;

internal sealed class PrecisionArt
{
    private sealed record Sprite(BitmapSource? Bitmap, Rect Bounds, Size Canvas, ImageBrush? Mask);
    private readonly Dictionary<string, Sprite> sprites = [];
    private sealed record SlicePart(BitmapSource Bitmap, ImageBrush Mask);
    private readonly Dictionary<(string, int), SlicePart[,]> slices = [];
    private readonly Dictionary<Color, SolidColorBrush> brushes = [];
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "PrecisionAssets");
    private readonly JsonDocument manifest;
    private readonly PrecisionProfile profile = PrecisionProfile.FromCommandLine();
    private readonly Color[] states;
    private TimeSpan decodeTime;
    private long decodeBytes;
    private int decoded;

    public PrecisionArt()
    {
        manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "pack.json")));
        if (manifest.RootElement.GetProperty("schema").GetInt32() != 2)
            throw new InvalidDataException("Требуется пакет Precision schema 2.");
        var palette=manifest.RootElement.GetProperty("palette");
        states=Enum.GetValues<ReadingState>().Select(value=>ColorOf(palette.GetProperty(value.ToString()).GetString()!)).ToArray();
    }

    public (int Layers, long RgbaEstimate, double DecodeMs) Cache => (decoded, decodeBytes, decodeTime.TotalMilliseconds);
    internal object CacheDetails => new { sprites=sprites.Count, brushes=brushes.Count, sliceSets=slices.Count,
        sliceMasks=slices.Count*9 };
    public Color State(ReadingState value) => states[(int)value];
    public Brush Tint(string value) => Tint(ColorOf(value));
    public Brush Tint(Color color)
    {
        if (brushes.TryGetValue(color, out var cached)) return cached;
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brushes[color] = brush;
    }

    public static Color ColorOf(string value) => (Color)ColorConverter.ConvertFromString(value);

    private Sprite Get(string key)
    {
        if (sprites.TryGetValue(key, out var result)) return result;
        var layer = manifest.RootElement.GetProperty("images").GetProperty(key);
        var canvas = layer.GetProperty("canvas").EnumerateArray().Select(v => v.GetInt32()).ToArray();
        var size = new Size(canvas[0], canvas[1]);
        var file = layer.GetProperty("file").GetString();
        if (file is null) return sprites[key] = new(null, Rect.Empty, size, null);
        var bounds = layer.GetProperty("bounds").EnumerateArray().Select(v => v.GetInt32()).ToArray();
        var timer = Stopwatch.StartNew();
        using var stream = File.OpenRead(Path.Combine(root, file));
        int width=profile.ViewSizedBitmaps?DecodeLimit(key):0;
        int sourceWidth=bounds[2]-bounds[0];
        BitmapSource image;
        if (width>0 && width<sourceWidth)
        {
            var resized=new BitmapImage();
            resized.BeginInit();
            resized.CacheOption=BitmapCacheOption.OnLoad;
            resized.StreamSource=stream;
            resized.DecodePixelWidth=width;
            resized.EndInit();
            image=resized;
        }
        else image=BitmapFrame.Create(stream,BitmapCreateOptions.PreservePixelFormat,BitmapCacheOption.OnLoad);
        if (profile.DetachedBitmaps)
        {
            var converted=new FormatConvertedBitmap(image,PixelFormats.Pbgra32,null,0);
            int stride=converted.PixelWidth*4;
            byte[] pixels=new byte[stride*converted.PixelHeight];
            converted.CopyPixels(pixels,stride,0);
            image=BitmapSource.Create(converted.PixelWidth,converted.PixelHeight,converted.DpiX,converted.DpiY,
                PixelFormats.Pbgra32,null,pixels,stride);
        }
        image.Freeze();
        var mask = CreateMask(image);
        decoded++;
        decodeBytes += (long)image.PixelWidth * image.PixelHeight * 4;
        decodeTime += timer.Elapsed;
        return sprites[key] = new(image, new Rect(bounds[0], bounds[1], bounds[2]-bounds[0], bounds[3]-bounds[1]), size, mask);
    }

    private static int DecodeLimit(string key)
    {
        if (key=="body" || key.StartsWith("gauge-",StringComparison.Ordinal)) return 512;
        if (key.StartsWith("key-",StringComparison.Ordinal)) return 384;
        if (key.StartsWith("rotary-",StringComparison.Ordinal)) return 300;
        if (key.StartsWith("switch-",StringComparison.Ordinal)) return 216;
        return key.StartsWith("lamp-",StringComparison.Ordinal)?200:0;
    }

    public ImageBrush Material(string key)
    {
        var brush = new ImageBrush(profile.Layer(key) ? Get(key).Bitmap : null)
        {
            TileMode = TileMode.Tile, Viewport = new Rect(0, 0, 256, 256), ViewportUnits = BrushMappingMode.Absolute
        };
        brush.Freeze();
        return brush;
    }

    public void Paint(DrawingContext dc, string key, Rect destination, double opacity = 1, Color? color = null)
    {
        if (opacity <= .001 || destination.IsEmpty || destination.Width <= 0 || destination.Height <= 0 ||
            !profile.Layer(key)) return;
        var s = Get(key);
        if (s.Bitmap is null) return;
        var scaleX = destination.Width / s.Canvas.Width;
        var scaleY = destination.Height / s.Canvas.Height;
        var rect = new Rect(destination.X+s.Bounds.X*scaleX, destination.Y+s.Bounds.Y*scaleY,
            s.Bounds.Width*scaleX, s.Bounds.Height*scaleY);
        if (opacity < 1) dc.PushOpacity(opacity);
        if (color is Color value)
        {
            dc.PushOpacityMask(s.Mask!);
            dc.DrawRectangle(Tint(value), null, rect);
            dc.Pop();
        }
        else dc.DrawImage(s.Bitmap, rect);
        if (opacity < 1) dc.Pop();
    }

    public void Slice(DrawingContext dc, string key, Rect rect, int inset, double edge, double alpha = 1, Color? color = null)
    {
        if (alpha <= .001 || rect.Width <= 0 || rect.Height <= 0 || !profile.Layer(key)) return;
        if (!slices.TryGetValue((key, inset), out var pieces))
        {
            var source = Get(key).Bitmap!;
            pieces = new SlicePart[3,3];
            int[] x = [0, inset, source.PixelWidth-inset, source.PixelWidth];
            int[] y = [0, inset, source.PixelHeight-inset, source.PixelHeight];
            for (int j=0;j<3;j++)
            for (int i=0;i<3;i++)
            {
                var part = new CroppedBitmap(source, new Int32Rect(x[i], y[j], x[i+1]-x[i], y[j+1]-y[j]));
                part.Freeze();
                pieces[j,i] = new(part,CreateMask(part));
            }
            slices[(key, inset)] = pieces;
        }
        edge = Math.Min(edge, Math.Min(rect.Width, rect.Height)/2);
        Span<double> xx = stackalloc double[] {rect.Left, rect.Left+edge, rect.Right-edge, rect.Right};
        Span<double> yy = stackalloc double[] {rect.Top, rect.Top+edge, rect.Bottom-edge, rect.Bottom};
        if (alpha < 1) dc.PushOpacity(alpha);
        for (int j=0;j<3;j++)
        for (int i=0;i<3;i++)
        {
            var cell = new Rect(xx[i], yy[j], xx[i+1]-xx[i], yy[j+1]-yy[j]);
            if (cell.Width <= 0 || cell.Height <= 0) continue;
            if (color is Color tint)
            {
                dc.PushOpacityMask(pieces[j,i].Mask);
                dc.DrawRectangle(Tint(tint), null, cell);
                dc.Pop();
            }
            else dc.DrawImage(pieces[j,i].Bitmap, cell);
        }
        if (alpha < 1) dc.Pop();
    }

    private static ImageBrush CreateMask(BitmapSource bitmap)
    {
        var mask=new ImageBrush(bitmap) { Stretch=Stretch.Fill };
        mask.Freeze();
        return mask;
    }

    public static Rect Fit(Rect rect, double aspect)
    {
        double w = Math.Min(rect.Width, rect.Height*aspect), h = w/aspect;
        return new Rect(rect.X+(rect.Width-w)/2, rect.Y+(rect.Height-h)/2, w, h);
    }
}

public sealed class PrecisionSurface : FrameworkElement
{
    internal Action<DrawingContext, Rect>? Draw { get; set; }
    protected override void OnRender(DrawingContext dc) => Draw?.Invoke(dc, new Rect(RenderSize));
}

internal sealed class PrecisionLamp(PrecisionArt art) : FrameworkElement
{
    private readonly DrawingGroup drawing = new();
    private readonly DrawingGroup spill = new();
    private readonly DrawingGroup emission = new();
    private readonly DrawingGroup highlight = new();
    private bool lightGeometryReady;
    private Size drawnSize;
    public int Level { get; private set; }
    public ReadingState Status { get; private set; }
    internal int GeometryRenders { get; private set; }
    internal int BrightnessUpdates { get; private set; }
    private double flux;

    public void Show(int level, ReadingState status, double amount)
    {
        bool changed=level!=Level || status!=Status;
        if (!changed && Math.Abs(flux-amount)<.003 && (amount>0 || flux==0)) return;
        Level = level; Status = status; flux = amount;
        if (changed) InvalidateVisual();
        else if (RenderSize==drawnSize)
        {
            SetLayerOpacity();
            if (!lightGeometryReady && flux>.001) PopulateLightLayers(new Rect(drawnSize));
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        GeometryRenders++;
        drawnSize=RenderSize;
        lightGeometryReady=false;
        spill.Children.Clear();
        emission.Children.Clear();
        highlight.Children.Clear();
        var rect = PrecisionArt.Fit(new Rect(drawnSize), 1);
        using (var body=drawing.Open())
        {
            art.Paint(body,"lamp-shadow",rect);
            body.DrawDrawing(spill);
            art.Paint(body,$"lamp-{Level}-base",rect);
            body.DrawDrawing(emission);
            body.DrawDrawing(highlight);
        }
        SetLayerOpacity();
        if (flux>.001) PopulateLightLayers(new Rect(drawnSize));
        dc.DrawDrawing(drawing);
    }

    private void PopulateLightLayers(Rect bounds)
    {
        lightGeometryReady=true;
        var rect=PrecisionArt.Fit(bounds,1);
        var tint = art.State(Status);
        string prefix = $"lamp-{Level}-";
        using (var dc=spill.Open()) art.Paint(dc,prefix+"spill",rect,color:tint);
        using (var dc=emission.Open()) art.Paint(dc,prefix+"emission",rect,color:tint);
        using (var dc=highlight.Open()) art.Paint(dc,prefix+"highlight",rect);
    }

    private void SetLayerOpacity()
    {
        BrightnessUpdates++;
        spill.Opacity=emission.Opacity=highlight.Opacity=flux<=.001?0:flux;
    }
}

public sealed class PrecisionKey : Button
{
    public static readonly DependencyProperty SelectedProperty = DependencyProperty.Register(nameof(Selected),
        typeof(bool), typeof(PrecisionKey));
    public static readonly DependencyProperty LightProperty = DependencyProperty.Register(nameof(Light),
        typeof(double), typeof(PrecisionKey), new PropertyMetadata(.75));
    public bool Selected { get => (bool)GetValue(SelectedProperty); set => SetValue(SelectedProperty,value); }
    public double Light { get => (double)GetValue(LightProperty); set => SetValue(LightProperty,value); }
}

public sealed class PrecisionKeyFace : FrameworkElement
{
    private static DependencyProperty Field<T>(string name, T value) => DependencyProperty.Register(
        name, typeof(T), typeof(PrecisionKeyFace), new FrameworkPropertyMetadata(value, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty CaptionProperty = Field(nameof(Caption), "");
    public static readonly DependencyProperty SelectedProperty = Field(nameof(Selected), false);
    public static readonly DependencyProperty HoveredProperty = Field(nameof(Hovered), false);
    public static readonly DependencyProperty PressedProperty = Field(nameof(Pressed), false);
    public static readonly DependencyProperty FocusProperty = Field(nameof(HasFocus), false);
    public static readonly DependencyProperty EnabledProperty = Field(nameof(Available), true);
    public static readonly DependencyProperty LightProperty = Field(nameof(Light), .75);
    public string Caption { get => (string)GetValue(CaptionProperty); set => SetValue(CaptionProperty,value); }
    public bool Selected { get => (bool)GetValue(SelectedProperty); set => SetValue(SelectedProperty,value); }
    public bool Hovered { get => (bool)GetValue(HoveredProperty); set => SetValue(HoveredProperty,value); }
    public bool Pressed { get => (bool)GetValue(PressedProperty); set => SetValue(PressedProperty,value); }
    public bool HasFocus { get => (bool)GetValue(FocusProperty); set => SetValue(FocusProperty,value); }
    public bool Available { get => (bool)GetValue(EnabledProperty); set => SetValue(EnabledProperty,value); }
    public double Light { get => (double)GetValue(LightProperty); set => SetValue(LightProperty,value); }

    protected override void OnRender(DrawingContext dc)
    {
        var art = PrecisionWindow.Art;
        var area = PrecisionArt.Fit(new Rect(RenderSize), 2.4);
        var cap = area;
        if (Pressed && Available) cap.Offset(0, area.Height*10/400);
        var (color, local) = Pressed ? ("#FFB52C", .85) : Hovered ? ("#00DFFF", .65)
            : Selected ? ("#FFB52C", 1) : HasFocus ? ("#00DFFF", .35) : ("#3F8CFF", .35);
        double flux = Available ? Light*local : 0;
        var tint = PrecisionArt.ColorOf(color);
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        if (!Available) dc.PushOpacity(.55);
        art.Paint(dc, "key-shadow", area);
        art.Paint(dc, "key-well", area);
        art.Paint(dc, "key-reflection_fixed", area, flux, tint);
        art.Paint(dc, "key-cap_unlit", cap);
        art.Paint(dc, "key-reflection_cap", cap, flux, tint);
        art.Paint(dc, "key-emission", cap, flux, tint);
        art.Paint(dc, "key-highlight", cap, flux);
        if (!Available) dc.Pop();
        if (HasFocus && Available)
        {
            var focus = new Rect(area.X+area.Width*.12, area.Y+area.Height*.21, area.Width*.76, area.Height*.57);
            dc.DrawRoundedRectangle(null, new Pen(art.Tint("#B8F4FC"), 1.3), focus, 4, 4);
        }
        PrecisionText.Center(dc, this, Caption, new Point(cap.X+cap.Width*.5, cap.Y+cap.Height*.495),
            Math.Clamp(cap.Width*.091, 11, 16), art.Tint(Available ? "#FAF2DF" : "#B9B7B0"), bold: true);
    }
}

public sealed class PrecisionSwitchFace : FrameworkElement
{
    public static readonly DependencyProperty OnProperty = DependencyProperty.Register(nameof(On), typeof(bool),
        typeof(PrecisionSwitchFace), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty LightProperty = DependencyProperty.Register(nameof(Light), typeof(double),
        typeof(PrecisionSwitchFace), new FrameworkPropertyMetadata(.75, FrameworkPropertyMetadataOptions.AffectsRender));
    public bool On { get => (bool)GetValue(OnProperty); set => SetValue(OnProperty,value); }
    public double Light { get => (double)GetValue(LightProperty); set => SetValue(LightProperty,value); }

    protected override void OnRender(DrawingContext dc)
    {
        var art = PrecisionWindow.Art;
        var rect = PrecisionArt.Fit(new Rect(RenderSize), 1);
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        art.Paint(dc, "switch-shadow", rect);
        art.Paint(dc, "switch-plate", rect);
        if (On) art.Paint(dc, "switch-spill", rect, Light, PrecisionArt.ColorOf("#04D8FF"));
        art.Paint(dc, On ? "switch-lever_on" : "switch-lever_off", rect);
        if (On) art.Paint(dc, "switch-tip_lit_rgba", rect, Light);
    }
}

internal static class PrecisionText
{
    public static void Center(DrawingContext dc, Visual visual, string text, Point center, double size, Brush color, bool bold = false)
    {
        var type = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal,
            bold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal);
        var measure = new FormattedText(text, CultureInfo.GetCultureInfo("ru-RU"), FlowDirection.LeftToRight,
            type, size, color, VisualTreeHelper.GetDpi(visual).PixelsPerDip);
        dc.DrawText(measure, new Point(center.X-measure.Width/2, center.Y-measure.Height/2));
    }
}
