using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Specula.Delivery;

public sealed record Heartbeat(Guid Node, Guid Beat, DateTimeOffset SentUtc, DateTimeOffset? LastMeasurementUtc,
    int AppliedVersion, DateTimeOffset? AppliedUtc, string State)
{
    [JsonIgnore] internal PolicyFault? Fault { get; init; }
}
public sealed record HeartbeatReply(Guid Beat, CentreReceipt? Centre, Guid? Request, Policy? Config)
{
    // Transport metadata only. Wire JSON must remain identical for older observers.
    internal bool SshDetails { get; init; }
    internal bool TimeoutPhase { get; init; }
    internal bool Timing { get; init; }
    internal bool HandshakeTiming { get; init; }
}
public sealed record Station(Heartbeat Last, DateTimeOffset ReceivedUtc, CentreReceipt? Centre, Guid? Request,
    Policy? Config, DateTimeOffset? LastArchiveUtc);
public sealed record ReadBeat(Guid Beat, bool RequestArchive);
public sealed record Target(string Name, string? Address, int Port);

// Only logical targets already provisioned on the observer can be selected. No credential,
// proxy or trust material can be supplied by the publisher.
public sealed record Policy(int Schema, int Version, DateTimeOffset IssuedUtc, int IntervalSeconds,
    int TimeoutSeconds, int Parallelism, int SegmentBytes, int UploadHours, string? Dns,
    Target? Ssh, Target? Direct, Target? Working)
{
    // A previous SSH-only policy must never start a fresh session. Omit false
    // on the wire so existing strict readers can still receive legacy drafts.
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool Awg { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool Xray { get; init; }

    static Target? Web(HttpsTarget? target) => target == null ? null :
        new(target.Url.IdnHost, target.ConnectAddress, target.Url.Port);
    static Target? Metrics(SshTarget? endpoint) => endpoint == null ? null :
        new(endpoint.HostKeyAlias ?? endpoint.Host,
            IPAddress.TryParse(endpoint.Host, out _) ? endpoint.Host : null, endpoint.Port);

    internal static Policy FromLocal(Settings local,int version,DateTimeOffset now,int uploadHours)
    {
        LocalObservation.ValidateTargets(local);
        var proposed=new Policy(1,version,now,local.ControlIntervalSeconds,local.TimeoutSeconds,
            local.Parallelism,local.DailyLogBytes,uploadHours,local.DnsName,Metrics(local.Ssh),
            Web(local.Direct),Web(local.Working)) { Awg=local.AwgBinding.HasValue, Xray=local.XrayBinding.HasValue };
        proposed.Validate(now);
        if ((proposed.Bind(local) with { Configuration=local.Configuration })!=local)
            throw new InvalidDataException("Проверьте состав и режим локального профиля.");
        return proposed;
    }

    public void Validate(DateTimeOffset now)
    {
        if (Schema != 1 || Version <= 0 || IssuedUtc.Offset != TimeSpan.Zero || IssuedUtc <= DateTimeOffset.UnixEpoch ||
            IssuedUtc - now > ContactState.ClockTolerance || IntervalSeconds is < 180 or > 86400 || TimeoutSeconds is < 2 or > 60 ||
            Parallelism is < 1 or > 5 || SegmentBytes is < 10000 or > 250000000 || UploadHours is not (12 or 24) ||
            Awg && (Ssh == null || TimeoutSeconds<15) ||
            Xray && (Working?.Address==null || TimeoutSeconds<15) ||
            Dns != null && (Dns.Length>253 || !Dns.All(char.IsAscii) || Uri.CheckHostName(Dns) != UriHostNameType.Dns))
            throw new InvalidDataException("Параметры вне допустимых границ.");
        foreach (var target in new[]{Ssh,Direct,Working}.OfType<Target>())
            if (string.IsNullOrEmpty(target.Name) || target.Name.Length>253 || !target.Name.All(char.IsAscii) ||
                Uri.CheckHostName(target.Name) == UriHostNameType.Unknown || target.Port is < 1 or > 65535 ||
                target.Address != null && !IPAddress.TryParse(target.Address, out _))
                throw new InvalidDataException("Некорректная цель.");
        if (Direct is { Address: null }) throw new InvalidDataException("Нет адреса прямой проверки.");
    }

    public void CheckNext(Policy? previous, DateTimeOffset now)
    {
        Validate(now);
        if (previous != null && (previous.Version > Version || previous.Version == Version && previous != this))
            throw new InvalidDataException("Конфликт версии.");
    }

    public Settings Bind(Settings local)
    {
        if (Awg && (Ssh==null || local.AwgBinding==null || local.Ssh?.Restricted!=true) ||
            Xray && (Working==null || local.XrayBinding==null) ||
            Ssh != null && Ssh != Metrics(local.Ssh) || Working != null && Working != Web(local.Working) ||
            Direct != null && Direct != Web(local.Direct) || Dns != null && Dns != local.DnsName)
            throw new InvalidDataException("Цель не входит в локальный набор.");
        var next = local with { Mode = MonitorMode.Normal, ControlIntervalSeconds = IntervalSeconds,
            TimeoutSeconds = TimeoutSeconds, Parallelism = Parallelism, DailyLogBytes = SegmentBytes,
            DnsName = Dns, Direct = Direct == null ? null : local.Direct, Working = Working == null ? null : local.Working,
            AwgBinding = Awg ? local.AwgBinding : null,
            XrayBinding = Xray ? local.XrayBinding : null,
            Ssh = Ssh == null ? null : local.Ssh, Configuration = "field-" + Version.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        LocalObservation.ValidateTargets(next);
        return next;
    }
}

public static class Wire
{
    public static readonly JsonSerializerOptions Options = new(Json.Options)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = false, AllowDuplicateProperties = false,
        NumberHandling = JsonNumberHandling.Strict, RespectNullableAnnotations = true, MaxDepth = 12
    };

    public static T Decode<T>(byte[] bytes) where T : class =>
        JsonSerializer.Deserialize<T>(bytes, Options) ?? throw new InvalidDataException();
}
