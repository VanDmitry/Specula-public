using System.IO.Compression;
using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed partial class SshOperatorTests
{
    [Fact]
    public async Task ThreeRoundsPerRoleCountOnlyIndependentConfirmedEvents()
    {
        var rows=new List<SshClientRound>();
        foreach (var target in new[]{inventory.Vad,inventory.Control})
        {
            var window=Window(target);
            Assert.NotNull(inbox.For(target.Source).Accept(target.Source,
                window with { Coverage=window.Coverage! with {ThroughUtc=start.AddSeconds(22)} }));
        }
        foreach (var role in new[]{"reference","external"})
        {
            var node=Guid.NewGuid();
            var session=Guid.NewGuid();
            for (int i=0;i<3;i++)
            {
                var key=new SshRoundKey(node,session,Guid.NewGuid());
                var at=start.AddSeconds(i*10);
                SshLeg Observe(SshLeg leg,SshSource source)
                {
                    var tag=FieldArchive.Digest(Guid.NewGuid().ToByteArray());
                    var id=Guid.NewGuid();
                    var e=new SshServerEvent(id,source.Id,source.Role,source.Epoch,source.Endpoint,at,1,
                        [new("accepted",1),new("ident",2),new("kexinit",3),new("newkeys_both",4),new("request_seen",5),
                            new("reply_built",6),new("write_ok",7)],"write_ok",null,tag);
                    var report=new SshReport(id,e,null);
                    Assert.NotNull(inbox.For(source).Accept(source,report));
                    Assert.NotNull(inbox.For(source).Accept(source,report));
                    return leg with {Attempt=Guid.NewGuid(),StartUtc=at,Tag=tag};
                }
                var pair=new SshPair("ssh_pair_v1",Observe(slot.Pair.Vad,inventory.Vad.Source),
                    Observe(slot.Pair.Control,inventory.Control.Source));
                rows.Add(new(key,role,inventory,new(key,Guid.NewGuid(),pair)));
            }
        }
        using var receiver=new Store(Path.Combine(folder,"hub"),isCentre:true);
        var receipts=rows.Select(row=>SavePart(receiver,row)).ToArray();
        var plans=rows.Select(row=>row with { Slot=null }).ToArray();
        var index=receiver.RebuildSshIndex(1,plans,receipts.Concat(receipts));
        Assert.Equal(new SshAttemptIndex(1,true,rows).Digest,index.Digest);
        Assert.Throws<OperationCanceledException>(()=>receiver.RebuildSshIndex(1,plans,receipts,new(true)));
        IEnumerable<StorageReceipt> ConcurrentWrite()
        {
            foreach (var receipt in receipts) yield return receipt;
            SavePart(receiver,rows[0]);
        }
        Assert.Throws<IOException>(()=>receiver.RebuildSshIndex(1,plans,ConcurrentWrite()));
        var views=new List<SshOperatorView>();
        foreach (var key in index.Keys)
            views.Add(await inbox.ReviewAsync(index,key,new(key,Method.Awg,3,1),new(key,Method.Xray,3,2),
                start.AddSeconds(23),TimeSpan.FromMinutes(1),50,100,1000));
        Assert.Equal(6,views.Count);
        Assert.Throws<InvalidDataException>(()=>SshSeriesTotals.Count(views));
        foreach (var series in views.GroupBy(v=>v.Observer))
        {
            var totals=SshSeriesTotals.Count(series);
            Assert.Equal((3,3),(totals.Scheduled,totals.Comparable));
            Assert.All(series,v=>{ Assert.True(v.AwgMatches); Assert.False(v.XrayMatches); });
            foreach (var side in new[]{totals.Vad,totals.Control})
                Assert.Equal((3,3,3),(side.Attempts,side.Exact,side.Complete));
        }
    }

    StorageReceipt SavePart(Store receiver,SshClientRound row)
    {
        var key=row.Key;
        var slot=row.Slot!;
        if (receiver.Find(key.Node)==null)
            receiver.Receive(new(key.Node,Guid.NewGuid(),start,null,0,null,"observing"),start);
        var outcome=PairedMeasurement.Create(slot.Pair);
        var at=slot.Pair.Vad.StartUtc;
        var sample=Observation.Create(key.Round,at,ObservationKind.Measurement,Channel.Server,"2",
            new Settings().Profile,outcome.State,outcome.Code,evidence:new(){
                ["nodeId"]=key.Node.ToString(),["collectionSessionId"]=key.Session.ToString()
            }) with { Id=slot.RecordId,Pair=slot.Pair,CompletedAt=at.AddSeconds(1) };
        using var buffer=new MemoryStream();
        using (var stream=new GZipStream(buffer,CompressionLevel.Fastest,true))
        {
            JsonSerializer.Serialize(stream,sample,Json.Options);
            stream.WriteByte(10);
        }
        var bytes=buffer.ToArray();
        var id=FieldArchive.PartId(key.Node,key.Round.ToString("N"),0);
        return receiver.Put(key.Node,id,bytes,FieldArchive.Digest(bytes),at.AddSeconds(1))!;
    }

    // Exercise the same compressed observations, receipt files and schema as the centre.
    [Fact]
    public async Task ArchivedAttemptsRebuildPriorProjectionWithoutBorrowingCurrentInventory()
    {
        var peer=Other();
        var rows=new[]{Original,peer};
        var path=Path.Combine(folder,"rounds");
        Checkpoint.SaveStrict(path,rows.Select(x=>x with { Slot=null }).ToArray());
        var root=Path.Combine(folder,"observations");
        using var receiver=new Store(root,isCentre:true);
        var parts=new List<StorageReceipt>();
        string Blob(StorageReceipt r)=>Path.Combine(root,r.Node.ToString("N"),r.Part+".gz");
        void Archive(SshClientRound row)=>parts.Add(SavePart(receiver,row));
        SshClientRound[] Plans()=>Checkpoint.StrictHead<SshClientRound[]>(path)!;
        SshAttemptIndex Rebuild(long revision)=>receiver.RebuildSshIndex(revision,Plans(),parts);

        Archive(Original);
        Archive(Original);
        var source=inventory.Vad.Source;
        var store=inbox.For(source);
        var window=Window(inventory.Vad);
        Assert.NotNull(store.Accept(source,window));
        var one=Rebuild(1);
        Assert.Equal(2,one.Keys.Count());
        Assert.Equal("missing",(await Indexed(one,key:peer.Key)).Comparison);
        var first=await Indexed(one);
        Assert.Equal("no_match",first.Vad.Evidence!.Link.State);
        Assert.Equal(1,SshSeriesTotals.Count([first]).Vad.Complete);
        var viewPath=Path.Combine(folder,"view");
        Checkpoint.SaveStrict(viewPath,first);
        var gap=window.Coverage! with {Missing=1,ThroughUtc=start.AddMilliseconds(2)};
        Assert.NotNull(store.Accept(source,new(Guid.NewGuid(),null,gap)));
        var partial=await Indexed(Rebuild(1),Checkpoint.StrictHead<SshOperatorView>(viewPath));
        Assert.Equal("no_coverage",partial.Vad.Evidence!.Link.State);
        Assert.Equal(0,SshSeriesTotals.Count([partial]).Vad.Complete);
        Event();
        var exact=await Indexed(one,partial);
        Assert.Equal("both_confirmed",exact.Vad.Evidence!.Link.State);
        Assert.Equal(1,SshSeriesTotals.Count([exact]).Vad.Exact);
        Assert.Equal(0,SshSeriesTotals.Count([exact]).Vad.Complete);

        Archive(peer);
        Assert.False(receiver.RebuildSshIndex(2,Plans(),parts.Take(1)).Complete);
        Assert.Throws<InvalidDataException>(()=>receiver.RebuildSshIndex(2,Plans().Take(1),parts));
        Assert.Throws<InvalidDataException>(()=>receiver.RebuildSshIndex(2,rows,parts));
        var wrong=Plans();
        wrong[0]=wrong[0] with { Key=wrong[0].Key with { Session=Guid.NewGuid() } };
        Assert.Throws<InvalidDataException>(()=>receiver.RebuildSshIndex(2,wrong,parts));
        Assert.Throws<InvalidDataException>(()=>receiver.RebuildSshIndex(2,Plans(),
            parts.Append(parts[0] with { Sha256=new string('A',64) })));
        var ack=Blob(parts[^1])+".ack";
        var receipt=File.ReadAllBytes(ack);
        File.Delete(ack);
        Assert.False(Rebuild(2).Complete);
        File.WriteAllBytes(ack,File.ReadAllBytes(Blob(parts[0])+".ack"));
        Assert.Throws<InvalidDataException>(()=>Rebuild(2));
        File.WriteAllBytes(ack,receipt);
        var hold=Blob(parts[^1])+".hold";
        File.WriteAllText(hold,"hold");
        Assert.False(Rebuild(2).Complete);
        File.Delete(hold);
        var two=Rebuild(2);
        Assert.True(two.Complete);
        var disputed=await Indexed(two,exact);
        Assert.Equal("ambiguous",disputed.Vad.Evidence!.Link.State);
        Assert.Equal(0,SshSeriesTotals.Count([disputed]).Vad.Exact);
        Assert.Equal(disputed,await Indexed(Rebuild(2),disputed));
        var latest=inventory with { Plan=inventory.Plan with {Epoch=4} };
        await Assert.ThrowsAsync<InvalidDataException>(()=>Indexed(
            new(3,true,[Original with {Inventory=latest},peer]),disputed));
        var saved=File.ReadAllBytes(Blob(parts[^1]));
        File.Delete(Blob(parts[^1]));
        var incomplete=await Indexed(Rebuild(3),disputed);
        Assert.Equal("unknown",incomplete.Vad.Evidence!.Link.State);
        File.WriteAllBytes(Blob(parts[^1]),[1]);
        Assert.Throws<InvalidDataException>(()=>Rebuild(4));
        File.WriteAllBytes(Blob(parts[^1]),saved);
        var recovered=await Indexed(Rebuild(4),incomplete);
        Assert.Equal("ambiguous",recovered.Vad.Evidence!.Link.State);
        Assert.True(recovered.Vad.LinkRevision>disputed.Vad.LinkRevision);
    }
}
