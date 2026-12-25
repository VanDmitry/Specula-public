using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed partial class SshOperatorTests : IDisposable
{
    readonly string folder=Directory.CreateTempSubdirectory("C6-U07-").FullName;
    readonly SshInbox inbox;
    readonly SshInventory inventory;
    readonly SshSlot slot;
    readonly DateTimeOffset start=DateTimeOffset.UnixEpoch.AddDays(1);
    bool control=true;
    public SshOperatorTests()
    {
        SshInventoryTarget Target(int id)=>new(new(id,id==1?"vad":"control",3,id),
            new(id,id,id,id,12345,4,1,"system",null,false));
        inventory=new(new(3,1,2,start.AddMinutes(-1),start.AddMinutes(1)),Target(1),Target(2));
        inbox=new(folder,new(inventory.Vad.Source,new string('A',64)),
            new(inventory.Control.Source,new string('B',64)),s=>s.Role=="vad" || control);
        SshLeg Leg(SshInventoryTarget t)=>new(t.Source.Role,Guid.NewGuid(),3,"ssh_transport_v1",
            t.Expected with {PeerConfirmed=true},start,0,1,null,
            [new("tcp",1),new("ident",2),new("kexinit",3),new("host_verified",4),new("newkeys_both",5),
                new("service_accept",6)],"ssh_transport_verified",null,null,6,6,new string(t.Source.Id==1?'C':'D',64));
        slot=new(new(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid()),Guid.NewGuid(),
            new("ssh_pair_v1",Leg(inventory.Vad),Leg(inventory.Control)));
    }
    public void Dispose() { inbox.Dispose(); Directory.Delete(folder,true); }

    SshReport Window(SshInventoryTarget t)=>new(Guid.NewGuid(),null,new(t.Source.Id,t.Source.Role,3,Guid.NewGuid(),7,
        start.AddSeconds(-1),start.AddSeconds(1),true,0,0,0,0,false));
    Task<SshOperatorView> Review(SshSlot? sample,SshInventory? catalog=null,string observer="external",
        SshOperatorView? prior=null,int candidates=1,int age=1,int budget=1000)=>
        inbox.ReviewAsync(slot.Key,observer,catalog??inventory,sample,new(slot.Key,Method.Awg,3,1),
            new(slot.Key,Method.Xray,3,2),candidates,1,start.AddSeconds(age),TimeSpan.FromSeconds(10),50,100,
            budget,prior);

    [Fact]
    public async Task OnlyVerifiedRoleRoundAndDestinationMayContribute()
    {
        var pair=slot.Pair;
        await Assert.ThrowsAsync<InvalidDataException>(()=>Review(slot,observer:"admin"));
        await Assert.ThrowsAsync<InvalidDataException>(()=>Review(slot with {Key=slot.Key with {Session=Guid.NewGuid()}}));
        var reference=await Review(slot,observer:"reference");
        Assert.True(reference.AwgMatches);
        Assert.False(reference.XrayMatches);
        Assert.Equal("both_verified",reference.Comparison);
        var mismatch=await inbox.ReviewAsync(slot.Key,"external",inventory,slot,
            new(slot.Key,Method.Xray,3,1),new(slot.Key,Method.Xray,2,1),1,1,start,TimeSpan.FromSeconds(1),50,100,500);
        Assert.Null(mismatch.AwgMatches);
        Assert.Null(mismatch.XrayMatches);
        var a=pair.Vad.Binding!;
        foreach (var bad in new[]{a with {Target=5},a with {Host=6},a with {Endpoint=7},a with {Trust=8},
            a with {Conditions=9},a with {Port=12346},a with {Family=6},a with {Path="physical",Route=1}})
        {
            var review=await Review(slot with {Pair=pair with {Vad=pair.Vad with {Binding=bad}}});
            Assert.Equal("target_unverified",review.Comparison);
            Assert.Null(review.AwgMatches);
            Assert.Null(review.Vad.Evidence);
            Assert.Equal("verified",review.Control.Target);
        }
        var rotated=await Review(slot,inventory with {Control=inventory.Control with
            {Expected=inventory.Control.Expected with {Trust=99}}});
        Assert.Equal("target_unverified",rotated.Comparison);
        Assert.True(rotated.AwgMatches);
        Assert.Null(rotated.Control.Evidence);
        var baseline=await Review(slot);
        var other=rotated with {Key=slot.Key with {Round=Guid.NewGuid()},Record=null,
            Vad=rotated.Vad with {Attempt=null},Control=rotated.Control with {Attempt=null}};
        Assert.Throws<InvalidDataException>(()=>SshSeriesTotals.Count([baseline,other]));
        var wrong=await Review(slot,inventory with {Control=inventory.Vad});
        Assert.Equal("inventory_mismatch",wrong.Control.Target);
        Assert.Null(wrong.Control.Evidence);
        var stale=await Review(slot,inventory with {Plan=inventory.Plan with {UntilUtc=start}});
        Assert.Equal("stale",stale.Vad.Target);
        Assert.Null(stale.AwgMatches);
    }

    [Fact]
    public async Task PartialOverlapVetoesAbsenceAndLatePositiveHasItsOwnRevision()
    {
        var source=inventory.Vad.Source;
        var store=inbox.For(source);
        var report=Window(inventory.Vad);
        store.Accept(source,report);
        var original=await Review(slot);
        Assert.Equal("no_match",original.Vad.Evidence!.Link.State);
        Assert.Equal(7,original.Vad.Health.Version);
        Assert.Equal("absent",original.Control.Health.State);
        var bad=report.Coverage! with {Missing=1,ThroughUtc=start.AddMilliseconds(2)};
        store.Accept(source,new(Guid.NewGuid(),null,bad));
        var partial=await Review(slot,prior:original);
        Assert.Equal("partial",partial.Vad.Evidence!.Coverage);
        Assert.Equal("no_coverage",partial.Vad.Evidence.Link.State);
        var e=new SshServerEvent(Guid.NewGuid(),1,"vad",3,1,start,1,[new("accepted",1),new("ident",2),
            new("kexinit",3),new("newkeys_both",4),new("request_seen",5),new("reply_built",6),
            new("write_ok",7)],"write_ok",null,slot.Pair.Vad.Tag);
        store.Accept(source,new(e.EventId,e,null));
        var late=await Review(slot,prior:partial,age:12);
        Assert.Equal("stale",late.Vad.Health.State);
        Assert.Equal(new SshLink("both_confirmed",e.EventId,3),late.Vad.Evidence!.Link);
        Assert.Equal("partial",late.Vad.Evidence.Coverage);
        var duplicate=late with {Key=slot.Key with {Round=Guid.NewGuid()},Record=Guid.NewGuid(),
            Vad=late.Vad with {Attempt=Guid.NewGuid()},Control=late.Control with {Attempt=Guid.NewGuid()}};
        Assert.Throws<InvalidDataException>(()=>SshSeriesTotals.Count([late,duplicate]));
        Assert.Equal("ambiguous",(await Review(slot,candidates:2)).Vad.Evidence!.Link.State);
        Assert.Null(store.Accept(source,new(e.EventId,e with {ClockErrorMs=2},null)));
        var disputed=await Review(slot,prior:late);
        Assert.Equal("conflict",disputed.Vad.Evidence!.Link.State);
        Assert.Equal(4,disputed.Vad.Evidence.Link.Revision);
        control=false;
        var disabled=await Review(slot);
        Assert.Equal("disabled",disabled.Control.Health.State);
        Assert.Null(disabled.Control.Health.Missing);
        Assert.Null(disabled.Control.Evidence);
        var unavailable=await Review(slot,prior:disputed);
        Assert.True(unavailable.Control.LinkRevision>disputed.Control.LinkRevision);
        control=true;
        var restored=await Review(slot,prior:unavailable);
        Assert.True(restored.Control.LinkRevision>unavailable.Control.LinkRevision);
    }

    [Fact]
    public async Task SummaryRetainsPlansWithoutInventingAttemptsOrMixingNetworks()
    {
        var missing=await Review(null);
        Assert.Null(SshSeriesTotals.Count([missing]).Vad.ExactFraction);
        var result=await Review(slot,prior:missing);
        var other=missing with { Key=slot.Key with {Round=Guid.NewGuid()} };
        var summary=SshSeriesTotals.Count([result,other]);
        Assert.Equal((2,1,1,1,1,0),(summary.Scheduled,summary.Comparable,summary.Vad.Missing,
            summary.Vad.Attempts,summary.Control.Verified,summary.Control.Complete));
        Assert.Throws<InvalidDataException>(()=>SshSeriesTotals.Count([result,result]));
        Assert.Throws<InvalidDataException>(()=>SshSeriesTotals.Count([result,
            result with {Key=other.Key,Record=Guid.NewGuid()}]));
        Assert.Throws<InvalidDataException>(()=>SshSeriesTotals.Count([result,other with {Observer="reference"}]));
        Assert.Throws<InvalidDataException>(()=>SshSeriesTotals.Count([result,other with {Epoch=4}]));
    }

    [Fact]
    public async Task SlowRoleCannotBlockOrEraseItsNeighbor()
    {
        var source=inventory.Vad.Source;
        var store=inbox.For(source);
        var peer=inventory.Control.Source;
        inbox.For(peer).Accept(peer,Window(inventory.Control));
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release=new ManualResetEventSlim();
        store.Interrupt=stage=>
        {
            if (stage!=1) return;
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(8))) throw new IOException();
        };
        // Keep the deliberately stalled writer off the pool used by test continuations.
        var write=Task.Factory.StartNew(()=>store.Accept(source,Window(inventory.Vad)),
            CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var result=await Review(slot,budget:250);
            Assert.Equal("timeout",result.Vad.Health.State);
            Assert.Null(result.Vad.Evidence);
            Assert.Equal("ready",result.Control.Health.State);
            Assert.Equal("complete",result.Control.Evidence!.Coverage);
        }
        finally { release.Set(); await write; }
    }
}
