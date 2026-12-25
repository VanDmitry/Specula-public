using System.IO.Compression;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Specula.Delivery;

// Both endpoints validate the same bytes. This is the Field schema, not a simulator adapter.
public static partial class FieldArchive
{
    // Optional HTTP response header. Older readers reject new JSON properties.
    public const string CapabilityHeader="X-Specula-Field";
    public static string FreshCapability(Guid beat) => $"fresh-1.{beat:N}";
    public const string SshHeader="X-Specula-Ssh";
    public static string SshCapability(Guid beat) => $"reason-1.{beat:N}";
    public const string PhaseHeader="X-Specula-Timeout";
    public const string TimingHeader="X-Specula-Awg-Time";
    public const string HandshakeHeader="X-Specula-Awg-Handshake";
    public static string HandshakeCapability(Guid beat) => $"engine-1.{beat:N}";
    public static string TimingCapability(Guid beat) => $"write-1.{beat:N}";
    public static string PhaseCapability(Guid beat) => $"phase-1.{beat:N}";
    // One part fits in memory on a low-end observer. Split before, never inside, a JSON line.
    public const int MaxPlain = 4 * 1024 * 1024, MaxWire = MaxPlain + 65536;

    public static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static bool GuidText(string value) => Guid.TryParseExact(value,"D",out var id) && id != Guid.Empty;

    [GeneratedRegex(@"^if_[0-9]{1,5}_(gateway_count|dns_count|ipv[46]_count|[rt]x_(bytes|errors))\z")]
    private static partial Regex InterfaceMetric();
    [GeneratedRegex(@"^if_[0-9]{1,5}(_(address|counter)_status)?\z")]
    private static partial Regex InterfaceEvidence();

    private static bool Metric(string key) => AwgTiming.Key(key) || InterfaceMetric().IsMatch(key) || key is
        "interfaces_total" or "interfaces_up" or "dns_ipv4" or "dns_ipv6" or "dns_ms" or
        "socket_observation_ms" or "tcp_ms" or "negotiation_ms" or "http_status" or "https_ms" or
        "body_bytes" or "ssh_ms" or "server_unix_ms" or "clock_offset_estimate_ms" or "clock_uncertainty_ms" or
        "uptime_seconds" or "load_1m" or "memory_available_kib" or "conntrack_count" or "conntrack_max" or
        "gap_seconds" or "round_reserve_bytes" or "config_version" or "tx_bytes" or "rx_bytes" or "attempts";

    private static bool Evidence(string key, string value)
    {
        static bool Numeric(string s) => s.Length is > 0 and <= 10 && s.All(char.IsAsciiDigit);
        static bool Address(string s) => s.Length <= 64 && IPAddress.TryParse(s, out var address) && address.ToString() == s;
        if (InterfaceEvidence().IsMatch(key))
        {
            if (key.EndsWith("_status", StringComparison.Ordinal)) return value == "unavailable";
            var parts = value.Split('/');
            return (parts.Length == 1 || parts.Length == 2 && (parts[0] == "" || Numeric(parts[0]))) &&
                // Windows can return an interface type without a managed enum name (e.g. 53).
                // Accept precisely the canonical representation emitted by WindowsProbe.
                Enum.TryParse<NetworkInterfaceType>(parts[^1], out var type) && type.ToString() == parts[^1] &&
                (Enum.IsDefined(type) || (int)type is > 0 and <= ushort.MaxValue && Numeric(parts[^1]));
        }
        return key switch
        {
            "nodeId" or "collectionSessionId" => GuidText(value),
            "configVersion" or "interface_index" => Numeric(value),
            "channel" => Channel.IsFreshVpn(value),
            "timeout_phase" => value is "ssh_connect" or "ssh_command" or "ssh_output" or
                "awg_idle" or "awg_prepare" or "awg_start" or "awg_input" or "awg_reply" or "awg_exit",
            "agent_version" => value is "1-awg" or "1-xray",
            "stage" => value is "udp_attempt" or "awg_handshake_confirmed" or "tcp_attempt" or
                "outer_tcp_connected" or "https_verified",
            "path" => value is "system" or "working_proxy" or "bound" or "physical",
            "ssh_reason" => value is "host_key" or "authentication" or "timeout" or
                "refused" or "unreachable" or "command_exit",
            "egress" => value == "verified",
            "address_source" => value is "pinned" or "proxy" or "literal" or "resolver",
            "socket_interface" => value == "unknown" || Numeric(value),
            "remote_ip" or "target_ip" => Address(value),
            "port" => Numeric(value) && ushort.TryParse(value,out var port) && port > 0,
            "target" or "dns_target" => value.Length <= 253 && value.All(char.IsAscii) &&
                Uri.CheckHostName(value) != UriHostNameType.Unknown,
            "dns_answers" => value == "" || value.Split(',') is { Length: <= 64 } list && list.All(Address),
            "dns_status" => value is "answered" or "empty" or "blocked" or "resolver_error" or "cancelled",
            "dns_truncated" => value == "true",
            "exception_type" => value is "IOException" or "InvalidOperationException" or "UnauthorizedAccessException"
                or "Win32Exception" or "SocketException" or "InvalidDataException" or "FileNotFoundException"
                or "DirectoryNotFoundException",
            _ => false
        };
    }

