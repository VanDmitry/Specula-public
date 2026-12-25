using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Specula.Delivery;

internal sealed partial class Exchange : IExchange, IDisposable
{
    readonly HttpClient http;
    readonly Guid node;
    readonly Func<bool> enabled;
    readonly Func<string> token;
    internal Func<(DateTimeOffset? Failure,DateTimeOffset? Attempt)>? Incident { get; set; }
    internal bool ProfilesEnabled { get; init; }
    internal long? ProfileRevision { get; private set; }
    internal Func<DateTimeOffset,UpdateStatus>? BuildStatus { get; set; }

    public Exchange(Uri service, Guid node, Func<bool> enabled, Func<string> token)
        : this(service,node,enabled,token,LanTls.Handler(service)) { }

    internal Exchange(Uri service, Guid node, Func<bool> enabled, Func<string> token, HttpMessageHandler handler)
    {
        if (!Participation.IsLocalService(service) || service.Scheme != Uri.UriSchemeHttps || service.UserInfo != "" || service.Query != "" ||
            service.Fragment != "" || service.AbsolutePath != "/" || node == Guid.Empty)
            throw new InvalidDataException();
        this.node = node;
        this.enabled = enabled;
        this.token = token;
        http = new HttpClient(handler) { BaseAddress = service, Timeout = TimeSpan.FromSeconds(60),
            MaxResponseContentBufferSize = 32768 };
    }

    async Task<(T Reply,bool Fresh,bool Details,bool Phase,bool Timing,bool Handshake)> Send<T>(HttpRequestMessage request, CancellationToken ct,
        Guid? beat=null) where T : class
    {
        if (!enabled()) throw new InvalidOperationException("Передача отключена.");
        ct.ThrowIfCancellationRequested();
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token());
        if (Incident?.Invoke() is { Failure:{ } failure, Attempt:{ } attempt })
        {
            request.Headers.Add("X-Specula-Failure",failure.ToString("O",System.Globalization.CultureInfo.InvariantCulture));
            request.Headers.Add("X-Specula-Attempt",attempt.ToString("O",System.Globalization.CultureInfo.InvariantCulture));
        }
        if (!enabled()) throw new InvalidOperationException("Передача отключена.");
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        bool fresh=beat is { } id && id!=Guid.Empty &&
            response.Headers.TryGetValues(FieldArchive.CapabilityHeader,out var values) &&
            values.SequenceEqual([FieldArchive.FreshCapability(id)],StringComparer.Ordinal);
        var decoded=Wire.Decode<T>(await response.Content.ReadAsByteArrayAsync(ct));
        bool details=fresh && beat is { } stamp &&
            response.Headers.TryGetValues(FieldArchive.SshHeader,out var ssh) &&
            ssh.SequenceEqual([FieldArchive.SshCapability(stamp)],StringComparer.Ordinal);
        if (ProfilesEnabled && beat is { } sent && decoded is HeartbeatReply reply &&
            reply.Beat==sent && reply.Centre?.Beat==sent && reply.Centre.Node==node &&
            response.Headers.TryGetValues("X-Specula-Profiles",out var notices) &&
            notices.ToArray() is [var notice] && long.TryParse(notice,System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,out var revision) &&
            revision is >0 and <=9007199254740991) ProfileRevision=revision;
        bool phase=fresh && beat is { } current &&
            response.Headers.TryGetValues(FieldArchive.PhaseHeader,out var phases) &&
            phases.SequenceEqual([FieldArchive.PhaseCapability(current)],StringComparer.Ordinal);
        bool timing=fresh && beat is { } timingId &&
            response.Headers.TryGetValues(FieldArchive.TimingHeader,out var times) &&
            times.SequenceEqual([FieldArchive.TimingCapability(timingId)],StringComparer.Ordinal);
        bool handshake=timing && beat is { } h &&
            response.Headers.TryGetValues(FieldArchive.HandshakeHeader,out var stamps) &&
            stamps.SequenceEqual([FieldArchive.HandshakeCapability(h)],StringComparer.Ordinal);
        return (decoded,fresh,details,phase,timing,handshake);
    }

    public async Task<HeartbeatReply> Beat(Heartbeat message, CancellationToken ct) =>
        (await BeatWithCapabilities(message,ct)).Reply;

    public async Task<(HeartbeatReply Reply,bool Fresh)> BeatWithCapabilities(Heartbeat message,CancellationToken ct)
    {
        ProfileRevision=null;
        if (message.Node != node) throw new InvalidDataException();
        using var request = new HttpRequestMessage(HttpMethod.Post,$"v1/{node:D}/beat")
        {
            Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(message, Wire.Options))
        };
        request.Content.Headers.ContentType = new("application/json");
        if (message.Fault is {Valid:true} fault)
            request.Headers.Add(PolicyFault.Header,Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(fault,Wire.Options)));
        if (ProfilesEnabled) request.Headers.Add("X-Specula-Profiles","1");
        if (BuildStatus?.Invoke(message.SentUtc) is { } build && build.Valid(message.SentUtc))
            request.Headers.Add(UpdateStatus.Header,build.Encode());
        var (reply,fresh,details,phase,timing,handshake) = await Send<HeartbeatReply>(request,ct,message.Beat);
        if (reply.Beat!=message.Beat) throw new InvalidDataException();
        bool matched=fresh && reply.Centre?.Beat==message.Beat && reply.Centre.Node==node;
        return (reply with { SshDetails=matched && details, TimeoutPhase=matched && phase, Timing=matched && timing,
            HandshakeTiming=matched && handshake },matched);
    }

    public async Task<StorageReceipt> Push(Upload upload, CancellationToken ct)
    {
        if (upload.Node != node || upload.Part.Length != 64 || !upload.Part.All(char.IsAsciiHexDigit) ||
            upload.Sha256 != FieldArchive.Digest(upload.Body)) throw new InvalidDataException();
        FieldArchive.Verify(upload.Body,node);
        using var request = new HttpRequestMessage(HttpMethod.Put,$"v1/{node:D}/archive/{upload.Part}")
        {
            Content = new ByteArrayContent(upload.Body)
        };
        request.Headers.Add("X-Specula-SHA256",upload.Sha256);
        request.Content.Headers.ContentType = new("application/gzip");
        var (ack,_,_,_,_,_) = await Send<StorageReceipt>(request,ct);
        return ack == new StorageReceipt(node,upload.Part,upload.Sha256) ? ack : throw new InvalidDataException();
    }

    public void Dispose() => http.Dispose();
}
