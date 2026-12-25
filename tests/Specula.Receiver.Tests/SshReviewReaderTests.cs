using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed partial class SshOperatorTests
{
    [Fact]
    public async Task HistoryRejectsLateEventDuringCommitAndCancelledRefresh()
    {
        var clock=new LedgerClock(start);
        using var ledger=Ledger(clock,true);
        using var store=new Store(Path.Combine(folder,"hub"),isCentre:true){ ReviewLedger=ledger };
        ledger.Schedule(Plan,start);
        SavePart(store,Original);
        bool inject=true;
        using var history=new SshReviewHistory(Pages,Authority,2000000,true)
        {
            BeforeCommit=()=>{ if (inject) { inject=false; Event(); } }
        };
        var reader=new SshReviewReader(store,history,clock,()=>true,_=>new(inbox,null,null),
            TimeSpan.FromSeconds(10),50,100,1000);
        await Assert.ThrowsAsync<InvalidDataException>(()=>reader.RefreshAsync());
        Assert.Null(history.History());
        Assert.Null(await reader.CurrentAsync());
        var current=await reader.RefreshAsync();
        Assert.Equal(1,current.Version);
        Assert.Equal(1,current.Count(_=>true).Vad.Exact);
        using var cancel=new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>reader.RefreshAsync(cancel.Token));
        Assert.Null(await reader.CurrentAsync());
        Assert.Equal(current.Version,(await reader.RefreshAsync()).Version);
    }

    [Fact]
    public async Task HistoryFromArchiveLosesAndRestoresOnlyVerifiedEvidence()
    {
        var clock=new LedgerClock(start);
        var root=Path.Combine(folder,"hub");
        using var ledger=Ledger(clock,true);
        using var store=new Store(root,isCentre:true){ ReviewLedger=ledger };
        ledger.Schedule(Plan,start);
        var receipt=SavePart(store,Original);
        var path=Path.Combine(root,receipt.Node.ToString("N"),receipt.Part+".gz");
        bool allowed=true;
        var binding=new SshReviewAssignment(inbox,new(slot.Key,Method.Awg,3,1),null);
        SshReviewReader Reader(SshReviewHistory h)=>new(store,h,clock,()=>allowed,_=>binding,
            TimeSpan.FromSeconds(10),50,100,1000);
        long floor;
        using (var history=History(true))
        {
            var reader=Reader(history);
            Assert.Null(await reader.CurrentAsync());
            var initial=await reader.RefreshAsync();
            Assert.Equal(0,initial.Count(_=>true).Vad.Exact);
            Assert.True(Assert.Single(initial.Rows).AwgMatches);
            Event();
            Assert.Null(await reader.CurrentAsync());
            var exact=await reader.RefreshAsync();
            Assert.Equal(1,exact.Count(_=>true).Vad.Exact);
            Assert.Equal(initial.Revision,exact.Revision);
            Assert.True(exact.Version>initial.Version);
            Assert.Equal(exact.Version,(await reader.RefreshAsync()).Version);
            Assert.Equal(exact.Version,(await reader.CurrentAsync())!.Version);
            File.Delete(path);
            File.Delete(path+".ack");
            Assert.Null(await reader.CurrentAsync());
            var missing=await reader.RefreshAsync();
            Assert.False(missing.Complete);
            Assert.Equal(0,missing.Count(_=>true).Vad.Attempts);
            Assert.Equal(1,history.History(exact.Version)!.Count(_=>true).Vad.Exact);
            Assert.Equal(receipt,SavePart(store,Original));
            Assert.Null(await reader.CurrentAsync());
            var restored=await reader.RefreshAsync();
            Assert.Equal(1,restored.Count(_=>true).Vad.Exact);
            floor=restored.Version;
        }
        using var after=History(floor:floor);
        var next=Reader(after);
        Assert.Null(await next.CurrentAsync());
        Assert.Equal(floor,after.History()!.Version);
        Assert.Equal(1,(await next.RefreshAsync()).Count(_=>true).Vad.Exact);
        binding=binding with {Awg=new(slot.Key,Method.Awg,3,2)};
        Assert.Null(await next.CurrentAsync());
        Assert.False(Assert.Single((await next.RefreshAsync()).Rows).AwgMatches);
        control=false;
        Assert.Null(await next.CurrentAsync());
        Assert.Equal("disabled",Assert.Single((await next.RefreshAsync()).Rows).Control.Health.State);
        allowed=false;
        Assert.Null(await next.CurrentAsync());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>next.RefreshAsync());
        allowed=true;
        Assert.Null(await next.CurrentAsync());
        await next.RefreshAsync();
        ledger.Cancel(Plan.Key);
        Assert.Null(await next.CurrentAsync());
        Assert.Equal(0,(await next.RefreshAsync()).Count(_=>true).Scheduled);
    }

    [Fact]
    public async Task HistoryRejectsChangedSourceAndDamagedArchiveBeforeDisplay()
    {
        var clock=new LedgerClock(start);
        var root=Path.Combine(folder,"hub");
        using var ledger=Ledger(clock,true);
        using var store=new Store(root,isCentre:true){ ReviewLedger=ledger };
        ledger.Schedule(Plan,start);
        var receipt=SavePart(store,Original);
        var path=Path.Combine(root,receipt.Node.ToString("N"),receipt.Part+".gz");
        var data=File.ReadAllBytes(path);
        var source=inventory.Vad.Source;
        var report=Event();
        inbox.For(source).Accept(source,Window(inventory.Vad));
        clock.Now=start.AddSeconds(1);
        using var history=History(true);
        var reader=new SshReviewReader(store,history,clock,()=>true,_=>new(inbox,null,null),
            TimeSpan.FromSeconds(10),50,100,1000);
        Assert.Equal("ready",Assert.Single((await reader.RefreshAsync()).Rows).Vad.Health.State);
        clock.Now=start.AddSeconds(11);
        Assert.Null(await reader.CurrentAsync());
        Assert.Equal("stale",Assert.Single((await reader.RefreshAsync()).Rows).Vad.Health.State);
        var eventFile=Assert.Single(Directory.GetFiles(folder,report.Id.ToString("N")+".report",SearchOption.AllDirectories));
        var original=File.ReadAllBytes(eventFile);
        File.Delete(eventFile);
        await Assert.ThrowsAsync<InvalidDataException>(()=>reader.CurrentAsync());
        File.WriteAllBytes(eventFile,original);
        Assert.Null(await reader.CurrentAsync());
        Assert.Equal(1,(await reader.RefreshAsync()).Count(_=>true).Vad.Exact);
        File.WriteAllBytes(path,[1]);
        await Assert.ThrowsAsync<InvalidDataException>(()=>reader.RefreshAsync());
        File.WriteAllBytes(path,data);
        Assert.Null(await reader.CurrentAsync());
        Assert.Equal(1,(await reader.RefreshAsync()).Count(_=>true).Vad.Exact);
        var conflict=report with { Event=report.Event! with {ClockErrorMs=2} };
        Assert.Null(inbox.For(source).Accept(source,conflict));
        Assert.Null(await reader.CurrentAsync());
        Assert.Equal("conflict",Assert.Single((await reader.RefreshAsync()).Rows).Vad.Evidence!.Link.State);
    }
}
