using System.Security.Cryptography;

namespace Specula.Delivery;

// References only. Resolve via the local trusted inventory for this epoch.
// No address, executable, user name, route override or credential in an assignment.
public sealed record SshPlan(long Epoch,int Vad,int Control,DateTimeOffset FromUtc,DateTimeOffset UntilUtc);
public sealed record SshPermission(string Observer,bool Accepted,bool Supported,bool Paused,bool Revoked,bool Stopped);
public sealed record SshRoundKey(Guid Node,Guid Session,Guid Round);
public sealed record SshAttempt(Guid Id,long Epoch,string Role,SshBinding Binding,DateTimeOffset StartUtc,double OffsetMs);
public sealed record SshSlot(SshRoundKey Key,Guid RecordId,SshPair Pair);

public sealed class SshRound(string directory,TimeProvider time)
{
    sealed record Progress(SshRoundKey Key,Guid RecordId,SshPlan Plan,Guid A,Guid B,SshLeg? Vad,SshLeg? Control);
    readonly Lock sync=new();

    static string? Blocked(SshPermission permission)
    {
        if (!permission.Accepted) return "no_consent";
        if (permission.Revoked) return "revoked";
        if (permission.Paused) return "paused";
        if (permission.Stopped) return "stopped";
        if (!permission.Supported || permission.Observer is not ("external" or "reference")) return "unsupported";
        return null;
    }

    // One callback per permitted leg, never a retry. The callback must bind the
    // resolved destination, enforce the deadline and return only observed phases.
    public async Task<SshSlot> Run(SshRoundKey key,SshPlan plan,Func<SshPermission> permission,
        Func<long,int,string,SshBinding?> trusted,Func<SshAttempt,CancellationToken,Task<SshLeg>> probe,
        int capacity,TimeSpan budget,CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(directory) || key.Node==Guid.Empty || key.Session==Guid.Empty ||
            key.Round==Guid.Empty || plan.Epoch<=0 || plan.FromUtc.Offset!=TimeSpan.Zero ||
            plan.UntilUtc.Offset!=TimeSpan.Zero || plan.FromUtc>=plan.UntilUtc || budget<TimeSpan.Zero ||
            capacity<0) throw new InvalidDataException();
        Directory.CreateDirectory(directory);
        var path=Path.Combine(directory,$"{key.Node:N}-{key.Round:N}.pair");
        using var writer=File.Open(path+".lock",FileMode.OpenOrCreate,FileAccess.Write,FileShare.None);
        var previous=Checkpoint.StrictHead<Progress>(path);
        if (previous!=null && (previous.Key!=key || previous.Plan!=plan)) throw new InvalidDataException();
        var state=previous??new(key,Guid.NewGuid(),plan,Guid.NewGuid(),Guid.NewGuid(),null,null);
        if (previous==null) Checkpoint.SaveStrict(path,state);
        var start=time.GetTimestamp();
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(budget);

        SshLeg Skip(bool control,string reason) => new(control?"control":"vad",control?state.B:state.A,
            plan.Epoch,"ssh_transport_v1",null,time.GetUtcNow(),time.GetElapsedTime(start).TotalMilliseconds,
            null,null,[],"skipped",null,reason,null,null,null);
        void Save(bool control,SshLeg leg)
        {
            SshEvidence.Validate(leg);
            lock(sync)
            {
                state=control?state with { Control=leg }:state with { Vad=leg };
                Checkpoint.SaveStrict(path,state);
            }
        }

        string? Check()
        {
            var now=time.GetUtcNow();
            return Blocked(permission()) ?? (now<plan.FromUtc || now>=plan.UntilUtc?"stale":
                stop.IsCancellationRequested || time.GetElapsedTime(start)>=budget?"budget":null);
        }
        SshBinding? Lookup(int id,string role)
        {
            if (id<=0 || Check()!=null) return null;
            try
            {
                var b=trusted(plan.Epoch,id,role);
                if (b==null || b.Target!=id || b.Trust<=0 || b.PeerConfirmed || b.Path=="unknown") return null;
                SshEvidence.Validate(Skip(role=="control","no_target") with { Binding=b });
                return b;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                or CryptographicException or System.Net.Sockets.SocketException) { return null; }
        }

        async Task RunOne(bool control,SshBinding? binding,string? invalid)
        {
            if ((control?state.Control:state.Vad)!=null) return;
            var skip=previous!=null?"interrupted":Check()??invalid;
            if (skip!=null || binding==null) { Save(control,Skip(control,skip??"no_trust")); return; }
            var attempt=new SshAttempt(control?state.B:state.A,plan.Epoch,control?"control":"vad",
                binding,time.GetUtcNow(),time.GetElapsedTime(start).TotalMilliseconds);
            SshLeg result;
            try
            {
                result=await probe(attempt,stop.Token);
                SshEvidence.Validate(result);
                if (result.Attempt!=attempt.Id || result.Role!=attempt.Role || result.Epoch!=plan.Epoch ||
                    result.StartUtc!=attempt.StartUtc || result.OffsetMs!=attempt.OffsetMs ||
                    result.Binding==null || result.Binding with { PeerConfirmed=false }!=binding)
                    throw new InvalidDataException();
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException
                or System.Net.Sockets.SocketException or CryptographicException or UnauthorizedAccessException)
            {
                // A failed adapter supplies no evidence of where a network failure occurred.
                result=new(attempt.Role,attempt.Id,plan.Epoch,"ssh_transport_v1",binding,attempt.StartUtc,
                    attempt.OffsetMs,null,null,[],"inconclusive","tcp",
                    ex is OperationCanceledException?"cancelled":"local",
                    Math.Max(0,time.GetElapsedTime(start).TotalMilliseconds-attempt.OffsetMs),null,null);
            }
            Save(control,result);
        }

        SshBinding? a=null,b=null;
        if (previous==null && capacity>0)
        {
            a=Lookup(plan.Vad,"vad");
            b=Lookup(plan.Control,"control");
        }
        var invalid=a!=null && b!=null && (a.Target==b.Target || a.Host==b.Host || a.Trust==b.Trust ||
            a.Endpoint==b.Endpoint);
        var first=RunOne(false,a,capacity==0?"budget":plan.Vad<=0?"no_target":null);
        var second=RunOne(true,b,invalid?"control_invalid":capacity<1+(a==null?0:1)?"budget":
            plan.Control<=0?"no_target":null);
        await Task.WhenAll(first,second);
        var pair=new SshPair("ssh_pair_v1",state.Vad!,state.Control!);
        SshEvidence.Validate(pair);
        return new(key,state.RecordId,pair);
    }
}
