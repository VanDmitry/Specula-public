using Specula.Multinode;
namespace Specula.Tests;
public class BoundaryAudit
{
 static DateTimeOffset Zero => DateTimeOffset.UnixEpoch;
 static ProfileKey P => new("lab","role","v1");
 static Observation F(int m) => Observation.Create(Guid.NewGuid(),Zero.AddMinutes(m),ObservationKind.Measurement,Channel.Awg,"2",P,ProbeState.Failed,"handshake_timeout") with {CompletedAt=Zero.AddMinutes(m).AddSeconds(1)};
 static Observation Wait(int m) => F(m) with { State=ProbeState.Skipped, Code="fresh_not_due" };
 static Observation Event(int m,string code) => Wait(m) with { Kind=ObservationKind.Event, Source=code=="stop"?"centre":"scheduler",Code=code };
 [Theory]
 [InlineData("nodeId")]
 [InlineData("collectionSessionId")]
 [InlineData("configVersion")]
 [InlineData("role")]
 [InlineData("profile")]
 [InlineData("returnProfile")]
 [InlineData("period")]
 [InlineData("experiment")]
 [InlineData("gap")]
 [InlineData("sleep")]
 [InlineData("stop")]
 [InlineData("missingSlot")]
 [InlineData("duplicate")]
 public void NoThirdFailureAcrossBoundary(string key)
 {
    var a=F(0);var b=F(6);var c=F(12);
    var rows=new[]{a,b,c};
    switch(key){
      case "profile":rows[2]=c with { Profile=P with {Server="other"} };break;
      case "returnProfile":rows=[a,b,F(9) with {Profile=P with{Server="other"}},c];break;
      case "period":rows[2]=F(1440);break;
      case "experiment":rows[2]=c with {ExperimentId=Guid.NewGuid()};break;
      case "gap":rows=[a,b,Event(8,"observation_gap"),c];break;
      case "sleep":rows=[a,b,Event(8,"sleep"),c];break;
      case "stop":rows=[a,b,Event(8,"stop"),c];break;
      case "missingSlot":rows=[a,Wait(3),b,Wait(9),Wait(15),F(18)];break;
      case "duplicate":rows=[a,b,b];break;
      default:
        var first=key is "nodeId" or "collectionSessionId"?Guid.NewGuid().ToString():"1";
        var second=key is "nodeId" or "collectionSessionId"?Guid.NewGuid().ToString():"2";
        rows=rows.Select((r,i)=>r with {Evidence=new(){[key]=i==2?second:first}}).ToArray();break;
    }
    Assert.DoesNotContain(Research.Replay(rows).Incidents,i=>i.SustainedFailure!=null);
 }
 [Fact]
 public void OnlyRealAttemptsCount(){
   var stats=Assert.Single(Research.Summarize([F(0),Wait(3),F(6),Wait(9),F(12)]));
   Assert.Equal(3,stats.Failed); Assert.Equal(0,stats.Success); Assert.Equal(2,stats.Missing); Assert.Equal(0d,stats.SuccessRate);
 }
 [Fact]
 public void InconsistentHealthyWithoutVerifiedResult(){
   var tracker=Research.Replay([F(0),F(6) with {State=ProbeState.Healthy,Code="agent_inconclusive"}]);
   Assert.Null(Assert.Single(tracker.Incidents).Recovered);
 }
 [Theory]
 [InlineData("gapPlan")]
 [InlineData("gapFailure")]
 [InlineData("gapExplicit")]
 [InlineData("unavailablePlanCode")]
 [InlineData("missingSlot")]
 public void C4NoThirdAfterBreak(string mode){
    var capture=new Capture(Guid.NewGuid(),"isp","home",DataClass.Synthetic,Guid.NewGuid(),"normal",100,180,300);
    Observation[] rows=mode switch{
      "gapPlan"=>[F(0),F(6),Wait(60),F(63)],
      "gapFailure"=>[F(0),F(6),F(60)],
      "gapExplicit"=>[F(0),F(6),Event(8,"observation_gap"),Wait(9),F(12)],
      "unavailablePlanCode"=>[F(0),F(6),Wait(9) with {State=ProbeState.Unavailable},F(12)],
      _=>[F(0),Wait(3),F(6),Wait(9),Wait(15),F(18)]};
    var shot=new Snapshot();var at=Zero.AddHours(2);
    shot.Add(new Packet(new Manifest(1,Guid.NewGuid(),true,capture,at,rows.Length,0,"lab"),[],[],[],
      rows.Select((r,i)=>new SourceLine(r,i+1,"lab")).ToList()),new Specula.Multinode.Delivery(at),at,"lab");
    var series=Assert.Single(Replay.At(shot,DataClass.Synthetic,at.AddMinutes(1)).Series);
    Assert.Null(Assert.Single(series.Incidents).SustainedFailure);
 }
}
