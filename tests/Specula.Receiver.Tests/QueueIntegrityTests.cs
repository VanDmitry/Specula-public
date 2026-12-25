using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed partial class DeliveryTests
{
    sealed class OfflineHandler : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            Calls++;
            Assert.Equal(HttpMethod.Post,request.Method);
            throw new HttpRequestException();
        }
    }

    [Fact]
    public async Task OutboxIntegrityRuntimeStagesOnlyClosedSegmentsDuringHeartbeatOutage()
    {
        var home=Home;
        var id=home.Initialize();
        home.EnsureProfile();
        home.Decide(id,"accepted");
        home.SetMode("paused");
        Participation.Record(home,new Uri("https://127.0.0.1/"),"test-only");
        var link=Participation.Load(home)!;
        home.SetMode("running");
        var journal=new Journal(home.JournalPath,5000000);
        var when=link.JoinedUtc.AddSeconds(1);
        var sample=Row(10) with {At=when,CompletedAt=when.AddSeconds(1)};
        sample.Evidence!["nodeId"]=id.ToString();
        await journal.AppendAsync(sample);
        var seal=new Seal(id,Guid.NewGuid(),when.AddSeconds(2));
        Checkpoint.Replace(home.PathFor("seal"),JsonSerializer.SerializeToUtf8Bytes(seal,Json.Options));
        await DeliveryCycle.SealAtBoundary(home,id,journal,seal.Utc,default);
        await journal.AppendAsync(sample with{Id=Guid.NewGuid(),At=when.AddSeconds(3),CompletedAt=when.AddSeconds(4)});
        var handler=new OfflineHandler();
        var clock=new Clock(when.AddSeconds(5));
        var runtime=new FieldRuntime(home,link,()=>new string('A',64),clock,_=>{},handler);
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var work=runtime.Run(stop.Token);
        try
        {
            while(Checkpoint.Current<Seal>(home.PathFor("staged"))!=seal)
                await Task.Delay(20,stop.Token);
        }
        finally { await stop.CancelAsync(); await work; }
        Assert.Equal(1,handler.Calls);
        var queue=new Outbox(home,id,link.JoinedUtc);
        Assert.Equal(new QueueStatus(0,1,0,0),queue.Inspect(default));
        Assert.Equal(sample.Id,Assert.Single(FieldArchive.Verify(queue.Read(Assert.Single(queue.Parts())).Body,id)));
        Assert.Single(Directory.GetFiles(home.JournalPath,"*.jsonl"));
        Assert.Null(link.Clock(home).Load().LastReceipt);
    }

    [Fact]
    public async Task OutboxIntegrityOfflineDeadlinesSurviveRestartAndLostReceipt()
    {
        var clock=new Clock(start.AddMinutes(2));
        using var store=new Store(Hub,isCentre:true);
        var path=new PathStub(store,clock){Down=true};
        var joined=start.AddSeconds(5);
        DeliveryCycle Cycle()=>new(Home,node,start,joined,path,clock);
        var journal=new Journal(Home.JournalPath,5000000);
        var queue=new Outbox(Home,node,joined);
        await journal.AppendAsync(Row(1));
        var row=Row(10);
        await journal.AppendAsync(row);
        await Assert.ThrowsAsync<HttpRequestException>(()=>Cycle().Tick(row.At,default));
        var deadline=clock.Now.AddHours(12);
        Assert.Equal(deadline,Checkpoint.Current<Flight>(Home.PathFor("flight"))!.NextBatch);
        Assert.Null(Checkpoint.Current<Seal>(Home.PathFor("sealed")));
        await DeliveryCycle.SealAtBoundary(Home,node,journal,clock.Now,default);
        Cycle().StageOffline(default);
        var first=queue.Read(Assert.Single(queue.Parts()));
        Assert.Equal(row.Id,Assert.Single(FieldArchive.Verify(first.Body,node)));
        var seal=Checkpoint.Current<Seal>(Home.PathFor("sealed"));
        Assert.NotNull(seal);
        Assert.False((await Cycle().Tick(row.At,default)).Sent);
        clock.Now=deadline-DeliveryCycle.Cadence;
        await Assert.ThrowsAsync<HttpRequestException>(()=>Cycle().Tick(row.At,default));
        Assert.Equal(seal,Checkpoint.Current<Seal>(Home.PathFor("seal")));
        var later=Row(43260);
        await journal.AppendAsync(later);
        clock.Now=deadline;
        await Assert.ThrowsAsync<HttpRequestException>(()=>Cycle().Tick(later.At,default));
        await DeliveryCycle.SealAtBoundary(Home,node,journal,clock.Now,default);
        Cycle().StageOffline(default);
        Assert.NotEqual(seal,Checkpoint.Current<Seal>(Home.PathFor("sealed")));
        Assert.Equal(new QueueStatus(0,2,0,0),queue.Inspect(default));
        Assert.Equal((3,0),(path.Beats,path.Uploads));
        Assert.Null(store.Find(node));
        path.Down=false;
        path.LoseAck=true;
        clock.Now+=DeliveryCycle.Cadence;
        await Cycle().Tick(later.At,default);
        await Assert.ThrowsAsync<IOException>(()=>Cycle().Drain(default));
        Assert.Equal(1,path.Uploads);
        Assert.Single(store.List(node));
        Assert.Equal(2,queue.Inspect(default).Ready);
        path.LoseAck=false;
        clock.Now+=DeliveryCycle.Cadence;
        await Cycle().Tick(later.At,default);
        await Cycle().Drain(default);
        Assert.Equal(3,path.Uploads);
        Assert.Equal(new QueueStatus(2,0,0,0),queue.Inspect(default));
        var ids=store.List(node).SelectMany(r=>FieldArchive.Verify(store.Get(node,r.Part)!,node)).ToArray();
        Assert.Equal(2,ids.Length);
        Assert.Contains(row.Id,ids);
        Assert.Contains(later.Id,ids);
        Assert.Equal(first.Body,store.Get(node,first.Part));
    }

    [Fact]
    public async Task OutboxIntegrityVerifiedReceiptDoesNotReplayAnOrphanTransportCopy()
    {
        using var store=new Store(Hub,isCentre:true);
        var clock=new Clock(start.AddMinutes(2));
        var path=new PathStub(store,clock);
        var cycle=new DeliveryCycle(Home,node,start,start,path,clock);
        await cycle.Tick(start,default);
        var queue=await Queue();
        var part=queue.Read(Assert.Single(queue.Parts()));
        await DeliveryCycle.SealAtBoundary(Home,node,new Journal(Home.JournalPath,5000000),clock.Now,default);
        await cycle.Drain(default);
        var ack=Assert.Single(Directory.GetFiles(Home.Root,"*.ack",SearchOption.AllDirectories));
        File.WriteAllBytes(Path.ChangeExtension(ack,".gz"),part.Body);
        await cycle.Drain(default);
        Assert.Equal(1,path.Uploads);
        Assert.Equal(new QueueStatus(1,0,0,1),queue.Inspect(default));
        Assert.Single(store.List(node));
    }

    [Theory]
    [InlineData("body")]
    [InlineData("receipt")]
    [InlineData("missing")]
    [InlineData("wrong-receipt")]
    public async Task OutboxIntegrityIsolatesOnePartAndRetainsOtherReceiptsAfterRestart(string failure)
    {
        var clock=new Clock(start.AddDays(2));
        using var store=new Store(Hub,isCentre:true);
        var path=new PathStub(store,clock);
        DeliveryCycle Cycle()=>new(Home,node,start,start,path,clock);
        var cycle=Cycle();
        await cycle.Tick(start,default);
        var queue=await Queue();
        var journal=new Journal(Home.JournalPath,5000000);
        await journal.AppendAsync(Row(86401));
        await DeliveryCycle.SealAtBoundary(Home,node,journal,clock.Now,default);
        queue.Enqueue("specula-2026-01-02.jsonl.gz",default);
        var ids=queue.Parts().ToArray();
        Assert.Equal(2,ids.Length);
        var damaged=queue.Read(ids[0]);
        var intact=queue.Read(ids[1]);
        var root=Path.Combine(Home.Root,"exchange","field",node.ToString("N"),
            start.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var target=Path.Combine(root,damaged.Part);
        var previous=Directory.GetFiles(Home.JournalPath,"*.gz").ToDictionary(p=>p,p=>File.ReadAllBytes(p));
        Assert.Equal(2,previous.Count);
        switch(failure)
        {
            case "body": File.WriteAllBytes(target+".gz",[1,2]); break;
            case "missing": File.Delete(target+".gz"); break;
            case "receipt": File.WriteAllText(target+".ack","invalid"); break;
            case "wrong-receipt":
                File.WriteAllBytes(target+".ack",JsonSerializer.SerializeToUtf8Bytes(
                    new StorageReceipt(node,intact.Part,intact.Sha256),Json.Options)); break;
        }
        Assert.Equal(new QueueStatus(0,1,1,0),queue.Inspect(default));
        await Assert.ThrowsAsync<InvalidDataException>(()=>Cycle().Drain(default));
        Assert.Equal(new QueueStatus(1,0,1,0),queue.Inspect(default));
        Assert.Equal(1,path.Uploads);
        var first=Assert.Single(store.List(node));
        Assert.Equal(new StorageReceipt(node,intact.Part,intact.Sha256),first);
        Assert.Equal(intact.Body,store.Get(node,intact.Part));
        Assert.Null(store.Get(node,damaged.Part));
        Assert.True(File.Exists(target+".sha256"));
        foreach(var entry in previous) Assert.Equal(entry.Value,File.ReadAllBytes(entry.Key));
        // Repair only the deliberately damaged fixture, then prove a single retry.
        if(failure is "body" or "missing") File.WriteAllBytes(target+".gz",damaged.Body);
        else File.Delete(target+".ack");
        await Cycle().Drain(default);
        await Cycle().Drain(default);
        Assert.Equal(2,path.Uploads);
        Assert.Equal(2,store.List(node).Length);
        Assert.Equal(damaged.Body,store.Get(node,damaged.Part));
        Assert.Empty(queue.Parts());
        Assert.Equal(new QueueStatus(2,0,0,0),queue.Inspect(default));
    }
}
