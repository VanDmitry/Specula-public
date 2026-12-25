using System.Security.Cryptography;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

// No VPN binaries, network settings or real accounts. Both methods have distinct
// diagnostic identities. The server has its own clock and tombstones.
internal sealed class ProfileLab : TimeProvider, IProfileIssuer, IOfflineRetirement, IDisposable
{
    internal DateTimeOffset Now = new(2026,1,1,0,0,0,TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
    internal readonly Guid A=Guid.NewGuid(), B=Guid.NewGuid();
    internal readonly byte[] Proof=RandomNumberGenerator.GetBytes(32), Other=RandomNumberGenerator.GetBytes(32);
    internal readonly string Root=Directory.CreateTempSubdirectory("C6-").FullName;
    internal string Log => Path.Combine(Root,"changes");
    internal string Head => Path.Combine(Root,"separate","head");
    internal readonly Dictionary<Grant,byte[]> Live=[];
    readonly Dictionary<Grant,int> peers=[];
    readonly HashSet<Grant> sessions=[];
    readonly Dictionary<Grant,Admission> admissions=[];
    readonly Dictionary<Guid,Guid> recipients=[];
    internal void ExpectRecipient(Enrollment device) => recipients.Add(device.Registration,device.Recipient);
    internal bool LostPermitReply, UnknownGate;
    internal Action? AfterPermit;
    internal Action<Grant>? OfflineStop;
    internal Func<StopNotice,bool,CancellationToken,Task<StopState>>? Deliver;
    public Task<StopState> RequestStop(StopNotice notice,bool verify,CancellationToken cancel)
    {
        if (Deliver!=null) return Deliver(notice,verify,cancel);
        if (OfflineStop==null) return Task.FromResult(StopState.Unknown);
        OfflineStop(notice.Order);
        return Task.FromResult(StopState.Accepted);
    }
    internal int Permits;
    internal bool Trusted=true,HardExpiry=true;
    internal enum Destination { Control, Internet, Management, Peer, Service }
    internal int? PeerAddress(Grant order) => peers.TryGetValue(order,out var address)?address:null;
    readonly HashSet<Grant> retired=[];
    internal bool Online=true, Isolated=true, LiveEdits=true, FailBeforeCreate, FailAfterCreate, FailAfterDelete;
    internal int Creates;
    internal ProfileCentre Centre;
    internal ProfileChecks Checks=new(true,false,false,true,true,true);
    internal Grant Awg, Xray, Next, Neighbor;
    internal Enrollment First, Second;
    internal IProfileLink Link => Centre.Authenticate(A,Proof);
    readonly bool requireAwgApproval,requireXrayApproval;
    readonly JournalIssuer? journal;
    internal int Fetches;

    // Keep the real issuer journal and both gates, substituting only the
    // engine. Materials are opaque random test bytes, never VPN descriptors.
    sealed class SimulatedEngine(ProfileLab lab) : IDiagnosticEngine
    {
        public Guid Epoch { get; }=Guid.NewGuid();
        public bool Supports(Assignment slot)=>lab.Safe(slot);
        public Presence Inspect(Grant order)=>lab.Inspect(order);
        public void Install(Grant order,AwgClientKey? key)
        {
            if (order.Slot.Protocol==Method.Awg)
            {
                if (key==null || lab.recipients[order.Slot.Registration]!=key.Recipient)
                    throw new InvalidDataException();
            }
            else if (key!=null) throw new InvalidDataException();
            lab.Create(order);
        }
        public void Remove(Grant order)=>lab.Retire(order);
        public byte[] Material(Grant order)
        {
            lab.Fetches++;
            return lab.ReadForDevice(order);
        }
        public Traffic InspectTraffic(Admission admission)=>lab.InspectTraffic(admission);
        public void Permit(Admission admission)
        {
            if (lab.Admit(admission)!=Traffic.Open) throw new InvalidOperationException();
        }
    }

    internal ProfileLab(bool xray=true,bool requireAwgApproval=false,bool requireXrayApproval=false,bool journaled=false)
    {
        this.requireAwgApproval=requireAwgApproval;
        this.requireXrayApproval=requireXrayApproval;
        if (journaled)
            journal=new JournalIssuer(Path.Combine(Root,"issuer"),Path.Combine(Root,"issuer-witness","head"),
                new SimulatedEngine(this),this,true);
        Centre=Open();
        First=new(Guid.NewGuid(),A,Convert.ToHexString(SHA256.HashData(Proof)),true,xray,Now,
            Guid.NewGuid(),1,new(1,Convert.ToHexString(RandomNumberGenerator.GetBytes(32))));
        Second=new(Guid.NewGuid(),B,Convert.ToHexString(SHA256.HashData(Other)),true,true,Now,
            First.Recipient,1,new(1,Convert.ToHexString(RandomNumberGenerator.GetBytes(32))));
        Assert.True(Centre.Register(First,Proof,true,true));
        Assert.True(Centre.Register(Second,Other,true,true));
        ExpectRecipient(First);
        ExpectRecipient(Second);
        Awg=new(new(A,1,Method.Awg),1,Guid.NewGuid(),Now.AddHours(1));
        Next=Awg with { Generation=2, Operation=Guid.NewGuid(), UntilUtc=Now.AddHours(2) };
        Xray=Awg with { Slot=new(A,1,Method.Xray), Operation=Guid.NewGuid() };
        Neighbor=Awg with { Slot=new(B,1,Method.Awg), Operation=Guid.NewGuid() };
    }
    internal ProfileCentre Open() => new(Log,Head,(IProfileIssuer?)journal??this,this,1,_=>Checks,requireAwgApproval,requireXrayApproval);
    internal void Restart() { Centre.Dispose(); Centre=Open(); }
    internal void Activate(params Grant[] orders)
    {
        foreach (var order in orders)
        {
            var link=order.Slot.Registration==A?Link:Centre.Authenticate(B,Other);
            Assert.True(Centre.Issue(order));
            Assert.True(link.Staged(order));
            Assert.True(link.Bound(order));
            Assert.True(Centre.Ready(order));
        }
    }

    public bool Safe(Assignment slot) => Trusted && HardExpiry && Isolated && LiveEdits &&
        slot.Target==1 && Enum.IsDefined(slot.Protocol);
    internal Exception? InspectFailure;
    public Presence Inspect(Grant order)
    {
        if (InspectFailure!=null) throw InspectFailure;
        if (!Online || !Trusted) return Presence.Unknown;
        if (order.UntilUtc<=Now) Retire(order);
        if (retired.Contains(order)) return Presence.Retired;
        if (Live.Keys.Concat(retired).Any(g=>g!=order && (g.Operation==order.Operation ||
            g.Slot==order.Slot && g.Generation==order.Generation))) return Presence.Conflict;
        return Live.ContainsKey(order)?Presence.Enabled:Presence.Missing;
    }

    public void Create(Grant order)
    {
        if (FailBeforeCreate) throw new IOException();
        if (!Safe(order.Slot) || Inspect(order)!=Presence.Missing) throw new InvalidOperationException();
        Live.Add(order,RandomNumberGenerator.GetBytes(32));
        Creates++;
        if (order.Slot.Protocol==Method.Awg) peers.Add(order,Creates);
        if (FailAfterCreate) throw new IOException();
    }
    public void Retire(Grant order)
    {
        if (!Online) throw new IOException();
        if (Live.Remove(order,out var bytes)) CryptographicOperations.ZeroMemory(bytes);
        peers.Remove(order);
        sessions.Remove(order);
        admissions.Remove(order);
        retired.Add(order);
        if (FailAfterDelete) throw new IOException();
    }
    public byte[] ReadForDevice(Grant order) => Live[order].ToArray();
    public Traffic InspectTraffic(Admission a)
    {
        if (UnknownGate || !Online) return Traffic.Unknown;
        if (!recipients.TryGetValue(a.Order.Slot.Registration,out var recipient) ||
            a.Recipient!=recipient || a.Revision<1) return Traffic.Conflict;
        if (!admissions.TryGetValue(a.Order,out var current)) return Traffic.Closed;
        return current==a ? Traffic.Open : Traffic.Conflict;
    }

    public Traffic Admit(Admission a)
    {
        var state=InspectTraffic(a);
        if (state!=Traffic.Closed || Inspect(a.Order)!=Presence.Enabled) return state;
        admissions.Add(a.Order,a);
        Permits++;
        AfterPermit?.Invoke();
        if (LostPermitReply) throw new IOException();
        return InspectTraffic(a);
    }
    internal bool Diagnostic(Grant order,int destination) =>
        Safe(order.Slot) && destination==order.Slot.Target && Inspect(order)==Presence.Enabled &&
        admissions.ContainsKey(order);

    internal bool Start(Grant order,Destination destination)
    {
        if (destination!=Destination.Control || !Diagnostic(order,order.Slot.Target) ||
            order.Slot.Protocol==Method.Awg && !peers.ContainsKey(order)) return false;
        sessions.Add(order);
        return true;
    }

    internal void ServerTick()
    {
        foreach (var order in Live.Keys.Where(x=>x.UntilUtc<=Now).ToArray()) Retire(order);
    }

    internal bool Connected(Grant order) => sessions.Contains(order);

    public void Dispose()
    {
        Centre.Dispose();
        journal?.Dispose();
        foreach (var value in Live.Values) CryptographicOperations.ZeroMemory(value);
        CryptographicOperations.ZeroMemory(Proof);
        CryptographicOperations.ZeroMemory(Other);
        Directory.Delete(Root,true);
    }
}
