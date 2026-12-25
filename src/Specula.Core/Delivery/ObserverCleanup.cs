using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;

namespace Specula.Delivery;

// A closed registration can retrieve exactly one signed decision and
// acknowledge that decision. Neither operation grants access to the data plane.
internal sealed record CleanupPost(Guid Application,bool Report,byte[] Signed);
internal sealed record CleanupQuery(int Schema,Guid Application,string Binding,Guid Challenge,DateTimeOffset Deadline);
internal sealed record CleanupOrder(CleanupQuery Query,Guid Decision);
internal sealed record CleanupProof(int Schema,Guid Application,string Binding,Guid Decision,bool DiagnosticCleared);
internal sealed record CleanupAck(int Schema,Guid Decision,string ProofHash);
internal enum CleanupState { Unknown,AwaitingReceipt,Confirmed }
internal sealed record ObserverReturn(JoinState Admission,CleanupState? Cleanup);

internal static class CleanupWire
{
    internal const string Path="/c6/v3/cleanup";
    internal static string Binding(JoinRequest request,JoinPackage package)=>
        JoinExchange.Hash(new {request,Permit=JoinExchange.Hash(package)});

    internal static void Verify(byte[] proof,JoinRequest request,JoinPackage package,Guid decision)
    {
        var c=request.Choice;
        if (decision==Guid.Empty || PinWire.Verify<CleanupProof>(proof,ObserverJoin.Key(c.Reader))!=
            new CleanupProof(1,c.Application,Binding(request,package),decision,true))
            throw new InvalidDataException();
    }
}

internal sealed partial class ObserverBootstrap
{
    // Use the existing terminal marker itself as the protected outbox. There
    // is no interval in which the pending cleanup can coexist with admission.
    sealed record Closing(JoinRequest Request,JoinPackage Package,byte[] Order,
        byte[]? Proof=null,byte[]? Ack=null);

    void StoreClosing(Closing item)
    {
        lock(persistence)
        {
            Ready=false;
            Checkpoint.Replace(revoked,protect(JsonSerializer.SerializeToUtf8Bytes(item,Wire.Options)));
        }
    }

