using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace Specula.Delivery;

internal sealed record ReleaseQuery(Guid Node,Guid Request,string? PolicyDigest,UpdateState? Report,DateTimeOffset Deadline)
{
    internal const int Limit=64*1024*1024;
    internal static string Digest(Policy policy)=>FieldArchive.Digest(JsonSerializer.SerializeToUtf8Bytes(policy,Wire.Options));
}
internal sealed record PackageQuery(Guid Node,string ManifestId,DateTimeOffset Deadline);
internal sealed record ReleaseReply(Guid Node,Guid Request,SignedRelease? Offer,UpdateState? Accepted);

internal sealed partial class Exchange
{
    internal async Task<ReleaseReply> Poll(ReleaseQuery query,ECDsa device,CancellationToken ct)
    {
        if (query.Node!=node) throw new InvalidDataException();
        using var request=new HttpRequestMessage(HttpMethod.Post,$"v1/{node:D}/release")
        {
            Content=new ByteArrayContent(PinWire.Sign(query,device))
        };
        request.Content.Headers.ContentType=new("application/octet-stream");
        var (reply,_,_,_,_,_)=await Send<ReleaseReply>(request,ct);
        return reply.Node==node && reply.Request==query.Request && reply.Accepted==query.Report &&
            (query.Report==null || reply.Offer==null) ? reply : throw new InvalidDataException();
    }

    internal async Task<byte[]> Package(PackageQuery query,ECDsa device,CancellationToken ct)
    {
        if (query.Node!=node || !enabled()) throw new UnauthorizedAccessException();
        using var request=new HttpRequestMessage(HttpMethod.Post,$"v1/{node:D}/release/package")
        {
            Content=new ByteArrayContent(PinWire.Sign(query,device))
        };
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token());
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is not (>=1 and <=ReleaseQuery.Limit))
            throw new InvalidDataException();
        await response.Content.LoadIntoBufferAsync(ReleaseQuery.Limit,deadline.Token);
        return await response.Content.ReadAsByteArrayAsync(deadline.Token);
    }
}

internal sealed partial class RoutedExchange
{
    internal Task<T> Release<T>(Func<Exchange,Task<T>> action,CancellationToken ct)=>
        Send(route=>action((route==Relay.Primary?primary:standby) as Exchange ??
            throw new InvalidOperationException()),false,ct);
}

// One writer at a completed round boundary. Network operations never enclose host transitions.
internal sealed class ReleaseCycle(RuntimeState home,Guid node,RoutedExchange routes,SignedUpdate updater,
    ReleaseGroup group,Func<bool> allowed,ECDsa device,TimeProvider clock)
{
    sealed record Receipt(Guid Node,UpdateState State);
    readonly string receipt=home.PathFor("release-receipt");
    readonly PolicyFile policies=new(home,node);

    async Task Report(UpdateState state,CancellationToken ct)
    {
        if (!allowed()) throw new UnauthorizedAccessException();
        var query=new ReleaseQuery(node,Guid.NewGuid(),null,state,clock.GetUtcNow().AddSeconds(30));
        await routes.Release(path=>path.Poll(query,device,ct),ct);
        Checkpoint.SaveStrict(receipt,new Receipt(node,state));
    }

    internal async Task<UpdateState?> AtBoundary(Version running,CancellationToken ct)
    {
        var last=updater.Current;
        if (last!=null && (last.Observer!=node || last.Group!=group || last.ManifestId==null))
            throw new InvalidDataException();
        var ack=Checkpoint.StrictHead<Receipt>(receipt);
        if (ack!=null && (ack.Node!=node || last==null || ack.State.Target>last.Target ||
            ack.State.Target==last.Target && ack.State!=last)) throw new InvalidDataException();
        last=updater.Recover();
        if (!allowed()) return last;
        if (last!=null && ack?.State!=last)
        {
            await Report(last,ct);
            return last;
        }
        if (last!=null && (last.Phase!="verified" || last.Current!=running)) return last;
        if (policies.Current() is not { } applied) return last;
        var digest=ReleaseQuery.Digest(applied.Policy);
        bool Eligible()=>allowed() && policies.Current()==applied;
        var query=new ReleaseQuery(node,Guid.NewGuid(),digest,null,clock.GetUtcNow().AddSeconds(30));
        var reply=await routes.Release(path=>path.Poll(query,device,ct),ct);
        if (reply.Offer is not { } offer || !Eligible()) return last;
        var manifest=updater.Verify(offer,running,group,digest);
        if (manifest.Bytes>ReleaseQuery.Limit) throw new InvalidDataException();
        var id=FieldArchive.Digest(offer.Metadata);
        var bytes=await routes.Release(path=>path.Package(new(node,id,clock.GetUtcNow().AddSeconds(30)),device,ct),ct);
        using var body=new MemoryStream(bytes,false);
        var result=updater.Apply(offer,body,running,group,Eligible,ct,digest,node);
        await Report(result,ct);
        return result;
    }
}
