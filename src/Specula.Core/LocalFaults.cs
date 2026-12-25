using System.ComponentModel;
using System.Globalization;

namespace Specula;

// The class of a failure is distinct from its cause. A refused socket does
// not identify the process, firewall, service or operator responsible.
public sealed record ProbeFault(string Source,string Category,string Stage,string Route,string Confidence,
    int? SystemCode,int? InterfaceIndex,double? DurationMs,IReadOnlyDictionary<string,double> CompletedMs)
{
    public string? Reason { get; init; }
    public int? HttpStatus { get; init; }
    public int? BoundIndex { get; init; }
}

// The physical helper uses this type on its local pipe only. No exception
// text, runtime type names, command output, hosts, addresses or credentials.
public sealed record FaultTrace(string Stage,int? SystemCode=null,string? Reason=null,
    double? ConnectMs=null,double? CommandMs=null,double? OutputMs=null,int? HttpStatus=null)
{
    internal static int? Native(Exception? error)
    {
        for(int depth=0;error!=null && depth<8;depth++,error=error.InnerException)
        {
            if(error is Win32Exception { NativeErrorCode: >0 and <=65535 } w) return w.NativeErrorCode;
            if(((uint)error.HResult >> 16)==0x8007 && (error.HResult&65535)!=0) return error.HResult&65535;
            if(error is AggregateException { InnerExceptions.Count: >1 }) break;
        }
        return null;
    }

    internal static FaultTrace Capture(string stage,Exception? error=null,string? reason=null) =>
        new(stage,Native(error),reason ?? error switch
        {
            UnauthorizedAccessException=>"access",
            TimeoutException=>"timeout",
            _=>null
        });
}

public static partial class LocalFaults
{
    static bool Known(string source)=>source is Channel.Network or Channel.Internet or Channel.Working
        or Channel.Server or Channel.Awg or Channel.Xray;

    static bool Phase(string source,string? stage) => stage is "probe" or "preflight" || source switch
    {
        Channel.Network => stage is "interfaces" or "dns",
        Channel.Server => stage is "ssh_connect" or "ssh_command" or "ssh_output" or "ssh_process",
        Channel.Awg => stage is "awg_idle" or "awg_prepare" or "awg_start" or "awg_input" or "awg_reply"
            or "awg_exit" or "http" or "udp_attempt" or "awg_handshake_confirmed" or "https_verified",
        Channel.Xray => stage is "tcp_attempt" or "outer_tcp_connected" or "https_verified" or "physical_helper"
            or "proxy" or "tls" or "http",
        Channel.Internet or Channel.Working => stage is "dns" or "tcp" or "tls" or "http" or "physical_helper",
        _=>false
    };
    static bool Reason(string? reason)=>reason is "authentication" or "host_key" or "refused" or "timeout"
        or "unreachable" or "command_exit" or "access" or "not_allowed" or "invalid_sample" or "helper_error"
        or "transport" or "ssh_error" or "io" or "crypto" or "operation";
    static bool Time(double? value)=>value is null or (>=0 and <=120000);
    static bool Valid(Observation row,FaultTrace t)
    {
        if(!Known(row.Source) || !Phase(row.Source,t.Stage) || t.Reason!=null && !Reason(t.Reason) ||
            t.SystemCode is <=0 or >65535 || !Time(t.ConnectMs) || !Time(t.CommandMs) || !Time(t.OutputMs))
            return false;
        if(t.HttpStatus is int http && (http is <100 or >599 || row.Code!="http_status" ||
            !Channel.IsFreshVpn(row.Source))) return false;
        if(t is {ConnectMs:null,CommandMs:null,OutputMs:null}) return true;
        return row.Source==Channel.Server && row.DurationMs is double d && t.ConnectMs!=null &&
            (t.CommandMs==null || t.Stage is "ssh_command" or "ssh_output") &&
            (t.OutputMs==null || t.CommandMs!=null && t.Stage=="ssh_output") &&
            t.ConnectMs.Value+(t.CommandMs??0)+(t.OutputMs??0)<=d+1;
    }

