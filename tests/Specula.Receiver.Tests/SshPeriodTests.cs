using System.IO.Compression;
using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed partial class SshOperatorTests
{
    SshPeriod NextWindow=>new(Period.UntilUtc,start.AddSeconds(80),start.AddMinutes(3),Period.RevisionBase);

    [Fact]
    public void PeriodBoundaryReadsActualPairsAndAuthenticatesExpiredParts()
    {
        var clock=new LedgerClock(start);
        var node=slot.Key.Node;
        var root=Path.Combine(folder,"hub");
        SshSlot At(int seconds)
        {
            var other=Other(seconds*1000).Slot!;
            return other with {Key=slot.Key with {Round=Guid.NewGuid()},Pair=other.Pair with {
                Control=other.Pair.Control with {StartUtc=start.AddSeconds(seconds)}}};
        }
        var older=At(10);
        var later=At(40);
        byte[] Archive(params SshSlot[] values)
        {
            using var output=new MemoryStream();
            using (var gzip=new GZipStream(output,CompressionLevel.Fastest,true))
                foreach (var value in values)
                {
                    var at=value.Pair.Vad.StartUtc;
                    var result=PairedMeasurement.Create(value.Pair);
                    var row=Observation.Create(value.Key.Round,at,ObservationKind.Measurement,Channel.Server,
                        "2",new Settings().Profile,result.State,result.Code,evidence:new()
                        {
                            ["nodeId"]=node.ToString(),["collectionSessionId"]=value.Key.Session.ToString()
                        }) with {Id=value.RecordId,Pair=value.Pair,CompletedAt=at.AddSeconds(1)};
                    JsonSerializer.Serialize(gzip,row,Json.Options);
                    gzip.WriteByte(10);
                }
            return output.ToArray();
        }
        var old=Archive(older);
        var mixed=Archive(later,slot);
        var id=FieldArchive.Digest(mixed);
        var oldId=FieldArchive.Digest(old);
        StorageReceipt receipt=new(node,id,id);
        long floor;
        using (var ledger=Ledger(clock,true))
        using (var store=new Store(root,isCentre:true){ ReviewLedger=ledger })
        {
            store.Receive(new(node,Guid.NewGuid(),start,null,0,null,"observing"),start);
            ledger.Schedule(Plan,start);
            ledger.Schedule(Plan with {Key=older.Key},start.AddSeconds(10));
            ledger.PrepareNext(NextWindow);
            ledger.Schedule(Plan with {Key=later.Key},Period.UntilUtc);
            var first=store.ReviewSshArchive();
            clock.Now=Period.UntilUtc.AddSeconds(2);
            Assert.False(store.IsCurrent(first));
            Assert.Equal(receipt,store.Put(node,id,mixed,id,clock.Now));
            Assert.Equal(receipt,store.Put(node,id,mixed,id,clock.Now));
            clock.Now=Period.RetainUntilUtc.AddTicks(-1);
            Assert.NotNull(store.Put(node,oldId,old,oldId,clock.Now));
            var both=store.ReviewSshArchive();
            Assert.True(both.Index.Complete);
            Assert.Equal(3,both.Index.Keys.Count());
            foreach (var item in new[]{slot,older,later})
                Assert.Equal(item.RecordId,both.Index.Find(item.Key).Slot!.RecordId);
            floor=both.Index.Revision;
            clock.Now=Period.RetainUntilUtc;
            Assert.False(store.IsCurrent(both));
        }
        using var restarted=new SshReviewLedger(LedgerRoot,Guard,Period,clock,100000,minimumRevision:floor);
        using var hub=new Store(root,isCentre:true){ ReviewLedger=restarted };
        var active=restarted.Capture();
        Assert.Equal(receipt,Assert.Single(active.Expected));
        Assert.Equal(new StorageReceipt(node,oldId,oldId),Assert.Single(active.Historical.Values));
        SshAttemptIndex Read()=>hub.ReviewSshArchive().Index;
        var index=Read();
        Assert.True(index.Complete);
        Assert.Equal(later.Key,Assert.Single(index.Keys));
        Assert.Equal(later.RecordId,index.Find(later.Key).Slot!.RecordId);
        var path=Path.Combine(root,node.ToString("N"),id+".gz");
        var expired=Path.Combine(root,node.ToString("N"),oldId+".gz");
        var ack=File.ReadAllBytes(expired+".ack");
        File.WriteAllBytes(expired+".ack",File.ReadAllBytes(path+".ack"));
        Assert.Throws<InvalidDataException>(()=>Read());
        File.WriteAllBytes(expired+".ack",ack);
        File.WriteAllBytes(expired,mixed);
        Assert.Throws<InvalidDataException>(()=>Read());
        File.WriteAllBytes(expired,old);
        File.Delete(expired+".ack");
        Assert.False(Read().Complete);
        File.Delete(expired);
        Assert.True(Read().Complete);
        Assert.NotNull(hub.Put(node,oldId,old,oldId,clock.Now));
        Assert.True(Read().Complete);
        File.Delete(path);
        var missing=Read();
        Assert.False(missing.Complete);
        Assert.Equal(receipt,hub.Put(node,id,mixed,id,clock.Now));
        Assert.False(restarted.IsCurrent(missing.Revision));
        Assert.Equal(index.Digest,Read().Digest);
        var unknown=Archive(At(42));
        var otherId=FieldArchive.Digest(unknown);
        Assert.NotNull(hub.Put(node,otherId,unknown,otherId,clock.Now));
        Assert.Throws<InvalidDataException>(()=>Read());
        clock.Now=NextWindow.RetainUntilUtc;
        Assert.Throws<InvalidDataException>(()=>Read());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PeriodRejectsBackfilledOrPrematureEvidenceAfterRestore(bool backfilled)
    {
        var clock=new LedgerClock(start);
        var root=Path.Combine(folder,"hub");
        StorageReceipt receipt;
        using (var ledger=Ledger(clock,true))
        using (var store=new Store(root,isCentre:true){ ReviewLedger=ledger })
        {
            if (!backfilled) ledger.Schedule(Plan,start.AddSeconds(5));
            receipt=SavePart(store,Original);
            if (backfilled) ledger.Schedule(Plan,start);
            clock.Now=start.AddSeconds(10);
            Assert.Throws<InvalidDataException>(()=>store.ReviewSshArchive());
        }
        var path=Path.Combine(root,receipt.Node.ToString("N"),receipt.Part+".gz");
        File.Delete(path);
        File.Delete(path+".ack");
        using var reopened=Ledger(clock);
        using var receiver=new Store(root,isCentre:true){ ReviewLedger=reopened };
        Assert.Equal(receipt,SavePart(receiver,Original));
        Assert.Throws<InvalidDataException>(()=>receiver.ReviewSshArchive());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void PeriodChangeCompletesAfterCrashWithoutReactivatingCancelledRounds(int stage)
    {
        var clock=new LedgerClock(start);
        var later=Other() with { Slot=null };
        using (var ledger=Ledger(clock,true))
        {
            ledger.Schedule(Plan,start);
            ledger.Cancel(Plan.Key);
            var prior=ledger.Capture();
            Assert.Throws<OperationCanceledException>(()=>ledger.PrepareNext(NextWindow,new CancellationToken(true)));
            Assert.True(ledger.IsCurrent(prior.Revision));
            Assert.Throws<InvalidDataException>(()=>ledger.Schedule(later,NextWindow.FromUtc));
        }
        using (var ledger=new SshReviewLedger(LedgerRoot,Guard,Period,clock,100000)
            {Interrupt=at=>{ if (at==stage) throw new IOException(); }})
            Assert.Throws<IOException>(()=>ledger.PrepareNext(NextWindow));
        using var after=Ledger(clock);
        after.PrepareNext(NextWindow);
        after.Schedule(later,NextWindow.FromUtc);
        Assert.Throws<InvalidDataException>(()=>after.Schedule(Plan,start));
        clock.Now=NextWindow.FromUtc;
        var both=after.Capture();
        Assert.Equal(2,both.Plans.Count);
        Assert.Equal(Plan.Key,Assert.Single(both.Cancelled));
        after.Cancel(later.Key);
        clock.Now=Period.RetainUntilUtc;
        var active=after.Capture();
        Assert.Equal(later.Key,Assert.Single(active.Cancelled));
        Assert.Throws<InvalidDataException>(()=>after.Schedule(later,NextWindow.FromUtc));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PeriodInterruptedFrameRejectsExtraByteOrChangedPrefix(bool append)
    {
        var clock=new LedgerClock(start);
        using (var ledger=new SshReviewLedger(LedgerRoot,Guard,Period,clock,100000,true)
            {Interrupt=stage=>{ if (stage==2) throw new IOException(); }})
            Assert.Throws<IOException>(()=>ledger.PrepareNext(NextWindow));
        var frame=File.ReadAllBytes(JournalFile);
        if (append) File.WriteAllBytes(JournalFile,[..frame,0]);
        else
        {
            frame[0]^=1;
            File.WriteAllBytes(JournalFile,frame);
        }
        Assert.Throws<InvalidDataException>(()=>Ledger(clock));
    }

    [Fact]
    public void PeriodChainRejectsGapsChangesAndIndependentRevisionRollback()
    {
        var clock=new LedgerClock(start);
        using (var ledger=Ledger(clock,true))
        {
            foreach (var bad in new[]{NextWindow with {FromUtc=Period.UntilUtc.AddTicks(1)},
                NextWindow with {FromUtc=Period.UntilUtc.AddTicks(-1)},NextWindow with {RevisionBase=0},
                NextWindow with {RetainUntilUtc=Period.RetainUntilUtc}})
                Assert.Throws<InvalidDataException>(()=>ledger.PrepareNext(bad));
            ledger.Schedule(Plan,start);
        }
        var mark=Path.Combine(Guard,"review.head");
        var oldHead=File.ReadAllBytes(mark);
        var oldLog=File.ReadAllBytes(JournalFile);
        long floor;
        using (var ledger=Ledger(clock))
        {
            ledger.PrepareNext(NextWindow);
            Assert.Throws<InvalidDataException>(()=>ledger.PrepareNext(NextWindow with
                {RetainUntilUtc=NextWindow.RetainUntilUtc.AddDays(1)}));
            clock.Now=NextWindow.FromUtc;
            floor=ledger.Capture().Revision;
        }
        File.WriteAllBytes(mark,oldHead);
        File.WriteAllBytes(JournalFile,oldLog);
        Assert.Throws<InvalidDataException>(()=>new SshReviewLedger(LedgerRoot,Guard,Period,clock,100000,
            minimumRevision:floor));
    }
}
