using System.Security.Cryptography;
using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver;

// Only an authenticated, pinned server adapter may implement this contract. The adapter
// owns diagnostic identities and an independent durable tombstone for each retired order.
// Unknown outcomes must not be interpreted as absence. Existing non-diagnostic accounts
// cannot be named by the API. Server operations are idempotent on the complete Grant.
internal enum Presence { Missing, Enabled, Retired, Conflict, Unknown }
internal enum Traffic { Unknown, Closed, Open, Conflict }
internal sealed record Admission(Grant Order,Guid Recipient,long Revision);
internal interface IProfileIssuer
{
    bool Safe(Assignment slot); // identity, live edits, destination isolation, hard expiry
    Presence Inspect(Grant order);
    void Create(Grant order);
    void Retire(Grant order);
    byte[] ReadForDevice(Grant order);
    Traffic InspectTraffic(Admission admission);
    Traffic Admit(Admission admission);
}

internal enum ActionKind { Register, Issue, Confirm, Stage, Bind, Cancel, Hold, Retire, Erase, Regrant, Withdraw, Observe, Rotate, AcceptBind, StopAccepted, StopVerified }
internal sealed record ProfileChange(long Revision, DateTimeOffset At, ActionKind Kind, Guid Registration,
    Assignment? Slot = null, Grant? Order = null, Enrollment? Enrollment = null, long Through = 0,
    ProfileStatus? Snapshot = null, DeliveryKey? Delivery = null, DateTimeOffset? PrepareUntilUtc=null);

internal enum Renewal { NotDue, Deferred, AwaitingDevice, Review, Unknown }

// Optional centre policy for deployments that require a particular applied configuration.
// The local rule is keyed by assignment. Neither Config nor the heartbeat can create one.
internal sealed record RenewalRule(Enrollment Device,TimeSpan Lead,Policy Required);
internal sealed record ProfileSchedule(TimeProvider Clock,TimeSpan Preparation,
    Func<IReadOnlyDictionary<Assignment,RenewalRule>> Snapshot);

internal static class ProfileMaintenance
{
    internal static IReadOnlyDictionary<Assignment,Renewal> Run(Store store,TimeProvider clock,
        TimeSpan preparation,IReadOnlyDictionary<Assignment,RenewalRule> rules)
    {
        var centre=store.Profiles??throw new InvalidOperationException();
        centre.Sweep(preparation);
        return centre.RenewDue(g=>
        {
            if (!rules.TryGetValue(g.Slot,out var rule) || rule.Device.Registration!=g.Slot.Registration ||
                !centre.Registered(rule.Device)) return null;
            var now=clock.GetUtcNow();
            var node=rule.Device.Node;
            if (store.Find(node) is not { Last:{ State:"observing" } beat, Centre:{ } ack } station ||
                station.Config!=rule.Required || store.Fault(station)!=null || beat.Node!=node || ack.Node!=node || ack.Beat!=beat.Beat ||
                beat.AppliedVersion!=rule.Required.Version || beat.AppliedUtc==null ||
                beat.AppliedUtc>beat.SentUtc || beat.SentUtc>now || now-beat.SentUtc>RelaySchedule.Freshness ||
                now<station.ReceivedUtc || now-station.ReceivedUtc>RelaySchedule.Freshness) return null;
            return rule.Lead;
        });
    }
}

// Centre-only entry points are deliberately absent from the device interface.
// One writer, one ordered journal regardless of which relay carried a request.
internal sealed class ProfileCentre : IDisposable
{
    sealed class Removal(StopNotice notice)
    {
        internal readonly StopNotice Notice=notice;
        internal StopState Evidence;
        internal Task Pending=Task.CompletedTask;
    }

    sealed class State
    {
        internal long Highest, Floor, Erased;
        internal Grant? Pending, Active;
        internal Admission? Requested, Authorized;
        internal bool Held, Confirmed, Staged;
        internal readonly Dictionary<Grant,Removal> Retiring = [];
        internal DateTimeOffset? ServerUtc, AgentUtc, Started;
        internal ProfileStatus? Snapshot;
        internal string LastAgent = "absent";
        internal long Revision;
    }

    readonly Dictionary<Guid,Enrollment> devices = [];
    readonly Dictionary<Guid,DeliveryKey> delivery = [];
    readonly HashSet<string> spent = [];
    readonly HashSet<Guid> withdrawn = [];
    readonly Dictionary<Guid,Grant> history = [];
    sealed record Approval(Guid Recipient,Grant Order,DateTimeOffset PrepareUntilUtc,long Revision,DateTimeOffset Started)
    {
        internal AwgAssignment AsAwg() => Order.Slot.Protocol==Method.Awg
            ? new(2,Recipient,Order,PrepareUntilUtc,Revision) : throw new InvalidDataException();
    }
    readonly Dictionary<Guid,Approval> approvals = [];
    readonly bool requireAwgApproval,requireXrayApproval;
    bool RequiresApproval(Method protocol) => protocol switch
    {
        Method.Awg=>requireAwgApproval, Method.Xray=>requireXrayApproval, _=>false
    };
    readonly Dictionary<Assignment,State> slots = [];
    readonly Lock sync = new();
    readonly string root;
    readonly string witness;
    readonly FileStream writer;
    readonly IProfileIssuer issuer;
    readonly IOfflineRetirement? offline;
    readonly CancellationTokenSource shutdown=new();
    readonly TimeProvider clock;
    readonly int target;
    readonly Func<Assignment,ProfileChecks> policy;
    ProfileChange? committed;
    long revision;
    bool faulted;

