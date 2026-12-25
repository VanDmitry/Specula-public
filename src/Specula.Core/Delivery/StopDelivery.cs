using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace Specula.Delivery;

internal sealed record StopNotice(Grant Order,Guid Recipient,long Revision);
internal enum StopState { Unknown, Accepted, Stopped }
internal interface IOfflineRetirement
{
    Task<StopState> RequestStop(StopNotice notice,bool verify,CancellationToken cancel);
}

internal sealed record StopQuery(int Schema,Guid Epoch,StopNotice Notice,bool Verify,Guid Challenge,DateTimeOffset Deadline);
internal sealed record StopAnswer(StopQuery Query,StopState State);

// Two direction-specific keys, independent of delivery, device and issuer credentials.
// Every attempt has a fresh challenge. Retries keep the immutable notice.
internal static class StopWire
{
    internal const string Path="/c6/v2/stop";
    internal const int Limit=2048;
    static byte[] Pack<T>(T message,byte[] key)
    {
        if (key.Length!=32) throw new InvalidDataException();
        var body=JsonSerializer.SerializeToUtf8Bytes(message,Wire.Options);
        if (body.Length>Limit-32) throw new InvalidDataException();
        return [..HMACSHA256.HashData(key,body),..body];
    }

    static T Unpack<T>(byte[] data,byte[] key) where T:class
    {
        if (key.Length!=32 || data.Length is <33 or >Limit ||
            !CryptographicOperations.FixedTimeEquals(data.AsSpan(0,32),HMACSHA256.HashData(key,data.AsSpan(32))))
            throw new InvalidDataException();
        return Wire.Decode<T>(data[32..]);
    }

    internal static byte[] Request(StopQuery query,byte[] key)=>Pack(query,key);
    internal static byte[] Answer(StopAnswer answer,byte[] key)=>Pack(answer,key);

    internal static StopQuery ReadRequest(byte[] data,byte[] key,Guid epoch,Guid recipient,DateTimeOffset now)
    {
        return CheckRequest(Unpack<StopQuery>(data,key),2,epoch,recipient,now);
    }

    internal static StopQuery CheckRequest(StopQuery q,int schema,Guid epoch,Guid recipient,DateTimeOffset now)
    {
        if (q.Schema!=schema || epoch==Guid.Empty || q.Epoch!=epoch || recipient==Guid.Empty ||
            q.Notice?.Recipient!=recipient || q.Notice.Revision is <1 or >9007199254740991 ||
            q.Challenge==Guid.Empty || q.Deadline.Offset!=TimeSpan.Zero || q.Deadline<=now ||
            q.Deadline>now.AddSeconds(10) || q.Notice.Order is not {Slot:{Target:>0} slot} g ||
            slot.Registration==Guid.Empty || !Enum.IsDefined(slot.Protocol) ||
            g.Operation==Guid.Empty || g.Generation is <1 or >9007199254740991 ||
            g.UntilUtc.Offset!=TimeSpan.Zero || g.UntilUtc<=DateTimeOffset.UnixEpoch)
            throw new InvalidDataException();
        return q;
    }

    internal static StopState ReadAnswer(byte[] data,byte[] key,StopQuery query,DateTimeOffset now)
    {
        return CheckAnswer(Unpack<StopAnswer>(data,key),query,now);
    }

    internal static StopState CheckAnswer(StopAnswer answer,StopQuery query,DateTimeOffset now)
    {
        if (now>=query.Deadline || answer.Query!=query || answer.State is not (StopState.Accepted or StopState.Stopped) ||
            !query.Verify && answer.State!=StopState.Accepted) throw new InvalidDataException();
        return answer.State;
    }
}

internal sealed class StopDelivery : StopRoutes,IOfflineRetirement
{
    readonly Guid epoch;
    readonly byte[] requestKey,responseKey;

    internal StopDelivery(Guid epoch,byte[] requestKey,byte[] responseKey,Uri owner,string pins,
        RelayTransport primary,RelayTransport standby,TimeSpan attempt,TimeProvider clock)
        :base(owner,pins,primary,standby,attempt,clock)
    {
        if (epoch==Guid.Empty || requestKey.Length!=32 || responseKey.Length!=32 ||
            CryptographicOperations.FixedTimeEquals(requestKey,responseKey)) throw new InvalidDataException();
        this.epoch=epoch;
        this.requestKey=requestKey.ToArray();
        this.responseKey=responseKey.ToArray();
    }

    public Task<StopState> RequestStop(StopNotice notice,bool verify,CancellationToken cancel)=>
        Exchange(StopWire.Path,deadline=>
        {
            var query=new StopQuery(2,epoch,notice,verify,Guid.NewGuid(),deadline);
            return (StopWire.Request(query,requestKey),(data,now)=>StopWire.ReadAnswer(data,responseKey,query,now));
        },StopState.Unknown,cancel);

    public override void Dispose()
    {
        base.Dispose();
        CryptographicOperations.ZeroMemory(requestKey);
        CryptographicOperations.ZeroMemory(responseKey);
    }
}

internal abstract class StopRoutes : IDisposable
{
    readonly HttpClient[] paths;
    readonly TimeSpan attempt;
    readonly TimeProvider clock;
    protected DateTimeOffset UtcNow=>clock.GetUtcNow();

    protected StopRoutes(Uri owner,string pins,RelayTransport primary,RelayTransport standby,
        TimeSpan attempt,TimeProvider clock)
    {
        if (attempt<=TimeSpan.Zero || attempt>TimeSpan.FromSeconds(2)) throw new InvalidDataException();
        this.clock=clock;
        this.attempt=attempt;
        HttpClient Open(RelayTransport relay)=>new(OpaqueBridge.Through(owner,pins,relay.Connect))
        {
            BaseAddress=owner,Timeout=attempt,MaxResponseContentBufferSize=StopWire.Limit
        };
        paths=[Open(primary),Open(standby)];
    }

    protected async Task<T> Exchange<T>(string endpoint,
        Func<DateTimeOffset,(byte[] Body,Func<byte[],DateTimeOffset,T> Read)> create,T unknown,CancellationToken cancel)
    {
        foreach (var path in paths)
        {
            cancel.ThrowIfCancellationRequested();
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(attempt);
            try
            {
                var (body,read)=create(clock.GetUtcNow()+attempt);
                using var request=new HttpRequestMessage(HttpMethod.Post,endpoint)
                    {Content=new ByteArrayContent(body)};
                request.Content.Headers.ContentType=new("application/octet-stream");
                using var response=await path.SendAsync(request,timeout.Token).ConfigureAwait(false);
                if (response.StatusCode!=HttpStatusCode.OK ||
                    response.Content.Headers.ContentType?.MediaType!="application/octet-stream") continue;
                var data=await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
                timeout.Token.ThrowIfCancellationRequested();
                return read(data,clock.GetUtcNow());
            }
            catch (Exception ex) when (!cancel.IsCancellationRequested && ex is
                HttpRequestException or IOException or InvalidDataException or JsonException or OperationCanceledException
                or CryptographicException or FormatException or UnauthorizedAccessException)
            { /* Try the other pinned route. No unverified answer advances the journal. */ }
        }
        return unknown;
    }

    public virtual void Dispose()
    {
        foreach (var path in paths) path.Dispose();
    }
}
