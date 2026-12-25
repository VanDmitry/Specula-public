using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed partial class DeliveryTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(2)]
    public async Task ReviewLedgerRecoveryAtRollover(int stage)
    {
        var clock=new Clock(start);
        var period=new SshPeriod(start,start.AddHours(1),start.AddDays(1));
        var root=Path.Combine(folder,"ledger");
        var guard=Path.Combine(folder,"witness");
        var queue=await Queue();
        var part=queue.Read(Assert.Single(queue.Parts()));
        var receipt=new StorageReceipt(node,part.Part,part.Sha256);
        long floor=0;
        using (var ledger=new SshReviewLedger(root,guard,period,clock,8192,true))
        using (var store=new Store(Hub,isCentre:true){ ReviewLedger=ledger })
        {
            store.Receive(new(node,Guid.NewGuid(),start,null,0,null,"observing"),start);
            Assert.Throws<IOException>(()=>{ for (int i=0;i<100;i++) floor=ledger.Capture().Revision; });
            Assert.Throws<IOException>(()=>store.Put(node,part.Part,part.Body,part.Sha256,start));
            Assert.True(ledger.IsCurrent(floor));
            Assert.Empty(store.List(node));
        }
        var original=Path.Combine(root,"review.bin");
        var next=Path.Combine(root,"review.0001.bin");
        var prior=File.ReadAllBytes(original);
        int hit=0;
        using (var ledger=new SshReviewLedger(root,guard,period,clock,8192,maxGenerations:2)
            { Interrupt=i=>{ if (i==stage) { hit=i; throw new IOException(); } } })
        using (var store=new Store(Hub,isCentre:true){ ReviewLedger=ledger })
        {
            Assert.Throws<IOException>(()=>store.Put(node,part.Part,part.Body,part.Sha256,start));
            Assert.Equal(stage,hit);
            Assert.Empty(store.List(node));
            Assert.Single(queue.Parts());
            Assert.Throws<InvalidDataException>(()=>ledger.Capture());
        }
        Assert.Equal(stage!=1,File.Exists(next));
        Assert.Throws<InvalidDataException>(()=>new SshReviewLedger(root,guard,period,clock,8192));
        if (stage==2)
        {
            var frame=File.ReadAllBytes(next);
            File.WriteAllBytes(next,[(byte)(frame[0]^1)]);
            Assert.Throws<InvalidDataException>(()=>new SshReviewLedger(root,guard,period,clock,8192,maxGenerations:2));
            File.WriteAllBytes(next,frame[..7]);
        }
        using (var ledger=new SshReviewLedger(root,guard,period,clock,8192,minimumRevision:floor,maxGenerations:2))
        using (var store=new Store(Hub,isCentre:true){ ReviewLedger=ledger })
        {
            var first=ledger.Capture();
            Assert.Equal(floor+2,first.Revision);
            Assert.Equal(receipt,Assert.Single(first.Expected));
            var ack=store.Put(node,part.Part,part.Body,part.Sha256,start);
            Assert.Equal(receipt,ack);
            queue.Acknowledge(part,ack!);
            Assert.Empty(queue.Parts());
            Assert.Equal(receipt,store.Put(node,part.Part,part.Body,part.Sha256,start));
            Assert.Equal(receipt,Assert.Single(store.List(node)));
            Assert.Equal(receipt,Assert.Single(ledger.Capture().Expected));
            Assert.Equal(part.Body,store.Get(node,part.Part));
        }
        Assert.Equal(prior,File.ReadAllBytes(original));
    }
}

