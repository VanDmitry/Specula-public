using System.Security.Cryptography;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed class JournalPairTests
{
    sealed class Engine(ProfileLab lab) : IDiagnosticEngine
    {
        public Guid Epoch { get; }=Guid.NewGuid();
        public bool Supports(Assignment slot)=>lab.Safe(slot);
        public Presence Inspect(Grant order)=>lab.Inspect(order);
        public void Install(Grant order,AwgClientKey? client)
        {
            Assert.NotNull(client);
            Assert.Equal(lab.First.Recipient,client.Recipient);
            lab.Create(order);
        }
        public void Remove(Grant order)=>lab.Retire(order);
        public byte[] Material(Grant order)=>lab.ReadForDevice(order);
        public Traffic InspectTraffic(Admission admission)=>lab.InspectTraffic(admission);
        public void Permit(Admission admission)=>Assert.Equal(Traffic.Open,lab.Admit(admission));
    }

    [Fact]
    public void RestartBothWritersWithoutLosingARevocationOrCreatingAnotherPeer()
    {
        using var lab=new ProfileLab();
        var engine=new Engine(lab);
        var key=new AwgClientKey(lab.First.Recipient,Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        var decision=Guid.NewGuid();
        var life=TimeSpan.FromHours(1);
        var preparation=TimeSpan.FromMinutes(3);
        JournalIssuer Issuer(bool create=false)=>new(Path.Combine(lab.Root,"issuer"),
            Path.Combine(lab.Root,"proof","issuer"),engine,lab,create);
        ProfileCentre Centre(JournalIssuer issuer)=>new(Path.Combine(lab.Root,"centre"),
            Path.Combine(lab.Root,"proof","centre"),issuer,lab,1,_=>lab.Checks,true,true);
        Grant order;
        using(var issuer=Issuer(true))
        using(var centre=Centre(issuer))
        {
            Assert.True(centre.Register(lab.First,lab.Proof,true,true));
            order=Assert.IsType<AwgAssignment>(centre.ApproveAwg(lab.First,decision,life,preparation)).Order;
            Assert.False(centre.PairAwg(order,lab.Proof,key with {Recipient=Guid.NewGuid()}));
            Assert.Equal(0,lab.Creates);
            Assert.True(centre.PairAwg(order,lab.Proof,key));
            Assert.False(lab.Diagnostic(order,1));
            Assert.Equal(1,lab.Creates);
        }
        using(var issuer=Issuer())
        using(var centre=Centre(issuer))
        {
            Assert.Equal(order,centre.ApproveAwg(lab.First,decision,life,preparation)!.Order);
            Assert.True(centre.PairAwg(order,lab.Proof,key));
            Assert.False(centre.PairAwg(order,lab.Proof,key with {PublicKey=Convert.ToHexString(RandomNumberGenerator.GetBytes(32))}));
            var link=centre.Authenticate(lab.A,lab.Proof);
            Assert.True(link.Staged(order));
            Assert.False(lab.Diagnostic(order,1));
            Assert.True(link.Bound(order));
            Assert.True(centre.Ready(order));
            Assert.True(lab.Diagnostic(order,1));
            Assert.True(centre.Revoke(order.Slot,order.Generation));
            Assert.False(lab.Diagnostic(order,1));
        }
        using(var issuer=Issuer())
        using(var centre=Centre(issuer))
        {
            Assert.False(centre.PairAwg(order,lab.Proof,key));
            Assert.False(centre.Ready(order));
            Assert.Equal(Presence.Retired,issuer.Inspect(order));
            Assert.Equal(1,lab.Creates);
            Assert.Equal(1,lab.Permits);
        }
    }
}
