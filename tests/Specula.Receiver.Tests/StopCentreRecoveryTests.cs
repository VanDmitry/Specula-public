using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed class StopCentreRecoveryTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task TransportLossNeverProvesRemoval(int kind)
    {
        using var l=new ProfileLab();
        l.Activate(l.Awg);
        l.InspectFailure=kind switch
        {
            0=>new TimeoutException(),
            1=>new HttpRequestException(),
            _=>new TaskCanceledException("deadline",new TimeoutException())
        };
        var requests=0;
        l.OfflineStop=g=>{ Assert.Equal(l.Awg,g); Interlocked.Increment(ref requests); };
        Assert.False(l.Centre.Revoke(l.Awg.Slot,l.Awg.Generation));
        await l.Centre.Delivery(l.Awg)!.Value.Pending;
        Assert.Equal(1,requests);
        Assert.Equal(StopState.Accepted,l.Centre.Delivery(l.Awg)!.Value.Evidence);
        Assert.Contains(l.Awg,l.Live.Keys);
        l.InspectFailure=null;
        l.Restart();
        await l.Centre.ResumeRetirements();
        Assert.Null(l.Centre.Delivery(l.Awg));
        Assert.Empty(l.Live);
        Assert.Equal(1,requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExplicitDenialOrLocalFaultCannotUseAlternateDelivery(bool denial)
    {
        using var l=new ProfileLab();
        l.Activate(l.Awg);
        l.InspectFailure=denial?new HttpRequestException(null,null,System.Net.HttpStatusCode.Forbidden):new IOException();
        var before=l.InspectFailure;
        Assert.Same(before,Record.Exception(()=>l.Centre.Revoke(l.Awg.Slot,l.Awg.Generation)));
        var pending=l.Centre.Delivery(l.Awg)!.Value;
        Assert.Same(Task.CompletedTask,pending.Pending);
        Assert.Equal(StopState.Unknown,pending.Evidence);
        Assert.Contains(l.Awg,l.Live.Keys);
    }

    [Fact]
    public void UnknownActiveXrayCannotBeReplacedAfterReplay()
    {
        using var l=new ProfileLab(requireXrayApproval:true);
        var life=TimeSpan.FromHours(1);
        var window=TimeSpan.FromMinutes(3);
        var active=Assert.IsType<Grant>(l.Centre.ApproveXray(l.First,Guid.NewGuid(),life,window));
        Assert.True(l.Link.Staged(active) && l.Link.Bound(active));
        l.UnknownGate=true;
        l.Restart();
        var decision=Guid.NewGuid();
        var before=Directory.GetFiles(l.Log,"*.change").Length;
        Assert.Null(l.Centre.ApproveXray(l.First,decision,life,window));
        Assert.Equal(before,Directory.GetFiles(l.Log,"*.change").Length);
        Assert.Equal(1,l.Creates);
        l.UnknownGate=false;
        Assert.True(l.Centre.Ready(active));
        var replacement=Assert.IsType<Grant>(l.Centre.ApproveXray(l.First,decision,life,window));
        Assert.Equal(active.Generation+1,replacement.Generation);
    }

    [Fact]
    public async Task StopCentreRecoveryReplaysOnlyCommittedRemovalAndRejectsChangedWitness()
    {
        using var l=new ProfileLab();
        l.Activate(l.Awg,l.Neighbor);
        Assert.True(l.Centre.Issue(l.Xray));
        l.Online=false;
        Assert.False(l.Centre.Revoke(l.Awg.Slot,l.Awg.Generation));
        var original=l.Centre.Delivery(l.Awg)!.Value;
        await original.Pending;
        l.Centre.Dispose();
        // Simulate the cut between writing the independent head and the event.
        var last=Directory.GetFiles(l.Log,"*.change").Order(StringComparer.Ordinal).Last();
        Assert.Equal(ActionKind.Hold,Checkpoint.Head<ProfileChange>(last)!.Kind);
        File.Delete(last);
        l.Restart();
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply=new TaskCompletionSource<StopState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls=0;
        l.Deliver=(notice,verify,ct)=>
        {
            Assert.Equal(original.Notice,notice);
            Assert.False(verify);
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            return reply.Task.WaitAsync(ct);
        };
        var first=l.Centre.ResumeRetirements();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var second=l.Centre.ResumeRetirements();
        reply.SetResult(StopState.Accepted);
        await Task.WhenAll(first,second);
        Assert.Equal(1,calls);
        Assert.Equal(StopState.Accepted,l.Centre.Delivery(l.Awg)!.Value.Evidence);
        l.Online=true;
        Assert.True(l.Centre.Ready(l.Neighbor));
        Assert.Null(l.Centre.Delivery(l.Xray));
        Assert.Equal(3,l.Creates);
        File.WriteAllBytes(l.Head,[0]);
        await Assert.ThrowsAsync<InvalidDataException>(()=>l.Centre.ResumeRetirements());
        Assert.Equal(1,calls);
    }
}
