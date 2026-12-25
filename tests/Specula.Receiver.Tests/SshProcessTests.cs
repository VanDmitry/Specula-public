using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed partial class DeliveryTests
{
    internal sealed class PairTheory : TheoryAttribute
    {
        public PairTheory()
        {
            if (Environment.GetEnvironmentVariable("SPECULA_U07_LAB")!="1" || !OperatingSystem.IsWindows())
                Skip="Requires isolated responder package on Windows";
        }
    }

    internal sealed class SshWorker : IDisposable
    {
        readonly Process child;
        internal Stream Output=>child.StandardOutput.BaseStream;
        internal Stream Input=>child.StandardInput.BaseStream;
        internal SshWorker(string script)
        {
            var root=Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"../../../../.."));
            if (script is not ("responder" or "paired") ||
                !Directory.Exists(Path.Combine(root,".build/u07-deps"))) throw new InvalidDataException();
            child=Process.Start(new ProcessStartInfo("python")
            {
                UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,
                RedirectStandardOutput=true,WorkingDirectory=root,
                ArgumentList={"-I","-S","-B",$"tools/c6/u07/{script}.py"}
            })??throw new IOException();
        }
        internal void End()
        {
            if (!child.HasExited) child.StandardInput.Close();
            Assert.True(child.WaitForExit(6000));
            Assert.Equal(0,child.ExitCode);
        }
        public void Dispose()
        {
            if (!child.HasExited) { child.Kill(true); child.WaitForExit(); }
            child.Dispose();
        }
    }

    [SupportedOSPlatform("windows")]
    internal async Task RunIndependentLoss(int offline,Xunit.Abstractions.ITestOutputHelper output)
    {
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct=limit.Token;
        SshSource[] sources=[new(1,"vad",3,1),new(2,"control",3,2)];
        string[] tokens=[Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
            Convert.ToHexString(RandomNumberGenerator.GetBytes(32))];
        SshInbox.Sender Identity(int i)=>new(sources[i],FieldArchive.Digest(Encoding.ASCII.GetBytes(tokens[i])));
        var allowed=true;
        var path=Path.Combine(folder,"inbox");
        using var inbox=new SshInbox(path,Identity(0),Identity(1),_=>allowed,historyLimit:5);
        using var leaf=TemporaryLeaf();
        var builder=WebApplication.CreateSlimBuilder();
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k=>k.Listen(IPAddress.Loopback,0,o=>o.UseHttps(leaf)));
        await using var app=builder.Build();
        var monitor=new RelayMonitor(Path.Combine(folder,"monitor"),TimeProvider.System);
        using var store=new Store(Hub,isCentre:true){Routes=monitor};
        Endpoint.ConfigureRelay(app,store,evidence:inbox);
        await app.StartAsync(ct);
        var url=new Uri(app.Urls.Single());
        File.WriteAllBytes(Path.Combine(folder,$"{url.Host}-{url.Port}.cer"),leaf.RawData);
        using var lab=new RelayRotationLab(folder);
        var service=new IPEndPoint(IPAddress.Loopback,url.Port);
        await using var primary=new RelayRotationLab.PathHost(lab,Relay.Primary,service,monitor,ct);
        await using var backup=new RelayRotationLab.PathHost(lab,Relay.Standby,service,monitor,ct);
        await primary.Ready(1);
        await backup.Ready(1);
        var spool=Path.Combine(folder,"outgoing");
        using var qa=new SshReports(spool,sources[0]);
        using var qb=new SshReports(spool,sources[1]);
        SshReports[] queues=[qa,qb];
        // The second listener needs the port assigned to the first. Start it
        // only after that port is known, retaining the deadline for each frame.
        using var a=new SshWorker("responder");
        var left=new SshResponderFeed(a.Output,a.Input,sources[0],qa);
        async Task<SshResponderFeed.Ready> Launch(SshResponderFeed feed,int port)
        {
            var elapsed=Stopwatch.StartNew();
            try { return await feed.Begin(port,1,null,ct); }
            finally { output.WriteLine($"Feed startup {elapsed.ElapsedMilliseconds} ms"); }
        }
        var first=await Launch(left,0);
        using var b=new SshWorker("responder");
        var right=new SshResponderFeed(b.Output,b.Input,sources[1],qb);
        var second=await Launch(right,first.Port);
        SshResponderFeed[] feeds=[left,right];
        Assert.False(first.Public.SequenceEqual(second.Public));

        async Task<SshPair> Pair()
        {
            using var observer=new SshWorker("paired");
            var request=new { port=first.Port,epoch=3,pins=new[]{first.Public,second.Public} };
            await observer.Input.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(request),ct);
            await observer.Input.WriteAsync("\n"u8.ToArray(),ct);
            await observer.Input.FlushAsync(ct);
            var pair=await JsonSerializer.DeserializeAsync<SshPair>(observer.Output,Wire.Options,ct);
            observer.End();
            return Assert.IsType<SshPair>(pair);
        }
        var initial=await Pair();
        Assert.Equal("both_verified",SshComparison.Pair(initial,1,3,3000));
        SshLeg Leg(SshPair pair,int i)=>i==0?pair.Vad:pair.Control;
        SshReportSender Sender(int i,RelayTransport route,int? credential=null)=>
            new(url,folder,route.Connect,sources[i],()=>tokens[credential??i]);
        var confirmed=new List<SshReport>();
        for (int i=0;i<2;i++)
        {
            var reports=inbox.For(sources[i]);
            var leg=Leg(initial,i);
            var none=reports.Assess(leg,50);
            Assert.Equal(("absent","no_coverage"),(none.Coverage,none.Link.State));
            var evidence=Assert.IsType<SshReport>(await feeds[i].Collect(false,ct));
            Assert.Null(await feeds[i].Collect(false,ct));
            confirmed.Add(evidence);
            Assert.Equal(leg.Tag,evidence.Event?.Tag);
            var early=(await feeds[i].Collect(true,ct))!;
            Assert.True(early.Coverage!.Queued>0);
            using var direct=Sender(i,primary.Public);
            using var reserve=Sender(i,backup.Public);
            using var wrong=Sender(i,primary.Public,1-i);
            Assert.Equal(HttpStatusCode.Forbidden,
                (await Assert.ThrowsAsync<HttpRequestException>(()=>wrong.Send(evidence,ct))).StatusCode);
            allowed=false;
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await Assert.ThrowsAsync<HttpRequestException>(()=>direct.Send(evidence,ct))).StatusCode);
            allowed=true;
            queues[i].Acknowledge(await direct.Send(early,ct));
            var partial=reports.Assess(leg,50);
            Assert.Equal(("partial","no_coverage"),(partial.Coverage,partial.Link.State));
            await direct.Send(evidence,ct); // Lose the response before the spool commits.
            Assert.Equal(EvidenceDelivery.Confirmed,await reserve.DeliverOne(queues[i],ct));
            var complete=(await feeds[i].Collect(true,ct))!;
            Assert.Equal(0,complete.Coverage!.Queued);
            Assert.Equal(EvidenceDelivery.Confirmed,await reserve.DeliverOne(queues[i],ct));
            var linked=reports.Assess(leg,50,previous:partial.Link);
            Assert.Equal(("complete","both_confirmed",2),(linked.Coverage,linked.Link.State,linked.Link.Revision));
            Assert.False(linked.IngressObserved);
            Assert.Equal("ambiguous",reports.Assess(leg,50,2).Link.State);
            Assert.Single(reports.Pending(),x=>x.Event!=null);
        }
        var key=new SshRoundKey(node,session,Guid.NewGuid());
        var now=DateTimeOffset.UtcNow;
        SshInventoryTarget Target(int i)=>new(sources[i],new(i+1,i+1,i+1,i+1,first.Port,4,1,"system",null,false));
        var catalog=new SshInventory(new(3,1,2,now.AddMinutes(-1),now.AddMinutes(1)),Target(0),Target(1));
        var row=new SshClientRound(key,"external",catalog,new(key,Guid.NewGuid(),initial));
        var review=await inbox.ReviewAsync(new SshAttemptIndex(1,true,[row]),key,
            new(key,Method.Awg,3,1),new(key,Method.Xray,3,3),now,TimeSpan.FromMinutes(1),50,3000,1000,cancel:ct);
        Assert.Equal("both_verified",review.Comparison);
        Assert.True(review.AwgMatches);
        Assert.False(review.XrayMatches);
        foreach (var side in new[]{review.Vad,review.Control})
        {
            Assert.Equal("ready",side.Health.State);
            Assert.Equal("both_confirmed",side.Evidence!.Link.State);
            Assert.Equal("complete",side.Evidence.Coverage);
        }
        (offline==0?a:b).End();
        var remaining=1-offline;
        var degraded=await Pair();
        Assert.Equal(offline==0?"vad_only_failed":"control_only_failed",SshComparison.Pair(degraded,1,3,3000));
        var unavailable=inbox.For(sources[offline]).Assess(Leg(degraded,offline),50);
        Assert.Equal(("absent","unknown"),(unavailable.Coverage,unavailable.Link.State));
        using var live=Sender(remaining,backup.Public);
        Assert.NotNull(await feeds[remaining].Collect(false,ct));
        Assert.Equal(EvidenceDelivery.Confirmed,await live.DeliverOne(queues[remaining],ct));
        Assert.NotNull(await feeds[remaining].Collect(true,ct));
        Assert.Equal(EvidenceDelivery.Confirmed,await live.DeliverOne(queues[remaining],ct));
        var active=inbox.For(sources[remaining]);
        Assert.Equal("both_confirmed",active.Assess(Leg(degraded,remaining),50).Link.State);
        Assert.Equal((5,5),active.Usage);
        Assert.Equal("full",active.Health(DateTimeOffset.UtcNow,TimeSpan.FromMinutes(1)).State);
        var nextKey=key with {Round=Guid.NewGuid()};
        var updated=new SshAttemptIndex(2,true,[row,new(nextKey,"external",catalog,new(nextKey,Guid.NewGuid(),degraded))]);
        review=await inbox.ReviewAsync(updated,key,new(key,Method.Awg,3,1),new(key,Method.Xray,3,3),
            DateTimeOffset.UtcNow,TimeSpan.FromMinutes(1),50,3000,1000,review,ct);
        var after=await inbox.ReviewAsync(updated,nextKey,null,null,DateTimeOffset.UtcNow,
            TimeSpan.FromMinutes(1),50,3000,1000,cancel:ct);
        var down=offline==0?after.Vad:after.Control;
        var up=offline==0?after.Control:after.Vad;
        Assert.Equal("absent",down.Evidence!.Coverage);
        Assert.Equal("unknown",down.Evidence.Link.State);
        Assert.Equal(("full","both_confirmed"),(up.Health.State,up.Evidence!.Link.State));
        var summary=SshSeriesTotals.Count([review,after]);
        var missing=offline==0?summary.Vad:summary.Control;
        Assert.Equal((2,1,1),(missing.Attempts,missing.Verified,missing.Exact));
        Assert.Equal(1,missing.Failures["tcp"]);
        var extra=(await feeds[remaining].Collect(true,ct))!;
        Assert.Equal(HttpStatusCode.TooManyRequests,
            (await Assert.ThrowsAsync<HttpRequestException>(()=>live.DeliverOne(queues[remaining],ct))).StatusCode);
        Assert.Equal(extra.Id,Assert.Single(queues[remaining].Pending()).Id);
        Assert.Equal(confirmed[remaining].Id,(await live.Send(confirmed[remaining],ct)).Id);
        Assert.Equal((3,5),inbox.For(sources[offline]).Usage);
        var collision=confirmed[remaining];
        var changed=collision with { Event=collision.Event! with { ClockErrorMs=2 } };
        Assert.Equal(HttpStatusCode.Conflict,
            (await Assert.ThrowsAsync<HttpRequestException>(()=>live.Send(changed,ct))).StatusCode);
        Assert.Equal("conflict",active.Assess(Leg(initial,remaining),50).Link.State);
        Assert.Equal("both_confirmed",active.Assess(Leg(degraded,remaining),50).Link.State);
        Assert.Equal("both_confirmed",inbox.For(sources[offline]).Assess(Leg(initial,offline),50).Link.State);
        Assert.Empty(store.Stations());
        Assert.Equal((0,0),(monitor.View().Primary.Users,monitor.View().Standby.Users));
        (offline==0?b:a).End();
        await app.StopAsync(ct);
        inbox.Dispose();
        using var reopened=new SshInbox(path,Identity(0),Identity(1),_=>true);
        var replay=Assert.Single(queues[remaining].Pending());
        queues[remaining].Acknowledge(reopened.For(sources[remaining]).Accept(sources[remaining],replay)!);
        Assert.Empty(queues[remaining].Pending());
        Assert.Equal("conflict",reopened.For(sources[remaining]).Assess(Leg(initial,remaining),50).Link.State);
        foreach (var ip in new[]{IPAddress.Loopback,IPAddress.Parse("127.0.0.2")})
        {
            using var released=new TcpListener(ip,first.Port);
            released.Start();
        }
    }
}
