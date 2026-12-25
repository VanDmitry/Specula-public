using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Specula.Desktop;
using Specula.UiLab;

namespace Specula.Pilot.Tests;

internal sealed class ReviewTest
{
    private static readonly string Output = Path.Combine(AppContext.BaseDirectory, "results");
    private static void Log(string text) => File.AppendAllText(Path.Combine(Output, "review.log"), text + Environment.NewLine);
    private static void Check(bool success, string name)
    {
        if (!success) throw new InvalidDataException(name);
        Log("PASS " + name);
    }

    [STAThread]
    public static int Main(string[] args)
    {
        if(App.ReviewOnly && args is ["--history-day",var journal,var destination])
            return ReviewDay(journal,destination);
        if (App.ReviewOnly && args is ["--consent"]) return ConsentReview.Run();
        if (args is ["--lifetime", var action]) return LifetimeReview.Run(action);
        if (App.ReviewOnly && args is ["--indicator", var report]) return IndicatorReview.Run(report);
        if (App.ReviewOnly && args is ["--parameters", var output]) return ParameterReview.Run(output);
        if (!App.ReviewOnly || args is not ["--data", _] || Directory.Exists(Output)) return 2;
        Directory.CreateDirectory(Output);
        try { return RunAudit(); }
        catch (Exception ex) { Log(ex.ToString()); return 3; }
    }