    static int? Index(string? value)=>int.TryParse(value,NumberStyles.None,CultureInfo.InvariantCulture,
        out var i) && i>0 ? i : null;
    static string Category(string code,string? reason,int? native,string? dns) =>
        (code,reason,native,dns) switch
    {
        (_, "timeout",_,_) or (_,_,10060 or 1460,_) or (_,_,_,"cancelled") => "timeout",
        (_, "host_key" or "authentication" or "access" or "not_allowed",_,_) or (_,_,5 or 10013,_)
            or (_,_,_,"blocked") => "denied",
        (_, "command_exit",_,_) => "service",
        (_, "refused" or "unreachable",_,_) => "os",
        (_,_,not null,_) => "os",
        (_, "helper_error" or "invalid_sample",_,_) => "instrument",
        (_,_,_,"empty") => "missing",
        _ => code switch
        {
            "handshake_timeout" or "tcp_timeout" or "tls_timeout" or "http_timeout" or "https_timeout"
                or "probe_timeout_unclassified" => "timeout",
            "ssh_known_hosts_missing" or "agent_configuration" or "interface_mismatch" or "agent_busy"
                or "peer_busy" or "peer_state_unverified" or "tls_trust_unavailable" => "denied",
            "http_status" or "unexpected_https_body" => "service",
            "agent_invalid_reply" or "ssh_invalid_sample" => "instrument",
            "unconfigured" or "fresh_not_due" or "interfaces_partial" or "no_up_interfaces" => "missing",
            _ => "unknown"
        }
    };
    static string InferStage(Observation row,string? dns)
    {
        var phase=row.Evidence?.GetValueOrDefault("timeout_phase")??row.Evidence?.GetValueOrDefault("stage");
        if(Phase(row.Source,phase)) return phase!;
        return row.Code switch
        {
            "ssh_known_hosts_missing" or "interface_mismatch" or "agent_preflight" or "agent_configuration"
                or "tls_trust_unavailable"=>"preflight",
            "ssh_invalid_sample"=>"ssh_output",
            "peer_state_unverified" or "peer_busy" when row.Source==Channel.Awg=>"awg_idle",
            "dns_failed"=>"dns",
            "tcp_failed" or "tcp_timeout"=>"tcp",
            "tls_failed" or "tls_timeout"=>"tls",
            "http_failed" or "http_status" or "http_timeout" or "unexpected_https_body" or "unexpected_egress"=>"http",
            _ when row.Source==Channel.Network=>dns is "blocked" or "empty" or "resolver_error" or "cancelled"
                ? "dns":"interfaces",
            _=>"unknown"
        };
    }

    // Call on an immutable primary row, or after attaching local supplements.
    public static ProbeFault? Describe(Observation row)
    {
        if(row.Kind!=ObservationKind.Measurement || !Known(row.Source)) return null;
        string? Value(string key)=>row.Evidence?.GetValueOrDefault(key);
        string? dns=row.Source==Channel.Network?Value("dns_status"):null;
        if(row.State==ProbeState.Healthy && row.Code!="interfaces_partial" &&
            dns is not ("resolver_error" or "empty" or "blocked" or "cancelled")) return null;
        var t=row.Trace is {} detail && Valid(row,detail)?detail:null;
        var reason=t?.Reason ?? (row.Source==Channel.Server && Reason(Value("ssh_reason"))?Value("ssh_reason"):null);
        var stage=t?.Stage??InferStage(row,dns);
        var category=Category(row.Code,reason,t?.SystemCode,dns);
        var socket=Index(Value("socket_interface"));
        var bound=Index(Value("interface_index"));
        string route=row.Code=="unexpected_egress" || socket!=null && bound!=null && socket!=bound ? "mismatch" :
            Value("egress")=="verified" && row.Code=="https_verified" ? "verified_exit" :
            Value("path") is "physical" or "bound" or "system" or "working_proxy" ||
                row.Code=="agent_path_unverified" ? "unverified":"unknown";
        string confidence=t?.SystemCode!=null || reason!=null && category!="unknown" || row.Code=="http_status" ||
            category=="timeout" || dns is "resolver_error" or "blocked" ? "observed" :
            stage=="unknown" && category=="unknown" ? "unknown":"partial";
        Dictionary<string,double> phases=new();
        void Add(string name,double? ms)
        {
            if(ms is >=0 and <=120000 && (row.DurationMs==null || ms<=row.DurationMs+1)) phases[name]=ms.Value;
        }
        Add("ssh_connect",t?.ConnectMs);
        Add("ssh_command",t?.CommandMs);
        Add("ssh_output",t?.OutputMs);
        int? status=t?.HttpStatus;
        if(row.Metrics is {} metrics)
        {
            foreach(var key in new[]{"tcp_ms","negotiation_ms","https_ms","dns_ms","socket_observation_ms"})
                if(metrics.TryGetValue(key,out var ms)) Add(key[..^3],ms);
            if(row.Code=="http_status" && (metrics.TryGetValue("http_status",out var http) ||
                metrics.TryGetValue("local_http_status",out http)) && double.IsInteger(http) && http is >=100 and <=599)
                status=(int)http;
            if(row.Source==Channel.Awg && metrics.TryGetValue(AwgTiming.Begin,out var begin) && AwgTiming.Valid(row))
            {
                Add("awg_write",(metrics[AwgTiming.Sent]-begin)/1000);
                if(metrics.TryGetValue(AwgTiming.Handshake,out var hs)) Add("awg_handshake",(hs-begin)/1000);
            }
            if(row.Source==Channel.Xray && metrics.TryGetValue(XrayPhase.StartKey,out var a) &&
                metrics.TryGetValue(XrayPhase.ConnectedKey,out var b) && metrics.TryGetValue(XrayPhase.EndKey,out var c)
                && AwgTiming.Bounds(a,b,c) && new XrayPhase((long)a,(long)b,(long)c).Valid(row))
                Add("outer_tcp",(b-a)/1000);
        }
        return new(row.Source,category,stage,route,confidence,t?.SystemCode,socket,row.DurationMs,phases)
            { Reason=reason, HttpStatus=status, BoundIndex=bound };
    }
}
