using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Renci.SshNet;
using Renci.SshNet.Common;
using Specula.Delivery;

namespace Specula;

// The metrics account has a server-enforced command. It never uses an agent,
// external SSH program, password, administrative key or configurable command.
[SupportedOSPlatform("windows")]
internal sealed class RestrictedMetrics(RuntimeState runtime, SshTarget target) : IProbe
{
    internal sealed record Binding(int Schema, Guid Node, DateTimeOffset ConsentUtc, string Host,
        byte[] Server, byte[] Client, byte[] PrivateKey);
    internal static string FileName(RuntimeState home,Guid? slot=null) =>
        home.PathFor(slot is { } id ? "metrics-v1-"+id.ToString("N") : "metrics-v1") + ".dpapi";
    static byte[] Entropy(Guid node,Guid? slot) => Encoding.ASCII.GetBytes("Specula/metrics-v1/"+
        node.ToString("N")+(slot is { } id ? "/"+id.ToString("N") : ""));

    public string Id => Channel.Server;
    public string Version => "2";

    internal static IReadOnlyList<IProbe> Probes(RuntimeState home, Settings settings)
    {
        var probes = RuntimePaths.CreateProbes(settings,false,
            slot=>new XraySession(home,slot,settings.Working!),home.PathFor("direct-denial")).ToArray();
        foreach(var probe in probes.OfType<HttpsProbe>())
            probe.EchoToken=EchoCredential.For(home,(probe.Id==Channel.Working?settings.Working:settings.Direct)?.ConnectAddress);
        if(File.Exists(PhysicalPermit.FileFor(home)) ||
            File.Exists(Path.Combine(AppContext.BaseDirectory,"Specula.Physical.exe")))
        {
            for(int i=0;i<probes.Length;i++)
                if(probes[i].Available && probes[i].Id is Channel.Internet or Channel.Xray)
                    probes[i]=new PhysicalProbe(probes[i].Id,home);
        }
        if (settings.Ssh is { Restricted:true } ssh)
        {
            int index=Array.FindIndex(probes,p => p.Id==Channel.Server);
            var metrics=new RestrictedMetrics(home,ssh);
            probes[index]=metrics;
            if (settings.AwgBinding is { } binding)
                probes[Array.FindIndex(probes,p => p.Id==Channel.Awg)]=
                    new AwgSession(home,binding,ssh.Host,metrics.Peer,settings.FreshIntervalSeconds);
        }
        return probes;
    }

    static bool Ed25519(byte[] blob) => blob.Length==51 &&
        blob.AsSpan(0,19).SequenceEqual("\0\0\0\u000bssh-ed25519\0\0\0 "u8);

    internal static bool Matches(byte[] expected, string algorithm, byte[] actual) =>
        algorithm=="ssh-ed25519" && Ed25519(expected) &&
        CryptographicOperations.FixedTimeEquals(expected,actual);

    static PrivateKeyFile CheckKey(Binding b)
    {
        if (b.Schema!=1 || b.Node==Guid.Empty || b.ConsentUtc.Offset!=TimeSpan.Zero ||
            b.ConsentUtc<=DateTimeOffset.UnixEpoch || !Ed25519(b.Server) || !Ed25519(b.Client) ||
            b.Client.AsSpan().SequenceEqual(b.Server) || b.PrivateKey.Length is <64 or >4096)
            throw new InvalidDataException();
        using var input=new MemoryStream(b.PrivateKey,false);
        var key=new PrivateKeyFile(input);
        if (key.HostKeyAlgorithms.Count==1 && key.HostKeyAlgorithms.Any(k=>Matches(b.Client,k.Name,k.Data)))
            return key;
        key.Dispose();
        throw new InvalidDataException();
    }