    internal ProfileCentre(string root, string witness, IProfileIssuer issuer, TimeProvider clock, int target,
        Func<Assignment,ProfileChecks> policy,bool requireAwgApproval=false,bool requireXrayApproval=false,
        IOfflineRetirement? offline=null)
    {
        if (!Path.IsPathFullyQualified(root) || !Path.IsPathFullyQualified(witness) || target <= 0)
            throw new InvalidDataException();
        this.root = root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        this.witness = Path.GetFullPath(witness);
        if (this.witness.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        this.issuer = issuer;
        this.offline=offline ?? issuer as IOfflineRetirement;
        this.clock = clock;
        this.target = target;
        this.policy = policy;
        this.requireAwgApproval=requireAwgApproval;
        this.requireXrayApproval=requireXrayApproval;
        if (Directory.CreateDirectory(root).Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException();
        writer = File.Open(Path.Combine(root,"profiles.lock"), FileMode.OpenOrCreate,FileAccess.Write,FileShare.None);
        try
        {
            ProfileChange? last=null;
            foreach (var path in Directory.EnumerateFiles(root,"*.change").Order(StringComparer.Ordinal))
            {
                if (path != FileFor(revision+1) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)
                    || Checkpoint.Head<ProfileChange>(path) is not { } entry || entry.Revision != revision+1)
                    throw new InvalidDataException();
                Reduce(entry);
                last=entry;
            }
            // The independently retained head is replaced first. A crash may leave exactly
            // one committed event to replay. Older backups require operator reconciliation.
            var head=Checkpoint.Head<ProfileChange>(this.witness);
            if (head!=null && head.Revision==revision+1)
            {
                Checkpoint.Save(FileFor(head.Revision),head);
                Reduce(head);
            }
            else if (head!=last) throw new InvalidDataException("Требуется сверка журнала центра.");
        }
        catch { writer.Dispose(); throw; }
    }

    public void Dispose()
    {
        lock(sync)
        {
            if (shutdown.IsCancellationRequested) return;
            faulted=true;
            writer.Dispose();
        }
        shutdown.Cancel();
    }
    string FileFor(long index) => Path.Combine(root,FormattableString.Invariant($"{index:D16}.change"));
    State Get(Assignment slot) => slots.TryGetValue(slot,out var state) ? state : new();

    void Record(ActionKind kind, Guid registration, Assignment? slot=null, Grant? order=null,
        Enrollment? enrollment=null, long through=0, ProfileStatus? snapshot=null, DeliveryKey? key=null,
        DateTimeOffset? prepareUntil=null,DateTimeOffset? at=null)
    {
        if (faulted || committed!=null && !Stable()) throw new InvalidOperationException();
        if (revision>=9007199254740991) throw new InvalidDataException();
        var entry=new ProfileChange(revision+1,at??clock.GetUtcNow(),kind,registration,slot,order,enrollment,through,snapshot,key,prepareUntil);
        // No rollback to a previous file on corruption. A failed commit invalidates this writer.
        faulted=true;
        var path=FileFor(entry.Revision);
        if (File.Exists(path)) throw new InvalidDataException();
        Checkpoint.Save(witness,entry);
        Checkpoint.Save(path,entry);
        Reduce(entry);
        faulted=false;
    }

    void Queue(State s,Grant order)=>s.Retiring.TryAdd(order,
        new(new(order,devices[order.Slot.Registration].Recipient,revision)));

    void Hold(State s)
    {
        s.Held=true;
        if (s.Pending is { } pending) Queue(s,pending);
        if (s.Active is { } active) Queue(s,active);
        s.Active=s.Pending=null;
        s.Requested=s.Authorized=null;
        s.Floor=s.Highest;
    }

    void Reduce(ProfileChange e)
    {
        committed=e;
        revision=e.Revision;
        if (e.Kind is ActionKind.Register or ActionKind.Rotate)
        {
            if (e.Enrollment is { } device) devices.Add(e.Registration,device);
            var key=e.Delivery ?? e.Enrollment!.Delivery;
            delivery[e.Registration]=key;
            spent.Add(key.Hash);
            return;
        }
        if (e.Kind==ActionKind.Withdraw)
        {
            withdrawn.Add(e.Registration);
            foreach (var (slot,state) in slots.Where(x=>x.Key.Registration==e.Registration))
            {
                Hold(state);
                state.Revision=revision;
            }
            return;
        }
        var s=slots[e.Slot!]=Get(e.Slot!);
        s.Revision=revision;
        switch (e.Kind)
        {
            case ActionKind.Issue:
                // Do not reinterpret a legacy direct issue as an operator-approved Xray order.
                if (requireXrayApproval && e.Slot!.Protocol==Method.Xray && e.PrepareUntilUtc==null)
                    throw new InvalidDataException();
                if (e.PrepareUntilUtc is { } deadline)
                {
                    if (e.Order is not { } grant || grant.Slot!=e.Slot || !RequiresApproval(grant.Slot.Protocol) ||
                        grant.Slot.Registration!=e.Registration || grant.Slot.Target!=target || grant.Generation!=s.Highest+1 ||
                        grant.Operation==Guid.Empty || s.Held || s.Pending!=null || deadline.Offset!=TimeSpan.Zero ||
                        deadline<=e.At || deadline>=grant.UntilUtc) throw new InvalidDataException();
                    approvals.Add(grant.Operation,new(devices[e.Registration].Recipient,grant,deadline,e.Revision,e.At));
                }
                s.Started=e.At;
                s.LastAgent="unknown";
                s.Pending=e.Order!;
                history.Add(s.Pending.Operation,s.Pending);
                s.Highest=s.Pending.Generation;
                s.Confirmed=s.Staged=false;
                break;
            case ActionKind.Confirm: s.Confirmed=true; s.ServerUtc=e.At; break;
            case ActionKind.Stage: s.Staged=true; s.AgentUtc=e.At; s.LastAgent="staged"; break;
            case ActionKind.AcceptBind:
                if (!s.Staged || !s.Confirmed || s.Held || s.Pending==null || s.Pending!=e.Order ||
                    e.Registration!=s.Pending.Slot.Registration || s.Requested!=null) throw new InvalidDataException();
                s.Requested=new(s.Pending,devices[e.Registration].Recipient,e.Revision);
                break;
            case ActionKind.Bind:
                s.LastAgent="bound";
                if (s.Active is { } prior) Queue(s,prior);
                s.Active=e.Order!;
                s.Authorized=s.Requested;
                s.Requested=null;
                s.Pending=null;
                s.Floor=Math.Max(s.Floor,s.Active.Generation-1);
                s.AgentUtc=e.At;
                break;
            case ActionKind.Cancel:
                s.Requested=null;
                s.LastAgent=s.Active==null ? "unknown" : "bound";
                Queue(s,s.Pending!);
                s.Pending=null;
                s.Staged=false;
                break;
            case ActionKind.Hold: Hold(s); break;
            case ActionKind.StopAccepted:
            case ActionKind.StopVerified:
                bool verified=e.Kind==ActionKind.StopVerified;
                if (e.Order is not { } item || item.Slot!=e.Slot || item.Slot.Registration!=e.Registration ||
                    !s.Retiring.TryGetValue(item,out var stop) || stop.Notice.Revision!=e.Through ||
                    stop.Evidence!=(verified?StopState.Accepted:StopState.Unknown)) throw new InvalidDataException();
                stop.Evidence=verified?StopState.Stopped:StopState.Accepted;
                break;
            case ActionKind.Retire: s.Retiring.Remove(e.Order!); s.ServerUtc=e.At; break;
            case ActionKind.Erase: s.Erased=Math.Max(s.Erased,e.Through); s.AgentUtc=e.At; break;
            case ActionKind.Regrant: s.Held=false; break;
            case ActionKind.Observe: s.Snapshot=e.Snapshot; break;
            default: throw new InvalidDataException();
        }
    }

    // Operator approves one specific, independently verified device binding. Device proof
    // is a separate high-entropy secret, never a station identifier or an upload token.
    internal bool Register(Enrollment device, ReadOnlySpan<byte> proof, bool approved, bool accepted)
    {
        lock(sync)
        {
            if (faulted || !accepted || device.Schema!=1 || device.Node==Guid.Empty
                || device.Registration==Guid.Empty || device.AcceptedUtc.Offset!=TimeSpan.Zero
                || device.AcceptedUtc<=DateTimeOffset.UnixEpoch || device.AcceptedUtc>clock.GetUtcNow()
                || device.Recipient==Guid.Empty || device.Terms<=0 || device.Delivery.Version!=1 ||
                !Store.ValidId(device.Delivery.Hash) || device.Delivery.Hash==device.Fingerprint ||
                !Verified(device,proof) || withdrawn.Contains(device.Registration)) return false;
            if (devices.TryGetValue(device.Registration,out var before)) return before==device;
            if (!approved || spent.Contains(device.Delivery.Hash) ||
                devices.Values.Any(d=>d.Node==device.Node || d.Fingerprint==device.Fingerprint)) return false;
            Record(ActionKind.Register,device.Registration,enrollment:device);
            return true;
        }
    }

    internal bool Rotate(Guid registration,ReadOnlySpan<byte> proof,DeliveryKey key)
    {
        lock(sync)
        {
            Authenticate(registration,proof);
            var current=delivery[registration];
            if (current==key) return true;
            if (key.Version!=checked(current.Version+1) || !Store.ValidId(key.Hash) || spent.Contains(key.Hash))
                return false;
            Record(ActionKind.Rotate,registration,key:key);
            return true;
        }
    }

    internal bool Registered(Enrollment expected)
    {
        lock(sync)
            return !faulted && devices.TryGetValue(expected.Registration,out var device) && device==expected &&
                !withdrawn.Contains(expected.Registration) && Stable();
    }

    // null means an unrelated LAN registration. An enrolled or withdrawn device
    // can never fall back to a legacy token file.
    internal bool? AuthorizeDelivery(Guid node,string header)
    {
        lock(sync)
        {
            var device=devices.Values.SingleOrDefault(d=>d.Node==node);
            if (device==null) return null;
            return !faulted && !withdrawn.Contains(device.Registration) && header.Length==71 &&
                header.StartsWith("Bearer ",StringComparison.Ordinal) && Store.ValidId(header[7..]) &&
                CryptographicOperations.FixedTimeEquals(Convert.FromHexString(delivery[device.Registration].Hash),
                    SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(header[7..])));
        }
    }

