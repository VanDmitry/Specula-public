using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver;

// Inputs from the authenticated round and the centre inventory, never from Config
// or the server report. VPN revisions are actual attempt destinations per method.
internal sealed record SshInventoryTarget(SshSource Source,SshBinding Expected);
internal sealed record SshInventory(SshPlan Plan,SshInventoryTarget Vad,SshInventoryTarget Control);
internal sealed record SshVpnRevision(SshRoundKey Key,Method Method,long Epoch,int Endpoint);
internal sealed record SshSideView(SshSource Source,Guid? Attempt,string Target,string? Code,string? Next,
    string? Reason,bool? PeerConfirmed,double? TransportMs,SshSourceHealth Health,SshAssessment? Evidence,int LinkRevision);
internal sealed record SshOperatorView(SshRoundKey Key,Guid? Record,string Observer,long Epoch,SshInventory Inventory,
    string Comparison,bool? AwgMatches,bool? XrayMatches,SshSideView Vad,SshSideView Control)
{
    public long? IndexRevision { get; init; }
    public string? IndexDigest { get; init; }
    public string? ClientDigest { get; init; }
}

internal sealed partial class SshInbox
{
    internal static string Binding(int index,SshSource source,SshPlan plan,SshInventoryTarget target,SshLeg? leg)
    {
        var expected=target.Expected;
        var id=index==0?plan.Vad:plan.Control;
        return source!=target.Source || source.Epoch!=plan.Epoch || expected.Target!=id ||
            expected.Endpoint!=source.Endpoint || expected.PeerConfirmed || expected.Path=="unknown"
            ?"inventory_mismatch":leg==null?"missing":leg.Code=="skipped"?"skipped":
            leg.Epoch!=plan.Epoch || leg.StartUtc<plan.FromUtc || leg.StartUtc>=plan.UntilUtc?"stale":
            leg.Binding! with {PeerConfirmed=false}!=expected?"target_unverified":"verified";
    }

    internal Task<SshOperatorView> ReviewAsync(SshRoundKey key,string observer,SshInventory catalog,
        SshSlot? slot,SshVpnRevision? awg,SshVpnRevision? xray,int vadCandidates,int controlCandidates,
        DateTimeOffset now,TimeSpan freshness,double toleranceMs,double windowMs,int budgetMs,
        SshOperatorView? previous=null,CancellationToken cancel=default) =>
        ReviewCore(key,observer,catalog,slot,awg,xray,vadCandidates,controlCandidates,now,freshness,
            toleranceMs,windowMs,budgetMs,previous,cancel,null);

    internal async Task<SshOperatorView> ReviewAsync(SshAttemptIndex index,SshRoundKey key,
        SshVpnRevision? awg,SshVpnRevision? xray,DateTimeOffset now,TimeSpan freshness,
        double toleranceMs,double windowMs,int budgetMs,SshOperatorView? previous=null,CancellationToken cancel=default)
    {
        var row=index.Find(key);
        if (previous?.IndexRevision>index.Revision ||
            previous?.IndexRevision==index.Revision && previous.IndexDigest!=index.Digest ||
            previous?.ClientDigest!=null && previous.ClientDigest!=row.Digest) throw new InvalidDataException();
        var view=await ReviewCore(key,row.Observer,row.Inventory,row.Slot,awg,xray,0,0,now,freshness,
            toleranceMs,windowMs,budgetMs,previous,cancel,index);
        return view with { IndexRevision=index.Revision,IndexDigest=index.Digest,ClientDigest=row.Digest };
    }

