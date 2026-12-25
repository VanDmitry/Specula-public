using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed partial class DeliveryTests
{
    static JoinPost LabFiling(JoinChoice template,ECDsa participant,ECDsa reader,DateTimeOffset now)
    {
        var c=template with {Application=Guid.NewGuid(),Registration=Guid.NewGuid(),Node=Guid.NewGuid(),
            Reader=Convert.ToBase64String(reader.ExportSubjectPublicKeyInfo())};
        static string Hash()=>Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var device=new Enrollment(c.Node,c.Registration,Hash(),c.Awg,c.Xray,c.AcceptedUtc,c.Recipient,c.Terms,new(1,Hash()));
        var form=new JoinSubmission(PinWire.Sign(c,participant),PinWire.Sign(new JoinRequest(c,device),reader));
        var query=new JoinQuery(1,c.Centre,c.Recipient,c.Application,c.Registration,
            JoinExchange.Hash(form),true,Guid.NewGuid(),now.AddSeconds(4));
        return new(PinWire.Sign(query,reader),form);
    }

    async Task VerifyCentrePull(Uri url,byte[] leaf,Upload packet,CancellationToken cancel)
    {
        var credential=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        File.WriteAllText(Path.Combine(Hub,"centre.sha256"),FieldArchive.Digest(Encoding.ASCII.GetBytes(credential)));
        File.WriteAllBytes(Path.Combine(folder,$"{url.Host}-{url.Port}.cer"),leaf);
        var mirror=Path.Combine(folder,"mirror");
        Centre Open()=>new(mirror,url,()=>credential,LanTls.Handler(url,folder));
        using (var centre=Open())
        {
            Assert.Equal(node,Assert.Single(await centre.Read(false,cancel)).Last.Node);
            Assert.Equal(1,await centre.Pull(node,cancel));
        }
        using var reopened=Open();
        Assert.Equal(0,await reopened.Pull(node,cancel));
        var saved=Assert.Single(Directory.EnumerateFiles(mirror,"*.gz",SearchOption.AllDirectories));
        Assert.True(packet.Body.SequenceEqual(File.ReadAllBytes(saved)));
    }

    // Hold the sole large-request slot without sending any credentials.
    async Task<SslStream> HoldFiling(TcpClient held,Uri url,JoinIngress slots,CancellationToken cancel)
    {
        await held.ConnectAsync(IPAddress.Loopback,url.Port,cancel);
        using var handler=LanTls.Handler(url,folder);
        var tls=new SslStream(held.GetStream());
        try
        {
            handler.SslOptions.TargetHost=url.Host;
            await tls.AuthenticateAsClientAsync(handler.SslOptions,cancel);
            var headers=$"POST {JoinExchange.Path} HTTP/1.1\r\nHost: {url.Authority}\r\n"+
                "Content-Type: application/octet-stream\r\nContent-Length: 4096\r\n\r\nx";
            await tls.WriteAsync(Encoding.ASCII.GetBytes(headers),cancel);
            while (slots.Active==0) await Task.Delay(10,cancel);
            return tls;
        }
        catch { await tls.DisposeAsync(); throw; }
    }

    static async Task CheckConnectionLimit(Uri url,JoinIngress slots,CancellationToken cancel)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var ct=timeout.Token;
        var held=new List<TcpClient>();
        try
        {
            for (int i=0;i<slots.ConnectionLimit;i++)
            {
                var connection=new TcpClient();
                held.Add(connection);
                await connection.ConnectAsync(IPAddress.Loopback,url.Port,ct);
            }
            while (slots.Connections<slots.ConnectionLimit) await Task.Delay(10,ct);
            using var excess=new TcpClient();
            await excess.ConnectAsync(IPAddress.Loopback,url.Port,ct);
            try { Assert.Equal(0,await excess.GetStream().ReadAsync(new byte[1],ct)); }
            catch (IOException) { }
            Assert.Equal(slots.ConnectionLimit,slots.Connections);
        }
        finally { foreach (var connection in held) connection.Dispose(); }
        while (slots.Connections>0) await Task.Delay(10,ct);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task ObserverBootstrapLimitsSlowBodiesRetainsRefusalsAndServesStatus()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct=stop.Token;
        using var l=new ProfileLab();
        using var signer=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var participant=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var reader=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var third=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var c=new JoinChoice(1,Guid.NewGuid(),Guid.NewGuid(),l.First.Recipient,Guid.NewGuid(),node,Guid.NewGuid(),
            "",7,l.Now,true,true,false,false);
        var file=Path.Combine(folder,"inbox.dpapi");
        ObserverApprovals Registry(bool create)=>new(file,c.Recipient,c.Centre,signer,
            id=>id==c.Participant?participant.ExportSubjectPublicKeyInfo():null,
            data=>ProtectedData.Protect(data,null,DataProtectionScope.CurrentUser),
            data=>ProtectedData.Unprotect(data,null,DataProtectionScope.CurrentUser),l,l.Centre,create,new(1,2));
        var registry=Registry(true);
        var slots=new JoinIngress(1,1,TimeSpan.FromSeconds(2));
        var builder=WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        using var leaf=TemporaryLeaf();
        builder.WebHost.ConfigureKestrel(k=>
        {
            slots.Configure(k);
            k.Listen(IPAddress.Loopback,0,o=>{ slots.Bound(o); o.UseHttps(leaf); });
        });
        await using var app=builder.Build();
        ObserverApprovals.ConfigureInbox(app,()=>registry,slots);
        await app.StartAsync(ct);
        var url=new Uri(Assert.Single(app.Urls));
        File.WriteAllBytes(Path.Combine(folder,$"{url.Host}-{url.Port}.cer"),leaf.RawData);
        using var http=new HttpClient(LanTls.Handler(url,folder)){BaseAddress=url};
        async Task<JoinProgress?> Post(JoinPost? post,HttpStatusCode expected=HttpStatusCode.OK)
        {
            using var content=new ByteArrayContent(post==null?new byte[JoinExchange.Limit+1]:
                JsonSerializer.SerializeToUtf8Bytes(post,Wire.Options));
            content.Headers.ContentType=new("application/octet-stream");
            using var response=await http.PostAsync(JoinExchange.Path,content,ct);
            Assert.Equal(expected,response.StatusCode);
            if (expected!=HttpStatusCode.OK) return null;
            var reply=Wire.Decode<JoinResult>(await response.Content.ReadAsByteArrayAsync(ct));
            var query=Wire.Decode<JoinQuery>(post!.Query[64..]);
            return JoinExchange.VerifyReply(query,reply,signer.ExportSubjectPublicKeyInfo(),l.Now);
        }
        try
        {
            await CheckConnectionLimit(url,slots,ct);
            var a=LabFiling(c,participant,reader,l.Now);
            var b=LabFiling(c,participant,other,l.Now);
            var excess=LabFiling(c,participant,third,l.Now);
            await Post(null,HttpStatusCode.RequestEntityTooLarge);
            Assert.Empty(registry.Waiting());
            Assert.Equal(JoinProgress.Waiting,await Post(a));
            var retained=File.ReadAllBytes(file);
            await Post(b,HttpStatusCode.TooManyRequests);
            Assert.Equal(JoinProgress.Waiting,await Post(a));
            Assert.True(retained.SequenceEqual(File.ReadAllBytes(file)));
            var first=Assert.Single(registry.Waiting());
            var query=PinWire.Verify<JoinQuery>(a.Query,reader.ExportSubjectPublicKeyInfo());
            var poll=new JoinPost(PinWire.Sign(query with {Submit=false,Nonce=Guid.NewGuid()},reader),null);

            using var held=new TcpClient();
            await using var tls=await HoldFiling(held,url,slots,ct);
            await Post(a,HttpStatusCode.TooManyRequests);
            Assert.Equal(JoinProgress.Waiting,await Post(poll));
            registry.Refuse(first);
            Assert.Equal(JoinProgress.Refused,await Post(poll));
            Assert.Equal(1,slots.Active);
            using var bounded=CancellationTokenSource.CreateLinkedTokenSource(ct);
            bounded.CancelAfter(TimeSpan.FromSeconds(5));
            try { Assert.Equal(0,await tls.ReadAsync(new byte[1],bounded.Token)); }
            catch (IOException) { }
            while (slots.Active!=0) await Task.Delay(10,bounded.Token);

            Assert.Equal(JoinProgress.Waiting,await Post(b));
            registry.Refuse(Assert.Single(registry.Waiting()));
            registry=Registry(false);
            Assert.Empty(registry.Waiting());
            await Post(excess,HttpStatusCode.TooManyRequests);
            Assert.Equal(JoinProgress.Refused,await Post(a));
            Assert.Equal(JoinProgress.Refused,await Post(b));
            Assert.Empty(registry.Waiting());
        }
        finally { await app.StopAsync(); }
    }
}