    internal ProfileOffer Offer(Guid registration,ReadOnlySpan<byte> proof,Method method)
    {
        lock(sync)
        {
            Authenticate(registration,proof);
            var slot=new Assignment(registration,target,method);
            var status=Status(slot);
            var s=Get(slot);
            return new(status,status.Server=="enabled" && status.Gate is "waiting" or "ready" ?
                s.Pending??s.Active : null,s.Held?s.Floor:0,s.Pending?.Generation,s.Highest);
        }
    }

    internal long? Notice(Guid node)
    {
        lock(sync)
        {
            var device=devices.Values.SingleOrDefault(x=>x.Node==node);
            if (faulted || device==null || withdrawn.Contains(device.Registration)) return null;
            return Math.Max(1,slots.Where(p=>p.Key.Registration==device.Registration)
                .Select(p=>p.Value.Revision).DefaultIfEmpty().Max());
        }
    }

    // Called at the existing centre maintenance boundary. Held and expired
    // candidates still need cleanup when the device is offline or withdrawn.
    internal void Sweep(TimeSpan preparation)
    {
        if (preparation<=TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(preparation));
        lock(sync)
        {
            foreach (var s in slots.Values.ToArray())
            {
                var now=clock.GetUtcNow();
                if ((s.Pending??s.Active) is { } current && policy(current.Slot).Paused)
                    Revoke(current.Slot,s.Highest);
                else if (s.Pending is { } order && (order.UntilUtc<=now || PreparationExpired(order) || now-s.Started>=preparation))
                    Cancel(order);
                else if (s.Requested!=null) FinishBinding(s,s.Requested);
                else if (s.Retiring.Count!=0) Retirement(s);
            }
        }
    }

