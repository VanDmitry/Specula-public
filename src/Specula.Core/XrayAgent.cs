using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Specula;

internal sealed record XrayAgentSettings(string Binary, string ProtectedProfile, Uri EchoUrl, string CoreVersion,
    int TimeoutSeconds = 12, string? TrustRootPem = null);

internal static class XrayAgent
{
    public static async Task<AgentReply> RunAsync(AgentRequest request, XrayAgentSettings settings, byte[] profile,
        CancellationToken token, Func<Uri,byte[],string>? echoToken = null, Guid? round = null)
    {
        AgentReply Skip(string code) => new(1, request.Nonce, request.Channel, "1-xray", "skipped", code, null, null,
            null, null, false, false, true, null, null, 0, 0, 0);
        if (request.Schema != 1 || request.Channel != Channel.Xray || request.Nonce == Guid.Empty
            || !IPAddress.TryParse(request.SourceAddress, out var from)
            || !IPAddress.TryParse(request.Destination, out var destination) || destination.AddressFamily != from.AddressFamily
            || request.DestinationPort is < 1 or > 65_535 || !Path.IsPathFullyQualified(settings.Binary)
            || !File.Exists(settings.Binary) || settings.EchoUrl is not { IsAbsoluteUri: true, Scheme: "https" }
            || settings.EchoUrl.UserInfo.Length != 0 || settings.EchoUrl.Query.Length != 0
            || settings.EchoUrl.Fragment.Length != 0 || settings.TimeoutSeconds is < 4 or > 45
            || settings.TrustRootPem is { } root && !Path.IsPathFullyQualified(root)
            || string.IsNullOrWhiteSpace(settings.CoreVersion) || settings.CoreVersion.Length > 40
            || settings.CoreVersion.Any(char.IsControl))
            return Skip("agent_configuration");
        if (!BoundNetwork.IsAvailable(request.InterfaceIndex, from)) return Skip("interface_mismatch");
        if (JsonNode.Parse(profile)?["outbounds"] is not JsonArray { Count: 1 } outbounds
            || outbounds[0] is not JsonObject outbound || (string?)outbound["protocol"] != "vless"
            || outbound["streamSettings"] is not JsonObject stream || (string?)stream["security"] != "reality"
            || (string?)stream["network"] is not ("tcp" or "raw")
            || outbound["settings"]?["vnext"] is not JsonArray { Count: 1 } destinations
            || destinations[0] is not JsonObject endpoint || (int?)endpoint["port"] != request.DestinationPort)
            return Skip("agent_configuration");

        // Serialize one-shot Xray runs even when two collectors use different journals.
        using var lease = TryReserve();
        if (lease is null) return Skip("agent_busy");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
        var ct = timeout.Token;
        await using var relay = new TcpRelay(destination, request.DestinationPort, request.InterfaceIndex, from, ct);
        endpoint["address"] = "127.0.0.1";
        endpoint["port"] = relay.Port;
        stream.Remove("sockopt");
        // The core only dials our local relay. Only the relay owns the WAN socket.
        outbound["sendThrough"] = IPAddress.Loopback.ToString();
        outbound.Remove("proxySettings");
        outbound["mux"] = new JsonObject { ["enabled"] = false };
        int socksPort = AvailablePort();
        string user = Convert.ToHexString(RandomNumberGenerator.GetBytes(18));
        string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var config = new JsonObject
        {
            ["log"] = new JsonObject { ["loglevel"] = "none", ["access"] = "none", ["error"] = "none" },
            ["outbounds"] = new JsonArray(outbound.DeepClone()),
            ["inbounds"] = new JsonArray(new JsonObject
            {
                ["listen"] = "127.0.0.1", ["port"] = socksPort, ["protocol"] = "socks",
                ["settings"] = new JsonObject { ["auth"] = "password", ["udp"] = false,
                    ["accounts"] = new JsonArray(new JsonObject { ["user"] = user, ["pass"] = password }) }
            })
        };
        using var process = Process.Start(ChildProcess.Info(settings.Binary, "run", "-config", "stdin:"))
            ?? throw new IOException("Xray failed to start.");
        using var cancel = ct.Register(() => ChildProcess.Stop(process));
        var drain = Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, ct),
            process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct));
        ProbeResult? result = null;
        try
        {
            await process.StandardInput.WriteLineAsync(config.ToJsonString().AsMemory(), ct);
            process.StandardInput.Close();
            await WaitForListenerAsync(socksPort, process, ct);
            var https = new HttpsProbe(Channel.Xray,
                new(settings.EchoUrl, request.ExpectedAddress, SocksAddress: $"socks5://127.0.0.1:{socksPort}",
                    TrustRootPem: settings.TrustRootPem),
                new(user, password)) { EchoToken = echoToken };
            result = await https.MeasureAsync(round ?? request.Nonce, ct);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        catch (IOException) when (!token.IsCancellationRequested) { }
        finally
        {
            ChildProcess.Stop(process);
            try { await drain; } catch (OperationCanceledException) { }
        }
        await relay.FinishAsync();
        token.ThrowIfCancellationRequested();
        if (relay.Attempts == 0) return Skip("agent_preflight");
        if (relay.ConnectDenied)
            return new(1, request.Nonce, request.Channel, "1-xray", "unavailable", "connect_denied_10013",
                from.ToString(), request.InterfaceIndex, destination.ToString(), request.DestinationPort,
                true, true, true, null, null, 0, 0, 1, "tcp_attempt")
                { Phase = relay.Phase, DeniedEndpoint = relay.BoundEndpoint, LocalFault=new("tcp_attempt",10013) };
        bool ok = result?.State == ProbeState.Healthy;
        string reason = !relay.Connected ? "tcp_failed" : result?.Code switch
        {
            "tls_failed" => "tls_failed",
            "http_status" => "http_status",
            "unexpected_https_body" => "unexpected_https_body",
            "unexpected_egress" => "unexpected_egress",
            _ => "proxy_no_data"
        };
        return new(1, request.Nonce, request.Channel, $"1-xray/{settings.CoreVersion}", ok ? "ok" : "failed",
            ok ? null : reason, from.ToString(), request.InterfaceIndex, destination.ToString(), request.DestinationPort,
            true, true, true, ok ? request.ExpectedAddress : null,
            ok && result?.Metrics?.TryGetValue("https_ms", out var ms) == true ? ms : null,
            relay.Sent, relay.Received, relay.Attempts, ok ? "https_verified" : relay.Connected ? "outer_tcp_connected" : "tcp_attempt",
            result?.Metrics?.TryGetValue("http_status",out var status) == true ? (int)status : null)
            { Phase = relay.Phase, LocalFault=ok?null:
                !relay.Connected ? new("tcp_attempt",relay.ConnectError):
                result?.LocalFault is {} detail && detail.Stage is "tls" or "http" ? detail:null };
    }

    private static FileStream? TryReserve()
    {
        string path = Path.Combine(Path.GetTempPath(), "specula-xray-probe.lock");
        try { return File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) { return null; }
    }

    private static int AvailablePort()
    {
        var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        try { return ((IPEndPoint)server.LocalEndpoint).Port; }
        finally { server.Stop(); }
    }

    private static async Task WaitForListenerAsync(int port, Process process, CancellationToken token)
    {
        while (!process.HasExited)
        {
            try { using var socket = await ConnectLocalAsync(port, token); return; }
            catch (SocketException) { await Task.Delay(100, token); }
        }
        throw new IOException("Xray SOCKS listener is unavailable.");
    }

    internal static async Task<Socket> ConnectLocalAsync(int port, CancellationToken token)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port), token);
            return socket;
        }
        catch { socket.Dispose(); throw; }
    }
}