    private static bool AllowedCode(Observation row) => row.Kind switch
    {
        ObservationKind.Measurement when row.Code=="ssh_pair_v1" => row.Source == Channel.Server,
        ObservationKind.Event when row is { Source: "scheduler", Code: "fresh_reserved",
            State: ProbeState.Healthy, DurationMs: null, Metrics: null } =>
            row.Round != Guid.Empty && row.Evidence?.ContainsKey("channel") == true,
        ObservationKind.Measurement when row.Code == "fresh_not_due" =>
            Channel.IsFreshVpn(row.Source) && row is { State: ProbeState.Skipped, DurationMs: null, Metrics: null },
        ObservationKind.Measurement when Channel.IsFreshVpn(row.Source) => FreshRecord(row),
        ObservationKind.Measurement when row.Source is Channel.Network or Channel.Server or Channel.Internet
            or Channel.Working or Channel.Awg or Channel.Xray => row.Code is
                "interfaces_up" or "interfaces_partial" or "no_up_interfaces" or "unconfigured" or
                "interface_mismatch" or "ssh_known_hosts_missing" or "ssh_sample" or "ssh_invalid_sample" or
                "ssh_unavailable" or "https_verified" or "unexpected_egress" or "unexpected_https_body" or
                "http_status" or "tcp_failed" or "tls_failed" or "http_failed" or "dns_failed" or "proxy_no_data"
                or "tcp_timeout" or "tls_timeout" or "http_timeout" or "tls_trust_unavailable" or
                "probe_timeout_unclassified" or "probe_error",
        ObservationKind.Event => (row.Source, row.Code) is ("journal","storage_low_stop" or "archive_deferred")
            or ("participant","interruption_noticed" or "recovery_noticed" or "marker")
            or ("scheduler","observation_gap") or ("config","applied" or "rejected")
            or ("centre","asked" or "continue" or "pause" or "stop" or "restored" or "resume"),
        _ => false
    };

    static bool FreshRecord(Observation row)
    {
        var e=row.Evidence!;
        if (row.Metrics?.Keys.Any(k=>!AwgTiming.Key(k) && k is not ("attempts" or "tx_bytes" or "rx_bytes" or "https_ms" or "http_status")) == true)
            return false;
        if (row.Metrics is null && e.Keys.Any(k=>k is "stage" or "agent_version" or "egress")) return false;
        // A linked collector can describe a pending centre upgrade using only
        // fields the original Field reader accepts. This is never an attempt.
        if (row.State == ProbeState.Skipped && row.Code=="unconfigured")
            return row is { Source:Channel.Awg or Channel.Xray, Version:"2", DurationMs:null, Metrics:null } &&
                e.Keys.All(k=>k is "nodeId" or "collectionSessionId" or "configVersion");
        if (row.State == ProbeState.Skipped)
            return row.DurationMs == null && row.Metrics == null && row.Code is
                "peer_busy" or "peer_state_unverified" or "agent_configuration" or
                "interface_mismatch" or "agent_busy" or "agent_preflight";
        if (row.Code == AwgSafety.Unknown)
            return row.Source == Channel.Awg && row.State == ProbeState.Unavailable && row.Metrics == null;
        if (row.State == ProbeState.Unavailable && row.Code != "agent_inconclusive")
            return row.Metrics == null && row.Code is "unconfigured" or "probe_error" or
                "probe_timeout_unclassified" or "agent_path_unverified" or "agent_invalid_reply";
        if (row.Metrics is not { } m || e.GetValueOrDefault("path") != "physical" ||
            e.GetValueOrDefault("agent_version") != (row.Source == Channel.Awg ? "1-awg" : "1-xray") ||
            !int.TryParse(e.GetValueOrDefault("interface_index"),out int index) || index <= 0 ||
            m.GetValueOrDefault("attempts") != 1 || !m.TryGetValue("tx_bytes",out double tx) ||
            !m.TryGetValue("rx_bytes",out double rx) || tx is < 0 or > 1048576 || rx is < 0 or > 1048576 ||
            !double.IsInteger(tx) || !double.IsInteger(rx)) return false;
        var stage=e.GetValueOrDefault("stage");
        if (row.State == ProbeState.Healthy)
            return row.Code=="https_verified" && stage=="https_verified" && e.GetValueOrDefault("egress")=="verified" &&
                tx>0 && rx>0 && m.GetValueOrDefault("https_ms") is >0 and <=120000 &&
                m.GetValueOrDefault("http_status") is >=200 and <300 && double.IsInteger(m["http_status"]);
        if (e.ContainsKey("egress") || m.ContainsKey("https_ms") || m.ContainsKey("http_status")) return false;
        if (row.State == ProbeState.Unavailable) return row.Code=="agent_inconclusive";
        return row.State == ProbeState.Failed && AgentProbe.SupportedFailure(row.Source,stage,row.Code,(long)tx,(long)rx);
    }

