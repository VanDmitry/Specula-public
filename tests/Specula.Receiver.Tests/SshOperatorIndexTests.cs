using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed partial class SshOperatorTests
{
    SshClientRound Original=>new(slot.Key,"external",inventory,slot);
    SshClientRound Other(double offset=0,double? error=1)
    {
        var key=new SshRoundKey(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid());
        var pair=slot.Pair;
        var vad=pair.Vad with { Attempt=Guid.NewGuid(),StartUtc=start.AddMilliseconds(offset),ClockErrorMs=error };
        var controlLeg=pair.Control with { Attempt=Guid.NewGuid(),Tag=new string('E',64) };
        return new(key,"reference",inventory,new(key,Guid.NewGuid(),new("ssh_pair_v1",vad,controlLeg)));
    }

    SshReport Event(bool second=false,double elapsed=7)
    {
        var source=(second?inventory.Control:inventory.Vad).Source;
        var id=Guid.NewGuid();
        var e=new SshServerEvent(id,source.Id,source.Role,source.Epoch,source.Endpoint,start,1,
            [new("accepted",1),new("ident",2),new("kexinit",3),new("newkeys_both",4),new("request_seen",5),
                new("reply_built",6),new("write_ok",elapsed)],"write_ok",null,second?slot.Pair.Control.Tag:slot.Pair.Vad.Tag);
        var record=new SshReport(id,e,null);
        Assert.NotNull(inbox.For(source).Accept(source,record));
        return record;
    }

    Task<SshOperatorView> Indexed(SshAttemptIndex index,SshOperatorView? previous=null,SshRoundKey? key=null)=>
        inbox.ReviewAsync(index,key??slot.Key,null,null,start.AddSeconds(1),TimeSpan.FromMinutes(1),50,100,1000,previous);

    [Fact]
    public async Task IndexLateDeliveryRevisesBothObserversWithoutCountingRetries()
    {
        var other=Other();
        var waiting=other with {Slot=null};
        var one=new SshAttemptIndex(1,true,[Original,waiting]);
        var first=await Indexed(one);
        Assert.Equal("no_coverage",first.Vad.Evidence!.Link.State);
        var pending=await Indexed(one,key:other.Key);
        Assert.Equal("missing",pending.Comparison);
        var report=Event();
        Event(true);
        var linked=await Indexed(one,first);
        Assert.Equal(new SshLink("both_confirmed",report.Id,2),linked.Vad.Evidence!.Link);
        var retry=JsonSerializer.Deserialize<SshClientRound>(JsonSerializer.SerializeToUtf8Bytes(Original,Wire.Options),Wire.Options)!;
        var two=new SshAttemptIndex(2,true,[waiting,other,Original,retry,waiting]);
        Assert.Equal(2,two.Keys.Count());
        var changed=await Indexed(two,linked);
        var reordered=new SshAttemptIndex(2,true,[Original,other]);
        Assert.Equal(changed,await Indexed(reordered,changed));
        await Assert.ThrowsAsync<InvalidDataException>(()=>Indexed(new(2,true,[Original]),changed));
        await Assert.ThrowsAsync<InvalidDataException>(()=>Indexed(new(2,false,[Original,other]),changed));
        var peer=await Indexed(two,pending,other.Key);
        Assert.Equal(new SshLink("ambiguous",null,3),changed.Vad.Evidence!.Link);
        Assert.Equal("ambiguous",peer.Vad.Evidence!.Link.State);
        Assert.Equal(linked.Control.Evidence,changed.Control.Evidence);
        Assert.Equal(changed,await Indexed(two,changed));
        await Assert.ThrowsAsync<InvalidDataException>(()=>Indexed(one,changed));
        Assert.Throws<InvalidDataException>(()=>SshSeriesTotals.Count([linked,changed]));
        var store=inbox.For(inventory.Vad.Source);
        Assert.Null(store.Accept(inventory.Vad.Source,report with { Event=report.Event! with {ClockErrorMs=2} }));
        Assert.Equal("conflict",(await Indexed(two,changed)).Vad.Evidence!.Link.State);
    }

    [Theory]
    [InlineData(0,1d,"ambiguous")]
    [InlineData(55,1d,"ambiguous")]
    [InlineData(56,1d,"unknown")]
    [InlineData(59,1d,"unknown")]
    [InlineData(60,1d,"both_confirmed")]
    [InlineData(-54,1d,"ambiguous")]
    [InlineData(-55,1d,"unknown")]
    [InlineData(-59,1d,"both_confirmed")]
    [InlineData(0,null,"unknown")]
    [InlineData(0,55d,"unknown")]
    public async Task IndexBoundsUncertaintyOnBothEdges(double offset,double? error,string expected)
    {
        Event();
        var other=Other(offset,error);
        var result=await Indexed(new(1,true,[Original,other]));
        Assert.Equal(expected,result.Vad.Evidence!.Link.State);
        Assert.Equal(expected=="both_confirmed",result.Vad.Evidence.Link.EventId.HasValue);
    }

    [Fact]
    public async Task IndexUsesServerIntervalAndRejectsAnIncompleteSnapshot()
    {
        Event(elapsed:1000);
        var peer=Other(950);
        var index=new SshAttemptIndex(1,true,[Original,peer]);
        Assert.Equal("ambiguous",(await Indexed(index)).Vad.Evidence!.Link.State);
        Assert.Equal("ambiguous",(await Indexed(index,key:peer.Key)).Vad.Evidence!.Link.State);
        Assert.Equal("unknown",(await Indexed(new(2,false,[Original]))).Vad.Evidence!.Link.State);
    }

    [Fact]
    public async Task IndexSeparatesSourceEpochRoleEndpointAndUnverifiedTargets()
    {
        Event();
        var peer=Other();
        var vad=peer.Slot!.Pair.Vad;
        var target=inventory.Vad;
        var source=target.Source;
        var binding=target.Expected;
        SshClientRound Change(SshInventory config,SshLeg a,SshLeg? b=null)=>peer with { Inventory=config,
            Slot=peer.Slot with {Pair=peer.Slot.Pair with {Vad=a,Control=b??peer.Slot.Pair.Control}} };
        SshInventory With(SshInventoryTarget t)=>inventory with {Vad=t};
        foreach (var other in new[]{
            Change(With(target with {Source=source with {Id=8}}),vad),
            Change(With(target with {Source=source with {Endpoint=9},Expected=binding with {Endpoint=9}}),
                vad with { Binding=vad.Binding! with {Endpoint=9} }),
            Change(With(target with {Source=source with {Epoch=4}}) with {Plan=inventory.Plan with {Epoch=4}},
                vad with {Epoch=4}),
            Change(With(target with {Expected=binding with {Trust=8}}),vad),
            Change(inventory with {Plan=inventory.Plan with {UntilUtc=start}},vad),
            Change(inventory,vad with {Tag=null},peer.Slot.Pair.Control with {Tag=vad.Tag}),
            Change(inventory,vad with {Binding=vad.Binding! with {Host=5}}) })
        {
            var result=await Indexed(new(1,true,[other,Original]));
            Assert.Equal("both_confirmed",result.Vad.Evidence!.Link.State);
        }
    }

    [Fact]
    public async Task IndexRejectsConflictingIdentityAndOwnsImmutablePhaseCopies()
    {
        Event();
        var row=Original;
        var other=Other();
        var altered=row with { Slot=slot with {Pair=slot.Pair with {Vad=slot.Pair.Vad with {ClockErrorMs=3}}} };
        foreach (var bad in new[]{altered,row with {Observer="admin"},row with {Observer="reference"},
            other with {Slot=other.Slot! with {RecordId=slot.RecordId}},
            other with {Slot=other.Slot! with {Pair=other.Slot.Pair with {Vad=slot.Pair.Vad}}},
            other with {Slot=slot}})
            Assert.Throws<InvalidDataException>(()=>new SshAttemptIndex(1,true,[row,bad]));
        var frozen=new SshAttemptIndex(1,true,[row]);
        var valid=await Indexed(frozen);
        await Assert.ThrowsAsync<InvalidDataException>(()=>Indexed(new(2,true,[altered]),valid));
        slot.Pair.Vad.Phases[0]=new("bad",0);
        Assert.Equal(valid,await Indexed(frozen));
    }
}
