using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows.Automation;
using Specula.UiLab;

namespace Specula.Pilot.Tests;

internal static partial class IndicatorReview
{
    internal static PrecisionSeries StabilityExample()
    {
        var rows=new List<Observation>();
        for(int i=0;i<10;i++)
        {
            var round=Guid.NewGuid();
            for(int lane=0;lane<6;lane++)
            {
                bool bad=lane switch {1=>i==9,3=>i<2,4=>i>=4 && i<9,5=>true,_=>false};
                rows.Add(Row(lane,First.AddMinutes((i-9)*6),bad?"failed":"ok") with {Round=round});
            }
        }
        return PrecisionSeries.FromObservations(rows,First,Snapshot(Parameters with { ConfiguredControl=TimeSpan.FromMinutes(6) }));
    }

    static void CheckStability(Action<bool,string> check,string folder)
    {
        int? Level(int successes,int count)=>new LampStability(successes,count-successes,0,First,First).Level;
        foreach(var (ok,level) in new[]{(100,6),(99,5),(95,5),(94,4),(85,4),(84,3),(70,3),(69,2),(50,2),(49,1),(0,1)})
            check(Level(ok,100)==level,"threshold "+ok);
        check(Level(189,199)==4 && Level(94,199)==1,"ratios are not rounded before comparison");
        var demo=new Model(StabilityExample());
        int[] successes=[10,9,10,8,5,0], levels=[6,4,6,3,2,1];
        for(int lane=0;lane<6;lane++)
        {
            var score=demo.Stability(lane);
            check(score.Success==successes[lane] && score.Defined==10 && demo.Lamp(lane).Level==levels[lane] &&
                demo.Lamp(lane).Brightness==.75,"independent stability "+lane);
        }
        check(demo.LampState(1)==ReadingState.Failed && demo.Aperture(1)=="67%" &&
            demo.LampState(3)==ReadingState.Normal && demo.LampInfo(3).Contains("80%") &&
            demo.Aperture(3)=="50%" && demo.LampState(4)==ReadingState.Recovered && demo.LampState(5)==ReadingState.Failed,
            "red 9/10, green 8/10, recovered 5/10 and visible 0/10");
        check(demo.Stability(3).CoveredFrom==First.AddMinutes(-54),"explicit partial window coverage");
        demo.Index=3;
        check(demo.Stability(3).Defined==4 && demo.Stability(3).Level==null && demo.LampInfo(3).Contains("Мало данных"),"no future in history");
        demo.Index=demo.Last;
        check(demo.Stability(3).Level==3,"rewind does not modify estimate");
        var p=Parameters with { ConfiguredControl=TimeSpan.FromSeconds(60) };
        PrecisionSeries Series(IEnumerable<Observation> rows,DateTimeOffset? now=null)=>PrecisionSeries.FromObservations(rows,now??First,Snapshot(p));
        Model Show(params Observation[] rows)=>new(Series(rows));
        Observation At(int minutes,string code="ok",int lane=3)=>Row(lane,First.AddMinutes(-minutes),code);
        check(Show().Stability(0).Level==null && Show().LampInfo(0).Contains("Мало данных"),"empty");
        for(int count=1;count<=5;count++)
        {
            var few=Show(Enumerable.Range(0,count).Select(i=>At(i,"failed")).ToArray());
            check(few.Lamp(3).Level==(count<5?3:1) && (few.Stability(3).Level==null)==(count<5) &&
                few.LampInfo(3).Contains("Мало данных")== (count<5),"sample size "+count);
        }
        var four=Show(Enumerable.Range(0,10).Select(i=>At(i,i<6?"failed":"ok")).ToArray());
        check(four.Stability(3) is {Success:4,Failed:6,Level:1} && four.LampState(3)==ReadingState.Failed,"4/10");
        var last=At(0);
        var inside=At(61) with {CompletedAt=First.AddHours(-1).AddTicks(1)};
        var same=At(60,"failed");
        var boundary=Show(inside,same,last,last);
        check(boundary.Stability(3) is {Success:2,Failed:0},"left boundary excluded, right included, completion time, duplicate ID");
        var later=At(0,"ok",1) with { Round=last.Round,CompletedAt=First.AddSeconds(5) };
        var asynchronous=new Model(Series([inside,same,last,later],First.AddSeconds(5)));
        check(asynchronous.Stability(3).WindowEnd==First && asynchronous.Stability(3).Success==2 &&
            asynchronous.Stability(1).WindowEnd==later.CompletedAt,"lane completion independent of slower neighbour");
        var wrong=last with {Evidence=new(last.Evidence!){["collectionSessionId"]=Guid.NewGuid().ToString()}};
        check(Show(At(1),wrong).Stability(3).Defined==1 &&
            Show(At(1) with { Profile=new("fixture","sample","other") },last).Stability(3).Defined==1 &&
            Show(At(1) with { Evidence=new(last.Evidence!){["configVersion"]="5"} },last).Stability(3).Defined==1,
            "session profile and revision boundaries");
        var uncertain=Show(At(5),At(4,"agent_inconclusive"),At(3,"peer_busy"),At(2,"fresh_not_due"),At(1) with {Metrics=null},last);
        check(uncertain.Stability(3) is {Success:2,Failed:0,Uncertain:2},"distinct exclusions");
        var anomaly=At(1,"ok",0) with {Code="interfaces_partial",Metrics=new(){["interfaces_up"]=1}};
        check(Show(anomaly).Stability(0).Success==1 &&
            Show(anomaly with {Metrics=null}).Stability(0) is {Success:0,Uncertain:1},"anomaly requires actual success evidence");
        var denied=Show(At(2,"ok",5),At(1,"denied",5),At(0,"fresh_not_due",5));
        check(denied.Stability(5) is {Success:1,Uncertain:1} && denied.Caption(5)=="ЗАПРЕТ ОС","OS denial is not an outcome");
        var disabled=Show(Enumerable.Range(0,7).Select(i=>At(i,i==0?"unconfigured":"ok")).ToArray());
        check(disabled.Lamp(3).Level==0 && disabled.Stability(3).Level==null,"disabled closes and suppresses score");
        var stale=Show(Enumerable.Range(0,7).Select(i=>At(i)).ToArray());
        check(stale.AdvanceLamps(First+p.CoverageWindow+TimeSpan.FromSeconds(1)) && stale.LampState(3)==ReadingState.Stale &&
            stale.Stability(3).Level==null && !stale.LampInfo(3).Contains("Стабильность"),"stale without new input");
        stale.Archive=true;
        check(stale.LampState(3)==ReadingState.Normal && stale.Stability(3).Level==6,"archived edge is not aged by wall clock");
        foreach(int lane in new[]{4,5})
        {
            var timed=Show(At(61,"failed",lane),At(39,"ok",lane),At(23,"ok",lane),At(10,"ok",lane),
                At(3,"ok",lane),At(2,"fresh_not_due",lane),At(1,"fresh_not_due",lane),At(0,"fresh_not_due",lane));
            var frozen=timed.Stability(lane);
            check(frozen is {Success:4,Failed:1,Level:3} && frozen.WindowEnd==First.AddMinutes(-3) &&
                timed.Lamp(lane).Level==3 && timed.LampInfo(lane).Contains("07:50:38"),"hold through aged-out failure "+lane);
            timed.AdvanceLamps(First.AddSeconds(61));
            check(timed.Stability(lane)==frozen && timed.Lamp(lane).Level==3,"poll freezes rare probe "+lane);
            timed.Index=4;
            check(timed.Stability(lane)==frozen,"history before scheduled waits "+lane);
            timed.Index=timed.Last;
            timed.AdvanceLamps(First.AddSeconds(80));
            check(timed.Stability(lane).Level==null && timed.LampState(lane)==ReadingState.Stale,"expiry overrides held estimate "+lane);
        }

        string path=Directory.CreateDirectory(Path.Combine(folder,"history-"+Guid.NewGuid().ToString("N"))).FullName;
        var longRun=Enumerable.Range(0,120).Select(i=>At(i)).ToArray();
        foreach(var group in longRun.OrderBy(r=>r.At).GroupBy(r=>r.At.UtcDateTime.Date))
            File.WriteAllLines(Path.Combine(path,$"specula-{group.Key:yyyy-MM-dd}.jsonl"),
                group.Select(r=>JsonSerializer.Serialize(r,Json.Options)));
        var source=new JournalFeed(path,lampHistory:true).Read();
        Model FromFeed(FeedResult feed)=>new(PrecisionSeries.FromObservations(feed.Rows,First,Snapshot(p),lampHistory:feed.LampHistory));
        var hidden=FromFeed(source);
        check(hidden.Last+1==ObservationParameters.DisplayRounds && hidden.Stability(3).Success==60,"history before visible plot");
        hidden.Index=0;
        check(hidden.Stability(3).Success==60 && hidden.Stability(3).WindowEnd==First.AddMinutes(-hidden.Last),
            "oldest visible slot still has prehistory");

        var file=Directory.GetFiles(path,"*.jsonl").Single();
        using(var gz=new System.IO.Compression.GZipStream(File.Create(file+".gz"),System.IO.Compression.CompressionLevel.Fastest))
            gz.Write(File.ReadAllBytes(file));
        var rotated=new JournalFeed(path,lampHistory:true).Read();
        var originalFeed=new JournalFeed(path).Read();
        check(originalFeed.Rows.Select(r=>r.Id).SequenceEqual(rotated.Rows.Select(r=>r.Id)) &&
            rotated.LampHistory.Count==longRun.Length-originalFeed.Rows.Count &&
            FromFeed(rotated).Stability(3).Success==60,"rotation deduplicated and visible rows untouched");
        var visible=new Model(Series(originalFeed.Rows));
        var extended=FromFeed(rotated);
        check(visible.Curve(3).SequenceEqual(extended.Curve(3)) && visible.Last==extended.Last &&
            visible.Outcomes()==extended.Outcomes(),"plot and count unchanged by older rows");

        File.WriteAllBytes(Path.Combine(path,$"specula-{First.UtcDateTime.AddDays(-1):yyyy-MM-dd}.jsonl.gz"),[1,2,3]);
        var damaged=new JournalFeed(path,lampHistory:true).Read();
        check(originalFeed.Rows.Select(r=>r.Id).SequenceEqual(damaged.Rows.Select(r=>r.Id)) &&
            damaged.LampHistory.Count==0 && FromFeed(damaged).Stability(3).Defined==originalFeed.Rows.Count,
            "broken older gzip cannot displace or erase visible tail");
        var sparse=Show(At(600),At(3),At(0));
        check(sparse.Stability(3).CoveredFrom==First.AddMinutes(-3),"isolated old row is not continuous coverage");
        var mixed=Show(At(1,"ok",3),At(0,"ok",3),At(2,"failed",3) with {CompletedAt=First.AddSeconds(5)});
        check(mixed.Stability(3).Defined==2,"future completion excluded even in an earlier round");
        var motion=new LensMotion();
        var open=new Light("Normal",.75,6);
        var low=new Light("Failed",.75,1);
        Light Frame(Light target,int ms,bool animate=true)=>motion.Sample(target,TimeSpan.FromMilliseconds(ms),animate);
        check(Frame(open,0).Area==1 && Frame(low,0) is {State:"Failed",Brightness:.75,Area:1},"instant colour before blade motion");
        double lastArea=1;
        for(int i=1;i<=30;i++)
        {
            var current=Frame(low,i*30);
            check(current.Area<lastArea && current.Area>=1d/6 && Frame(low,i*30)==current,"motion sample "+i);
            lastArea=current.Area;
        }
        check(!motion.Moving && Frame(low,1000)==low && Frame(low,2000)==low,"900 ms exact target, no replay");
        Frame(open,2000);
        var mid=Frame(open,2400);
        check(Frame(low,2400).Area==mid.Area && Frame(low,3300)==low,"rapid retarget with no queue");
        check(Frame(open,3400,false)==open && !motion.Moving,"motion disabled");

        var files=new Sources(Path.Combine(AppContext.BaseDirectory,"Art"),Path.Combine(AppContext.BaseDirectory,"Gauge"));
        using var bank=new Bank(files);
        var board=new Board(files,bank,StabilityExample()){MotionEnabled=()=>false};
        board.SetVisible(true);
        var original=board.State.Lamp(3);
        board.Lens(3);
        board.Flush();
        check(board.State.Lane==3 && board.State.Lamp(3)==original &&
            !AutomationProperties.GetName(board.Lamps[3]).Contains("меняет диафрагму") &&
            AutomationProperties.GetName(board.Lamps[3]).Contains("80%"),"selection and accessible name");
        board.Local(3,-.25);
        board.LightTo(80);
        board.Flush();
        check(Math.Abs(board.State.Lamp(3).Brightness-.6)<1e-8 && board.State.Lamp(3).Level==3 &&
            board.DisplayArea(3)==.5,"local brightness and global dial do not move iris");
        var previousName=AutomationProperties.GetName(board.Lamps[3]);
        var more=Enumerable.Range(0,11).Select(i=>At(i,i>=9?"failed":"ok")).ToArray();
        board.Update(Series(more));
        board.Flush();
        check(board.State.Lamp(3).Level==3 && board.State.Stability(3).Defined==11 &&
            AutomationProperties.GetName(board.Lamps[3])!=previousName &&
            AutomationProperties.GetName(board.Lamps[3]).Contains("определённых 11"),
            "tooltip updates even when level stays constant");
        var time=TimeSpan.Zero;
        board.MotionTime=()=>time;
        board.MotionEnabled=()=>true;
        board.Update(Series(Enumerable.Range(0,10).Select(i=>At(i,"failed"))));
        board.Flush();
        check(board.State.LampState(3)==ReadingState.Failed && board.DisplayArea(3)==.5,
            "WPF transition changes colour before moving");
        time=TimeSpan.FromMilliseconds(450);
        board.Flush();
        var half=board.DisplayArea(3);
        board.Lens(3);
        board.Flush();
        check(Math.Abs(half-1d/3)<1e-8 && board.DisplayArea(3)==half,"WPF halfway frame and no click replay");
        time=TimeSpan.FromMilliseconds(900);
        board.Flush();
        check(board.DisplayArea(3)==1d/6 && board.State.Lamp(3).Brightness>.59,"WPF final area and retained brightness");
        board.SetVisible(false);
    }
}
