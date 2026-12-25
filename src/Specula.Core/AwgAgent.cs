using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace Specula;

internal sealed record AwgAgentSettings(string ProtectedProfile, string Distribution, string AwgTool,
    string AwgEngine, string PeerAddress, Uri EchoUrl, string EchoAddress, SshTarget PeerGuard,
    string CoreVersion, int TimeoutSeconds = 25, string? EchoCaPath = null);

internal static partial class AwgAgent
{
    private const int ByteLimit = 1_048_576;

    public static async Task<AgentReply> RunAsync(AgentRequest request, AwgAgentSettings config, byte[] profile,
        CancellationToken token, Func<Uri,byte[],string>? echoToken = null, byte[]? leafDer = null)
    {
        AgentReply Skip(string code) => new(1, request.Nonce, request.Channel, "1-awg", "skipped", code, null, null,
            null, null, false, false, true, null, null, 0, 0, 0);
        if (request.Schema != 1 || request.Channel != Channel.Awg || request.Nonce == Guid.Empty
            || config.PeerGuard is null || !ValidGuardHost(config.PeerGuard.Host, true)
            || !V4(request.SourceAddress, out var from) || !V4(request.Destination, out var destination)
            || !V4(config.EchoAddress, out var echoAddress) || !V4(config.PeerAddress, out var peerAddress)
            || request.DestinationPort is < 1 or > 65_535 || config.TimeoutSeconds is < 12 or > 40
            || config.EchoUrl is not { IsAbsoluteUri: true, Scheme: "https", HostNameType: UriHostNameType.Dns }
            || config.EchoUrl.UserInfo.Length != 0 || config.EchoUrl.Query.Length != 0
            || config.EchoUrl.Fragment.Length != 0 || config.CoreVersion.Length is < 1 or > 40
            || config.CoreVersion.Any(char.IsControl) || !DistributionName().IsMatch(config.Distribution)
            || !LinuxTool().IsMatch(config.AwgTool) || !LinuxTool().IsMatch(config.AwgEngine)
            || config.EchoCaPath is { } ca && !LinuxTool().IsMatch(ca))
            return Skip("agent_configuration");
        string? bearer=null, pin=null;
        if(echoToken!=null)
        {
            if(config.EchoCaPath==null || leafDer==null || config.EchoUrl is not { Port:8443,AbsolutePath:"/echo" })
                return Skip("agent_configuration");
            using var cert=System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificate(leafDer);
            pin=Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(cert.PublicKey.ExportSubjectPublicKeyInfo()));
            bearer=echoToken(config.EchoUrl,leafDer);
        }
        if (!BoundNetwork.IsAvailable(request.InterfaceIndex, from!)) return Skip("interface_mismatch");
        string? tunnelConfig = ParseConfig(profile,config.EchoAddress);
        if (tunnelConfig is null) return Skip("agent_configuration");

