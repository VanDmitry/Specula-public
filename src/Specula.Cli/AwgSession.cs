using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Org.BouncyCastle.Crypto.Parameters;
using Specula.Delivery;

namespace Specula;

// The proof lives only for the current collector round and is never archived.
// SSH starts before the AWG slot. With one worker it has already completed.
internal sealed class PeerCheck
{
    internal sealed record Proof(string Digest,int IdleSeconds,long Stamp);
    private sealed record Pending(Guid Round,TaskCompletionSource<Proof?> Value);
    private volatile Pending? current;

    internal TaskCompletionSource<Proof?> Begin(Guid round)
    {
        Pending pending=new(round,new(TaskCreationOptions.RunContinuationsAsynchronously));
        current=pending;
        return pending.Value;
    }

    internal async Task<string?> Blocked(Guid round,string digest,int minimum,CancellationToken token)
    {
        var pending=current;
        if (round==Guid.Empty || pending?.Round!=round) return "peer_state_unverified";
        Proof? proof;
        try { proof=await pending.Value.Task.WaitAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { throw new ProbeCancellation("awg_idle",token); }
        return Validate(pending,proof,digest,minimum);
    }

    // Hashing the helper, checking the adapter and flushing the marker can stall.
    // Never wait for a new receipt at launch or reuse a previous round.
    internal string? CheckNow(Guid round,string digest,int minimum)
    {
        var pending=current;
        if (round==Guid.Empty || pending?.Round!=round || !pending.Value.Task.IsCompletedSuccessfully)
            return "peer_state_unverified";
        return Validate(pending,pending.Value.Task.Result,digest,minimum);
    }

    string? Validate(Pending pending,Proof? proof,string digest,int minimum)
    {
        if (proof==null || pending!=current || proof.Digest!=digest ||
            Stopwatch.GetElapsedTime(proof.Stamp).TotalSeconds is <0 or >15)
            return "peer_state_unverified";
        return proof.IdleSeconds<Math.Max(300,minimum) ? "peer_busy" : null;
    }

    internal static ProbeResult Parse(string sample,DateTimeOffset before,double elapsed,
        Dictionary<string,string> evidence,Action<Proof> record)
    {
        const string prefix="SPECULA-AWG-2 ";
        int split=sample.IndexOf("\n"+prefix,StringComparison.Ordinal);
        if (split<0) return SshProbe.ParseSample(sample,before,elapsed,evidence);
        var normal=SshProbe.ParseSample(sample[..(split+1)],before,elapsed,evidence);
        if (normal.State!=ProbeState.Healthy) return normal;
        var line=sample[(split+1+prefix.Length)..];
        if (line.EndsWith('\n')) line=line[..^1];
        var fields=line.Split(' ');
        if (fields is [var digest,var seconds] && digest.Length==64 && digest.All(char.IsAsciiHexDigit) &&
            seconds.Length is >0 and <=10 && seconds.All(char.IsAsciiDigit) &&
            int.TryParse(seconds,out int idle))
            record(new(digest.ToUpperInvariant(),idle,Stopwatch.GetTimestamp()));
        return normal;
    }
}

[SupportedOSPlatform("windows")]
internal sealed class AwgSession(RuntimeState home,Guid binding,string metricsHost,PeerCheck peer,int interval) : IProbe
{
    internal sealed record Permit(int Schema,Guid Node,Guid Binding,DateTimeOffset ConsentUtc,
        DateTimeOffset IssuedUtc,DateTimeOffset UntilUtc,string MetricsHost,Guid Adapter,
        string PhysicalSource,int PhysicalIndex,byte[] ClientPublic,byte[] Request)
    {
        public override string ToString() => "AWG permit";
    }

    public string Id => Channel.Awg;
    public string Version => "2";
    internal const string Executable="Specula.AwgControl.exe";
    internal const string Digest="9B8A9742DA58F7F7E1549F8CEC09F1095FAE11AFDE691039E0284994D37CFF57";
    private static ProbeResult Skip(string reason) => new(ProbeState.Skipped,reason);
    private static byte[] Entropy(Guid node,Guid slot) =>
        Encoding.ASCII.GetBytes($"Specula/A07/1/{node:N}/{slot:N}");

