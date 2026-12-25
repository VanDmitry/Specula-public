using System.Security.Cryptography;
using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed class ProfileTests
{
    [Fact]
    public void ServerIsolationAndHardExpiryApplyToExistingSessionsEvenWithoutCentre()
    {
        using var l=new ProfileLab();
        l.HardExpiry=false;
        Assert.False(l.Centre.Issue(l.Awg));
        l.HardExpiry=true;
        l.Trusted=false;
        Assert.False(l.Centre.Issue(l.Xray));
        l.Trusted=true;
        var neighbor=l.Neighbor with { UntilUtc=l.Next.UntilUtc };
        l.Activate(l.Awg,l.Xray,neighbor);
        Assert.NotNull(l.PeerAddress(l.Awg));
        Assert.NotEqual(l.PeerAddress(l.Awg),l.PeerAddress(neighbor));
        Assert.Null(l.PeerAddress(l.Xray));
        foreach (var order in new[]{l.Awg,l.Xray,neighbor})
        {
            foreach (var destination in Enum.GetValues<ProfileLab.Destination>())
                Assert.Equal(destination==ProfileLab.Destination.Control,l.Start(order,destination));
        }
        Assert.True(l.Centre.Revoke(l.Awg.Slot,1));
        Assert.False(l.Connected(l.Awg));
        Assert.False(l.Start(l.Awg,ProfileLab.Destination.Control));
        Assert.True(l.Connected(l.Xray));
        Assert.True(l.Connected(neighbor));
        l.Centre.Dispose();
        l.Now=l.Xray.UntilUtc;
        l.ServerTick();
        Assert.False(l.Connected(l.Xray));
        Assert.False(l.Start(l.Xray,ProfileLab.Destination.Control));
        Assert.True(l.Connected(neighbor));
    }

    [Fact]
    public void RegistrationNeedsExactApprovalConsentCapabilityAndUniqueDevice()
    {
        using var l=new ProfileLab(false);
        var c=l.Centre;
        var proof=RandomNumberGenerator.GetBytes(32);
        var third=l.First with { Registration=Guid.NewGuid(), Node=Guid.NewGuid(),
            Fingerprint=Convert.ToHexString(SHA256.HashData(proof)) };
        Assert.False(c.Register(third,proof,true,false));
        Assert.False(c.Register(third,proof,false,true));
        Assert.False(c.Register(third with { Schema=0 },proof,true,true));
        Assert.Throws<UnauthorizedAccessException>(()=>c.Authenticate(third.Registration,proof));
        Assert.True(c.Register(l.First,l.Proof,true,true));
        Assert.True(c.Register(l.First,l.Proof,false,true)); // approval already consumed
        Assert.False(c.Register(l.First with { Xray=true },l.Proof,true,true));
        Assert.False(c.Register(third with { Node=l.First.Node },proof,true,true));
        Assert.False(c.Register(third with { Fingerprint=l.First.Fingerprint },l.Proof,true,true));
        Assert.Throws<UnauthorizedAccessException>(()=>c.Authenticate(l.A,l.Other));
        Assert.False(c.Issue(l.Xray));
        Assert.False(c.Issue(l.Awg with { Slot=new(l.A,2,Method.Awg) }));
        l.Isolated=false;
        Assert.False(c.Issue(l.Awg));
        l.Isolated=true;
        l.LiveEdits=false;
        Assert.False(c.Issue(l.Awg));
        Assert.Empty(l.Live);
        l.LiveEdits=true;
        l.Activate(l.Awg,l.Neighbor);
        Assert.Throws<UnauthorizedAccessException>(()=>l.Link.Fetch(l.Neighbor));
        Assert.False(l.Link.Bound(l.Neighbor));
    }

    [Fact]
    public void RetryOverStandbyAndConflictAndLateReply()
    {
        using var l=new ProfileLab();
        var c=l.Centre;
        Assert.True(c.Issue(l.Awg));
        Assert.True(c.Issue(l.Awg));
        Assert.False(c.Ready(l.Awg));
        Assert.False(l.Link.Bound(l.Awg));
        l.Activate(l.Awg);
        Assert.True(l.Link.Bound(l.Awg));
        Assert.Equal(1,l.Creates);
        Assert.False(c.Issue(l.Xray with { Operation=l.Awg.Operation }));
        Assert.False(c.Issue(l.Awg with { Operation=Guid.NewGuid() }));
        Assert.False(c.Issue(l.Awg with { UntilUtc=l.Next.UntilUtc }));
        Assert.True(c.Issue(l.Next));
        Assert.True(c.Ready(l.Awg));
        Assert.False(c.Ready(l.Next));
        l.Activate(l.Next);
        Assert.False(l.Link.Bound(l.Awg));
        Assert.False(c.Issue(l.Awg));
        Assert.Equal(l.Next,Assert.Single(l.Live).Key);
    }

    [Fact]
    public void ExpiredPreparationIsCancelledAndGenerationNeverReused()
    {
        using var l=new ProfileLab();
        l.Activate(l.Awg);
        l.Now+=TimeSpan.FromMinutes(52);
        Grant? Maintain() => l.Centre.Maintain(l.Awg.Slot,l.Checks,TimeSpan.FromHours(1),
            TimeSpan.FromMinutes(10),TimeSpan.FromMinutes(3));
        l.Checks=l.Checks with { Stopped=true };
        Assert.Null(Maintain());
        l.Checks=l.Checks with { Stopped=false };
        var candidate=Assert.IsType<Grant>(Maintain());
        Assert.Equal(2,candidate.Generation);
        Assert.Equal(candidate,Maintain());
        l.Restart();
        l.Now+=TimeSpan.FromMinutes(3);
        Assert.Null(Maintain());
        Assert.False(l.Link.Bound(candidate));
        Assert.True(l.Centre.Ready(l.Awg));
        Assert.False(l.Centre.Issue(l.Next));
        var third=Assert.IsType<Grant>(Maintain());
        Assert.Equal(3,third.Generation);
        l.Activate(third);
        Assert.False(l.Link.Bound(candidate));
    }

    [Fact]
    public void OfflineRevokeRetainsEvidenceAndDoesNotTouchNeighbors()
    {
        using var l=new ProfileLab();
        var other=l.Neighbor with { Slot=new(l.B,1,Method.Xray), Operation=Guid.NewGuid() };
        l.Activate(l.Awg,l.Xray,l.Neighbor,other);
        Assert.Equal(4,l.Live.Values.Select(v=>Convert.ToHexString(SHA256.HashData(v))).Distinct().Count());
        foreach (var order in l.Live.Keys)
        {
            Assert.True(l.Diagnostic(order,1));
            Assert.False(l.Diagnostic(order,2));
        }
        var k=l.Awg.Slot;
        l.Online=false;
        Assert.False(l.Centre.Revoke(k,1));
        var pending=l.Centre.Status(k);
        Assert.Equal(("revoked","revoking","bound"),(pending.Gate,pending.Server,pending.Agent));
        Assert.True(l.Live.ContainsKey(l.Awg));
        Assert.False(l.Centre.Ready(l.Awg));
        Assert.False(l.Centre.Regrant(k,pending.Revision));
        l.Restart();
        l.Online=true;
        Assert.True(l.Centre.Revoke(k,1));
        Assert.True(l.Centre.Revoke(k,1));
        Assert.False(l.Diagnostic(l.Awg,1));
        var revoked=l.Centre.Status(k);
        Assert.Equal(("revoked","bound"),(revoked.Server,revoked.Agent));
        Assert.True(l.Link.Erased(k,1));
        var erased=l.Centre.Status(k);
        Assert.Equal("erased",erased.Agent);
        Assert.False(l.Centre.Regrant(k,revoked.Revision));
        Assert.True(l.Centre.Regrant(k,erased.Revision));
        Assert.False(l.Centre.Issue(l.Awg));
        l.Activate(l.Next);
        Assert.False(l.Centre.Revoke(k,1));
        Assert.False(l.Link.Bound(l.Awg));
        Assert.Equal(4,l.Live.Count);
        Assert.All(l.Live.Keys,g=>Assert.True(l.Centre.Ready(g)));
    }

    [Fact]
    public void SweepRetiresAbandonedCandidateAndRetriesOfflineWithdrawal()
    {
        using var l=new ProfileLab();
        l.Activate(l.Awg,l.Neighbor);
        Assert.True(l.Centre.Issue(l.Next));
        l.Now+=TimeSpan.FromMinutes(6);
        l.Centre.Sweep(TimeSpan.FromMinutes(5));
        Assert.False(l.Live.ContainsKey(l.Next));
        Assert.True(l.Centre.Ready(l.Awg));
        l.Online=false;
        Assert.False(l.Centre.Withdraw(l.A));
        l.Restart();
        l.Online=true;
        l.Centre.Sweep(TimeSpan.FromMinutes(5));
        Assert.Equal(l.Neighbor,Assert.Single(l.Live).Key);
    }

    [Fact]
    public void WithdrawalClosesEveryMethodAndPreviouslyAuthenticatedLink()
    {
        using var l=new ProfileLab();
        l.Activate(l.Awg,l.Xray,l.Neighbor);
        Assert.True(l.Centre.Issue(l.Next));
        var link=l.Link;
        Assert.True(l.Centre.Withdraw(l.A));
        Assert.False(link.Bound(l.Next));
        Assert.Throws<UnauthorizedAccessException>(()=>link.Fetch(l.Xray));
        l.Restart();
        Assert.Throws<UnauthorizedAccessException>(()=>l.Centre.Authenticate(l.A,l.Proof));
        Assert.False(l.Centre.Register(l.First,l.Proof,true,true));
        Assert.Equal(l.Neighbor,Assert.Single(l.Live).Key);
    }

    [Fact]
    public void RevokeWinsEveryOrderingOfIssueBindRetryAndHold()
    {
        var count=0;
        foreach (var a in "ibrh")
        foreach (var b in "ibrh".Except([a]))
        foreach (var c in "ibrh".Except([a,b]))
        foreach (var d in "ibrh".Except([a,b,c]))
        {
            using var l=new ProfileLab();
            l.Activate(l.Awg);
            foreach (var action in new[]{a,b,c,d})
            {
                if (action=='h') l.Centre.Revoke(l.Awg.Slot,l.Centre.Status(l.Awg.Slot).Generation);
                else if (action=='b') { l.Link.Staged(l.Next); l.Link.Bound(l.Next); }
                else l.Centre.Issue(l.Next);
            }
            Assert.Empty(l.Live);
            Assert.False(l.Centre.Ready(l.Awg));
            Assert.False(l.Centre.Ready(l.Next));
            count++;
        }
        Assert.Equal(24,count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CrashBeforeOrAfterCreationAndAfterRetirement(bool before)
    {
        using var l=new ProfileLab();
        l.FailBeforeCreate=before;
        l.FailAfterCreate=!before;
        Assert.Throws<IOException>(()=>l.Centre.Issue(l.Awg));
        l.Restart();
        l.FailBeforeCreate=l.FailAfterCreate=false;
        l.Online=false;
        Assert.False(l.Centre.Issue(l.Awg));
        l.Online=true;
        l.Activate(l.Awg);
        Assert.Equal(1,l.Creates);
        l.FailAfterDelete=true;
        Assert.Throws<IOException>(()=>l.Centre.Revoke(l.Awg.Slot,1));
        l.Restart();
        Assert.True(l.Centre.Revoke(l.Awg.Slot,1));
        Assert.Empty(l.Live);
    }

    [Fact]
    public void StatusSurvivesRestartAndChangesRevisionOnIsolationOutageOrExpiry()
    {
        using var l=new ProfileLab();
        var k=l.Xray.Slot;
        var absent=l.Centre.Status(k);
        Assert.Equal(0,absent.Generation);
        l.Activate(l.Xray);
        var ready=l.Centre.Status(k);
        Assert.True(ready.Revision>absent.Revision);
        Assert.Equal("ready",ready.Gate);
        ready.Validate(ready);
        Assert.Throws<InvalidDataException>(()=>(ready with { Gate="waiting" }).Validate(ready));
        Assert.Throws<InvalidDataException>(()=>absent.Validate(ready));
        Assert.Throws<InvalidDataException>(()=>(ready with { Agent="staged" }).Validate());
        using var view=JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(ready,Wire.Options));
        Assert.Equal(8,view.RootElement.EnumerateObject().Count());
        Assert.Equal("xray",view.RootElement.GetProperty("protocol").GetString());
        l.Restart();
        Assert.Equal(ready,l.Centre.Status(k));
        l.Isolated=false;
        Assert.False(l.Centre.Ready(l.Xray));
        var isolated=l.Centre.Status(k);
        Assert.True(isolated.Revision>ready.Revision);
        Assert.Equal("isolation_required",isolated.Gate);
        l.Isolated=true;
        l.Online=false;
        var unavailable=l.Centre.Status(k);
        Assert.True(unavailable.Revision>isolated.Revision);
        l.Centre.Dispose();
        l.Now=l.Xray.UntilUtc;
        l.Online=true;
        Assert.False(l.Diagnostic(l.Xray,1));
        Assert.Empty(l.Live);
        l.Restart();
        var expired=l.Centre.Status(k);
        Assert.True(expired.Revision>unavailable.Revision);
        Assert.Equal("expired",expired.Gate);
    }

    [Fact]
    public void OldBackupCannotUndoRevocationOrStartAnotherWriter()
    {
        using var l=new ProfileLab();
        l.Activate(l.Awg);
        Assert.Throws<IOException>(()=>l.Open());
        var old=Directory.GetFiles(l.Log,"*.change");
        Assert.True(l.Centre.Revoke(l.Awg.Slot,1));
        l.Centre.Dispose();
        var newer=Directory.GetFiles(l.Log,"*.change").Except(old).Order().ToArray();
        File.Delete(newer.Last());
        l.Restart();
        Assert.Equal("revoked",l.Centre.Status(l.Awg.Slot).Gate);
        l.Centre.Dispose();
        foreach (var file in Directory.GetFiles(l.Log,"*.change").Except(old)) File.Delete(file);
        Assert.Throws<InvalidDataException>(()=>l.Open());
    }
}
