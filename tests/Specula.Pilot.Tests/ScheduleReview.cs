using System;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Specula.Desktop;
using Specula.UiLab;

namespace Specula.Pilot.Tests;

// Actual collector and monotonic scheduler, synthetic measurements and local
// watchdog signal. No installed profile, scheduled tasks or network probes.
internal static class ScheduleReview
{
    sealed class Sample(string id):IProbe
    {
        public string Id=>id;
        public bool Available=>Id==Channel.Network;
        public async Task<ProbeResult> MeasureAsync(Guid round,CancellationToken token){
            if(!Available)return new(ProbeState.Unavailable,"unconfigured");
            await Task.Delay(1700,token);
            return new(ProbeState.Healthy,"interfaces_up");
        }
    }

    internal static async Task Exercise(MainWindow owner,string output,Action<bool,string> check)
    {
        var dir=Directory.CreateDirectory(Path.Combine(output,"clock")).FullName;
        var home=new RuntimeState(Path.Combine(dir,"stand"));
        var node=home.Initialize();
        home.EnsureProfile();
        var profile=new Settings{Network="fixture",ControlIntervalSeconds=15};
        RuntimeState.SaveConfig(home.Config,profile);
        home.Decide(node,"accepted");
        var tray=new ObservationControl(home,()=>throw new InvalidOperationException());
        ObservationView View(){
            var now=DateTimeOffset.UtcNow;
            return ObservationView.Read(home,ObservationControl.Read(home,now),tray.Active,now);
        }
        var board=owner.Precision.Board;
        owner.Width=1680;owner.Height=930;
        board.State.Archive=false;
        board.LightTo(75);board.Navigate(0);
        var collector=new Collector(profile,new Journal(home.JournalPath,profile.DailyLogBytes),
            [new Sample(Channel.Network),new Sample(Channel.Internet),new Sample(Channel.Server),
             new Sample(Channel.Working),new Sample(Channel.Awg),new Sample(Channel.Xray)],runtime:home);
        var head=Path.Combine(home.JournalPath,"state","collector.json");
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(34));
        var lease=File.Open(Path.Combine(home.Root,"operations","watchdog.lock"),FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None);
        var work=Task.Run(()=>collector.RunAsync(false,null,stop.Token));
        async Task Shot(string name){
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var image=Capture.Wpf((FrameworkElement)owner.Content,1);
            var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(image));
            using var file=File.Create(Path.Combine(dir,name+".png"));
            encoder.Save(file);
        }
        try{
            CollectorState? state;
            while((state=Checkpoint.Head<CollectorState>(head))?.ControlOrigin==null){
                if(work.IsCompleted)await work;
                await Task.Delay(60,stop.Token);
            }
            var completed=state.RoundCompletedUtc!.Value;
            var at=state.LastCompletedUtc!.Value;
            new Signal(1,node,Signal.Key(profile),DateTimeOffset.UtcNow,Health.Current,at,at+Freshness.Window(profile)).Publish(home);
            owner.Precision.ChangeSource(home.JournalPath);
            var running=ObservationControl.Read(home,DateTimeOffset.UtcNow);
            var longInterval=state with{Parameters=ObservationParameters.For(profile with{ControlIntervalSeconds=86400}),
                NextControlUtc=completed.AddDays(1)};
            check(ObservationView.Resolve(running,true,true,longInterval,TimeProvider.System).Seconds.Length==5,"long interval");
            var overdue=state with{ControlOrigin=state.ControlOrigin-60*Stopwatch.Frequency};
            check(ObservationView.Resolve(running,true,true,overdue,TimeProvider.System) is
                {Seconds:"—",Schedule:"Ожидание запуска"},"overdue stays overdue");
            check(ObservationView.Resolve(running,true,false,state,TimeProvider.System) is
                {Active:false,Seconds:"—"},"consent gate");
            check(View() is {Active:true,Seconds:"015"},"active deadline from Core");
            int frame=0;
            bool during=false,after=false;
            await Task.Delay(9500,stop.Token);
            var watch=Stopwatch.StartNew();
            while(frame<20){
                var v=View();owner.Present(v);
                if(v.Schedule=="Измерение…")during=true;
                if(during && v.Seconds!="—" && v.Last!=completed.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss"))after=true;
                File.AppendAllText(Path.Combine(dir,"timeline.txt"),$"{frame:D2} {watch.Elapsed.TotalSeconds:F3} {v.State} {v.Last} {v.Schedule} {v.Seconds}\n");
                await Shot($"frame-{frame:D2}");
                frame++;
                await Task.Delay(Math.Max(1,frame*500-(int)watch.ElapsedMilliseconds),stop.Token);
            }
            check(during&&after,"countdown to measurement to next deadline");
            lease.Dispose();
            check(View() is {Active:false,Seconds:"—"},"watchdog lease loss hides seconds");
            owner.Present(View());await Shot("lost");
            tray.Toggle("running");
            check(View().State=="ОСТАНОВКА","pause waits for collector release");
        }finally{
            stop.Cancel();
            try{await work;}catch(OperationCanceledException)when(stop.IsCancellationRequested){}
            lease.Dispose();
        }
        check(View() is {State:"НА ПАУЗЕ",Seconds:"—",Start:true},"pause confirmed");
        owner.Present(View());await Shot("paused");
        home.SetMode("stopped");
        check(View() is {State:"ОСТАНОВЛЕНО",Seconds:"—",Start:true}&&home.Consent?.Status=="accepted","stop preserves decision");
        owner.Present(View());await Shot("stopped");
        tray.Toggle("stopped");
        check(home.Mode=="running" && !View().Active,"start command cannot prove active");
        home.SetMode("stopped");
    }
}