    internal static Observation Validate(ReadOnlySpan<byte> line, Guid owner)
    {
        if (line.Length is 0 or > ObservationParameters.RecordBytes || owner == Guid.Empty)
            throw new InvalidDataException();
        var row = JsonSerializer.Deserialize<Observation>(line, Json.Options);
        if (row != null && (row.Pair != null || row.Code=="ssh_pair_v1")) PairedMeasurement.Validate(row);
        // Reject unrecognised/duplicate JSON properties, comments, and implicit changes to signed-off fields.
        if (row is not { Schema: 1, Profile.Network: "local", Profile.Server: "default",
                Profile.Configuration.Length: 64, Evidence: { } e, ExperimentId: null } ||
            row.Id == Guid.Empty || row.At.Offset != TimeSpan.Zero || row.At <= DateTimeOffset.UnixEpoch ||
            row.Kind == ObservationKind.Measurement && (row.Round == Guid.Empty || row.CompletedAt == null) ||
            row.CompletedAt is { } end && (end < row.At || end.Offset != TimeSpan.Zero) ||
            !row.Profile.Configuration.All(char.IsAsciiHexDigit) ||
            row.Version is not ("1" or "2") || !Version.TryParse(row.AppVersion, out _) ||
            !AwgTiming.Valid(row) || !AllowedCode(row) || e.ContainsKey("channel") != (row.Code == "fresh_reserved") ||
            e.TryGetValue("timeout_phase",out var phase) && (row is not { Kind:ObservationKind.Measurement,
                Version:"2",State:ProbeState.Unavailable,Code:"probe_timeout_unclassified",Metrics:null,
                Pair:null,DurationMs:>=0,Source:Channel.Awg or Channel.Server } ||
                phase==null || !phase.StartsWith(row.Source==Channel.Awg?"awg_":"ssh_",StringComparison.Ordinal) ||
                e.Keys.Any(k=>k is not ("timeout_phase" or "nodeId" or "collectionSessionId" or "configVersion") &&
                    (row.Source!=Channel.Server || k is not ("target" or "target_ip" or "port")))) ||
            e.ContainsKey("ssh_reason") && (row is not { Kind:ObservationKind.Measurement,Source:Channel.Server,
                Version:"2",State:ProbeState.Unavailable,Code:"ssh_unavailable",Metrics:null,Pair:null } ||
                e.GetValueOrDefault("path")!="system") ||
            !Channel.IsFreshVpn(row.Source) && (e.ContainsKey("agent_version") || e.ContainsKey("stage") ||
                row.Metrics?.Keys.Any(k => k is "attempts" or "tx_bytes" or "rx_bytes") == true) ||
            e.GetValueOrDefault("nodeId") != owner.ToString() ||
            !e.ContainsKey("collectionSessionId") || e.Any(p => p.Value is null || !Evidence(p.Key,p.Value)) ||
            row.Metrics?.Any(p => !Metric(p.Key) || !double.IsFinite(p.Value)) == true ||
            !line.SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(row, Json.Options)))
            throw new InvalidDataException("Запись вне согласованной схемы Field.");
        return row;
    }

    public static IReadOnlyList<Guid> Verify(byte[] data, Guid owner)
        => Verify(data,owner,null);

    internal static IReadOnlyList<Guid> Verify(byte[] data, Guid owner,List<SshSlot>? slots,
        ISet<SshRoundKey>? rounds=null)
    {
        List<SshSlot>? pending=slots==null?null:[];
        HashSet<SshRoundKey>? keys=rounds==null?null:[];
        if (data.Length is < 18 or > MaxWire) throw new InvalidDataException();
        using var gzip = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
        byte[] raw = new byte[MaxPlain + 1];
        int count = gzip.ReadAtLeast(raw, raw.Length, throwOnEndOfStream:false);
        if (count is 0 or > MaxPlain || raw[count-1] != '\n' ||
            System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(data.Length-4)) != count)
            throw new InvalidDataException();
        var ids = new HashSet<Guid>();
        var rest = raw.AsSpan(0,count);
        while (!rest.IsEmpty)
        {
            int length = rest.IndexOf((byte)'\n');
            if (length<=0) throw new InvalidDataException();
            var row=Validate(rest[..length],owner);
            if (!ids.Add(row.Id)) throw new InvalidDataException();
            if (keys!=null && row.Round!=Guid.Empty)
                keys.Add(new(owner,Guid.ParseExact(row.Evidence!["collectionSessionId"],"D"),row.Round));
            if (pending!=null && row.Pair is { } pair)
                pending.Add(new(new(owner,Guid.ParseExact(row.Evidence!["collectionSessionId"],"D"),row.Round),row.Id,pair));
            rest = rest[(length+1)..];
        }
        if (pending!=null) slots!.AddRange(pending);
        if (keys!=null) rounds!.UnionWith(keys);
        return ids.ToList();
    }

    public static string PartId(Guid node, string segment, int part)
        => Digest(Encoding.ASCII.GetBytes(FormattableString.Invariant($"field-1/{node:D}/{segment}/{part}")));
}
