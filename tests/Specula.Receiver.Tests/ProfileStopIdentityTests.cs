using System.Security.Cryptography;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class ProfileStopIdentityTests : IDisposable
{
    readonly ProfileLab lab=new();
    readonly Guid epoch=Guid.NewGuid();
    string FileOf(string name)=>Path.Combine(lab.Root,name);
    StopIdentity Open(bool owner,string? name=null,Guid? scope=null,Guid? recipient=null)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        name??=owner?"owner":"centre";
        return new(FileOf(name),FileOf(name+".anchor"),scope??epoch,recipient??lab.First.Recipient,owner,
            b=>ProtectedData.Protect(b,null,DataProtectionScope.CurrentUser),
            b=>ProtectedData.Unprotect(b,null,DataProtectionScope.CurrentUser));
    }
    StopIdentity Centre=>Open(false);
    StopIdentity Owner=>Open(true);
    StopQuery Query=>new(3,epoch,new(lab.Xray,lab.First.Recipient,7),true,Guid.NewGuid(),lab.Now.AddSeconds(1));
    StopAttempt Start()=>Centre.Start(lab.Now.AddSeconds(1));
    byte[] Reply(StopAttempt call)=>Owner.Respond(call.Body,lab.Now);
    void Step()
    {
        var call=Start();
        Centre.Confirm(call.Request,Reply(call),lab.Now);
    }
    void Enroll()
    {
        var centre=Centre.Create();
        var owner=Owner.Create();
        Assert.NotEqual(centre,owner);
        Assert.Equal(centre,Centre.EnrollmentPin());
        Centre.Pin(owner);
        Owner.Pin(centre);
    }
    public void Dispose()=>lab.Dispose();

    [Fact]
    public void FirstBindingRequiresBothApprovedPinsAndFreshPossession()
    {
        if (!OperatingSystem.IsWindows()) return;
        Enroll();
        Centre.Pin(Owner.EnrollmentPin());
        Assert.Throws<InvalidDataException>(()=>Centre.Pin(Open(true,"other").Create()));
        Assert.Throws<InvalidDataException>(()=>Centre.Create());
        Assert.Throws<InvalidDataException>(()=>Centre.Request(Query));
        var call=Start();
        Assert.Throws<InvalidDataException>(()=>Owner.Respond(call.Body,call.Request.Deadline));
        var fake=call.Body.ToArray();
        fake[3]^=1;
        Assert.Throws<InvalidDataException>(()=>Owner.Respond(fake,lab.Now));
        Assert.Null(Owner.Current());
        var proof=Reply(call);
        Assert.Null(Centre.Current());
        var retry=Start();
        Assert.NotEqual(call.Request.Challenge,retry.Request.Challenge);
        Assert.Throws<InvalidDataException>(()=>Centre.Confirm(retry.Request,proof,lab.Now));
        Centre.Confirm(retry.Request,Reply(retry),lab.Now);
        Assert.Equal(Owner.Current(),Centre.Current());
        Assert.Throws<InvalidDataException>(()=>Centre.Pin(Owner.Current()!.Owner));
    }

    [Fact]
    public void DeviceAndOtherRolesCannotSignStopsOrAuthorizeDelivery()
    {
        if (!OperatingSystem.IsWindows()) return;
        Enroll();
        Step();
        var q=Query;
        var request=Centre.Request(q);
        var (parsed,pair)=Owner.ReadRequest(request,lab.Now);
        Assert.Equal(q,parsed);
        Assert.Throws<InvalidDataException>(()=>Owner.Request(q));
        Assert.Throws<InvalidDataException>(()=>Centre.Answer(new(q,StopState.Stopped),pair));
        var answer=Owner.Answer(new(q,StopState.Stopped),pair);
        Assert.Throws<InvalidDataException>(()=>Owner.ReadRequest(answer,lab.Now));
        Assert.Throws<InvalidDataException>(()=>Centre.ReadAnswer(request,q,lab.Now));
        Assert.Throws<InvalidDataException>(()=>Owner.ReadRequest(StopWire.Request(q,lab.Proof),lab.Now));
        Assert.Throws<UnauthorizedAccessException>(()=>lab.Centre.Authenticate(lab.A,request[..32]));
        Assert.Throws<InvalidDataException>(()=>Owner.ReadRequest(Centre.Request(q with {Schema=2}),lab.Now));
        Assert.Throws<InvalidDataException>(()=>Owner.Begin(2,Guid.NewGuid()));
        Assert.Throws<InvalidDataException>(()=>Open(true,"centre").Current());
        Assert.Throws<InvalidDataException>(()=>Open(true,scope:Guid.NewGuid()).Current());
        Assert.Throws<InvalidDataException>(()=>Open(false,recipient:Guid.NewGuid()).Current());
    }

    [Fact]
    public void DroppedPrepareAndCommitResumeWithoutMintingAnotherPair()
    {
        if (!OperatingSystem.IsWindows()) return;
        Enroll();
        Step();
        var id=Guid.NewGuid();
        var q=Query;
        var old=Centre.Request(q);
        var pair=Owner.ReadRequest(old,lab.Now).Pair;
        var proof=Owner.Answer(new(q,StopState.Stopped),pair);
        Centre.Begin(2,id);
        var first=Start();
        Assert.True(first.Request.Prepare);
        foreach (var index in new[]{1,65})
        {
            var broken=first.Body.ToArray();
            broken[index]^=1;
            Assert.Throws<InvalidDataException>(()=>Owner.Respond(broken,lab.Now));
        }
        var lost=Reply(first);
        Centre.Begin(2,id);
        Assert.Throws<InvalidDataException>(()=>Centre.Begin(2,Guid.NewGuid()));
        var second=Start();
        Assert.Equal(first.Request.Pair,second.Request.Pair);
        Assert.Throws<InvalidDataException>(()=>Centre.Confirm(second.Request,lost,lab.Now));
        var prepared=Reply(second);
        foreach (var index in new[]{0,64})
        {
            var broken=prepared.ToArray();
            broken[index]^=1;
            Assert.Throws<InvalidDataException>(()=>Centre.Confirm(second.Request,broken,lab.Now));
        }
        Assert.Equal(pair,Owner.ReadRequest(old,lab.Now).Pair);
        Centre.Confirm(second.Request,prepared,lab.Now);
        var commit=Start();
        Assert.False(commit.Request.Prepare);
        Assert.Equal(Wire.Decode<StopReceipt>(lost[128..]).Owner,commit.Request.Pair.Owner);
        var result=Reply(commit);
        Assert.Equal(pair,Centre.Current());
        Assert.Throws<InvalidDataException>(()=>Centre.ReadAnswer(proof,q,lab.Now));
        Assert.Throws<InvalidDataException>(()=>Centre.Request(q));
        Assert.Throws<InvalidDataException>(()=>Owner.ReadRequest(old,lab.Now));
        Assert.Throws<InvalidDataException>(()=>Owner.Answer(new(q,StopState.Stopped),pair));
        Assert.Throws<InvalidDataException>(()=>Reply(first));
        var retry=Start();
        Assert.Equal(commit.Request.Pair,retry.Request.Pair);
        Assert.Throws<InvalidDataException>(()=>Centre.Confirm(retry.Request,result,lab.Now));
        Centre.Confirm(retry.Request,Reply(retry),lab.Now);
        Assert.Throws<InvalidDataException>(()=>Centre.ReadAnswer(proof,q,lab.Now));
        Assert.Equal(Owner.Current(),Centre.Current());
        Centre.Begin(2,id);
        Assert.Throws<InvalidDataException>(()=>Centre.Begin(4,Guid.NewGuid()));
        var next=Owner.ReadRequest(Centre.Request(q),lab.Now);
        var confirmed=Owner.Answer(new(q,StopState.Stopped),next.Pair);
        Assert.Equal(StopState.Stopped,Centre.ReadAnswer(confirmed,q,lab.Now));
    }

    [Fact]
    public void TimerUsesLastConfirmedTimeAndResumesPendingWorkRegardlessOfPolicyChange()
    {
        if (!OperatingSystem.IsWindows()) return;
        Enroll();
        Step();
        var interval=TimeSpan.FromDays(10);
        Centre.Schedule(lab.Now.AddDays(9),interval);
        Assert.False(Start().Request.Prepare);
        lab.Now+=interval;
        Centre.Schedule(lab.Now,interval);
        var offer=Start().Request;
        Assert.True(offer.Prepare);
        Centre.Schedule(lab.Now,interval+interval);
        Assert.Equal(offer.Pair,Start().Request.Pair);
        Step();
        Step();
        Assert.Equal(2,Centre.Current()!.Generation);
        Centre.Schedule(lab.Now,interval);
        Assert.False(Start().Request.Prepare);
        Assert.Throws<InvalidDataException>(()=>Centre.Schedule(lab.Now.AddDays(-1),interval));
    }

    [Fact]
    public void RevokeRetiresPendingAndActiveAndOneSidedRestoreFailsClosed()
    {
        if (!OperatingSystem.IsWindows()) return;
        Enroll();
        Step();
        var old=File.ReadAllBytes(FileOf("owner"));
        var request=Centre.Request(Query);
        Centre.Begin(2,Guid.NewGuid());
        Step();
        var commit=Start();
        Owner.Revoke();
        Assert.Throws<InvalidDataException>(()=>Reply(commit));
        Assert.Throws<InvalidDataException>(()=>Owner.ReadRequest(request,lab.Now));
        Assert.Throws<InvalidDataException>(()=>Owner.Create());
        File.WriteAllBytes(FileOf("owner"),old);
        Assert.Throws<InvalidDataException>(()=>Owner.ReadRequest(request,lab.Now));
        Centre.Revoke();
        Assert.Throws<InvalidDataException>(()=>Start());
        Assert.Throws<InvalidDataException>(()=>Centre.Request(Query));
    }
}
