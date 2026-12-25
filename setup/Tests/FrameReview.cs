using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Specula.Setup;
using Specula.Instruments;

internal sealed class FrameReview : ISetup
{
    readonly TaskCompletionSource<Outcome> finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
    SetupMode mode = SetupMode.Install;
    readonly TaskCompletionSource releaseCheck = new(TaskCreationOptions.RunContinuationsAsynchronously);
    IProgress<Step>? events;
    OperationProgress? overall;
    public async Task<Assessment> CheckAsync(bool russian, CancellationToken token)
    {
        await releaseCheck.Task.WaitAsync(token);
        return new Assessment(mode, russian ? "Тестовая проверка" : "Test check",
            russian ? "Стенд без установки" : "Preview without installation", "", Release.Version, mode != SetupMode.Install);
    }
    volatile MsiProgress? meter;
    public async Task<Outcome> ApplyAsync(SetupMode mode, bool remove, bool ru, IProgress<Step> progress, CancellationToken token)
    {
        events = progress;
        if (mode == SetupMode.Upgrade) overall = new OperationProgress(progress,ru);
        meter = new MsiProgress(overall ?? progress, ru, remove);
        return await finish.Task.WaitAsync(token);
    }

    static void Check(bool ok, string step)
    {
        if (!ok) throw new InvalidDataException(step);
    }

    static async Task Until(Func<bool> ready)
    {
        long start = Environment.TickCount64;
        while (!ready())
        {
            if (Environment.TickCount64 - start > 10000) throw new TimeoutException();
            await Task.Delay(20);
        }
    }

