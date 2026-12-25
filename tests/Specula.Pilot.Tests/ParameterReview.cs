using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Specula.Desktop;
using Specula.UiLab;

namespace Specula.Pilot.Tests;

// Runs the read-only dialog without App, logon, tray, services or IPC.
internal static class ParameterReview
{
    internal static int Run(string output)
    {
        if (Directory.Exists(output)) return 2;
        Directory.CreateDirectory(output);
        void Check(bool success, string name)
        {
            if (!success) throw new InvalidDataException(name);
            File.AppendAllText(Path.Combine(output, "review.log"), $"PASS {name}\n");
        }
        try
        {
            var now = DateTimeOffset.UtcNow;
            var bound = new Dictionary<string,string> { ["path"]="bound", ["interface_index"]="4", ["address_source"]="pinned" };
            var denied = new System.Net.Sockets.SocketException(10013);
            Check(HttpsProbe.LocalDenial(denied,true,bound) is { State:ProbeState.Unavailable,Code:"probe_error",Metrics:null } &&
                HttpsProbe.LocalDenial(denied,false,bound)==null &&
                HttpsProbe.LocalDenial(new System.Net.Sockets.SocketException(10061),true,bound)==null &&
                HttpsProbe.LocalDenial(denied,true,new())==null, "physical TCP connect denial distinct from bind and refusal");
            var denialFile = Path.Combine(output, "direct-denial.json");
            var attemptRound = Guid.NewGuid();
            var endpoint = new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 38001);
            HttpsProbe.RecordDenial(denialFile, attemptRound, now, endpoint, endpoint.Address, 8443, 4);
            HttpsProbe.RecordDenial(denialFile, Guid.NewGuid(), now, null, endpoint.Address, 8443, 4);
            HttpsProbe.RecordDenial(denialFile, Guid.NewGuid(), now, endpoint, endpoint.Address, 443, 4);
            using (var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(denialFile)))
            {
                var stamp = doc.RootElement;
                var tuple = $"{endpoint.Address}|{endpoint.Address}|8443";
                Check(stamp.GetProperty("round").GetGuid() == attemptRound &&
                    stamp.GetProperty("processNumber").GetInt32() == Environment.ProcessId &&
                    stamp.GetProperty("at").GetDateTimeOffset() == now &&
                    stamp.GetProperty("sourcePort").GetInt32() == endpoint.Port &&
                    stamp.GetProperty("adapter").GetInt32() == 4 &&
                    stamp.GetProperty("digest").GetString() == Convert.ToHexString(
                        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(tuple))) &&
                    !stamp.GetRawText().Contains(endpoint.Address.ToString()), "local direct denial correlation without addresses");
            }
            HttpsProbe.RecordDenial(output, attemptRound, now, endpoint, endpoint.Address, 8443, 4);
            var settings = new Settings { ControlIntervalSeconds = 600, TimeoutSeconds = 22,
                DnsName = "unused.invalid", Ssh = new("unused.invalid", "fixture", "never-opened") };
            var p = ObservationParameters.For(settings);
            var head = new CollectorState(Guid.NewGuid(), Guid.NewGuid(), now.AddHours(-2), Parameters:p);
            string file = Path.Combine(output, "sample.json");
            Checkpoint.Save(file, head);
            var restored = Checkpoint.Load<CollectorState>(file);
            Check(restored == head && !File.ReadAllText(file).Contains("unused.invalid"), "safe checkpoint roundtrip");
            Checkpoint.Save(file, head with { Parameters = null, AnalysisWindow = [Guid.NewGuid()] });
            Check(Checkpoint.Load<CollectorState>(file) is { Parameters:null, AnalysisWindow.Length:1 }, "legacy checkpoint");
            Observation Fact(int minutes) => Observation.Create(Guid.NewGuid(), now.AddMinutes(-minutes),
                ObservationKind.Measurement, Channel.Network, "sample", settings.Profile, ProbeState.Healthy, "interfaces_up",
                evidence:new() { ["nodeId"]=head.NodeId.ToString(), ["collectionSessionId"]=head.CollectionSessionId.ToString() })
                with { CompletedAt = now.AddMinutes(-minutes) };
            var first = Fact(21);
            var last = Fact(11);
            PrecisionSeries Series(CollectorState? state) => PrecisionSeries.FromObservations([first,last],now,state);
            var current = Series(restored);
            Check(current.Parameters == p && current.Connect(0,1), "matching session applies configured cadence");
            Check(Series(head with { CollectionSessionId = Guid.NewGuid() }).Parameters == null, "other session");
            Check(Series(head with { NodeId = Guid.NewGuid() }).Parameters == null, "other node");
            Check(Series(null).Parameters == null && !Series(null).Connect(0,1), "history does not borrow settings");
            Check(current.Latest(1,0).Freshness == ReadingFreshness.Fresh &&
                Series(null).Latest(1,0).Freshness == ReadingFreshness.Stale, "display follows actual coverage");
            var historyDir=Directory.CreateDirectory(Path.Combine(output,"range")).FullName;
            var baseline=now.AddDays(-2).UtcDateTime.Date.AddHours(21);
            var records=Enumerable.Range(0,100).Select(i=>{
                var at=new DateTimeOffset(baseline.AddMinutes(3*i),TimeSpan.Zero);
                var row=Fact(1);
                return row with { At=at,CompletedAt=at.AddSeconds(1),DurationMs=1000,
                    Profile=row.Profile with { Configuration=i<75?"fixture-a":"fixture-b" },
                    Metrics=new(){["interfaces_up"]=2} };
            }).ToArray();
            foreach(var day in records.GroupBy(r=>r.At.UtcDateTime.Date)){
                var path=Path.Combine(historyDir,$"specula-{day.Key:yyyy-MM-dd}.jsonl");
                var bytes=System.Text.Encoding.UTF8.GetBytes(string.Concat(day.Select(r=>
                    System.Text.Json.JsonSerializer.Serialize(r,Json.Options)+"\n")));
                if(day.Key==baseline.Date){
                    using var target=File.Create(path+".gz");
                    using var gz=new System.IO.Compression.GZipStream(target,System.IO.Compression.CompressionLevel.Fastest);
                    gz.Write(bytes);
                }else File.WriteAllBytes(path,bytes);
            }
            var reader=new JournalFeed(historyDir);
            var old=reader.History(records[0].At,records[^1].At);
            var full=PrecisionSeries.FromObservations(old.Rows,now,history:true);
            Check(!old.Incomplete && full.Scene.Samples.Length==100 && !full.Connect(74,75) && full.Connect(73,74),
                "compressed and open history across UTC midnight and configuration boundary");
            Check(HistoryPlot.Value(5,0,full.Latest(4,0).SlotObservation!,null)==2,"Windows graph from archived metrics");
            var graphs=new HistoryWindow(reader,true);
            var graphBody=(DockPanel)graphs.Content;
            var combos=graphBody.Children.OfType<WrapPanel>().SelectMany(w=>w.Children.OfType<ComboBox>()).ToArray();
            var work=graphs.Dispatcher.InvokeAsync(graphs.ReadRangeAsync).Task.Unwrap();
            var deadline=DateTime.UtcNow.AddSeconds(10);
            while(!work.IsCompleted && DateTime.UtcNow<deadline)
                graphs.Dispatcher.Invoke(()=>{},System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            if(work.IsFaulted)throw work.Exception!;
            Check(work.IsCompletedSuccessfully,"graph window loads archive");
            combos[0].SelectedIndex=5;
            var graphSize=new Size(1070,600);
            graphBody.Measure(graphSize);graphBody.Arrange(new Rect(graphSize));graphBody.UpdateLayout();
            var graphArea=graphs.Charts.First();
            Check(graphs.Charts.Select(c=>c.Mode).Order().SequenceEqual(new[]{5,13}) &&
                graphs.Charts.All(c=>c.From==graphArea.From && c.Until==graphArea.Until),"shared time range across units");
            Check(graphArea.Data?.Scene.Samples.Length==21 && graphArea.Mode==5,"one hour ending at archive edge");
            var bitmap=new RenderTargetBitmap(1070,600,96,96,PixelFormats.Pbgra32);
            bitmap.Render(graphBody);
            var encoder=new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using(var outputGraph=File.Create(Path.Combine(output,"graphs.png")))encoder.Save(outputGraph);
            graphs.Close();
            var sample=new Reading(ReadingState.Normal,500,now,""){DurationMs=5000};
            var phases=new Dictionary<string,double>{{AwgTiming.Begin,1000000},{AwgTiming.Sent,1000100},
                {AwgTiming.Handshake,1080500},{AwgTiming.End,1500000}};
            var stamped=sample with { Metrics=phases };
            Check(HistoryPlot.Value(12,4,stamped,null)==80.5 && HistoryPlot.Value(12,5,stamped,null)==null,
                "engine handshake measured from first UDP write, separate from HTTPS and process duration");
            Check(HistoryPlot.PairDetail(sample with {Started=now.AddMilliseconds(1429)},sample with {Started=now})
                .Contains("+1429") && HistoryPlot.PairDetail(sample,null)=="","start offset with overlapping probe lifetimes");
            var relayStart=AwgTiming.Us(now)+2000000;
            var relaySample=sample with {Started=now,Metrics=new Dictionary<string,double>{
                [XrayPhase.StartKey]=relayStart,[XrayPhase.ConnectedKey]=relayStart+50000,[XrayPhase.EndKey]=relayStart+700000}};
            Check(HistoryPlot.RelayDetail(relaySample).Contains("50 мс") &&
                HistoryPlot.PairDetail(relaySample,sample with {Started=now,Completed=now.AddSeconds(1)}).Contains("1000 мс") &&
                HistoryPlot.PairDetail(relaySample,sample with {Started=now,Completed=now.AddSeconds(3)}).Contains("не установлено"),
                "TCP timing separate from VPN and probe lifetime");
            Check(HistoryPlot.Value(10,4,sample,sample with {Value=750})==-250 &&
                HistoryPlot.Value(11,5,sample,null)==null && HistoryPlot.Value(12,4,sample,null)==null &&
                HistoryPlot.Value(0,4,sample with {State=ReadingState.Failed},null)==null &&
                HistoryPlot.Value(2,4,sample with {State=ReadingState.Skipped},null)==null,"signed gaps, no invented timing");
            var local=p with { Linked=true };
            var view=new ObservationView("","","",false,false,false,Profile:local);
            Check(view.ProfileName=="Локальный · обмен" &&
                (view with {Profile=local with {ConfigVersion=3}}).ProfileName=="Профиль центра v3","exchange is not a policy");
            var windows=Fact(1);
            Observation Lane(string source,string code,ProbeState state=ProbeState.Unavailable) =>
                windows with { Id=Guid.NewGuid(),Source=source,Code=code,State=state };
            var ssh=Lane(Channel.Server,"ssh_unavailable");
            var direct=Lane(Channel.Internet,"unconfigured");
            var tunnel=Lane(Channel.Working,"unconfigured");
            var finished=now.AddSeconds(-50);
            var awg=Lane(Channel.Awg,"unconfigured");
            Model Case(ObservationParameters profile,Observation web,Observation working,Guid? lastId=null) =>
                new(PrecisionSeries.FromObservations([windows,web,ssh,working,awg,
                    Lane(Channel.Xray,"unconfigured")],now,head with {Parameters=profile,RoundCompletedUtc=finished,LastId=lastId??windows.Id}));
            var finalModel=Case(local,direct,tunnel);
            Check(finalModel.Coverage(local,finished)=="2/6" && finalModel.Value(1)==null && finalModel.Value(3)==null,
                "configured channels include SSH without a result");
            ssh=ssh with { State=ProbeState.Healthy,Code="ssh_sample" };
            Check(Case(local,direct,tunnel).Value(2)==null,"SSH needs a measured duration");
            ssh=ssh with { Metrics=new(){["ssh_ms"]=72} };
            Check(Case(local,direct,tunnel).Value(2)==72,"SSH with a measured duration");
            var guarded=local with {Awg=true,RestrictedSsh=true};
            awg=Lane(Channel.Awg,"unconfigured",ProbeState.Skipped) with {Version="2"};
            var pendingCentre=Case(guarded,direct,tunnel);
            Check(pendingCentre.Coverage(guarded,finished)=="3/6" && pendingCentre.Value(4)==null &&
                pendingCentre.Read(4).Display.Detail.Contains("Центр"),"pending centre format never counts as AWG");
            awg=Lane(Channel.Awg,"peer_state_unverified",ProbeState.Skipped);
            var waiting=Case(guarded,direct,tunnel);
            Check(waiting.Coverage(guarded,finished)=="3/6" && waiting.Value(4)==null &&
                waiting.Read(4).Display.Detail.Contains("простой"),"missing peer evidence stays a skip");
            awg=awg with {State=ProbeState.Healthy,Code="https_verified",
                Evidence=new(awg.Evidence!){["egress"]="verified",["path"]="physical",["stage"]="https_verified"},
                Metrics=new(){["attempts"]=1,["tx_bytes"]=200,["rx_bytes"]=300,["https_ms"]=448}};
            var verified=Case(guarded,direct,tunnel);
            foreach(int lane in new[]{4,5}){
                Observation Dot(int minutes)=>Fact(minutes) with {Source=ModelChannel(lane),Version="2",
                    Evidence=new(awg.Evidence!),Metrics=awg.Metrics,Code="https_verified",State=ProbeState.Healthy};
                static string ModelChannel(int n)=>n==4?Channel.Awg:Channel.Xray;
                var middle=Dot(2) with {State=ProbeState.Skipped,Code="fresh_not_due",Metrics=null};
                var begin=Dot(3);var end=Dot(1);
                Model Plot(Observation gap)=>new(PrecisionSeries.FromObservations([begin,gap,end],now,head));
                var trace=Plot(middle).Curve(lane).ToArray();
                Check(trace.Length==2 && !trace[0].Connect && trace[1].Connect,"only scheduled gap joined "+lane);
                foreach(var gap in new[]{middle with {Code="peer_busy"},middle with {State=ProbeState.Failed,Code="tcp_failed"},
                    middle with {State=ProbeState.Unavailable,Code="probe_error"},middle with {Source=Channel.Network},
                    middle with {Evidence=new(middle.Evidence!){["collectionSessionId"]=Guid.NewGuid().ToString()}}})
                    Check(!Plot(gap).Curve(lane).Any(point=>point.Connect),"broken trace "+lane);
            }
            Check(verified.Coverage(guarded,finished)=="3/6" && verified.Value(4)==448,
                "verified AWG counts once in the six-channel view");
            awg=awg with {State=ProbeState.Skipped,Code="fresh_not_due",Metrics=null};
            var due=Case(guarded,direct,tunnel);
            Check(due.Read(4).Display.Scheduled && due.Caption(4)!=waiting.Caption(4) && due.Value(4)==null,
                "schedule is distinct from a protective skip");
            awg=Lane(Channel.Awg,"unconfigured");
            ssh=Lane(Channel.Server,"ssh_unavailable");
            var iron=local with { Ssh=false, Dns=false };
            Check(Case(iron,direct,tunnel).Read(0).Display.Detail.Contains("DNS не измерялся"),
                "no claim of a DNS response for passive Windows");
            Check(Case(iron,direct,tunnel).Coverage(iron,finished)=="1/6", "intentional exclusions");
            Check(finalModel.Coverage(local,null)=="—" && finalModel.Coverage(local,now)=="—" &&
                Case(local,direct,tunnel,Guid.NewGuid()).Coverage(local,finished)=="—", "no stale or partial round");
            var webProfile=iron with {Direct=true};
            var measured=direct with {State=ProbeState.Healthy,Code="https_verified",Metrics=new(){["https_ms"]=63},
                Evidence=new(direct.Evidence!){["path"]="physical",["egress"]="verified"}};
            var positive=Case(webProfile,measured,tunnel);
            Check(positive.Coverage(webProfile,finished)=="2/6" && positive.DirectGauge && positive.Value(1)==63 &&
                positive.Curve(1).Any(), "direct-only reading on chart and gauge");
            var both=webProfile with { Working=true };
            var files=new Sources(Path.Combine(AppContext.BaseDirectory,"Art"),Path.Combine(AppContext.BaseDirectory,"Gauge"));
            var meter=new Meter(files);
            meter.Set(positive.Read(positive.DirectGauge?1:3),positive.DirectGauge);
            Check(meter.Value==63 && meter.NeedleAngle==Meter.Angle(63),"needle follows the verified direct sample");
            Check(meter.FaceLabel=="HTTPS мс" && meter.PathLabel=="ПРЯМОЙ","direct dial caption");
            meter.Set(positive.Read(1),false,LogAxis.For([63,15000]));
            Check(meter.FaceLabel=="HTTPS мс" && meter.PathLabel=="WORKING","working dial caption");
            var failed=Case(both,measured,tunnel with { State=ProbeState.Failed,Code="tls_timeout" });
            Check(!failed.DirectGauge && failed.Value(3)==null && failed.Coverage(both,finished)=="3/6",
                "a failed tunnel cannot borrow a direct result");
            Check(!Case(both,measured,tunnel).DirectGauge,"configured tunnel cannot borrow a direct result");
            var failedDirect=Case(webProfile,direct with { State=ProbeState.Failed,Code="tcp_timeout" },tunnel);
            meter.Set(failedDirect.Read(failedDirect.DirectGauge?1:3),failedDirect.DirectGauge);
            Check(meter.Value==null && meter.NeedleAngle==-74,"timeout returns needle to mechanical rest");
            Check(failedDirect.HistoryDetail(0,1).Contains("TCP") &&
                !failedDirect.HistoryDetail(0,1).Contains("HTTPS 0") &&
                positive.HistoryDetail(0,1).Contains("HTTPS 63") &&
                waiting.HistoryDetail(0,4).Contains("простой"),"slot-specific hover evidence");
            Check(failedDirect.Coverage(webProfile,finished)=="2/6" && failedDirect.Value(1)==null &&
                !failedDirect.Curve(1).Any(), "failed direct is not a latency");
            foreach(var (peak,max) in new[]{(185d,200),(350d,500),(788.5525,1000),(1500d,2000),
                (3500d,5000),(15000d,20000),(185d,200)})
            {
                var test=Case(webProfile,measured with { Metrics=new(){["https_ms"]=peak} },tunnel);
                meter.Set(test.Read(1),true,test.Axis);
                Check(test.Ceiling>peak && meter.NeedleAngle==Meter.Angle(peak) && meter.NeedleAngle<65,
                    $"range {peak} / {max}");
            }
            var chart=LogAxis.For([512.3852,788.5525]);
            Check(chart.Floor>400 && chart.Top<1000 && !chart.Zero,"both chart limits track data");
            var log=LogAxis.Dial;
            Check(log.Ticks().Count(t=>t.Major && t.Value is 20 or 50)==2,"dial labels");
            Check(Meter.Angle(512.3852,log)<Meter.Angle(788.5525,log),"distinct readings in one range");
            Check(Math.Abs(log.Position(1000)-2*log.Position(100)+log.Position(10))<1e-10 &&
                log.Position(0)<log.Position(10) && Meter.Angle(null,log)==null,"log decades, zero and no data");
            var pane=new ObservationDialog(local,false,model:finalModel);
            Check(pane.Rows.Any(r=>r.Name=="SSH · раунд" && r.Value.Contains("не вернул метрики")) &&
                pane.Rows.Any(r=>r.Name=="Источник настроек" && r.Value=="Локальный профиль"),"F3 separates cause and profile");
            pane.Close();
            foreach (bool history in new[] { false, true })
            {
                var dialog = new ObservationDialog(p, history);
                var content = (FrameworkElement)dialog.Content;
                var rows = dialog.Rows;
                Check(dialog.Lines.Children.OfType<Border>().Any() && !dialog.Lines.Children.OfType<TextBox>().Any(), "view only");
                Check(history ? rows.Any(r=>r.Name=="Профиль источника") && !rows.Any(r=>r.Name=="SSH")
                    : rows.Any(r=>r.Name=="SSH" && r.Value.Contains("600") && r.Value.Contains("22")), "profile scope");
                var size = new Size(840,570);
                content.Measure(size);
                content.Arrange(new Rect(size));
                content.UpdateLayout();
                content.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                content.UpdateLayout();
                Check(dialog.Lines.ActualWidth>580,"readable columns");
                var image = new RenderTargetBitmap(840,570,96,96,PixelFormats.Pbgra32);
                image.Render(content);
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(image));
                using var stream = File.Create(Path.Combine(output, history?"history.png":"session.png"));
                png.Save(stream);
                dialog.Close();
            }
            return 0;
        }
        catch (Exception ex) { File.AppendAllText(Path.Combine(output,"review.log"),ex.ToString()); return 3; }
    }
}
