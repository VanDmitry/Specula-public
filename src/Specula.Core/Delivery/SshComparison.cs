namespace Specula.Delivery;

// The inventory, VPN destinations and network classes are independently verified
// inputs from the centre. Neither a DNS alias nor a client's self-report grants trust.
public sealed record SshSource(int Id,string Role,long Epoch,int Endpoint);
public sealed record SshSeries(SshLeg Leg,int? Network);
public sealed record SshLink(string State,Guid? EventId,int Revision);

public static class SshComparison
{
    static bool? Outcome(SshLeg leg) => leg.Code switch
    {
        "ssh_transport_verified"=>true,
        "ssh_transport_failed" when leg.Reason is not ("pin_mismatch" or "signature_invalid" or "dns_failed")
            && leg.Next!="resolve"=>false,
        _=>null
    };

    // Call once per VPN method with its own attempt's exact address revision.
    public static string Pair(SshPair pair,int? vpnEndpoint,long currentEpoch,double windowMs)
    {
        SshEvidence.Validate(pair);
        var a=pair.Vad;
        var b=pair.Control;
        if (a.Code=="skipped" || b.Code=="skipped")
            return b.Reason=="control_invalid"?"control_invalid":"partial";
        var x=a.Binding!;
        var y=b.Binding!;
        if (x.Endpoint!=vpnEndpoint || a.Epoch!=currentEpoch || b.Epoch!=currentEpoch)
            return "target_unverified";
        if (x.Host==y.Host || x.Trust==y.Trust || x.Target==y.Target || x.Endpoint==y.Endpoint)
            return "control_invalid";
        if (x.Port!=y.Port || x.Family!=y.Family || x.Conditions!=y.Conditions ||
            x.Path=="unknown" || x.Path!=y.Path || x.Route!=y.Route) return "different_conditions";
        if (!double.IsFinite(windowMs) || windowMs<0 || Math.Abs(a.OffsetMs-b.OffsetMs)>windowMs)
            return "unpaired";
        return (Outcome(a),Outcome(b)) switch
        {
            (true,true)=>"both_verified",
            (false,true)=>"vad_only_failed",
            (true,false)=>"control_only_failed",
            (false,false)=>"both_failed",
            _=>"inconclusive"
        };
    }

    static bool Near(DateTimeOffset a,double durationA,DateTimeOffset b,double durationB,
        double uncertainty,double tolerance)
    {
        var delta=(a-b).TotalMilliseconds;
        var gap=Math.Max(0,delta>=0?delta-durationB:-delta-durationA);
        return double.IsFinite(tolerance) && gap+uncertainty<=tolerance;
    }

    // True when every allowed clock offset fits the window, false when
    // disjoint even at the nearest offsets. A boundary overlap is uncertain.
    internal static bool? EventWindow(SshLeg leg,SshServerEvent e,double toleranceMs)
    {
        if (leg.ClockErrorMs is not { } a || e.ClockErrorMs is not { } b ||
            !double.IsFinite(toleranceMs) || toleranceMs<0) return null;
        var uncertainty=a+b;
        var duration=e.Phases[^1].Ms;
        if (Near(leg.StartUtc,leg.ElapsedMs!.Value,e.StartUtc,duration,uncertainty,toleranceMs))
            return true;
        return Near(leg.StartUtc,leg.ElapsedMs.Value,e.StartUtc,duration,-uncertainty,toleranceMs)
            ? null:false;
    }

    public static string Networks(SshSeries left,SshSeries right,double toleranceMs)
    {
        var a=left.Leg;
        var b=right.Leg;
        SshEvidence.Validate(a);
        SshEvidence.Validate(b);
        var x=a.Binding;
        var y=b.Binding;
        if (x==null || y==null || a.ElapsedMs==null || b.ElapsedMs==null) return "partial";
        if (a.Role!=b.Role || a.Epoch!=b.Epoch || x with { Route=null, PeerConfirmed=false } !=
            y with { Route=null, PeerConfirmed=false }) return "different_series";
        if (x.Path=="unknown" || left.Network is not >0 || right.Network is not >0) return "unknown_path";
        if (left.Network==right.Network) return "same_network";
        if (a.ClockErrorMs==null || b.ClockErrorMs==null) return "uncertain";
        return Near(a.StartUtc,a.ElapsedMs.Value,b.StartUtc,b.ElapsedMs.Value,
            a.ClockErrorMs.Value+b.ClockErrorMs.Value,toleranceMs)?"comparable":"unpaired";
    }

    public static SshLink Correlate(SshLeg leg,SshSource source,IEnumerable<SshServerEvent> accepted,
        SshCoverage? coverage,double toleranceMs,bool conflict=false,int candidateClients=1,SshLink? previous=null)
    {
        SshEvidence.Validate(leg);
        SshLink Result(string state,Guid? id=null) =>
            previous!=null && previous.State==state && previous.EventId==id?previous:
                new(state,id,checked((previous?.Revision??0)+1));
        if (leg.Tag==null || leg.Binding?.Endpoint!=source.Endpoint || leg.Role!=source.Role ||
            leg.Epoch!=source.Epoch || leg.ClockErrorMs==null) return Result("unknown");
        if (conflict) return Result("conflict");
        if (candidateClients!=1) return Result(candidateClients>1?"ambiguous":"unknown");
        bool uncertain=!double.IsFinite(toleranceMs) || leg.ClockErrorMs>toleranceMs;
        var matches=new Dictionary<Guid,SshServerEvent>();
        foreach (var e in accepted)
        {
            SshEvidence.Validate(e);
            if (e.Source!=source.Id || e.Role!=source.Role || e.Epoch!=source.Epoch ||
                e.Endpoint!=source.Endpoint || e.Tag!=leg.Tag) continue;
            var window=EventWindow(leg,e,toleranceMs);
            if (window!=true) { uncertain|=window==null; continue; }
            if (matches.TryGetValue(e.EventId,out var prior) &&
                (prior with { Phases=e.Phases }!=e || !prior.Phases.SequenceEqual(e.Phases)))
                return Result("conflict");
            matches[e.EventId]=e;
        }
        if (matches.Count>1) return Result("ambiguous");
        if (uncertain) return Result("unknown");
        if (matches.Count==0)
        {
            if (coverage==null) return Result("no_coverage");
            SshEvidence.Validate(coverage);
            if (coverage.Source!=source.Id || coverage.Role!=source.Role || coverage.Epoch!=source.Epoch ||
                !coverage.Ready || coverage.Restarts>0 || coverage.Missing>0 || coverage.Queued>0 || coverage.Limited>0 ||
                (leg.StartUtc-coverage.SinceUtc).TotalMilliseconds<leg.ClockErrorMs ||
                (coverage.ThroughUtc-leg.StartUtc).TotalMilliseconds<leg.ElapsedMs+leg.ClockErrorMs)
                return Result("no_coverage");
            return Result("no_match");
        }
        var match=matches.Values.Single();
        return Result(match.Stage=="write_ok" && leg.Code=="ssh_transport_verified"?
            "both_confirmed":match.Stage,match.EventId);
    }
}