    // Only the local provisioner can produce a binding. No data from Policy
    // or the delivery token is sufficient to activate it on a different node.
    internal static byte[] Seal(Binding binding,Guid? slot=null)
    {
        if(slot==Guid.Empty) throw new InvalidDataException();
        using var key=CheckKey(binding);
        new Settings { Ssh=new(binding.Host,"specula-metrics",SshTarget.MetricsStore) }.Validate();
        var raw=JsonSerializer.SerializeToUtf8Bytes(binding,Wire.Options);
        try { return ProtectedData.Protect(raw,Entropy(binding.Node,slot),DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    internal static Binding Open(byte[] cipher, Guid node,Guid? slot=null)
    {
        if (cipher.Length is <1 or >16384) throw new InvalidDataException();
        var raw=ProtectedData.Unprotect(cipher,Entropy(node,slot),DataProtectionScope.CurrentUser);
        try { return Wire.Decode<Binding>(raw); }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    bool Allowed(Binding b) => target.Restricted && b.Host==target.Host &&
        runtime.Identity?.NodeId==b.Node && runtime.CanCollect(b.Node) &&
        runtime.Consent?.AcceptedAtUtc==b.ConsentUtc;

    internal readonly PeerCheck Peer=new();

    public async Task<ProbeResult> MeasureAsync(Guid round, CancellationToken token)
    {
        var sample=Peer.Begin(round);
        PeerCheck.Proof? proof=null;
        try { return await MeasureCoreAsync(round,token,p=>proof=p); }
        finally { sample.TrySetResult(proof); }
    }

    private async Task<ProbeResult> MeasureCoreAsync(Guid round,CancellationToken token,Action<PeerCheck.Proof> record)
    {
        var missing=new ProbeResult(ProbeState.Unavailable,"ssh_known_hosts_missing");
        try
        {
            token.ThrowIfCancellationRequested();
            var node=runtime.Identity?.NodeId ?? Guid.Empty;
            if (round==Guid.Empty || !target.Restricted || !runtime.CanCollect(node)) return missing;
            new Settings { Ssh=target }.Validate();
            string path=FileName(runtime,target.MetricsSlot);
            if (!File.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) ||
                File.GetAttributes(Path.GetDirectoryName(path)!).HasFlag(FileAttributes.ReparsePoint)) return missing;
            byte[] cipher;
            using (var file=File.OpenRead(path))
            {
                if (file.Length is <1 or >16384) return missing;
                cipher=new byte[file.Length];
                file.ReadExactly(cipher);
            }
            return await ReadSealedAsync(cipher,token,record);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or CryptographicException or
            UnauthorizedAccessException or JsonException or SshException or ArgumentException or FormatException)
        { return missing with {LocalFault=FaultTrace.Capture("preflight",ex)}; }
    }

    // The local provisioner also calls this before selecting a candidate binding.
    internal Task<ProbeResult> MeasureSealedAsync(byte[] cipher,CancellationToken token) =>
        ReadSealedAsync(cipher,token,_=>{});

    async Task<ProbeResult> ReadSealedAsync(byte[] cipher,CancellationToken token,Action<PeerCheck.Proof> record)
    {
        token.ThrowIfCancellationRequested();
        new Settings { Ssh=target }.Validate();
        var node=runtime.Identity?.NodeId ?? Guid.Empty;
        if (!target.Restricted || !runtime.CanCollect(node)) throw new UnauthorizedAccessException();
        var b=Open(cipher,node,target.MetricsSlot);
        try
        {
            if (!Allowed(b)) throw new UnauthorizedAccessException();
            using var key=CheckKey(b);
            return await ReadAsync(target,b.Server,key,()=>Allowed(b),record,token);
        }
        finally { CryptographicOperations.ZeroMemory(b.PrivateKey); }
    }

    internal static string? Reason(bool rejected,Exception? failure) => rejected ? "host_key" : failure switch
    {
        SshAuthenticationException => "authentication",
        SshOperationTimeoutException or TimeoutException or SocketException { SocketErrorCode:SocketError.TimedOut } => "timeout",
        SocketException { SocketErrorCode:SocketError.ConnectionRefused } => "refused",
        SocketException { SocketErrorCode:SocketError.HostUnreachable or SocketError.NetworkUnreachable } => "unreachable",
        _ => null
    };

    internal static ProbeResult Failure(bool rejected,Exception? error,FaultTrace trace)
    {
        var evidence=new Dictionary<string,string> { ["path"]="system" };
        var reason=Reason(rejected,error) ?? trace.Reason ?? error switch
        {
            SshConnectionException=>"transport",
            SshException=>"ssh_error",
            IOException=>"io",
            CryptographicException=>"crypto",
            InvalidOperationException=>"operation",
            _=>null
        };
        if(reason is "host_key" or "authentication" or "timeout" or "refused" or "unreachable" or "command_exit")
            evidence["ssh_reason"]=reason;
        return new(ProbeState.Unavailable,"ssh_unavailable",Evidence:evidence)
            {LocalFault=trace with {Reason=reason,SystemCode=FaultTrace.Native(error)}};
    }

    private static async Task<ProbeResult> ReadAsync(SshTarget target, byte[] server, PrivateKeyFile key,
        Func<bool> enabled, Action<PeerCheck.Proof> record,CancellationToken token)
    {
        var evidence=new Dictionary<string,string> { ["path"]="system" };
        bool rejected=false;
        string? phase=null;
        double? connected=null,executed=null,read=null;
        FaultTrace Detail(string? reason=null)=>new(phase??"preflight",Reason:reason,
            ConnectMs:connected,CommandMs:executed,OutputMs:read);
        ProbeResult Unavailable(string? reason=null)=>Failure(rejected,null,Detail(reason));
        try
        {
            using var client=new SshClient(target.Host,target.Port,target.User,key);
            var algorithms=client.ConnectionInfo.HostKeyAlgorithms;
            foreach (var algorithm in algorithms.Keys.Where(k=>k!="ssh-ed25519").ToArray())
                algorithms.Remove(algorithm);
            bool accepted=false;
            client.HostKeyReceived+=(_,e)=>
            {
                rejected |= !Matches(server,e.HostKeyName,e.HostKey);
                e.CanTrust=accepted=!rejected;
            };
            client.ConnectionInfo.Timeout=TimeSpan.FromSeconds(ObservationParameters.SshConnectSeconds);
            token.ThrowIfCancellationRequested();
            if (!enabled()) return Unavailable("not_allowed");
            var before=DateTimeOffset.UtcNow;
            long start=Stopwatch.GetTimestamp();
            phase="ssh_connect";
            await client.ConnectAsync(token);
            connected=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (!accepted || !enabled()) return Unavailable(accepted?"not_allowed":null);
            using var command=client.CreateCommand("specula-metrics");
            command.CommandTimeout=TimeSpan.FromSeconds(5);
            phase="ssh_command";
            long begin=Stopwatch.GetTimestamp();
            await command.ExecuteAsync(token);
            executed=Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
            if (!enabled() || rejected) return Unavailable(rejected?"host_key":"not_allowed");
            if (command.ExitStatus!=0) return Unavailable(command.ExitStatus.HasValue ? "command_exit" : null);
            var buffer=new byte[513];
            phase="ssh_output";
            begin=Stopwatch.GetTimestamp();
            int count=await command.OutputStream.ReadAtLeastAsync(buffer,buffer.Length,false,token);
            read=Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
            if (count>512 || command.ExtendedOutputStream.ReadByte()!=-1)
                return new(ProbeState.Unavailable,"ssh_invalid_sample",Evidence:evidence) {LocalFault=Detail("invalid_sample")};
            var sample=PeerCheck.Parse(Encoding.ASCII.GetString(buffer,0,count),before,
                Stopwatch.GetElapsedTime(start).TotalMilliseconds,evidence,record);
            return sample.State==ProbeState.Healthy?sample:sample with {LocalFault=Detail("invalid_sample")};
        }
        catch (OperationCanceledException) when (phase!=null && token.IsCancellationRequested)
        { throw new ProbeCancellation(phase,token){Detail=Detail("timeout")}; }
        catch (Exception ex) when (ex is SshException or SocketException or IOException or TimeoutException
            or InvalidOperationException or CryptographicException or ObjectDisposedException)
        {
            if (phase!=null && token.IsCancellationRequested)
                throw new ProbeCancellation(phase,token){Detail=Detail("timeout") with {SystemCode=FaultTrace.Native(ex)}};
            token.ThrowIfCancellationRequested();
            return Failure(rejected,ex,Detail());
        }
    }
}
