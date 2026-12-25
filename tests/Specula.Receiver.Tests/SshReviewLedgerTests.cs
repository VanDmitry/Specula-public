using System.Security.Cryptography;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed partial class DeliveryTests
{
    [Fact]
    public async Task ReviewLedgerKeepsMissingPartExpectedAcrossRestartAndLostAck()
    {
        var clock=new Clock(start);
        var period=new SshPeriod(start,start.AddHours(1),start.AddDays(1));
        var root=Path.Combine(folder,"ledger");
        var guard=Path.Combine(folder,"witness");
        var queue=await Queue();
        var part=queue.Read(Assert.Single(queue.Parts()));
        var receipt=new StorageReceipt(node,part.Part,part.Sha256);
        using (var ledger=new SshReviewLedger(root,guard,period,clock,100000,true)
            { Interrupt=stage=>{ if (stage==1) throw new IOException(); } })
        using (var store=new Store(Hub,isCentre:true){ ReviewLedger=ledger })
        {
            store.Receive(new(node,Guid.NewGuid(),start,null,0,null,"observing"),start);
            Assert.Throws<IOException>(()=>store.Put(node,part.Part,part.Body,part.Sha256,start));
            Assert.Empty(store.List(node));
            Assert.Single(queue.Parts());
        }
        long revision;
        using (var ledger=new SshReviewLedger(root,guard,period,clock,100000))
        using (var store=new Store(Hub,isCentre:true){ ReviewLedger=ledger })
        {
            Assert.Equal(receipt,store.Put(node,part.Part,part.Body,part.Sha256,start));
            var first=ledger.Capture();
            revision=first.Revision;
            Assert.Equal(receipt,Assert.Single(first.Expected));
            var path=Path.Combine(Hub,node.ToString("N"),part.Part+".gz");
            File.Delete(path);
            File.Delete(path+".ack");
            Assert.Empty(store.List(node));
        }
        using (var ledger=new SshReviewLedger(root,guard,period,clock,100000))
        using (var store=new Store(Hub,isCentre:true){ ReviewLedger=ledger })
        {
            var missing=ledger.Capture();
            Assert.True(missing.Revision>revision);
            Assert.Equal(receipt,Assert.Single(missing.Expected));
            Assert.Null(store.Get(node,part.Part));
            var restored=store.Put(node,part.Part,part.Body,part.Sha256,start);
            Assert.Equal(receipt,restored);
            Assert.False(ledger.IsCurrent(missing.Revision));
            queue.Acknowledge(part,restored!);
            var next=ledger.Capture();
            Assert.True(next.Revision>missing.Revision);
            Assert.False(ledger.IsCurrent(missing.Revision));
            Assert.Equal(receipt,Assert.Single(next.Expected));
            Assert.Equal(part.Body,store.Get(node,part.Part));
            Assert.Equal(receipt,store.Put(node,part.Part,part.Body,part.Sha256,start));
            Assert.True(ledger.IsCurrent(next.Revision));
            Assert.Throws<InvalidDataException>(()=>ledger.Confirm(receipt with { Sha256=FieldArchive.Digest([1]) }));
            Assert.True(ledger.IsCurrent(next.Revision));
            Assert.Empty(queue.Parts());
        }
    }
}

