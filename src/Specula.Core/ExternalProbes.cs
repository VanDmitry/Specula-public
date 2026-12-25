using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Specula;

public sealed class SshProbe(SshTarget target) : IProbe
{
    public string Id => Channel.Server;

    public async Task<ProbeResult> MeasureAsync(Guid round, CancellationToken token)
    {
        if (target.Restricted || !File.Exists(target.KnownHosts)) return new(ProbeState.Unavailable, "ssh_known_hosts_missing");
        IPAddress? from = target.SourceAddress is { } source ? IPAddress.Parse(source) : null;
        if (target.InterfaceIndex is int index && !BoundNetwork.IsAvailable(index, from!))
            return new(ProbeState.Unavailable, "interface_mismatch");
        await using var relay = target.InterfaceIndex.HasValue
            ? new TcpRelay(IPAddress.Parse(target.Host), target.Port, target.InterfaceIndex, from, token) : null;
        var startInfo = ChildProcess.Info(Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe"),
            "-T", "-F", "NUL", "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes", "-o", "UpdateHostKeys=no",
            "-o", "GlobalKnownHostsFile=NUL", "-o", "UserKnownHostsFile=\"" + target.KnownHosts + "\"",
            "-o", "ClearAllForwardings=yes", "-o", $"ConnectTimeout={ObservationParameters.SshConnectSeconds}", "-o", $"ServerAliveInterval={ObservationParameters.SshAliveSeconds}",
            "-o", $"ServerAliveCountMax={ObservationParameters.SshAliveCount}", "-p", (relay?.Port ?? target.Port).ToString(CultureInfo.InvariantCulture),
            "-l", target.User);
        if (target.IdentityFile is { } identity)
        {
            startInfo.ArgumentList.Add("-o");
            startInfo.ArgumentList.Add("IdentitiesOnly=yes");
            startInfo.ArgumentList.Add("-i");
            startInfo.ArgumentList.Add(identity);
        }
        if (relay is not null || target.HostKeyAlias is not null)
        {
            startInfo.ArgumentList.Add("-o");
            string alias = target.HostKeyAlias ?? (target.Port == 22 ? target.Host : $"[{target.Host}]:{target.Port}");
            startInfo.ArgumentList.Add("HostKeyAlias=" + alias);
        }
        if (relay is null && from is not null)
        {
            startInfo.ArgumentList.Add("-b");
            startInfo.ArgumentList.Add(from.ToString());
        }
        startInfo.ArgumentList.Add("--");
        startInfo.ArgumentList.Add(relay is null ? target.Host : "127.0.0.1");
        startInfo.ArgumentList.Add("printf 'SPECULA-1\\n'; date -u +%s%3N; cut -d' ' -f1 /proc/uptime; "
            + "cut -d' ' -f1 /proc/loadavg; awk '/^MemAvailable:/ {print $2}' /proc/meminfo; "
            + "for f in nf_conntrack_count nf_conntrack_max; do cat /proc/sys/net/netfilter/$f 2>/dev/null || echo NA; done");
        var before = DateTimeOffset.UtcNow;
        long start = Stopwatch.GetTimestamp();
        var (code, stdout) = await ChildProcess.RunAsync(startInfo, 512, token);
        double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var evidence = new Dictionary<string, string> { ["path"] = relay is null ? "system" : "bound" };
        if (target.InterfaceIndex is int selected)
            evidence["interface_index"] = selected.ToString(CultureInfo.InvariantCulture);
        if (code != 0) return new(ProbeState.Unavailable, "ssh_unavailable", Evidence: evidence)
            {LocalFault=new("ssh_process",relay?.ConnectError)};
        if (relay is not null && relay.Connected) evidence["path"] = "physical";
        return ParseSample(stdout, before, elapsed, evidence);
    }

    internal static ProbeResult ParseSample(string stdout, DateTimeOffset before, double elapsed,
        Dictionary<string,string> evidence)
    {
        ProbeResult Invalid() => new(ProbeState.Unavailable, "ssh_invalid_sample", Evidence: evidence);
        if (stdout.Length is 0 or >512 || !double.IsFinite(elapsed) || elapsed<=0) return Invalid();
        var text=stdout.Replace("\r\n","\n");
        string[] lines = (text.EndsWith('\n') ? text[..^1] : text).Split('\n');
        if (lines.Length != 7 || lines[0] != "SPECULA-1" ||
            !long.TryParse(lines[1], NumberStyles.None, CultureInfo.InvariantCulture, out long serverMs)
            || serverMs is <= 0 or > 253402300799999) return Invalid();
        var metrics = new Dictionary<string, double>
        {
            ["ssh_ms"] = elapsed, ["server_unix_ms"] = serverMs,
            ["clock_offset_estimate_ms"] = serverMs - before.ToUnixTimeMilliseconds() - elapsed / 2,
            ["clock_uncertainty_ms"] = elapsed / 2 + 1
        };
        string[] names = ["uptime_seconds", "load_1m", "memory_available_kib", "conntrack_count", "conntrack_max"];
        for (int i = 0; i < names.Length; i++)
        {
            string item=lines[i+2];
            if (i>=3 && item=="NA") continue;
            if (!double.TryParse(item, i<2 ? NumberStyles.AllowDecimalPoint : NumberStyles.None,
                CultureInfo.InvariantCulture, out double value) || !double.IsFinite(value) || value<0 ||
                item.Any(c => !char.IsAsciiDigit(c) && c!='.')) return Invalid();
            metrics[names[i]] = value;
        }
        return new(ProbeState.Healthy, "ssh_sample", metrics, evidence);
    }
}