    static bool Verified(Enrollment device, ReadOnlySpan<byte> proof) =>
        proof.Length==32 && device.Fingerprint is { Length:64 } hash && hash.All(char.IsAsciiHexDigit)
        && hash==hash.ToUpperInvariant()
        && CryptographicOperations.FixedTimeEquals(SHA256.HashData(proof),Convert.FromHexString(hash));

    internal IProfileLink Authenticate(Guid registration, ReadOnlySpan<byte> proof)
    {
        lock(sync)
        {
            if (faulted || !devices.TryGetValue(registration,out var device) || withdrawn.Contains(registration)
                || !Verified(device,proof)) throw new UnauthorizedAccessException();
            return new Link(this,registration);
        }
    }

    bool Allowed(Assignment slot) => !faulted && slot.Target==target && !withdrawn.Contains(slot.Registration)
        && devices.TryGetValue(slot.Registration,out var device) && slot.Protocol switch
        { Method.Awg=>device.Awg, Method.Xray=>device.Xray, _=>false };

    bool Valid(Grant order) => Allowed(order.Slot) && order.Operation!=Guid.Empty &&
        order.Generation is >0 and <=9007199254740991 && order.UntilUtc.Offset==TimeSpan.Zero &&
        order.UntilUtc>clock.GetUtcNow() && issuer.Safe(order.Slot);

    // Only the operator boundary supplies the decision ID and durations. Reusing
    // a decision cannot extend the order, create another generation or clear a hold.
    internal AwgAssignment? ApproveAwg(Enrollment device,Guid decision,TimeSpan lifetime,TimeSpan preparation)
        => Approve(Method.Awg,device,decision,lifetime,preparation)?.AsAwg();

    // The server prepares a locked Xray credential. Only the authenticated
    // device obtains the order through Offer.
    internal Grant? ApproveXray(Enrollment device,Guid decision,TimeSpan lifetime,TimeSpan preparation)
    {
        lock(sync)
        {
            var approval=Approve(Method.Xray,device,decision,lifetime,preparation);
            return approval!=null && IssueCore(approval.Order) ? approval.Order : null;
        }
    }

