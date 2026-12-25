using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Specula;

public sealed class HttpsProbe(string id, HttpsTarget target, NetworkCredential? proxyCredentials = null) : IProbe
{
    public string Id => id;
    internal Func<Uri,byte[],string>? EchoToken { get; set; }
    internal string? DenialFile { get; init; }

    // One local correlation point for Security 5157. Never add it to field evidence.
    internal static void RecordDenial(string? file, Guid round, DateTimeOffset at, IPEndPoint? local,
        IPAddress destination, int port, int? adapter, bool xray=false)
    {
        if (file is null || local is not { Port: > 0 } || port is <1 or >65535 ||
            (!xray && port != 8443) || adapter is not > 0) return;
        var tuple = FormattableString.Invariant($"{local.Address}|{destination}|{port}");
        var digest = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(tuple)));
        try
        {
            Checkpoint.Replace(file, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new {
                round, at, digest, adapter, destinationPort = port, sourcePort = local.Port, processNumber = Environment.ProcessId
            }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // Field v1 accepts only a closed vocabulary. Reserve this exact combination
    // for WSAEACCES at ConnectAsync after the physical bind succeeded.
    internal static ProbeResult? LocalDenial(SocketException error, bool connecting, Dictionary<string,string> evidence)
    {
        if (!connecting || error.NativeErrorCode != 10013 || evidence.GetValueOrDefault("path") != "bound" ||
            evidence.GetValueOrDefault("address_source") != "pinned" || !evidence.ContainsKey("interface_index"))
            return null;
        return new(ProbeState.Unavailable, "probe_error", Evidence: new(evidence) { ["exception_type"] = nameof(SocketException) });
    }

    // Local address ownership is supporting evidence, not a route or egress verdict.
    private static void ObserveLocalEndpoint(Socket socket, Dictionary<string, string> evidence, Dictionary<string, double> metrics)
    {
        long started = Stopwatch.GetTimestamp();
        evidence["socket_interface"] = "unknown";
        try
        {
            if (socket.RemoteEndPoint is IPEndPoint remote)
                evidence["remote_ip"] = (remote.Address.IsIPv4MappedToIPv6 ? remote.Address.MapToIPv4() : remote.Address).ToString();
            if (socket.LocalEndPoint is not IPEndPoint local) return;
            var address = local.Address.IsIPv4MappedToIPv6 ? local.Address.MapToIPv4() : local.Address;
            HashSet<int> indices = [];
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up) continue;
                try
                {
                    var properties = adapter.GetIPProperties();
                    if (!properties.UnicastAddresses.Any(entry => entry.Address.Equals(address))) continue;
                    int? index = address.AddressFamily == AddressFamily.InterNetwork
                        ? properties.GetIPv4Properties()?.Index : properties.GetIPv6Properties()?.Index;
                    if (index > 0) indices.Add(index.Value);
                }
                catch (NetworkInformationException) { continue; }
            }
            if (indices.Count == 1)
                evidence["socket_interface"] = indices.Single().ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is NetworkInformationException or SocketException or PlatformNotSupportedException)
        { /* Optional metadata must not change an HTTPS result. */ }
        finally { metrics["socket_observation_ms"] = Stopwatch.GetElapsedTime(started).TotalMilliseconds; }
    }

    public async Task<ProbeResult> MeasureAsync(Guid round, CancellationToken token)
    {
        var metrics = new Dictionary<string, double>();
        var evidence = new Dictionary<string, string>
        {
            ["path"] = target.InterfaceIndex.HasValue ? "bound" : target.SocksAddress is null ? "system" : "working_proxy"
        };
        evidence["address_source"] = target.ConnectAddress != null ? "pinned" :
            target.SocksAddress != null ? "proxy" : IPAddress.TryParse(target.Url.Host, out _) ? "literal" : "resolver";
        IPAddress? from = target.SourceAddress is { } source ? IPAddress.Parse(source) : null;
        if (target.InterfaceIndex is int index)
        {
            if (!BoundNetwork.IsAvailable(index, from!)) return new(ProbeState.Unavailable, "interface_mismatch", metrics, evidence);
            evidence["interface_index"] = index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        string stage = "tcp";
        ProbeResult? denied = null;
        long start = Stopwatch.GetTimestamp();
        try
        {
            using var trustRoot = target.TrustRootPem is { } path
                ? X509Certificate2.CreateFromPem(await File.ReadAllTextAsync(path, token)) : null;
            using var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                MaxResponseHeadersLength = 8,
                UseProxy = target.SocksAddress is not null,
                Proxy = target.SocksAddress is { } socks ? new WebProxy(socks) { Credentials = proxyCredentials } : null,
                ConnectCallback = async (context, ct) =>
                {
                    if (target.ConnectAddress is { } specified)
                    {
                        bool connecting = false;
                        IPEndPoint? local = null;
                        DateTimeOffset attempted = default;
                        Socket socket;
                        try
                        {
                            socket = await BoundNetwork.ConnectAsync(IPAddress.Parse(specified),
                                context.DnsEndPoint.Port, target.InterfaceIndex, from, ct, bound =>
                                {
                                    if (Id == Channel.Internet && DenialFile != null && from != null)
                                    {
                                        try { local = bound.LocalEndPoint as IPEndPoint; }
                                        catch (SocketException) { }
                                        attempted = DateTimeOffset.UtcNow;
                                    }
                                    connecting = true;
                                });
                        }
                        catch (SocketException error) when (Id == Channel.Internet && error.SocketErrorCode == SocketError.AccessDenied)
                        {
                            denied = LocalDenial(error, connecting, evidence);
                            if (denied != null)
                                RecordDenial(DenialFile, round, attempted, local, IPAddress.Parse(specified),
                                    context.DnsEndPoint.Port, target.InterfaceIndex);
                            denied ??= new(ProbeState.Unavailable, "probe_error", Evidence: new() { ["exception_type"] = nameof(SocketException) });
                            denied=denied with {LocalFault=FaultTrace.Capture(connecting?"tcp":"preflight",error)};
                            throw;
                        }
                        metrics["tcp_ms"] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                        stage = "tls";
                        ObserveLocalEndpoint(socket, evidence, metrics);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    if (Id == Channel.Xray && target.SocksAddress is { } proxy)
                    {
                        var endpoint = context.DnsEndPoint;
                        if (endpoint.Host != "127.0.0.1" || proxy != $"socks5://127.0.0.1:{endpoint.Port}")
                            throw new IOException("Unexpected Xray SOCKS endpoint.");
                        var local = await XrayAgent.ConnectLocalAsync(endpoint.Port, ct);
                        metrics["tcp_ms"] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                        stage = "tls";
                        return new NetworkStream(local, ownsSocket: true);
                    }
                    var unbound = new Socket(SocketType.Stream, ProtocolType.Tcp);
                    try
                    {
                        await unbound.ConnectAsync(context.DnsEndPoint, ct);
                        metrics["tcp_ms"] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                        stage = "tls";
                        if (target.SocksAddress is null) ObserveLocalEndpoint(unbound, evidence, metrics);
                        return new NetworkStream(unbound, ownsSocket: true);
                    }
                    catch { unbound.Dispose(); throw; }
                },
                PlaintextStreamFilter = (context, _) =>
                {
                    metrics["negotiation_ms"] = Math.Max(0, Stopwatch.GetElapsedTime(start).TotalMilliseconds
                        - metrics.GetValueOrDefault("tcp_ms") - metrics.GetValueOrDefault("socket_observation_ms"));
                    stage = "http";
                    return ValueTask.FromResult(context.PlaintextStream);
                }
            };
            if (trustRoot is not null)
            {
                var policy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust,
                    RevocationMode = X509RevocationMode.NoCheck };
                policy.CustomTrustStore.Add(trustRoot);
                handler.SslOptions.CertificateChainPolicy = policy;
            }
            using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            var url = new UriBuilder(target.Url) { Query = $"specula={round:N}" }.Uri;
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
            request.Headers.ConnectionClose = true;
            if (EchoToken is { } acquire)
            {
                if (trustRoot is null) return new(ProbeState.Unavailable, "tls_trust_unavailable", metrics, evidence);
                handler.SslOptions.RemoteCertificateValidationCallback = (_, peer, _, errors) =>
                    errors == SslPolicyErrors.None && peer != null && peer.GetRawCertData().AsSpan().SequenceEqual(trustRoot.RawData);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", acquire(target.Url,trustRoot.RawData));
            }
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            metrics["http_status"] = (int)response.StatusCode;
            if (response.StatusCode != HttpStatusCode.OK)
                return new(ProbeState.Failed, "http_status", metrics, evidence);
            string result = await SmallBody.ReadAsync(await response.Content.ReadAsStreamAsync(token), 128, token);
            metrics["https_ms"] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            metrics["body_bytes"] = result.Length;
            if (!IPAddress.TryParse(result.Trim(), out var observed))
                return new(ProbeState.Failed, "unexpected_https_body", metrics, evidence);
            if (!observed.Equals(IPAddress.Parse(target.ExpectedAddress)))
                return new(ProbeState.Failed, "unexpected_egress", metrics, evidence);
            evidence["egress"] = "verified";
            if (target.InterfaceIndex.HasValue) evidence["path"] = "physical";
            return new(ProbeState.Healthy, "https_verified", metrics, evidence);
        }
        catch (AuthenticationException) { return new(ProbeState.Failed, "tls_failed", metrics, evidence); }
        catch (CryptographicException) { return new(ProbeState.Unavailable, "tls_trust_unavailable", metrics, evidence); }
        catch (HttpRequestException ex)
        {
            if (denied != null) return denied;
            string failure = ex.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => "dns_failed",
                HttpRequestError.SecureConnectionError => "tls_failed",
                HttpRequestError.ProxyTunnelError => "proxy_no_data",
                _ => stage + "_failed"
            };
            return new(ProbeState.Failed, failure, metrics, evidence)
                {LocalFault=FaultTrace.Capture(failure switch {"dns_failed"=>"dns","tls_failed"=>"tls",_=>stage},ex)};
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new(ProbeState.Failed, stage + "_timeout", metrics, evidence);
        }
        catch (InvalidDataException) { return new(ProbeState.Failed, "unexpected_https_body", metrics, evidence); }
    }
}
