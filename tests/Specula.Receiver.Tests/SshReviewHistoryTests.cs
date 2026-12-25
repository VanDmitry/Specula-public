using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed partial class SshOperatorTests
{
    string Pages=>Path.Combine(folder,"pages");
    string Authority=>Path.Combine(folder,"versions");
    SshReviewHistory History(bool create=false,long floor=0)=>new(Pages,Authority,2000000,create,floor);
    Task<SshReviewVersion> Refresh(SshReviewHistory history,SshReviewLedger ledger,SshReviewBatch batch,
        bool complete,params SshClientRound[] rows)
    {
        var index=new SshAttemptIndex(batch.Revision,complete,rows);
        return history.RefreshAsync(batch,index,(key,old,_)=>Indexed(index,old,key),ledger.IsCurrent);
    }

    [Fact]
    public async Task HistoryLateCollisionAndCancellation()
    {
        var clock=new LedgerClock(start);
        var other=Other();
        using var ledger=Ledger(clock,true);
        ledger.Schedule(Plan,start);
        ledger.Schedule(other with {Slot=null},start);
        var batch=ledger.Capture();
        SshClientRound[] rows=[Original,other with {Slot=null}];
        using (var history=History(true))
        {
            var a=await Refresh(history,ledger,batch,true,rows);
            Assert.Equal(1,a.Version);
            Assert.Throws<InvalidDataException>(()=>a.Count(_=>true));
            Assert.Equal(0,a.Count(k=>k==slot.Key).Vad.Exact);
            Event();
            var b=await Refresh(history,ledger,batch,true,rows);
            Assert.Equal(2,b.Version);
            Assert.Equal(1,b.Count(k=>k==slot.Key).Vad.Exact);
            Assert.Equal(2,(await Refresh(history,ledger,batch,true,rows)).Version);
            Assert.Equal(2,history.Current(ledger.IsCurrent)!.Version);
            Assert.Equal(0,history.History(1)!.Count(k=>k==slot.Key).Vad.Exact);
        }
        using var reopened=History(floor:2);
        Assert.Null(reopened.Current(ledger.IsCurrent));
        Assert.Equal(2,reopened.History()!.Version);
        var late=await Refresh(reopened,ledger,ledger.Capture(),true,Original,other,Original);
        Assert.Equal(3,late.Version);
        Assert.Equal(2,late.Rows.Count);
        Assert.All(late.Rows,x=>Assert.Equal("ambiguous",x.Vad.Evidence!.Link.State));
        ledger.Cancel(other.Key);
        Assert.Null(reopened.Current(ledger.IsCurrent));
        var stopped=await Refresh(reopened,ledger,ledger.Capture(),true,Original,other);
        Assert.Equal(other.Key,Assert.Single(stopped.Cancelled));
        Assert.Equal(1,stopped.Count(_=>true).Scheduled);
        Assert.Equal(0,stopped.Count(_=>true).Vad.Exact);
    }

    [Fact]
    public async Task HistoryLossAndReturn()
    {
        Event();
        using var ledger=Ledger(new LedgerClock(start),true);
        ledger.Schedule(Plan,start);
        using (var history=History(true))
        {
            var ok=await Refresh(history,ledger,ledger.Capture(),true,Original);
            Assert.Equal(1,ok.Count(_=>true).Vad.Exact);
            var missing=await Refresh(history,ledger,ledger.Capture(),false,Plan);
            Assert.False(missing.Complete);
            Assert.Equal(0,missing.Count(_=>true).Vad.Attempts);
            Assert.Null(Assert.Single(missing.Rows).Vad.Evidence);
        }
        using var restored=History();
        var changed=Original with {Slot=slot with {RecordId=Guid.NewGuid()}};
        await Assert.ThrowsAsync<InvalidDataException>(()=>Refresh(restored,ledger,ledger.Capture(),true,changed));
        await Assert.ThrowsAsync<InvalidDataException>(()=>Refresh(restored,ledger,ledger.Capture(),true,Plan));
        Assert.Null(restored.Current(ledger.IsCurrent));
        var good=await Refresh(restored,ledger,ledger.Capture(),true,Original);
        Assert.Equal(3,good.Version);
        Assert.Equal(1,good.Count(_=>true).Vad.Exact);
        Assert.True(good.Rows.Single().Vad.LinkRevision>restored.History(1)!.Rows.Single().Vad.LinkRevision);
    }

    [Fact]
    public async Task HistoryExpiryAndGeneration()
    {
        var clock=new LedgerClock(start);
        using var ledger=new SshReviewLedger(LedgerRoot,Guard,Period,clock,8192,true,maxGenerations:3);
        using var history=History(true);
        ledger.Schedule(Plan,start);
        ledger.PrepareNext(NextWindow);
        Event();
        await Refresh(history,ledger,ledger.Capture(),true,Original);
        for (int i=0;i<60 && !File.Exists(Path.Combine(LedgerRoot,"review.0001.bin"));i++) ledger.Capture();
        Assert.True(File.Exists(Path.Combine(LedgerRoot,"review.0001.bin")));
        Assert.Null(history.Current(ledger.IsCurrent));
        var b=await Refresh(history,ledger,ledger.Capture(),true,Original);
        Assert.Equal(1,b.Count(_=>true).Vad.Exact);
        clock.Now=Period.RetainUntilUtc;
        Assert.Null(history.Current(ledger.IsCurrent));
        var expired=await Refresh(history,ledger,ledger.Capture(),true);
        Assert.Empty(expired.Rows);
        Assert.Equal(1,history.History(1)!.Count(_=>true).Vad.Exact);
    }

    [Fact]
    public async Task HistoryRejectsStalePublication()
    {
        using var ledger=Ledger(new LedgerClock(start),true);
        using var history=History(true);
        ledger.Schedule(Plan,start);
        var batch=ledger.Capture();
        var report=Event();
        await Refresh(history,ledger,batch,true,Original);
        var index=new SshAttemptIndex(batch.Revision,true,[Original]);
        await Assert.ThrowsAsync<InvalidDataException>(()=>history.RefreshAsync(batch,index,async (key,old,_)=>
        {
            var view=await Indexed(index,old,key);
            Assert.Null(history.Current(ledger.IsCurrent));
            history.Invalidate();
            return view;
        },ledger.IsCurrent));
        Assert.Null(history.Current(ledger.IsCurrent));
        Assert.Equal(1,history.History()!.Version);
        await Assert.ThrowsAsync<InvalidDataException>(()=>Refresh(history,ledger,batch,false,Original));
        var store=inbox.For(inventory.Vad.Source);
        Assert.Null(store.Accept(inventory.Vad.Source,report with { Event=report.Event! with {ClockErrorMs=2} }));
        var conflict=await Refresh(history,ledger,batch,true,Original);
        Assert.Equal("conflict",Assert.Single(conflict.Rows).Vad.Evidence!.Link.State);
        Assert.Equal(0,conflict.Count(_=>true).Vad.Exact);
        var partial=await Refresh(history,ledger,ledger.Capture(),false,Original);
        Assert.False(partial.Complete);
        Assert.Equal(0,partial.Count(_=>true).Vad.Exact);
        await Assert.ThrowsAsync<InvalidDataException>(()=>Refresh(history,ledger,batch,true,Original));
        Assert.Null(history.Current(ledger.IsCurrent));
    }

    [Fact]
    public async Task HistorySourceEpochs()
    {
        var clock=new LedgerClock(start);
        using var ledger=Ledger(clock,true);
        using var history=History(true);
        var next=inventory with
        {
            Plan=inventory.Plan with {Epoch=4,FromUtc=start.AddSeconds(20)},
            Vad=inventory.Vad with {Source=inventory.Vad.Source with {Epoch=4}},
            Control=inventory.Control with {Source=inventory.Control.Source with {Epoch=4}}
        };
        var later=Plan with {Key=slot.Key with { Round=Guid.NewGuid() },Inventory=next};
        using var second=new SshInbox(Path.Combine(folder,"next"),
            new(next.Vad.Source,FieldArchive.Digest([1])),new(next.Control.Source,FieldArchive.Digest([2])),_=>true);
        ledger.Schedule(Plan,start);
        ledger.Schedule(later,next.Plan.FromUtc);
        Event();
        await Refresh(history,ledger,ledger.Capture(),true,Original);
        clock.Now=next.Plan.FromUtc;
        Assert.Null(history.Current(ledger.IsCurrent));
        var batch=ledger.Capture();
        await Assert.ThrowsAsync<InvalidDataException>(()=>Refresh(history,ledger,batch,true,Original,later));
        var index=new SshAttemptIndex(batch.Revision,true,[Original,later]);
        var result=await history.RefreshAsync(batch,index,(key,old,ct)=>
            (key==later.Key?second:inbox).ReviewAsync(index,key,null,null,clock.Now,TimeSpan.FromMinutes(1),
                50,100,1000,old,ct),ledger.IsCurrent);
        Assert.Throws<InvalidDataException>(()=>result.Count(_=>true));
        Assert.Equal(1,result.Count(k=>k==slot.Key).Vad.Exact);
        Assert.Equal(1,result.Count(k=>k==later.Key).Vad.Missing);
        Assert.Equal(0,result.Count(k=>k==later.Key).Vad.Exact);
    }

    [Fact]
    public async Task HistoryCrashAndFloor()
    {
        using var ledger=Ledger(new LedgerClock(start),true);
        ledger.Schedule(Plan,start);
        var batch=ledger.Capture();
        using (var history=History(true))
        {
            await Refresh(history,ledger,batch,true,Original);
            var index=new SshAttemptIndex(batch.Revision,true,[Original]);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>history.RefreshAsync(batch,index,
                (key,old,_)=>Indexed(index,old,key),ledger.IsCurrent,new CancellationToken(true)));
            Assert.Null(history.Current(ledger.IsCurrent));
        }
        Event();
        using (var crash=new SshReviewHistory(Pages,Authority,2000000){BeforeCommit=()=>throw new IOException()})
        {
            await Assert.ThrowsAsync<IOException>(()=>Refresh(crash,ledger,batch,true,Original));
            Assert.Null(crash.Current(ledger.IsCurrent));
        }
        Assert.Throws<InvalidDataException>(()=>History(floor:2));
        using (var again=History())
        {
            Assert.Equal(1,again.History()!.Version);
            Assert.Equal(2,(await Refresh(again,ledger,batch,true,Original)).Version);
            Assert.Null(again.Current(_=>false));
            Assert.Null(again.Current(ledger.IsCurrent));
        }
        using (var small=new SshReviewHistory(Pages,Authority,1))
        {
            await Assert.ThrowsAsync<SshCapacityException>(()=>Refresh(small,ledger,ledger.Capture(),true,Original));
            Assert.Null(small.Current(ledger.IsCurrent));
        }
        File.WriteAllBytes(Directory.GetFiles(Pages,"*.view").First(),[0]);
        Assert.Throws<InvalidDataException>(()=>History());
    }
}
