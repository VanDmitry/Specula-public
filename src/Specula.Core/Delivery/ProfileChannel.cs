using System.Security.Cryptography;
using System.Text.Json;

namespace Specula.Delivery;

internal sealed record DeliveryKey(long Version,string Hash);
internal sealed record AwgInquiry(int Schema,Guid Registration,Guid Recipient);
internal sealed record AwgAssignment(int Schema,Guid Recipient,Grant Order,DateTimeOffset PrepareUntilUtc,long Revision);
internal sealed record AwgPair(int Schema,Grant Order,Guid Recipient,byte[] PublicKey);
internal sealed record Enrollment(Guid Node, Guid Registration, string Fingerprint,
    bool Awg, bool Xray, DateTimeOffset AcceptedUtc, Guid Recipient, int Terms, DeliveryKey Delivery, int Schema=1);
internal sealed record ProfileOffer(ProfileStatus Status, Grant? Grant, long EraseThrough,
    long? Pending,long Highest);
internal enum DeviceAction { Join, Offer, Fetch, Staged, Bound, Erased, Rotate, Withdraw }
internal sealed record DeviceRequest(int Schema, Guid Registration, DeviceAction Action,
    Enrollment? Enrollment=null, Method? Protocol=null, Grant? Order=null, Assignment? Slot=null,
    long Through=0, DeliveryKey? Delivery=null);

// Only used by the serialized background worker. The pinned HTTPS origin is the centre.
// Keep the device proof out of URLs, HTTP headers, JSON and the Pilot exchange.
internal interface IAwgRecoveryLink : IProfileLink
{
    ProfileOffer CurrentAwg();
}

internal sealed class ProfileChannel : IAwgRecoveryLink, IDisposable
{
    readonly HttpClient http;
    readonly Guid registration;
    readonly Func<byte[]> readProof;
    readonly Func<bool> enabled;
    readonly CancellationToken cancellation;

    internal ProfileChannel(Uri centre,string pins,Func<CancellationToken,ValueTask<Stream>> connect,
        Guid registration,Func<byte[]> readProof,Func<bool> enabled,CancellationToken cancellation)
    {
        http=new HttpClient(OpaqueBridge.Through(centre,pins,connect))
        {
            BaseAddress=centre, Timeout=TimeSpan.FromSeconds(30), MaxResponseContentBufferSize=65536
        };
        this.registration=registration;
        this.readProof=readProof;
        this.enabled=enabled;
        this.cancellation=cancellation;
    }
    public void Dispose() => http.Dispose();

    byte[] Call(DeviceRequest command) => Send("c6/v1/device",command);

    byte[] Send<T>(string path,T command,bool requireNoContent=false)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!enabled()) throw new InvalidOperationException();
        var json=JsonSerializer.SerializeToUtf8Bytes(command,Wire.Options);
        var body=new byte[32+json.Length];
        var proof=readProof();
        try
        {
            if (proof.Length!=32) throw new InvalidDataException();
            proof.CopyTo(body,0);
            json.CopyTo(body,32);
            using var request=new HttpRequestMessage(HttpMethod.Post,path)
                { Content=new ByteArrayContent(body) };
            request.Content.Headers.ContentType=new("application/octet-stream");
            if (!enabled()) throw new InvalidOperationException();
            using var response=http.SendAsync(request,cancellation).GetAwaiter().GetResult();
            response.EnsureSuccessStatusCode();
            if (requireNoContent && response.StatusCode!=System.Net.HttpStatusCode.NoContent)
                throw new InvalidDataException();
            return response.Content.ReadAsByteArrayAsync(cancellation).GetAwaiter().GetResult();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(proof);
            CryptographicOperations.ZeroMemory(body);
        }
    }

    bool Acknowledge(DeviceRequest command) => Call(command) is [1];
    internal bool Register(Enrollment device) => device.Registration==registration &&
        Acknowledge(new(1,registration,DeviceAction.Join,Enrollment:device));
    internal bool Rotate(DeliveryKey next) => Acknowledge(new(1,registration,DeviceAction.Rotate,Delivery:next));
    internal bool Withdraw() => Acknowledge(new(1,registration,DeviceAction.Withdraw));

    // Neither Config nor the delivery token supplies any part of an assignment.
    internal const string KeyPath="/c6/v2/awg-key";
    internal void PairAwg(AwgAssignment assignment,byte[] publicKey,TimeProvider clock)
    {
        var g=assignment.Order;
        if (assignment.Schema!=2 || assignment.Recipient==Guid.Empty || g.Slot.Registration!=registration ||
            g.Slot.Protocol!=Method.Awg || publicKey.Length!=32 || assignment.PrepareUntilUtc<=clock.GetUtcNow() ||
            assignment.PrepareUntilUtc>=g.UntilUtc) throw new InvalidDataException();
        Send(KeyPath,new AwgPair(2,g,assignment.Recipient,publicKey),requireNoContent:true);
    }

    internal AwgAssignment? AssignedAwg(Guid recipient,TimeProvider clock)
    {
        var bytes=Send("c6/v2/awg-assignment",new AwgInquiry(2,registration,recipient));
        if (bytes.Length==0) return null;
        var a=Wire.Decode<AwgAssignment>(bytes);
        var g=a.Order;
        if (a.Schema!=2 || recipient==Guid.Empty || a.Recipient!=recipient ||
            a.Revision is <1 or >9007199254740991 || g.Slot.Registration!=registration ||
            g.Slot.Protocol!=Method.Awg || g.Slot.Target<=0 || g.Generation is <1 or >9007199254740991 ||
            g.Operation==Guid.Empty || g.UntilUtc.Offset!=TimeSpan.Zero || a.PrepareUntilUtc.Offset!=TimeSpan.Zero ||
            a.PrepareUntilUtc<=clock.GetUtcNow() || a.PrepareUntilUtc>=g.UntilUtc) throw new InvalidDataException();
        return a;
    }
    public byte[] Fetch(Grant order) => Call(new(1,registration,DeviceAction.Fetch,Order:order));
    public bool Staged(Grant order) => Acknowledge(new(1,registration,DeviceAction.Staged,Order:order));
    public bool Bound(Grant order) => Acknowledge(new(1,registration,DeviceAction.Bound,Order:order));
    public bool Erased(Assignment slot,long through) =>
        Acknowledge(new(1,registration,DeviceAction.Erased,Slot:slot,Through:through));

    public ProfileOffer CurrentAwg() => ReadOffer(Method.Awg,null,null);
    internal ProfileOffer CurrentXray() => ReadOffer(Method.Xray,null,null);

    internal ProfileOffer Offer(Method method, int target, ProfileStatus? previous=null) =>
        ReadOffer(method,target,previous);

    ProfileOffer ReadOffer(Method method,int? target,ProfileStatus? previous)
    {
        var offer=Wire.Decode<ProfileOffer>(Call(new(1,registration,DeviceAction.Offer,Protocol:method)));
        var s=offer.Status;
        s.Validate(previous);
        if (s.Protocol!=method || target.HasValue && s.Target!=target || offer.Highest<s.Generation ||
            offer.Highest>9007199254740991 ||
            offer.Pending!=null && offer.Pending!=s.Generation ||
            offer.EraseThrough!=(s.Gate=="revoked"?s.Generation:0) ||
            offer.Grant is { } g && (g.Slot!=new Assignment(registration,s.Target,method) ||
                g.Generation!=s.Generation || g.Operation==Guid.Empty || g.UntilUtc.Offset!=TimeSpan.Zero ||
                s.Server!="enabled" || s.Gate is not ("ready" or "waiting")))
            throw new InvalidDataException();
        return offer;
    }
}