    Approval? Approve(Method protocol,Enrollment device,Guid decision,TimeSpan lifetime,TimeSpan preparation)
    {
        lock(sync)
        {
            var slot=new Assignment(device.Registration,target,protocol);
            var s=Get(slot);
            if (!RequiresApproval(protocol) || decision==Guid.Empty || preparation<=TimeSpan.Zero ||
                lifetime<=preparation || !Allowed(slot) || devices[slot.Registration]!=device ||
                !policy(slot).Permitted || !issuer.Safe(slot) || !Stable() || s.Held || s.Retiring.Count!=0)
                return null;
            if (history.TryGetValue(decision,out var prior))
                return s.Pending==prior && !PreparationExpired(prior) && approvals.TryGetValue(decision,out var old)
                    && prior.UntilUtc-s.Started==lifetime && old.PrepareUntilUtc-s.Started==preparation ? old : null;
            if (s.Pending!=null || s.Highest>=9007199254740991) return null;
            // Resolve an unverified active Xray lease before recording another order.
            if (protocol==Method.Xray && s.Active is { } active && !Ready(active)) return null;
            var now=clock.GetUtcNow();
            if (lifetime>DateTimeOffset.MaxValue-now) return null;
            var g=new Grant(slot,s.Highest+1,decision,now+lifetime);
            Record(ActionKind.Issue,device.Registration,slot,g,prepareUntil:now+preparation,at:now);
            return approvals[decision];
        }
    }

    bool PreparationExpired(Grant g) => approvals.TryGetValue(g.Operation,out var approval) &&
        clock.GetUtcNow()>=approval.PrepareUntilUtc;

    internal AwgAssignment? AssignedAwg(AwgInquiry query,ReadOnlySpan<byte> proof)
    {
        lock(sync)
        {
            Authenticate(query.Registration,proof);
            if (query.Schema!=2 || devices[query.Registration].Recipient!=query.Recipient)
                throw new UnauthorizedAccessException();
            var slot=new Assignment(query.Registration,target,Method.Awg);
            var s=Get(slot);
            if (!requireAwgApproval || s.Held || s.Pending is not { } g ||
                !approvals.TryGetValue(g.Operation,out var a) || a.Order!=g || s.Highest!=g.Generation ||
                !Stable() || !policy(slot).Permitted || !Valid(g) || PreparationExpired(g)) return null;
            return a.AsAwg();
        }
    }

    // Called only for a separately approved, centre-selected order. Neither a
    // target nor a generation supplied by the device is an issuance decision.
    internal bool PairAwg(Grant approved,ReadOnlySpan<byte> proof,AwgClientKey key)
    {
        lock(sync)
        {
            var slot=approved.Slot;
            Authenticate(slot.Registration,proof);
            var s=Get(slot);
            if (issuer is not JournalIssuer journal || slot.Protocol!=Method.Awg || !Valid(approved) ||
                devices[slot.Registration].Recipient!=key.Recipient || !policy(slot).Permitted ||
                !Stable() || s.Held || s.Retiring.Count!=0 || s.Floor>=approved.Generation) return false;
            if (!requireAwgApproval || !approvals.TryGetValue(approved.Operation,out var decision) ||
                decision.Order!=approved || decision.Recipient!=key.Recipient || s.Highest!=approved.Generation ||
                s.Pending!=approved && s.Active!=approved || s.Pending==approved && PreparationExpired(approved)) return false;
            return journal.Pin(approved,key) && IssueCore(approved);
        }
    }

    internal bool Issue(Grant order)
        => !RequiresApproval(order.Slot.Protocol) && IssueCore(order);

    bool IssueCore(Grant order)
    {
        lock(sync)
        {
            if (!Valid(order)) return false;
            var slot=order.Slot;
            var s=Get(slot);
            if (s.Held || s.Floor>=order.Generation || s.Pending==order && PreparationExpired(order)) return false;
            if (history.TryGetValue(order.Operation,out var previous))
            {
                if (previous!=order || (s.Active!=order && s.Pending!=order)) return false;
            }
            else
            {
                if (s.Pending!=null || order.Generation!=s.Highest+1 || s.Retiring.Count!=0) return false;
                Record(ActionKind.Issue,slot.Registration,slot,order);
                s=Get(slot);
            }
            var presence=issuer.Inspect(order);
            if (presence==Presence.Missing && s.Pending==order && !s.Confirmed)
            {
                issuer.Create(order);
                presence=issuer.Inspect(order);
            }
            if (presence!=Presence.Enabled || s.Pending==order && PreparationExpired(order)) return false;
            if (!s.Confirmed && s.Pending==order) Record(ActionKind.Confirm,slot.Registration,slot,order);
            return true;
        }
    }

    // The durable retirement queue is the outbox. Never hold the journal lock
    // while waiting on the independent path or accept a reply for a later order.
    async Task Deliver(Removal stop,IOfflineRetirement sender)
    {
        var notice=stop.Notice;
        var verify=stop.Evidence==StopState.Accepted;
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        StopState result;
        try
        {
            result=await sender.RequestStop(notice,verify,limit.Token).WaitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException or HttpRequestException)
        { return; }
        if (result!=(verify?StopState.Stopped:StopState.Accepted)) return;
        lock(sync)
        {
            var g=notice.Order;
            if (faulted || limit.IsCancellationRequested || Get(g.Slot).Retiring.GetValueOrDefault(g)!=stop) return;
            Record(verify?ActionKind.StopVerified:ActionKind.StopAccepted,g.Slot.Registration,g.Slot,g,
                through:notice.Revision);
        }
    }

