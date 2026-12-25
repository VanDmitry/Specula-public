using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Specula.UiLab;

namespace Specula.Pilot.Tests;

// Journal-shaped synthetic rows only. No desktop profile, probes or wall clock.
internal static partial class IndicatorReview
{
    static readonly DateTimeOffset First=new DateTimeOffset(new DateTime(2026,12,19,7,53,38,DateTimeKind.Local));
    static readonly DateTimeOffset Second=First.AddSeconds(182);
    static readonly Guid Node=Guid.NewGuid(), Session=Guid.NewGuid();
    static readonly string[] Channels=[Channel.Network,Channel.Internet,Channel.Server,Channel.Working,Channel.Awg,Channel.Xray];
    static readonly ObservationParameters Parameters=ObservationParameters.For(new Settings{
        ControlIntervalSeconds=180,FreshIntervalSeconds=300,TimeoutSeconds=15
    }) with { Awg=true,Xray=true,Direct=true,Working=true,Ssh=true };

    static Observation Row(int lane,DateTimeOffset at,string kind="ok")
    {
        var evidence=new Dictionary<string,string>{
            ["nodeId"]=Node.ToString(),["collectionSessionId"]=Session.ToString(),["path"]="physical"
        };
        var metrics=new Dictionary<string,double>();
        string code=kind;
        var state=ProbeState.Skipped;
        switch(kind)
        {
            case "ok":
                state=ProbeState.Healthy;
                code=lane switch {0=>"interfaces_up",2=>"ssh_sample",_=>"https_verified"};
                metrics[lane==2?"ssh_ms":"https_ms"]=lane switch {4=>5613.1,5=>1766.1,_=>52};
                evidence["egress"]="verified";
                evidence["stage"]="https_verified";
                metrics["tx_bytes"]=200;
                metrics["rx_bytes"]=300;
                metrics["attempts"]=1;
                break;
            case "failed":
                state=ProbeState.Failed;
                code=lane==4?"handshake_timeout":"tcp_failed";
                evidence["stage"]=lane==4?"udp_attempt":"tcp_attempt";
                metrics["tx_bytes"]=lane==4?80:0;
                metrics["rx_bytes"]=0;
                metrics["attempts"]=1;
                break;
            case "denied":
                evidence["interface_index"]="7";
                evidence["exception_type"]="SocketException";
                evidence["stage"]="tcp_attempt";
                evidence["agent_version"]="1-xray";
                metrics["attempts"]=1;
                metrics["tx_bytes"]=metrics["rx_bytes"]=0;
                code="agent_inconclusive";
                state=ProbeState.Unavailable;
                break;
            case "agent_inconclusive":
            case "unconfigured":
                state=ProbeState.Unavailable;
                break;
        }
        return Observation.Create(Guid.NewGuid(),at,ObservationKind.Measurement,Channels[lane],"2",
            new("fixture","sample","test"),state,code,metrics:metrics,evidence:evidence) with { CompletedAt=at };
    }

    static CollectorState Snapshot(ObservationParameters p)=>new(Node,Session,First.AddHours(-1),Parameters:p);

    internal static PrecisionSeries Example()
    {
        var rows=new List<Observation>();
        var a=Guid.NewGuid();
        var b=Guid.NewGuid();
        for(int lane=0;lane<6;lane++)
        {
            var end=lane==4?First:First.AddSeconds(-4);
            rows.Add(Row(lane,end) with {Round=a,At=First.AddSeconds(-6)});
            rows.Add(Row(lane,Second,lane>=4?"fresh_not_due":"ok") with {Round=b,At=Second.AddSeconds(-2)});
        }
        return PrecisionSeries.FromObservations(rows,Second,Snapshot(Parameters) with {
            LastId=rows[7].Id,RoundCompletedUtc=Second,NextFreshUtc=First+Parameters.FreshInterval,
            NextControlUtc=Second+Parameters.Control
        });
    }

