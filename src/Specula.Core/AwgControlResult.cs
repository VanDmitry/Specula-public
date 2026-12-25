using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Specula;

// The caller owns a single hash-checked child, its private pipe and its deadline.
// No stdout value can identify an interface or substitute for child termination.
internal static class AwgControlResult
{
    private sealed record Wire(bool Handshake, long Sent, long Received, string Code, int Status, double ElapsedMs,
        long? FirstWriteUs=null, long? FirstSentUs=null, long? ControlEndUs=null, long? HandshakeUs=null);

    private static readonly JsonSerializerOptions Protocol = new()
    {
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 2
    };

    internal static ProbeResult Read(ReadOnlySpan<byte> stdout, int? exitCode, int physicalIndex,
        DateTimeOffset? launched=null, DateTimeOffset? exited=null)
    {
        static ProbeResult Invalid() => new(ProbeState.Unavailable, "agent_invalid_reply");
        if (exitCode is null) return new(ProbeState.Unavailable, AwgSafety.Unknown);
        if (exitCode is not (0 or 5) || physicalIndex <= 0 || stdout.Length is 0 or > 512) return Invalid();
        try
        {
            // Validate the legacy fields independently, including duplicate/unknown checks.
            // A malformed or repeated optional value must not change the probe outcome.
            using var doc = JsonDocument.Parse(stdout.ToArray(), new JsonDocumentOptions { MaxDepth = 256 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Invalid();
            if (!root.TryGetProperty("RetryProof", out var value))
                return exitCode == 0 ? Primary(root.Deserialize<Wire>(Protocol), physicalIndex, launched, exited) : Invalid();

            var buffer = new System.Buffers.ArrayBufferWriter<byte>();
            int count = 0;
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                foreach (var field in root.EnumerateObject())
                    if (field.NameEquals("RetryProof")) count++;
                    else field.WriteTo(writer);
                writer.WriteEndObject();
            }
            var primary = exitCode == 0
                ? Primary(JsonSerializer.Deserialize<Wire>(buffer.WrittenSpan, Protocol), physicalIndex, launched, exited)
                : Invalid();
            // The helper may return proof alone on its existing no-send exit.
            if (count != 1 || value.ValueKind != JsonValueKind.String ||
                (exitCode == 5 ? root.GetPropertyCount() != 1 : primary.Code == "agent_invalid_reply"))
                return primary;
            string? text;
            try { text = value.GetString(); }
            catch (InvalidOperationException) { return primary; }
            return LocalAwgRetry.Decode(text) != null ? primary with { RetryProof = text } : primary;
        }
        catch (JsonException) { return Invalid(); }
        catch (InvalidOperationException) { return Invalid(); }
    }

    private static ProbeResult Primary(Wire? r, int physicalIndex, DateTimeOffset? launched, DateTimeOffset? exited)
    {
        static ProbeResult Invalid() => new(ProbeState.Unavailable, "agent_invalid_reply");
        if (r is null || !double.IsFinite(r.ElapsedMs) || r.ElapsedMs is <= 0 or > 120000 ||
            r.Sent is <= 0 or > 1048576 || r.Received is < 0 or > 1048576 ||
            r.Handshake && r.Received == 0) return Invalid();

        // A timeout before the first handshake cannot establish failure of HTTPS.
        var code = (r.Handshake, r.Code, r.Status) switch
        {
            (false, "tcp_timeout", 0) => "handshake_timeout",
            (true, "tcp_timeout" or "tls_timeout", 0) => "https_timeout",
            (true, "tcp_failed", 0) => "tcp_failed",
            (true, "tls_failed", 0) => "tls_failed",
            (true, "http_status", >= 100 and < 200 or >= 300 and <= 599) => "http_status",
            (true, "invalid_body", >= 200 and < 300) => "unexpected_https_body",
            (true, "unexpected_egress", 200) => "unexpected_egress",
            (true, "verified", 200) => "https_verified",
            (false, "tcp_failed", 0) or (true, "local_error" or "http_failed", 0) => "agent_inconclusive",
            _ => null
        };
        if (code is null) return Invalid();
        var stage = code is "unexpected_egress" or "https_verified" ? "https_verified" :
            r.Handshake ? "awg_handshake_confirmed" : "udp_attempt";
        var evidence = new Dictionary<string, string>
        {
            ["stage"] = stage, ["path"] = "physical", ["agent_version"] = "1-awg",
            ["interface_index"] = physicalIndex.ToString(CultureInfo.InvariantCulture)
        };
        var metrics = new Dictionary<string, double>
        {
            ["attempts"] = 1, ["tx_bytes"] = r.Sent, ["rx_bytes"] = r.Received
        };
        if (r.FirstWriteUs!=null || r.FirstSentUs!=null || r.ControlEndUs!=null || r.HandshakeUs!=null)
        {
            if (r.FirstWriteUs is not long a || r.FirstSentUs is not long b || r.ControlEndUs is not long c ||
                !AwgTiming.Bounds(a,b,c) ||
                r.HandshakeUs is long stamp && (!r.Handshake || stamp<b || stamp>c)) return Invalid();
            if (launched is { } start && exited is { } finish &&
                a>=AwgTiming.Us(start) && c<=AwgTiming.Us(finish))
            {
                metrics[AwgTiming.Begin]=a;
                metrics[AwgTiming.Sent]=b;
                metrics[AwgTiming.End]=c;
                if(r.HandshakeUs is long confirmed)metrics[AwgTiming.Handshake]=confirmed;
            }
        }
        if (code == "https_verified")
        {
            evidence["egress"] = "verified";
            metrics["https_ms"] = r.ElapsedMs;
            metrics["http_status"] = r.Status;
            return new(ProbeState.Healthy, code, metrics, evidence);
        }
        if (AgentProbe.SupportedFailure(Channel.Awg, stage, code, r.Sent, r.Received))
            return new(ProbeState.Failed, code, metrics, evidence) { LocalHttpStatus=code=="http_status"?r.Status:null };
        return new(ProbeState.Unavailable, "agent_inconclusive", metrics, evidence);
    }
}