    static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++)
        {
            var child=VisualTreeHelper.GetChild(parent,i);
            yield return child;
            foreach(var next in Descendants(child))yield return next;
        }
    }

    static bool layoutOnly;
    static void Capture(FrameworkElement element, string path, int scale = 100)
    {
        if(layoutOnly && (scale!=100 || Path.GetFileName(path).StartsWith("motion-") ||
            Path.GetFileName(path).StartsWith("correction-")))return;
        element.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth * scale / 100),
            (int)Math.Ceiling(element.ActualHeight * scale / 100), 96 * scale / 100d, 96 * scale / 100d, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path + ".png");
        png.Save(file);
    }

    // Compare the nominal ink to the actual substrate at glyph positions.
    // Hide only the glyphs in the second pass. Keep the glass, reflection and texture.
    static void Contrast(SetupWindow w, params Control[] keys)
    {
        const int stride = 780*4;
        byte[] CaptureFace()
        {
            w.Face.UpdateLayout();
            var b = new RenderTargetBitmap(780,474,96,96,PixelFormats.Pbgra32);
            b.Render(w.Face);
            var pixels = new byte[474*stride];
            b.CopyPixels(pixels,stride,0);
            return pixels;
        }
        static double Linear(byte v) => v<=10 ? v/3294.6 : Math.Pow((v/255d+.055)/1.055,2.4);
        static double L(byte r, byte g, byte b) => .2126*Linear(r)+.7152*Linear(g)+.0722*Linear(b);
        var on = CaptureFace();
        var labels = new List<(FrameworkElement Element, Color Color)>();
        foreach (var t in new[] {w.Heading,w.Label1,w.Checklist,w.MoreText}.Where(x => x.IsVisible))
            labels.Add((t,((SolidColorBrush)t.Foreground).Color));
        foreach (var b in keys)
            labels.Add(((ContentPresenter)b.Template.FindName("Caption",b), ((SolidColorBrush)b.Foreground).Color));
        // A local Opacity=1 would override the template's disabled state.
        var saved=labels.Select(pair=>pair.Element.ReadLocalValue(UIElement.OpacityProperty)).ToArray();
        byte[] off;
        try
        {
            foreach (var (e,_) in labels) e.Opacity = 0;
            off = CaptureFace();
        }
        finally
        {
            for(int i=0;i<saved.Length;i++)
                if(saved[i]==DependencyProperty.UnsetValue) labels[i].Element.ClearValue(UIElement.OpacityProperty);
                else labels[i].Element.SetValue(UIElement.OpacityProperty,saved[i]);
        }
        foreach (var (e,ink) in labels)
        {
            var p = e.TranslatePoint(new Point(),w.Face);
            var ratios = new List<double>();
            var rendered = new List<double>();
            for(int y=(int)p.Y; y<p.Y+e.ActualHeight; y++)
            for(int x=(int)p.X; x<p.X+e.ActualWidth; x++)
            {
                int i = y*stride+x*4;
                if(Math.Abs(on[i+1]-off[i+1])<24) continue;
                double background = .05+L(off[i+2],off[i+1],off[i]);
                ratios.Add((.05+L(ink.R,ink.G,ink.B))/background);
                rendered.Add((.05+L(on[i+2],on[i+1],on[i]))/background);
            }
            Check(ratios.Count>0, "missing ink " + e.Name);
            ratios.Sort();
            rendered.Sort();
            double core=rendered[(int)(.9*rendered.Count)];
            Check(core>=4.5, "glyph core contrast " + e.Name + " " + core);
            Console.WriteLine(FormattableString.Invariant($"contrast {e.Name} min {ratios[0]:F2} median {ratios[ratios.Count/2]:F2} rendered P90 {core:F2}"));
        }
    }

    static void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    static async Task Record(string destination, string scenario)
    {
        bool ru = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru";
        var stand = new FrameReview { mode = scenario switch
        {
            "remove" => SetupMode.Installed, "repair" => SetupMode.Repair, "upgrade" => SetupMode.Upgrade,
            "blocked" => SetupMode.Blocked, _ => SetupMode.Install
        } };
        var w = new SetupWindow(stand)
        {
            WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false,
            ShowInTaskbar = false, Left = SystemParameters.VirtualScreenLeft - 8000, Top = -3000
        };
        w.SampleManually = scenario == "success";
        w.PreviewNote.Text = ru ? "Стенд · MSI заменён" : "Test · simulated MSI";
        w.Show();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        string FileName(string label) => Path.Combine(destination, label);

        void Screen(string label)
        {
            w.UpdateLayout();
            Check(!w.Checklist.IsVisible || w.Checklist.ActualHeight <= 78,"checklist rows "+label);
            Check(w.Body.ScrollableHeight < 1, "overflow " + label + " " + w.Body.ScrollableHeight);
            Check(w.Iris.ActualWidth == w.Iris.ActualHeight && w.Iris.ActualWidth / w.Face.ActualWidth is >= .24 and <= .28, "geometry");
            Point Origin(FrameworkElement e) => e.TranslatePoint(new Point(), w.Face);
            Check(Origin(w.Display) == new Point(279,173) && w.Display.ActualWidth==437 && w.Display.ActualHeight==184,
                "fixed display " + label);
            Rect Bounds(FrameworkElement e)
            {
                var rect=new Rect(Origin(e),e.RenderSize);
                if(e!=w.BuildStamp)return rect;
                // The embossed label is centered in a wider transparent die.
                var stamp=(BitmapSource)w.BuildStamp.Source;
                int stride=stamp.PixelWidth*4,first=stamp.PixelWidth,last=-1;
                byte[] pixels=new byte[stride*stamp.PixelHeight];stamp.CopyPixels(pixels,stride,0);
                for(int offset=3;offset<pixels.Length;offset+=4)
                    if(pixels[offset]!=0){
                        int column=offset%stride/4;
                        first=Math.Min(first,column);last=Math.Max(last,column);
                    }
                Check(last>=first,"missing die");
                double unit=rect.Width/stamp.PixelWidth;
                return new Rect(rect.Left+first*unit,rect.Top,(last-first+1)*unit,rect.Height);
            }
            var view=new Rect(10,10,w.Face.ActualWidth-20,w.Face.ActualHeight-20);
            var items=new FrameworkElement[]{w.Nameplate,w.LanguageButton,w.CloseButton,w.Iris,w.BuildStamp,
                w.Display,w.Steps,w.ActionButton,w.ExitButton}.Where(el=>el.IsVisible).ToArray();
            foreach(var item in items) {
                var bounds=Bounds(item);
                Check(view.Contains(bounds),"case inset "+item.Name+" "+bounds+" "+label);
                foreach(var other in items.Where(el=>el!=item))
                    Check(!Rect.Inflate(bounds,3,3).IntersectsWith(Bounds(other)),
                        "clearance "+item.Name+" "+other.Name+" "+label);
            }
            foreach(var e in new FrameworkElement[]{w.Nameplate,w.LanguageButton,w.CloseButton})
                Check(Math.Abs(Origin(e).Y+e.ActualHeight/2-50)<=.5,"visible strip center "+e.Name);
            Check(Origin(w.Iris).X + w.Iris.ActualWidth/2 == Origin(w.BuildLabel).X + w.BuildLabel.ActualWidth/2, "center");
            // Nominal visible edges, excluding the alpha gutters of the approved sprites.
            double MidX(FrameworkElement e) => Origin(e).X + e.ActualWidth/2;
            double MidY(FrameworkElement e) => Origin(e).Y + e.ActualHeight/2;
            double left=Origin(w.Iris).X+9-21, gap=Origin(w.Display).X-(Origin(w.Iris).X+183);
            double right=759-Bounds(w.Display).Right;
            Check(Math.Abs(left-gap)<=1 && Math.Abs(gap-right)<=1 &&
                Math.Abs(MidY(w.Iris)+4-MidY(w.Display))<=.5 && Math.Abs(MidX(w.Steps)-MidX(w.Display))<=.5,"deck axes "+label);
            var actions=new[]{w.ExitButton,w.ActionButton}.Where(b=>b.IsVisible).ToArray();
            Check(actions.Length>0 && Math.Abs(actions.Average(MidX)-MidX(w.Display))<=.5 &&
                actions.All(b=>Math.Abs(MidY(b)-MidY(w.BuildStamp))<=.5),"action axis "+label);
            var verticalGaps=new[]{Bounds(w.Steps).Top+4-90,
                Bounds(w.Display).Top-Bounds(w.Steps).Bottom+4,
                Bounds(actions[0]).Top+8-Bounds(w.Display).Bottom,
                453-Bounds(actions[0]).Bottom+8};
            Check(verticalGaps.Min()>=19 && verticalGaps.Max()-verticalGaps.Min()<=4,"deck vertical spacing "+label);
            if(actions.Length==2)
                Check(Math.Abs(Bounds(actions[0]).Left+8-Bounds(w.Display).Left)<=1 &&
                    Math.Abs(Bounds(actions[1]).Right-8-Bounds(w.Display).Right)<=1,"button rails "+label);
            foreach (var group in new Button[][]{[w.LanguageButton,w.CloseButton],[w.More,w.RemoveButton,w.HideInfo],[w.ExitButton,w.ActionButton]})
            {
                var shown=group.Where(b=>b.IsVisible).ToArray();
                Check(shown.All(b=>b.ActualHeight==67 && b.ActualWidth==shown[0].ActualWidth),"button sizes "+label);
                foreach(var button in shown.Where(b=>b!=w.CloseButton))
                {
                    var caption=(ContentPresenter)(button.Template.FindName("Caption",button) ??
                        Descendants(button).OfType<ContentPresenter>().First());
                    var pos=caption.TranslatePoint(new Point(),button);
                    int width=(int)button.ActualWidth,height=(int)button.ActualHeight;
                    byte[] Pixels()
                    {
                        var bitmap=new RenderTargetBitmap(780,474,96,96,PixelFormats.Pbgra32);
                        bitmap.Render(w.Face);
                        var p=Origin(button);
                        var data=new byte[width*height*4];
                        bitmap.CopyPixels(new Int32Rect((int)Math.Round(p.X),(int)Math.Round(p.Y),width,height),data,width*4,0);
                        return data;
                    }
                    var on=Pixels();
                    var saved=caption.ReadLocalValue(UIElement.OpacityProperty);
                    caption.Opacity=0;
                    var off=Pixels();
                    if(saved==DependencyProperty.UnsetValue)caption.ClearValue(UIElement.OpacityProperty);else caption.SetValue(UIElement.OpacityProperty,saved);
                    int minX=width,maxX=-1,minY=height,maxY=-1;
                    for(int j=0;j<on.Length;j+=4)
                    {
                        if(Math.Abs(on[j+1]-off[j+1])<20)continue;
                        int x=j/4%width,y=j/4/width;
                        minX=Math.Min(minX,x);maxX=Math.Max(maxX,x);
                        minY=Math.Min(minY,y);maxY=Math.Max(maxY,y);
                    }
                    var ink=new Rect(minX,minY,Math.Max(0,maxX-minX+1),Math.Max(0,maxY-minY+1));
                    Check(maxX>=0 && KeyGeometry.Fits(ink,button.RenderSize) &&
                        KeyGeometry.Fits(Rect.Offset(ink,0,KeyGeometry.Travel),button.RenderSize),
                        $"ink gap {button.Name} {label} {ink} size {button.RenderSize} origin {pos}");
                }
            }
            Check(w.Heading.DesiredSize.Width <= 426 && w.Heading.ActualHeight <= 86, "title " + label);
            foreach (var b in new[] {w.ActionButton,w.ExitButton}.Where(b => b.IsVisible))
            {
                Check(b.ActualWidth == 223 && b.ActualHeight == KeyGeometry.Height && Origin(b).Y == 372, "action " + label);
                var caption = (ContentPresenter)b.Template.FindName("Caption",b);
                Check(caption.Opacity==(b.IsEnabled?1:.62),"caption opacity "+label);
                Check(caption.ActualWidth <= 165 && caption.ActualHeight <= 32, "caption " + b.Content + " " + caption.ActualWidth);
            }
            foreach (int scale in new[] {100,125,150,200}) Capture(w.Face, FileName(label + "-" + scale), scale);
        }
        if (scenario == "success")
        {
            Check(w.BuildLabel.Text == Release.Label && w.BuildStamp.Source is BitmapSource && w.BuildStamp.Margin==w.BuildLabel.Margin, "build label");
            Console.WriteLine(Release.Identity + " | " + w.BuildLabel.Text);
            Console.WriteLine("HWND DPI " + VisualTreeHelper.GetDpi(w).PixelsPerInchX);
            Screen("welcome");
        }
        Click(w.ActionButton);
        if (scenario=="success") Screen("checking");
        stand.releaseCheck.SetResult();
        await Until(() => w.LanguageButton.IsEnabled);
        if (stand.mode != SetupMode.Install)
        {
            Screen(scenario);
            if (scenario == "upgrade")
            {
                Click(w.ActionButton);
                await Until(()=>stand.meter != null);
                var m=stand.meter!;
                m.CloseCancellation(default);
                double last=0;
                async Task Position(string name)
                {
                    await Until(()=>!w.InMotion);
                    Check(w.Meter.IsVisible && w.Meter.Value>=last && w.Meter.Value<1 &&
                        Math.Abs(w.Mechanism.Fraction-w.Meter.Value)<1e-8 &&
                        w.Operation.Text.EndsWith(Math.Round(w.Meter.Value*100)+"%") &&
                        !w.CloseButton.IsEnabled && w.S3.Text=="", "operation "+name);
                    last=w.Meter.Value;
                    Screen(name);
                }
                for(int phase=1;phase<=3;phase++)
                {
                    m.Record(0,600,0,1);
                    m.Record(0,600,0,0);
                    Check(w.Meter.Value==last,"no MSI reset");
                    m.Record(2,72);
                    await Position("update-"+phase);
                }
                stand.overall!.Verify();
                await Position("update-verify");
                stand.overall.Verify(855,855);
                await Position("update-checked");
                stand.finish.SetResult(new(true,"Verified files","test.log"));
                await Until(()=>w.CloseButton.IsEnabled);
                Check(w.Meter.IsVisible && w.Meter.Value==1 && w.Operation.Text=="100%" &&
                    w.Iris.Source==InitiumOptics.Lamp("lime",6),"confirmed 100%");
                Screen("updated");
            }
            if (scenario == "remove")
            {
                Click(w.RemoveButton);
                Screen("confirm");
                Click(w.More);
                Check(!w.ActionButton.IsEnabled, "delete without consent");
                Click(w.HideInfo);
                var peer = new System.Windows.Automation.Peers.CheckBoxAutomationPeer(w.Acknowledge);
                ((System.Windows.Automation.Provider.IToggleProvider)peer).Toggle();
                Check(w.ActionButton.IsEnabled && w.Acknowledge.Focusable && w.Acknowledge.IsTabStop, "confirm");
                Screen("confirmed");
                Click(w.More);
                Check(!w.ActionButton.IsEnabled, "hidden acknowledgement");
                Click(w.HideInfo);
                Check(w.ActionButton.IsEnabled, "confirm again");
            }
            w.Close();
            return;
        }
        if (scenario == "success")
        {
            Screen("ready");
            Contrast(w,w.ExitButton,w.ActionButton);
            Check(w.ActionButton.Focusable && w.ActionButton.IsTabStop && w.CloseButton.Focusable, "focus");
            System.Windows.Input.FocusManager.SetFocusedElement(w, w.CloseButton);
            Check(System.Windows.Input.FocusManager.GetFocusedElement(w)==w.CloseButton, "logical focus");
            Check(w.S1.Text == "✓" && w.S2.Text == "", "checked only");
            Click(w.More);
            Check(w.InfoPanel.IsVisible && w.ActionButton.IsEnabled && w.Heading.IsVisible, "details");
            Screen("details");
            w.Details.Text = string.Join(Environment.NewLine, Enumerable.Repeat(w.Details.Text, 6));
            w.UpdateLayout();
            w.Details.ScrollToEnd();
            w.UpdateLayout();
            Check(w.Details.VerticalOffset > 0 && w.Details.IsReadOnly && w.Details.Focusable, "details scroll");
            Screen("scroll");
            Click(w.HideInfo);
        }
        Click(w.ActionButton);
        await Until(() => stand.meter != null);
        var meter = stand.meter!;
        if (scenario == "cancel")
        {
            Click(w.ExitButton);
            await Until(() => w.LanguageButton.IsEnabled);
            Check(w.Iris.Source == InitiumOptics.Lamp("stopped", 3), "cancel");
            Screen("cancel");
        }
        else
        {
            meter.CloseCancellation(default);
            // Let the disabled key's template settle before capturing either direction.
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(!w.CloseButton.IsEnabled && !w.ExitButton.IsEnabled, "cancel barrier");
            w.Close();
            Check(w.IsVisible, "closing blocked");
            meter.Record(0,600,0,1);
            Check(w.Meter.Visibility != Visibility.Visible && !w.Operation.Text.Contains('%'), "unknown");
            if (scenario == "success") Screen("preparing");
            meter.Record(0,0,0,0);
            Check(!w.Meter.IsVisible && w.Unknown.IsVisible && !w.InMotion, "no estimate");
            if (scenario == "success") Screen("unknown");
            const string columns="frame,seconds,msi_event,confirmed_ticks,total,percent,iris_fraction,mechanical_position,exposed_pixels,area_fraction";
            string Row(int frame,string ev,int percent)
            {
                var a=w.Mechanism;
                return FormattableString.Invariant($"{frame},{frame/30d:F6},{ev},{percent*6},600,{percent},{a.Fraction:F8},{a.Position:F8},{a.ExposedPixels},{a.ExposedPixels/37285d:F8}");
            }
            string LensHash()
            {
                byte[] pixels=new byte[384*384*4];
                ((BitmapSource)w.Iris.Source).CopyPixels(pixels,384*4,0);
                return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pixels));
            }
            using var log = scenario == "success" ? new StreamWriter(FileName("timeline.csv")) : null;
            log?.WriteLine(columns);
            meter.Record(0,600,0,0);
            for (int i=0;i<=(scenario=="reverse" ? 99 : 100);i++)
            {
                if (i>0) meter.Record(2,6);
                Check(w.Meter.Value == i/100d && w.Operation.Text.EndsWith(i + "%") &&
                    !w.ActionButton.IsVisible && w.S3.Text=="", "progress");
                if (scenario == "success")
                {
                    for (int j = i == 0 ? 3 : 1; j <= 3; j++)
                    {
                        w.SampleMotion(j*100d/3);
                        int frame=i*3+j-3;
                        var lens=w.Mechanism;
                        Check(Math.Abs(lens.Fraction-frame/300d)<1e-8 && lens.Fraction<=w.Meter.Value,"sample");
                        string ev=i==0?"reset":j==1?"advance":"hold";
                        log!.WriteLine(Row(frame,ev,i));
                        if (ru) Capture(w.Face,FileName($"motion-{frame:000}"));
                    }
                    Check(!w.InMotion && w.Iris.Source != InitiumOptics.Lamp("lime",6), "unverified");
                    if (i%25==0 || i is 10 or 90) Screen("install-" + i);
                    if (i==75) File.WriteAllText(FileName("forward.sha256"),LensHash());
                }
            }
            if (scenario=="failure")
            {
                await Until(() => !w.InMotion);
                Check(w.Mechanism.Fraction == 1, "composition");
            }
            if (scenario=="success" || scenario=="failure")
            {
                var full=LensHash();
                void StillOpen(string phase)
                {
                    w.SampleMotion(100);
                    Check(!w.InMotion && w.Mechanism.Fraction==1 && LensHash()==full &&
                          !w.Meter.IsVisible && !w.Operation.Text.Contains('%') && w.S3.Text=="", "full cyan "+phase);
                }
                meter.Record(3,300); StillOpen("revised total");
                meter.Record(0,600,0,1); StillOpen("preparing");
                meter.Record(0,0,0,0); StillOpen("unknown");
                meter.Record(0,600,0,0); meter.Record(2,150); StillOpen("next phase");
                meter.Record(0,600,1,0); meter.Record(2,150); StillOpen("late reverse estimate");
                stand.events!.Report(new Step(ru?"Проверка результата":"Verifying result", CanCancel:false, Phase:SetupPhase.Verifying));
                Check(!w.Meter.IsVisible && !w.ActionButton.IsVisible && !w.CloseButton.IsEnabled, "verification");
                StillOpen("verification");
                if (scenario=="success") Screen("verify");
            }
            if (scenario == "reverse")
            {
                meter.Record(0,600,1,0);
                meter.Record(2,150);
                Check(w.Meter.Value == .75 && !w.CloseButton.IsEnabled, "reverse");
                // The old capture happened here, with every update still queued
                // inside one dispatcher turn. Test the production rendering clock.
                string expected=File.ReadAllText(FileName("forward.sha256"));
                Check(!w.InMotion && LensHash()==expected,"pre-render burst did not converge");
                async Task Settle(double value,string label)
                {
                    await Until(()=>!w.InMotion);
                    var a=w.Mechanism;
                    Check(w.Meter.Value==value && a.Fraction==value &&
                        Math.Abs(a.ExposedPixels/37285d-value)<=.001,"settled "+label);
                    if(value==.75) Check(LensHash()==expected,"different lens at 75%: "+label);
                    Console.WriteLine(FormattableString.Invariant($"PASS {label} {value:F2} {a.ExposedPixels} {LensHash()}"));
                }
                await Settle(.75,"burst");
                meter.Record(0,600,0,0);
                await Settle(0,"reset");
                for(int n=1;n<=3;n++){meter.Record(2,150);await Settle(n/4d,"forward");}
                meter.Record(0,600,1,0);
                await Settle(1,"reverse start");
                for(int n=3;n>=1;n--)
                {
                    meter.Record(2,150);
                    await Settle(n/4d,"reverse");
                    if(n==3) Screen("reverse");
                }
                meter.Record(0,600,0,0);
                await Settle(0,"direction");
                meter.Record(2,150);
                await Settle(.25,"quarter");
                meter.Record(2,300);
                await Settle(.75,"jump");
                meter.Record(3,300);
                await Settle(.5,"denominator");
                meter.Record(2,0);
                await Settle(.5,"repeat");
                meter.Record(0,600,1,0);
                await Settle(1,"reverse reset");

                // Film a continuous run on the same component, sampling its
                // render callback at 30 Hz. No change of the MSI cancellation gate.
                w.SampleManually=true;
                using var backward=new StreamWriter(FileName("reverse.csv"));
                backward.WriteLine(columns);
                meter.Record(0,600,1,0);
                for(int frame=0;frame<=225;frame++)
                {
                    int part=(frame+2)/3;
                    if(frame%3==1)meter.Record(2,6);
                    w.SampleMotion(((frame+2)%3+1)*100d/3);
                    Check(Math.Abs(w.Mechanism.Fraction-(1-frame/300d))<1e-8,"reverse sample");
                    if(frame==75)Check(LensHash()==expected,"reverse film");
                    backward.WriteLine(Row(frame,frame==0?"reset_reverse":frame%3==1?"decrement":"hold",100-part));
                    if(ru)Capture(w.Face,FileName($"correction-{frame:000}"));
                }
                w.SampleManually=false;
                meter.Record(0,600,0,0);
                meter.Record(2,600);
                await Settle(1,"finish");
                meter.ActionStart(true);
                Check(!w.InMotion && !w.Meter.IsVisible && !w.Operation.Text.Contains('%'), "rollback");
                Screen("rollback");
            }
            stand.finish.SetResult(new(scenario == "success", scenario == "success" ? "" :
                scenario == "reverse" ? ru ? "Windows Installer сообщил об отмене. Проверьте состояние программы. (MSI 1602)" :
                    "Windows Installer reported cancellation. Check application status. (MSI 1602)" :
                ru ? "Проверка результата не пройдена" : "Verification failed", Canceled:scenario == "reverse"));
            await Until(() => w.CloseButton.IsEnabled);
            Check(w.Iris.Source == (scenario=="success" ? InitiumOptics.Lamp("lime",6) : InitiumOptics.Lamp(scenario=="reverse"?"stopped":"error",3)), scenario);
            Check(scenario=="success" ? w.Meter.IsVisible && w.Meter.Value==1 && w.Operation.Text=="100%" :
                !w.Meter.IsVisible && !w.Operation.Text.Contains('%'),"result meter "+scenario);
            if (scenario == "success") Screen("done");
            else Screen(scenario=="reverse" ? "msi-cancel":"error");
        }
        Click(w.CloseButton);
        Check(!w.IsVisible, "close");
        Console.WriteLine("PASS " + scenario);
    }

    internal static void Run(string output,bool layout=false)
    {
        layoutOnly=layout;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ru-RU");
        Directory.CreateDirectory(output);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        int exitCode = 1;
        app.DispatcherUnhandledException += (_, e) => { Console.Error.WriteLine(e.Exception); e.Handled = true; app.Shutdown(1); };
        app.Dispatcher.BeginInvoke(async () =>
        {
            try
            {
                foreach (var culture in new[] {"ru-RU","en-US"})
                {
                    CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
                    var path = Directory.CreateDirectory(Path.Combine(output,culture[..2])).FullName;
                    foreach (string scenario in new[]{"success","cancel","failure","reverse","remove","repair","upgrade","blocked"})
                        await Record(path, scenario);
                }
                exitCode = 0;
            }
            catch (Exception e) { Console.Error.WriteLine(e); }
            finally { app.Shutdown(exitCode); }
        });
        Environment.ExitCode = app.Run();
    }
}