public sealed partial class SshOperatorTests
{
    sealed class LedgerClock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now=now;
        public override DateTimeOffset GetUtcNow()=>Now;
    }
    string LedgerRoot=>Path.Combine(folder,"plans");
    string Guard=>Path.Combine(folder,"authority");
    string JournalFile=>Path.Combine(LedgerRoot,"review.bin");
    SshPeriod Period=>new(start,start.AddSeconds(40),start.AddMinutes(2),100);
    SshClientRound Plan=>Original with { Slot=null };
    [Fact]
    public async Task ReviewLedgerAndFieldArchiveRetainCancellationAndRecoverOriginalPart()
    {
        var clock=new LedgerClock(start);
        var root=Path.Combine(folder,"hub");
        var peer=Other();
        var cancelled=Other() with { Slot=null };
        StorageReceipt receipt;
        long minimum;
        using (var ledger=Ledger(clock,true))
        using (var store=new Store(root,isCentre:true){ ReviewLedger=ledger })
        {
            ledger.Schedule(Plan,start);
            ledger.Schedule(peer with { Slot=null },start);
            ledger.Schedule(cancelled,start);
            ledger.Cancel(cancelled.Key);
            SavePart(store,Original);
            var before=store.ReviewSshArchive();
            Assert.True(store.IsCurrent(before));
            Assert.True(before.Index.Complete);
            Assert.Equal(cancelled.Key,Assert.Single(before.Cancelled));
            Assert.Null(before.Index.Find(cancelled.Key).Slot);
            Event();
            var exact=await Indexed(before.Index);
            Assert.Equal("both_confirmed",exact.Vad.Evidence!.Link.State);
            receipt=SavePart(store,peer);
            Assert.False(store.IsCurrent(before));
            var after=store.ReviewSshArchive();
            Assert.Equal("ambiguous",(await Indexed(after.Index,exact)).Vad.Evidence!.Link.State);
            minimum=after.Index.Revision;
        }
        var path=Path.Combine(root,receipt.Node.ToString("N"),receipt.Part+".gz");
        File.Delete(path);
        File.Delete(path+".ack");
        using var reopened=new SshReviewLedger(LedgerRoot,Guard,Period,clock,100000,minimumRevision:minimum);
        using var receiver=new Store(root,isCentre:true){ ReviewLedger=reopened };
        var incomplete=receiver.ReviewSshArchive();
        using (var other=new Store(Path.Combine(folder,"other"),isCentre:true){ ReviewLedger=reopened })
            Assert.False(other.IsCurrent(incomplete));
        Assert.False(incomplete.Index.Complete);
        Assert.Equal("unknown",(await Indexed(incomplete.Index)).Vad.Evidence!.Link.State);
        var changed=peer with { Slot=peer.Slot! with { RecordId=Guid.NewGuid() } };
        Assert.Throws<InvalidDataException>(()=>SavePart(receiver,changed));
        Assert.False(File.Exists(path));
        Assert.Equal(receipt,SavePart(receiver,peer));
        Assert.False(receiver.IsCurrent(incomplete));
        var final=receiver.ReviewSshArchive();
        Assert.True(final.Index.Complete);
        Assert.True(final.Index.Revision>minimum);
        Assert.Equal(cancelled.Key,Assert.Single(final.Cancelled));
        Assert.Equal("ambiguous",(await Indexed(final.Index)).Vad.Evidence!.Link.State);
    }

    SshReviewLedger Ledger(TimeProvider clock,bool create=false,long capacity=100000)=>
        new(LedgerRoot,Guard,Period,clock,capacity,create);
    static StorageReceipt Part(Guid id)=>new(id,FieldArchive.Digest(RandomNumberGenerator.GetBytes(32)),
        FieldArchive.Digest(RandomNumberGenerator.GetBytes(32)));

    [Fact]
    public void ReviewLedgerPreservesAssignmentsThroughRotationCancellationAndRetentionBoundary()
    {
        var clock=new LedgerClock(start);
        var late=Other() with { Slot=null };
        var rotated=inventory with
        {
            Plan=inventory.Plan with {Epoch=4,FromUtc=start.AddSeconds(20)},
            Vad=inventory.Vad with {Source=inventory.Vad.Source with {Epoch=4}},
            Control=inventory.Control with {Source=inventory.Control.Source with {Epoch=4}}
        };
        var later=Plan with {Key=slot.Key with { Round=Guid.NewGuid() },Inventory=rotated};
        var receipt=Part(slot.Key.Node);
        using (var ledger=Ledger(clock,true))
        {
            Assert.Throws<IOException>(()=>Ledger(clock));
            Assert.Throws<InvalidDataException>(()=>ledger.SeparateArchive(folder));
            Assert.Throws<InvalidDataException>(()=>ledger.SeparateArchive(Path.Combine(Guard,"archive")));
            Assert.Throws<InvalidDataException>(()=>ledger.Schedule(Original,start));
            Assert.Throws<InvalidDataException>(()=>ledger.Schedule(Plan with {Observer="admin"},start));
            Assert.Throws<InvalidDataException>(()=>ledger.Schedule(Plan,start.AddTicks(-1)));
            Assert.Throws<InvalidDataException>(()=>ledger.Schedule(later,Period.UntilUtc));
            ledger.Schedule(Plan,start);
            ledger.Schedule(Plan,start);
            var wrongTrust=inventory with { Vad=inventory.Vad with {Expected=inventory.Vad.Expected with {Trust=8}} };
            Assert.Throws<InvalidDataException>(()=>ledger.Schedule(late with {Inventory=wrongTrust},start));
            ledger.Schedule(late,start);
            ledger.Schedule(later,start.AddSeconds(20));
            Assert.Throws<InvalidDataException>(()=>ledger.Schedule(Plan with {Inventory=rotated},start));
            ledger.Cancel(late.Key);
            ledger.Cancel(late.Key);
            Assert.Throws<InvalidDataException>(()=>ledger.Schedule(late,start));
            var early=ledger.Capture();
            Assert.Equal(2,early.Plans.Count);
            Assert.Equal(late.Key,Assert.Single(early.Cancelled));
            Assert.True(early.Revision>Period.RevisionBase);
            var ct=new CancellationToken(true);
            Assert.Throws<OperationCanceledException>(()=>ledger.Confirm(receipt,ct));
            Assert.Throws<OperationCanceledException>(()=>ledger.Capture(ct));
            Assert.True(ledger.IsCurrent(early.Revision));
            clock.Now=start.AddSeconds(20);
            Assert.False(ledger.IsCurrent(early.Revision));
            clock.Now=Period.UntilUtc;
            Assert.Throws<InvalidDataException>(()=>ledger.Schedule(Other() with {Slot=null},clock.Now));
            ledger.Confirm(receipt);
            Assert.False(ledger.IsCurrent(early.Revision));
        }
        clock.Now=Period.RetainUntilUtc.AddTicks(-1);
        Assert.Throws<InvalidDataException>(()=>new SshReviewLedger(LedgerRoot,Guard,
            Period with {RetainUntilUtc=Period.RetainUntilUtc.AddDays(1)},clock,100000));
        using var after=Ledger(clock);
        var snapshot=after.Capture();
        Assert.Equal(3,snapshot.Plans.Count);
        Assert.All(snapshot.Plans,r=>Assert.Null(r.Slot));
        Assert.Contains(Plan,snapshot.Plans);
        Assert.Contains(later,snapshot.Plans);
        Assert.Equal(receipt,Assert.Single(snapshot.Expected));
        Assert.Equal(late.Key,Assert.Single(snapshot.Cancelled));
        clock.Now=Period.RetainUntilUtc;
        Assert.Throws<InvalidDataException>(()=>after.Capture());
        Assert.Throws<InvalidDataException>(()=>after.Confirm(Part(slot.Key.Node)));
        clock.Now=start;
        Assert.Throws<InvalidDataException>(()=>after.Capture());
    }

    [Theory]
    [InlineData(1,false)]
    [InlineData(2,true)]
    [InlineData(2,false)]
    public void ReviewLedgerCompletesOnlyWitnessedInterruptedWrite(int stage,bool shorten)
    {
        var clock=new LedgerClock(start);
        using (var ledger=new SshReviewLedger(LedgerRoot,Guard,Period,clock,100000,true)
            { Interrupt=at=>{ if (at==stage) throw new IOException(); } })
        {
            Assert.Throws<IOException>(()=>ledger.Schedule(Plan,start));
            Assert.Throws<InvalidDataException>(()=>ledger.Capture());
        }
        if (shorten)
        {
            using var log=File.OpenWrite(JournalFile);
            log.SetLength(log.Length/2);
        }
        using var reopened=Ledger(clock);
        reopened.Schedule(Plan,start);
        Assert.Equal(Plan,Assert.Single(reopened.Capture().Plans));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReviewLedgerRejectsAlteredPendingFrame(bool append)
    {
        var clock=new LedgerClock(start);
        using (var ledger=new SshReviewLedger(LedgerRoot,Guard,Period,clock,100000,true)
            { Interrupt=at=>{ if (at==2) throw new IOException(); } })
            Assert.Throws<IOException>(()=>ledger.Schedule(Plan,start));
        var frame=File.ReadAllBytes(JournalFile);
        if (append) Array.Resize(ref frame,frame.Length+1);
        else frame[^1]^=1;
        File.WriteAllBytes(JournalFile,frame);
        Assert.Throws<InvalidDataException>(()=>Ledger(clock));
    }

    [Theory]
    [InlineData("log")]
    [InlineData("guard")]
    [InlineData("damage")]
    [InlineData("erase")]
    public void ReviewLedgerRefusesRollbackOrReseeding(string side)
    {
        var clock=new LedgerClock(start);
        var witness=Path.Combine(Guard,"review.head");
        byte[] old,earlier;
        using (var ledger=Ledger(clock,true))
        {
            ledger.Schedule(Plan,start);
            earlier=File.ReadAllBytes(witness);
        }
        old=File.ReadAllBytes(JournalFile);
        using (var ledger=Ledger(clock)) ledger.Confirm(Part(slot.Key.Node));
        switch (side)
        {
            case "log": File.WriteAllBytes(JournalFile,old); break;
            case "guard": File.WriteAllBytes(witness,earlier); break;
            case "damage":
                var damaged=File.ReadAllBytes(JournalFile);
                damaged[damaged.Length-5]^=1;
                File.WriteAllBytes(JournalFile,damaged);
                break;
            case "erase": File.Delete(witness); break;
        }
        Assert.ThrowsAny<InvalidDataException>(()=>Ledger(clock));
        Assert.ThrowsAny<InvalidDataException>(()=>Ledger(clock,true));
    }

    [Fact]
    public async Task ReviewLedgerFeedsTheIndexAcrossLateDeliveryLossAndRecovery()
    {
        var clock=new LedgerClock(start);
        var other=Other();
        var first=Part(slot.Key.Node);
        var second=Part(other.Key.Node);
        var available=new Dictionary<StorageReceipt,SshSlot>{{first,slot}};
        SshAttemptIndex Read(SshReviewBatch snapshot)
        {
            var trusted=snapshot.Plans.ToDictionary(p=>p.Key);
            var rows=snapshot.Plans.ToList();
            bool complete=true;
            foreach (var receipt in snapshot.Expected)
            {
                if (!available.TryGetValue(receipt,out var sample)) { complete=false; continue; }
                Assert.Equal(receipt.Node,sample.Key.Node);
                rows.Add(trusted[sample.Key] with {Slot=sample});
            }
            return new(snapshot.Revision,complete,rows);
        }
        Event();
        SshOperatorView exact;
        using (var ledger=Ledger(clock,true))
        {
            ledger.Schedule(Plan,start);
            ledger.Schedule(other with {Slot=null},start);
            ledger.Confirm(first);
            exact=await Indexed(Read(ledger.Capture()));
            Assert.Equal("both_confirmed",exact.Vad.Evidence!.Link.State);
            clock.Now=Period.UntilUtc;
            ledger.Confirm(second);
        }
        using var reopened=Ledger(clock);
        var gap=await Indexed(Read(reopened.Capture()),exact);
        Assert.Equal("unknown",gap.Vad.Evidence!.Link.State);
        available[second]=other.Slot!;
        var late=await Indexed(Read(reopened.Capture()),gap);
        Assert.Equal("ambiguous",late.Vad.Evidence!.Link.State);
        available.Remove(second);
        var lost=await Indexed(Read(reopened.Capture()),late);
        Assert.Equal("unknown",lost.Vad.Evidence!.Link.State);
        available[second]=other.Slot!;
        var recovered=await Indexed(Read(reopened.Capture()),lost);
        Assert.Equal("ambiguous",recovered.Vad.Evidence!.Link.State);
        Assert.True(recovered.IndexRevision>lost.IndexRevision);
    }

    [Fact]
    public void ReviewLedgerIndependentPublishedRevisionRejectsJointRollback()
    {
        var clock=new LedgerClock(start);
        var witness=Path.Combine(Guard,"review.head");
        using (var ledger=Ledger(clock,true)) ledger.Schedule(Plan,start);
        var mark=File.ReadAllBytes(witness);
        var journal=File.ReadAllBytes(JournalFile);
        long published;
        using (var reopened=Ledger(clock))
        {
            reopened.Confirm(Part(slot.Key.Node));
            published=reopened.Capture().Revision;
        }
        using (var current=new SshReviewLedger(LedgerRoot,Guard,Period,clock,100000,minimumRevision:published))
            Assert.True(current.IsCurrent(published));
        File.WriteAllBytes(JournalFile,journal);
        File.WriteAllBytes(witness,mark);
        Assert.Throws<InvalidDataException>(()=>new SshReviewLedger(LedgerRoot,Guard,Period,clock,100000,
            minimumRevision:published));
    }

    [Fact]
    public void ReviewLedgerCapacityNeverEvictsAnOlderPlan()
    {
        var clock=new LedgerClock(start);
        int accepted=0;
        using (var ledger=Ledger(clock,true,8192))
        {
            ledger.Schedule(Plan,start);
            Assert.Throws<IOException>(()=>
            {
                for (int i=0;i<100;i++)
                {
                    ledger.Confirm(Part(slot.Key.Node));
                    accepted++;
                }
            });
        }
        Assert.InRange(accepted,1,99);
        using var larger=Ledger(clock);
        var batch=larger.Capture();
        Assert.Equal(Plan,Assert.Single(batch.Plans));
        Assert.Equal(accepted,batch.Expected.Count);
    }
}