    async Task<SshOperatorView> ReviewCore(SshRoundKey key,string observer,SshInventory catalog,
        SshSlot? slot,SshVpnRevision? awg,SshVpnRevision? xray,int vadCandidates,int controlCandidates,
        DateTimeOffset now,TimeSpan freshness,double toleranceMs,double windowMs,int budgetMs,
        SshOperatorView? previous,CancellationToken cancel,SshAttemptIndex? attempts)
    {
        cancel.ThrowIfCancellationRequested();
        if (attempts==null && previous?.IndexRevision!=null) throw new InvalidDataException();
        var plan=catalog.Plan;
        if (observer is not ("external" or "reference") || key.Node==Guid.Empty || key.Session==Guid.Empty ||
            key.Round==Guid.Empty || slot!=null && (slot.Key!=key || slot.RecordId==Guid.Empty) ||
            plan.Epoch<=0 || plan.FromUtc.Offset!=TimeSpan.Zero || plan.UntilUtc.Offset!=TimeSpan.Zero ||
            plan.FromUtc>=plan.UntilUtc || now.Offset!=TimeSpan.Zero || freshness<=TimeSpan.Zero ||
            !double.IsFinite(toleranceMs) || toleranceMs<0 || !double.IsFinite(windowMs) || windowMs<0 ||
            vadCandidates<0 || controlCandidates<0 || budgetMs is <1 or >5000)
            throw new InvalidDataException();
        if (slot!=null) SshEvidence.Validate(slot.Pair);
        if (previous!=null && (previous.Key!=key || previous.Observer!=observer || previous.Epoch!=plan.Epoch ||
            previous.Inventory!=catalog ||
            previous.Record!=null && previous.Record!=slot?.RecordId)) throw new InvalidDataException();

        async Task<SshSideView> Side(int index,SshInventoryTarget target,SshLeg? leg,int candidates,SshSideView? prior)
        {
            var source=senders[index].Source;
            if (prior!=null && (prior.Source!=source || prior.Attempt!=null && prior.Attempt!=leg?.Attempt))
                throw new InvalidDataException();
            var binding=Binding(index,source,plan,target,leg);
            var last=prior?.Evidence?.Link;
            if (last==null && prior is {LinkRevision:>0}) last=new("unknown",null,prior.LinkRevision);
            SshSideView View(SshSourceHealth health,SshAssessment? evidence)=>new(source,leg?.Attempt,binding,
                leg?.Code,leg?.Next,leg?.Reason,leg?.Binding?.PeerConfirmed,leg?.TransportMs,health,evidence,
                evidence?.Link.Revision ?? (last==null?0:last.State=="unknown"?last.Revision:checked(last.Revision+1)));
            SshSideView Unknown(string state)=>View(new(source.Role,state,null,null,null,null,null,null,null),null);
            if (!enabled(source)) return Unknown("disabled");
            var store=stores[index];
            SshSideView Read()
            {
                try
                {
                    var health=store.Health(now,freshness);
                    if (binding!="verified") return View(health,null);
                    var evidence=attempts==null?store.Assess(leg!,toleranceMs,candidates,last,budgetMs):
                        store.AssessIndexed(leg!,toleranceMs,last,budgetMs,
                            e=>attempts.Candidates(leg!,source,e,toleranceMs),attempts.Complete);
                    return View(health,evidence);
                }
                catch (SshCapacityException) { return Unknown("full"); }
                catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
                { return Unknown("unreadable"); }
            }
            var result=await store.ReadWithinAsync(Read,()=>Unknown("timeout"),budgetMs,cancel);
            return enabled(source)?result:Unknown("disabled");
        }

        var sides=await Task.WhenAll(Side(0,catalog.Vad,slot?.Pair.Vad,vadCandidates,previous?.Vad),
            Side(1,catalog.Control,slot?.Pair.Control,controlCandidates,previous?.Control));
        var a=sides[0];
        var b=sides[1];
        bool? Matches(SshVpnRevision? revision,Method method)=>
            a.Target!="verified" || revision==null || revision.Method!=method || revision.Key!=key ||
            revision.Epoch!=plan.Epoch || revision.Endpoint<=0?null:revision.Endpoint==a.Source.Endpoint;
        var comparison=slot==null?"missing":
            a.Target=="skipped" || b.Target=="skipped"?SshComparison.Pair(slot.Pair,null,plan.Epoch,windowMs):
            a.Target!="verified" || b.Target!="verified"?"target_unverified":
            SshComparison.Pair(slot.Pair,a.Source.Endpoint,plan.Epoch,windowMs);
        return new(key,slot?.RecordId,observer,plan.Epoch,catalog,comparison,Matches(awg,Method.Awg),
            Matches(xray,Method.Xray),a,b);
    }
}

internal sealed record SshSideTotals(int Missing,int Skipped,int Attempts,int Unverified,int Verified,int Complete,int Exact,
    IReadOnlyDictionary<string,int> Failures)
{
    internal double? ExactFraction=>Attempts==0?null:(double)Exact/Attempts;
}

internal sealed record SshSeriesTotals(int Scheduled,int Comparable,SshSideTotals Vad,SshSideTotals Control)
{
    // One latest projection per planned round. Reject repeated attempts instead
    // of inflating counts. Different observers and epochs are separate series.
    internal static SshSeriesTotals Count(IEnumerable<SshOperatorView> latest)
    {
        var rows=latest.ToArray();
        if (rows.Select(r=>(r.Key.Node,r.Observer,r.Epoch,r.IndexRevision,r.IndexDigest,r.Inventory,r.Vad.Source,r.Control.Source)).Distinct().Skip(1).Any() ||
            rows.Select(r=>r.Key).Distinct().Count()!=rows.Length ||
            rows.Where(r=>r.Record!=null).GroupBy(r=>r.Record).Any(g=>g.Count()>1) ||
            rows.SelectMany(r=>new[]{r.Vad,r.Control}).Where(s=>s.Attempt!=null)
                .GroupBy(s=>s.Attempt).Any(g=>g.Count()>1) ||
            rows.SelectMany(r=>new[]{r.Vad,r.Control}).Where(s=>s.Evidence?.Link.EventId!=null)
                .GroupBy(s=>(s.Source,s.Evidence!.Link.EventId)).Any(g=>g.Count()>1)) throw new InvalidDataException();
        SshSideTotals Side(SshSideView[] sides)
        {
            var attempts=sides.Where(s=>s.Code is not (null or "skipped")).ToArray();
            return new(sides.Count(s=>s.Attempt==null),sides.Count(s=>s.Code=="skipped"),attempts.Length,
                attempts.Count(s=>s.Target!="verified"),
                attempts.Count(s=>s.Target=="verified" && s.Code=="ssh_transport_verified"),
                attempts.Count(s=>s.Evidence?.Coverage=="complete"),
                attempts.Count(s=>s.Evidence?.Link.EventId!=null),
                attempts.Where(s=>s.Code=="ssh_transport_failed").GroupBy(s=>s.Next!)
                    .ToDictionary(g=>g.Key,g=>g.Count()));
        }
        return new(rows.Length,rows.Count(r=>r.Comparison is "both_verified" or "vad_only_failed"
            or "control_only_failed" or "both_failed"),Side(rows.Select(r=>r.Vad).ToArray()),
            Side(rows.Select(r=>r.Control).ToArray()));
    }
}