    async Task<byte[]?> ExchangeCleanup(JoinDirectory directory,Func<CleanupPost> message,
        Func<byte[],bool> verify,CancellationToken cancel)
    {
        var service=new Uri(directory.Service);
        Checkpoint.Replace(Path.Combine(folder,$"{service.Host}-{service.Port}.cer"),
            Convert.FromBase64String(directory.CentreLeaf));
        foreach (var route in new[]{directory.A,directory.B})
        {
            cancel.ThrowIfCancellationRequested();
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            using var http=new HttpClient(OpaqueBridge.Through(service,folder,Rescue(route).Connect))
                {BaseAddress=service,Timeout=TimeSpan.FromSeconds(3),MaxResponseContentBufferSize=PinWire.Limit};
            using var body=new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(message(),Wire.Options));
            body.Headers.ContentType=new("application/octet-stream");
            try
            {
                using var response=await http.PostAsync(CleanupWire.Path,body,timeout.Token).ConfigureAwait(false);
                if (response.StatusCode!=HttpStatusCode.OK ||
                    response.Content.Headers.ContentType?.MediaType!="application/octet-stream") continue;
                var signed=await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
                timeout.Token.ThrowIfCancellationRequested();
                if (verify(signed)) return signed;
            }
            catch (Exception ex) when (!cancel.IsCancellationRequested && ex is HttpRequestException or
                IOException or AuthenticationException or OperationCanceledException or CryptographicException or
                InvalidDataException or JsonException or ArgumentException) { }
        }
        return null;
    }

    // At startup, before any use of diagnostic material. One serialized
    // supervisor. A pending cleanup never needs a second admission or proof.
    internal async Task<ObserverReturn> Reconnect(Func<byte[]> readProof,Func<Guid,bool> clear,CancellationToken cancel)
    {
        Ready=false;
        var admission=File.Exists(revoked)?JoinState.Denied:
            await Connect(readProof,cancel).ConfigureAwait(false);
        if (admission!=JoinState.Denied) return new(admission,null);
        return new(admission,await Cleanup(clear,cancel).ConfigureAwait(false));
    }

    // Stop owned diagnostic sessions before returning true from clear.
    // A generic HTTP denial is never an erase order.
    async Task<CleanupState> Cleanup(Func<Guid,bool> clear,CancellationToken cancel)
    {
        Ready=false;
        try
        {
            cancel.ThrowIfCancellationRequested();
            Closing item;
            if (!File.Exists(revoked))
            {
                var (image,request)=Load();
                if (image.Package is not { } package) return CleanupState.Unknown;
                var choice=request.Choice;
                var digest=CleanupWire.Binding(request,package);
                using var reader=ECDsa.Create();
                RestoreReader(reader,image,choice);
                CleanupQuery? query=null;
                CleanupPost Ask()
                {
                    Check(choice);
                    query=new(1,choice.Application,digest,Guid.NewGuid(),clock.GetUtcNow().AddSeconds(3));
                    return new(choice.Application,false,PinWire.Sign(query,reader));
                }
                bool Authorized(byte[] bytes)
                {
                    var order=PinWire.Verify<CleanupOrder>(bytes,approvalKey);
                    return order.Decision!=Guid.Empty && order.Query==query && query!.Deadline>clock.GetUtcNow();
                }
                var answer=await ExchangeCleanup(package.Directory,Ask,Authorized,cancel).ConfigureAwait(false);
                if (answer==null) return CleanupState.Unknown;
                Check(choice);
                item=new(request,package,answer);
                StoreClosing(item);
            }
            else
            {
                var stored=File.ReadAllBytes(revoked);
                if (stored is [1]) return CleanupState.Unknown; // local-only withdrawal
                item=Wire.Decode<Closing>(unprotect(stored));
            }

            // A previously accepted signed instruction is durable. The time
            // window applies to its first acceptance only, not to crash recovery.
            ObserverJoin.Verify(item.Package,item.Request,approvalKey);
            var c=item.Request.Choice;
            var decision=PinWire.Verify<CleanupOrder>(item.Order,approvalKey);
            var binding=CleanupWire.Binding(item.Request,item.Package);
            if (c.Participant!=participant || c.Recipient!=recipient || decision.Decision==Guid.Empty ||
                decision.Query is not {Schema:1} q || q.Application!=c.Application || q.Binding!=binding)
                return CleanupState.Unknown;
            if (item.Proof==null)
            {
                var source=Wire.Decode<Image>(unprotect(File.ReadAllBytes(file)));
                using var reader=ECDsa.Create();
                RestoreReader(reader,source,c);
                if (!clear(c.Registration)) return CleanupState.Unknown;
                var proof=new CleanupProof(1,c.Application,binding,decision.Decision,true);
                item=item with {Proof=PinWire.Sign(proof,reader)};
                StoreClosing(item);
            }
            else if (!clear(c.Registration)) return CleanupState.Unknown;

            CleanupWire.Verify(item.Proof,item.Request,item.Package,decision.Decision);
            File.Delete(file); // the admission signing key is not needed for retries
            bool Received(byte[] bytes)=>PinWire.Verify<CleanupAck>(bytes,approvalKey)==
                new CleanupAck(1,decision.Decision,JoinExchange.Hash(item.Proof));
            if (item.Ack!=null) return Received(item.Ack)?CleanupState.Confirmed:CleanupState.Unknown;
            var ack=await ExchangeCleanup(item.Package.Directory,()=>new(c.Application,true,item.Proof),
                Received,cancel).ConfigureAwait(false);
            if (ack==null) return CleanupState.AwaitingReceipt;
            StoreClosing(item with {Ack=ack});
            return CleanupState.Confirmed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            CryptographicException or JsonException or ArgumentException or FormatException)
        { return CleanupState.Unknown; }
    }
}
