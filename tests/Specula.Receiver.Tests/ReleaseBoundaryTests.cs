using System.Net;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed partial class DeliveryTests
{
    sealed class LostStart : Exception;
    sealed class BoundaryHost(bool interrupt) : IUpdateHost
    {
        internal readonly StagedHost Inner=new();
        public long AvailableBytes=>Inner.AvailableBytes;
        public void Stage(Stream file,Version version)=>Inner.Stage(file,version);
        public LaunchEvidence StartStaged()
        {
            var evidence=Inner.StartStaged();
            return interrupt?throw new LostStart():evidence;
        }
        public bool RestorePrevious(Version version)=>Inner.RestorePrevious(version);
    }

    [Theory]
    [InlineData(true,false)]
    [InlineData(false,false)]
    [InlineData(false,true)]
    [SupportedOSPlatform("windows")]
    public async Task ReleaseBoundaryRecoversAndReportsOnce(bool interrupt,bool lostPackage)
    {
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct=limit.Token;
        var clock=new Clock(start);
        var queue=await Queue();
        var original=queue.Read(Assert.Single(queue.Parts()));
        var policy=new Policy(1,1,start,180,15,3,5000000,12,null,null,null,null);
        var digest=ReleaseQuery.Digest(policy);
        var local=new PolicyFile(Home,node);
        var host=new BoundaryHost(interrupt);
        using var signer=RSA.Create(2048);
        using var device=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var approved=device.ExportSubjectPublicKeyInfo();
        var body=RandomNumberGenerator.GetBytes(90000);
        Version current=new(1,0,1),target=new(1,0,2);
        var manifest=new ReleaseManifest(2,target,current,"win-x64",body.Length,FieldArchive.Digest(body),
            ReleaseGroup.Stable,start.AddDays(1),digest);
        var metadata=JsonSerializer.SerializeToUtf8Bytes(manifest,Wire.Options);
        byte[] Sign(byte[] bytes)=>signer.SignData(bytes,HashAlgorithmName.SHA256,RSASignaturePadding.Pss);
        var release=new SignedRelease(metadata,Sign(metadata),Sign(body));
        SignedUpdate Worker()=>new(Path.Combine(folder,"worker"),signer,clock,host);
        Assert.Throws<InvalidDataException>(()=>Worker().Verify(release,current,ReleaseGroup.Stable,
            ReleaseQuery.Digest(policy with { TimeoutSeconds=20 })));
        Assert.Throws<InvalidDataException>(()=>Worker().Verify(release,current,ReleaseGroup.Stable,null));
        var roster=Enum.GetValues<ReleaseGroup>().ToDictionary(g=>g==ReleaseGroup.Stable?node:Guid.NewGuid());
        ReleaseRollout Open()=>new(Path.Combine(folder,"wave"),target,roster);
        var wave=Open();
        var next=new Version(1,0,3);
        var nextFile=Path.Combine(folder,"next-wave");
        ReleaseRollout Reopen(Version v)=>v==target?Open():new(nextFile,v,roster);
        var index=Path.Combine(folder,"history");
        ReleaseFeed Feed()=>new(index,signer,Reopen,id=>id==node?approved:null);
        var feed=Feed();
        foreach (var (id,group) in roster.Where(r=>r.Key!=node).OrderBy(r=>r.Value))
            Assert.True(wave.Report(id,new(target,target,group,start,"verified")));

        feed.Load(release,body);
        using var lab=new RelayRotationLab(folder);
        using var leaf=TemporaryLeaf();
        var monitor=new RelayMonitor(Path.Combine(folder,"monitor"),clock);
        using var store=new Store(Hub,isCentre:true){ Routes=monitor, Releases=feed };
        var credential=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        File.WriteAllText(Path.Combine(Hub,node.ToString("N")+".sha256"),FieldArchive.Digest(Encoding.ASCII.GetBytes(credential)));
        var builder=WebApplication.CreateSlimBuilder();
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k=>k.Listen(IPAddress.Loopback,0,o=>o.UseHttps(leaf)));
        await using var app=builder.Build();
        int downloads=0;
        var reports=new List<Relay?>();
        app.Use(async (HttpContext context,RequestDelegate next)=>
        {
            if (context.Request.Path.Value!.EndsWith("/package",StringComparison.Ordinal) &&
                ++downloads==1 && lostPackage)
            {
                context.Abort();
                return;
            }
            if (context.Request.Path.Value!.EndsWith("/release",StringComparison.Ordinal) &&
                Worker().Current!=null && reports.Count==0)
            {
                reports.Add(monitor.Via(context));
                var output=context.Response.Body;
                using var discard=new MemoryStream();
                context.Response.Body=discard;
                try { if (!lostPackage) await next(context); }
                finally { context.Response.Body=output; }
                context.Abort();
                return;
            }
            if (context.Request.Path.Value!.EndsWith("/release",StringComparison.Ordinal) && reports.Count==1)
                reports.Add(monitor.Via(context));
            await next(context);
        });
        Endpoint.ConfigureRelay(app,store,clock);
        await app.StartAsync(ct);
        var url=new Uri(app.Urls.Single());
        File.WriteAllBytes(Path.Combine(folder,$"{url.Host}-{url.Port}.cer"),leaf.RawData);
        var service=new IPEndPoint(IPAddress.Loopback,url.Port);
        await using var a=new RelayRotationLab.PathHost(lab,Relay.Primary,service,monitor,ct);
        await using var b=new RelayRotationLab.PathHost(lab,Relay.Standby,service,monitor,ct);
        await a.Ready(1);
        await b.Ready(1);
        Exchange Via(RelayRotationLab.PathHost path)=>new(url,node,()=>true,()=>credential,
            OpaqueBridge.Through(url,folder,path.Public.Connect));
        using var primary=Via(a);
        using var standby=Via(b);
        RoutedExchange Routes()=>new(primary,standby,clock,Home.PathFor("choice"));
        var routes=Routes();
        ReleaseCycle Cycle()=>new(Home,node,routes,Worker(),ReleaseGroup.Stable,()=>true,device,clock);
        var cycle=new DeliveryCycle(Home,node,start,start,routes,clock);
        await cycle.Tick(null,ct);
        store.Publish(node,policy,start);
        clock.Now+=DeliveryCycle.Cadence;
        await cycle.Tick(null,ct);
        var proposal=Checkpoint.Current<Proposal>(Home.PathFor("proposal"))!;
        Assert.Equal(policy,proposal.Config);
        Assert.Equal(ApplyResult.Applied,local.Apply(proposal.Config,new Settings(),clock.Now));
        Assert.Null(await Cycle().AtBoundary(current,ct));
        Assert.Equal(0,downloads);
        clock.Now+=DeliveryCycle.Cadence;
        await cycle.Tick(null,ct);
        using var other=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var bad=new ReleaseCycle(Home,node,routes,Worker(),ReleaseGroup.Stable,()=>true,other,clock);
        var denial=await Assert.ThrowsAsync<HttpRequestException>(()=>bad.AtBoundary(current,ct));
        Assert.Equal(HttpStatusCode.UnprocessableEntity,denial.StatusCode);
        Assert.Equal(Relay.Primary,routes.Selected);
        Assert.Equal(0,downloads);
        if (lostPackage)
        {
            await Assert.ThrowsAnyAsync<HttpRequestException>(()=>Cycle().AtBoundary(current,ct));
            Assert.Null(Worker().Current);
            Assert.Equal(0,host.Inner.Starts);
            Assert.Equal(original.Body,queue.Read(Assert.Single(queue.Parts())).Body);
            routes=Routes();
            Assert.Equal(Relay.Standby,routes.Selected);
        }
        if (interrupt)
        {
            await Assert.ThrowsAsync<LostStart>(()=>Cycle().AtBoundary(current,ct));
            Assert.Equal("starting",Worker().Current!.Phase);
            var foreign=new ReleaseCycle(Home,Guid.NewGuid(),routes,Worker(),ReleaseGroup.Stable,()=>true,device,clock);
            await Assert.ThrowsAsync<InvalidDataException>(()=>foreign.AtBoundary(current,ct));
            Assert.Equal(0,host.Inner.Restores);
        }
        var active=interrupt?current:target;
        await Assert.ThrowsAnyAsync<HttpRequestException>(()=>Cycle().AtBoundary(current,ct));
        var state=Worker().Current!;
        Assert.Equal(active,state.Current);
        Assert.Equal(interrupt?"restored":"verified",state.Phase);
        if (lostPackage) Assert.Null(Open().Status(node));
        else Assert.Equal(state,Open().Status(node));

        var newer=policy with { Version=2,TimeoutSeconds=22 };
        store.Publish(node,newer,clock.Now);
        SignedRelease Issue(ReleaseManifest m)
        {
            var data=JsonSerializer.SerializeToUtf8Bytes(m,Wire.Options);
            return new(data,Sign(data),Sign(body));
        }
        var upcoming=Issue(manifest with { Version=next,PolicyDigest=ReleaseQuery.Digest(newer) });
        var nextWave=Reopen(next);
        foreach (var (id,group) in roster.Where(r=>r.Key!=node).OrderBy(r=>r.Value))
            Assert.True(nextWave.Report(id,new(next,next,group,start,"verified")));
        feed.Load(upcoming,body);
        Feed().Load(upcoming,body); // reconstruct the index without in-memory state
        feed.Load(upcoming,body); // re-open both journals from disk
        Assert.Throws<InvalidDataException>(()=>Feed().Load(release,body));
        Assert.Throws<InvalidDataException>(()=>Feed().Load(Issue(manifest with { Version=next }),body));
        Assert.Throws<InvalidDataException>(()=>Feed().Load(upcoming with { MetadataSignature=[] },body));
        var untouched=File.ReadAllBytes(nextFile);
        var history=File.ReadAllBytes(index);
        routes=Routes();
        Assert.Equal(Relay.Standby,routes.Selected);
        Assert.Equal(state,await Cycle().AtBoundary(active,ct));
        Assert.Equal(state,await Cycle().AtBoundary(active,ct));
        Assert.Equal(policy,local.Current()!.Policy);
        var resumed=new DeliveryCycle(Home,node,start,start,routes,clock);
        clock.Now+=DeliveryCycle.Cadence;
        await resumed.Tick(null,ct);
        Assert.Equal(newer,Checkpoint.Current<Proposal>(Home.PathFor("proposal"))!.Config);
        Assert.Equal(ApplyResult.Applied,local.Apply(newer,new Settings(),clock.Now));
        clock.Now+=DeliveryCycle.Cadence;
        await resumed.Tick(null,ct);
        async Task<SignedRelease?> Offer(string hash)=>(await standby.Poll(
            new(node,Guid.NewGuid(),hash,null,clock.Now.AddSeconds(30)),device,ct)).Offer;
        Assert.Null(await Offer(digest));
        Assert.Equal(upcoming.Metadata,(await Offer(ReleaseQuery.Digest(newer)))!.Metadata);
        async Task<ReleaseReply> Submit(UpdateState value)=>await standby.Poll(
            new(node,Guid.NewGuid(),null,value,clock.Now.AddSeconds(30)),device,ct);
        Assert.Equal(state,(await Submit(state)).Accepted);
        foreach (var conflict in new[]{state with { AtUtc=state.AtUtc.AddSeconds(1) },
            state with { ManifestId=FieldArchive.Digest(upcoming.Metadata) },
            state with { Target=next,Current=next }})
            Assert.Equal(HttpStatusCode.Conflict,
                (await Assert.ThrowsAsync<HttpRequestException>(()=>Submit(conflict))).StatusCode);
        Assert.Equal(state,Open().Status(node));
        Assert.Null(Reopen(next).Status(node));
        Assert.Equal(ReleaseGroup.Stable,Reopen(next).Open);
        Assert.Equal(untouched,File.ReadAllBytes(nextFile));
        Assert.Equal(history,File.ReadAllBytes(index));
        Assert.Equal(newer,store.Find(node)!.Config);
        Assert.Throws<InvalidDataException>(()=>Worker().Verify(release,current,ReleaseGroup.Stable,digest));
        var head=Path.Combine(folder,"worker","update.state");
        Checkpoint.SaveStrict(head,state with { Phase="starting" });
        await Assert.ThrowsAsync<InvalidDataException>(()=>Cycle().AtBoundary(active,ct));
        Checkpoint.SaveStrict(head,state);
        File.WriteAllText(Home.PathFor("release-receipt"),"{}");
        await Assert.ThrowsAsync<InvalidDataException>(()=>Cycle().AtBoundary(active,ct));
        Assert.Equal(new Relay?[]{lostPackage?Relay.Standby:Relay.Primary,Relay.Standby},reports);
        Assert.Equal((lostPackage?2:1,1,interrupt?1:0),(downloads,host.Inner.Starts,host.Inner.Restores));
        Assert.Equal(newer,local.Current()!.Policy);
        Assert.Equal(ApplyResult.Rejected,local.Apply(policy,new Settings(),clock.Now));
        Assert.Equal(HttpStatusCode.NotFound,(await Assert.ThrowsAsync<HttpRequestException>(()=>
            standby.Package(new(node,state.ManifestId!,clock.Now.AddSeconds(30)),device,ct))).StatusCode);
        Assert.Equal(original.Body,queue.Read(Assert.Single(queue.Parts())).Body);
        queue.Acknowledge(original,await routes.Push(original,ct));
        Assert.Empty(queue.Parts());
        Assert.Single(store.List(node));
        await app.StopAsync(ct);
        File.WriteAllText(index,"{}");
        Assert.Throws<InvalidDataException>(()=>Feed().Load(upcoming,body));
    }
}