    internal static int Run(string report)
    {
        using var output=new StreamWriter(report,false);
        int checks=0;
        void Check(bool ok,string name)
        {
            if(!ok) throw new InvalidDataException(name);
            output.WriteLine("PASS "+name);
            checks++;
        }
        try
        {
            var example=new Model(Example());
            Check(example.Outcomes()=="Проб 4   ·   успех 4   ·   отказ 0" &&
                Enumerable.Range(0,6).Count(i=>example.Read(i).HasCurrentResult)==4 &&
                example.Events().Count(e=>e.Slot==1 && e.Reading.Scheduled)==2 &&
                !example.Events().Any(e=>e.Reading is {State:ReadingState.Skipped,Scheduled:false}),"4/6, scheduled 2, skipped 0");
            example.Index=0;
            Check(Enumerable.Range(0,6).All(i=>example.Read(i).HasCurrentResult),"6/6 first round");
            example.Index=1;
            foreach(int lane in new[]{4,5})
            {
                string name=Model.Names[lane]+" ";
                string stamp=lane==4?"07:53:38":"07:53:34";
                Check(example.Caption(lane)=="РАБОТАЕТ" && example.Stamp(lane)==stamp &&
                    example.Previous(lane)=="Проба 3 мин назад" && example.Lamp(lane)==new Light("Normal",.75,6),name+"example");
                Check(example.LampInfo(lane).Contains(stamp) && example.LampInfo(lane).Contains("Ожидание по плану") &&
                    example.LampInfo(lane).Contains(lane==4?"5613":"1766"),name+"accessible detail");
                Check(example.State(lane)==ReadingState.Skipped && example.Read(lane).Display.Scheduled &&
                    !example.Read(lane).HasCurrentResult && example.Number(lane)=="—" && example.Curve(lane).Single().Slot==0 &&
                    example.HistoryDetail(1,lane).Contains("ОЖИДАНИЕ ПО ПЛАНУ"),name+"no extra point or measurement");
                var latest=new Model(Example());
                latest.AdvanceLamps(First.AddSeconds(301));
                Check(latest.Caption(lane)=="РАБОТАЕТ" && latest.Previous(lane)=="Проба 5 мин назад",name+"minimum elapsed before next round");
                latest.AdvanceLamps(Second.AddSeconds(196));
                Check(latest.LampState(lane)==ReadingState.Stale && latest.Stamp(lane)=="—",name+"stale without a new series");
                latest.Archive=true;
                Check(latest.Stamp(lane)==stamp && latest.Previous(lane)=="Проба 3 мин назад",name+"archive time");
                var p=Parameters with { ConfiguredControl=TimeSpan.FromSeconds(60),FreshInterval=TimeSpan.FromSeconds(480) };
                var a=Row(lane,First);
                Observation At(int i,string code="fresh_not_due")=>Row(lane,First.AddSeconds(60*i),code);
                PrecisionSeries Series(params Observation[] rows)=>PrecisionSeries.FromObservations(rows,rows.Max(r=>r.AvailableAt),Snapshot(p));
                Model Show(params Observation[] rows)=>new(Series(rows));
                var model=Show(a);
                model.Local[lane]=.7;
                var manual=model.Lamp(lane);
                for(int i=1;i<=7;i++)
                {
                    var rows=Enumerable.Range(0,i+1).Select(j=>j==0?a:At(j)).ToArray();
                    model.Update(Series(rows));
                    Check(model.Lamp(lane)==manual && model.Stamp(lane)=="07:53:38" &&
                        Show(rows).Lamp(lane)==new Light("Normal",.75,6),name+"brightness and redraw wait "+i);
                }
                var expired=Show(Enumerable.Range(0,9).Select(i=>i==0?a:At(i)).ToArray());
                Check(expired.LampState(lane)==ReadingState.Stale && expired.Stamp(lane)=="—",name+"due round cannot extend result");
                Check(Show(At(1)).Lamp(lane).Brightness==0 && Show(At(1)).Stamp(lane)=="—",name+"no first result");
                Check(Show(a,At(2)).Stamp(lane)=="—" && Show(a,At(1) with {Source=Channel.Network},At(2)).Stamp(lane)=="—",
                    name+"missing interval and missing record");
                var failure=At(1,"failed");
                var red=Show(a,failure,At(2));
                Check(red.Lamp(lane)==new Light("Failed",.75,3) && red.Caption(lane)=="ОТКАЗ" && red.Stamp(lane)=="07:54:38" &&
                    !red.LampInfo(lane).Contains(" мс") && !red.Previous(lane).Contains(" мс"),name+"failed without old latency");
                var recovered=Show(failure,At(2,"ok"),At(3));
                recovered.Index=1;
                Check(recovered.LampState(lane)==ReadingState.Recovered,name+"one recovery");
                recovered.Index=2;
                Check(recovered.LampState(lane)==ReadingState.Normal && recovered.Lamp(lane).Level==6,name+"no repeated recovery, aperture retained");
                var future=Show(a,At(1),At(2,"failed"));
                future.Index=1;
                Check(future.LampState(lane)==ReadingState.Normal && future.Stamp(lane)=="07:53:38",name+"no future leak");
                future.Index=2;
                Check(future.LampState(lane)==ReadingState.Failed && future.Stamp(lane)=="07:55:38",name+"new result");
                foreach(var (code,state) in new[]{("agent_inconclusive",ReadingState.NoData),("unconfigured",ReadingState.Disabled),
                    ("peer_busy",ReadingState.Skipped),("denied",ReadingState.NoData)})
                {
                    var interrupted=Show(a,At(1,code),At(2));
                    Check(interrupted.LampState(lane)==state && interrupted.Stamp(lane)=="—" &&
                        interrupted.LampInfo(lane).Contains(interrupted.Record(1,lane)!.Detail) &&
                        !interrupted.Previous(lane).Contains(" мс"),name+"barrier "+code);
                    if(code=="denied" && lane==5) Check(interrupted.Caption(lane)=="ЗАПРЕТ ОС",name+"projected OS denial");
                    interrupted.Index=1;
                    Check(interrupted.Stamp(lane)=="—",name+"dash "+code);
                }
                var other=lane==4?5:4;
                var wait=At(1);
                var mixed=Show(a,Row(other,First,"failed") with {Round=a.Round},wait,
                    Row(other,wait.At,"fresh_not_due") with {Round=wait.Round});
                Check(mixed.LampState(lane)==ReadingState.Normal && mixed.LampState(other)==ReadingState.Failed,name+"independent channels");
                var foreign=a with {Evidence=new(a.Evidence!){["collectionSessionId"]=Guid.NewGuid().ToString()}};
                Check(Show(foreign,wait).Stamp(lane)=="—" &&
                    Show(a with {Profile=a.Profile with { Configuration="other" }},wait).Stamp(lane)=="—",name+"session and profile");
                var revision=a with { Evidence=new(a.Evidence!){["configVersion"]="2"} };
                Check(Show(revision,wait).Stamp(lane)=="—" && Show(revision,wait).LampInfo(lane).Contains("версия"),
                    name+"changed revision");
                var incomplete=At(1) with {Kind=ObservationKind.Event,Code="fin01_incomplete"};
                Check(Show(a,incomplete,At(2)).LampInfo(lane).Contains("Незавершённый") &&
                    Show(a,wait with {Source=Channel.Network},At(2)).LampInfo(lane).Contains("Нет записи"),name+"broken chain hint");
                Check(new Model(PrecisionSeries.FromObservations([a,wait],wait.At,Snapshot(Parameters))).Stamp(lane)=="—",
                    name+"changed control interval");
                var reconfigured=Snapshot(p) with {LastId=wait.Id,RoundCompletedUtc=wait.At,NextFreshUtc=First.AddSeconds(400)};
                Check(new Model(PrecisionSeries.FromObservations([a,wait],wait.At,reconfigured)).Stamp(lane)=="—",
                    name+"mismatched fresh schedule");
                var steady=Show(a,wait);
                var light=steady.Lamp(lane);
                Check(Enumerable.Range(1,9).All(i=>!steady.AdvanceLamps(wait.At.AddSeconds(i*5)) && steady.Lamp(lane)==light) &&
                    steady.AdvanceLamps(wait.At.AddSeconds(60)) && steady.Lamp(lane)==light,name+"stable polling and minute rollover");
                var disabled=lane==4?p with {Awg=false}:p with {Xray=false};
                Check(new Model(PrecisionSeries.FromObservations([a,wait],wait.At,Snapshot(disabled))).Stamp(lane)=="—" &&
                    new Model(PrecisionSeries.FromObservations([a,wait],wait.At)).Stamp(lane)=="—",name+"disabled and unknown settings");
                var warning=new Reading(ReadingState.Anomaly,42,First,"Отклонение");
                Check(Model.PlannedSignal(lane,warning).Lamp(.75)==new Light("Anomaly",.75,3) &&
                    Model.PlannedSignal(lane,warning).Caption=="ОТКЛОНЕНИЕ",name+"anomaly presentation");
                var denied=new Reading(ReadingState.NoData,null,First,"Запрет",true){LocalConnectDenied=true};
                Check(Model.PlannedSignal(lane,denied).Caption=="ЗАПРЕТ ОС",name+"OS denial presentation");
            }
            CheckStability(Check,Path.GetDirectoryName(Path.GetFullPath(report))!);
            output.WriteLine($"PASS total {checks}");
            return 0;
        }
        catch(Exception ex) { output.WriteLine(ex); return 3; }
    }
}
