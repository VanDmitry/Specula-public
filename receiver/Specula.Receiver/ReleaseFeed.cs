using System.Security.Cryptography;
using Specula.Delivery;

namespace Specula.Receiver;

// One centre writer. Only the current release has a downloadable package.
internal sealed class ReleaseFeed(string file,RSA publisher,Func<Version,ReleaseRollout> open,
    Func<Guid,byte[]?> approved,ReleaseDownloads? limits=null)
{
    readonly ReleaseDownloads downloads=limits??new();
    sealed record Entry(Version Target,ReleaseGroup Group,string Id);
    sealed record History(Entry Active,Entry? Previous);
    sealed record Snapshot(History Index,ReleaseRollout Active,ReleaseRollout? Previous,
        ReleaseManifest Manifest,SignedRelease Release,byte[] Package);
    readonly Lock gate=new();
    Snapshot? live;

    // Local provisioner only. Never accept a path, roster or trust anchor from the wire.
    internal void Load(SignedRelease source,byte[] bytes)
    {
        lock(gate)
        {
            var release=new SignedRelease([..source.Metadata],[..source.MetadataSignature],[..source.PackageSignature]);
            if (publisher.KeySize<2048 || release.Metadata.Length is 0 or >8192 ||
                !publisher.VerifyData(release.Metadata,release.MetadataSignature,HashAlgorithmName.SHA256,RSASignaturePadding.Pss))
                throw new InvalidDataException();
            var m=Wire.Decode<ReleaseManifest>(release.Metadata);
            if (m.Schema!=2 || m.PolicyDigest is not {Length:64} || !m.PolicyDigest.All(char.IsAsciiHexDigitUpper) ||
                !Enum.IsDefined(m.Group) || m.Platform!="win-x64" || m.Version<=m.Minimum ||
                m.UntilUtc.Offset!=TimeSpan.Zero || bytes.Length!=m.Bytes || !downloads.Fits(m.Bytes) ||
                bytes.Length>ReleaseQuery.Limit)
                throw new InvalidDataException();
            var package=bytes.ToArray();
            if (m.Sha256!=FieldArchive.Digest(package) ||
                !publisher.VerifyData(package,release.PackageSignature,HashAlgorithmName.SHA256,RSASignaturePadding.Pss))
                throw new InvalidDataException();
            var entry=new Entry(m.Version,m.Group,FieldArchive.Digest(release.Metadata));
            var before=Checkpoint.StrictHead<History>(file);
            if (live!=null && live.Index!=before || before!=null && (before.Active.Group!=entry.Group ||
                entry.Target<before.Active.Target || entry.Target==before.Active.Target && entry!=before.Active ||
                before.Previous!=null && (before.Previous.Group!=entry.Group || before.Previous.Target>=before.Active.Target)))
                throw new InvalidDataException();
            var index=before?.Active==entry?before:new History(entry,before?.Active);
            var active=open(entry.Target);
            active.Bind(entry.Target,index==before);
            ReleaseRollout? prior=null;
            if (index.Previous is { } old)
            {
                prior=open(old.Target);
                prior.Bind(old.Target,true);
            }
            var next=new Snapshot(index,active,prior,m,release,package);
            if (index!=before) Checkpoint.SaveStrict(file,index);
            live=next;
        }
    }

    Snapshot Current=>live??throw new InvalidOperationException();

    bool Accept(Guid node,UpdateState report)
    {
        var s=Current;
        var entry=report.Target==s.Index.Active.Target?s.Index.Active:s.Index.Previous;
        if (entry==null || report.Target!=entry.Target || report.ManifestId!=entry.Id ||
            report.Observer!=node || report.Group!=entry.Group ||
            report.Phase is not ("verified" or "blocked" or "restored")) return false;
        return (entry==s.Index.Active?s.Active:s.Previous!).Report(node,report);
    }

    internal void Map(WebApplication app,Store store,TimeProvider clock)
    {
        bool Ready(Guid node)
        {
            var manifest=Current.Manifest;
            var rollout=Current.Active;
            var now=clock.GetUtcNow();
            return rollout.Eligible(node,manifest) && now<manifest.UntilUtc &&
                store.Find(node) is { Config:{ } config, Last:{ State:"observing" } beat, Centre:{ } ack } station &&
                ack.Beat==beat.Beat && now>=station.ReceivedUtc && now-station.ReceivedUtc<=RelaySchedule.Freshness &&
                beat.AppliedVersion==config.Version && ReleaseQuery.Digest(config)==manifest.PolicyDigest;
        }

        async Task<T> Read<T>(Guid node,HttpRequest request) where T:class
        {
            var bytes=await Endpoint.Body(request,PinWire.Limit);
            if (!store.Authorized(node,request.Headers.Authorization.ToString()) ||
                approved(node) is not { } key) throw new InvalidDataException();
            return PinWire.Verify<T>(bytes,key);
        }

        bool Fresh(DateTimeOffset deadline)
        {
            var now=clock.GetUtcNow();
            return deadline.Offset==TimeSpan.Zero && deadline>now && deadline<=now.AddMinutes(1);
        }

        app.MapPost("/v1/{node:guid}/release",async (Guid node,HttpRequest request)=>
        {
            var q=await Read<ReleaseQuery>(node,request);
            if (q.Node!=node || q.Request==Guid.Empty || !Fresh(q.Deadline)) return Results.BadRequest();
            lock(gate)
            {
                if (q.Report is { } report && (q.PolicyDigest!=null || !Accept(node,report)))
                    return Results.Conflict();
                var offer=q.Report==null && q.PolicyDigest==Current.Manifest.PolicyDigest && Ready(node)?
                    Current.Release:null;
                return Results.Json(new ReleaseReply(node,q.Request,offer,q.Report),Wire.Options);
            }
        });
        app.MapPost("/v1/{node:guid}/release/package",async (Guid node,HttpRequest request)=>
        {
            var q=await Read<PackageQuery>(node,request);
            byte[] package;
            lock(gate)
            {
                if (q.Node!=node || q.ManifestId!=Current.Index.Active.Id || !Fresh(q.Deadline) || !Ready(node))
                {
                    request.HttpContext.Response.StatusCode=StatusCodes.Status404NotFound;
                    return;
                }
                package=Current.Package;
                if (!downloads.TryBegin(node,package.Length))
                {
                    request.HttpContext.Response.StatusCode=StatusCodes.Status429TooManyRequests;
                    return;
                }
            }
            await downloads.Write(request.HttpContext,node,package);
        });
    }
}
