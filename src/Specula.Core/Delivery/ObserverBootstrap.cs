using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Specula.Delivery;

internal enum JoinState { Unknown,Denied,Ready }

// One serialized supervisor per registration. The installer only supplies
// trust anchors. It cannot sign an approval or manufacture participation.
internal sealed partial class ObserverBootstrap(string folder,Guid participant,Guid recipient,
    byte[] participantKey,byte[] approvalKey,Func<byte[],byte[]> protect,Func<byte[],byte[]> unprotect,
    Func<JoinChoice,bool> allowed,TimeProvider clock,X509Certificate2? loopbackRoot=null)
{
    sealed record Image(JoinSubmission Submission,byte[] SealedReader,JoinPackage? Package,
        DateTimeOffset? Next=null,bool Filed=false,JoinProgress? Terminal=null);
    readonly string file=Path.Combine(folder,"admission.dpapi");
    readonly string revoked=Path.Combine(folder,"revoked");
    internal bool Ready { get; private set; }

    void Check(JoinChoice choice)
    {
        if (File.Exists(revoked) || !allowed(choice)) throw new UnauthorizedAccessException();
    }

    readonly Lock persistence=new();
    void Save(Image image)
    {
        lock(persistence)
        {
            if (File.Exists(revoked)) throw new UnauthorizedAccessException();
            Checkpoint.Replace(file,protect(JsonSerializer.SerializeToUtf8Bytes(image,Wire.Options)));
        }
    }

    void RestoreReader(ECDsa reader,Image image,JoinChoice choice)
    {
        var secret=unprotect(image.SealedReader);
        try
        {
            reader.ImportPkcs8PrivateKey(secret,out var used);
            if (used!=secret.Length || !reader.ExportSubjectPublicKeyInfo().SequenceEqual(ObserverJoin.Key(choice.Reader)))
                throw new InvalidDataException();
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    (Image Image,JoinRequest Request) Load()
    {
        if (File.Exists(revoked)) throw new UnauthorizedAccessException();
        var image=Wire.Decode<Image>(unprotect(File.ReadAllBytes(file)));
        var c=ObserverJoin.Consent(image.Submission.SignedChoice,participant,recipient,participantKey,clock.GetUtcNow());
        Check(c);
        var request=PinWire.Verify<JoinRequest>(image.Submission.SignedRequest,ObserverJoin.Key(c.Reader));
        ObserverJoin.Match(c,request);
        if (image.Package!=null) ObserverJoin.Verify(image.Package,request,approvalKey);
        return (image,request);
    }

    // The local enrollment callback is deliberately lazy. Refusal must
    // precede even creation of a vault, a delivery token or a network client.
    internal JoinSubmission Prepare(byte[] decision,ECDsa reader,Func<JoinChoice,Enrollment> enroll)
    {
        var c=ObserverJoin.Consent(decision,participant,recipient,participantKey,clock.GetUtcNow());
        Check(c);
        if (!reader.ExportSubjectPublicKeyInfo().SequenceEqual(ObserverJoin.Key(c.Reader)))
            throw new UnauthorizedAccessException();
        if (File.Exists(file))
        {
            var old=Load();
            if (old.Request.Choice!=c) throw new InvalidDataException();
            return old.Image.Submission;
        }
        var request=new JoinRequest(c,enroll(c));
        ObserverJoin.Match(c,request);
        var submission=new JoinSubmission(decision,PinWire.Sign(request,reader));
        var secret=reader.ExportPkcs8PrivateKey();
        try { Save(new(submission,protect(secret),null)); }
        finally { CryptographicOperations.ZeroMemory(secret); }
        return submission;
    }

    internal JoinSubmission Pending()=>Load().Image.Submission;

    RelayPinBook Book(JoinRoute route,Guid centre,Guid registration)=>new(
        Path.Combine(folder,route.Route+".pins"),Path.Combine(folder,"anchors",route.Route.ToString()),
        new(centre,route.Route,route.Origin),registration,ObserverJoin.Key(route.Publisher),protect,unprotect,clock);

    internal void Install(JoinPackage package)
    {
        var (image,request)=Load();
        if (image.Terminal!=null) throw new UnauthorizedAccessException();
        var permit=ObserverJoin.Verify(package,request,approvalKey);
        if (image.Package!=null)
        {
            if (ObserverJoin.Verify(image.Package,request,approvalKey)!=permit) throw new InvalidDataException();
            return;
        }
        if (clock.GetUtcNow()>=permit.UntilUtc) throw new UnauthorizedAccessException();
        var d=package.Directory;
        foreach (var route in new[]{d.A,d.B})
        {
            var book=Book(route,d.Centre,request.Device.Registration);
            if (!File.Exists(Path.Combine(folder,route.Route+".pins"))) book.Provision();
            if (book.Status()!=(0L,0L)) throw new InvalidDataException();
        }
        Save(image with {Package=package});
    }

    internal RelayTransport DataPath(Relay route)
    {
        if (!Ready || !Enum.IsDefined(route)) throw new UnauthorizedAccessException();
        var (image,request)=Load();
        var d=image.Package!.Directory;
        var book=Book(route==Relay.Primary?d.A:d.B,d.Centre,request.Device.Registration);
        return new(book.Origin,tls:new RelayTls(book,loopbackRoot));
    }

    RelayTransport Rescue(JoinRoute route)
    {
        var service=new Uri(route.Rescue);
        using var cert=ObserverJoin.Leaf(route.RescueLeaf);
        return RelayTransport.Recovery(route.Route,service,new RelayTls(service,cert,loopbackRoot));
    }

    internal async Task<JoinState> Connect(Func<byte[]> readProof,CancellationToken cancel)
    {
        Ready=false;
        var (image,request)=Load();
        var directory=image.Package?.Directory??throw new UnauthorizedAccessException();
        var choice=request.Choice;
        var service=new Uri(directory.Service);
        var digest=ObserverJoin.Hash(directory);
        using var reader=ECDsa.Create();
        RestoreReader(reader,image,choice);
        Checkpoint.Replace(Path.Combine(folder,$"{service.Host}-{service.Port}.cer"),
            Convert.FromBase64String(directory.CentreLeaf));
        var a=Book(directory.A,directory.Centre,choice.Registration);
        var b=Book(directory.B,directory.Centre,choice.Registration);
        var paths=new[]{Rescue(directory.A),Rescue(directory.B)};
        var attempt=TimeSpan.FromSeconds(3);
        foreach (var route in paths)
        {
            cancel.ThrowIfCancellationRequested();
            Check(choice);
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(attempt);
            var probe=new JoinProbe(1,choice.Application,choice.Registration,recipient,digest,
                Guid.NewGuid(),clock.GetUtcNow()+attempt);
            var proof=readProof();
            byte[] data=[];
            try
            {
                if (proof.Length!=32 || Convert.ToHexString(SHA256.HashData(proof))!=request.Device.Fingerprint)
                    throw new UnauthorizedAccessException();
                data=[..proof,..PinWire.Sign(probe,reader)];
                using var http=new HttpClient(OpaqueBridge.Through(service,folder,route.Connect))
                    {BaseAddress=service,Timeout=attempt,MaxResponseContentBufferSize=32};
                using var body=new ByteArrayContent(data);
                body.Headers.ContentType=new("application/octet-stream");
                using var response=await http.PostAsync(ObserverJoin.Path,body,timeout.Token).ConfigureAwait(false);
                if (response.StatusCode==HttpStatusCode.Forbidden) return JoinState.Denied;
                if (response.StatusCode!=HttpStatusCode.OK ||
                    response.Content.Headers.ContentType?.MediaType!="application/octet-stream" ||
                    await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false) is not [1] ||
                    clock.GetUtcNow()>=probe.Deadline) continue;
            }
            catch (Exception ex) when (!cancel.IsCancellationRequested && ex is
                HttpRequestException or AuthenticationException or IOException or OperationCanceledException)
            { continue; }
            finally
            {
                CryptographicOperations.ZeroMemory(proof);
                CryptographicOperations.ZeroMemory(data);
            }
            Check(choice);
            using var client=new RelayPinClient(service,folder,reader,clock,attempt,paths);
            var result=await client.Maintain(a,b,cancel).ConfigureAwait(false);
            if (result!=(true,true)) return JoinState.Unknown;
            Check(choice);
            Ready=true;
            return JoinState.Ready;
        }
        return JoinState.Unknown;
    }

    internal void Withdraw(Action clearVault)
    {
        lock(persistence)
        {
            Ready=false;
            Checkpoint.Replace(revoked,[1]);
        }
        // Even a locked admission file must not prevent vault withdrawal.
        try { clearVault(); }
        finally { File.Delete(file); }
    }
}
