using System.Security.Cryptography;
using System.Text.Json;
using System.Net;
using System.Net.Sockets;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed class XraySessionTests
{
    [Fact]
    public async Task ReadinessAndSocksGreetingStayOnIpv4Loopback()
    {
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        int port=((IPEndPoint)listener.LocalEndpoint).Port;
        using(var ready=await XrayAgent.ConnectLocalAsync(port,limit.Token))
        using(var accepted=await listener.AcceptSocketAsync(limit.Token))
            Assert.Equal(IPAddress.Loopback,((IPEndPoint)accepted.RemoteEndPoint!).Address);
        var probe=new HttpsProbe(Channel.Xray,new(new Uri("https://control.invalid:8443/echo"),
            "192.0.2.3",SocksAddress:$"socks5://127.0.0.1:{port}"),new("test","test"));
        var pending=probe.MeasureAsync(Guid.NewGuid(),limit.Token);
        using(var client=await listener.AcceptTcpClientAsync(limit.Token))
        {
            Assert.Equal(IPAddress.Loopback,((IPEndPoint)client.Client.RemoteEndPoint!).Address);
            byte[] greeting=new byte[2];
            await client.GetStream().ReadExactlyAsync(greeting,limit.Token);
            Assert.Equal(5,greeting[0]);
            Assert.True(greeting[1]>0);
        }
        Assert.NotEqual(ProbeState.Healthy,(await pending).State);
    }

    [Fact]
    public async Task OnlyCurrentLocalAssignmentAndPolicyEnableTheSixthSlot()
    {
        if(!OperatingSystem.IsWindows()) return;
        var home=new RuntimeState(Directory.CreateTempSubdirectory("specula-xray-").FullName);
        try
        {
            var id=home.Initialize();
            home.EnsureProfile();
            home.Decide(id,"accepted");
            home.SetMode("running");
            var target=new HttpsTarget(new Uri("https://control.invalid:8443/echo"),"192.0.2.3","192.0.2.4",
                TrustRootPem:Path.Combine(home.Root,"control.pem"));
            var now=DateTimeOffset.UtcNow;
            var prior=new Settings {Working=target,AwgBinding=Guid.NewGuid(),
                Ssh=new("192.0.2.1","specula-metrics",SshTarget.MetricsStore){MetricsSlot=Guid.NewGuid()}};
            var slot=Guid.NewGuid();
            var active=prior with {XrayBinding=slot,Ssh=prior.Ssh with {MetricsSlot=Guid.NewGuid()}};
            Assert.True(LocalObservation.IsBindingChange(prior,active));
            Assert.False(LocalObservation.IsBindingChange(prior,active with {AwgBinding=null}));
            Assert.NotEqual(prior.Profile,(prior with {XrayBinding=slot}).Profile);
            Assert.True(ObservationParameters.For(active).Xray);
            var old=Policy.FromLocal(prior,1,now,12);
            Assert.Null(old.Bind(active).XrayBinding);
            var policy=Policy.FromLocal(active,2,now,12);
            Assert.Throws<InvalidDataException>(()=>policy.Bind(prior));
            Assert.Equal(slot,policy.Bind(active).XrayBinding);
            Assert.Equal(prior.AwgBinding,policy.Bind(active).AwgBinding);
            Assert.False(RuntimePaths.CreateProbes(active,true).Single(p=>p.Id==Channel.Xray).Available);
            var probes=RestrictedMetrics.Probes(home,active);
            Assert.Equal(6,probes.Count);
            var probe=Assert.IsType<XraySession>(probes.Single(p=>p.Id==Channel.Xray));
            Assert.Equal(ProbeState.Skipped,(await probe.MeasureAsync(Guid.NewGuid(),default)).State);
            var permit=new XraySession.Permit(id,slot,home.Consent!.AcceptedAtUtc!.Value,now,now.AddHours(1),
                Guid.NewGuid(),7,"192.0.2.5","192.0.2.6",443,"192.0.2.3",target.Url,target.ConnectAddress!,
                new string('A',64),Guid.NewGuid(),"control.invalid",RandomNumberGenerator.GetBytes(32),
                RandomNumberGenerator.GetBytes(8));
            var cipher=XraySession.Seal(permit);
            var opened=XraySession.Open(cipher,id,slot);
            Assert.True(XraySession.Valid(opened,target,now));
            Assert.False(XraySession.Valid(opened,target,permit.UntilUtc.AddSeconds(-15)));
            Assert.False(XraySession.Valid(opened,target with {ConnectAddress="192.0.2.7"},now));
            Assert.Throws<CryptographicException>(()=>
            {
                if (OperatingSystem.IsWindows()) XraySession.Open(cipher,id,Guid.NewGuid());
            });
            using var doc=JsonDocument.Parse(XraySession.Profile(opened));
            Assert.Equal("vless",doc.RootElement.GetProperty("outbounds")[0].GetProperty("protocol").GetString());
            File.WriteAllBytes(XraySession.FileName(home,slot),XraySession.Seal(permit with {UntilUtc=now}));
            Assert.Equal("agent_configuration",(await probe.MeasureAsync(Guid.NewGuid(),default)).Code);
        }
        finally {Directory.Delete(home.Root,true);}
    }
}
