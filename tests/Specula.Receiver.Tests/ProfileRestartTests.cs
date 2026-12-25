using System.Runtime.Versioning;
using System.Security.Cryptography;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

[SupportedOSPlatform("windows")]
public sealed class ProfileRestartTests
{
    sealed class Clock(ProfileLab lab) : TimeProvider
    {
        internal long Seconds;
        public override DateTimeOffset GetUtcNow()=>lab.Now;
        public override long TimestampFrequency=>1;
        public override long GetTimestamp()=>Seconds;
    }

    sealed class Decisions(ProfileLab lab) : IAwgRecoveryLink
    {
        internal Func<ProfileOffer> Read=()=>lab.Centre.Offer(lab.A,lab.Proof,Method.Awg);
        public ProfileOffer CurrentAwg()=>Read();
        public bool Staged(Grant g)=>lab.Link.Staged(g);
        public bool Bound(Grant g)=>lab.Link.Bound(g);
        public bool Erased(Assignment slot,long through)=>lab.Link.Erased(slot,through);
        public byte[] Fetch(Grant g)=>throw new InvalidOperationException();
    }

    static ProfileVault Installed(ProfileLab l,Clock clock)
    {
        using (var v=new ProfileVault(l.Root,l.A,clock))
        {
            v.Enroll(l.First.Node,l.First.Recipient,1,l.Now,true,true,true,false);
            Assert.True(l.Centre.Issue(l.Awg));
            Assert.True(new ProfileAgent(l.A,v,()=>l.Checks,clock).Install(l.Awg,l.Link));
            Assert.False(v.Usable(l.Awg));
        }
        return new(l.Root,l.A,clock);
    }

