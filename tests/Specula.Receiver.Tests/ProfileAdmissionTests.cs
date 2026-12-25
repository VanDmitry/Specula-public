using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed class ProfileAdmissionTests
{
    [Fact]
    public void StagingAndAnUnknownGateNeverProveAdmission()
    {
        using var l=new ProfileLab();
        Assert.True(l.Centre.Issue(l.Awg));
        Assert.False(l.Link.Bound(l.Awg));
        Assert.True(l.Link.Staged(l.Awg));
        Assert.False(l.Diagnostic(l.Awg,1));
        l.UnknownGate=true;
        Assert.False(l.Link.Bound(l.Awg));
        Assert.False(l.Centre.Ready(l.Awg));
        Assert.NotEqual("ready",l.Centre.Status(l.Awg.Slot).Gate);
        Assert.Equal(0,l.Permits);
        l.Restart();
        l.UnknownGate=false;
        l.Centre.Sweep(TimeSpan.FromMinutes(1));
        Assert.True(l.Centre.Ready(l.Awg));
        Assert.True(l.Link.Bound(l.Awg));
        Assert.Equal(1,l.Permits);
        l.UnknownGate=true;
        Assert.False(l.Link.Bound(l.Awg));
        Assert.NotEqual("ready",l.Centre.Status(l.Awg.Slot).Gate);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RevokeOrExpiryWinsAfterLostEngineReply(bool revoke)
    {
        using var l=new ProfileLab();
        var neighbor=l.Neighbor with { UntilUtc=l.Next.UntilUtc };
        l.Activate(neighbor);
        Assert.True(l.Start(neighbor,ProfileLab.Destination.Control));
        Assert.True(l.Centre.Issue(l.Awg));
        Assert.True(l.Link.Staged(l.Awg));
        l.LostPermitReply=true;
        Assert.Throws<IOException>(()=>l.Link.Bound(l.Awg));
        Assert.False(l.Centre.Ready(l.Awg));
        Assert.True(l.Diagnostic(l.Awg,1));
        if (revoke) Assert.True(l.Centre.Revoke(l.Awg.Slot,1));
        else l.Now=l.Awg.UntilUtc;
        l.Restart();
        l.Centre.Sweep(TimeSpan.FromMinutes(3));
        Assert.False(l.Link.Bound(l.Awg));
        Assert.False(l.Diagnostic(l.Awg,1));
        Assert.Equal(2,l.Permits);
        Assert.True(l.Connected(neighbor));
        Assert.True(l.Centre.Ready(neighbor));
    }

    [Fact]
    public void PriorGenerationSurvivesUntilReplacementIsProven()
    {
        using var l=new ProfileLab();
        l.Activate(l.Awg);
        Assert.True(l.Start(l.Awg,ProfileLab.Destination.Control));
        Assert.True(l.Centre.Issue(l.Next));
        Assert.True(l.Link.Staged(l.Next));
        l.LostPermitReply=true;
        Assert.Throws<IOException>(()=>l.Link.Bound(l.Next));
        Assert.False(l.Link.Bound(l.Awg));
        Assert.True(l.Centre.Ready(l.Awg));
        Assert.True(l.Connected(l.Awg));
        l.Restart();
        l.LostPermitReply=false;
        Assert.True(l.Link.Bound(l.Next));
        Assert.True(l.Centre.Ready(l.Next));
        Assert.False(l.Connected(l.Awg));
        Assert.Equal(2,l.Permits);
    }

    [Fact]
    public void PauseDuringAdmissionTombstonesTheOutstandingRequest()
    {
        using var l=new ProfileLab();
        Assert.True(l.Centre.Issue(l.Awg));
        Assert.True(l.Link.Staged(l.Awg));
        l.AfterPermit=()=>l.Checks=l.Checks with { Paused=true };
        Assert.False(l.Link.Bound(l.Awg));
        Assert.False(l.Diagnostic(l.Awg,1));
        l.Checks=l.Checks with { Paused=false };
        l.Restart();
        Assert.False(l.Link.Bound(l.Awg));
        Assert.Equal(1,l.Permits);
    }

    [Fact]
    public void DamagedCentreCannotAuthorizeFromMemory()
    {
        using var l=new ProfileLab();
        Assert.True(l.Centre.Issue(l.Awg));
        Assert.True(l.Link.Staged(l.Awg));
        var link=l.Link;
        File.WriteAllText(l.Head,"{}");
        Assert.False(link.Bound(l.Awg));
        Assert.Equal(0,l.Permits);
        Assert.False(l.Diagnostic(l.Awg,1));
    }
}
