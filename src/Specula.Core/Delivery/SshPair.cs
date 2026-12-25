using System.Text.Json.Serialization;

namespace Specula.Delivery;

// The enclosing observation owns node, collection session, round, record and
// profile. Endpoint is the exact address revision in the trusted inventory, not
// a free-form DNS name. Trust is a reference, never a public/private key.
public sealed record SshBinding(int Target,int Host,int Endpoint,int Trust,int Port,int Family,
    int Conditions,string Path,int? Route,[property:JsonRequired] bool PeerConfirmed);
public sealed record SshPhase(string Name,[property:JsonRequired] double Ms);
public sealed record SshLeg(string Role,Guid Attempt,long Epoch,string Method,SshBinding? Binding,
    DateTimeOffset StartUtc,[property:JsonRequired] double OffsetMs,double? ClockErrorMs,double? ResolveMs,
    SshPhase[] Phases,string Code,string? Next,string? Reason,double? ElapsedMs,
    [property:JsonPropertyName("ssh_transport_ms")] double? TransportMs,string? Tag);
public sealed record SshPair(string Code,SshLeg Vad,SshLeg Control);

// Separate source stream. No server measurements in an observer's server slot.
// Source must also match the authenticated principal at the receiver.
public sealed record SshServerEvent(Guid EventId,int Source,string Role,long Epoch,int Endpoint,
    DateTimeOffset StartUtc,double? ClockErrorMs,SshPhase[] Phases,string Stage,string? Error,string? Tag);
public sealed record SshCoverage(int Source,string Role,long Epoch,Guid Boot,int Version,
    DateTimeOffset SinceUtc,DateTimeOffset ThroughUtc,[property:JsonRequired] bool Ready,
    [property:JsonRequired] int Restarts,[property:JsonRequired] int Limited,
    [property:JsonRequired] int Missing,[property:JsonRequired] int Queued,
    [property:JsonRequired] bool IngressObserved);

public static class SshEvidence
{
    static readonly string[] Steps=["tcp","ident","kexinit","host_verified","newkeys_both","service_accept"];
    static readonly string[] ServerSteps=["accepted","ident","kexinit","newkeys_both","request_seen","reply_built","write_ok"];
    static bool Time(double value) => double.IsFinite(value) && value>=0 && value<=TimeSpan.MaxValue.TotalMilliseconds;
    static bool ValidUtc(DateTimeOffset value) => value.Offset==TimeSpan.Zero && value>DateTimeOffset.UnixEpoch;
    static bool Tag(string? tag) => tag==null || tag is { Length:64 } && tag.All(char.IsAsciiHexDigit) &&
        tag==tag.ToUpperInvariant();
    static bool Role(string role) => role is "vad" or "control";
    static void Require(bool valid)
    {
        if (!valid) throw new InvalidDataException("Invalid U07 evidence");
    }

    static double Sequence(SshPhase[] phases,string[] order)
    {
        if (phases==null || phases.Length>order.Length) throw new InvalidDataException();
        double last=0;
        for (int i=0;i<phases.Length;i++)
        {
            var p=phases[i];
            Require(p!=null && (p.Name==order[i] || order==ServerSteps && i==6 && p.Name=="write_failed") &&
                Time(p.Ms) && p.Ms>=last);
            last=p!.Ms;
        }
        return last;
    }

    static bool Failure(string? phase,string? reason) => phase switch
    {
        "resolve"=>reason is "dns_failed" or "timeout",
        "tcp"=>reason is "refused" or "unreachable" or "timeout" or "reset",
        "ident"=>reason is "timeout" or "eof" or "malformed" or "reset",
        "kexinit"=>reason is "timeout" or "eof" or "incompatible" or "reset",
        "host_verified"=>reason is "timeout" or "eof" or "signature_invalid" or "pin_mismatch" or "reset",
        "newkeys_both"=>reason is "timeout" or "eof" or "protocol_error" or "reset",
        "service_accept"=>reason is "timeout" or "eof" or "wrong_service" or "integrity_error" or "reset",
        _=>false
    };