    internal static string FileName(RuntimeState home,Guid slot) =>
        home.PathFor("awg-"+slot.ToString("N"))+".dpapi";

    internal static byte[] Seal(Permit permit)
    {
        if (!Valid(permit)) throw new InvalidDataException();
        var raw=JsonSerializer.SerializeToUtf8Bytes(permit,Wire.Options);
        try { return ProtectedData.Protect(raw,Entropy(permit.Node,permit.Binding),DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    internal static bool Valid(Permit p)
    {
        if (p.Schema!=1 || p.Node==Guid.Empty || p.Binding==Guid.Empty || p.Adapter==Guid.Empty ||
            p.PhysicalIndex<=0 || p.ConsentUtc<=DateTimeOffset.UnixEpoch || p.IssuedUtc<p.ConsentUtc ||
            p.UntilUtc<=p.IssuedUtc || p.UntilUtc.Offset!=TimeSpan.Zero || p.IssuedUtc.Offset!=TimeSpan.Zero ||
            p.ClientPublic is not {Length:32} || p.Request is not {Length: >0 and <=16384} ||
            !IPAddress.TryParse(p.PhysicalSource,out var source) || source.AddressFamily!=AddressFamily.InterNetwork ||
            source.ToString()!=p.PhysicalSource || IPAddress.IsLoopback(source)) return false;
        using var doc=JsonDocument.Parse(p.Request,new(){MaxDepth=4});
        var r=doc.RootElement;
        string[] fields=["Source","Interface","Endpoint","Address","Allowed","Echo","Expected","Host",
            "Certificate","Private","Server","PSK","Options"];
        if (r.ValueKind!=JsonValueKind.Object || r.EnumerateObject().Count()!=fields.Length ||
            !fields.All(f=>r.TryGetProperty(f,out _)) ||
            r.GetProperty("Interface").GetInt32()!=p.PhysicalIndex ||
            r.GetProperty("Source").GetString()!=p.PhysicalSource ||
            r.GetProperty("Allowed").GetString()!=r.GetProperty("Echo").GetString()+"/32") return false;
        var key=r.GetProperty("Private").GetBytesFromBase64();
        try
        {
            return key.Length==32 && CryptographicOperations.FixedTimeEquals(p.ClientPublic,
                new X25519PrivateKeyParameters(key,0).GeneratePublicKey().GetEncoded());
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private bool Current(Permit p) => p.Node==home.Identity?.NodeId && p.Binding==binding &&
        p.MetricsHost==metricsHost && home.CanCollect(p.Node) && home.Consent?.AcceptedAtUtc==p.ConsentUtc &&
        p.IssuedUtc<=DateTimeOffset.UtcNow && p.UntilUtc>DateTimeOffset.UtcNow.AddSeconds(15);

    internal static bool Physical(Permit p) =>
        BoundNetwork.IsAvailable(p.PhysicalIndex,IPAddress.Parse(p.PhysicalSource)) &&
        NetworkInterface.GetAllNetworkInterfaces().Any(n=>Guid.TryParse(n.Id,out var id) && id==p.Adapter &&
            n.OperationalStatus==OperationalStatus.Up && n.Supports(NetworkInterfaceComponent.IPv4) &&
            n.GetIPProperties().GetIPv4Properties()?.Index==p.PhysicalIndex);

    internal static Permit Open(byte[] cipher,Guid node,Guid slot)
    {
        var plain=ProtectedData.Unprotect(cipher,Entropy(node,slot),DataProtectionScope.CurrentUser);
        try { return Wire.Decode<Permit>(plain); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    // Preflight opens a UDP socket for validation. It cannot change settings,
    // reserve a round or create observations. The caller owns both input buffers.
    internal sealed record Candidate(byte[] Metrics,byte[] Awg);

    internal static async Task<Candidate> PrepareAsync(RuntimeState home,RestrictedMetrics.Binding metrics,
        Permit permit,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (permit.Node!=metrics.Node || permit.ConsentUtc!=metrics.ConsentUtc ||
            permit.MetricsHost!=metrics.Host || !Valid(permit))
            throw new InvalidDataException();
        var session=new AwgSession(home,permit.Binding,metrics.Host,new PeerCheck(),300);
        if (!session.Current(permit) || !Physical(permit)) throw new InvalidDataException();
        var encrypted=RestrictedMetrics.Seal(metrics);
        var opened=RestrictedMetrics.Open(encrypted,permit.Node);
        try
        {
            if (opened.Node!=metrics.Node || opened.ConsentUtc!=metrics.ConsentUtc ||
                opened.Host!=metrics.Host || !opened.Client.AsSpan().SequenceEqual(metrics.Client) ||
                !opened.Server.AsSpan().SequenceEqual(metrics.Server) ||
                !CryptographicOperations.FixedTimeEquals(opened.PrivateKey,metrics.PrivateKey))
                throw new InvalidDataException();
        }
        finally { CryptographicOperations.ZeroMemory(opened.PrivateKey); }
        var sealedPermit=Seal(permit);
        var check=Open(sealedPermit,permit.Node,permit.Binding);
        try
        {
            if (!session.Current(check) || !Valid(check) ||
                !CryptographicOperations.FixedTimeEquals(permit.Request,check.Request) ||
                !Physical(check)) throw new InvalidDataException();
            var result=await session.Run(check,null,null,Guid.Empty,token);
            if (result.Code!="local_check_only" || !session.Current(check) || !Physical(check))
                throw new InvalidDataException();
            token.ThrowIfCancellationRequested();
            return new(encrypted,sealedPermit);
        }
        finally { CryptographicOperations.ZeroMemory(check.Request); }
    }

    public async Task<ProbeResult> MeasureAsync(Guid round,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var node=home.Identity?.NodeId ?? Guid.Empty;
            if (!home.CanCollect(node) || binding==Guid.Empty) return Skip("agent_configuration");
            var path=FileName(home,binding);
            if (!File.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) ||
                File.GetAttributes(Path.GetDirectoryName(path)!).HasFlag(FileAttributes.ReparsePoint))
                return Skip("agent_configuration");
            byte[] cipher;
            using (var file=File.OpenRead(path))
            {
                if (file.Length is <1 or >32768) return Skip("agent_configuration");
                cipher=new byte[file.Length];
                file.ReadExactly(cipher);
            }
            var p=Open(cipher,node,binding);
            try
            {
                if (!Current(p) || !Valid(p)) return Skip("agent_configuration");
                var digest=Convert.ToHexString(SHA256.HashData(p.ClientPublic));
                if (await peer.Blocked(round,digest,interval,token) is { } reason) return Skip(reason);
                if (!Physical(p)) return Skip("interface_mismatch");
                return await Run(p,path,cipher,round,token);
            }
            finally { CryptographicOperations.ZeroMemory(p.Request); }
        }
        catch (Exception ex) when (ex is IOException or CryptographicException or JsonException or
            InvalidOperationException or UnauthorizedAccessException or ArgumentException or FormatException or
            InvalidDataException or NetworkInformationException or System.ComponentModel.Win32Exception)
        { return Skip("agent_preflight") with {LocalFault=FaultTrace.Capture("probe",ex)}; }
    }

    private async Task<ProbeResult> Run(Permit p,string? file,byte[]? encrypted,Guid round,CancellationToken token)
    {
        bool checkOnly=file==null;
        if (checkOnly!=(encrypted==null) || checkOnly!=(round==Guid.Empty)) return Skip("agent_configuration");
        var path=Path.Combine(AppContext.BaseDirectory,Executable);
        if (!File.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            return Skip("agent_configuration");
        // Deny replacement or writes between verification and process creation.
        using var image=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if (image.Length is <1 or >67108864 || Convert.ToHexString(SHA256.HashData(image))!=Digest)
            return Skip("agent_configuration");
        var marker=home.PathFor("awg-unresolved");
        if (File.Exists(marker)) return new(ProbeState.Unavailable,AwgSafety.Unknown);
        var info=ChildProcess.Info(path);
        if (checkOnly) info.ArgumentList.Add("--check");
        info.WorkingDirectory=AppContext.BaseDirectory;
        info.Environment.Clear();
        info.Environment["SystemRoot"]=Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        info.Environment["GOTRACEBACK"]="none";
        info.Environment["GOMAXPROCS"]="2";
        using var child=new Process{StartInfo=info};
        using var held=file==null ? null : File.Open(file,FileMode.Open,FileAccess.Read,FileShare.Read);
        if (held!=null && encrypted!=null)
        {
            if (held.Length!=encrypted.Length) return Skip("agent_configuration");
            byte[] current=new byte[encrypted.Length];
            held.ReadExactly(current);
            if (!current.AsSpan().SequenceEqual(encrypted)) return Skip("agent_configuration");
        }
        if (!Current(p) || !Physical(p)) return Skip("agent_configuration");
        if (!checkOnly && token.IsCancellationRequested) throw new ProbeCancellation("awg_prepare",token);
        token.ThrowIfCancellationRequested();
        if (!checkOnly)
        using (var latch=File.Open(marker,FileMode.CreateNew,FileAccess.Write,FileShare.None))
        {
            latch.WriteByte(1);
            latch.Flush(true);
        }
        bool started=false,done=false;
        string phase="awg_prepare";
        try
        {
            token.ThrowIfCancellationRequested();
            if (!Current(p)) return Skip("agent_configuration");
            if (!checkOnly)
            {
                var digest=Convert.ToHexString(SHA256.HashData(p.ClientPublic));
                if (peer.CheckNow(round,digest,interval) is { } reason) return Skip(reason);
            }
            phase="awg_start";
            var launched=DateTimeOffset.UtcNow;
            started=child.Start();
            if (!started) return Skip("agent_preflight");
            token.ThrowIfCancellationRequested();
            phase="awg_input";
            using var hard=CancellationTokenSource.CreateLinkedTokenSource(token);
            hard.CancelAfter(TimeSpan.FromSeconds(15));
            using var kill=hard.Token.Register(()=>ChildProcess.Stop(child));
            var drain=child.StandardError.BaseStream.CopyToAsync(Stream.Null,hard.Token);
            var input=child.StandardInput.BaseStream;
            await EchoCredential.WriteAwg(home,p.Request,round,input,hard.Token);
            input.Close();
            token.ThrowIfCancellationRequested();
            phase="awg_reply";
            var buffer=new byte[513];
            int count=await child.StandardOutput.BaseStream.ReadAtLeastAsync(buffer,buffer.Length,false,hard.Token);
            token.ThrowIfCancellationRequested();
            phase="awg_exit";
            if (count==buffer.Length) ChildProcess.Stop(child);
            await child.WaitForExitAsync(hard.Token);
            done=true;
            await drain;
            token.ThrowIfCancellationRequested();
            if (checkOnly) return Skip(child.ExitCode==0 && count==0 ? "local_check_only" : "agent_preflight");
            return AwgControlResult.Read(buffer.AsSpan(0,count),child.ExitCode,p.PhysicalIndex,launched,DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException
            or System.ComponentModel.Win32Exception)
        {
            if (started && !done)
            {
                ChildProcess.Stop(child);
                done=child.WaitForExit(1500);
            }
            if (!checkOnly && token.IsCancellationRequested)
                throw new ProbeCancellation(phase,token){Detail=FaultTrace.Capture(phase,ex,"timeout")};
            token.ThrowIfCancellationRequested();
            var result=started ? new ProbeResult(ProbeState.Unavailable,done ? "agent_invalid_reply" : AwgSafety.Unknown)
                : Skip("agent_preflight");
            return result with {LocalFault=FaultTrace.Capture(phase,ex,
                ex is OperationCanceledException ? "timeout":null)};
        }
        finally
        {
            if (!checkOnly && (!started || done)) File.Delete(marker);
        }
    }
}