    internal (StopNotice Notice,StopState Evidence,Task Pending)? Delivery(Grant order)
    {
        lock(sync) return Get(order.Slot).Retiring.TryGetValue(order,out var row)
            ? (row.Notice,row.Evidence,row.Pending) : null;
    }

    // Run after journal replay, before resuming issuance. No device, activation,
    // preparation expiry or new operator decision is needed to replay a stop.
    // Completion means the current attempts ended, not that retirement succeeded.
    internal Task ResumeRetirements()
    {
        lock(sync)
        {
            if (faulted || committed!=null && !Stable()) throw new InvalidDataException();
            var pending=new List<Task>();
            foreach (var s in slots.Values.Where(x=>x.Retiring.Count!=0).ToArray())
            {
                Retirement(s);
                pending.AddRange(s.Retiring.Values.Select(x=>x.Pending));
            }
            return Task.WhenAll(pending);
        }
    }

    bool Retirement(State s)
    {
        if (faulted) return false;
        foreach (var (item,stop) in s.Retiring.ToArray())
        {
            Presence presence;
            try
            {
                presence=issuer.Inspect(item);
                if (presence is not (Presence.Unknown or Presence.Conflict))
                {
                    if (presence!=Presence.Retired) issuer.Retire(item);
                    presence=issuer.Inspect(item);
                }
            }
            catch (Exception ex) when (ex is TimeoutException or HttpRequestException { StatusCode:null }
                or TaskCanceledException { InnerException:TimeoutException })
            {
                // Transport loss during inspection or removal is ambiguous. Do not
                // swallow journal IO errors, identity conflicts or explicit denials.
                presence=Presence.Unknown;
            }
            if (presence==Presence.Unknown && offline!=null && stop.Evidence!=StopState.Stopped &&
                stop.Pending.IsCompleted) stop.Pending=Task.Run(()=>Deliver(stop,offline));
            if (presence==Presence.Retired)
                Record(ActionKind.Retire,item.Slot.Registration,item.Slot,item);
        }
        return s.Retiring.Count==0;
    }

    internal bool Cancel(Grant candidate)
    {
        lock(sync)
        {
            var s=Get(candidate.Slot);
            if (s.Pending!=candidate) return s.Retiring.ContainsKey(candidate) && Retirement(s);
            Record(ActionKind.Cancel,candidate.Slot.Registration,candidate.Slot,candidate);
            return Retirement(s);
        }
    }

    internal bool Revoke(Assignment slot,long through)
    {
        lock(sync)
        {
            if (!slots.TryGetValue(slot,out var s) || through<1 || through!=s.Highest) return false;
            if (!s.Held) Record(ActionKind.Hold,slot.Registration,slot,through:through);
            return Retirement(s);
        }
    }

    internal bool Regrant(Assignment slot,long decisionRevision)
    {
        lock(sync)
        {
            var s=Get(slot);
            if (!Allowed(slot) || !s.Held || s.Retiring.Count!=0 || decisionRevision!=s.Revision) return false;
            Record(ActionKind.Regrant,slot.Registration,slot);
            return true;
        }
    }

    // Report committed retirement only. Merely recording Withdraw, or
    // receiving a request ACK from an offline issuer, is not a removal.
    internal ServerRemoval RemovalStatus(Enrollment expected)
    {
        lock(sync)
        {
            var id=expected.Registration;
            if (!Stable() || !devices.TryGetValue(id,out var device) || device!=expected || !withdrawn.Contains(id))
                return ServerRemoval.Unknown;
            return slots.Where(p=>p.Key.Registration==id).All(p=>p.Value.Held &&
                p.Value.Active==null && p.Value.Pending==null && p.Value.Retiring.Count==0)
                ?ServerRemoval.Removed:ServerRemoval.Pending;
        }
    }

    internal bool Withdraw(Guid registration)
    {
        lock(sync)
        {
            if (!devices.ContainsKey(registration)) return false;
            if (!withdrawn.Contains(registration)) Record(ActionKind.Withdraw,registration);
            var done=true;
            foreach (var pair in slots.Where(p=>p.Key.Registration==registration))
                done &= Retirement(pair.Value);
            return done;
        }
    }

    // A repeat may arrive after revocation invalidated the ordinary link. Permit
    // exactly this operation with the original proof. Never restore other rights.
    internal bool WithdrawDevice(Guid registration,ReadOnlySpan<byte> proof)
    {
        lock(sync)
        {
            if (faulted || !devices.TryGetValue(registration,out var device) || !Verified(device,proof))
                throw new UnauthorizedAccessException();
            return Withdraw(registration);
        }
    }

