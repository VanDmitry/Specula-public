using System.Net;
using System.Security.Cryptography;
using System.Text;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed partial class DeliveryTests
{
    [Fact]
    public async Task RelayOnlyAcceptsBridgeAndRejectsLocalOperatorEvenWithValidToken()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var ct=limit.Token;
        using var lab=new RelayRotationLab(folder);
        using var leaf=TemporaryLeaf();
        var monitor=new RelayMonitor(Path.Combine(folder,"monitor"),TimeProvider.System);
        using var store=new Store(Hub,isCentre:true){Routes=monitor};
        string Header(string name)
        {
            var token=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            File.WriteAllText(Path.Combine(Hub,name+".sha256"),FieldArchive.Digest(Encoding.ASCII.GetBytes(token)));
            return "Bearer "+token;
        }
        var viewer=Header("centre");
        var publisher=Header("publisher");
        Assert.True(store.Authorized(null,viewer));
        Assert.True(store.Authorized(null,publisher,true));
        var builder=WebApplication.CreateSlimBuilder();
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k=>k.Listen(IPAddress.Loopback,0,o=>o.UseHttps(leaf)));
        await using var app=builder.Build();
        Endpoint.ConfigureRelay(app,store);
        await app.StartAsync(ct);
        var url=new Uri(Assert.Single(app.Urls));
        File.WriteAllBytes(Path.Combine(folder,$"{url.Host}-{url.Port}.cer"),leaf.RawData);
        var target=new IPEndPoint(IPAddress.Loopback,url.Port);
        try
        {
            using var local=new HttpClient(new HttpClientHandler
            {
                UseProxy=false,
                ServerCertificateCustomValidationCallback=(_,cert,_,_)=>cert!=null && cert.RawData.SequenceEqual(leaf.RawData)
            });
            using var spoof=new HttpRequestMessage(HttpMethod.Head,new Uri(url,"c6/v1/path"));
            spoof.Headers.Add("X-Forwarded-For","127.0.0.1");
            using var denied=await local.SendAsync(spoof,ct);
            Assert.Equal(HttpStatusCode.Forbidden,denied.StatusCode);
            foreach (var route in new[]{Relay.Primary,Relay.Standby})
            {
                await using var link=new RelayRotationLab.PathHost(lab,route,target,monitor,ct);
                await link.Ready(1);
                using var channel=new HttpClient(OpaqueBridge.Through(url,folder,link.Public.Connect)){BaseAddress=url};
                async Task Expect(HttpMethod method,string path,string auth,HttpStatusCode status)
                {
                    using var request=new HttpRequestMessage(method,path);
                    request.Headers.Add("Authorization",auth);
                    using var response=await channel.SendAsync(request,ct);
                    Assert.Equal(status,response.StatusCode);
                }
                await Expect(HttpMethod.Head,"c6/v1/path",viewer,HttpStatusCode.NoContent);
                await Expect(HttpMethod.Get,"v1/centre",viewer,HttpStatusCode.Forbidden);
                await Expect(HttpMethod.Put,$"v1/centre/{node:D}/config",publisher,HttpStatusCode.Forbidden);
                await Expect(HttpMethod.Post,$"v1/{node:D}/beat",viewer,HttpStatusCode.Unauthorized);
            }
            Assert.Empty(store.Stations());
        }
        finally { await app.StopAsync(); }
    }
}
