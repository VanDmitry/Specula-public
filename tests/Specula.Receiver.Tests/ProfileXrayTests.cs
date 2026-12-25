using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed class ProfileXrayTests
{
    static readonly TimeSpan Life=TimeSpan.FromHours(1),Window=TimeSpan.FromMinutes(3);

    [Fact]
    public void XrayApprovalIsSeparateFromRegistrationAndAwg()
    {
        using var l=new ProfileLab(requireAwgApproval:true,requireXrayApproval:true);
        var c=l.Centre;
        var id=Guid.NewGuid();
        Assert.Null(c.Offer(l.A,l.Proof,Method.Xray).Grant);
        Assert.False(c.Issue(l.Xray));
        Assert.Null(c.Maintain(l.Xray.Slot,l.Checks,Life,Window+Window,Window));
        Assert.Null(c.ApproveXray(l.First with {Recipient=Guid.NewGuid()},id,Life,Window));
        Assert.Null(c.ApproveXray(l.First,id,Window,Window));
        Assert.Empty(l.Live);
        var g=Assert.IsType<Grant>(c.ApproveXray(l.First,id,Life,Window));
        Assert.Equal(l.Xray.Slot,g.Slot);
        Assert.Equal(g,c.Offer(l.A,l.Proof,Method.Xray).Grant);
        Assert.Null(c.Offer(l.A,l.Proof,Method.Awg).Grant);
        Assert.Null(c.ApproveAwg(l.First,id,Life,Window));
        Assert.Null(c.ApproveXray(l.Second,id,Life,Window));
        Assert.Null(c.ApproveXray(l.First,id,Life+Window,Window));
        Assert.Null(c.ApproveXray(l.First,Guid.NewGuid(),Life,Window));
        Assert.Throws<UnauthorizedAccessException>(()=>c.Authenticate(l.B,l.Other).Fetch(g));
        Assert.Throws<UnauthorizedAccessException>(()=>c.Offer(l.A,l.Other,Method.Xray));
        Assert.False(l.Link.Bound(g));
        l.Restart();
        Assert.Equal(g,l.Centre.ApproveXray(l.First,id,Life,Window));
        Assert.True(l.Link.Staged(g));
        Assert.True(l.Link.Bound(g));
        Assert.True(l.Link.Bound(g));
        Assert.Null(l.Centre.ApproveXray(l.First,id,Life,Window));
        Assert.Equal(1,l.Creates);
        Assert.Equal(1,l.Permits);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AbandonedXrayCannotAdmitAfterDeadlineOrRevocation(bool revoke)
    {
        using var l=new ProfileLab(requireXrayApproval:true);
        var id=Guid.NewGuid();
        var g=Assert.IsType<Grant>(l.Centre.ApproveXray(l.First,id,Life,Window));
        Assert.True(l.Link.Staged(g));
        if (revoke) Assert.True(l.Centre.Revoke(g.Slot,1));
        else l.Now+=Window;
        l.Restart();
        Assert.Null(l.Centre.ApproveXray(l.First,id,Life,Window));
        Assert.False(l.Link.Bound(g));
        Assert.Null(l.Centre.Offer(l.A,l.Proof,Method.Xray).Grant);
        Assert.Throws<UnauthorizedAccessException>(()=>l.Link.Fetch(g));
        l.Centre.Sweep(Life);
        Assert.Empty(l.Live);
        Assert.Equal(0,l.Permits);
    }

    [Fact]
    public void XrayPolicyAndDeviceCapabilityAreRequired()
    {
        using var l=new ProfileLab(xray:false,requireXrayApproval:true);
        Assert.Null(l.Centre.ApproveXray(l.First,Guid.NewGuid(),Life,Window));
        l.Checks=l.Checks with {Paused=true};
        Assert.Null(l.Centre.ApproveXray(l.Second,Guid.NewGuid(),Life,Window));
        Assert.Empty(l.Live);
    }

    [Fact]
    public async Task OfflineStopIsRetriedAcrossCentreRestartAndNeverConfirmsRetirement()
    {
        using var l=new ProfileLab(requireXrayApproval:true);
        var g=Assert.IsType<Grant>(l.Centre.ApproveXray(l.First,Guid.NewGuid(),Life,Window));
        Assert.True(l.Link.Staged(g) && l.Link.Bound(g));
        int requests=0;
        l.OfflineStop=order=>
        {
            Assert.Equal(g,order);
            if (++requests==1) throw new IOException();
        };
        l.Online=false;
        Assert.False(l.Centre.Revoke(g.Slot,g.Generation));
        await l.Centre.Delivery(g)!.Value.Pending;
        Assert.Equal(1,requests);
        l.Restart();
        l.Centre.Sweep(Life);
        await l.Centre.Delivery(g)!.Value.Pending;
        Assert.Equal(2,requests);
        Assert.Equal(StopState.Accepted,l.Centre.Delivery(g)!.Value.Evidence);
        var status=l.Centre.Status(g.Slot);
        Assert.Equal("revoking",status.Server);
        Assert.False(l.Centre.Regrant(g.Slot,status.Revision));
        Assert.False(l.Link.Bound(g));
        l.Online=true;
        l.Centre.Sweep(Life);
        Assert.Equal("revoked",l.Centre.Status(g.Slot).Server);
        Assert.Empty(l.Live);
        Assert.Equal(2,requests);
        Assert.Equal(1,l.Permits);
    }

    [Fact]
    public void StrictModeCannotSilentlyAdoptDirectIssues()
    {
        using var l=new ProfileLab();
        Assert.True(l.Centre.Issue(l.Xray));
        l.Centre.Dispose();
        Assert.Throws<InvalidDataException>(()=>new ProfileCentre(l.Log,l.Head,l,l,1,
            _=>l.Checks,requireXrayApproval:true));
        Assert.Equal(0,l.Permits);
    }

    [Fact]
    public void PreparedXrayIsProtectedEvenAfterDirectSuccessfulBound()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var l=new ProfileLab(requireXrayApproval:true);
        var g=Assert.IsType<Grant>(l.Centre.ApproveXray(l.First,Guid.NewGuid(),Life,Window));
        using (var v=new ProfileVault(l.Root,l.A,xrayClock:l))
        {
            Assert.True(new ProfileAgent(l.A,v,()=>l.Checks,l).Install(g,l.Link));
            Assert.True(v.Installed(g));
            Assert.False(v.Usable(g));
            var bytes=File.ReadAllBytes(Directory.GetFiles(l.Root,"*-Xray.dpapi",SearchOption.AllDirectories).Single());
            Assert.True(bytes.AsSpan().IndexOf(l.Live[g])<0);
        }
        using var reopened=new ProfileVault(l.Root,l.A);
        Assert.Equal(g,reopened.LocalXray());
        Assert.False(reopened.Usable(g));
    }
}
