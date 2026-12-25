using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;

namespace Specula.Delivery;

// Only public discovery data in a verified distribution. This does not
// supply a delivery token, an enrollment decision, or permission to send.
internal sealed record JoinEntry(Relay Route,string Origin,string Leaf);
internal sealed record JoinDiscovery(Guid Centre,Guid Recipient,string Service,string CentreLeaf,JoinEntry A,JoinEntry B)
{
    internal static JoinDiscovery From(Guid recipient,JoinDirectory d)=>new(d.Centre,recipient,d.Service,d.CentreLeaf,
        new(Relay.Primary,d.A.Rescue,d.A.RescueLeaf),new(Relay.Standby,d.B.Rescue,d.B.RescueLeaf));
}
internal sealed record JoinSeal(int Schema,string Digest,DateTimeOffset UntilUtc);
internal sealed record JoinSupply(JoinDiscovery Public,byte[] Seal);
internal enum JoinProgress { Idle,Deferred,Unknown,Waiting,Refused,Revoked,Expired,Installed }
internal sealed record JoinQuery(int Schema,Guid Centre,Guid Recipient,Guid Application,Guid Registration,
    string SubmissionHash,bool Submit,Guid Nonce,DateTimeOffset Deadline);
internal sealed record JoinAnswer(JoinQuery Query,JoinProgress Progress,string? PackageHash);
internal sealed record JoinPost(byte[] Query,JoinSubmission? Submission);
internal sealed record JoinResult(byte[] Answer,JoinPackage? Package);

internal static class JoinExchange
{
    internal const string Path="/c6/v3/application";
    internal const int Limit=8192,ReplyLimit=98304;
    internal static readonly TimeSpan Interval=TimeSpan.FromMinutes(1);
    internal static string Hash<T>(T value)=>Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(value,Wire.Options)));

    internal static DateTimeOffset Verify(JoinSupply supply,JoinChoice choice,byte[] key,DateTimeOffset now)
    {
        if (supply.Seal==null || supply.Public is not {A:not null,B:not null} d) throw new InvalidDataException();
        var seal=PinWire.Verify<JoinSeal>(supply.Seal,key);
        if (seal.Schema!=1 || seal.UntilUtc.Offset!=TimeSpan.Zero || seal.UntilUtc<=now || seal.Digest!=Hash(d) ||
            d.Centre!=choice.Centre || d.Recipient!=choice.Recipient ||
            d.A.Route!=Relay.Primary || d.B.Route!=Relay.Standby ||
            new[]{d.Service,d.A.Origin,d.B.Origin}.Distinct().Count()!=3 ||
            new[]{d.CentreLeaf,d.A.Leaf,d.B.Leaf}.Distinct().Count()!=3)
            throw new InvalidDataException();
        var service=new Uri(d.Service,UriKind.Absolute);
        using var inner=ObserverJoin.Leaf(d.CentreLeaf);
        if (!Participation.IsLocalService(service) || service.Scheme!="https" || service.AbsoluteUri!=d.Service ||
            service.UserInfo!="" || service.Fragment!="" || service.Query!="" || service.AbsolutePath!="/" ||
            !inner.MatchesHostname(service.Host,false,false)) throw new InvalidDataException();
        foreach (var route in new[]{d.A,d.B})
        {
            var uri=new Uri(route.Origin,UriKind.Absolute);
            using var cert=ObserverJoin.Leaf(route.Leaf);
            if (uri.AbsoluteUri!=route.Origin || !cert.MatchesHostname(uri.IdnHost,false,false))
                throw new InvalidDataException();
            RelayTransport.Recovery(route.Route,uri,new RelayTls(uri,cert));
        }
        return seal.UntilUtc;
    }

    internal static JoinProgress VerifyReply(JoinQuery query,JoinResult reply,byte[] key,DateTimeOffset now)
    {
        if (reply.Answer==null || reply.Package is {Permit:null} or {Directory:null}) throw new InvalidDataException();
        var answer=PinWire.Verify<JoinAnswer>(reply.Answer,key);
        if (answer.Query!=query || now>=query.Deadline ||
            answer.Progress is not (JoinProgress.Waiting or JoinProgress.Refused or JoinProgress.Revoked
                or JoinProgress.Expired or JoinProgress.Installed) ||
            (answer.Progress==JoinProgress.Installed)!=(reply.Package!=null) ||
            answer.PackageHash!=(reply.Package==null?null:Hash(reply.Package))) throw new InvalidDataException();
        return answer.Progress;
    }
}

internal sealed partial class ObserverBootstrap
{
    int polling;

