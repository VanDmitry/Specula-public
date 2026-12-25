using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed partial class DeliveryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ObserverBootstrapPairingRequiresOptInProofAndExactOrder(bool allowPairing)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct=deadline.Token;
        using var lab=new ProfileLab(requireAwgApproval:true,requireXrayApproval:true,journaled:true);
        using var cert=TemporaryLeaf();
        var builder=WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k=>k.Listen(IPAddress.Loopback,0,o=>o.UseHttps(cert)));
        await using var app=builder.Build();
        ProfileEndpoint.ConfigureAssignments(app,lab.Centre,lab.First.Recipient,allowPairing);
        await app.StartAsync(ct);
        try
        {
            var service=new Uri(Assert.Single(app.Urls));
            File.WriteAllBytes(Path.Combine(folder,$"{service.Host}-{service.Port}.cer"),cert.RawData);
            async ValueTask<Stream> Open(CancellationToken cancel)
            {
                var socket=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(IPAddress.Loopback,service.Port,cancel);
                    return new NetworkStream(socket,ownsSocket:true);
                }
                catch { socket.Dispose(); throw; }
            }
            using var channel=new ProfileChannel(service,folder,Open,lab.A,()=>lab.Proof.ToArray(),()=>true,ct);
            using var stranger=new ProfileChannel(service,folder,Open,lab.A,()=>lab.Other.ToArray(),()=>true,ct);
            Assert.Null(channel.AssignedAwg(lab.First.Recipient,lab));
            var assignment=Assert.IsType<AwgAssignment>(lab.Centre.ApproveAwg(lab.First,Guid.NewGuid(),
                TimeSpan.FromHours(1),TimeSpan.FromMinutes(3)));
            Assert.Equal(assignment,channel.AssignedAwg(lab.First.Recipient,lab));
            var marker=RandomNumberGenerator.GetBytes(32);
            void Expect(HttpStatusCode code,Action send)=>
                Assert.Equal(code,Assert.Throws<HttpRequestException>(send).StatusCode);
            if (!allowPairing)
            {
                Expect(HttpStatusCode.NotFound,()=>channel.PairAwg(assignment,marker,lab));
                Assert.Empty(lab.Live);
                return;
            }
            Expect(HttpStatusCode.Forbidden,()=>stranger.PairAwg(assignment,marker,lab));
            Expect(HttpStatusCode.Conflict,()=>channel.PairAwg(assignment with {Recipient=Guid.NewGuid()},marker,lab));
            Expect(HttpStatusCode.Conflict,()=>channel.PairAwg(assignment with
                {Order=assignment.Order with {UntilUtc=assignment.Order.UntilUtc.AddSeconds(1)}},marker,lab));
            Assert.Empty(lab.Live);
            channel.PairAwg(assignment,marker,lab);
            channel.PairAwg(assignment,marker,lab);
            Expect(HttpStatusCode.Conflict,()=>channel.PairAwg(assignment,RandomNumberGenerator.GetBytes(32),lab));
            Assert.Equal(1,lab.Creates);
            Assert.Equal(0,lab.Permits);
            Assert.True(lab.Centre.Revoke(assignment.Order.Slot,1));
            Expect(HttpStatusCode.Conflict,()=>channel.PairAwg(assignment,marker,lab));
            Assert.Empty(lab.Live);
        }
        finally { await app.StopAsync(); }
    }
}
