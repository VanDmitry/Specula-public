using System.Security.Cryptography;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed class ProfileRenewalTests
{
    static readonly TimeSpan Life=TimeSpan.FromHours(1),Window=TimeSpan.FromMinutes(3),Lead=Window+Window;
    static ProfileLab Lab()=>new(requireAwgApproval:true,requireXrayApproval:true,journaled:true);
    static AwgClientKey Key(ProfileLab lab)=>new(lab.First.Recipient,Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
    static void Bind(ProfileLab l,Grant g)
    {
        Assert.True(l.Link.Staged(g));
        Assert.True(l.Link.Bound(g));
        Assert.True(l.Centre.Ready(g));
        Assert.True(l.Start(g,ProfileLab.Destination.Control));
    }

    [Fact]
    public void StrictRenewalSurvivesLostCreationAndPreservesBothSessionsUntilIndividualBind()
    {
        using var l=Lab();
        Assert.Empty(l.Centre.RenewDue(_=>Lead));
        var a=l.Centre.ApproveAwg(l.First,Guid.NewGuid(),Life,Window)!.Order;
        var oldKey=Key(l);
        Assert.True(l.Centre.PairAwg(a,l.Proof,oldKey));
        var x=l.Centre.ApproveXray(l.First,Guid.NewGuid(),Life,Window)!;
        Assert.Empty(l.Centre.RenewDue(_=>Lead));
        Bind(l,a);
        Bind(l,x);
        Assert.Empty(l.Centre.RenewDue(_=>null));
        Assert.All(l.Centre.RenewDue(_=>Lead).Values,v=>Assert.Equal(Renewal.NotDue,v));
        l.Now+=Life-Lead;
        l.Restart();
        l.UnknownGate=true;
        Assert.All(l.Centre.RenewDue(_=>Lead).Values,v=>Assert.Equal(Renewal.Deferred,v));
        Assert.Equal(2,l.Creates);
        l.UnknownGate=false;
        l.FailAfterCreate=true;
        var first=l.Centre.RenewDue(_=>Lead);
        Assert.Equal(Renewal.Unknown,first[x.Slot]);
        Assert.Equal(Renewal.AwaitingDevice,first[a.Slot]);
        Assert.Equal(3,l.Creates);
        var pending=l.Live.Keys.Single(g=>g.Slot==x.Slot && g!=x);
        l.FailAfterCreate=false;
        l.Restart();
        Assert.All(l.Centre.RenewDue(_=>Lead).Values,v=>Assert.Equal(Renewal.AwaitingDevice,v));
        var next=l.Centre.AssignedAwg(new(2,l.A,l.First.Recipient),l.Proof)!;
        Assert.Equal(l.Now+Window,next.PrepareUntilUtc);
        Assert.Equal(l.Now+Life,next.Order.UntilUtc);
        Assert.Equal(2,next.Order.Generation);
        Assert.Equal(pending,l.Centre.Offer(l.A,l.Proof,Method.Xray).Grant);
        Assert.Equal(3,l.Creates);
        Assert.False(l.Centre.PairAwg(next.Order,l.Proof,oldKey));
        Assert.True(l.Centre.PairAwg(next.Order,l.Proof,Key(l)));
        Assert.True(l.Connected(a) && l.Connected(x));
        Assert.False(l.Diagnostic(next.Order,1) || l.Diagnostic(pending,1));
        Bind(l,pending);
        Assert.False(l.Connected(x));
        Assert.True(l.Connected(a));
        Bind(l,next.Order);
        Assert.False(l.Connected(a));
        Assert.True(l.Connected(pending));
        l.Restart();
        Assert.All(l.Centre.RenewDue(_=>Lead).Values,v=>Assert.Equal(Renewal.NotDue,v));
        Assert.Equal((4,4,2),(l.Creates,l.Permits,l.Live.Count));
    }

    [Theory]
    [InlineData(true,false)]
    [InlineData(false,true)]
    [InlineData(false,false)]
    public void UnscheduledOrNoncentralStoreNeverReadsRules(bool central,bool scheduled)
    {
        using var l=Lab();
        using var store=new Store(Path.Combine(l.Root,"disabled"),isCentre:central)
        {
            Profiles=l.Centre,
            Schedule=scheduled ? new(l,Window,()=>throw new InvalidOperationException()) : null
        };
        Assert.Null(store.MaintainProfiles(default));
    }

    [Fact]
    public async Task AppliedPolicyCannotRenewWithoutIndependentRuleAndFreshCentreReceipt()
    {
        using var l=Lab();
        var g=l.Centre.ApproveXray(l.First,Guid.NewGuid(),Life,Window)!;
        Bind(l,g);
        var rules=new Dictionary<Assignment,RenewalRule>();
        var snapshots=0;
        using var store=new Store(Path.Combine(l.Root,"hub"),isCentre:true){
            Profiles=l.Centre, Schedule=new(l,Window,()=>{snapshots++;return new Dictionary<Assignment,RenewalRule>(rules);})
        };
        var first=new Policy(1,1,l.Now,180,15,3,5000000,12,null,null,null,null);
        var second=first with { Version=2,TimeoutSeconds=20 };
        IReadOnlyDictionary<Assignment,Renewal> Run()=>store.MaintainProfiles(default)!;
        Assert.Null(store.MaintainProfiles(new CancellationToken(true)));
        Assert.Equal(0,snapshots);
        void Beat(int version,string state="observing")
        {
            l.Now+=TimeSpan.FromSeconds(1);
            store.Receive(new(l.First.Node,Guid.NewGuid(),l.Now,null,version,l.Now,state),l.Now);
        }
        Beat(1);
        store.Publish(l.First.Node,first,l.Now);
        rules[g.Slot]=new(l.First,Lead,first);
        l.Now+=Life-Lead;
        Assert.Empty(Run());
        Beat(1);
        store.Publish(l.First.Node,second,l.Now);
        Assert.Empty(Run());
        rules[g.Slot]=new(l.First,Lead,second);
        Assert.Empty(Run());
        Beat(2,"expired");
        Assert.Empty(Run());
        Beat(2);
        rules.Clear();
        Assert.Empty(Run());
        rules[g.Slot]=new(l.Second,Lead,second);
        Assert.Empty(Run());
        rules[g.Slot]=new(l.First,Lead,second with { TimeoutSeconds=21 });
        Assert.Empty(Run());
        Assert.Equal(1,l.Creates);
        rules[g.Slot]=new(l.First,Lead,second);
        store.SaveFault(store.Find(l.First.Node)!.Last,new(second.Version,ReleaseQuery.Digest(second),"network_unknown"));
        Assert.Empty(Run());
        Beat(2);
        using var stop=new CancellationTokenSource();
        var before=snapshots;
        var watch=store.WatchContact(stop.Token);
        stop.Cancel();
        await watch.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(before+1,snapshots);
        Assert.Equal(2,l.Creates);
        Assert.Equal(Renewal.AwaitingDevice,Run()[g.Slot]);
        Assert.Equal(Renewal.AwaitingDevice,Run()[g.Slot]);
        Assert.Equal(2,l.Creates);
        Assert.True(l.Connected(g));
        rules.Clear();
        l.Checks=l.Checks with { Paused=true };
        Assert.Empty(Run());
        Assert.Empty(l.Live);
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("revoke")]
    [InlineData("timeout")]
    [InlineData("withdraw")]
    public void StrictRenewalDoesNotUndoCancellation(string cause)
    {
        using var l=Lab();
        var g=l.Centre.ApproveXray(l.First,Guid.NewGuid(),Life,Window)!;
        Bind(l,g);
        l.Now+=Life-Lead;
        Assert.Equal(Renewal.Review,l.Centre.RenewDue(_=>Life)[g.Slot]);
        Assert.Equal(Renewal.AwaitingDevice,l.Centre.RenewDue(_=>Lead)[g.Slot]);
        var candidate=l.Centre.Offer(l.A,l.Proof,Method.Xray).Grant!;
        Assert.True(l.Link.Staged(candidate));
        var link=l.Link;
        if (cause=="revoke") Assert.True(l.Centre.Revoke(g.Slot,candidate.Generation));
        if (cause=="pause") l.Checks=l.Checks with { Paused=true };
        if (cause=="withdraw") Assert.True(l.Centre.Withdraw(l.A));
        if (cause=="timeout") l.Now+=Window;
        l.Centre.Sweep(Window);
        Assert.False(link.Bound(candidate));
        l.Checks=l.Checks with { Paused=false };
        l.Restart();
        var result=l.Centre.RenewDue(_=>Lead);
        if (cause=="timeout")
        {
            Assert.Equal(Renewal.Review,result[g.Slot]);
            Assert.True(l.Centre.Ready(g));
        }
        else Assert.Empty(result);
        Assert.Equal(cause=="timeout",l.Connected(g));
        Assert.False(l.Live.ContainsKey(candidate));
        Assert.Equal(2,l.Creates);
    }

    [Fact]
    public void RevocationWhileSelectingAndExpiredOrdersHaveNoAutomaticSuccessor()
    {
        using var l=Lab();
        var x=l.Centre.ApproveXray(l.First,Guid.NewGuid(),Life,Window)!;
        Bind(l,x);
        l.Now+=Life-Lead;
        Assert.Equal(Renewal.Review,l.Centre.RenewDue(g=>
        {
            Assert.True(l.Centre.Revoke(g.Slot,g.Generation));
            return Lead;
        })[x.Slot]);
        var a=l.Centre.ApproveAwg(l.First,Guid.NewGuid(),Life,Window)!.Order;
        Assert.True(l.Centre.PairAwg(a,l.Proof,Key(l)));
        Bind(l,a);
        l.Now+=Life;
        l.ServerTick();
        Assert.Equal(Renewal.Review,l.Centre.RenewDue(_=>Lead)[a.Slot]);
        Assert.Empty(l.Live);
        Assert.Equal(2,l.Creates);
    }
}
