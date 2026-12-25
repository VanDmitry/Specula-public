using System.Security.Cryptography;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed class ProfileStopTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AuthenticatedStopCannotBeTransferredToAnotherGrantOrAttempt(bool awg)
    {
        using var l=new ProfileLab();
        var key=RandomNumberGenerator.GetBytes(32);
        var response=RandomNumberGenerator.GetBytes(32);
        var epoch=Guid.NewGuid();
        var recipient=l.First.Recipient;
        var order=awg?l.Awg:l.Xray;
        var q=new StopQuery(2,epoch,new(order,recipient,5),false,Guid.NewGuid(),l.Now.AddSeconds(1));
        var request=StopWire.Request(q,key);
        Assert.Equal(q,StopWire.ReadRequest(request,key,epoch,recipient,l.Now));
        Assert.Throws<InvalidDataException>(()=>StopWire.ReadRequest(request,response,epoch,recipient,l.Now));
        Assert.Throws<InvalidDataException>(()=>StopWire.ReadRequest(request,key,Guid.NewGuid(),recipient,l.Now));
        Assert.Throws<InvalidDataException>(()=>StopWire.ReadRequest(request,key,epoch,Guid.NewGuid(),l.Now));
        Assert.Throws<InvalidDataException>(()=>StopWire.ReadRequest(request,key,epoch,recipient,q.Deadline));
        request[^1]^=1;
        Assert.Throws<InvalidDataException>(()=>StopWire.ReadRequest(request,key,epoch,recipient,l.Now));
        var accepted=StopWire.Answer(new(q,StopState.Accepted),response);
        Assert.Equal(StopState.Accepted,StopWire.ReadAnswer(accepted,response,q,l.Now));
        var fake=StopWire.Answer(new(q,StopState.Stopped),response);
        Assert.Throws<InvalidDataException>(()=>StopWire.ReadAnswer(fake,response,q,l.Now));
        var verify=q with {Verify=true,Challenge=Guid.NewGuid()};
        var proof=StopWire.Answer(new(verify,StopState.Stopped),response);
        Assert.Equal(StopState.Stopped,StopWire.ReadAnswer(proof,response,verify,l.Now));
        Assert.Throws<InvalidDataException>(()=>StopWire.ReadAnswer(proof,key,verify,l.Now));
        Assert.Throws<InvalidDataException>(()=>StopWire.ReadAnswer(proof,response,verify,q.Deadline));
        foreach (var other in new[]{
            verify with {Challenge=Guid.NewGuid()},
            verify with {Notice=q.Notice with {Revision=6}},
            verify with {Notice=q.Notice with {Order=order with {Generation=2}}},
            verify with {Notice=q.Notice with {Order=order with {Slot=order.Slot with {Registration=l.B}}}},
            verify with {Notice=q.Notice with {Order=awg?l.Xray:l.Awg}}
        }) Assert.Throws<InvalidDataException>(()=>StopWire.ReadAnswer(proof,response,other,l.Now));
        proof[0]^=1;
        Assert.Throws<InvalidDataException>(()=>StopWire.ReadAnswer(proof,response,verify,l.Now));
    }

    [Fact]
    public async Task StopReceiptSurvivesRestartAndVerificationCannotReleaseAHold()
    {
        using var l=new ProfileLab();
        var g=l.Xray;
        l.Activate(g);
        l.Online=false;
        var requests=new List<(StopNotice Notice,bool Verify)>();
        l.Deliver=(notice,verify,token)=>
        {
            requests.Add((notice,verify));
            return Task.FromResult(verify?StopState.Stopped:StopState.Accepted);
        };
        Assert.False(l.Centre.Revoke(g.Slot,g.Generation));
        var first=l.Centre.Delivery(g)!.Value;
        await first.Pending;
        Assert.Equal(StopState.Accepted,l.Centre.Delivery(g)!.Value.Evidence);
        l.Restart();
        Assert.Equal(StopState.Accepted,l.Centre.Delivery(g)!.Value.Evidence);
        l.Centre.Sweep(TimeSpan.FromMinutes(1));
        await l.Centre.Delivery(g)!.Value.Pending;
        l.Restart();
        var last=l.Centre.Delivery(g)!.Value;
        Assert.Equal(first.Notice,last.Notice);
        Assert.Equal(StopState.Stopped,last.Evidence);
        Assert.False(l.Centre.Revoke(g.Slot,g.Generation));
        Assert.Equal([(first.Notice,false),(first.Notice,true)],requests);
        var status=l.Centre.Status(g.Slot);
        Assert.Equal("revoking",status.Server);
        Assert.False(l.Centre.Regrant(g.Slot,status.Revision));
        l.Online=true;
        l.Centre.Sweep(TimeSpan.FromMinutes(1));
        Assert.Null(l.Centre.Delivery(g));
        Assert.Equal("revoked",l.Centre.Status(g.Slot).Server);
    }

    [Fact]
    public async Task ConcurrentSweepDoesNotDuplicateDeliveryAndLateReceiptCannotReopenAnOrder()
    {
        using var l=new ProfileLab();
        l.Activate(l.Awg,l.Neighbor);
        l.Online=false;
        var gate=new TaskCompletionSource<StopState>(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts=0;
        l.Deliver=(_,_,_)=>{ Interlocked.Increment(ref attempts); return gate.Task; };
        Assert.False(l.Centre.Revoke(l.Awg.Slot,1));
        var pending=l.Centre.Delivery(l.Awg)!.Value.Pending;
        l.Centre.Sweep(TimeSpan.FromMinutes(1));
        Assert.Same(pending,l.Centre.Delivery(l.Awg)!.Value.Pending);
        l.Online=true;
        l.Centre.Sweep(TimeSpan.FromMinutes(1));
        Assert.True(l.Centre.Ready(l.Neighbor));
        Assert.True(l.Centre.Regrant(l.Awg.Slot,l.Centre.Status(l.Awg.Slot).Revision));
        l.Activate(l.Next);
        gate.SetResult(StopState.Accepted);
        await pending;
        Assert.Equal(1,attempts);
        Assert.Null(l.Centre.Delivery(l.Awg));
        Assert.True(l.Centre.Ready(l.Next));
        l.Restart();
        Assert.True(l.Centre.Ready(l.Next));
    }
}
