using System.Net;
using System.Runtime.Versioning;
using System.Security.Authentication;
using System.Security.Cryptography;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed partial class DeliveryTests
{
    [Fact]
    [SupportedOSPlatform("windows")]
    public void RelayPinHistorySurvivesReopenRejectsStaleConflictingAndRepurposedLeaves()
    {
        if (!OperatingSystem.IsWindows()) return;
        var clock=new Clock(start);
        var scope=new PinScope(Guid.NewGuid(),Relay.Primary,"https://127.0.0.1:12345/");
        using var signer=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var file=Path.Combine(folder,"route.pins");
        var anchor=Path.Combine(folder,"independent","witness");
        RelayPinBook Open()=>new(file,anchor,scope,node,signer.ExportSubjectPublicKeyInfo(),
            b=>ProtectedData.Protect(b,null,DataProtectionScope.CurrentUser),
            b=>ProtectedData.Unprotect(b,null,DataProtectionScope.CurrentUser),clock);
        PinQuery Ask()=>new(3,scope,node,Guid.NewGuid(),clock.Now.AddSeconds(3));
        static string Fingerprint()=>Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        void Apply(PinSet set)
        {
            var query=Ask();
            Open().Apply(query,PinWire.Sign(new PinReply(query,set),signer));
        }

        Open().Provision();
        var one=new PinSet(1,1,Fingerprint(),null,start,start.AddDays(3));
        var two=new PinSet(2,2,Fingerprint(),one.Leaf,start,start.AddDays(3));
        Apply(one);
        var older=File.ReadAllBytes(file);
        Apply(two);
        var unchanged=File.ReadAllBytes(file);
        Apply(two); // fresh query and different signature, identical decision
        Assert.True(File.ReadAllBytes(file).SequenceEqual(unchanged));
        Assert.True(Open().Allows(one.Leaf,false));
        Assert.True(Open().Allows(two.Leaf,false));
        Assert.Equal((2L,1L),Open().Status());
        Assert.True(Open().Allows(two.Leaf,true));
        Apply(two);
        Assert.False(Open().Allows(one.Leaf,true));
        Assert.Equal((2L,2L),Open().Status());
        foreach (var invalid in new[]
        {
            one,two with {Leaf=Fingerprint()},one with {Revision=3},
            two with {Revision=3,Leaf=Fingerprint()},two with {Revision=3,Previous=Fingerprint()},
            two with {Revision=3,Generation=3,Leaf=one.Leaf,Previous=two.Leaf},
            two with {Revision=3,Generation=4,Leaf=Fingerprint(),Previous=two.Leaf},
            two with {Revision=3,UntilUtc=start},two with {Revision=3,FromUtc=start.AddMinutes(1)},
            two with {Revision=3,UntilUtc=start.AddDays(32)}
        }) Assert.Throws<InvalidDataException>(()=>Apply(invalid));
        var request=Ask();
        var answer=new PinReply(request,two);
        Assert.Throws<InvalidDataException>(()=>Open().Apply(request,PinWire.Sign(answer,other)));
        var signed=PinWire.Sign(answer,signer);
        Assert.Throws<InvalidDataException>(()=>Open().Apply(Ask(),signed));
        signed[^1]^=1;
        Assert.Throws<InvalidDataException>(()=>Open().Apply(request,signed));
        foreach (var bad in new[]
        {
            request with {Observer=Guid.NewGuid()},request with {Deadline=start},
            request with {Scope=scope with {Route=Relay.Standby}},
            request with {Scope=scope with {Centre=Guid.NewGuid()}},
            request with {Scope=scope with {Origin="https://127.0.0.1:12346/"}}
        }) Assert.Throws<InvalidDataException>(()=>Open().Apply(bad,PinWire.Sign(new PinReply(bad,two),signer)));
        clock.Now=start.AddMonths(4);
        Assert.False(Open().Allows(two.Leaf,false));
        var fresh=new PinSet(9,8,Fingerprint(),null,clock.Now,clock.Now.AddDays(1));
        Apply(fresh);
        Assert.Equal((9L,8L),Open().Status());
        Assert.Throws<InvalidDataException>(()=>Apply(fresh with {Revision=10,Generation=9,Leaf=two.Leaf}));
        File.WriteAllBytes(file,older);
        Assert.Throws<InvalidDataException>(()=>Open().Allows(one.Leaf,false));
        Assert.Throws<InvalidDataException>(()=>Open().Provision());
        Assert.Throws<InvalidDataException>(()=>Apply(fresh));
    }

    [Fact]
    public async Task RelayPinEndpointSeparatesReadAuthorityFromConfigAndDelivery()
    {
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct=limit.Token;
        using var reader=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var primary=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var standby=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var unknown=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var centre=TemporaryLeaf();
        var clock=new Clock(start);
        var scope=new PinScope(Guid.NewGuid(),Relay.Primary,"https://127.0.0.1:12345/");
        var backup=scope with {Route=Relay.Standby,Origin="https://127.0.0.1:12346/"};
        var set=new PinSet(1,1,RelayTls.Fingerprint(centre),null,start,start.AddDays(1));
        var builder=WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k=>k.Listen(IPAddress.Loopback,0,o=>o.UseHttps(centre)));
        await using var app=builder.Build();
        int reads=0;
        RelayPinEndpoint.Configure(app,clock,
            new(scope,primary,id=>id==node?reader.ExportSubjectPublicKeyInfo():null,()=>{ reads++; return set; }),
            new(backup,standby,_=>null,()=>throw new InvalidOperationException()));
        await app.StartAsync(ct);
        try
        {
            var url=new Uri(Assert.Single(app.Urls));
            File.WriteAllBytes(Path.Combine(folder,$"{url.Host}-{url.Port}.cer"),centre.RawData);
            using var http=new HttpClient(LanTls.Handler(url,folder)){ BaseAddress=url };
            async Task<HttpStatusCode> Post(byte[] data,bool bearer=false)
            {
                using var msg=new HttpRequestMessage(HttpMethod.Post,PinWire.Path){Content=new ByteArrayContent(data)};
                msg.Content.Headers.ContentType=new("application/octet-stream");
                if (bearer) msg.Headers.Authorization=new("Bearer",Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
                using var response=await http.SendAsync(msg,ct);
                return response.StatusCode;
            }
            var query=new PinQuery(3,scope,node,Guid.NewGuid(),clock.Now.AddSeconds(5));
            var signed=PinWire.Sign(query,reader);
            Assert.Equal(HttpStatusCode.BadRequest,await Post(signed,true));
            Assert.Equal(HttpStatusCode.Forbidden,await Post(PinWire.Sign(query,unknown)));
            Assert.Equal(HttpStatusCode.Forbidden,await Post(PinWire.Sign(query,primary)));
            Assert.Equal(HttpStatusCode.Forbidden,await Post(PinWire.Sign(query with {Scope=backup},reader)));
            Assert.Equal(HttpStatusCode.Forbidden,await Post(PinWire.Sign(query with {Observer=Guid.NewGuid()},reader)));
            var config=new Policy(1,1,start,180,15,3,5000000,12,null,null,null,null);
            Assert.Equal(HttpStatusCode.Forbidden,await Post(PinWire.Sign(config,reader)));
            Assert.Equal(0,reads);
            Assert.Equal(HttpStatusCode.OK,await Post(signed));
            Assert.Equal(1,reads);
            clock.Now=query.Deadline;
            Assert.Equal(HttpStatusCode.Forbidden,await Post(signed));
            Assert.Equal(1,reads);
        }
        finally { await app.StopAsync(); }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task RelayPinSignedSetStillRequiresTrustedChainAndExactName()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct=limit.Token;
        using var lab=new RelayRotationLab(folder);
        using var sink=new System.Net.Sockets.TcpListener(IPAddress.Loopback,0);
        sink.Start();
        await using var a=new RelayRotationLab.PathHost(lab,Relay.Primary,(IPEndPoint)sink.LocalEndpoint,
            new RelayMonitor(Path.Combine(folder,"visits"),TimeProvider.System),ct);
        await a.Ready(1);
        using var key=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var scope=new PinScope(lab.Centre,Relay.Primary,a.Origin.AbsoluteUri);
        var book=new RelayPinBook(Path.Combine(folder,"signed.pins"),Path.Combine(folder,"anchor"),scope,node,
            key.ExportSubjectPublicKeyInfo(),b=>ProtectedData.Protect(b,null,DataProtectionScope.CurrentUser),
            b=>ProtectedData.Unprotect(b,null,DataProtectionScope.CurrentUser),TimeProvider.System);
        book.Provision();
        var managed=new RelayTls(book,lab.Root);
        Assert.Throws<InvalidDataException>(()=>RelayTransport.Recovery(Relay.Primary,a.Origin,managed));
        var transport=new RelayTransport(a.Origin,tls:managed);
        Assert.Throws<InvalidOperationException>(()=>managed.Stage(a.Leaf));
        var good=a.Leaf;
        int n=0;
        foreach (var cert in new[]{lab.Issue(wrongName:true),lab.Issue(issuer:lab.Authority()),good})
        {
            a.Leaf=cert;
            n++;
            var now=DateTimeOffset.UtcNow;
            var query=new PinQuery(3,scope,node,Guid.NewGuid(),now.AddSeconds(5));
            var set=new PinSet(n,n,RelayTls.Fingerprint(cert),null,now,now.AddDays(1));
            book.Apply(query,PinWire.Sign(new PinReply(query,set),key));
            if (cert!=good)
                await Assert.ThrowsAnyAsync<AuthenticationException>(async ()=>{await using var invalid=await transport.Open(ct);});
            else
            {
                await using var verified=await transport.Open(ct);
                Assert.True(verified.IsAuthenticated);
            }
        }
    }
}