public sealed partial class SshOperatorTests
{
    [Fact]
    public void ReviewLedgerLegacyFrame()
    {
        var clock=new LedgerClock(start);
        var id=Guid.NewGuid();
        var period=Period;
        var receipt=Part(slot.Key.Node);
        var parent=FieldArchive.Digest(JsonSerializer.SerializeToUtf8Bytes(new {id,period},Wire.Options));
        var revision=period.RevisionBase+1;
        var bytes=JsonSerializer.SerializeToUtf8Bytes(new
        {
            Revision=revision,Parent=parent,Time=start,Kind="receipt",Receipt=receipt,KeepThrough=period.RetainUntilUtc
        },Wire.Options);
        Directory.CreateDirectory(LedgerRoot);
        using (var file=new BinaryWriter(File.Create(JournalFile)))
        {
            file.Write(bytes.Length);
            file.Write(bytes);
        }
        var committed=new {Id=id,Period=period,Revision=revision,Length=bytes.Length+4L,
            Digest=FieldArchive.Digest(bytes),Time=start};
        Checkpoint.Save(Path.Combine(Guard,"review.head"),new {Committed=committed,Intent=(byte[]?)null});
        using (var ledger=Ledger(clock,capacity:8192))
        {
            Assert.Equal(receipt,Assert.Single(ledger.Capture().Expected));
            Assert.Throws<IOException>(()=>{ for (int i=0;i<100;i++) ledger.Capture(); });
        }
        using var upgraded=new SshReviewLedger(LedgerRoot,Guard,period,clock,8192,maxGenerations:2);
        Assert.Equal(receipt,Assert.Single(upgraded.Capture().Expected));
        Assert.True(File.Exists(Path.Combine(LedgerRoot,"review.0001.bin")));
    }

    [Fact]
    public void ReviewLedgerBoundedChain()
    {
        var clock=new LedgerClock(start);
        var later=Plan with {Key=slot.Key with { Round=Guid.NewGuid() }};
        var old=Part(slot.Key.Node);
        var active=Part(slot.Key.Node);
        long floor=0;
        using (var ledger=new SshReviewLedger(LedgerRoot,Guard,Period,clock,8192,true,maxGenerations:2))
        {
            ledger.Schedule(Plan,start);
            ledger.PrepareNext(NextWindow);
            ledger.Schedule(later,Period.UntilUtc);
            ledger.Cancel(Plan.Key);
            ledger.ConfirmPart(old,new HashSet<SshRoundKey>{Plan.Key});
            ledger.ConfirmPart(active,new HashSet<SshRoundKey>{Plan.Key,later.Key});
            Assert.Throws<IOException>(()=>{ for (int i=0;i<150;i++) floor=ledger.Capture().Revision; });
            Assert.True(ledger.IsCurrent(floor));
        }
        SshReviewLedger Open(long minimum)=>new(LedgerRoot,Guard,Period,clock,8192,minimumRevision:minimum,maxGenerations:3);
        Assert.Equal(2,Directory.GetFiles(LedgerRoot,"review*.bin").Length);
        Assert.Throws<InvalidDataException>(()=>Open(floor+1));
        clock.Now=Period.UntilUtc;
        using (var ledger=Open(floor))
        {
            Assert.Throws<OperationCanceledException>(()=>ledger.Capture(new CancellationToken(true)));
            var both=ledger.Capture();
            Assert.Equal(floor+1,both.Revision);
            Assert.Equal(2,both.Plans.Count);
            Assert.Equal(Plan.Key,Assert.Single(both.Cancelled));
            Assert.Empty(both.Historical);
            Assert.Equal(2,both.Expected.Count);
        }
        Assert.Equal(3,Directory.GetFiles(LedgerRoot,"review*.bin").Length);
        var middle=Path.Combine(LedgerRoot,"review.0001.bin");
        var bytes=File.ReadAllBytes(middle);
        File.WriteAllBytes(middle,bytes[..^1]);
        Assert.Throws<InvalidDataException>(()=>Open(floor));
        File.WriteAllBytes(middle,bytes);
        clock.Now=Period.RetainUntilUtc;
        using (var ledger=Open(floor+1))
        {
            var current=ledger.Capture();
            Assert.Equal(later,Assert.Single(current.Plans));
            Assert.Equal(old,Assert.Single(current.Historical.Values));
            Assert.Equal(active,Assert.Single(current.Expected));
            Assert.Throws<InvalidDataException>(()=>ledger.Schedule(Plan,start));
        }
        File.WriteAllBytes(Path.Combine(LedgerRoot,"review.0003.bin"),[]);
        Assert.Throws<InvalidDataException>(()=>Open(floor));
    }
}
