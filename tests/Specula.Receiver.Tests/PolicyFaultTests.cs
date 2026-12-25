using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed partial class DeliveryTests
{
    [Fact]
    public void PolicyFaultSeparatesTransportMetadataFromDurableHeartbeat()
    {
        var p=new Policy(1,1,start,180,15,3,5000000,12,null,null,null,null);
        var fault=new PolicyFault(1,ReleaseQuery.Digest(p),"network_unknown");
        var beat=new Heartbeat(node,Guid.NewGuid(),start,null,0,null,"observing");
        var next=beat with { Beat=Guid.NewGuid(),SentUtc=start.AddMinutes(5),Fault=fault };
        using (var store=new Store(Hub,isCentre:true))
        {
            store.Receive(beat,start);
            store.Publish(node,p,start);
            var reply=store.Receive(next,next.SentUtc);
            Assert.Equal(next.Beat,reply.Centre?.Beat);
            Assert.Equal(reply,store.Receive(next,next.SentUtc.AddMinutes(1)));
            Assert.Throws<InvalidDataException>(()=>store.Receive(next,next.SentUtc,null,fault with { Code="invalid" }));
        }
        using var reopened=new Store(Hub,isCentre:true);
        var saved=reopened.Find(node)!;
        Assert.Null(saved.Last.Fault);
        Assert.Equal(next.SentUtc,saved.ReceivedUtc);
        Assert.Equal(fault,reopened.Fault(saved)!.Fault);
        var later=next with { Beat=Guid.NewGuid(),SentUtc=start.AddMinutes(10),Fault=null };
        reopened.Receive(later,later.SentUtc);
        Assert.Null(reopened.Fault(reopened.Find(node)!));
    }

    [Fact]
    public void PolicyFaultRechecksBothBindingsAndKeepsLastGoodOnLoss()
    {
        var address=IPAddress.Loopback.ToString();
        var local=new Settings
        {
            Direct=new(new Uri("https://check.invalid"),address,address,11,address),
            Ssh=new(address,"fixture",Path.Combine(folder,"fixture"),SourceAddress:address,InterfaceIndex:12)
        };
        var first=new Policy(1,1,start,180,15,3,5000000,12,null,null,null,null);
        var second=first with { Version=2,Ssh=new(address,address,22),Direct=new("check.invalid",address,443) };
        var up=new HashSet<int>();
        PolicyFile FileState()=>new(Home,node,(index,source)=>source.Equals(IPAddress.Loopback) && up.Contains(index));
        var file=FileState();
        Assert.Equal(ApplyResult.Applied,file.Apply(first,local,start));
        Assert.Equal(ApplyResult.Rejected,file.Apply(second,local,start));
        Assert.Equal(first,file.Current()!.Policy);
        string? Check()=>FileState().Feedback(file.Current(),()=>local)?.Code;
        Assert.Equal("both_bindings",Check());
        up.Add(11);
        Assert.False(file.RetryBinding(second,()=>local));
        up.Add(12);
        Assert.True(FileState().RetryBinding(second,()=>local));
        Assert.Equal(ApplyResult.Applied,file.Apply(second,local,start));
        Assert.Null(Check());
        up.Remove(12);
        Assert.Equal("ssh_binding",Check());
        up.Clear();
        Assert.Equal("both_bindings",Check());
        up.Add(12);
        Assert.Equal("direct_binding",Check());
        up.Add(11);
        Assert.Null(Check());
        Assert.Equal(second,file.Current()!.Policy);
        Assert.Equal("local_profile",file.Feedback(file.Current(),()=>local with { Direct=null })!.Code);
        var unknown=new PolicyFile(Home,node,(_,_)=>throw new PlatformNotSupportedException("fixture"));
        Assert.Equal("network_unknown",unknown.Feedback(file.Current(),()=>local)!.Code);
        foreach (var (bad,code) in new[]{(first,"older"),(second with { TimeoutSeconds=9 },"conflict"),
            (second with { Version=3,Parallelism=10 },"invalid"),(second with { Version=3,Dns="bad.invalid" },"dns_scope")})
        {
            Assert.Equal(ApplyResult.Rejected,file.Apply(bad,local,start));
            Assert.Equal(code,Check());
            Assert.Equal(second,file.Current()!.Policy);
        }
    }

    [Fact]
    public async Task PolicyFaultTravelsOutsideLegacyJsonAndCannotFollowAnotherBeatOrRevision()
    {
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct=limit.Token;
        var clock=new Clock(start);
        using var store=new Store(Hub,isCentre:true);
        using var leaf=TemporaryLeaf();
        var builder=WebApplication.CreateSlimBuilder();
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k=>k.Listen(IPAddress.Loopback,0,o=>o.UseHttps(leaf)));
        await using var app=builder.Build();
        Endpoint.Configure(app,store,clock);
        await app.StartAsync(ct);
        var url=new Uri(app.Urls.Single());
        File.WriteAllBytes(Path.Combine(folder,$"{url.Host}-{url.Port}.cer"),leaf.RawData);
        string Provision(string name)
        {
            var value=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            File.WriteAllText(Path.Combine(Hub,name+".sha256"),FieldArchive.Digest(Encoding.ASCII.GetBytes(value)));
            return value;
        }
        var delivery=Provision(node.ToString("N"));
        var reader=Provision("centre");
        using var path=new Exchange(url,node,()=>true,()=>delivery,LanTls.Handler(url,folder));
        path.BuildStatus=_=>new UpdateStatus("0.1.22");
        using var admin=new Centre(null,url,()=>reader,LanTls.Handler(url,folder));
        using var denied=new Centre(null,url,()=>delivery,LanTls.Handler(url,folder));
        var cycle=new DeliveryCycle(Home,node,start,start,path,clock);
        await cycle.Tick(null,ct);
        var p=new Policy(1,1,start,180,15,3,5000000,12,"private.invalid",null,null,null);
        store.Publish(node,p,start);
        clock.Now+=DeliveryCycle.Cadence;
        await cycle.Tick(null,ct);
        var rejected=Checkpoint.Current<Proposal>(Home.PathFor("proposal"))!.Config;
        Assert.Equal(ApplyResult.Rejected,new PolicyFile(Home,node).Apply(rejected,new Settings(),clock.Now));
        clock.Now+=DeliveryCycle.Cadence;
        await new DeliveryCycle(Home,node,start,start,path,clock).Tick(null,ct);
        var report=Assert.Single(await admin.Faults(ct));
        Assert.Equal("dns_scope",report.Fault.Code);
        var station=Assert.Single(await admin.Inspect(ct));
        Assert.Equal(station.Last.Beat,report.Beat);
        var status=Assert.Single(await admin.InspectStatus(ct));
        Assert.Equal(report,status.Fault);
        Assert.Equal("0.1.22",status.Build!.Running);
        Assert.Null(status.Station.Last.Fault);
        Assert.True(new ContactClock(Home,node,start).Load().AcceptsSshDetails(start));
        var lines=new List<string>();
        Assert.Equal(0,await Operator.Execute(["status",url.AbsoluteUri],_=>reader,LanTls.Handler(url,folder),lines.Add));
        Assert.Contains("область согласия DNS",Assert.Single(lines));
        Assert.DoesNotContain("private.invalid",lines.Single());
        Assert.DoesNotContain("private.invalid",JsonSerializer.Serialize(report,Wire.Options));
        Assert.False((report.Fault with { Code="private.invalid" }).Valid);
        Assert.Equal(HttpStatusCode.Unauthorized,(await Assert.ThrowsAsync<HttpRequestException>(()=>denied.Faults(ct))).StatusCode);
        var beat=station.Last;
        Assert.Equal(JsonSerializer.Serialize(beat,Wire.Options),
            JsonSerializer.Serialize(beat with { Fault=report.Fault },Wire.Options));
        Assert.Throws<InvalidDataException>(()=>store.SaveFault(beat,report.Fault with { Code="invalid" }));
        clock.Now+=DeliveryCycle.Cadence;
        await path.Beat(beat with { Beat=Guid.NewGuid(),SentUtc=clock.Now },ct);
        store.SaveFault(beat,report.Fault);
        Assert.Empty(await admin.Faults(ct));
        store.Publish(node,p with { Version=2,Dns=null },clock.Now);
        clock.Now+=DeliveryCycle.Cadence;
        await cycle.Tick(null,ct);
        Assert.Empty(await admin.Faults(ct));
        await app.StopAsync(ct);
    }
}
