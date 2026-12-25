using System.Net;
using System.Net.Security;
using System.Runtime.Versioning;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed partial class DeliveryTests
{
    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task RelayRotationReopensAfterLostCommitAndCancelsOnlyBeforeActivation()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct=limit.Token;
        using var lab=new RelayRotationLab(folder);
        var monitor=new RelayMonitor(Path.Combine(folder,"monitor"),TimeProvider.System);
        using var sink=new System.Net.Sockets.TcpListener(IPAddress.Loopback,0);
        sink.Start();
        RelayRotationLab.PathHost Open(X509Certificate2? certificate=null)=>
            new(lab,Relay.Primary,(IPEndPoint)sink.LocalEndpoint,monitor,ct,certificate);
        X509Certificate2 leaf;
        RelayPermit decision;
        await using (var first=Open())
        {
            await first.Ready(1);
            leaf=first.Leaf;
            var next=lab.Client(Relay.Primary,2);
            using var approved=X509CertificateLoader.LoadCertificate(next.RawData);
            first.Remote.Stage(approved,2);
            first.Local.Stage(next,2);
            decision=first.Local.Read().Staged!;
            await using var lost=await first.Private.Open(ct,next);
            await lost.WriteAsync(new byte[]{4},ct);
            while (first.Remote.Read().Active!=decision) await Task.Delay(20,ct);
        }
        await using var resumed=Open(leaf);
        Assert.Equal(1,resumed.Local.Read().Active.Generation);
        Assert.Equal(decision,resumed.Local.Read().Staged);
        Assert.Equal(decision,resumed.Remote.Read().Active);
        Assert.Throws<InvalidDataException>(()=>resumed.Remote.CancelStage(decision));
        await resumed.Denied(resumed.Initial);
        var nextLink=resumed.Link(resumed.Local,lab.Reload(decision));
        Assert.True(await nextLink.Reconcile(ct));
        resumed.Start(nextLink);
        await nextLink.FirstAttachment.WaitAsync(ct);
        await resumed.Ready(2);
        var third=lab.Client(Relay.Primary,3);
        using var pin=X509CertificateLoader.LoadCertificate(third.RawData);
        resumed.Remote.Stage(pin,3);
        resumed.Local.Stage(third,3);
        var aborted=resumed.Local.Read().Staged!;
        await using var delayed=await resumed.Private.Open(ct,third);
        resumed.Remote.CancelStage(aborted);
        resumed.Local.CancelStage(aborted);
        try
        {
            await delayed.WriteAsync(new byte[]{4},ct);
            Assert.Equal(0,await delayed.ReadAsync(new byte[1],ct));
        }
        catch (IOException) { }
        await resumed.Denied(third);
        Assert.True(await nextLink.Reconcile(ct));
        Assert.Equal(decision,resumed.Remote.Read().Active);
        Assert.Throws<InvalidDataException>(()=>resumed.Local.Stage(resumed.Initial,1));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task RelayRotationTlsRequiresNameChainAndBothOriginPins()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct=limit.Token;
        using var lab=new RelayRotationLab(folder);
        var monitor=new RelayMonitor(Path.Combine(folder,"monitor"),TimeProvider.System);
        using var sink=new System.Net.Sockets.TcpListener(IPAddress.Loopback,0);
        sink.Start();
        await using var a=new RelayRotationLab.PathHost(lab,Relay.Primary,(IPEndPoint)sink.LocalEndpoint,monitor,ct);
        Assert.True(await a.Link(a.Local,a.Initial).Reconcile(ct));
        await a.Ready(1);
        var previous=a.Leaf;
        var after=lab.Issue();
        async Task Public()
        {
            await using var tls=await a.Public.Open(ct);
            Assert.True(tls.IsAuthenticated);
        }
        var assigned=a.Link(a.Local,a.Initial);
        async Task Private()=>Assert.True(await assigned.Reconcile(ct));
        async Task RejectBoth()
        {
            await Assert.ThrowsAnyAsync<AuthenticationException>(Public);
            await Assert.ThrowsAnyAsync<AuthenticationException>(Private);
        }
        await Public();
        await Private();
        a.Leaf=after;
        await RejectBoth(); // valid name, valid chain, no approved second pin
        foreach (var bad in new[]{lab.Issue(wrongName:true),lab.Issue(issuer:lab.Authority())})
        {
            a.PublicPins.Stage(bad);
            a.PrivatePins.Stage(bad);
            a.Leaf=bad;
            await RejectBoth();
            Assert.Throws<InvalidDataException>(()=>a.PrivatePins.Complete(bad));
            a.PublicPins.Cancel(bad);
            a.PrivatePins.Cancel(bad);
        }
        a.Leaf=previous;
        a.PublicPins.Stage(after);
        a.PrivatePins.Stage(after);
        await Public();
        await Private();
        Assert.Throws<InvalidDataException>(()=>a.PublicPins.Complete(after));
        a.Leaf=after;
        await Public();
        await Private();
        a.PublicPins.Complete(after);
        a.PrivatePins.Complete(after);
        a.Leaf=previous;
        await RejectBoth();
        a.Leaf=after;
        await Public();
        await Private();
    }

    [Fact]
    public async Task RelayRotationPreservesExistingTunnelsAndOneArchiveReceipt()
    {
        if (OperatingSystem.IsWindows()) await RotateRelays();
    }

    [SupportedOSPlatform("windows")]
    async Task RotateRelays()
    {
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct=limit.Token;
        using var lab=new RelayRotationLab(folder);
        using var centre=TemporaryLeaf();
        var monitor=new RelayMonitor(Path.Combine(folder,"routes"),TimeProvider.System);
        using var store=new Store(Hub,isCentre:true) {Routes=monitor};
        var token=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        File.WriteAllText(Path.Combine(Hub,node.ToString("N")+".sha256"),FieldArchive.Digest(Encoding.ASCII.GetBytes(token)));
        var builder=WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k=>k.Listen(IPAddress.Loopback,0,o=>o.UseHttps(centre)));
        await using var app=builder.Build();
        var connections=new List<(Relay? Route,string Id)>();
        int uploads=0;
        app.Use(async (HttpContext context,RequestDelegate next)=>
        {
            connections.Add((monitor.Via(context),context.Connection.Id));
            if (HttpMethods.IsPut(context.Request.Method) && Interlocked.Increment(ref uploads)==1)
            {
                var output=context.Response.Body;
                using var discard=new MemoryStream();
                context.Response.Body=discard;
                try { await next(context); }
                finally { context.Response.Body=output; }
                context.Abort(); // real Store.Put has committed, receipt did not arrive
                return;
            }
            await next(context);
        });
        Endpoint.Configure(app,store,TimeProvider.System);
        await app.StartAsync(ct);
        var url=new Uri(Assert.Single(app.Urls));
        var local=new IPEndPoint(IPAddress.Loopback,url.Port);
        string pin=Path.Combine(folder,$"{url.Host}-{url.Port}.cer");
        File.WriteAllBytes(pin,centre.RawData);
        Exchange Via(RelayRotationLab.PathHost site)=>new(url,node,()=>true,()=>token,
            OpaqueBridge.Through(url,folder,site.Public.Connect));
        async Task<string> Ping(Exchange channel,Relay expected)
        {
            var beat=new Heartbeat(node,Guid.NewGuid(),DateTimeOffset.UtcNow,null,0,null,"observing");
            Assert.Equal(beat.Beat,(await channel.Beat(beat,ct)).Centre?.Beat);
            Assert.Equal(expected,connections[^1].Route);
            return connections[^1].Id;
        }
        try
        {
            await using var a=new RelayRotationLab.PathHost(lab,Relay.Primary,local,monitor,ct);
            await using var b=new RelayRotationLab.PathHost(lab,Relay.Standby,local,monitor,ct);
            Assert.True(await a.Link(a.Local,a.Initial).Reconcile(ct));
            await a.Ready(1);
            await b.Ready(1);
            await a.Denied(b.Initial);
            await b.Denied(a.Initial);
            using var primary=Via(a);
            using var standby=Via(b);
            string first=await Ping(primary,Relay.Primary);
            string second=await Ping(standby,Relay.Standby);
            await a.Ready(1);
            await b.Ready(1);

            var wrong=lab.Issue(RelayAdmission.Name(Guid.NewGuid(),Relay.Primary,2));
            Assert.Throws<InvalidDataException>(()=>a.Local.Stage(wrong,2));
            var candidate=lab.Client(Relay.Primary,2);
            using var approved=X509CertificateLoader.LoadCertificate(candidate.RawData);
            Assert.Throws<InvalidDataException>(()=>b.Remote.Stage(approved,2));
            await a.Denied(candidate);
            a.Local.Stage(candidate,2);
            a.Remote.Stage(approved,2);
            var proposed=a.Link(a.Local,candidate);
            Assert.False(await proposed.Reconcile(ct));
            Assert.True(await a.Link(a.Local,a.Initial).Reconcile(ct));
            using (var during=Via(a)) Assert.NotEqual(first,await Ping(during,Relay.Primary));
            await a.Ready(1);
            // The old TLS handshake is complete but the attach has not arrived yet.
            await using var delayed=await a.Private.Open(ct,a.Initial);
            await using (var lost=await a.Private.Open(ct,candidate))
            {
                await lost.WriteAsync(new byte[]{4},ct);
                while (a.Remote.Read().Active.Generation==1) await Task.Delay(20,ct);
                // Close before reading the ACK. Local book still has a pending key.
            }
            Assert.Equal(1,a.Local.Read().Active.Generation);
            Assert.Equal(first,await Ping(primary,Relay.Primary));
            Assert.Equal(second,await Ping(standby,Relay.Standby));
            try
            {
                await delayed.WriteAsync(new byte[]{4},ct);
                Assert.Equal(0,await delayed.ReadAsync(new byte[1],ct));
            }
            catch (IOException) { }
            await a.Denied(a.Initial);
            var reopened=lab.Book(Relay.Primary,false);
            var staged=reopened.Read().Staged!;
            var restored=a.Link(reopened,lab.Reload(staged));
            Assert.True(await restored.Reconcile(ct));
            Assert.Equal(staged,lab.Book(Relay.Primary,true).Read().Active);
            Assert.Equal(staged,reopened.Read().Active);
            Assert.Null(reopened.Read().Staged);
            Assert.True(restored.Enabled());
            a.Start(restored);
            await restored.FirstAttachment.WaitAsync(ct);
            await a.Ready(2);
            using (var fresh=Via(a)) Assert.NotEqual(first,await Ping(fresh,Relay.Primary));
            Assert.Equal(second,await Ping(standby,Relay.Standby));

            // Confirm the logical HTTPS origin even with an authenticated relay.
            File.WriteAllBytes(pin,TemporaryWrongPin());
            using (var bad=Via(b))
            {
                var ex=await Assert.ThrowsAsync<HttpRequestException>(()=>Ping(bad,Relay.Standby));
                Assert.Equal(HttpRequestError.SecureConnectionError,ex.HttpRequestError);
            }
            File.WriteAllBytes(pin,centre.RawData);
            await b.Ready(1);
            Assert.Equal(second,await Ping(standby,Relay.Standby));
            await a.Ready(2);
            var queue=await Queue();
            var packet=queue.Read(Assert.Single(queue.Parts()));
            using var sendA=Via(a);
            using var sendB=Via(b);
            var routed=new RoutedExchange(sendA,sendB,TimeProvider.System);
            var seal=new Seal(node,Guid.NewGuid(),start);
            Checkpoint.Replace(Home.PathFor("sealed"),System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(seal,Json.Options));
            var cycle=new DeliveryCycle(Home,node,start,start,routed,TimeProvider.System);
            await Assert.ThrowsAnyAsync<HttpRequestException>(()=>cycle.Drain(ct));
            Assert.Equal(Relay.Standby,routed.Selected);
            var committed=Assert.Single(store.List(node));
            Assert.Equal(Relay.Primary,connections[^1].Route);
            var reopenedQueue=new Outbox(Home,node,start);
            var retry=reopenedQueue.Read(Assert.Single(reopenedQueue.Parts()));
            Assert.Equal(packet.Part,retry.Part);
            Assert.Equal(packet.Sha256,retry.Sha256);
            await new DeliveryCycle(Home,node,start,start,routed,TimeProvider.System).Drain(ct);
            var receipt=Assert.Single(Directory.EnumerateFiles(Home.Root,"*.ack",SearchOption.AllDirectories));
            var ack=Wire.Decode<StorageReceipt>(File.ReadAllBytes(receipt));
            Assert.Equal(Relay.Standby,connections[^1].Route);
            Assert.Equal(committed,ack);
            Assert.Equal(ack,Assert.Single(store.List(node)));
            Assert.NotNull(routed.FirstStandbyArchive);
            Assert.Empty(queue.Parts());
            await cycle.Drain(ct);
            Assert.Equal(2,uploads);

            // Rotate the other route separately with a normal acknowledgement.
            var replacement=lab.Client(Relay.Standby,2);
            using var publicB=X509CertificateLoader.LoadCertificate(replacement.RawData);
            b.Local.Stage(replacement,2);
            b.Remote.Stage(publicB,2);
            b.Start(b.Link(b.Local,replacement));
            await b.Ready(2);
            await b.Denied(b.Initial);
            await a.Denied(replacement);
            Assert.Equal(second,await Ping(standby,Relay.Standby));
            Assert.Equal(first,await Ping(primary,Relay.Primary));
            using var freshB=Via(b);
            Assert.NotEqual(second,await Ping(freshB,Relay.Standby));
        }
        finally { await app.StopAsync(); }

        static byte[] TemporaryWrongPin()
        {
            using var wrong=TemporaryLeaf();
            return wrong.RawData;
        }
    }
}
