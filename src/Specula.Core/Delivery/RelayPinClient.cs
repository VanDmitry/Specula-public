using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;

namespace Specula.Delivery;

// The same pinned inner HTTPS origin is used on every transport, including
// a separately provisioned recovery listener with an independent TLS leaf.
internal sealed class RelayPinClient : IDisposable
{
    readonly HttpClient[] paths;
    readonly ECDsa reader;
    readonly TimeProvider clock;
    readonly TimeSpan attempt;

    // Called at startup, on a service timer and on an authenticated path
    // failure. Delivery itself never waits inside this maintenance cycle.
    internal async Task<(bool Primary,bool Standby)> Maintain(RelayPinBook primary,RelayPinBook standby,
        CancellationToken cancel)
    {
        if (primary.Scope.Route!=Relay.Primary || standby.Scope.Route!=Relay.Standby ||
            primary.Scope.Centre!=standby.Scope.Centre || primary.Observer!=standby.Observer ||
            primary.Origin==standby.Origin || primary.SamePublisher(standby)) throw new InvalidDataException();
        bool first=await Refresh(primary,cancel).ConfigureAwait(false);
        bool second=await Refresh(standby,cancel).ConfigureAwait(false);
        return (first,second);
    }

    internal RelayPinClient(Uri centre,string pins,ECDsa reader,TimeProvider clock,TimeSpan attempt,
        params RelayTransport[] routes)
    {
        if (routes.Length is <1 or >4 || routes.Any(r=>!r.Pinned) ||
            attempt<=TimeSpan.Zero || attempt>TimeSpan.FromSeconds(10)) throw new InvalidDataException();
        this.reader=reader;
        this.clock=clock;
        this.attempt=attempt;
        paths=routes.Select(route=>new HttpClient(OpaqueBridge.Through(centre,pins,route.Connect))
            {BaseAddress=centre,MaxResponseContentBufferSize=PinWire.Limit,Timeout=attempt}).ToArray();
    }

    internal async Task<bool> Refresh(RelayPinBook book,CancellationToken cancel)
    {
        foreach (var path in paths)
        {
            cancel.ThrowIfCancellationRequested();
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(attempt);
            var query=new PinQuery(3,book.Scope,book.Observer,Guid.NewGuid(),clock.GetUtcNow()+attempt);
            using var body=new ByteArrayContent(PinWire.Sign(query,reader));
            body.Headers.ContentType=new("application/octet-stream");
            try
            {
                using var reply=await path.PostAsync(PinWire.Path,body,timeout.Token).ConfigureAwait(false);
                if (reply.StatusCode!=HttpStatusCode.OK ||
                    reply.Content.Headers.ContentType?.MediaType!="application/octet-stream") continue;
                var signed=await reply.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
                timeout.Token.ThrowIfCancellationRequested();
                book.Apply(query,signed);
                return true;
            }
            catch (Exception ex) when (!cancel.IsCancellationRequested && ex is HttpRequestException or
                IOException or AuthenticationException or InvalidDataException or CryptographicException or
                JsonException or OperationCanceledException or UnauthorizedAccessException)
            { /* An unknown result never widens the locally trusted set. */ }
        }
        return false;
    }

    public void Dispose()
    {
        foreach (var path in paths) path.Dispose();
    }
}
