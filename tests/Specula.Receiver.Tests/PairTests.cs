using System.Text.Json;
using Specula.Delivery;
using Specula.UiLab;

namespace Specula.Receiver.Tests;

public sealed class PairTests
{
    readonly Guid node=Guid.NewGuid();
    static readonly DateTimeOffset Start=new(2026,1,1,0,0,0,TimeSpan.Zero);
    static SshLeg Leg(string role,int id)=>new(role,Guid.NewGuid(),1,"ssh_transport_v1",
        new(id,id,id,id,2222,4,1,"physical",1,true),Start,0,1,null,
        [new("tcp",1),new("ident",2),new("kexinit",3),new("host_verified",4),
         new("newkeys_both",5),new("service_accept",6)],"ssh_transport_verified",null,null,7,6,null);
    static SshPair Pair()=>new("ssh_pair_v1",Leg("vad",1),Leg("control",2));
    static SshLeg Skip(SshLeg leg)=>leg with { Code="skipped",Reason="interrupted", Phases=[],
        ElapsedMs=null,TransportMs=null,Binding=null };
    Observation Row(SshPair pair)
    {
        var result=PairedMeasurement.Create(pair);
        return Observation.Create(Guid.NewGuid(),Start,ObservationKind.Measurement,Channel.Server,"2",
            new Settings().Profile,result.State,result.Code,evidence:new(){ ["nodeId"]=node.ToString(),
            ["collectionSessionId"]=Guid.NewGuid().ToString() }) with { Pair=pair,CompletedAt=Start.AddSeconds(1) };
    }
    Observation Read(Observation row)=>FieldArchive.Validate(JsonSerializer.SerializeToUtf8Bytes(row,Json.Options),node);
    void Reject(Observation row)=>Assert.Throws<InvalidDataException>(()=>Read(row));

    [Fact]
    public void KeepBothLegsAndDoNotBlendTrustedMetrics()
    {
        var pair=Pair();
        var row=Row(pair);
        Assert.Equal(ProbeState.Healthy,Read(row).State);
        Assert.True(PairedMeasurement.Comparable(pair,1,1,TimeSpan.Zero));
        Assert.False(PairedMeasurement.Comparable(pair,2,1,TimeSpan.Zero));
        Assert.False(PairedMeasurement.Comparable(pair,1,2,TimeSpan.Zero));
        Reject(row with { Metrics=new(){["ssh_ms"]=6} });
        Reject(row with { Code="ssh_sample" });
        Reject(row with { Pair=null });
        Reject(row with { Source=Channel.Working });
        Reject(row with { Version="1" });
        Reject(row with { State=ProbeState.Failed });
        Reject(row with { Pair=pair with { Control=pair.Control with { Attempt=pair.Vad.Attempt } } });
        Reject(row with { Pair=pair with { Vad=pair.Vad with { Phases=pair.Vad.Phases[..5] } } });
        Reject(row with { Pair=pair with { Vad=pair.Vad with { StartUtc=Start.AddMinutes(1) } } });
        row.Evidence!["target"]="host.invalid";
        Reject(row);
    }

    [Fact]
    public void PrecisionShowsSeparateLegsWithoutInventingAServerLatency()
    {
        var pair=Pair();
        var row=Row(pair);
        var slot=PrecisionSeries.FromObservations([row,Read(row)],Start.AddSeconds(2)).Latest(0,2);
        Assert.Equal(ReadingState.Normal,slot.Display.State);
        Assert.Null(slot.Display.Value);
        Assert.Contains("A 6",slot.Display.Detail);
        Assert.Contains("B 6",slot.Display.Detail);
        var half=Read(Row(pair with { Control=Skip(pair.Control) }));
        slot=PrecisionSeries.FromObservations([half],Start.AddSeconds(2)).Latest(0,2);
        Assert.Contains("A 6",slot.Display.Detail);
        Assert.Contains("B пропуск",slot.Display.Detail);
        Assert.False(slot.HasCurrentResult);
        Assert.Null(slot.Display.Value);
        var mixed=row with { Metrics=new(){["ssh_ms"]=50} };
        slot=PrecisionSeries.FromObservations([mixed],Start.AddSeconds(2)).Latest(0,2);
        Assert.Equal(ReadingState.NoData,slot.Display.State);
        Assert.Null(slot.Display.Value);
    }

    [Fact]
    public void PartialResultRemainsUsableAndRotationBreaksComparison()
    {
        var pair=Pair();
        var partial=Read(Row(pair with { Control=Skip(pair.Control) }));
        Assert.Equal(ProbeState.Unavailable,partial.State);
        Assert.Equal(6,partial.Pair!.Vad.TransportMs);
        Assert.Null(partial.Pair.Control.TransportMs);
        Assert.False(PairedMeasurement.Comparable(partial.Pair,1,1,TimeSpan.FromSeconds(1)));
        var changed=pair with { Control=pair.Control with { Epoch=2 } };
        Assert.False(PairedMeasurement.Comparable(Read(Row(changed)).Pair!,1,1,TimeSpan.FromSeconds(1)));
        var badBinding=pair.Control.Binding! with { Host=pair.Vad.Binding!.Host };
        Assert.False(PairedMeasurement.Comparable(pair with { Control=pair.Control with { Binding=badBinding } },1,1,TimeSpan.Zero));
        var fail=pair.Vad with { Code="ssh_transport_failed", Next="tcp",Reason="timeout",
            Phases=[],TransportMs=null,Binding=pair.Vad.Binding with { PeerConfirmed=false } };
        var down=Read(Row(pair with { Vad=fail }));
        Assert.Equal(ProbeState.Failed,down.State);
        Assert.Equal(6,down.Pair!.Control.TransportMs);
        Assert.True(PairedMeasurement.Comparable(down.Pair,1,1,TimeSpan.Zero));
    }
}
