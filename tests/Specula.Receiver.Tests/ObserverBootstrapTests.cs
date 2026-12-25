using System.Net;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed partial class DeliveryTests
{
    [Fact]
    [SupportedOSPlatform("windows")]
    public void ObserverBootstrapRefusalOrUnverifiedDecisionCreatesNothing()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var participant=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var issuer=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var reader=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var choice=new JoinChoice(1,Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),node,Guid.NewGuid(),
            Convert.ToBase64String(reader.ExportSubjectPublicKeyInfo()),7,start,true,true,false,false);
        var home=Path.Combine(folder,"not-installed");
        var client=new ObserverBootstrap(home,choice.Participant,choice.Recipient,participant.ExportSubjectPublicKeyInfo(),
            issuer.ExportSubjectPublicKeyInfo(),_=>throw new Exception(),_=>throw new Exception(),
            c=>c.Terms==7,new Clock(start));
        int calls=0;
        Enrollment Enroll(JoinChoice c) { calls++; throw new InvalidOperationException(); }
        foreach (var refused in new[]{choice with {Participation=false},choice with {Transfer=false},
            choice with {Recipient=Guid.NewGuid()},choice with {Participant=Guid.NewGuid()},
            choice with {Terms=9},choice with {AcceptedUtc=start.AddSeconds(1)}})
            Assert.Throws<UnauthorizedAccessException>(()=>client.Prepare(PinWire.Sign(refused,participant),reader,Enroll));
        Assert.Throws<InvalidDataException>(()=>client.Prepare(PinWire.Sign(choice,issuer),reader,Enroll));
        Assert.Throws<UnauthorizedAccessException>(()=>client.Prepare(PinWire.Sign(choice,participant),issuer,Enroll));
        Assert.Equal(0,calls);
        Assert.False(Directory.Exists(home));
        Assert.False(client.Ready);
    }

    [Theory]
    [InlineData("archive")]
    [InlineData("refused")]
    [InlineData("revoked")]
    [InlineData("expired")]
    [InlineData("withdrawn")]
    [InlineData("revoked-in-flight")]
    [SupportedOSPlatform("windows")]
    public async Task ObserverBootstrapVerifiedDecisionTwoRescuesLostAckReopenAndWithdrawal(string scenario)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct=timeout.Token;
        using var l=new ProfileLab();
        using var main=new RelayRotationLab(folder);
        using var rescue=new RelayRotationLab(Directory.CreateDirectory(Path.Combine(folder,"rescue")).FullName,main.Root);
        using var signer=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var participant=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var reader=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var pubA=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var pubB=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var centre=TemporaryLeaf();
        var c=new JoinChoice(1,Guid.NewGuid(),Guid.NewGuid(),l.First.Recipient,main.Centre,node,Guid.NewGuid(),
            Convert.ToBase64String(reader.ExportSubjectPublicKeyInfo()),7,l.Now,true,true,false,false);
        var decision=PinWire.Sign(c,participant);
        var home=Path.Combine(folder,"approved");
        static byte[] Seal(byte[] bytes)=>ProtectedData.Protect(bytes,null,DataProtectionScope.CurrentUser);
        static byte[] Open(byte[] bytes)=>ProtectedData.Unprotect(bytes,null,DataProtectionScope.CurrentUser);
        bool continuing=true;
        ObserverBootstrap Client()=>new(home,c.Participant,c.Recipient,participant.ExportSubjectPublicKeyInfo(),
            signer.ExportSubjectPublicKeyInfo(),Seal,Open,choice=>continuing && choice==c,l,main.Root);
        ObserverApprovals Registry(bool initial)=>new(Path.Combine(folder,"applications.dpapi"),c.Recipient,c.Centre,signer,
            id=>id==c.Participant?participant.ExportSubjectPublicKeyInfo():null,Seal,Open,l,l.Centre,initial);
        var approvals=Registry(true);
        var client=Client();
        int calls=0;
        Enrollment Enroll(JoinChoice choice)
        {
            calls++;
            using var storage=new ProfileVault(folder,choice.Registration);
            return storage.Enroll(choice.Node,choice.Recipient,choice.Terms,choice.AcceptedUtc,choice.Participation,
                choice.Transfer,choice.Awg,choice.Xray);
        }
        JoinRequest original=null!;
        var monitor=new RelayMonitor(Path.Combine(folder,"recovery-monitor"),l);
        var ordinary=new RelayMonitor(Path.Combine(folder,"data-monitor"),l);
        // Same pinned HTTPS identity, separate local listeners behind the
        // ordinary and recovery tunnels. Do not exempt any /v1 endpoint.
        using var store=new Store(Hub,isCentre:true){Profiles=l.Centre,Routes=ordinary};
        var archiveBuilder=WebApplication.CreateSlimBuilder();
        archiveBuilder.Logging.ClearProviders();
        archiveBuilder.WebHost.ConfigureKestrel(k=>k.Listen(IPAddress.Loopback,0,o=>o.UseHttps(centre)));
        await using var archive=archiveBuilder.Build();
        int primaryWrites=0,standbyWrites=0;
        archive.Use(async (HttpContext context,RequestDelegate next)=>
        {
            if (HttpMethods.IsPut(context.Request.Method))
            {
                if (ordinary.Via(context)==Relay.Primary)
                {
                    Interlocked.Increment(ref primaryWrites);
                    context.Abort();
                    return;
                }
                if (ordinary.Via(context)==Relay.Standby) Interlocked.Increment(ref standbyWrites);
            }
            await next(context);
        });
        Endpoint.Configure(archive,store,l);
        await archive.StartAsync(ct);
        var data=new IPEndPoint(IPAddress.Loopback,new Uri(Assert.Single(archive.Urls)).Port);
        var local=new IPEndPoint(IPAddress.Loopback,0);
        await using var a=new RelayRotationLab.PathHost(main,Relay.Primary,data,ordinary,ct);
        await using var b=new RelayRotationLab.PathHost(main,Relay.Standby,data,ordinary,ct);
        await using var ra=new RelayRotationLab.PathHost(rescue,Relay.Primary,local,monitor,ct);
        await using var rb=new RelayRotationLab.PathHost(rescue,Relay.Standby,local,monitor,ct);
        var builder=WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k=>k.Listen(IPAddress.Loopback,0,o=>o.UseHttps(centre)));
        await using var app=builder.Build();
        int unavailable=0,lose=1,viaA=0,viaB=0,committedBeforeLoss=0;
        int visits=0,first=0,second=0,fault=0;
        byte[]? stale=null;
        var arrived=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Use(async (HttpContext context,RequestDelegate next)=>
        {
            Interlocked.Increment(ref visits);
            var route=monitor.Via(context);
            if (route==null) { await next(context); return; }
            int bit=route==Relay.Primary?1:2;
            if ((Volatile.Read(ref unavailable)&bit)!=0) { context.Abort(); return; }
            if (context.Request.Path==JoinExchange.Path)
            {
                if (bit==1) Interlocked.Increment(ref first);
                else Interlocked.Increment(ref second);
                var previous=context.Response.Body;
                using var buffer=new MemoryStream();
                context.Response.Body=buffer;
                try { await next(context); }
                finally { context.Response.Body=previous; }
                var body=buffer.ToArray();
                if (bit==1 && first==1)
                {
                    stale=body;
                    context.Abort(); // centre has durably filed the first POST
                    return;
                }
                if (bit==2 && second==1 && scenario=="archive") { context.Abort(); return; }
                switch (Volatile.Read(ref fault))
                {
                    case 1: body=stale!; break;
                    case 2:
                        var result=Wire.Decode<JoinResult>(body);
                        result.Package!.Permit[0]^=1;
                        body=JsonSerializer.SerializeToUtf8Bytes(result,Wire.Options);
                        break;
                    case 3: arrived.TrySetResult(); await release.Task.WaitAsync(ct); break;
                }
                context.Response.ContentLength=body.Length;
                await context.Response.Body.WriteAsync(body,ct);
                return;
            }
            if (context.Request.Path==ObserverJoin.Path)
            {
                if (bit==1) Interlocked.Increment(ref viaA);
                else Interlocked.Increment(ref viaB);
                if (bit==1 && Interlocked.Exchange(ref lose,0)==1)
                {
                    var previous=context.Response.Body;
                    using var discarded=new MemoryStream();
                    context.Response.Body=discarded;
                    try { await next(context); }
                    finally { context.Response.Body=previous; }
                    if (discarded.Length==1 && l.Centre.Registered(original.Device))
                        Interlocked.Increment(ref committedBeforeLoss);
                    context.Abort();
                    return;
                }
            }
            await next(context);
        });
        var ingress=new JoinIngress();
        ObserverApprovals.ConfigureInbox(app,()=>approvals,ingress);
        ObserverApprovals.ConfigureCleanup(app,()=>approvals,ingress);
        ObserverApprovals.Configure(app,()=>approvals);
        RelayPublisher Publisher(Relay route,RelayRotationLab.PathHost path,ECDsa key)=>
            new(new(main.Centre,route,path.Origin.AbsoluteUri),key,id=>approvals.Reader(id),
                ()=>new(1,1,RelayTls.Fingerprint(path.Leaf),null,start,start.AddDays(1)));
        RelayPinEndpoint.Configure(app,l,Publisher(Relay.Primary,a,pubA),Publisher(Relay.Standby,b,pubB));
        await app.StartAsync(ct);
        var service=new Uri(Assert.Single(app.Urls));
        local.Port=service.Port;
        JoinRoute Route(Relay route,RelayRotationLab.PathHost path,RelayRotationLab.PathHost emergency,ECDsa key)=>
            new(route,path.Origin.AbsoluteUri,Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()),
                emergency.Origin.AbsoluteUri,Convert.ToBase64String(emergency.Leaf.RawData));
        var directory=new JoinDirectory(main.Centre,service.AbsoluteUri,Convert.ToBase64String(centre.RawData),
            Route(Relay.Primary,a,ra,pubA),Route(Relay.Standby,b,rb,pubB));
        var until=l.Now.AddMinutes(10);
        var discovery=JoinDiscovery.From(c.Recipient,directory);
        var supply=new JoinSupply(discovery,PinWire.Sign(new JoinSeal(1,JoinExchange.Hash(discovery),l.Now.AddDays(1)),signer));
        JoinPackage Accept(JoinSubmission app)=>approvals.Approve(c.Participant,app,directory,until,q=>q==original);
        try
        {
            foreach (var host in new[]{a,b,ra,rb}) await host.Ready(1);
            Assert.Equal(JoinProgress.Idle,await client.Poll(supply,ct));
            Assert.Equal(0,visits);
            Assert.False(Directory.Exists(home));
            var submission=client.Prepare(decision,reader,Enroll);
            original=PinWire.Verify<JoinRequest>(submission.SignedRequest,reader.ExportSubjectPublicKeyInfo());
            Assert.True(client.Prepare(decision,reader,Enroll).SignedRequest.SequenceEqual(submission.SignedRequest));
            Assert.Equal(1,calls);
            client=Client();
            Assert.True(client.Pending().SignedRequest.SequenceEqual(submission.SignedRequest));
            using var vault=new ProfileVault(folder,c.Registration);
            string header="Bearer "+vault.DeliveryToken();
            Assert.Null(l.Centre.AuthorizeDelivery(node,header));
            Assert.Null(approvals.Reader(c.Registration));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>client.Connect(vault.Proof,ct));
            Assert.Throws<UnauthorizedAccessException>(()=>client.DataPath(Relay.Primary));
            await Assert.ThrowsAsync<InvalidDataException>(()=>client.Poll(supply with
                {Public=discovery with {Recipient=Guid.NewGuid()}},ct));
            await Assert.ThrowsAsync<InvalidDataException>(()=>client.Poll(supply with
                {Seal=PinWire.Sign(new JoinSeal(1,JoinExchange.Hash(discovery),until),participant)},ct));
            Assert.Equal(0,visits);
            Assert.Equal(scenario=="archive"?JoinProgress.Unknown:JoinProgress.Waiting,await client.Poll(supply,ct));
            Assert.Equal(1,first);
            Assert.Equal(1,second);
            Assert.NotEmpty(stale!);
            approvals=Registry(false);
            client=Client();
            var reviewed=Assert.Single(approvals.Waiting());
            Assert.True(reviewed==original);
            for (int i=0;i<5;i++) Assert.Equal(JoinProgress.Deferred,await client.Poll(supply,ct));
            Assert.Equal(2,visits);
            l.Now+=JoinExchange.Interval;
            Volatile.Write(ref unavailable,1);
            Assert.Equal(JoinProgress.Waiting,await client.Poll(supply,ct));
            Assert.Equal(2,second);
            Assert.Null(approvals.Reader(c.Registration));
            Assert.False(l.Centre.Registered(original.Device));
            Assert.Null(l.Centre.AuthorizeDelivery(node,header));
            if (scenario=="archive")
            {
                l.Now+=JoinExchange.Interval;
                Volatile.Write(ref unavailable,3);
                Assert.Equal(JoinProgress.Unknown,await Client().Poll(supply,ct));
                Assert.Equal(JoinProgress.Deferred,await Client().Poll(supply,ct));
                Volatile.Write(ref unavailable,0);
                using var http=new HttpClient(OpaqueBridge.Through(service,Path.Combine(home,"discovery"),ra.Public.Connect))
                    {BaseAddress=service};
                await RejectUntrustedPosts(http,header,submission,original,reader,participant,pubA,l.Now,ct);
                Assert.True(Assert.Single(approvals.Waiting())==original);
                Assert.False(l.Centre.Registered(original.Device));
                Volatile.Write(ref unavailable,1);
            }
            Assert.Throws<UnauthorizedAccessException>(()=>approvals.Approve(c.Participant,submission,directory,until,_=>false));
            Assert.Throws<UnauthorizedAccessException>(()=>approvals.Approve(Guid.NewGuid(),submission,directory,until,_=>true));
            Assert.Throws<UnauthorizedAccessException>(()=>approvals.Approve(c.Participant,submission,directory,l.Now,_=>true));
            Assert.Throws<InvalidDataException>(()=>Accept(submission with {SignedRequest=PinWire.Sign(original,participant)}));
            var changed=original with {Device=original.Device with {Recipient=Guid.NewGuid()}};
            Assert.Throws<InvalidDataException>(()=>Accept(submission with {SignedRequest=PinWire.Sign(changed,reader)}));
            Assert.Throws<InvalidDataException>(()=>approvals.Approve(c.Participant,submission,
                directory with {Centre=Guid.NewGuid()},until,_=>true));
            if (scenario=="refused")
            {
                approvals.Refuse(reviewed);
                Assert.Throws<InvalidOperationException>(()=>approvals.ApproveFiled(reviewed,directory,until));
            }
            else
            {
                approvals.ApproveFiled(reviewed,directory,until);
                approvals.ApproveFiled(reviewed,directory,until);
                if (scenario=="revoked") approvals.Revoke(c.Application);
                if (scenario=="expired") l.Now=until;
            }
            approvals=Registry(false);
            client=Client();
            Assert.Empty(approvals.Waiting());
            l.Now+=JoinExchange.Interval;
            if (scenario is "refused" or "revoked" or "expired")
            {
                var expected=scenario=="refused"?JoinProgress.Refused:
                    scenario=="revoked"?JoinProgress.Revoked:JoinProgress.Expired;
                Assert.Equal(expected,await client.Poll(supply,ct));
                var count=visits;
                l.Now+=JoinExchange.Interval;
                Assert.Equal(expected,await Client().Poll(supply,ct));
                Assert.Equal(count,visits);
                Assert.False(l.Centre.Registered(original.Device));
                Assert.Null(approvals.Reader(c.Registration));
                await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>client.Connect(vault.Proof,ct));
                return;
            }
            if (scenario is "withdrawn" or "revoked-in-flight")
            {
                Volatile.Write(ref fault,3);
                var pending=client.Poll(supply,ct);
                await arrived.Task.WaitAsync(ct);
                Assert.Equal(JoinProgress.Deferred,await client.Poll(supply,ct));
                if (scenario=="withdrawn")
                {
                    using (File.OpenRead(Path.Combine(home,"admission.dpapi")))
                        Assert.Throws<IOException>(()=>client.Withdraw(vault.Withdraw));
                    Assert.Throws<UnauthorizedAccessException>(()=>vault.Proof());
                    Assert.Equal(JoinProgress.Revoked,await Client().Poll(supply,ct));
                    client.Withdraw(vault.Withdraw);
                }
                else approvals.Revoke(c.Application);
                release.TrySetResult();
                if (scenario=="withdrawn")
                {
                    Assert.Equal(JoinProgress.Revoked,await pending);
                    Assert.Equal(JoinProgress.Revoked,await Client().Poll(supply,ct));
                    Assert.False(File.Exists(Path.Combine(home,"admission.dpapi")));
                }
                else
                {
                    // A valid signed snapshot cannot predict a subsequent
                    // revocation. Only live admission can grant data access.
                    Assert.Equal(JoinProgress.Installed,await pending);
                    approvals=Registry(false);
                    client=Client();
                    Assert.Equal(JoinState.Denied,await client.Connect(vault.Proof,ct));
                    Assert.Throws<UnauthorizedAccessException>(()=>client.DataPath(Relay.Standby));
                    Assert.Null(l.Centre.AuthorizeDelivery(node,header));
                }
                Assert.False(l.Centre.Registered(original.Device));
                return;
            }
            foreach (var mode in new[]{1,2})
            {
                Volatile.Write(ref fault,mode);
                Assert.Equal(JoinProgress.Unknown,await client.Poll(supply,ct));
                await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>client.Connect(vault.Proof,ct));
                l.Now+=JoinExchange.Interval;
            }
            Volatile.Write(ref fault,0);
            client=Client();
            Assert.Equal(JoinProgress.Installed,await client.Poll(supply,ct));
            Assert.Equal(5,second);
            Volatile.Write(ref unavailable,0);
            var package=Accept(submission);
            Assert.True(Accept(submission).Permit.SequenceEqual(package.Permit));
            var other=original with {Device=original.Device with {Fingerprint=Convert.ToHexString(RandomNumberGenerator.GetBytes(32))}};
            Assert.Throws<InvalidDataException>(()=>approvals.Approve(c.Participant,
                submission with {SignedRequest=PinWire.Sign(other,reader)},directory,until,_=>true));
            Assert.Throws<InvalidDataException>(()=>client.Install(package with {Directory=directory with {A=directory.B}}));
            var tampered=package.Permit.ToArray();
            tampered[0]^=1;
            Assert.Throws<InvalidDataException>(()=>client.Install(package with {Permit=tampered}));
            client=Client();
            Assert.Equal(JoinProgress.Installed,await client.Poll(supply,ct));
            Assert.Null(approvals.Reader(c.Registration));
            Assert.Null(l.Centre.AuthorizeDelivery(node,header));
            Assert.Throws<UnauthorizedAccessException>(()=>client.DataPath(Relay.Standby));
            var probe=new JoinProbe(1,c.Application,c.Registration,c.Recipient,ObserverJoin.Hash(directory),
                Guid.NewGuid(),l.Now.AddSeconds(5));
            Assert.Throws<UnauthorizedAccessException>(()=>approvals.Admit(PinWire.Sign(probe,reader),
                RandomNumberGenerator.GetBytes(32)));
            var proof=vault.Proof();
            try
            {
                Assert.Throws<UnauthorizedAccessException>(()=>approvals.Admit(
                    PinWire.Sign(probe with {Recipient=Guid.NewGuid()},reader),proof));
                Assert.Throws<InvalidDataException>(()=>approvals.Admit(PinWire.Sign(probe,pubA),proof));
                Assert.Null(l.Centre.AuthorizeDelivery(node,header));
            }
            finally { CryptographicOperations.ZeroMemory(proof); }
            await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>client.Connect(()=>RandomNumberGenerator.GetBytes(32),ct));
            Assert.Equal(JoinState.Ready,await client.Connect(vault.Proof,ct));
            Assert.Equal(1,viaA);
            Assert.Equal(1,viaB);
            Assert.Equal(1,committedBeforeLoss);
            Assert.True(l.Centre.Registered(original.Device));
            Assert.True(l.Centre.AuthorizeDelivery(node,header));
            Assert.True(approvals.Reader(c.Registration)!.SequenceEqual(reader.ExportSubjectPublicKeyInfo()));
            Exchange Delivery(Relay route)=>new(service,node,()=>client.Ready,vault.DeliveryToken,
                OpaqueBridge.Through(service,home,client.DataPath(route).Connect));
            using var primary=Delivery(Relay.Primary);
            using var standby=Delivery(Relay.Standby);
            var beat=new Heartbeat(node,Guid.NewGuid(),l.Now,null,0,null,"observing");
            Assert.Equal(beat.Beat,(await primary.Beat(beat,ct)).Centre?.Beat);
            Assert.Equal(beat.Beat,(await standby.Beat(beat,ct)).Centre?.Beat);
            var queue=await Queue();
            var packet=queue.Read(Assert.Single(queue.Parts()));
            var routed=new RoutedExchange(primary,standby,l);
            Checkpoint.Replace(Home.PathFor("sealed"),JsonSerializer.SerializeToUtf8Bytes(
                new Seal(node,Guid.NewGuid(),start),Json.Options));
            var cycle=new DeliveryCycle(Home,node,start,start,routed,l);
            await Assert.ThrowsAnyAsync<HttpRequestException>(()=>cycle.Drain(ct));
            Assert.Equal(Relay.Standby,routed.Selected);
            Assert.Empty(store.List(node));
            Assert.Equal(1,primaryWrites);
            Assert.Single(queue.Parts());
            await new DeliveryCycle(Home,node,start,start,routed,l).Drain(ct);
            var receipt=Assert.Single(Directory.EnumerateFiles(Home.Root,"*.ack",SearchOption.AllDirectories));
            var ack=Wire.Decode<StorageReceipt>(File.ReadAllBytes(receipt));
            Assert.Equal(ack,Assert.Single(store.List(node)));
            Assert.NotNull(routed.FirstStandbyArchive);
            Assert.Empty(queue.Parts());
            await cycle.Drain(ct);
            Assert.Equal(1,standbyWrites);
            Assert.Equal(ack,await standby.Push(packet,ct));
            Assert.True(packet.Body.SequenceEqual(store.Get(node,packet.Part)!));
            await archive.StopAsync(ct);
            store.Dispose();
            using (var reopened=new Store(Hub,isCentre:true))
            {
                Assert.Equal(ack,Assert.Single(reopened.List(node)));
                Assert.True(packet.Body.SequenceEqual(reopened.Get(node,packet.Part)!));
            }
            l.Restart();
            approvals=Registry(false);
            l.Now=l.Now.AddHours(1);
            foreach (var mask in new[]{1,2,3,0})
            {
                client=Client();
                Assert.False(client.Ready);
                Volatile.Write(ref unavailable,mask);
                Assert.Equal(mask==3?JoinState.Unknown:JoinState.Ready,await client.Connect(vault.Proof,ct));
                if (mask==3) Assert.Throws<UnauthorizedAccessException>(()=>client.DataPath(Relay.Primary));
            }
            continuing=false;
            await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>client.Connect(vault.Proof,ct));
            continuing=true;
            approvals.Revoke(c.Application);
            l.Restart();
            approvals=Registry(false);
            Assert.Null(approvals.Reader(c.Registration));
            Assert.False(l.Centre.AuthorizeDelivery(node,header));
            Assert.Equal(JoinState.Denied,await Client().Connect(vault.Proof,ct));
            Assert.False(l.Centre.Registered(original.Device));
            var events=Directory.EnumerateFiles(l.Log,"*.change").Select(Checkpoint.Head<ProfileChange>)
                .Where(e=>e?.Registration==c.Registration).ToArray();
            Assert.Equal(1,events.Count(e=>e!.Kind==ActionKind.Register));
            Assert.Equal(1,events.Count(e=>e!.Kind==ActionKind.Withdraw));
            var status=approvals.Withdrawal(c.Application);
            Assert.True(status.Revoked);
            Assert.Equal(LocalRemoval.Unknown,status.Device);
            Volatile.Write(ref unavailable,1);
            var cleanup=await Client().Reconnect(vault.Proof,vault.WithdrawAndVerify,ct);
            Assert.Equal(new ObserverReturn(JoinState.Denied,CleanupState.Confirmed),cleanup);
            approvals=Registry(false);
            Assert.Equal(LocalRemoval.Reported,approvals.Withdrawal(c.Application).Device);
            Volatile.Write(ref unavailable,3);
            var offline=await Client().Reconnect(()=>throw new InvalidOperationException(),
                vault.WithdrawAndVerify,ct);
            Assert.Equal(cleanup,offline);
            using(var finalStore=new Store(Hub,isCentre:true))
            {
                Assert.Equal(ack,Assert.Single(finalStore.List(node)));
                Assert.True(packet.Body.SequenceEqual(finalStore.Get(node,packet.Part)!));
            }
            Assert.Throws<UnauthorizedAccessException>(()=>Client().Pending());
            Assert.Throws<UnauthorizedAccessException>(()=>Client().Prepare(decision,reader,Enroll));
            Assert.Throws<UnauthorizedAccessException>(()=>vault.Proof());
            Assert.False(File.Exists(Path.Combine(home,"admission.dpapi")));
        }
        finally { release.TrySetResult(); await app.StopAsync(); await archive.StopAsync(); }
    }

    static async Task RejectUntrustedPosts(HttpClient http,string delivery,JoinSubmission submission,JoinRequest request,
        ECDsa reader,ECDsa participant,ECDsa publisher,DateTimeOffset now,CancellationToken ct)
    {
        var c=request.Choice;
        var query=new JoinQuery(1,c.Centre,c.Recipient,c.Application,c.Registration,
            JoinExchange.Hash(submission),false,Guid.NewGuid(),now.AddSeconds(4));
        async Task Reject(object payload,string? token=null)
        {
            using var post=new HttpRequestMessage(HttpMethod.Post,JoinExchange.Path);
            post.Content=new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(payload,Wire.Options));
            post.Content.Headers.ContentType=new("application/octet-stream");
            if (token!=null) post.Headers.TryAddWithoutValidation("Authorization",token);
            using var response=await http.SendAsync(post,ct);
            Assert.Equal(token==null?HttpStatusCode.Forbidden:HttpStatusCode.BadRequest,response.StatusCode);
        }
        var valid=new JoinPost(PinWire.Sign(query,reader),null);
        await Reject(valid,delivery);
        await Reject(new {valid.Query,valid.Submission,Config=true});
        await Reject(new {valid.Query,valid.Submission,Approved=true});
        await Reject(new { });
        await Reject(new JoinPost(PinWire.Sign(query,participant),null));
        await Reject(new JoinPost(PinWire.Sign(query,publisher),null));
        await Reject(new JoinPost(PinWire.Sign(query with {Recipient=Guid.NewGuid()},reader),null));
        await Reject(new JoinPost(PinWire.Sign(query with {Deadline=now},reader),null));
        var foreign=submission with {SignedChoice=PinWire.Sign(c,reader)};
        var changed=request with {Device=request.Device with {Fingerprint=Convert.ToHexString(RandomNumberGenerator.GetBytes(32))}};
        foreach (var other in new[]{foreign,submission with {SignedRequest=PinWire.Sign(changed,reader)}})
        {
            var collision=query with {Submit=true,SubmissionHash=JoinExchange.Hash(other)};
            await Reject(new JoinPost(PinWire.Sign(collision,reader),other));
        }
    }
}
