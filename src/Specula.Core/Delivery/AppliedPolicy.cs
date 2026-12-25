using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;

namespace Specula.Delivery;

internal sealed record AppliedPolicy(Guid Node, Policy Policy, DateTimeOffset AppliedUtc);
internal sealed record PolicyFault(int Version,string Digest,string Code)
{
    internal const string Header="X-Specula-Policy-Fault";
    internal bool Valid=>Version>0 && Digest is {Length:64} && Digest.All(char.IsAsciiHexDigitUpper) &&
        Code is "invalid" or "older" or "conflict" or "target" or "dns_scope" or "dns_choice" or
            "direct_binding" or "ssh_binding" or "both_bindings" or "network_unknown" or "local_profile";
    internal bool Matches(Policy? p)=>Valid && p?.Version==Version && Digest==ReleaseQuery.Digest(p);
}
internal sealed record StationFault(Guid Node,Guid Beat,PolicyFault Fault);
internal enum ApplyResult { Unchanged, Applied, Rejected }

// Only the collector may commit a candidate, at a completed round boundary.
// The local profile remains authoritative for endpoint bindings and credentials.
internal sealed class PolicyFile(RuntimeState home, Guid node,Func<int,IPAddress,bool>? available=null)
{
    readonly string file = home.PathFor("applied-policy");
    internal AppliedPolicy? Current()
    {
        if (!File.Exists(file)) return null;
        var current = Checkpoint.Current<AppliedPolicy>(file);
        if (current == null || current.Node != node || current.Policy == null || current.Policy.IssuedUtc - current.AppliedUtc > ContactState.ClockTolerance)
            throw new InvalidDataException("Проверьте файл применённых параметров.");
        return current;
    }

    readonly string rejection=home.PathFor("policy-rejection");
    sealed record Rejection(Guid Node,int Baseline,PolicyFault Fault);
    internal PolicyFault? Rejected(AppliedPolicy? active)
    {
        var item=Checkpoint.Current<Rejection>(rejection);
        return item?.Node==node && item.Baseline==(active?.Policy.Version??0) && item.Fault is {Valid:true} ? item.Fault:null;
    }

    bool DnsAuthorized(Settings bound,Settings local) =>
        bound.DnsName==null || LocalObservation.HasLocalChoice(home,local) &&
            ((bound with { Configuration=local.Configuration })==local ||
             Participation.Load(home) is { } link && link.Node==node && link.HasConsent(home));

    string? Binding(Settings bound)
    {
        try
        {
            bool Missing(int? index,string? source)=>index is int i &&
                !(available??BoundNetwork.IsAvailable)(i,IPAddress.Parse(source!));
            var direct=Missing(bound.Direct?.InterfaceIndex,bound.Direct?.SourceAddress);
            var ssh=Missing(bound.Ssh?.InterfaceIndex,bound.Ssh?.SourceAddress);
            return direct && ssh?"both_bindings":direct?"direct_binding":ssh?"ssh_binding":null;
        }
        catch (Exception ex) when (ex is NetworkInformationException or System.Net.Sockets.SocketException
            or PlatformNotSupportedException or UnauthorizedAccessException)
        { return "network_unknown"; }
    }

    internal PolicyFault? Feedback(AppliedPolicy? active,Func<Settings> read)
    {
        var rejected=Rejected(active);
        if (active==null) return rejected;
        var p=active.Policy;
        string? code;
        try
        {
            var local=read();
            var bound=p.Bind(local);
            code=!DnsAuthorized(bound,local)?"dns_choice":Binding(bound);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or
            ArgumentException or FormatException or JsonException) { code="local_profile"; }
        // The operator evaluates the published candidate. A fault on the
        // previous policy must not hide a rejection of its replacement.
        return code==null || rejected?.Version>p.Version ? rejected : new(p.Version,ReleaseQuery.Digest(p),code);
    }

    internal bool RetryBinding(Policy candidate,Func<Settings> read)
    {
        if (Rejected(Current()) is not { Code:"direct_binding" or "ssh_binding" or "both_bindings" or "network_unknown" } f ||
            !f.Matches(candidate)) return false;
        try { return Binding(candidate.Bind(read()))==null; }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or
            ArgumentException or FormatException or JsonException) { return false; }
    }

    internal ApplyResult Apply(Policy proposed, Settings local, DateTimeOffset now)
    {
        var before = Current();
        ApplyResult Reject(string code)
        {
            var fault=new PolicyFault(proposed.Version,ReleaseQuery.Digest(proposed),code);
            if (fault.Valid && Rejected(before)!=fault)
                Checkpoint.Replace(rejection,JsonSerializer.SerializeToUtf8Bytes(new Rejection(node,before?.Policy.Version??0,fault),Wire.Options));
            return ApplyResult.Rejected;
        }
        var reason="invalid";
        try
        {
            proposed.Validate(now);
            if (before!=null && proposed.Version<before.Policy.Version) return Reject("older");
            if (before!=null && proposed.Version==before.Policy.Version && proposed!=before.Policy) return Reject("conflict");
            if (before?.Policy == proposed) return ApplyResult.Unchanged;
            if (proposed.Dns!=null && proposed.Dns!=local.DnsName) return Reject("dns_scope");
            reason="target";
            var bound = proposed.Bind(local);
            if (!DnsAuthorized(bound,local)) return Reject("dns_choice");
            if (Binding(bound) is { } problem) return Reject(problem);
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or FormatException) { return Reject(reason); }
        var archive=Path.Combine(home.Root,"state","versions",proposed.Version.ToString(System.Globalization.CultureInfo.InvariantCulture)+".json");
        if (File.Exists(archive) && Checkpoint.Current<Policy>(archive)!=proposed) return Reject("conflict");
        if (!File.Exists(archive)) Checkpoint.Replace(archive,JsonSerializer.SerializeToUtf8Bytes(proposed,Wire.Options));
        if (before != null) Checkpoint.Replace(file+".previous",File.ReadAllBytes(file));
        Checkpoint.Replace(file,JsonSerializer.SerializeToUtf8Bytes(new AppliedPolicy(node,proposed,now),Json.Options));
        return ApplyResult.Applied;
    }

    internal Settings Effective(Settings local)
    {
        var state=Current();
        if (state == null) return local;
        state.Policy.Validate(state.AppliedUtc);
        var active=state.Policy.Bind(local);
        // Keep the original DNS-specific scope intact. The policy revision is carried
        // separately on every measurement and in the applied checkpoint.
        return active.DnsName == null ? active : active with { Configuration = local.Configuration };
    }
}
