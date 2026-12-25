using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed partial class DeliveryTests
{
    static X509Certificate2 TemporaryLeaf()
    {
        using var key=RSA.Create(2048);
        var req=new CertificateRequest("CN=localhost",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        var names=new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        req.CertificateExtensions.Add(names.Build());
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") },false));
        using var tmp=req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddMinutes(10));
        var pfx=tmp.Export(X509ContentType.Pfx);
        try { return X509CertificateLoader.LoadPkcs12(pfx,null,X509KeyStorageFlags.UserKeySet); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    [Fact]
    public async Task HotStandbyAndDeviceLifecycleOverDoubleTls()
    {
        if (OperatingSystem.IsWindows()) await ExerciseRelays();
    }

    [SupportedOSPlatform("windows")]
    async Task ExerciseRelays()
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct=timeout.Token;
        using var l=new ProfileLab();
        using var vault=new ProfileVault(folder,Guid.NewGuid());
        var recipient=Guid.NewGuid();
        Enrollment Join(bool accepted=true) => vault.Enroll(node,recipient,1,l.Now,accepted,true,true,false);
        Assert.Throws<UnauthorizedAccessException>(()=>Join(false));
        var approved=Join();
        l.ExpectRecipient(approved);
        Assert.Equal(approved,Join());
        Assert.Throws<InvalidDataException>(()=>vault.Enroll(node,Guid.NewGuid(),1,l.Now,true,true,true,false));
        using var centre=TemporaryLeaf();
        using var outer=TemporaryLeaf();
        var builder=WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k=>k.Listen(IPAddress.Loopback,0,o=>o.UseHttps(centre)));
        await using var app=builder.Build();
        var monitor=new RelayMonitor(Path.Combine(folder,"monitor"),l);
        using var store=new Store(Hub,isCentre:true){ Profiles=l.Centre, Routes=monitor };
        ProfileEndpoint.Configure(app,l.Centre,recipient,e=>e==approved);
        Endpoint.Configure(app,store,l);
        await app.StartAsync(ct);
        var url=new Uri(Assert.Single(app.Urls));
        void Pin(Uri service,X509Certificate2 leaf) =>
            File.WriteAllBytes(Path.Combine(folder,$"{service.Host}-{service.Port}.cer"),leaf.RawData);
        Pin(url,centre);
        var local=new IPEndPoint(IPAddress.Loopback,url.Port);

        using var primary=new TcpListener(IPAddress.Loopback,0);
        using var backup=new TcpListener(IPAddress.Loopback,0);
        var running=new List<Task>();
        var paths=new List<(RelayHost Host,RelayTransport Dial)>();
        foreach (var socket in new[]{primary,backup})
        {
            socket.Start();
            var origin=new Uri($"https://{socket.LocalEndpoint}");
            Pin(origin,outer);
            var secret=RandomNumberGenerator.GetBytes(32);
            var host=new RelayHost(outer,SHA256.HashData(secret));
            var dial=new RelayTransport(origin,folder);
            paths.Add((host,dial));
            running.Add(host.Serve(socket,ct));
            var route=socket==primary?Relay.Primary:Relay.Standby;
            running.Add(new OutboundCollector(dial,()=>secret.ToArray(),
                (s,t)=>monitor.Forward(route,s,local,t),TimeSpan.FromSeconds(1)).Run(ct));
        }
        async Task Ready()
        {
            while (paths.Any(p=>!p.Host.Available)) await Task.Delay(20,ct);
        }
        ProfileChannel ChannelAt(int i,Func<byte[]>? proof=null) => new(url,folder,paths[i].Dial.Connect,
            approved.Registration,proof??vault.Proof,()=>true,ct);
        Exchange DeliveryAt(int i) => new(url,node,()=>true,vault.DeliveryToken,
            OpaqueBridge.Through(url,folder,paths[i].Dial.Connect)){ ProfilesEnabled=true };
        try
        {
            await Ready();
            Pin(url,outer);
            using (var impostor=ChannelAt(0))
            {
                var failure=Assert.Throws<HttpRequestException>(()=>impostor.Register(approved));
                Assert.Equal(HttpRequestError.SecureConnectionError,failure.HttpRequestError);
                Assert.Null(l.Centre.AuthorizeDelivery(node,"Bearer "+vault.DeliveryToken()));
            }
            Pin(url,centre);
            await Ready();
            using var first=ChannelAt(0);
            using var other=ChannelAt(1);
            Assert.Equal(HttpStatusCode.Forbidden,
                Assert.Throws<HttpRequestException>(()=>first.Register(approved with { Xray=true })).StatusCode);
            Assert.True(first.Register(approved));
            Assert.True(other.Register(approved));
            var slot=new Assignment(approved.Registration,1,Method.Awg);
            Grant? Maintain(Assignment s) => l.Centre.Maintain(s,l.Checks,TimeSpan.FromHours(2),
                TimeSpan.FromMinutes(15),TimeSpan.FromMinutes(5));
            Assert.Null(Maintain(slot with { Protocol=Method.Xray }));
            var order=Assert.IsType<Grant>(Maintain(slot));
            var offer=first.Offer(Method.Awg,1);
            Assert.Equal(order,offer.Grant);
            var agent=new ProfileAgent(approved.Registration,vault,()=>l.Checks,l);
            await Ready();
            using var direct=DeliveryAt(0);
            using var reserve=DeliveryAt(1);
            var bootstrap=new ExternalCycle(new RoutedExchange(direct,reserve,l),approved,1,
                r=>r==Relay.Primary?first:other,()=>l.Checks.Accepted && !l.Checks.Paused,
                _=>l.Checks,vault,l,t=>paths[0].Dial.Check(url,folder,l,t));
            async Task Beat()
            {
                var b=new Heartbeat(node,Guid.NewGuid(),l.Now,null,0,null,"observing");
                var (reply,fresh)=await bootstrap.BeatWithCapabilities(b,ct);
                Assert.Equal(b.Beat,reply.Centre?.Beat);
                Assert.True(fresh);
                l.Now+=DeliveryCycle.Cadence;
            }
            Assert.False(agent.Synchronize(slot,null,other));
            await Beat();
            Assert.Equal("synchronized",Assert.Single(bootstrap.Reconcile()).Value);
            Assert.True(agent.Usable(order));
            Assert.Equal("ready",first.Offer(Method.Awg,1,offer.Status).Status.Gate);
            Assert.Equal(1,l.Creates);
            var old=vault.DeliveryToken();
            await Ready();
            using var wrong=ChannelAt(0,()=>Convert.FromHexString(old));
            Assert.Equal(HttpStatusCode.Forbidden,Assert.Throws<HttpRequestException>(()=>wrong.Fetch(order)).StatusCode);
            Assert.False(store.Authorized(null,"Bearer "+old,true));
            Assert.False(store.Authorized(node,"Bearer "+Convert.ToHexString(vault.Proof())));
            Assert.True(store.Authorized(node,"Bearer "+old));
            Assert.True(vault.Rotate(other));
            Assert.False(store.Authorized(node,"Bearer "+old));
            l.Now+=DeliveryCycle.Cadence; // the earlier bootstrap visit is now stale
            await Ready();
            await monitor.Check(paths[0].Dial,paths[1].Dial,url,folder,ct);
            var view=monitor.View();
            Assert.True(view.Primary.Last?.CentreReady);
            Assert.True(view.Standby.Last?.CentreReady);
            Assert.Equal(0,view.Primary.Users+view.Standby.Users);
            var queue=await Queue();
            var packet=queue.Read(Assert.Single(queue.Parts()));
            foreach (var i in new[]{0,1})
            {
                await Ready();
                using var exchange=DeliveryAt(i);
                var beat=new Heartbeat(node,Guid.NewGuid(),l.Now,null,0,null,"observing");
                Assert.Equal(beat.Beat,(await exchange.Beat(beat,ct)).Centre?.Beat);
                var ack=await exchange.Push(packet,ct);
                Assert.Equal(ack,Assert.Single(store.List(node)));
                if (i==1) queue.Acknowledge(packet,ack);
                l.Now+=DeliveryCycle.Cadence;
            }
            Assert.Empty(queue.Parts());
            Assert.Equal(1,monitor.View().Standby.Users);
            Assert.NotNull(monitor.View().Incident.Archive);
            // Break only this observer's primary connector, leaving both relays live.
            bool broken=true;
            using var primaryExchange=new Exchange(url,node,()=>true,vault.DeliveryToken,
                OpaqueBridge.Through(url,folder,t=>broken?throw new IOException():paths[0].Dial.Connect(t)))
                { ProfilesEnabled=true };
            using var standbyExchange=DeliveryAt(1);
            var routes=new RoutedExchange(primaryExchange,standbyExchange,l);
            var automatic=new ExternalCycle(routes,approved,1,r=>r==Relay.Primary?first:other,()=>true,
                _=>l.Checks,vault,l,t=>broken?throw new IOException():paths[0].Dial.Check(url,folder,l,t));
            var cycle=new DeliveryCycle(Home,node,start,start,automatic,l);
            var ticks=0;
            async Task Send()
            {
                ticks++;
                var delivered=await cycle.Tick(null,ct);
                Assert.True(delivered.Sent);
                Assert.False((await cycle.Tick(null,ct)).Sent);
                var flight=Checkpoint.Current<Flight>(Home.PathFor("flight"))!;
                Assert.Equal(ticks,flight.Recent.Length);
                Assert.Equal(flight.Recent[^1].Beat,store.Find(node)!.Last.Beat);
                var contact=new ContactClock(Home,node,start).Load();
                Assert.Equal(flight.Recent[^1].Beat,contact.FreshArchiveBeat);
                Assert.True(contact.AcceptsAwg(start));
                Assert.NotNull(routes.ProfileNotice);
            }
            await Assert.ThrowsAsync<HttpRequestException>(Send);
            Assert.Equal(Relay.Standby,routes.Selected);
            Assert.False((await cycle.Tick(null,ct)).Sent);
            Assert.Null(new ContactClock(Home,node,start).Load().LastReceipt);
            Assert.Single(Checkpoint.Current<Flight>(Home.PathFor("flight"))!.Recent);
            Assert.Null(routes.FirstStandbyAttempt);
            l.Now+=DeliveryCycle.Cadence;
            await Ready();
            await Send();
            Assert.Equal(routes.FirstFailure,monitor.View().Incident.Failure);
            Assert.Equal(routes.FirstStandbyAttempt,monitor.View().Incident.Attempt);
            broken=false;
            for (var n=0;n<2;n++)
            {
                l.Now+=DeliveryCycle.Cadence;
                await Ready();
                await Send();
                Assert.Equal(n==0?Relay.Standby:Relay.Primary,routes.Selected);
            }
            Assert.Equal(1,monitor.View().Primary.Users);
            Assert.Equal(0,monitor.View().Standby.Users);
            l.Now=order.UntilUtc-TimeSpan.FromMinutes(10);
            var renewal=Assert.IsType<Grant>(Maintain(slot));
            await Ready();
            await Beat();
            l.Checks=l.Checks with { Paused=true };
            Assert.Empty(bootstrap.Reconcile());
            l.Checks=l.Checks with { Paused=false };
            Assert.Equal("synchronized",Assert.Single(bootstrap.Reconcile()).Value);
            Assert.True(agent.Usable(renewal));
            Assert.False(agent.Usable(order));
            Assert.True(l.Centre.Revoke(slot,2));
            var revoke=other.Offer(Method.Awg,1);
            Assert.Null(revoke.Grant);
            await Beat();
            Assert.Equal("synchronized",Assert.Single(bootstrap.Reconcile()).Value);
            Assert.False(agent.Usable(renewal));
            Assert.Equal("erased",other.Offer(Method.Awg,1).Status.Agent);
            Assert.True(first.Withdraw());
            Assert.True(other.Withdraw());
            Assert.False(store.Authorized(node,"Bearer "+vault.DeliveryToken()));
            Assert.Equal(HttpStatusCode.Forbidden,
                Assert.Throws<HttpRequestException>(()=>other.Offer(Method.Awg,1)).StatusCode);
            vault.Withdraw();
            Assert.Throws<UnauthorizedAccessException>(()=>Join());
        }
        finally
        {
            await timeout.CancelAsync();
            await Task.WhenAll(running).WaitAsync(TimeSpan.FromSeconds(5));
            await app.StopAsync();
        }
    }
}