    private static int ReviewDay(string journal,string destination)
    {
        if(Directory.Exists(destination))return 2;
        Directory.CreateDirectory(destination);
        var log=Path.Combine(destination,"counts.txt");
        try{
            var root=AppContext.BaseDirectory;
            var art=new Sources(Path.Combine(root,"Art"),Path.Combine(root,"Gauge"));
            var window=new HistoryWindow(new JournalFeed(journal),false,art);
            var body=(DockPanel)window.Content;
            var inputs=body.Children.OfType<WrapPanel>().SelectMany(p=>p.Children.OfType<System.Windows.Controls.Control>()).ToArray();
            var combos=inputs.OfType<ComboBox>().ToArray();
            void Load(Action set){
                var work=window.Dispatcher.InvokeAsync(async ()=>{
                    set();
                    await window.ReadRangeAsync();
                }).Task.Unwrap();
                var limit=DateTime.UtcNow.AddSeconds(35);
                while(!work.IsCompleted && DateTime.UtcNow<limit)
                    window.Dispatcher.Invoke(()=>{},DispatcherPriority.ApplicationIdle);
                if(work.IsFaulted)throw work.Exception!.GetBaseException();
                if(!work.IsCompletedSuccessfully)throw new InvalidDataException("read");
            }
            Load(()=>combos[1].SelectedIndex=2);
            var boxes=inputs.OfType<CheckBox>().ToArray();
            void Toggle(int i){
                boxes[i].IsChecked=!boxes[i].IsChecked;
            }
            void Render(string label,params int[] expected){
                int height=window.Charts.Count()>2?1350:880;
                var size=new Size(1200,height);
                body.Measure(size);body.Arrange(new Rect(size));body.UpdateLayout();
                var image=new RenderTargetBitmap(1200,height,96,96,System.Windows.Media.PixelFormats.Pbgra32);
                image.Render(body);
                var charts=window.Charts.ToArray();
                if(expected.Length>0 && !charts.Select(c=>c.Mode).Order().SequenceEqual(expected.Order()) ||
                    charts.Any(c=>c.From!=charts[0].From || c.Until!=charts[0].Until || c.Data==null))
                    throw new InvalidDataException(label);
                File.AppendAllText(log,label+" "+charts[0].Until.ToString("O")+" rounds="+charts[0].MeasuredRounds+
                    " "+string.Join(" ",charts.SelectMany(c=>Enumerable.Range(0,6).Where(l=>c.VisibleLanes[l])
                        .Select(l=>$"{l}:{c.Mode}={c.Numeric[l]}/{c.States[l]}")))+Environment.NewLine);
                var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(image));
                using var output=File.Create(Path.Combine(destination,label+".png"));png.Save(output);
            }
            Render("all",0,3,5,13);
            Toggle(5);Toggle(4);Toggle(0);Render("https",0);
            Toggle(4);Toggle(5);
            foreach(int i in new[]{1,2,3})Toggle(i);
            Render("both",3,5);
            Toggle(5);Render("ssh",3);
            foreach(int mode in new[]{6,7,8,9}){
                combos[0].SelectedItem=HistoryPlot.Modes[mode];Render("server"+mode,mode);
            }
            Toggle(5);Toggle(4);Render("interfaces",5);
            combos[0].SelectedItem=HistoryPlot.Modes[4];Render("dns",4);
            Toggle(1);Toggle(5);Render("working",0);
            Toggle(2);Toggle(1);Render("awg",0);
            Toggle(3);Toggle(2);Render("xray",0);
            Toggle(0);Toggle(3);Render("direct",13);
            combos[0].SelectedItem=HistoryPlot.Modes[0];Render("manual",0);
            Toggle(4);Toggle(0);Render("ssh-return",3);
            foreach(int i in new[]{0,1,2,3,5})Toggle(i);
            Render("returned",0,3,5,13);
            var until=window.Charts.First().Until;
            var dates=inputs.OfType<TextBox>().ToArray();
            void Range(DateTimeOffset a,DateTimeOffset b)=>Load(()=>{
                combos[1].SelectedIndex=4;
                dates[0].Text=a.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss",Skin.Culture);
                dates[1].Text=b.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss",Skin.Culture);
            });
            Range(until.AddHours(-1),until);Render("hour");
            Range(until.AddYears(-1),until);Render("full");
            var all=window.Charts.First().Data!;
            var failed=Enumerable.Range(0,all.Scene.Samples.Length)
                .Select(i=>all.Latest(i,1).SlotObservation).Last(r=>r?.State==ReadingState.Failed)!.Started!.Value;
            foreach(int i in new[]{1,2,3,4,5})Toggle(i);
            Range(failed.AddSeconds(-1),failed.AddSeconds(2));Render("failed",13);
            if(window.Charts.Single().States[1]!=1 || window.Charts.Single().DrawnPoints!=0)
                throw new InvalidDataException("failure was plotted as latency");
            Toggle(1);Toggle(0);
            var success=Enumerable.Range(0,all.Scene.Samples.Length)
                .Select(i=>all.Latest(i,3).SlotObservation).Last(r=>r?.Value>0)!.Started!.Value;
            Range(success.AddSeconds(-1),success.AddSeconds(2));Render("single",0);
            if(window.Charts.Single().DrawnPoints!=1)throw new InvalidDataException("single point");
            Range(until.AddDays(1),until.AddDays(2));Render("empty",13);
            if(window.Charts.Single().MeasuredRounds!=0 || window.Charts.Single().States.Sum()!=0 || window.Charts.Single().DrawnPoints!=0)
                throw new InvalidDataException("empty range carried an old reading");
            window.Close();
            return 0;
        }catch(Exception e){File.AppendAllText(log,e.GetType().Name+" "+e.StackTrace);return 3;}
    }

    private static int RunAudit()
    {
        var app = new App { BeforeShow = window => new ReviewTest().Configure(window) };
        app.InitializeComponent();
        LampReview.Run(Path.Combine(Output,"optics"));
        app.DispatcherUnhandledException += (_, e) =>
        {
            Log(e.Exception.ToString());
            e.Handled = true;
            app.Shutdown(1);
        };
        return app.Run();
    }

    private static Observation Make(DateTimeOffset now, double value) => new(1, Guid.NewGuid(), Guid.NewGuid(), now,
        ObservationKind.Measurement, Channel.Working, "1", new("local","example","test"),
        ProbeState.Healthy, "https_verified", 900, new() { ["https_ms"] = value }, new() { ["egress"] = "verified", ["path"] = "system" }) { CompletedAt = now };

    private static string EvidenceFixtures()
    {
        var now = DateTimeOffset.UtcNow;
        var a = Make(now, 73) with { ExperimentId = Guid.NewGuid() };
        Observation Probe(string source) => a with { Source = source, Id = Guid.NewGuid() };
        var awg = Probe(Channel.Awg) with
        {
            Evidence = new() { ["path"] = "physical", ["egress"] = "verified", ["stage"] = "https_verified" },
            Metrics = new() { ["https_ms"] = 48, ["attempts"] = 1, ["tx_bytes"] = 300, ["rx_bytes"] = 400 }
        };
        var xray = awg with { Source = Channel.Xray, Id = Guid.NewGuid() };
        var direct = Probe(Channel.Internet) with { Evidence = new() { ["egress"] = "verified", ["path"] = "physical" } };
        var ssh = Probe(Channel.Server) with { Code = "ssh_sample", Metrics = new() { ["ssh_ms"] = 6 },
            Evidence = new() { ["path"] = "physical" } };
        var windows = Probe(Channel.Network) with { Code = "interfaces_up", Metrics = new() { ["dns_ms"] = 5 },
            Evidence = new() { ["dns_status"] = "answered" } };
        var marker = Probe("scheduler") with { Kind = ObservationKind.Event, State = ProbeState.Unavailable,
            Code = "fin01_incomplete", Evidence = new() { ["reason"] = "delivery_late" }, Metrics = null };
        PrecisionSeries Series(params Observation[] rows) => PrecisionSeries.FromObservations(rows, now);
        var all = Series(windows, direct, ssh, a, awg, xray);
        Check(!all.LatestIncomplete && Enumerable.Range(0,6).All(i => all.Latest(0,i).HasCurrentResult),
            "six supported results");
        bool Unknown(Observation r, int lane = 4) => Series(r).Latest(0,lane).Display is
            { State: ReadingState.NoData, Value: null, SourceUnavailable: true };
        Check(Unknown(awg with { Evidence = a.Evidence }) && Unknown(awg with { CompletedAt = null }) &&
            Unknown(xray with { Metrics = a.Metrics }, 5) && Unknown(direct with { Evidence = a.Evidence }, 1)
            && Unknown(a with { Evidence = null }, 3), "unproved successes");
        Check(Unknown(awg with { State = ProbeState.Failed, Code = "agent_path_unverified", Evidence = null })
            && Unknown(xray with { State = ProbeState.Failed, Code = "tcp_failed" }, 5), "contradictory failures");
        var timeout = awg with { State = ProbeState.Failed, Code = "handshake_timeout",
            Evidence = new() { ["path"] = "physical", ["stage"] = "udp_attempt" },
            Metrics = new() { ["attempts"] = 1, ["tx_bytes"] = 80, ["rx_bytes"] = 0 } };
        Check(Series(timeout).Latest(0,4).Display.State == ReadingState.Failed &&
            Unknown(timeout with { Metrics = new() { ["attempts"] = 0 } }), "confirmed failure and missing attempt");
        var disabled = awg with { Code = "unconfigured", State = ProbeState.Unavailable };
        var silent = new Model(Series(disabled,ssh with { State=ProbeState.Skipped },direct with {Evidence=null}));
        Check(silent.Stamp(4)=="—" && silent.Stamp(2)=="—" && silent.Stamp(1)=="—" && silent.Stamp(0)=="—",
            "no clocks for absent, disabled, skipped or unverified observations");
        Check(new Model(Series(timeout)).Stamp(4)!="—", "confirmed failure has time");
        var bad = Directory.CreateDirectory(Path.Combine(Output,"failure")).FullName;
        File.WriteAllLines(Path.Combine(bad,$"specula-{now.UtcDateTime:yyyy-MM-dd}.jsonl"),
            new[]{timeout,windows with {Code="interfaces_partial"}}.Select(r => JsonSerializer.Serialize(r,Json.Options)));
        var stub = windows with { Code = "synthetic_job" };
        Check(Series(stub, a).Scene.Samples[0].At == DateTimeOffset.MinValue &&
            Series(a, stub).Scene.Samples[0].At == DateTimeOffset.MinValue, "mixed simulation");
        var dir = Directory.CreateDirectory(Path.Combine(Output, "evidence")).FullName;
        var file = Path.Combine(dir, $"specula-{now.UtcDateTime:yyyy-MM-dd}.jsonl");
        string Line(Observation row) => JsonSerializer.Serialize(row, Json.Options);
        File.WriteAllLines(file, new[] { windows, direct, ssh, a, awg, xray }.Select(Line));
        var feed = new JournalFeed(dir);
        Check(feed.Read() is { Rows.Count: 6, Incomplete: false }, "before late event");
        File.AppendAllLines(file, new[] { Line(marker) });
        var late = feed.Read();
        var result = Series(late.Rows.ToArray());
        Check(late is { Changed: true, Incomplete: false } && result.LatestIncomplete &&
            result.Latest(0,3).Display.Value == 73 && result.Latest(0,3).Display.Detail.Contains("незавершённый"),
            "late marker preserves channel facts");
        File.AppendAllLines(file, Enumerable.Range(0,52).Select(_ => Line(stub with
            { Id = Guid.NewGuid(), Round = Guid.NewGuid() })));
        Check(feed.Read().Rows.Count == 7, "stand-ins do not evict real slots");
        var mixed = Guid.NewGuid();
        File.AppendAllLines(file, new[] { Line(stub with { Round = mixed, Id = Guid.NewGuid() }),
            Line(a with { Round = mixed, Id = Guid.NewGuid() }) });
        Check(feed.Read().Rows.Count == 7, "reverse scan removes tainted control");
        return dir;
    }

    private static string Fixtures()
    {
        var now = DateTimeOffset.UtcNow;
        var a = Make(now, 73);
        Reading At(params Observation[] rows) => PrecisionSeries.FromObservations(rows, now).Latest(0,3).Display;
        Check(At().Value == null && At().State == ReadingState.NoData, "empty");
        Check(At(a, a).Value == 73 && At(a with { Metrics = null }).Value == null, "HTTPS only, no duration substitution");
        Check(At(a with { Evidence = null }).Value == null && At(a with { CompletedAt = now.AddSeconds(1) }).Value == null, "verification and time");
        Check(At(a with { Code = "synthetic_sample" }).Value == null, "simulation excluded");
        Check(At(a, a with { DurationMs = 901 }, a with { Id = Guid.NewGuid() }).Value == null, "conflict plus independent ID");
        Check(At(Make(now.AddMinutes(-11), 73)).State == ReadingState.Stale, "stale");
        var b = Make(now.AddMinutes(-6), 12);
        Check(!PrecisionSeries.FromObservations([b,a],now).Connect(0,1), "time gap");
        Check(PrecisionSeries.FromObservations([b,a with { ExperimentId = Guid.NewGuid() }],now).Scene.Samples.Length == 1, "scope");
        var node=Guid.NewGuid();
        var firstSession=Guid.NewGuid();
        var nextSession=Guid.NewGuid();
        Observation Named(int minutes,Guid session) {
            var row=Make(now.AddMinutes(-minutes),41);
            row.Evidence!["nodeId"]=node.ToString();
            row.Evidence["collectionSessionId"]=session.ToString();
            return row;
        }
        var previous=Named(3,firstSession);
        var latest=Named(0,nextSession);
        var cold=PrecisionSeries.FromObservations([Named(121,firstSession),Named(120,firstSession),previous,latest],now);
        Check(cold.Scene.Samples.Length==3 && cold.Scene.Samples[2].StartsSession && !cold.Connect(1,2)
             && cold.Latest(1,3).Display.Value==41,"cold start: two hours, new session, no bridge");
        var cursor=new Model(cold);
        Check(cursor.InLatestSession,"newest session selected on open");
        cursor.Index=1;
        Check(!cursor.InLatestSession,"previous session cannot inherit current F3 parameters");
        var missing=PrecisionSeries.FromObservations([previous,latest with {Source=Channel.Network}],now);
        Check(missing.Latest(1,3).LastCompleted==null && new Model(missing).Curve(3).Count()==1,"no old session carry");
        var foreign=Named(1,firstSession);
        foreign.Evidence!["nodeId"]=Guid.NewGuid().ToString();
        foreach(var other in new[]{foreign,previous with {Profile=new("other","example","test")},b})
            Check(PrecisionSeries.FromObservations([other,latest],now).Scene.Samples.Length==1,"node/profile/legacy isolation");
        Check(PrecisionSeries.FromObservations(Enumerable.Range(0,40).Select(i=>Named(i,nextSession)),now)
            .Scene.Samples.Length==ObservationParameters.DisplayRounds,"bounded history");
        var dns = a with { Source = Channel.Network, Code = "interfaces_partial", Metrics = new() { ["dns_ms"] = 4 },
            Evidence = new() { ["dns_status"] = "answered" } };
        Check(PrecisionSeries.FromObservations([dns], now).Latest(0,0).Display is { Value: 4, State: ReadingState.Anomaly }
            && PrecisionSeries.FromObservations([dns with { Evidence = null }], now).Latest(0,0).Display.Value == null, "DNS attribution");

        var dir = Directory.CreateDirectory(Path.Combine(Output, "fixture")).FullName;
        string Record(Observation r) => JsonSerializer.Serialize(r, Json.Options) + "\n";
        string FileOf(Observation r) => Path.Combine(dir, $"specula-{r.At.UtcDateTime:yyyy-MM-dd}.jsonl");
        var feed = new JournalFeed(dir);
        File.WriteAllText(FileOf(a), Record(a).TrimEnd());
        Check(feed.Read() is { Rows.Count: 0, Incomplete: true }, "partial line");
        File.AppendAllText(FileOf(a), "\n");
        Check(feed.Read() is { Rows.Count: 1, Incomplete: false } && !feed.Read().Changed, "append and cache");
        using (var gz = new GZipStream(File.Create(FileOf(a) + ".gz"), CompressionLevel.Fastest))
            gz.Write(System.Text.Encoding.UTF8.GetBytes(Record(a)));
        Check(feed.Read() is { Rows.Count: 1, Incomplete: false }, "gzip rotation duplicate");
        var c = Make(now.AddMinutes(-3), 115);
        File.AppendAllText(FileOf(c), Record(c));
        File.AppendAllText(FileOf(b), Record(b));
        return dir;
    }

    private void Configure(MainWindow window)
    {
        window.WindowStyle = WindowStyle.None;
        window.ResizeMode = ResizeMode.NoResize;
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = SystemParameters.VirtualScreenLeft - 12000;
        window.Top = SystemParameters.VirtualScreenTop - 6500;
        window.Width = 1680;
        window.Height = 930;
        window.ContentRendered += Begin;
    }

    private async void Begin(object? sender, EventArgs e)
    {
        try
        {
            var fixture = Fixtures();
            var window = (MainWindow)sender!;
            window.ContentRendered -= Begin;
            var panel = window.Precision;
            var board = panel.Board;
            var model = board.State;
            static async Task WaitFor(Func<bool> ready)
            {
                for (int i = 0; i < 120 && !ready(); i++) await Task.Delay(50);
                if (!ready()) throw new TimeoutException();
                await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            }
            async Task Save(string name)
            {
                await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                await Task.Delay(300);
                Check((board.Width<1430?board.ObservationBox.Bottom<=board.LeftPanel.Y:board.ObservationBox.Width==board.RightPanel.Width-18),
                    "journal alignment " + name);
                var handle = new WindowInteropHelper(window).Handle;
                var wpf = Capture.Wpf((FrameworkElement)window.Content, Capture.Dpi(window) / 96d);
                var native = await Task.Run(() => Capture.WindowPixels(handle));
                double delta = Capture.Difference(wpf, native);
                bool valid = delta is >= 0 and < 6;
                Log($"{name} · {(valid ? "HWND" : "WPF")} · RGB MAE {delta:F3}");
                var pixels = valid ? native! : wpf;
                if (Capture.Raw(pixels).All(x => x == 0)) throw new InvalidDataException("Blank capture");
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(pixels));
                using var output = File.Create(Path.Combine(Output, name + ".png"));
                encoder.Save(output);
            }
            window.Hide();
            window.Show();
            await WaitFor(() => !panel.Status.StartsWith("Чтение"));
            Log($"DPI={Capture.Dpi(window)} · {panel.Status} · slots={model.Last + 1}");
            Log(string.Join(" ", Enumerable.Range(0,6).Select(i => model.State(i) + "=" + model.Number(i))));
            ConsoleReview.CheckFrame(window,Check);
            await Save("P6");
            await ConsoleReview.Exercise(window, Output, Check);
            var terms = App.ParticipationDialog();
            terms.WindowStartupLocation = WindowStartupLocation.Manual;
            terms.Left = SystemParameters.VirtualScreenLeft - 8000;
            terms.Top = -3000;
            terms.ShowActivated = terms.ShowInTaskbar = false;
            terms.Show();
            terms.UpdateLayout();
            ConsoleReview.CheckFrame(terms,Check);
            static IEnumerable<GlassKey> ConsentKeys(DependencyObject root)
            {
                if (root is GlassKey key) yield return key;
                for (int i=0;i<System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);i++)
                    foreach (var child in ConsentKeys(System.Windows.Media.VisualTreeHelper.GetChild(root,i)))
                        yield return child;
            }
            var pair=ConsentKeys(terms).Where(k=>k.Parent is WrapPanel).ToArray();
            Check(pair.Length==2 && pair[0].IsCancel && pair[0].ActualWidth==pair[1].ActualWidth &&
                pair[0].ActualHeight==pair[1].ActualHeight,"consent action pair and order");
            var left=pair[0].TranslatePoint(new Point(),terms);
            var right=pair[1].TranslatePoint(new Point(pair[1].ActualWidth,0),terms);
            Check(Math.Abs(left.X+right.X-terms.ActualWidth)<=1 && Math.Abs(left.Y-right.Y)<=1,
                $"consent pair centred with margins {left.X:F1} and {terms.ActualWidth-right.X:F1}");
            foreach (double zoom in new[]{1d,1.25,1.5,2})
            {
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(Capture.Wpf((FrameworkElement)terms.Content,zoom)));
                using var stream = File.Create(Path.Combine(Output,$"participation-{zoom*100:0}.png"));
                png.Save(stream);
            }
            terms.Close();
            Check(terms.DialogResult != true, "participation preview without acceptance");
            foreach (double scale in new[] {1.25,1.5,2.0})
            {
                board.LayoutAt(1680,scale);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(Capture.Wpf(board,scale)));
                using var output = File.Create(Path.Combine(Output, $"P6-WPF-{scale*100:0}.png"));
                encoder.Save(output);
            }
            board.LayoutAt(1680,Capture.Dpi(window)/96d);
            Check(!model.Empty && board.Live && panel.Polling && board.Gauge.Value == model.Value(3), "local observations");
            static void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, b));
            if (model.Last > 0)
            {
                Click(window.History);
                Check(model.Index==0 && !model.Auto, "first recorded sample");
                await Save("history-start");
                Click(window.History);
                Check(model.Index==model.Last && !model.Auto, "back to latest");
            }
            for (int i = 1; i < 6; i++)
            {
                if (i == 2)
                {
                    Click(board.Keys[i]);
                    var history = window.OwnedWindows.OfType<HistoryWindow>().Single();
                    Check(history.IsVisible && model.Page == 1, "K5 history window");
                    history.Close();
                    continue;
                }
                Click(board.Keys[i]);
                Check(model.Page == i, "K5 " + i);
                await Save("page-" + i);
            }
            Click(board.Keys[0]);
            Check(model.Page == 0, "K5 return");
            window.Width = 1280;
            window.Height = 800;
            await Save("compact");
            window.Width = 800;
            await Save("narrow");
            var scroll = (ScrollViewer)panel.Children[0];
            Check(scroll.ScrollableHeight>0 && scroll.Template.FindName("PART_VerticalScrollBar",scroll)
                is System.Windows.Controls.Primitives.ScrollBar {IsVisible:true},"instrument scroll");
            scroll.ScrollToEnd();
            await WaitFor(()=>scroll.VerticalOffset>0);
            await Save("narrow-bottom");
            var dial = board.Dial;
            var center = dial.TranslatePoint(new Point(dial.ActualWidth/2,dial.ActualHeight/2), window);
            var hit = window.InputHitTest(center) as UIElement;
            Check(hit==dial || hit!=null && dial.IsAncestorOf(hit),"dial hit through scrolled window");
            var mouse=System.Windows.Input.Mouse.PrimaryDevice;
            void ButtonEvent(RoutedEvent id) => hit!.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(
                mouse,0,System.Windows.Input.MouseButton.Left){RoutedEvent=id});
            ButtonEvent(UIElement.PreviewMouseLeftButtonDownEvent);
            Check(dial.IsMouseCaptured,"retain dial capture through initial synchronous move");
            ButtonEvent(UIElement.PreviewMouseLeftButtonUpEvent);
            Check(!dial.IsMouseCaptured,"release dial capture");
            var beforeDial = dial.Frame;
            var beforeLight = board.Keys[0].Frame;
            double initial = model.Percent;
            var wheel = new System.Windows.Input.MouseWheelEventArgs(System.Windows.Input.Mouse.PrimaryDevice,0,-120)
                { RoutedEvent=UIElement.PreviewMouseWheelEvent };
            hit!.RaiseEvent(wheel);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(wheel.Handled && model.Percent==initial-1 && beforeDial!=dial.Frame && beforeLight!=board.Keys[0].Frame,
                "wheel through scrolled window updates knob and illumination");
            Point AtAngle(double degrees,double radius)
            {
                double a=degrees*Math.PI/180;
                return new Point(63+radius*Math.Sin(a),63-radius*Math.Cos(a));
            }
            board.BeginTurn(AtAngle(-135,54));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(model.Percent==0,"track minimum");
            var dark=Capture.Raw(dial.Frame!);
            var unlit=Capture.Raw(board.Keys[0].Frame!);
            board.BeginTurn(AtAngle(0,54));
            Check(model.Percent==50,"track noon");
            board.BeginTurn(AtAngle(0,38));
            board.TurnTo(AtAngle(90,38));
            Check(model.Percent==83.3,"clockwise quarter with cancelling linear deltas");
            board.TurnTo(AtAngle(0,38));
            Check(model.Percent==50,"counterclockwise quarter");
            board.BeginTurn(new Point(63,63));
            board.TurnTo(new Point(63,83));
            Check(model.Percent==30,"center drag");
            board.BeginTurn(AtAngle(135,54));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(model.Percent==100 && !dark.SequenceEqual(Capture.Raw(dial.Frame!)) &&
                !unlit.SequenceEqual(Capture.Raw(board.Keys[0].Frame!)), "track maximum, knob and key pixels");
            scroll.ScrollToHome();
            await WaitFor(()=>scroll.VerticalOffset==0);
            foreach (var width in new[] {558,669,670,1069,1070,1429,1430,1659,1660,1680})
            {
                board.LayoutAt(width,1);
                Rect inner=Rect.Inflate(board.Foot,-16,-16);
                Check(board.Keys.All(k=>k.Height==67 && k.Width==160),"navigation key dimensions "+width);
                if(width==1680)
                    for(int i=0;i<board.Keys.Length;i++)
                        ConsoleReview.CheckInk(Model.Titles[i],Board.Box(board.Keys[i]).Size,15,Check);
                var parts=board.Keys.Cast<FrameworkElement>().Append(board.Gauge).Append(board.Dial).Append(board.Toggle)
                    .Select(Board.Box).ToArray();
                Check(parts.All(r=>inner.Contains(r)) &&
                    !parts.Where((part,i)=>parts.Skip(i+1).Any(part.IntersectsWith)).Any() &&
                    board.Foot.Bottom-(Board.Box(board.Dial).Bottom+18)>=16 &&
                    board.Lamps.All(l=>Rect.Inflate(board.LeftPanel,-13,-13).Contains(Board.Box(l))),"inset and separation "+width);
                Check((board.Width<1430?board.ObservationBox.Bottom<=board.LeftPanel.Y:board.ObservationBox.Width==board.RightPanel.Width-18) &&
                      board.ObservationBox.Width>240 &&
                      !Board.Box(board.Toggle).IntersectsWith(Board.Box(board.Dial)) &&
                      board.Keys.All(k => Board.Box(k).Right <= width-22), "layout " + width);
            }
            var start = model.Lamp(0).Level;
            var levels = new HashSet<int>();
            for (int i=0;i<7;i++) { Click(board.Lamps[0]); levels.Add(model.Lamp(0).Level); }
            Check(levels.Count == 1 && model.Lane == 0 && model.Lamp(0).Level == start, "L6");
            board.LightTo(45);
            Check(model.Percent == 45, "dial");
            window.Width = 1680;
            window.Height = 930;
            panel.ChangeSource(EvidenceFixtures());
            await WaitFor(() => panel.Status.Contains("незавершённый") && board.Gauge.Value == 73);
            Check(model.Incomplete && Enumerable.Range(0,6).All(i => model.State(i) == ReadingState.Normal), "round warning with six facts");
            await Save("fixture-incomplete");
            panel.ChangeSource(Path.Combine(Output,"failure"));
            await WaitFor(() => model.State(4)==ReadingState.Failed && model.State(0)==ReadingState.Anomaly);
            await Save("fixture-warning-failure");
            panel.ChangeSource(fixture);
            await WaitFor(() => model.Last == 2 && board.Gauge.Value == 73);
            Check(!model.Incomplete && !panel.Status.Contains("незавершённый"), "warning cleared on journal change");
            await Save("fixture-only");
            Click(window.History);
            Check(model.Index==0 && !model.Auto && board.InHistory, "history to oldest");
            await Save("fixture-history");
            Click(window.History);
            Check(model.Index==model.Last && !model.Auto && !board.InHistory, "history to latest");
            board.At(1);
            await WaitFor(() => board.Gauge.Value == 115);
            Check(board.Gauge.NeedleAngle==Meter.Angle(115),"verified HTTPS calibrated needle");
            Check(model.Index == 1, "fixture gauge and manual selection");
            Click(board.Toggle);
            await Task.Delay(1750);
            Check(model.Auto && board.Ticking && model.Index != 1, "T1 timer");
            await Save("fixture-auto");
            window.WindowState = WindowState.Minimized;
            Check(!board.Live && !board.Ticking && !panel.Polling, "minimize suspends");
            window.WindowState = WindowState.Normal;
            await WaitFor(() => board.Live && board.Ticking && panel.Polling);
            window.Close();
            await Task.Delay(200);
            var baseline = (panel.Reads, board.RefreshCount, board.DrawCount, model.Index);
            await Task.Delay(5350);
            Check(!window.IsVisible && !board.Live && !board.Ticking && !panel.Polling &&
                baseline == (panel.Reads, board.RefreshCount, board.DrawCount, model.Index), "close to tray, no hidden polling, redraw or playback");
            window.Show();
            await WaitFor(() => board.Live && panel.Polling && board.Ticking && panel.Reads > baseline.Reads);
            Click(board.Toggle);
            Check(!model.Auto && !board.Ticking, "restore, pause playback");
            panel.ChangeSource(Directory.CreateDirectory(Path.Combine(Output, "empty")).FullName);
            await WaitFor(() => model.Empty && board.Gauge.Value == null && !panel.Status.StartsWith("Чтение"));
            Check(board.Gauge.NeedleAngle < Meter.Angle(0) && model.Number(3)=="—","no HTTPS parked outside scale");
            board.BeginTurn(AtAngle(-135,54));
            await Save("empty-dark");
            board.BeginTurn(AtAngle(135,54));
            await Save("empty-bright");
            board.LightTo(45);
            await Save("empty");
            Check(model.Empty && board.Gauge.Value == null && !window.History.IsEnabled, "empty source reset");
            await ScheduleReview.Exercise(window, Output, Check);
            var menu = window.TrayMenu;
            Check(menu is { Items.Count: 5 } && !menu.Items[1].Enabled && menu.Items[2].Text == "Параметры наблюдения" && menu.Items[4].Text == "Выход", "review menu");
            menu!.Items[4].PerformClick();
            Check(window.TrayMenu == null && !panel.Polling && !board.Live, "explicit exit disposes Iris and panel");
            Log("PASS review");
        }
        catch (Exception ex) { Log(ex.ToString()); Application.Current.Shutdown(1); }
    }
}
