using Specula.Delivery;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Specula.Receiver.Tests;

public sealed class ProfileAssignmentTests
{
    static readonly TimeSpan Life=TimeSpan.FromHours(1),Window=TimeSpan.FromMinutes(3);
    static AwgInquiry Query(ProfileLab l)=>new(2,l.A,l.First.Recipient);

    [Fact]
    public void ConfigCannotSupplyAnOrderOrAuthorizeAnAssignment()
    {
        using var l=new ProfileLab(requireAwgApproval:true);
        var config=new Policy(1,1,l.Now,180,5,1,10000,12,null,null,null,null);
        config.Validate(l.Now);
        var beat=new HeartbeatReply(Guid.NewGuid(),null,null,config);
        var json=JsonSerializer.SerializeToNode(beat,Wire.Options)!;
        json["config"]!["order"]=JsonSerializer.SerializeToNode(l.Awg,Wire.Options);
        Assert.Throws<JsonException>(()=>Wire.Decode<HeartbeatReply>(JsonSerializer.SerializeToUtf8Bytes(json,Wire.Options)));
        Assert.Null(l.Centre.AssignedAwg(Query(l),l.Proof));
        Assert.Empty(l.Live);
    }

    [Fact]
    public void RegistrationIsNotApprovalAndNeitherSchedulerNorInquiryIssuesPeers()
    {
        using var l=new ProfileLab(requireAwgApproval:true);
        var c=l.Centre;
        Assert.Null(c.AssignedAwg(Query(l),l.Proof));
        Assert.False(c.Issue(l.Awg));
        Assert.Null(c.Maintain(l.Awg.Slot,l.Checks,Life,Window+Window,Window));
        var op=Guid.NewGuid();
        Assert.Null(c.ApproveAwg(l.First with { Recipient=Guid.NewGuid() },op,Life,Window));
        Assert.Null(c.ApproveAwg(l.First,op,Window,Life));
        var approval=Assert.IsType<AwgAssignment>(c.ApproveAwg(l.First,op,Life,Window));
        Assert.Equal(l.Awg.Slot,approval.Order.Slot);
        Assert.Equal(l.Now+Life,approval.Order.UntilUtc);
        Assert.Equal(l.Now+Window,approval.PrepareUntilUtc);
        Assert.Null(c.ApproveAwg(l.First,op,Life+Window,Window));
        Assert.Null(c.ApproveAwg(l.First,op,Life,Window+Window));
        Assert.Null(c.ApproveAwg(l.Second,op,Life,Window));
        Assert.Null(c.ApproveAwg(l.First,Guid.NewGuid(),Life,Window));
        Assert.Throws<UnauthorizedAccessException>(()=>c.AssignedAwg(Query(l),l.Other));
        Assert.Throws<UnauthorizedAccessException>(()=>c.AssignedAwg(Query(l) with { Recipient=Guid.NewGuid() },l.Proof));
        Assert.Null(c.AssignedAwg(Query(l) with { Registration=l.B },l.Other));
        l.Now+=TimeSpan.FromSeconds(30);
        l.Restart();
        Assert.Equal(approval,l.Centre.AssignedAwg(Query(l),l.Proof));
        Assert.Equal(approval,l.Centre.ApproveAwg(l.First,op,Life,Window));
        Assert.False(l.Centre.Issue(approval.Order));
        Assert.False(l.Link.Staged(approval.Order));
        Assert.False(l.Link.Bound(approval.Order));
        Assert.Empty(l.Live);
        Assert.Equal(0,l.Creates);
    }

    [Fact]
    public void DeadlineSurvivesRestartAndNeverRecyclesTheExpiredGeneration()
    {
        using var l=new ProfileLab(requireAwgApproval:true);
        var op=Guid.NewGuid();
        var approval=Assert.IsType<AwgAssignment>(l.Centre.ApproveAwg(l.First,op,Life,Window));
        l.Now=approval.PrepareUntilUtc;
        l.Restart();
        Assert.Equal("expired",l.Centre.Status(approval.Order.Slot).Gate);
        Assert.Null(l.Centre.Offer(l.A,l.Proof,Method.Awg).Grant);
        Assert.Null(l.Centre.AssignedAwg(Query(l),l.Proof));
        Assert.Null(l.Centre.ApproveAwg(l.First,op,Life,Window));
        l.Centre.Sweep(Life);
        l.Restart();
        Assert.Null(l.Centre.ApproveAwg(l.First,op,Life,Window));
        Assert.False(l.Link.Bound(approval.Order));
        var next=Assert.IsType<AwgAssignment>(l.Centre.ApproveAwg(l.First,Guid.NewGuid(),Life,Window));
        Assert.Equal(2,next.Order.Generation);
        Assert.True(next.Revision>approval.Revision);
        Assert.Equal(next,l.Centre.AssignedAwg(Query(l),l.Proof));
        Assert.Equal(0,l.Creates);
    }

    [Fact]
    public void WithdrawalBeforePairingCannotBeOverriddenByLatePolling()
    {
        using var l=new ProfileLab(requireAwgApproval:true);
        var a=Assert.IsType<AwgAssignment>(l.Centre.ApproveAwg(l.First,Guid.NewGuid(),Life,Window));
        var b=Assert.IsType<AwgAssignment>(l.Centre.ApproveAwg(l.Second,Guid.NewGuid(),Life,Window));
        Assert.True(l.Centre.Withdraw(l.A));
        l.Restart();
        Assert.Throws<UnauthorizedAccessException>(()=>l.Centre.AssignedAwg(Query(l),l.Proof));
        Assert.Null(l.Centre.ApproveAwg(l.First,a.Order.Operation,Life,Window));
        Assert.Equal(b,l.Centre.AssignedAwg(Query(l) with { Registration=l.B },l.Other));
        Assert.Empty(l.Live);
    }
}
