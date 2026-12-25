using System.Net;
using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed partial class DeliveryTests
{
    [Fact]
    public async Task DisabledOrRevokedDnsCannotUseAnEarlierActivePolicy()
    {
        var h=Home;
        var id=h.Initialize();
        h.Decide(id,"accepted");
        h.SetMode("paused");
        var local=new Settings { DnsName="resolver.invalid" };
        RuntimeState.SaveConfig(h.Config,local);
        LocalObservation.SaveChoice(h,local,true);
        Participation.Record(h,new Uri("https://127.0.0.1/"),"fixture");
        var now=DateTimeOffset.UtcNow;
        var policy=Policy.FromLocal(local,1,now,12) with { IntervalSeconds=240 };
        var file=new PolicyFile(h,id);
        h.SetMode("running");
        Assert.Equal(ApplyResult.Applied,file.Apply(policy,local,now));
        Assert.Null(file.Feedback(file.Current(),()=>local));
        var active=Participation.Effective(h);
        LocalObservation.Authorize(h,active);
        Assert.Equal(ApplyResult.Applied,file.Apply(policy with {Version=2,Dns=null},local,now));
        Assert.Null(Participation.Effective(h).DnsName);
        foreach(var stale in new[]{active,local})
            await Assert.ThrowsAsync<InvalidDataException>(()=>LocalObservation.ResolveAsync(h,stale,stale.DnsName!,
                default,(_,_)=>throw new InvalidOperationException()));
        Assert.False(File.Exists(h.PathFor("dns-next")));
        h.SetMode("paused");
        LocalObservation.SaveChoice(h,local,false);
        LocalObservation.Authorize(h,Participation.ForResume(h));
        Assert.Equal(ApplyResult.Rejected,file.Apply(policy with {Version=3},local,now));
        Assert.Equal("dns_choice",file.Feedback(file.Current(),()=>local)!.Code);
        Assert.Null(Participation.ForResume(h).DnsName);
        Assert.Equal("paused",h.Mode);
        Assert.Equal(2,file.Current()!.Policy.Version);
    }

    sealed class LocalCentre(Store store) : IExchange
    {
        public Task<HeartbeatReply> Beat(Heartbeat message,CancellationToken ct) =>
            Task.FromResult(store.Receive(message,DateTimeOffset.UtcNow));
        public Task<StorageReceipt> Push(Upload upload,CancellationToken ct) =>
            Task.FromResult(store.Put(upload.Node,upload.Part,upload.Body,upload.Sha256,DateTimeOffset.UtcNow)
                ?? throw new InvalidDataException());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReopenTwoPoliciesWithAndWithoutExistingDnsAndDeliverMeasurements(bool granted)
    {
        var h=Home;
        var id=h.Initialize();
        var local=new Settings { DnsName=granted?"resolver.invalid":null,
            Direct=new(new Uri("https://control.invalid/check"),"192.0.2.2","192.0.2.3",17,"192.0.2.4") };
        RuntimeState.SaveConfig(h.Config,local);
        h.Decide(id,"accepted");
        h.SetMode("paused");
        if(granted) LocalObservation.SaveChoice(h,local,true);
        string choice=h.PathFor("dns-choice");
        byte[]? original=granted ? File.ReadAllBytes(choice) : null;
        Participation.Record(h,new Uri("https://127.0.0.1/"),"fixture");
        var link=Participation.Load(h)!;
        h.SetMode("running");
        var journal=new Journal(h.JournalPath,5000000);
        using var store=new Store(Hub,isCentre:true);
        var centre=new LocalCentre(store);
        var now=DateTimeOffset.UtcNow;
        var current=new Heartbeat(id,Guid.NewGuid(),now,null,0,null,"observing");
        await centre.Beat(current,default);
        int resolutions=0;
        var first=Policy.FromLocal(local,1,now,12) with {Direct=null};
        var second=first with {Version=2,IntervalSeconds=300,Direct=Policy.FromLocal(local,2,now,12).Direct};
        var rows=new List<Observation>();
        foreach(var policy in new[]{first,second})
        {
            store.Publish(id,policy,DateTimeOffset.UtcNow);
            current=current with { Beat=Guid.NewGuid(),SentUtc=DateTimeOffset.UtcNow };
            var reply=await centre.Beat(current,default);
            Assert.Equal(policy,reply.Config);
            Checkpoint.Replace(h.PathFor("proposal"),JsonSerializer.SerializeToUtf8Bytes(new Proposal(id,reply.Config!),Wire.Options));
            var previous=Participation.Effective(h);
            bool restored=false;
            Collector Controller()=>new(previous,journal,[new UnconfiguredProbe(Channel.Network)],runtime:h)
            {
                PolicyBindingAvailable=(index,address)=>restored && index==local.Direct!.InterfaceIndex &&
                    address.ToString()==local.Direct.SourceAddress
            };
            if (policy.Version==2)
            {
                var unavailable=Controller();
                await unavailable.RunAsync(true,null,default);
                Assert.False(unavailable.ReloadRequested);
                var policyFile=new PolicyFile(h,id);
                Assert.Equal(first,policyFile.Current()!.Policy);
                Assert.Equal("direct_binding",policyFile.Rejected(policyFile.Current())!.Code);
                Assert.Equal(previous,Participation.Effective(h));
                Assert.Equal(original,File.Exists(choice)?File.ReadAllBytes(choice):null);
                restored=true;
            }
            var controller=Controller();
            await controller.RunAsync(true,null,default);
            Assert.True(controller.ReloadRequested);
            h.SetMode("paused");
            var fresh=new RuntimeState(h.Root);
            var proposed=Participation.ForResume(fresh);
            Assert.Equal(policy.IntervalSeconds,proposed.ControlIntervalSeconds);
            Assert.Equal(policy.Version==2?local.Direct:null,proposed.Direct);
            LocalObservation.Authorize(fresh,proposed);
            Assert.Equal("paused",fresh.Mode);
            fresh.SetMode("running");
            var active=Participation.Effective(fresh);
            Assert.Equal(proposed,active);
            Assert.Equal(granted,LocalObservation.HasDnsPermission(fresh,active));
            if(granted)
            {
                Assert.False(LocalObservation.HasDnsPermission(fresh,previous));
                Assert.Throws<InvalidDataException>(()=>LocalObservation.Authorize(fresh,active with {ControlIntervalSeconds=301}));
                Assert.Throws<InvalidDataException>(()=>LocalObservation.Authorize(fresh,active with {DnsName="other.invalid"}));
                if(policy.Version==2)
                {
                    await Assert.ThrowsAsync<InvalidOperationException>(()=>LocalObservation.ResolveAsync(fresh,active,active.DnsName!,
                        default,(_,_)=>throw new InvalidDataException()));
                    // In this temporary fixture let the previous reservation elapse.
                    // An optional wall-clock run leaves the reservation untouched.
                    if(Environment.GetEnvironmentVariable("SPECULA_TEST_DNS_WALL_CLOCK")=="1")
                        await Task.Delay(TimeSpan.FromSeconds(first.IntervalSeconds+1));
                    else Checkpoint.Replace(fresh.PathFor("dns-next"),JsonSerializer.SerializeToUtf8Bytes(
                        new { untilUtc=DateTimeOffset.UtcNow.AddSeconds(-1) },Json.Options));
                }
            }
            // Read real adapter counters. The test resolver cannot contact a DNS
            // server and no connection to the configured direct target is opened.
            var network=new WindowsProbe(active.DnsName,(name,ct)=>LocalObservation.ResolveAsync(fresh,active,name,ct,
                (_,_)=>{resolutions++;return Task.FromResult(new[]{IPAddress.Loopback});}));
            var run=new Collector(active,journal,[network],runtime:fresh);
            run.Recorded+=r=>{if(r.Kind==ObservationKind.Measurement)rows.Add(r);};
            await run.RunAsync(true,null,default);
            Assert.False(run.ReloadRequested);
            var sample=rows.Last();
            Assert.Equal(policy.Version.ToString(),sample.Evidence!["configVersion"]);
            Assert.Equal(granted?"answered":null,sample.Evidence.GetValueOrDefault("dns_status"));
            var applied=new PolicyFile(fresh,id).Current()!;
            current=current with { Beat=Guid.NewGuid(),SentUtc=DateTimeOffset.UtcNow,AppliedVersion=applied.Policy.Version,
                AppliedUtc=applied.AppliedUtc, LastMeasurementUtc=sample.CompletedAt };
            await centre.Beat(current,default);
            Assert.Equal(policy.Version,store.Find(id)!.Last.AppliedVersion);
        }
        Assert.Equal(granted?2:0,resolutions);
        Assert.Equal(2,rows.Count);
        Assert.Equal(original,File.Exists(choice)?File.ReadAllBytes(choice):null);
        Assert.Equal(link,Participation.Load(h));
        Assert.Equal(local,Settings.Load(h.Config));
        Assert.Equal(ApplyResult.Rejected,new PolicyFile(h,id).Apply(second with {Version=3,Dns="other.invalid"},local,DateTimeOffset.UtcNow));
        Assert.Equal(second,new PolicyFile(h,id).Current()!.Policy);
        var cycle=new DeliveryCycle(h,id,link.RegisteredUtc,link.JoinedUtc,centre,TimeProvider.System);
        Assert.True((await cycle.Tick(rows.Last().CompletedAt,default)).Sent);
        await DeliveryCycle.SealAtBoundary(h,id,journal,DateTimeOffset.UtcNow,default);
        await cycle.Drain(default);
        var received=store.List(id).SelectMany(r=>FieldArchive.Verify(store.Get(id,r.Part)!,id)).ToArray();
        foreach(var row in rows) Assert.Single(received,x=>x==row.Id);
        Assert.Empty(new Outbox(h,id,link.JoinedUtc).Parts());
        if(granted)
        {
            LocalObservation.SaveChoice(h,local,false);
            Assert.Throws<InvalidDataException>(()=>LocalObservation.Authorize(h,Participation.Effective(h)));
        }
        else Assert.False(File.Exists(choice));
    }
}
