using System.Diagnostics;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed class SshRecoveryTests(Xunit.Abstractions.ITestOutputHelper output) : IDisposable
{
    readonly string root=Directory.CreateTempSubdirectory("C6-U07-").FullName;
    public void Dispose()=>Directory.Delete(root,true);
    static readonly SshSource A=new(1,"vad",3,1);
    static readonly DateTimeOffset Start=DateTimeOffset.UtcNow;
    static readonly Guid Boot=Guid.NewGuid();
    static SshReport Sample(int i=1,long epoch=3)=>new(Guid.NewGuid(),null,
        new(1,"vad",epoch,Boot,1,Start.AddMinutes(-1),Start.AddSeconds(i),true,0,0,0,0,false));
    static SshLeg Leg()=>new("vad",Guid.NewGuid(),3,"ssh_transport_v1",
        new(1,1,1,1,12345,4,1,"physical",1,true),Start,10,1,null,
        [new("tcp",9),new("ident",15),new("kexinit",23),new("host_verified",33),
            new("newkeys_both",35),new("service_accept",44)],
        "ssh_transport_verified",null,null,44,44,new string('A',64));

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void InterruptedWriteConflictAndReceipt(int stage)
    {
        void Fail(int step) { if (step==stage) throw new IOException(); }
        var report=Sample();
        var leg=Leg();
        using (var first=new SshReports(root,A){Interrupt=Fail})
        {
            Assert.Throws<IOException>(()=>first.Accept(A,report));
            Assert.Equal("unreadable",first.Assess(leg,50).Coverage);
        }
        using (var recovered=new SshReports(root,A){Interrupt=Fail})
        {
            Assert.Equal(report.Verify(A),recovered.Accept(A,report));
            Assert.Single(recovered.Pending());
            Assert.Equal("no_match",recovered.Assess(leg,50, budgetMs:1000).Link.State);
            Assert.Throws<IOException>(()=>recovered.Accept(A,report with { Coverage=report.Coverage! with { Missing=1 } }));
        }
        var extra=Sample(2);
        using (var again=new SshReports(root,A))
        {
            Assert.Equal("conflict",again.Assess(leg,50,budgetMs:1000).Link.State);
            var receipt=again.Accept(A,extra)!;
            again.Interrupt=Fail;
            Assert.Throws<IOException>(()=>again.Acknowledge(receipt));
        }
        using var last=new SshReports(root,A);
        Assert.Empty(last.Pending());
        Assert.True(last.Conflict(report.Id));
        Assert.Equal(1,last.SharedUsage.Used);
    }

    [Fact]
    public void SharedGenerationQuotaAndLoss()
    {
        var next=A with { Epoch=4 };
        var first=Sample();
        var second=Sample(2,4);
        var leg=Leg();
        using (var old=new SshReports(root,A,5,2))
        using (var current=new SshReports(root,next,5,2))
        {
            old.Accept(A,first);
            current.Accept(next,second);
            Assert.Equal((2,2),old.SharedUsage);
            Assert.Equal("full",old.Assess(leg,50,budgetMs:1000).Coverage);
            Assert.Throws<SshCapacityException>(()=>current.Accept(next,Sample(3,4)));
            Assert.NotNull(old.Accept(A,first));
            current.Acknowledge(second.Verify(next));
            Assert.Equal("no_match",old.Assess(leg,50,budgetMs:1000).Link.State);
            File.Delete(Assert.Single(Directory.GetFiles(Path.Combine(root,"1-3"),"*.report")));
            Assert.Equal("unreadable",old.Assess(leg,50,budgetMs:1000).Coverage);
        }
        using var broken=new SshReports(root,A,5,2);
        Assert.Equal("unreadable",broken.RecoveryError);
        Assert.Equal("no_coverage",broken.Assess(leg,50).Link.State);
        Assert.Throws<InvalidDataException>(()=>broken.Accept(A,first));
    }

    [Fact]
    public void PendingGenerationReservesSpaceAndDamagedHeadBlocksConfidence()
    {
        var next=A with { Epoch=4 };
        var first=Sample();
        using (var history=new SshReports(root,A,5,1))
        {
            history.Interrupt=step=>{ if (step==1) throw new IOException(); };
            Assert.Throws<IOException>(()=>history.Accept(A,first));
        }
        using var current=new SshReports(root,next,5,1);
        Assert.Equal((1,1),current.SharedUsage);
        Assert.Throws<SshCapacityException>(()=>current.Accept(next,Sample(2,4)));
        using (var reopened=new SshReports(root,A,5,1))
            Assert.Equal(first.Verify(A),reopened.Accept(A,first));
        File.WriteAllText(Path.Combine(root,"1-3","history.head"),"{}");
        using var damaged=new SshReports(root,A,5,1);
        Assert.Equal("unreadable",damaged.Assess(Leg(),50,budgetMs:1000).Coverage);
        Assert.Throws<InvalidDataException>(()=>current.Accept(next,Sample(2,4)));
    }

    [Fact]
    public void EmptyGenerationsAreBounded()
    {
        for (int i=1;i<=64;i++)
        {
            using var store=new SshReports(root,A with { Epoch=i });
            Assert.Equal(0,store.SharedUsage.Used);
        }
        Assert.Throws<SshCapacityException>(()=>new SshReports(root,A with { Epoch=65 }));
        using var reopened=new SshReports(root,A);
        Assert.Equal(0,reopened.SharedUsage.Used);
    }

    [Fact]
    public async Task CancelledReaderCannotResumeAgainstLaterHistory()
    {
        using var journal=new SshReports(root,A);
        using var entered=new ManualResetEventSlim();
        using var release=new ManualResetEventSlim();
        using var stop=new CancellationTokenSource();
        journal.Interrupt=stage=>
        {
            if (stage!=1) return;
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(8))) throw new IOException();
        };
        var write=Task.Factory.StartNew(()=>journal.Accept(A,Sample()),CancellationToken.None,
            TaskCreationOptions.LongRunning,TaskScheduler.Default);
        var stale=0;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            var read=journal.ReadWithinAsync(()=>Interlocked.Increment(ref stale),()=>-1,3000,stop.Token);
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>read);
        }
        finally { release.Set(); await write; }
        using var until=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (await journal.ReadWithinAsync(()=>1,()=>0,500,until.Token)==0)
            await Task.Delay(10,until.Token);
        Assert.Equal(0,Volatile.Read(ref stale));
    }

    [Fact]
    public async Task BudgetWhileWriterStalled()
    {
        using var journal=new SshReports(root,A);
        using var entered=new ManualResetEventSlim();
        using var release=new ManualResetEventSlim();
        journal.Interrupt=stage=>
        {
            if (stage!=1) return;
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(8))) throw new IOException();
        };
        var write=Task.Run(()=>journal.Accept(A,Sample()));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            var sw=Stopwatch.StartNew();
            var assessment=await journal.AssessWithinAsync(Leg(),50,20);
            output.WriteLine($"stalled writer 20 ms budget: {sw.ElapsedMilliseconds} ms");
            Assert.Equal(("timeout","no_coverage"),(assessment.Coverage,assessment.Link.State));
        }
        finally { release.Set(); await write; }
    }

    [Fact]
    public async Task MeasureRebuildAndWarmReads()
    {
        var leg=Leg();
        var sw=Stopwatch.StartNew();
        using (var history=new SshReports(root,A,2048))
        {
            for (int i=1;i<=1024;i++)
            {
                history.Accept(A,Sample(i));
                if (i is 128 or 1024)
                {
                    output.WriteLine($"write through {i}: {sw.ElapsedMilliseconds} ms");
                    sw.Stop();
                    await Measure(history,i);
                    sw.Start();
                }
            }
        }
        sw.Restart();
        using var reopened=new SshReports(root,A,2048);
        Assert.Equal("ready",reopened.Health(Start.AddSeconds(1024),TimeSpan.FromSeconds(10)).State);
        output.WriteLine($"rebuild and health: {sw.ElapsedMilliseconds} ms");
        await Measure(reopened,1024);

        async Task Measure(SshReports history,int size)
        {
            List<double> samples=[];
            for (int i=0;i<50;i++)
            {
                var watch=Stopwatch.StartNew();
                var result=await history.AssessWithinAsync(leg,50,500);
                samples.Add(watch.Elapsed.TotalMilliseconds);
                Assert.Equal("no_match",result.Link.State);
            }
            samples.Sort();
            output.WriteLine($"{size}, n=50 p50={samples[24]:F2} p95={samples[47]:F2} max={samples[49]:F2} ms");
        }
    }
}
