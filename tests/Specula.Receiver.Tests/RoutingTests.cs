using System.Net;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed partial class DeliveryTests
{
    [Fact]
    public void CountUniqueUsersAndPersistRecoveryWithoutTreatingControlAsTraffic()
    {
        var clock=new Clock(start);
        var path=Path.Combine(folder,"routes");
        var monitor=new RelayMonitor(path,clock);
        void Check(bool up)=>monitor.Observe(Relay.Primary,new(clock.Now,true,up,TimeSpan.FromMilliseconds(20)));
        Check(false);
        monitor.Observe(Relay.Standby,new(start,true,true,TimeSpan.Zero));
        Assert.Equal(0,monitor.View().Standby.Users);
        Assert.False(monitor.View().Primary.Last?.CentreReady);
        var other=Guid.NewGuid();
        clock.Now+=DeliveryCycle.Cadence;
        var attempt=clock.Now;
        monitor.Record(node,Relay.Standby,false,start,attempt);
        monitor.Record(node,Relay.Standby,false);
        Assert.Null(monitor.View().Incident.Archive);
        monitor.Record(other,Relay.Standby,true);
        Assert.Equal(2,monitor.View().Standby.Users);
        Check(true);
        Assert.Null(monitor.View().Incident.Recovered);
        clock.Now+=DeliveryCycle.Cadence;
        Check(true);
        Assert.True(monitor.View().Standby.Stale);
        Assert.Equal(2,monitor.View().Incident.Peak);
        Assert.Equal(clock.Now,monitor.View().Incident.Recovered);
        Assert.Null(monitor.View().Incident.Returned);
        monitor.Record(node,Relay.Primary,false);
        Assert.Null(monitor.View().Incident.Returned);
        monitor.Record(other,Relay.Primary,false);
        var restored=new RelayMonitor(path,clock);
        var report=restored.View();
        Assert.Equal(new Incident(start,attempt,attempt,attempt,2,clock.Now,clock.Now),report.Incident);
        Assert.Equal(2,report.Primary.Users);
        clock.Now+=RoutedExchange.Freshness;
        Assert.True(restored.View().Primary.Stale);
        Assert.Equal(0,restored.View().Primary.Users);
    }

    sealed class PathStub(Store store, Clock clock) : IExchange
    {
        public int Beats, Uploads;
        public bool Fresh;
        public async Task<(HeartbeatReply Reply,bool Fresh)> BeatWithCapabilities(Heartbeat message,CancellationToken ct)
            => (await Beat(message,ct),Fresh);
        public bool LoseAck, Down, Forbidden;
        public Task<HeartbeatReply> Beat(Heartbeat message,CancellationToken ct)
        {
            Beats++;
            if (Forbidden) throw new HttpRequestException(null,null,HttpStatusCode.Forbidden);
            if (Down) throw new HttpRequestException();
            return Task.FromResult(store.Receive(message,clock.Now));
        }
        public Task<StorageReceipt> Push(Upload upload,CancellationToken ct)
        {
            Uploads++;
            if (Down) throw new HttpRequestException();
            var receipt=store.Put(upload.Node,upload.Part,upload.Body,upload.Sha256,clock.Now);
            if (LoseAck) throw new IOException();
            return Task.FromResult(receipt ?? throw new InvalidDataException());
        }
    }

    [Fact]
    public async Task SingleCycleRetainsExactPartAcrossLostReceiptAndDualOutage()
    {
        using var store=new Store(Hub,isCentre:true);
        var clock=new Clock(start);
        var a=new PathStub(store,clock){LoseAck=true};
        var b=new PathStub(store,clock){Down=true};
        var link=new RoutedExchange(a,b,clock);
        var cycle=new DeliveryCycle(Home,node,start,start,link,clock);
        await cycle.Tick(start,default);
        var queue=await Queue();
        var part=queue.Read(Assert.Single(queue.Parts()));
        await DeliveryCycle.SealAtBoundary(Home,node,new Journal(Home.JournalPath,5000000),start,default);
        await Assert.ThrowsAsync<IOException>(()=>cycle.Drain(default));
        Assert.Single(store.List(node));
        Assert.Equal(start,link.FirstFailure);
        Assert.Null(link.FirstStandbyAttempt);
        await cycle.Tick(start,default);
        Assert.Equal((1,1,0,0),(a.Beats,a.Uploads,b.Beats,b.Uploads));
        clock.Now+=DeliveryCycle.Cadence;
        await Assert.ThrowsAsync<HttpRequestException>(()=>cycle.Tick(start,default));
        Assert.Equal(clock.Now,link.FirstStandbyAttempt);
        Assert.Null(link.FirstStandbyReply);
        Assert.Null(link.FirstStandbyArchive);
        Assert.Equal(part.Body,queue.Read(Assert.Single(queue.Parts())).Body);
        b.Down=false;
        clock.Now+=DeliveryCycle.Cadence;
        await cycle.Tick(start,default);
        Assert.Equal(clock.Now,link.FirstStandbyReply);
        Assert.Null(link.FirstStandbyArchive);
        await cycle.Drain(default);
        Assert.Equal(clock.Now,link.FirstStandbyArchive);
        Assert.Empty(queue.Parts());
        Assert.Single(store.List(node));
        Assert.Equal(part.Body,store.Get(node,part.Part));
        Assert.Equal((1,1,2,1),(a.Beats,a.Uploads,b.Beats,b.Uploads));
    }

    [Fact]
    public async Task ControlChecksAreNotUsersAndReturnNeedsFreshCentreEvidence()
    {
        using var store=new Store(Hub,isCentre:true);
        var clock=new Clock(start);
        var a=new PathStub(store,clock){Down=true};
        var b=new PathStub(store,clock);
        var link=new RoutedExchange(a,b,clock);
        Task<HeartbeatReply> Beat()=>link.Beat(new(node,Guid.NewGuid(),clock.Now,null,0,null,"observing"),default);
        void Check(bool ready)=>link.Observe(Relay.Primary,new(clock.Now,true,ready,TimeSpan.FromMilliseconds(20)));
        await Assert.ThrowsAsync<HttpRequestException>(Beat);
        Check(false);
        Assert.Null(link.FirstStandbyAttempt);
        a.Down=false;
        clock.Now+=DeliveryCycle.Cadence;
        Check(true);
        Assert.Throws<InvalidDataException>(()=>Check(true));
        await Beat();
        clock.Now+=DeliveryCycle.Cadence*2;
        Assert.Null(link.Current(Relay.Primary));
        Check(true);
        await Beat();
        Assert.Equal((1,2),(a.Beats,b.Beats));
        clock.Now+=DeliveryCycle.Cadence;
        Check(true);
        Assert.Equal(clock.Now,link.StablePrimary);
        Assert.Null(link.Returned);
        await Beat();
        Assert.Equal(clock.Now,link.Returned);
        Assert.Equal((2,2),(a.Beats,b.Beats));
        Assert.Equal(Relay.Primary,link.Selected);
    }

    [Fact]
    public async Task NoFallbackOnRevocationOrCancellation()
    {
        using var store=new Store(Hub,isCentre:true);
        var clock=new Clock(start);
        var a=new PathStub(store,clock){Forbidden=true};
        var b=new PathStub(store,clock);
        var link=new RoutedExchange(a,b,clock);
        var beat=new Heartbeat(node,Guid.NewGuid(),clock.Now,null,0,null,"observing");
        await Assert.ThrowsAsync<HttpRequestException>(()=>link.Beat(beat,default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>link.Beat(beat,new(true)));
        Assert.Null(link.FirstFailure);
        Assert.Equal((1,0),(a.Beats,b.Beats));
        Assert.Equal(Relay.Primary,link.Selected);
    }
    [Fact]
    public async Task EvidenceRouteRejectsFlappingAndStaleRecoveryAfterRestart()
    {
        using var store=new Store(Hub,isCentre:true);
        var clock=new Clock(start);
        var a=new PathStub(store,clock){Down=true};
        var b=new PathStub(store,clock);
        var state=Path.Combine(folder,"selected");
        var link=new RoutedExchange(a,b,clock,state);
        Task<HeartbeatReply> Beat()=>link.Beat(new(node,Guid.NewGuid(),clock.Now,null,0,null,"observing"),default);
        int checks=0;
        Task Probe(bool ready)=>link.CheckRecovery(_=>
        {
            checks++;
            return Task.FromResult(new RouteSample(clock.Now,true,ready,TimeSpan.Zero));
        },default);
        await Assert.ThrowsAsync<HttpRequestException>(Beat);
        await Probe(true);
        clock.Now+=DeliveryCycle.Cadence;
        link=new RoutedExchange(a,b,clock,state);
        await Probe(true);
        await Beat();
        Assert.Equal(Relay.Standby,link.Selected);
        for (int i=0;i<6;i++)
        {
            clock.Now+=DeliveryCycle.Cadence;
            await Probe(i%2!=0);
            await Beat();
        }
        Assert.Equal(1,a.Beats);
        clock.Now+=DeliveryCycle.Cadence;
        await Probe(true);
        await Assert.ThrowsAsync<HttpRequestException>(Beat);
        Assert.Null(link.Returned);
        Assert.Null(link.StablePrimary);
        Assert.Equal(Relay.Standby,link.Selected);
        for (int i=0;i<3;i++) { clock.Now+=TimeSpan.FromSeconds(1); await Probe(true); await Beat(); }
        Assert.Equal((9,2,10),(checks,a.Beats,b.Beats));
        a.Down=false;
        for (int i=0;i<2;i++)
        {
            clock.Now+=DeliveryCycle.Cadence;
            await Probe(true);
            await Beat();
        }
        Assert.Equal((3,11),(a.Beats,b.Beats));
        Assert.Equal(Relay.Primary,new RoutedExchange(a,b,clock,state).Selected);
        File.WriteAllBytes(state,[0]);
        Assert.Throws<InvalidDataException>(()=>new RoutedExchange(a,b,clock,state));
    }

    [Fact]
    public async Task RefusedRegistrationCannotConfirmReturn()
    {
        using var store=new Store(Hub,isCentre:true);
        var clock=new Clock(start);
        var main=new PathStub(store,clock);
        var link=new RoutedExchange(main,new PathStub(store,clock),clock,Path.Combine(folder,"route-choice"));
        link.Failed(Relay.Primary);
        Assert.False(await link.Register(_=>false,default));
        Assert.Null(link.FirstStandbyReply);
        link.Observe(Relay.Primary,new(clock.Now,true,true,TimeSpan.Zero));
        clock.Now+=DeliveryCycle.Cadence;
        link.Observe(Relay.Primary,new(clock.Now,true,true,TimeSpan.Zero));
        Assert.False(await link.Register(route=>{Assert.Equal(Relay.Primary,route);return false;},default));
        Assert.Equal(Relay.Standby,link.Selected);
        Assert.Null(link.Returned);
        Assert.True(await link.Register(route=>route==Relay.Primary,default));
        Assert.Equal(Relay.Primary,link.Selected);
        Assert.Equal(clock.Now,link.Returned);
    }

    [Fact]
    public async Task CapabilityFollowsTheReplyingRouteAfterRestart()
    {
        using var store=new Store(Hub,isCentre:true);
        var clock=new Clock(start);
        var primary=new PathStub(store,clock){Fresh=true};
        var backup=new PathStub(store,clock);
        var state=Path.Combine(folder,"route-capabilities");
        IExchange route=new RoutedExchange(primary,backup,clock,state);
        async Task<bool> Send()
        {
            var beat=new Heartbeat(node,Guid.NewGuid(),clock.Now,null,0,null,"observing");
            var result=await route.BeatWithCapabilities(beat,default);
            Assert.Equal(beat.Beat,result.Reply.Centre?.Beat);
            return result.Fresh;
        }
        Assert.True(await Send());
        clock.Now+=DeliveryCycle.Cadence;
        primary.Down=true;
        await Assert.ThrowsAsync<HttpRequestException>(Send);
        Assert.Equal(0,backup.Beats);
        route=new RoutedExchange(primary,backup,clock,state);
        clock.Now+=DeliveryCycle.Cadence;
        Assert.False(await Send());
        backup.Fresh=true;
        clock.Now+=DeliveryCycle.Cadence;
        Assert.True(await Send());
        Assert.Equal((2,2),(primary.Beats,backup.Beats));
    }
}
