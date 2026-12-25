namespace Specula.UiLab;

// Only presentation. The desktop application owns the terms, buttons and decision.
public static class ParticipationFace
{
    public static void Apply(Window window, StackPanel body, Button decline, Button accept)
    {
        var resources = new ResourceDictionary
        {
            Source = new Uri("/Specula.Pilot;component/InstrumentScroll.xaml", UriKind.Relative)
        };
        var root = AppContext.BaseDirectory;
        var files = new Sources(Path.Combine(root,"Art"), Path.Combine(root,"Gauge"));
        var scroll = (ScrollViewer)window.Content;
        scroll.Style = (Style)resources[typeof(ScrollViewer)];
        scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        window.Background = new ImageBrush(files.Image("panel")) {
            TileMode=TileMode.Tile, ViewportUnits=BrushMappingMode.Absolute, Viewport=new Rect(0,0,256,256)
        };
        window.Content = null;
        var face = new Grid { Background = window.Background };
        window.Content = face;
        face.Children.Add(new Border
        {
            Margin=new Thickness(14), Padding=new Thickness(3), CornerRadius=new CornerRadius(10),
            BorderBrush=Skin.Ink("#716957"), BorderThickness=new Thickness(1),
            Background=Instruments.Phosphor.Glass, Child=scroll
        });
        body.Margin = new Thickness(18,16,18,4);
        foreach (var text in body.Children.OfType<TextBlock>())
        {
            text.FontFamily = new FontFamily("Consolas, Segoe UI");
            text.FontSize = 16;
            text.Foreground = Skin.Ink("#ACFFCD");
            text.OpacityMask = Instruments.Phosphor.Matrix;
        }
        foreach (var key in new[] {decline,accept})
        {
            key.Width=252;
            key.Height=Instruments.KeyGeometry.Height;
            key.FontSize=17;
        }
    }
}
