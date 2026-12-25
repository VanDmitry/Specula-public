using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed class SshRoundTests : IDisposable
{
    readonly string folder=Directory.CreateTempSubdirectory("C6-Slot-").FullName;
    readonly SshPlan plan=new(3,1,2,DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddMinutes(1));
    SshPermission permission=new("external",true,true,false,false,false);
    readonly SshRoundKey key=new(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid());
    int calls;
    public void Dispose()=>Directory.Delete(folder,true);

    static SshBinding? Lookup(long epoch,int id,string role) => new(id,id,id,id,12345,4,1,"system",null,false);
    Task<SshLeg> Failure(SshAttempt a,CancellationToken ct)
    {
        Interlocked.Increment(ref calls);
        return Task.FromResult(new SshLeg(a.Role,a.Id,a.Epoch,"ssh_transport_v1",a.Binding,a.StartUtc,a.OffsetMs,
            1,null,[],"ssh_transport_failed","tcp","timeout",10,null,null));
    }

    Task<SshSlot> Run(int capacity=2,SshPlan? current=null,Func<long,int,string,SshBinding?>? lookup=null,
        Func<SshAttempt,CancellationToken,Task<SshLeg>>? probe=null,SshRoundKey? round=null) =>
        new SshRound(folder,TimeProvider.System).Run(round??key,current??plan,()=>permission,
            lookup??Lookup,probe??Failure,capacity,TimeSpan.FromSeconds(4),default);

    [Fact]
    public async Task BrokenSlotCannotGenerateAnotherPair()
    {
        await Run();
        Assert.Equal(2,calls);
        var path=Assert.Single(Directory.GetFiles(folder,"*.pair"));
        var bytes=File.ReadAllBytes(path);
        File.WriteAllText(path,"{}");
        await Assert.ThrowsAsync<InvalidDataException>(()=>Run());
        File.Delete(path);
        await Assert.ThrowsAsync<InvalidDataException>(()=>Run());
        Assert.Equal(2,calls);
        File.WriteAllBytes(path,bytes);
        await Run();
        Assert.Equal(2,calls);
    }

    [Fact]
    public async Task ConsentRoleClockAndTrustBeforeAnyAttempt()
    {
        foreach (var (grant,reason) in new[]{
            (permission with { Accepted=false },"no_consent"),(permission with { Paused=true },"paused"),
            (permission with { Stopped=true },"stopped"),(permission with { Revoked=true },"revoked"),
            (permission with { Supported=false },"unsupported"),(permission with { Observer="admin" },"unsupported")})
        {
            permission=grant;
            var pair=(await Run(lookup:(_,_,_)=>throw new InvalidOperationException(),
                round:key with { Round=Guid.NewGuid() })).Pair;
            Assert.Equal(reason,pair.Vad.Reason);
            Assert.Equal(reason,pair.Control.Reason);
        }
        permission=new("reference",true,true,false,false,false);
        Assert.Equal("stale",(await Run(current:plan with { UntilUtc=DateTimeOffset.UtcNow.AddSeconds(-1) })).Pair.Vad.Reason);
        Assert.Equal("no_trust",(await Run(lookup:(_,_,_)=>null,round:key with { Round=Guid.NewGuid() })).Pair.Control.Reason);
        Assert.Equal(0,calls);
    }

    [Fact]
    public async Task ParallelStartsAndRecoveredHalfNeverRunsAgain()
    {
        var bFinished=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<SshLeg> Interrupted(SshAttempt a,CancellationToken ct)
        {
            if (a.Role=="control")
            {
                bFinished.SetResult();
                return await Failure(a,ct);
            }
            await bFinished.Task.WaitAsync(ct);
            throw new InvalidOperationException("simulated power loss");
        }
        await Assert.ThrowsAsync<InvalidOperationException>(()=>Run(probe:Interrupted));
        var slot=await Run();
        Assert.Equal("interrupted",slot.Pair.Vad.Reason);
        Assert.Equal("timeout",slot.Pair.Control.Reason);
        Assert.Equal(slot.RecordId,(await Run()).RecordId);
        Assert.Equal(1,calls);
        await Assert.ThrowsAsync<InvalidDataException>(()=>Run(current:plan with { Epoch=4 }));
        await Assert.ThrowsAsync<InvalidDataException>(()=>Run(round:key with { Session=Guid.NewGuid() }));
    }

    [Fact]
    public async Task DuplicateDestinationBudgetAndBrokenPrimaryNeverCauseCatchup()
    {
        var pair=(await Run(lookup:(ep,id,r)=>Lookup(ep,id,r)! with { Endpoint=1 })).Pair;
        Assert.Equal("control_invalid",pair.Control.Reason);
        Assert.Equal(1,calls);
        pair=(await Run(capacity:1,round:key with { Round=Guid.NewGuid() })).Pair;
        Assert.Equal("budget",pair.Control.Reason);
        pair=(await Run(lookup:(ep,id,r)=>id==1?throw new IOException():Lookup(ep,id,r),
            round:key with { Round=Guid.NewGuid() })).Pair;
        Assert.Equal("no_trust",pair.Vad.Reason);
        Assert.Equal("timeout",pair.Control.Reason);
        pair=(await Run(probe:(a,ct)=>a.Role=="vad"?throw new IOException():Failure(a,ct),
            round:key with { Round=Guid.NewGuid() })).Pair;
        Assert.Equal("inconclusive",pair.Vad.Code);
        Assert.Equal("timeout",pair.Control.Reason);
        Assert.Equal(4,calls);
    }
}
