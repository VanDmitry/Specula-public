using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

// Keep cold process starts independent of unrelated disk and worker stress.
// The two live responders still run concurrently with the same frame limits.
[CollectionDefinition("Responder lifecycle",DisableParallelization=true)]
public sealed class ResponderLifecycleCollection { }

[Collection("Responder lifecycle")]
public sealed class SshLifecycleTests(Xunit.Abstractions.ITestOutputHelper output) : IDisposable
{
    readonly string folder=Directory.CreateTempSubdirectory("Specula-Lifecycle-").FullName;
    public void Dispose()=>Directory.Delete(folder,true);
    sealed class ShiftClock : TimeProvider
    {
        public TimeSpan Offset;
        public override DateTimeOffset GetUtcNow()=>DateTimeOffset.UtcNow+Offset;
    }

    [DeliveryTests.PairTheory]
    [InlineData(0)]
    [InlineData(1)]
    [SupportedOSPlatform("windows")]
    public async Task SshProcessIndependentLossAndDurableEvidence(int offline)
    {
        using var scenario=new DeliveryTests();
        await scenario.RunIndependentLoss(offline,output);
    }

    [DeliveryTests.PairTheory]
    [InlineData(0)]
    [InlineData(1)]
    [SupportedOSPlatform("windows")]
    public async Task SshLifecyclePressureAndClock(int side)
    {
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct=limit.Token;
        var root=Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"../../../../.."));
        SshSource[] roles=[new(1,"vad",3,1),new(2,"control",3,2)];
        var clock=new ShiftClock();
        using var q=new SshReports(folder,roles[side],1);
        using var other=new SshReports(folder,roles[1-side],16);
        using var centre=new SshReports(Path.Combine(folder,"centre"),roles[side],10);
        await using var a=new SshResponderHost(root,roles[side],q,clock);
        await using var b=new SshResponderHost(root,roles[1-side],other);
        async Task<SshResponderFeed.Ready> Launch(SshResponderHost host,int requested,int? error)
        {
            var elapsed=Stopwatch.StartNew();
            try { return await host.Start(requested,error,ct); }
            finally { output.WriteLine($"Responder startup {elapsed.ElapsedMilliseconds} ms"); }
        }
        var first=await Launch(a,0,5);
        int port=first.Port;
        var second=await Launch(b,port,5);
        async Task<SshPair> Probe()
        {
            using var observer=new DeliveryTests.SshWorker("paired");
            var pins=new[]{first.Public,second.Public};
            if (side==1) Array.Reverse(pins);
            await observer.Input.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(new { port,epoch=3,pins }),ct);
            await observer.Input.WriteAsync("\n"u8.ToArray(),ct);
            await observer.Input.FlushAsync(ct);
            var pair=await JsonSerializer.DeserializeAsync<SshPair>(observer.Output,Wire.Options,ct);
            observer.End();
            return Assert.IsType<SshPair>(pair);
        }
        SshReport Transfer()
        {
            var r=Assert.Single(q.Pending());
            q.Acknowledge(centre.Accept(roles[side],r)!);
            return r;
        }
        Assert.False(await a.Tick(ct));
        Assert.Equal("full",a.State);
        var initial=await Probe();
        Assert.Equal("both_verified",SshComparison.Pair(initial,1,3,3000));
        Assert.False(await a.Tick(ct));
        Assert.False(await a.Stop(ct));
        Assert.Equal("draining",a.State);
        Assert.True(await b.Tick(ct));
        Assert.NotNull(Transfer().Coverage);
        Assert.True(await a.Stop(ct));
        Assert.Equal((side==0?initial.Vad:initial.Control).Tag,Transfer().Event!.Tag);
        var old=first;
        first=await Launch(a,port,5);
        Assert.False(old.Public.SequenceEqual(first.Public));
        var pair=await Probe();
        Assert.Equal("both_verified",SshComparison.Pair(pair,1,3,3000));
        clock.Offset=TimeSpan.FromSeconds(2);
        Assert.False(await a.Tick(ct));
        Assert.Null(Transfer().Event!.ClockErrorMs);
        Assert.False(await a.Tick(ct));
        Assert.False(Transfer().Coverage!.Ready);
        Assert.Equal("unknown",centre.Assess(side==0?pair.Vad:pair.Control,50).Link.State);
        Assert.True(await b.Tick(ct));
        Assert.Equal(2,other.Pending().Count(r=>r.Event!=null));
        Assert.True(await a.Stop(ct));
        Assert.True(await b.Stop(ct));
        Assert.True(await b.Stop(ct));
        first=await Launch(a,port,null);
        Assert.False(await a.Tick(ct));
        Assert.False(Transfer().Coverage!.Ready);
        Assert.True(await a.Stop(ct));
        foreach (var ip in new[]{IPAddress.Loopback,IPAddress.Parse("127.0.0.2")})
        {
            using var released=new TcpListener(ip,port);
            released.Start();
        }
    }
}

public sealed class SshHistoryTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [Fact]
    public void SshHistoryBoundedAndRecoverable()
    {
        var path=Directory.CreateTempSubdirectory("C6-U07-").FullName;
        try
        {
            const int n=1024;
            var source=new SshSource(1,"vad",3,1);
            var end=DateTimeOffset.UtcNow;
            var c=new SshCoverage(1,"vad",3,Guid.NewGuid(),1,end.AddHours(-1),end,true,0,0,0,0,false);
            var last=new SshReport(Guid.NewGuid(),null,c);
            var sw=Stopwatch.StartNew();
            using (var history=new SshReports(path,source,n))
            {
                for (int i=1;i<n;i++)
                    Assert.NotNull(history.Accept(source,new(Guid.NewGuid(),null,c with { ThroughUtc=end.AddSeconds(-i) })));
                Assert.NotNull(history.Accept(source,last));
            }
            output.WriteLine($"writes {n}: {sw.ElapsedMilliseconds} ms");
            sw.Restart();
            using (var history=new SshReports(path,source,n))
            {
                Assert.Equal((n,n),history.Usage);
                Assert.Equal("full",history.Health(end,TimeSpan.FromMinutes(1)).State);
                output.WriteLine($"reopen and health: {sw.ElapsedMilliseconds} ms");
                Assert.NotNull(history.Accept(source,last));
                Assert.Throws<SshCapacityException>(()=>history.Accept(source,last with { Id=Guid.NewGuid() }));
                Assert.Null(history.Accept(source,last with { Coverage=c with { Missing=1 } }));
                Assert.True(history.Conflict(last.Id));
            }
            using var expanded=new SshReports(path,source,n+2);
            Assert.Equal("conflict",expanded.Health(end,TimeSpan.FromMinutes(1)).State);
            Assert.NotNull(expanded.Accept(source,last with { Id=Guid.NewGuid() }));
            Assert.Equal(n,expanded.Pending().Length);
            output.WriteLine($"bytes: {Directory.EnumerateFiles(path,"*",SearchOption.AllDirectories).Sum(p=>new FileInfo(p).Length)}");
        }
        finally { Directory.Delete(path,true); }
    }
}