internal sealed class TcpRelay : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop;
    private readonly Task _loop;
    private const int ByteLimit = 1_048_576;
    private long _sent;
    private long _received;
    private int _attempts;
    private int _connected;
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public long Sent => Interlocked.Read(ref _sent);
    public long Received => Interlocked.Read(ref _received);
    public int Attempts => Volatile.Read(ref _attempts);
    public bool Connected => Volatile.Read(ref _connected) != 0;
    internal int? ConnectError {get; private set;}
    internal bool ConnectDenied { get; private set; }
    internal IPEndPoint? BoundEndpoint { get; private set; }
    // Read only after FinishAsync has joined the forwarding task.
    private long beginUs, endUs;
    private long? connectedUs;
    internal XrayPhase? Phase => Attempts == 1 && _loop.IsCompletedSuccessfully
        ? new(beginUs, connectedUs, endUs) : null;

    public TcpRelay(IPAddress address, int port, int? index, IPAddress? source, CancellationToken token)
    {
        _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        _listener.Start(1);
        _loop = ForwardAsync(address, port, index, source, _stop.Token);
    }

    private async Task ForwardAsync(IPAddress address, int port, int? index, IPAddress? source, CancellationToken token)
    {
        try
        {
            using var inbound = await _listener.AcceptTcpClientAsync(token);
            _listener.Stop(); // One fresh external connection per measurement.
            using var outboundSocket = await BoundNetwork.ConnectAsync(address, port, index, source, token,
                socket => {
                    try { BoundEndpoint = socket.LocalEndPoint as IPEndPoint; }
                    catch (SocketException) { }
                    beginUs = AwgTiming.Us(DateTimeOffset.UtcNow);
                    Volatile.Write(ref _attempts, 1);
                });
            connectedUs = AwgTiming.Us(DateTimeOffset.UtcNow);
            Volatile.Write(ref _connected, 1);
            await using var outbound = new NetworkStream(outboundSocket);
            await using var inside = inbound.GetStream();
            using var pair = CancellationTokenSource.CreateLinkedTokenSource(token);
            var up = PumpAsync(inside, outbound, true, pair.Token);
            var down = PumpAsync(outbound, inside, false, pair.Token);
            await Task.WhenAny(up, down);
            await pair.CancelAsync();
            await Task.WhenAll(up, down);
        }
        catch (SocketException ex) when (Attempts == 1 && !Connected && ex.NativeErrorCode == 10013)
        { ConnectDenied = true; ConnectError=ex.NativeErrorCode; }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException or ObjectDisposedException)
        {
            if(Attempts==1 && !Connected && !token.IsCancellationRequested)
                ConnectError=FaultTrace.Native(ex);
        }
        finally { endUs = AwgTiming.Us(DateTimeOffset.UtcNow); }
    }

    private async Task PumpAsync(Stream from, Stream to, bool sent, CancellationToken token)
    {
        byte[] buffer = new byte[8192];
        long total = 0;
        while (total < ByteLimit)
        {
            int count = await from.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, ByteLimit - total)), token);
            if (count == 0) return;
            await to.WriteAsync(buffer.AsMemory(0, count), token);
            total += count;
            if (sent) Interlocked.Exchange(ref _sent, total);
            else Interlocked.Exchange(ref _received, total);
        }
    }

    internal async Task FinishAsync()
    {
        await _stop.CancelAsync();
        await _loop;
    }

    public async ValueTask DisposeAsync()
    {
        await FinishAsync();
        _listener.Stop();
        _stop.Dispose();
    }
}

internal static class ChildProcess
{
    public static ProcessStartInfo Info(string path, params string[] args)
    {
        var info = new ProcessStartInfo(path)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = true
        };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        return info;
    }

    public static async Task<(int ExitCode, string Stdout)> RunAsync(ProcessStartInfo info, int max,
        CancellationToken token, string? input = null)
    {
        using var process = Process.Start(info) ?? throw new IOException("Не удалось запустить источник измерения.");
        using var kill = token.Register(() => Stop(process));
        // Never keep stderr. VPN programs can print sensitive configuration in errors.
        var error = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
        try
        {
            if (input is not null) await process.StandardInput.WriteLineAsync(input.AsMemory(), token);
            process.StandardInput.Close();
            string text = await SmallBody.ReadAsync(process.StandardOutput.BaseStream, max, token);
            await process.WaitForExitAsync(token);
            await error;
            return (process.ExitCode, text);
        }
        finally
        {
            Stop(process);
            try { await error; } catch (OperationCanceledException) { }
        }
    }

    public static void Stop(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }
}