    // One bounded visit per supervisor tick. Persist the next admissible time
    // before contacting either path, including the first POST and crash retries.
    internal async Task<JoinProgress> Poll(JoinSupply supply,CancellationToken cancel)
    {
        if (Interlocked.Exchange(ref polling,1)!=0) return JoinProgress.Deferred;
        try
        {
            cancel.ThrowIfCancellationRequested();
            if (File.Exists(revoked)) return JoinProgress.Revoked;
            if (!File.Exists(file)) return JoinProgress.Idle;
            var (image,request)=Load();
            var choice=request.Choice;
            if (image.Terminal!=null) return image.Terminal.Value;
            if (image.Package!=null) return JoinProgress.Installed;
            var now=clock.GetUtcNow();
            if (image.Next>now) return JoinProgress.Deferred;
            var until=JoinExchange.Verify(supply,choice,approvalKey,now);
            var discovery=supply.Public;
            var service=new Uri(discovery.Service);
            var digest=JoinExchange.Hash(image.Submission);
            using var reader=ECDsa.Create();
            RestoreReader(reader,image,choice);
            image=image with {Next=now+JoinExchange.Interval};
            Save(image);
            var pins=Path.Combine(folder,"discovery");
            Checkpoint.Replace(Path.Combine(pins,$"{service.Host}-{service.Port}.cer"),
                Convert.FromBase64String(discovery.CentreLeaf));
            foreach (var entry in new[]{discovery.A,discovery.B})
            {
                cancel.ThrowIfCancellationRequested();
                if (File.Exists(revoked)) return JoinProgress.Revoked;
                if (clock.GetUtcNow()>=until) return JoinProgress.Unknown;
                Check(choice);
                using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancel);
                var attempt=TimeSpan.FromSeconds(4);
                timeout.CancelAfter(attempt);
                var origin=new Uri(entry.Origin);
                using var leaf=ObserverJoin.Leaf(entry.Leaf);
                var path=RelayTransport.Recovery(entry.Route,origin,new RelayTls(origin,leaf,loopbackRoot));
                var query=new JoinQuery(1,choice.Centre,choice.Recipient,choice.Application,choice.Registration,
                    digest,!image.Filed,Guid.NewGuid(),clock.GetUtcNow()+attempt);
                var post=new JoinPost(PinWire.Sign(query,reader),image.Filed?null:image.Submission);
                using var content=new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(post,Wire.Options));
                content.Headers.ContentType=new("application/octet-stream");
                JoinProgress progress;
                JoinResult result;
                try
                {
                    using var http=new HttpClient(OpaqueBridge.Through(service,pins,path.Connect))
                        {BaseAddress=service,Timeout=attempt,MaxResponseContentBufferSize=JoinExchange.ReplyLimit};
                    using var response=await http.PostAsync(JoinExchange.Path,content,timeout.Token).ConfigureAwait(false);
                    if (response.StatusCode!=HttpStatusCode.OK ||
                        response.Content.Headers.ContentType?.MediaType!="application/octet-stream") continue;
                    result=Wire.Decode<JoinResult>(await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false));
                    timeout.Token.ThrowIfCancellationRequested();
                    progress=JoinExchange.VerifyReply(query,result,approvalKey,clock.GetUtcNow());
                    if (result.Package is { } package)
                    {
                        var permit=ObserverJoin.Verify(package,request,approvalKey);
                        if (clock.GetUtcNow()>=permit.UntilUtc) continue;
                        if (JoinDiscovery.From(choice.Recipient,package.Directory)!=discovery) continue;
                    }
                }
                catch (Exception ex) when (!cancel.IsCancellationRequested && ex is HttpRequestException or
                    IOException or AuthenticationException or InvalidDataException or CryptographicException or
                    JsonException or OperationCanceledException or FormatException or ArgumentException)
                { continue; }

                // Recheck local consent and the persisted attempt after the await.
                cancel.ThrowIfCancellationRequested();
                if (File.Exists(revoked)) return JoinProgress.Revoked;
                var (current,expected)=Load();
                if (request!=expected || current.Next!=image.Next || current.Terminal!=null || current.Package!=null ||
                    JoinExchange.Hash(current.Submission)!=digest || clock.GetUtcNow()>=query.Deadline ||
                    clock.GetUtcNow()>=until)
                    return JoinProgress.Unknown;
                if (result.Package!=null) Install(result.Package);
                else Save(current with {Filed=true,Terminal=progress==JoinProgress.Waiting?null:progress});
                return progress;
            }
            return JoinProgress.Unknown;
        }
        finally { Volatile.Write(ref polling,0); }
    }
}