    [Fact]
    public void RestartRequiresFreshDecisionAndFailedRefreshLocksImmediately()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var l=new ProfileLab();
        var clock=new Clock(l);
        using var v=Installed(l,clock);
        var link=new Decisions(l);
        var id=l.First.Recipient;
        Assert.Throws<UnauthorizedAccessException>(()=>v.ForProbe(l.Awg,l.Checks,clock));
        Assert.Null(v.ResumeAwg(Guid.NewGuid(),()=>l.Checks,link));
        Assert.Null(v.ResumeAwg(id,()=>l.Checks with {Paused=true},link));
        Assert.Equal(l.Awg,v.ResumeAwg(id,()=>l.Checks,link));
        Assert.True(v.Usable(l.Awg));
        link.Read=()=>throw new IOException();
        Assert.Throws<IOException>(()=>v.ResumeAwg(id,()=>l.Checks,link));
        Assert.False(v.Usable(l.Awg));
        Assert.True(v.Installed(l.Awg));
        l.UnknownGate=true;
        Assert.Null(v.ResumeAwg(id,()=>l.Checks,new Decisions(l)));
        Assert.False(v.Usable(l.Awg));
        Assert.Equal(1,l.Creates);
        Assert.Equal(1,l.Permits);
    }

    [Fact]
    public void LateDecisionAndClockRollbackCannotExtendWindow()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var l=new ProfileLab();
        var clock=new Clock(l);
        using var v=Installed(l,clock);
        var link=new Decisions(l);
        var id=l.First.Recipient;
        Assert.Equal(l.Awg,v.ResumeAwg(id,()=>l.Checks,link));
        clock.Seconds=29;
        Assert.True(v.Usable(l.Awg));
        l.Now=l.Now.AddMinutes(-1);
        clock.Seconds=30;
        Assert.Throws<UnauthorizedAccessException>(()=>v.ForProbe(l.Awg,l.Checks,clock));
        var answer=link.CurrentAwg();
        link.Read=()=>{ clock.Seconds+=31; return answer; };
        Assert.Null(v.ResumeAwg(id,()=>l.Checks,link));
        Assert.False(v.Usable(l.Awg));
    }

    [Fact]
    public void StrictImageIsLockedEvenIfReopenedBeforeFirstDecisionWithoutClock()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var l=new ProfileLab();
        using (var v=Installed(l,new Clock(l))) Assert.True(v.Installed(l.Awg));
        using var reopened=new ProfileVault(l.Root,l.A);
        Assert.False(reopened.Usable(l.Awg));
        Assert.Throws<UnauthorizedAccessException>(()=>reopened.ForProbe(l.Awg,l.Checks,l));
    }

    [Fact]
    public void ShortGrantAlsoBoundsMonotonicDeadline()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var l=new ProfileLab();
        l.Awg=l.Awg with {UntilUtc=l.Now.AddSeconds(5)};
        var clock=new Clock(l);
        using var v=Installed(l,clock);
        Assert.Equal(l.Awg,v.ResumeAwg(l.First.Recipient,()=>l.Checks,new Decisions(l)));
        clock.Seconds=5;
        Assert.False(v.Usable(l.Awg));
    }

    [Fact]
    public void ReplayedReadyOrLateConfirmCannotUndoRevocationAfterReopen()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var l=new ProfileLab();
        var clock=new Clock(l);
        var link=new Decisions(l);
        var id=l.First.Recipient;
        ProfileOffer old;
        using (var v=Installed(l,clock))
        {
            Assert.Equal(l.Awg,v.ResumeAwg(id,()=>l.Checks,link));
            old=link.CurrentAwg();
            Assert.True(l.Centre.Revoke(l.Awg.Slot,1));
            Assert.Null(v.ResumeAwg(id,()=>l.Checks,link));
        }
        using var again=new ProfileVault(l.Root,l.A,clock);
        link.Read=()=>old;
        Assert.Throws<InvalidDataException>(()=>again.ResumeAwg(id,()=>l.Checks,link));
        Assert.Throws<InvalidDataException>(()=>again.Confirm(l.Awg));
        Assert.Throws<InvalidDataException>(()=>again.Prepare(l.Awg,[1]));
        Assert.Null(again.LocalAwg());
        Assert.False(again.Usable(l.Awg));
    }

    [Fact]
    public void ThirtyDaysAwayAndRestoringAnOlderLocalImageDoNotResurrectAccess()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var l=new ProfileLab();
        var clock=new Clock(l);
        var id=l.First.Recipient;
        var link=new Decisions(l);
        using (var v=Installed(l,clock))
            Assert.Equal(l.Awg,v.ResumeAwg(id,()=>l.Checks,link));
        var file=Directory.GetFiles(l.Root,"*-Awg.dpapi",SearchOption.AllDirectories).Single();
        var prior=File.ReadAllBytes(file);
        l.Now=l.Now.AddDays(30);
        l.ServerTick();
        l.Restart();
        for (int attempt=0;attempt<2;attempt++)
        {
            if (attempt==1) File.WriteAllBytes(file,prior);
            using var reopened=new ProfileVault(l.Root,l.A,clock);
            Assert.False(reopened.Usable(l.Awg));
            Assert.Null(reopened.ResumeAwg(id,()=>l.Checks,link));
            Assert.Null(reopened.LocalAwg());
            Assert.Throws<InvalidDataException>(()=>reopened.Confirm(l.Awg));
            Assert.False(l.Link.Bound(l.Awg));
        }
        Assert.Empty(l.Live);
        Assert.Equal(1,l.Creates);
    }

    [Fact]
    public void EqualRevisionConflictClosesLaunchAndLegacyReopenStaysLocked()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var l=new ProfileLab();
        var clock=new Clock(l);
        var link=new Decisions(l);
        var id=l.First.Recipient;
        using (var v=Installed(l,clock))
        {
            Assert.Equal(l.Awg,v.ResumeAwg(id,()=>l.Checks,link));
            var ready=link.CurrentAwg();
            link.Read=()=>ready with {Status=ready.Status with {Gate="paused"},Grant=null};
            Assert.Throws<InvalidDataException>(()=>v.ResumeAwg(id,()=>l.Checks,link));
            Assert.False(v.Usable(l.Awg));
        }
        using var legacy=new ProfileVault(l.Root,l.A);
        Assert.Throws<UnauthorizedAccessException>(()=>legacy.ForProbe(l.Awg,l.Checks,clock));
    }

    [Fact]
    public void CorruptProtectedImageCannotTriggerAnotherInstall()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var l=new ProfileLab();
        var clock=new Clock(l);
        using var v=Installed(l,clock);
        var file=Directory.GetFiles(l.Root,"*-Awg.dpapi",SearchOption.AllDirectories).Single();
        var bytes=File.ReadAllBytes(file);
        bytes[^1]^=1;
        File.WriteAllBytes(file,bytes);
        Assert.ThrowsAny<CryptographicException>(()=>v.ResumeAwg(l.First.Recipient,()=>l.Checks,new Decisions(l)));
        Assert.Equal(1,l.Creates);
        Assert.Equal(1,l.Permits);
    }
}
