using System.Security.Cryptography;
using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver;

// Local inventory only. No HTTP method can upload pins, register a reader,
// select a signing key outside its route, or modify delivery policy.
internal sealed record RelayPublisher(PinScope Scope,ECDsa Signer,Func<Guid,byte[]?> Reader,Func<PinSet> Current);

internal static class RelayPinEndpoint
{
    internal static void Configure(WebApplication app,TimeProvider clock,RelayPublisher primary,RelayPublisher standby)
    {
        var keyA=primary.Signer.ExportSubjectPublicKeyInfo();
        var keyB=standby.Signer.ExportSubjectPublicKeyInfo();
        if (primary.Scope.Route!=Relay.Primary || standby.Scope.Route!=Relay.Standby ||
            primary.Scope.Centre==Guid.Empty || primary.Scope.Centre!=standby.Scope.Centre ||
            primary.Scope.Origin==standby.Scope.Origin ||
            keyA.SequenceEqual(keyB))
            throw new InvalidDataException();
        app.MapPost(PinWire.Path,async (HttpContext context)=>
        {
            var request=context.Request;
            var response=context.Response;
            response.Headers.CacheControl="no-store";
            if (!request.IsHttps || request.QueryString.HasValue || request.Headers.ContainsKey("Authorization") ||
                request.ContentType!="application/octet-stream" || request.ContentLength is not (>=65 and <=PinWire.Limit))
            { response.StatusCode=400; return; }
            try
            {
                var data=new byte[request.ContentLength.Value];
                await request.Body.ReadExactlyAsync(data,context.RequestAborted);
                var hint=Wire.Decode<PinQuery>(data[64..]);
                var source=hint.Scope?.Route==Relay.Primary?primary:standby;
                if (hint.Scope!=source.Scope || source.Reader(hint.Observer) is not { } publicKey ||
                    publicKey.SequenceEqual(keyA) || publicKey.SequenceEqual(keyB))
                    throw new InvalidDataException();
                var query=PinWire.Verify<PinQuery>(data,publicKey);
                var now=clock.GetUtcNow();
                PinWire.Check(query,source.Scope,hint.Observer,now);
                var set=source.Current();
                PinWire.Check(set,now);
                var answer=PinWire.Sign(new PinReply(query,set),source.Signer);
                response.ContentType="application/octet-stream";
                response.ContentLength=answer.Length;
                await response.Body.WriteAsync(answer,context.RequestAborted);
            }
            catch (Exception ex) when (ex is CryptographicException or InvalidDataException or JsonException)
            { if (!response.HasStarted) response.StatusCode=403; }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            { if (!response.HasStarted) response.StatusCode=503; }
        });
    }
}