        AgentReply Unknown() => Skip(AwgSafety.Unknown) with { Status = "unavailable" };
        if (AwgSafety.Blocked) return Unknown();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(config.TimeoutSeconds));
        var ct = timeout.Token;
        using var peerLock = TryLockPeer(peerAddress!);
        if (peerLock is null) return Skip("agent_busy");
        int? idle = await ReadIdleSecondsAsync(config.PeerGuard, peerAddress!, ct);
        if (idle is null) return Skip("peer_state_unverified");
        if (idle.Value < 300) return Skip("peer_busy");

        using var safety = AwgSafety.Begin(AwgSafety.Root, request.Nonce, config.Distribution);
        if (safety is null) return Unknown();
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)31, IPAddress.HostToNetworkOrder(request.InterfaceIndex));
        socket.Bind(new IPEndPoint(from!, 0));
        socket.Connect(new IPEndPoint(destination!, request.DestinationPort));
        using var bridge = Process.Start(AwgSafety.Command(config.Distribution))
            ?? throw new IOException("WSL lifecycle unavailable.");
        using var hard = new CancellationTokenSource(TimeSpan.FromSeconds(config.TimeoutSeconds + 5));
        using var stop = hard.Token.Register(() => ChildProcess.Stop(bridge));
        var input = bridge.StandardInput.BaseStream;
        using var cancel = ct.Register(() => input.Dispose());
        var report = SmallBody.ReadAsync(bridge.StandardError.BaseStream, 4096, hard.Token);
        long sent = 0, received = 0;
        Task? sending = null, receiving = null;
        string output;
        try
        {
            var url = new UriBuilder(config.EchoUrl) { Query = $"specula={request.Nonce:N}" }.Uri;
            await AwgSafety.StartAsync(input, new
            {
                run = request.Nonce.ToString("N"), distro = config.Distribution, lab = "",
                timeout = config.TimeoutSeconds, profile = tunnelConfig, peer = peerAddress!.ToString(),
                strictResult = true, bearer, pin,
                engine = config.AwgEngine, tool = config.AwgTool, echo = echoAddress!.ToString(),
                resolve = $"{url.Host}:{url.Port}:{echoAddress}", url = url.AbsoluteUri, ca = config.EchoCaPath
            }, ct);
            sending = SendFramesAsync(bridge.StandardOutput.BaseStream, socket, n => sent += n, ct);
            receiving = ReceiveFramesAsync(socket, input, n => received += n, ct);
            var exit = bridge.WaitForExitAsync(hard.Token);
            await Task.WhenAny(exit, sending, receiving);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { }
        finally
        {
            await timeout.CancelAsync();
            if (sending is not null) await ObserveAsync(sending);
            if (receiving is not null) await ObserveAsync(receiving);
        }
        try
        {
            await bridge.WaitForExitAsync(hard.Token);
            var receipt = await report;
            // Do not reopen admission before both Windows resources have closed.
            socket.Dispose();
            peerLock.Dispose();
            if (!safety.Complete(receipt, bridge.ExitCode, out output)) return Unknown();
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidDataException)
        {
            ChildProcess.Stop(bridge);
            return Unknown();
        }
        token.ThrowIfCancellationRequested();
        if (sent == 0) return Skip("agent_preflight");
        return InterpretOutput(request, config.CoreVersion, output, sent, received);
    }

    // Only called after verified cleanup and a nonzero send. No raw curl output leaves the agent.
    internal static AgentReply InterpretOutput(AgentRequest request, string coreVersion, string output,
        long sent, long received)
    {
        var from = IPAddress.Parse(request.SourceAddress);
        var destination = IPAddress.Parse(request.Destination);
        string[] lines = output.Replace("\r", "").Split('\n', StringSplitOptions.TrimEntries);
        bool handshake = lines.Length > 2 && lines[0] == "SPECULA-AWG-1" && lines[1] == "handshake=1";
        var timing = lines.Length > 3 ? lines[3].Split('/') : [];
        int? status = timing.Length == 2 && int.TryParse(timing[1],CultureInfo.InvariantCulture,out var http) ? http : null;
        string? body = lines.Length > 4 && lines[2] == "http=0" && status is >= 200 and < 300 && V4(lines[4], out _)
            && lines.Skip(5).All(string.IsNullOrEmpty) ? lines[4] : null;
        double? httpsMs = timing.Length == 2 && double.TryParse(timing[0], CultureInfo.InvariantCulture, out double seconds)
            && seconds is > 0 and <= 45 ? seconds * 1000 : null;
        string reason = lines.Length != 5 || lines[0] != "SPECULA-AWG-1" ? "agent_probe_failed" :
            (lines[1],lines[2]) switch
            {
                ("handshake=0","http=28") when httpsMs.HasValue => "handshake_timeout",
                ("handshake=1","http=60" or "http=35") => "tls_failed",
                ("handshake=1","http=22") when status is >= 400 and <= 599 => "http_status",
                ("handshake=1","http=0") when status is >= 200 and < 300 => "unexpected_https_body",
                ("handshake=1","http=28") => "https_timeout",
                ("handshake=1","http=7") => "tcp_failed",
                _ => "agent_probe_failed"
            };
        bool ok = lines.Length == 5 && handshake && body is not null && httpsMs.HasValue;
        return new(1, request.Nonce, request.Channel, $"1-awg/{coreVersion}", ok ? "ok" : "failed",
            ok ? null : reason, from!.ToString(), request.InterfaceIndex, destination!.ToString(), request.DestinationPort,
            true, true, true, ok ? body : null, httpsMs, sent, received, 1,
            ok ? "https_verified" : handshake ? "awg_handshake_confirmed" : "udp_attempt", status);
    }

    private static FileStream? TryLockPeer(IPAddress peer)
    {
        string path = Path.Combine(Path.GetTempPath(), $"specula-awg-{peer}.lock");
        try { return File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
    }

    internal static bool ValidGuardHost(string? host, bool numericOnly) =>
        !string.IsNullOrEmpty(host) && !host.StartsWith('-') && Uri.CheckHostName(host) != UriHostNameType.Unknown
        && (!numericOnly || (!host.Contains('%') && IPAddress.TryParse(host, out var address)
            && host.Equals(address.ToString(), StringComparison.OrdinalIgnoreCase)));

    private static async Task<int?> ReadIdleSecondsAsync(SshTarget guard, IPAddress peer, CancellationToken token)
    {
        if (!File.Exists(guard.KnownHosts) || !Path.IsPathFullyQualified(guard.KnownHosts)
            || guard.Host.StartsWith('-') || Uri.CheckHostName(guard.Host) == UriHostNameType.Unknown
            || guard.HostKeyAlias is { } alias && Uri.CheckHostName(alias) == UriHostNameType.Unknown
            || guard.Port is < 1 or > 65_535 || string.IsNullOrEmpty(guard.User)
            || guard.User.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))
            return null;
        var info = ChildProcess.Info(Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe"),
            "-T", "-F", "NUL", "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes", "-o", "UpdateHostKeys=no",
            "-o", "GlobalKnownHostsFile=NUL", "-o", "UserKnownHostsFile=\"" + guard.KnownHosts + "\"",
            "-o", "ClearAllForwardings=yes", "-o", "ConnectTimeout=5", "-p", guard.Port.ToString(CultureInfo.InvariantCulture),
            "-l", guard.User);
        if (guard.IdentityFile is { } key)
        {
            if (!Path.IsPathFullyQualified(key)) return null;
            info.ArgumentList.Add("-o");
            info.ArgumentList.Add("IdentitiesOnly=yes");
            info.ArgumentList.Add("-i");
            info.ArgumentList.Add(key);
        }
        if (guard.HostKeyAlias is { } expectedHost)
        {
            info.ArgumentList.Add("-o");
            info.ArgumentList.Add("HostKeyAlias=" + expectedHost);
        }
        info.ArgumentList.Add("--");
        info.ArgumentList.Add(guard.Host);
        info.ArgumentList.Add("specula-awg-status " + peer);
        var (exit, result) = await ChildProcess.RunAsync(info, 144, token);
        string[] parts = result.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return exit == 0 && parts.Length == 3 && parts[0] == "SPECULA-AWG-1" && parts[1] == peer.ToString()
            && int.TryParse(parts[2], CultureInfo.InvariantCulture, out int idle) && idle >= 0 ? idle : null;
    }

    internal static string? ParseConfig(byte[] profile, string echoAddress)
    {
        if (profile.Length is 0 or > 16_384 || !V4(echoAddress,out var ip) || ip!.ToString()!=echoAddress) return null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var allowed = new StringBuilder();
        bool peer = false, started = false;
        foreach (var raw in Encoding.UTF8.GetString(profile).Split('\n',StringSplitOptions.TrimEntries))
        {
            if (raw.Length == 0 || raw.StartsWith('#')) continue;
            if (raw == "[Interface]" && !started) started=true;
            else if (raw == "[Peer]" && started && !peer) peer=true;
            else
            {
                int equals=raw.IndexOf('=');
                if (!started || equals < 1 || raw.Any(char.IsControl)) return null;
                string key=raw[..equals].Trim(), value=raw[(equals+1)..].Trim();
                if (!seen.Add(key)) return null;
                if (peer && key=="AllowedIPs")
                {
                    if (value!=echoAddress+"/32") return null;
                }
                else if (peer ? key is "PublicKey" or "PresharedKey" : key=="PrivateKey")
                {
                    Span<byte> bytes=new byte[32];
                    if (!Convert.TryFromBase64String(value,bytes,out int n) || n!=32 || value.Length!=44 ||
                        bytes.IndexOfAnyExcept((byte)0)<0) return null;
                }
                else if (peer || key is not ("Jc" or "Jmin" or "Jmax" or "S1" or "S2" or "S3" or "S4" or
                    "H1" or "H2" or "H3" or "H4") || !NumberRange().IsMatch(value)) return null;
            }
            allowed.Append(raw).Append('\n');
        }
        return peer && seen.IsSupersetOf(["PrivateKey","PublicKey","PresharedKey","AllowedIPs"]) ? allowed.ToString() : null;
    }

    private static async Task SendFramesAsync(Stream pipe, Socket udp, Action<int> count, CancellationToken token)
    {
        byte[] header = new byte[2];
        byte[] packet = new byte[65_507];
        int total = 0;
        while (true)
        {
            await pipe.ReadExactlyAsync(header, token);
            int length = BinaryPrimitives.ReadUInt16BigEndian(header);
            if (length is 0 or > 65_507 || total + length > ByteLimit) return;
            await pipe.ReadExactlyAsync(packet.AsMemory(0, length), token);
            int sent = await udp.SendAsync(packet.AsMemory(0, length), SocketFlags.None, token);
            total += sent;
            count(sent);
        }
    }

    private static async Task ReceiveFramesAsync(Socket udp, Stream pipe, Action<int> count, CancellationToken token)
    {
        byte[] frame = new byte[65_509];
        int total = 0;
        while (true)
        {
            int size = await udp.ReceiveAsync(frame.AsMemory(2), SocketFlags.None, token);
            if (size == 0 || total + size > ByteLimit) return;
            total += size;
            count(size);
            BinaryPrimitives.WriteUInt16BigEndian(frame, (ushort)size);
            await pipe.WriteAsync(frame.AsMemory(0, size + 2), token);
            await pipe.FlushAsync(token);
        }
    }

    private static async Task ObserveAsync(Task task)
    {
        try { await task; }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or IOException or ObjectDisposedException) { }
    }

    private static bool V4(string value, out IPAddress? address) =>
        IPAddress.TryParse(value, out address) && address.AddressFamily == AddressFamily.InterNetwork;

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.-]{0,40}$")]
    private static partial Regex DistributionName();
    [GeneratedRegex(@"^/[A-Za-z0-9_./-]{1,140}$")]
    private static partial Regex LinuxTool();
    [GeneratedRegex(@"^[0-9]{1,10}(-[0-9]{1,10})?\z")]
    private static partial Regex NumberRange();
}