    internal bool Ready(Grant order)
    {
        lock(sync)
        {
            var s=Get(order.Slot);
            return Valid(order) && policy(order.Slot).Permitted && !s.Held && s.Active==order &&
                s.Authorized is { } a && a.Order==order && Stable() && issuer.Inspect(order)==Presence.Enabled &&
                issuer.InspectTraffic(a)==Traffic.Open;
        }
    }

    // A prepared identity does not authorize traffic. Pin the device decision
    // to the durable AcceptBind event, never to a later observation revision.
    bool Stable()
    {
        if (faulted || committed==null) return false;
        try
        {
            if (Checkpoint.Head<ProfileChange>(witness)==committed &&
                Checkpoint.Head<ProfileChange>(FileFor(revision))==committed) return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException) { }
        faulted=true;
        return false;
    }

    bool FinishBinding(State s,Admission a)
    {
        var g=a.Order;
        bool Current() => s.Requested==a && s.Pending==g && !s.Held && s.Highest==g.Generation &&
            s.Staged && s.Confirmed && Valid(g) && !PreparationExpired(g) && devices[g.Slot.Registration].Recipient==a.Recipient &&
            policy(g.Slot) is { Permitted:true, RoundBoundary:true } && Stable();
        if (!Current()) return false;
        try
        {
            if (issuer.Admit(a)!=Traffic.Open || issuer.InspectTraffic(a)!=Traffic.Open || !Current())
                return false;
        }
        finally
        {
            // A pause may become visible while the engine reply is in flight.
            if (!faulted && s.Requested==a && policy(g.Slot).Paused) Revoke(g.Slot,s.Highest);
            else if (!faulted && s.Requested==a && PreparationExpired(g)) Cancel(g);
        }
        if (s.Requested!=a || s.Held) return false;
        Record(ActionKind.Bind,g.Slot.Registration,g.Slot,g);
        Retirement(s);
        return Ready(g);
    }

    // Centre only, after Sweep. A null lead disables renewal. The local rule can
    // select an active grant but cannot change its binding, lifetime or preparation.
    internal IReadOnlyDictionary<Assignment,Renewal> RenewDue(Func<Grant,TimeSpan?> lead)
    {
        Grant[] active;
        lock(sync)
            active=slots.Values.Select(s=>s.Active).OfType<Grant>()
                .Where(g=>RequiresApproval(g.Slot.Protocol)).ToArray();
        var results=new Dictionary<Assignment,Renewal>();
        foreach (var g in active)
        {
            if (lead(g) is not { } before) continue;
            lock(sync)
            {
                try { results[g.Slot]=Renew(g,before); }
                catch (Exception ex) when (!faulted && ex is IOException or HttpRequestException or TimeoutException)
                {
                    // A remote write may already have succeeded. Leave the persisted
                    // operation intact for reconciliation on the next maintenance pass.
                    results[g.Slot]=Renewal.Unknown;
                }
            }
        }
        return results;
    }

    Renewal Renew(Grant g,TimeSpan before)
    {
        var slot=g.Slot;
        var s=Get(slot);
        if (s.Active!=g || s.Held || !Allowed(slot) || !approvals.TryGetValue(g.Operation,out var previous) ||
            previous.Order!=g || previous.Recipient!=devices[slot.Registration].Recipient)
            return Renewal.Review;
        var lifetime=g.UntilUtc-previous.Started;
        var window=previous.PrepareUntilUtc-previous.Started;
        if (before<window || before>=lifetime || s.Pending==null && s.Highest!=g.Generation)
            return Renewal.Review; // a cancelled candidate must not trigger an issuance loop
        var now=clock.GetUtcNow();
        if (g.UntilUtc<=now) return Renewal.Review;
        if (g.UntilUtc-now>before) return Renewal.NotDue;
        if (s.Retiring.Count!=0 || !Ready(g)) return Renewal.Deferred;
        var device=devices[slot.Registration];
        if (s.Pending is { } pending)
        {
            if (!approvals.TryGetValue(pending.Operation,out var a) || a.Order!=pending ||
                a.Recipient!=device.Recipient || PreparationExpired(pending)) return Renewal.Review;
            if (slot.Protocol==Method.Awg || s.Confirmed) return Renewal.AwaitingDevice;
            // Reconcile Xray after a lost creation reply, using only the original decision.
            return ApproveXray(device,pending.Operation,pending.UntilUtc-a.Started,
                a.PrepareUntilUtc-a.Started)==pending ? Renewal.AwaitingDevice : Renewal.Unknown;
        }
        var decision=Guid.NewGuid();
        if (slot.Protocol==Method.Awg)
            return ApproveAwg(device,decision,lifetime,window)!=null ? Renewal.AwaitingDevice : Renewal.Deferred;
        if (ApproveXray(device,decision,lifetime,window)!=null) return Renewal.AwaitingDevice;
        return s.Pending==null ? Renewal.Deferred : Renewal.Unknown;
    }

