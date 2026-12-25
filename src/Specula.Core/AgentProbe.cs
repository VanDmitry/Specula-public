using System.Globalization;
using System.Net;

namespace Specula;

internal sealed record AgentRequest(int Schema, Guid Nonce, string Channel, string SourceAddress, int InterfaceIndex,
    string Destination, int DestinationPort, string ExpectedAddress);

internal sealed record AgentReply(int Schema, Guid Nonce, string Channel, string Version,
    string Status, string? Code, string? SourceAddress, int? InterfaceIndex, string? Destination, int? DestinationPort,
    bool Isolated, bool FreshFlow, bool NoGlobalChanges, string? ObservedAddress, double? HttpsMs,
    long SentBytes, long ReceivedBytes, int Attempts, string? Stage = null, int? HttpStatus = null)
{
    internal FaultTrace? LocalFault {get;init;}
    internal XrayPhase? Phase { get; init; }
    internal System.Net.IPEndPoint? DeniedEndpoint { get; init; }
}

// Only built-in implementations can provide evidence. A profile is never a command to execute.
internal static class AgentProbe
{
    public static ProbeResult Interpret(AgentRequest request, AgentReply? reply)
    {
        if (request.Schema != 1 || request.Nonce == Guid.Empty || !Channel.IsFreshVpn(request.Channel)
            || request.InterfaceIndex <= 0 || request.DestinationPort is < 1 or > 65535
            || !IPAddress.TryParse(request.ExpectedAddress,out _)
            || reply is not { Schema: 1 } || reply.Nonce != request.Nonce || reply.Channel != request.Channel
            || string.IsNullOrEmpty(reply.Version) || reply.Version.Length > 60 || reply.Version.Any(char.IsControl))
            return new(ProbeState.Unavailable, "agent_invalid_reply");
        if (request.Channel == Channel.Awg && reply is { Status:"unavailable", Code:AwgSafety.Unknown,
            Attempts:0, SentBytes:0, ReceivedBytes:0 }) return new(ProbeState.Unavailable,AwgSafety.Unknown);
        if (reply is { Status:"skipped", Attempts:0, SentBytes:0, ReceivedBytes:0, Stage:null,
            ObservedAddress:null, HttpStatus:null, HttpsMs:null })
        {
            string reason = reply.Code is "peer_busy" or "peer_state_unverified" or "agent_configuration"
                or "interface_mismatch" or "agent_busy" ? reply.Code : "agent_preflight";
            return new(ProbeState.Skipped, reason);
        }
        if (!reply.Isolated || !reply.FreshFlow || !reply.NoGlobalChanges || reply.InterfaceIndex != request.InterfaceIndex
            || !SameIp(reply.SourceAddress, request.SourceAddress) || !SameIp(reply.Destination, request.Destination)
            || reply.DestinationPort != request.DestinationPort || reply.Attempts != 1
            || reply.SentBytes is < 0 or > 1_048_576 || reply.ReceivedBytes is < 0 or > 1_048_576
            || reply.HttpsMs is < 0 or > 120_000 || reply.HttpsMs is double elapsed && !double.IsFinite(elapsed)
            || reply.Status == "ok" && (reply.Stage != "https_verified" || reply.Code != null ||
                reply.HttpStatus is not (>= 200 and < 300) || !IPAddress.TryParse(reply.ObservedAddress,out _))
            || reply.Status == "failed" && (reply.Stage == "https_verified" || reply.ObservedAddress != null)
            || request.Channel == Channel.Awg && (reply.SentBytes == 0 || reply.Stage is "tcp_attempt" or "outer_tcp_connected")
            || request.Channel == Channel.Xray && reply.Stage is "udp_attempt" or "awg_handshake_confirmed")
            return new(ProbeState.Unavailable, "agent_path_unverified");
        // Never forward arbitrary strings from the runner into a research archive.
        var evidence = new Dictionary<string, string> { ["path"] = "physical",
            ["agent_version"] = request.Channel == Channel.Awg ? "1-awg" : "1-xray" };
        evidence["interface_index"] = request.InterfaceIndex.ToString(CultureInfo.InvariantCulture);
        if (reply.Stage is "https_verified" or "awg_handshake_confirmed" or "udp_attempt" or "outer_tcp_connected" or "tcp_attempt")
            evidence["stage"] = reply.Stage;
        var metrics = new Dictionary<string, double> { ["tx_bytes"] = reply.SentBytes,
            ["rx_bytes"] = reply.ReceivedBytes, ["attempts"] = reply.Attempts };
        if (request.Channel == Channel.Xray && reply is { Status:"unavailable", Code:"connect_denied_10013",
            Stage:"tcp_attempt", SentBytes:0, ReceivedBytes:0, HttpsMs:null, HttpStatus:null, ObservedAddress:null })
        {
            evidence["exception_type"] = "SocketException";
            return new(ProbeState.Unavailable, "agent_inconclusive", metrics, evidence);
        }
        if (reply.Status == "ok" && reply.SentBytes > 0 && reply.ReceivedBytes > 0 && reply.HttpsMs is > 0)
        {
            if (SameIp(reply.ObservedAddress, request.ExpectedAddress))
            {
                evidence["egress"] = "verified";
                metrics["https_ms"] = reply.HttpsMs.Value;
                metrics["http_status"] = reply.HttpStatus!.Value;
                return new(ProbeState.Healthy, "https_verified", metrics, evidence);
            }
            return new(ProbeState.Failed, "unexpected_egress", metrics, evidence);
        }
        if (reply.Status == "failed")
        {
            bool supported = SupportedFailure(request.Channel,reply.Stage,reply.Code,reply.SentBytes,reply.ReceivedBytes);
            if (supported) return new(ProbeState.Failed, reply.Code!, metrics, evidence)
                { LocalHttpStatus=reply.Code=="http_status"?reply.HttpStatus:null };
            return new(ProbeState.Unavailable, "agent_inconclusive", metrics, evidence);
        }
        return new(ProbeState.Unavailable, "agent_invalid_reply");
    }

    internal static bool SupportedFailure(string channel,string? stage,string? code,long tx,long rx) =>
        (channel,stage,code) switch
    {
        (Channel.Awg,"udp_attempt","handshake_timeout") => tx > 0,
        (Channel.Awg,"awg_handshake_confirmed","tls_failed" or "http_status" or
            "unexpected_https_body" or "https_timeout" or "tcp_failed") => tx > 0 && rx > 0,
        (Channel.Xray,"tcp_attempt","tcp_failed") => tx == 0 && rx == 0,
        (Channel.Xray,"outer_tcp_connected","proxy_no_data") => tx > 0,
        (Channel.Xray,"outer_tcp_connected","tls_failed" or "http_status" or
            "unexpected_https_body" or "unexpected_egress") => tx > 0 && rx > 0,
        (_, "https_verified", "unexpected_egress") => tx > 0 && rx > 0,
        _ => false
    };

    private static bool SameIp(string? a, string b) =>
        IPAddress.TryParse(a, out var first) && IPAddress.TryParse(b, out var second) && first.Equals(second);
}