    public static void Validate(SshPair pair)
    {
        Require(pair.Code=="ssh_pair_v1" && pair.Vad is {Role:"vad"} && pair.Control is {Role:"control"} &&
            pair.Vad.Attempt!=pair.Control.Attempt);
        Validate(pair.Vad);
        Validate(pair.Control);
    }

    internal static void ValidateBinding(SshBinding b,bool confirmed) =>
        Require(b.Target>0 && b.Host>0 && b.Endpoint>0 && b.Trust>0 && b.Conditions>0 &&
                b.Family is 4 or 6 && b.Port is >0 and <=65535 and not 22 &&
                b.Path is "system" or "physical" or "unknown" && (b.Route==null || b.Route>0) &&
                (b.Path!="physical" || b.Route>0) && b.PeerConfirmed==confirmed);

    public static void Validate(SshLeg leg)
    {
        Require(Role(leg.Role) && leg.Method=="ssh_transport_v1" && leg.Attempt!=Guid.Empty &&
            leg.Epoch>0 && ValidUtc(leg.StartUtc) && Time(leg.OffsetMs) && Tag(leg.Tag) &&
            (leg.ClockErrorMs==null || Time(leg.ClockErrorMs.Value)) &&
            (leg.ResolveMs==null || Time(leg.ResolveMs.Value)));
        var last=Sequence(leg.Phases,Steps);
        int n=leg.Phases.Length;
        if (leg.Binding is { } b)
            ValidateBinding(b,n>0);
        if (leg.Code=="skipped")
        {
            Require(n==0 && leg.Tag==null && leg.ElapsedMs==null && leg.ResolveMs==null &&
                leg.TransportMs==null && leg.Next==null && leg.Reason is "no_consent" or "paused" or
                "unsupported" or "no_target" or "no_trust" or "budget" or "revoked" or "stopped" or
                "control_invalid" or "stale" or "interrupted");
            return;
        }
        Require(leg.Binding!=null && leg.ElapsedMs is double elapsed && Time(elapsed) && elapsed>=last &&
            (leg.Tag==null || n>=5));
        if (leg.Code=="ssh_transport_verified")
        {
            Require(n==Steps.Length && last>0 && leg.TransportMs==last && leg.Next==null && leg.Reason==null);
            return;
        }
        Require(n<Steps.Length && leg.TransportMs==null &&
            (leg.Next==Steps[n] || n==0 && leg.Next=="resolve" && leg.ResolveMs!=null));
        Require(leg.Code switch
        {
            "ssh_transport_failed"=>Failure(leg.Next,leg.Reason),
            "inconclusive"=>leg.Reason is "unknown" or "local" or "cancelled" or "interrupted",
            _=>false
        });
    }

    public static void Validate(SshServerEvent e)
    {
        Require(e.EventId!=Guid.Empty && e.Source>0 && Role(e.Role) && e.Epoch>0 && e.Endpoint>0 &&
            ValidUtc(e.StartUtc) && (e.ClockErrorMs==null || Time(e.ClockErrorMs.Value)) && Tag(e.Tag));
        Sequence(e.Phases,ServerSteps);
        Require(e.Phases.Length>0 && e.Stage==e.Phases[^1].Name && (e.Tag==null || e.Phases.Length>=4) &&
            e.Error is null or "timeout" or "reset" or "eof" or "protocol" or "limited" or "write" or "local" &&
            (e.Stage=="write_failed")== (e.Error=="write") && (e.Stage!="write_ok" || e.Error==null));
    }

    public static void Validate(SshCoverage c) =>
        Require(c.Source>0 && Role(c.Role) && c.Epoch>0 && c.Boot!=Guid.Empty && c.Version>0 &&
            ValidUtc(c.SinceUtc) && ValidUtc(c.ThroughUtc) && c.ThroughUtc>=c.SinceUtc && c.Restarts>=0 &&
            c.Limited>=0 && c.Missing>=0 && c.Queued>=0);
}