    // Called by the centre's scheduler, never by the relay. At most one attempt per
    // invocation. A pending attempt keeps its operation even after a lost response.
    internal Grant? Maintain(Assignment slot, ProfileChecks checks, TimeSpan lifetime,
        TimeSpan renewBefore, TimeSpan preparation)
    {
        lock(sync)
        {
            if (preparation<=TimeSpan.Zero || renewBefore<preparation || lifetime<=renewBefore)
                throw new ArgumentOutOfRangeException(nameof(lifetime));
            var s=Get(slot);
            if (checks.Paused || policy(slot).Paused)
            {
                if (s.Highest>0) Revoke(slot,s.Highest);
                return null;
            }
            if (!Retirement(s) || s.Held || !Allowed(slot)) return null;
            var now=clock.GetUtcNow();
            if (s.Pending is { } pending && (now>=pending.UntilUtc || PreparationExpired(pending) || now-s.Started>=preparation))
            {
                Cancel(pending);
                return null;
            }
            if (!checks.Permitted || !issuer.Safe(slot)) return null;
            if (s.Pending!=null) return Issue(s.Pending) ? s.Pending : null;
            if (s.Active is { } active && active.UntilUtc-now>renewBefore)
                return Ready(active) ? active : null;
            var order=new Grant(slot,s.Highest+1,Guid.NewGuid(),now+lifetime);
            return Issue(order) ? order : null;
        }
    }

    sealed class Link(ProfileCentre owner,Guid registration) : IProfileLink
    {
        bool Eligible(Grant order)
        {
            var s=owner.Get(order.Slot);
            return order.Slot.Registration==registration && owner.Valid(order) && !s.Held &&
                (s.Active==order || s.Pending==order && s.Confirmed && !owner.PreparationExpired(order)) &&
                owner.issuer.Inspect(order)==Presence.Enabled;
        }
        public byte[] Fetch(Grant order)
        {
            lock(owner.sync)
            {
                if (!Eligible(order)) throw new UnauthorizedAccessException();
                return owner.issuer.ReadForDevice(order);
            }
        }
        public bool Staged(Grant order)
        {
            lock(owner.sync)
            {
                if (!Eligible(order)) return false;
                var s=owner.Get(order.Slot);
                if (s.Pending==order && !s.Staged) owner.Record(ActionKind.Stage,registration,order.Slot,order);
                return true;
            }
        }
        public bool Bound(Grant order)
        {
            lock(owner.sync)
            {
                if (registration!=order.Slot.Registration || !owner.Stable()) return false;
                var s=owner.Get(order.Slot);
                if (s.Highest!=order.Generation || s.Held || s.Active!=order && s.Pending!=order) return false;
                var checks=owner.policy(order.Slot);
                if (checks.Paused)
                {
                    owner.Revoke(order.Slot,s.Highest);
                    return false;
                }
                if (!checks.Permitted || !checks.RoundBoundary || !Eligible(order)) return false;
                if (s.Active==order) return owner.Ready(order);
                if (!s.Staged) return false;
                if (s.Requested==null) owner.Record(ActionKind.AcceptBind,registration,order.Slot,order);
                return owner.FinishBinding(s,s.Requested!);
            }
        }
        public bool Erased(Assignment slot,long through)
        {
            lock(owner.sync)
            {
                var s=owner.Get(slot);
                if (slot.Registration!=registration || !owner.Allowed(slot) || !s.Held || through!=s.Floor) return false;
                if (s.Erased<through) owner.Record(ActionKind.Erase,registration,slot,through:through);
                return true;
            }
        }
    }

    internal ProfileStatus Status(Assignment slot)
    {
        lock(sync)
        {
            if (faulted || slot.Target!=target || !Enum.IsDefined(slot.Protocol) ||
                !devices.ContainsKey(slot.Registration)) throw new InvalidDataException();
            var s=Get(slot);
            var current=s.Pending??s.Active;
            string server=s.Highest==0 ? "none" : s.Held ? s.Retiring.Count>0 ? "revoking" : "revoked" :
                current==null ? "none" : !s.Confirmed && s.Pending!=null ? "provisioning" :
                issuer.Inspect(current)==Presence.Enabled ? "enabled" : "unknown";
            if (s.Active!=null && s.Pending==null && server=="enabled" && !Ready(s.Active)) server="unknown";
            string agent=s.Erased>=s.Highest && s.Highest>0 ? "erased" : s.LastAgent;
            string gate=s.Held ? "revoked" : !Allowed(slot) ? "not_granted" : current==null ? "waiting" :
                current.UntilUtc<=clock.GetUtcNow() || s.Pending==current && PreparationExpired(current) ? "expired" :
                !issuer.Safe(slot) ? "isolation_required" :
                !policy(slot).Permitted ? "paused" :
                server=="enabled" && agent=="bound" ? "ready" : "waiting";
            var status=new ProfileStatus(1,slot.Target,slot.Protocol,current?.Generation??s.Highest,s.Revision,server,agent,gate);
            if (status==s.Snapshot) return status;
            status=status with { Revision=revision+1 };
            status.Validate(s.Snapshot);
            Record(ActionKind.Observe,slot.Registration,slot,snapshot:status);
            return status;
        }
    }
}
