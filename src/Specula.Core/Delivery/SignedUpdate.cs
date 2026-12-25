using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace Specula.Delivery;

internal enum ReleaseGroup { NodeA, StationB, Pilot, Stable }
internal sealed record ReleaseManifest(int Schema,Version Version,Version Minimum,string Platform,
    long Bytes,string Sha256,ReleaseGroup Group,DateTimeOffset UntilUtc,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? PolicyDigest=null);
internal sealed record SignedRelease(byte[] Metadata,byte[] MetadataSignature,byte[] PackageSignature);
internal sealed record UpdateState(Version Current,Version Target,ReleaseGroup Group,DateTimeOffset AtUtc,
    string Phase,string? Error=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? ManifestId=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] Guid? Observer=null);
internal sealed record LaunchEvidence(Version Version,bool ModeRestored,bool Measured,bool Delivered,
    bool StatePreserved);

// Installer integration supplies these operations. There is deliberately no command,
// executable path, signer selection or rollback target in a remote response.
internal interface IUpdateHost
{
    long AvailableBytes { get; }
    void Stage(Stream verified,Version target);
    LaunchEvidence StartStaged();
    bool RestorePrevious(Version expected);
}

internal sealed class SignedUpdate(string directory,RSA trustedPublisher,TimeProvider time,IUpdateHost host)
{
    readonly string statePath=Path.Combine(directory,"update.state");
    internal UpdateState? Current => Checkpoint.StrictHead<UpdateState>(statePath);

    UpdateState Record(UpdateState state)
    {
        state=state with { AtUtc=time.GetUtcNow() };
        Checkpoint.SaveStrict(statePath,state);
        return state;
    }

    UpdateState Restore(UpdateState interrupted,string error)
    {
        // Persist the attempt first, including across a crash inside the recovery adapter.
        var restoring=Record(interrupted with { Phase="restoring",Error=error });
        bool restored;
        try { restored=host.RestorePrevious(interrupted.Current); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        { restored=false; }
        return Record(restoring with { Phase=restored?"restored":"blocked" });
    }

    internal UpdateState? Recover()
    {
        var before=Current;
        return before?.Phase switch
        {
            "starting"=>Restore(before,"interrupted"),
            "restoring"=>Record(before with { Phase="blocked",Error="recovery_interrupted" }),
            "staging"=>Record(before with { Phase="blocked",Error="stage_interrupted" }),
            _=>before
        };
    }

    internal ReleaseManifest Verify(SignedRelease release,Version current,ReleaseGroup group,string? policyDigest)
    {
        if (trustedPublisher.KeySize<2048 || release.Metadata.Length is 0 or >8192 ||
            !trustedPublisher.VerifyData(release.Metadata,release.MetadataSignature,
                HashAlgorithmName.SHA256,RSASignaturePadding.Pss))
            throw new InvalidDataException("Подпись метаданных не подтверждена.");
        var m=Wire.Decode<ReleaseManifest>(release.Metadata);
        var last=Current;
        if (m.Schema!=(policyDigest==null?1:2) || m.PolicyDigest!=policyDigest ||
            last!=null && last.Current!=current || !Enum.IsDefined(group) || m.Group!=group || m.Platform!="win-x64" ||
            current<m.Minimum || m.Version<=current || m.UntilUtc.Offset!=TimeSpan.Zero ||
            m.UntilUtc<=time.GetUtcNow() || m.Bytes<=0 || m.Bytes>long.MaxValue-Journal.WriteReserve ||
            m.Sha256.Length!=64 || !m.Sha256.All(char.IsAsciiHexDigit) ||
            last is { Phase:"starting" or "staging" or "restoring" } || last?.Target>=m.Version)
            throw new InvalidDataException("Выпуск недоступен.");
        return m;
    }

    internal UpdateState Apply(SignedRelease release,Stream download,Version current,ReleaseGroup group,
        Func<bool> allowed,CancellationToken ct,string? policyDigest=null,Guid? observer=null)
    {
        if (!allowed()) throw new UnauthorizedAccessException();
        ct.ThrowIfCancellationRequested();
        var m=Verify(release,current,group,policyDigest);
        Directory.CreateDirectory(directory);
        var next=new UpdateState(current,m.Version,group,time.GetUtcNow(),"checking",
            ManifestId:policyDigest==null?null:FieldArchive.Digest(release.Metadata),Observer:observer);
        UpdateState Fail(string code) => Record(next with { Phase="blocked",Error=code });
        if (host.AvailableBytes<m.Bytes+Journal.WriteReserve) return Fail("space");
        var path=Path.Combine(directory,Guid.NewGuid().ToString("N")+".part");
        try
        {
            using var file=new FileStream(path,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,
                65536,FileOptions.DeleteOnClose);
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer=new byte[65536];
            while (file.Length<m.Bytes)
            {
                ct.ThrowIfCancellationRequested();
                int count=download.Read(buffer,0,(int)Math.Min(buffer.Length,m.Bytes-file.Length));
                if (count==0) return Fail("truncated");
                hash.AppendData(buffer,0,count);
                file.Write(buffer,0,count);
            }
            var digest=hash.GetHashAndReset();
            if (download.ReadByte()!=-1 || Convert.ToHexString(digest)!=m.Sha256 ||
                !trustedPublisher.VerifyHash(digest,release.PackageSignature,HashAlgorithmName.SHA256,RSASignaturePadding.Pss))
                return Fail("package");
            file.Flush(true);
            file.Position=0;
            ct.ThrowIfCancellationRequested();
            if (!allowed() || time.GetUtcNow()>=m.UntilUtc) return Fail("ineligible");
            Record(next with { Phase="staging" });
            host.Stage(file,m.Version);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        { return Fail("stage"); }
        if (!allowed() || ct.IsCancellationRequested || time.GetUtcNow()>=m.UntilUtc) return Fail("ineligible");
        var launching=Record(next with { Phase="starting" });
        LaunchEvidence evidence;
        try { evidence=host.StartStaged(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        { return Restore(launching,"launch"); }
        if (evidence.Version!=m.Version || !evidence.ModeRestored || !evidence.Measured ||
            !evidence.Delivered || !evidence.StatePreserved) return Restore(launching,"verification");
        return Record(next with { Current=m.Version,Phase="verified" });
    }
}
