using System.Security.Cryptography;
using System.Text;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

// Loopback fixture only. C0 owns production endpoint and source registration.
internal sealed class SshTestReceiver : IDisposable
{
    readonly SshSource[] sources=[new(1,"vad",3,1),new(2,"control",3,2)];
    readonly string[] tokens=[NewToken(),NewToken()];
    readonly SshReports[] stores;
    static string NewToken()=>Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    internal SshTestReceiver(string directory,WebApplication app)
    {
        SshInbox.Sender Sender(int i)=>new(sources[i],FieldArchive.Digest(Encoding.ASCII.GetBytes(tokens[i])));
        inbox=new(Path.Combine(directory,"ssh-inbox"),Sender(0),Sender(1),_=>true);
        stores=sources.Select(inbox.For).ToArray();
        inbox.Configure(app);
    }

    readonly SshInbox inbox;
    internal async Task Transfer(Uri url,string pins,RelayTransport[] routes,CancellationToken ct)
    {
        var sample=(await SshEvidenceTests.Cases()).Single(x=>x.Case=="ok");
        for (int i=0;i<2;i++)
        {
            var source=sources[i];
            var e=sample.Events.Single(x=>x.Source==source.Id);
            var c=sample.Coverage.Single(x=>x.Source==source.Id);
            using var primary=new SshReportSender(url,pins,routes[0].Connect,source,()=>tokens[i]);
            using var reserve=new SshReportSender(url,pins,routes[1].Connect,source,()=>tokens[i]);
            using var wrong=new SshReportSender(url,pins,routes[0].Connect,source,()=>tokens[1-i]);
            var report=new SshReport(e.EventId,e,null);
            Assert.Equal(System.Net.HttpStatusCode.Forbidden,
                (await Assert.ThrowsAsync<HttpRequestException>(()=>wrong.Send(report,ct))).StatusCode);
            var path=Path.Combine(pins,"ssh-sender");
            using (var queue=new SshReports(path,source))
            {
                queue.Accept(source,report);
                await primary.Send(report,ct); // Lose the ACK between HTTP and the durable queue.
            }
            using var reopened=new SshReports(path,source);
            var original=Assert.Single(reopened.Pending());
            reopened.Acknowledge(await reserve.Send(original,ct));
            Assert.Empty(reopened.Pending());
            Assert.Single(stores[i].Pending());
            var coverage=new SshReport(Guid.NewGuid(),null,c with { Queued=0 });
            reopened.Accept(source,coverage);
            reopened.Acknowledge(await reserve.Send(coverage,ct));
            var stored=stores[i].Pending();
            Assert.Equal(2,stored.Length);
            var leg=i==0?sample.Pair.Vad:sample.Pair.Control;
            var link=SshComparison.Correlate(leg,source,stored.Select(r=>r.Event).OfType<SshServerEvent>(),
                stored.Single(r=>r.Coverage!=null).Coverage,50);
            Assert.Equal("both_confirmed",link.State);
        }
    }

    public void Dispose()=>inbox.Dispose();

    internal async Task ExerciseConflict(Uri url,string pins,CancellationToken ct)
    {
        var source=sources[0];
        async ValueTask<Stream> Connect(CancellationToken token)
        {
            var socket=new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream,
                System.Net.Sockets.ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(System.Net.IPAddress.Loopback,url.Port,token);
                return new System.Net.Sockets.NetworkStream(socket,true);
            }
            catch { socket.Dispose(); throw; }
        }
        var now=DateTimeOffset.UtcNow;
        var info=new SshCoverage(source.Id,source.Role,source.Epoch,Guid.NewGuid(),1,now,now,true,0,0,0,0,false);
        var original=new SshReport(Guid.NewGuid(),null,info);
        var disputed=original with { Coverage=info with { Missing=1 } };
        var later=new SshReport(Guid.NewGuid(),null,info with { Restarts=1 });
        var spool=Path.Combine(pins,"outgoing");
        using var sender=new SshReportSender(url,pins,Connect,source,()=>tokens[0]);
        using var wrong=new SshReportSender(url,pins,Connect,source,()=>tokens[1]);
        await sender.Send(original,ct);
        using (var queue=new SshReports(spool,source))
        {
            queue.Accept(source,disputed);
            await Assert.ThrowsAsync<HttpRequestException>(()=>wrong.DeliverOne(queue,ct));
            Assert.False(queue.Conflict(original.Id));
            Assert.Equal(EvidenceDelivery.Conflict,await sender.DeliverOne(queue,ct));
            queue.Accept(source,later);
            await sender.Send(later,ct); // Simulate process loss before the durable ACK.
        }
        using var reopened=new SshReports(spool,source);
        Assert.True(reopened.Conflict(original.Id) && stores[0].Conflict(original.Id));
        Assert.Equal(EvidenceDelivery.Confirmed,await sender.DeliverOne(reopened,ct));
        Assert.Equal(EvidenceDelivery.Empty,await sender.DeliverOne(reopened,ct));
        Assert.Equal(later,Assert.Single(stores[0].Pending()));
        Assert.Empty(stores[1].Pending());
    }
}

public sealed partial class DeliveryTests
{
    [Fact]
    public async Task SshConflictedReportDoesNotBlockLaterCoverage()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var leaf=TemporaryLeaf();
        var builder=WebApplication.CreateSlimBuilder();
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k=>k.Listen(System.Net.IPAddress.Loopback,0,o=>o.UseHttps(leaf)));
        await using var app=builder.Build();
        using var receiver=new SshTestReceiver(folder,app);
        await app.StartAsync(limit.Token);
        try
        {
            var url=new Uri(app.Urls.Single());
            File.WriteAllBytes(Path.Combine(folder,$"{url.Host}-{url.Port}.cer"),leaf.RawData);
            await receiver.ExerciseConflict(url,folder,limit.Token);
        }
        finally { await app.StopAsync(); }
    }
}
