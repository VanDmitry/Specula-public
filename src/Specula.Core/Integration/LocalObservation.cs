using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace Specula;

// D0.1 local permission. Never read a previous generation of a decision.
public static class LocalObservation
{
    private const string Revision = "d01-dns-1";
    private sealed record Permission(string Revision, Guid Node, DateTimeOffset ConsentUtc,
        string Scope, DateTimeOffset ChosenUtc);
    private sealed record Reservation(DateTimeOffset UntilUtc);
    private static string PathFor(RuntimeState home) => home.PathFor("dns-choice");
    private static string Scope(Settings s) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new { Revision, s.Profile, s.Ssh, s.ControlIntervalSeconds,
            s.TimeoutSeconds, s.Mode, s.Parallelism, Name = s.DnsName?.ToLowerInvariant() }, Json.Options)));

    public static void ValidateTargets(Settings settings)
    {
        settings.Validate();
        if (settings.AmneziaWg != null || settings.Xray != null)
            throw new InvalidDataException("Профили новых подключений не поддерживаются в этой сборке.");
        if (settings.Working?.InterfaceIndex != null)
            throw new InvalidDataException("Проверка рабочего подключения не должна подменяться физическим контролем.");
        if (settings.DnsName != null && (settings.Mode != MonitorMode.Normal ||
            settings.ControlIntervalSeconds < ObservationParameters.DnsMinimumSeconds || !settings.DnsName.All(char.IsAscii)))
            throw new InvalidDataException("Для DNS укажите одно имя ASCII, обычный режим и интервал от 180 с.");
    }

    public static void SaveChoice(RuntimeState home, Settings settings, bool accepted)
    {
        if (!accepted)
        {
            Checkpoint.Replace(PathFor(home), "null"u8.ToArray());
            return;
        }
        ValidateTargets(settings);
        var now = DateTimeOffset.UtcNow;
        var id = home.Identity?.NodeId ?? Guid.Empty;
        var decision = home.Consent;
        if (settings.DnsName is null || !RuntimeState.Permitted(decision, id, now))
            throw new InvalidDataException("Нет действующего согласия узла на локальные измерения.");
        var permission = new Permission(Revision, id, decision!.AcceptedAtUtc!.Value, Scope(settings), now);
        Checkpoint.Replace(PathFor(home), JsonSerializer.SerializeToUtf8Bytes(permission, Json.Options));
    }

    public static void Authorize(RuntimeState home, Settings settings)
    {
        ValidateTargets(settings);
        if (settings.DnsName is null) return;
        if (!HasDnsPermission(home,settings))
            throw new InvalidDataException("DNS выключен. Для текущих условий нет подтверждённого разрешения.");
    }

    internal static bool HasDnsPermission(RuntimeState home, Settings settings)
    {
        if (settings.DnsName is null || !File.Exists(home.Config)) return false;
        var local=Settings.Load(home.Config);
        if (local.DnsName!=settings.DnsName || !HasLocalChoice(home,local)) return false;
        // The UI can inspect the local decision while paused. A different
        // profile is accepted only if it is the committed, locally bound one.
        if (local==settings && home.Mode!="running") return true;
        return Delivery.Participation.ForResume(home)==settings;
    }

    internal static bool HasLocalChoice(RuntimeState home, Settings settings)
    {
        if (settings.DnsName is null) return false;
        var now = DateTimeOffset.UtcNow;
        var id = home.Identity?.NodeId ?? Guid.Empty;
        var consent = home.Consent;
        var choice = Checkpoint.Current<Permission>(PathFor(home));
        return RuntimeState.Permitted(consent, id, now) && choice is { Revision: Revision } &&
            choice.Node == id && choice.ConsentUtc == consent!.AcceptedAtUtc &&
            choice.ChosenUtc >= choice.ConsentUtc && choice.ChosenUtc <= now &&
            File.Exists(home.Config) && Settings.Load(home.Config) == settings &&
            (choice.Scope == Scope(settings) || MatchesTransition(home,settings,choice));
    }

    // A transition is local evidence of a verified change of the technical
    // SSH/AWG binding. It is not a DNS permission. Re-read the original choice
    // every time, including cancellation checks inside a pending resolution.
    internal static string TransitionPath(RuntimeState home,Guid slot) =>
        Path.ChangeExtension(home.PathFor("dns-binding-"+slot.ToString("N")),".proof");

    static byte[] TransitionDigest(Settings settings,Permission choice,Delivery.Participation link) =>
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new {
            Domain="specula-dns-binding-1", choice, link.Receiver, link.Terms, link.JoinedUtc,
            link.RegisteredUtc, Destination=Scope(settings)
        },Json.Options));

    static bool MatchesTransition(RuntimeState home,Settings local,Permission choice)
    {
        if (local.Ssh is not { Restricted:true,MetricsSlot:{ } slot }) return false;
        var path=TransitionPath(home,slot);
        if (!File.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) ||
            Delivery.Participation.Load(home) is not { } link || !link.HasConsent(home)) return false;
        using var proof=File.OpenRead(path);
        if (proof.Length!=32) return false;
        Span<byte> digest=stackalloc byte[32];
        proof.ReadExactly(digest);
        return CryptographicOperations.FixedTimeEquals(digest,TransitionDigest(local,choice,link));
    }

    internal static bool IsBindingChange(Settings previous,Settings next)
    {
        if (next.Ssh is not { Restricted:true,MetricsSlot:{ } slot } ||
            slot==Guid.Empty || slot==previous.Ssh?.MetricsSlot) return false;
        if ((next with { Ssh=previous.Ssh,AwgBinding=previous.AwgBinding })==previous) return true;
        if (previous.Ssh is not { Restricted:true, MetricsSlot:not null } ||
            (previous.Ssh with { MetricsSlot=slot })!=next.Ssh) return false;
        // The physical control may only target the already pinned Working service.
        if (next.XrayBinding is { } xray && xray!=Guid.Empty && xray!=previous.XrayBinding)
            return previous.Working!=null && (next with { Ssh=previous.Ssh,XrayBinding=previous.XrayBinding })==previous;
        // Keep any live AWG slot and its expiry, with a separate reference egress.
        if (previous.Direct==null && next.Direct is { InterfaceIndex: >0, SourceAddress:not null,
            ConnectAddress:not null, SocksAddress:null } direct)
            return previous.Working is { ConnectAddress:not null, SocksAddress:null,
                InterfaceIndex:null, SourceAddress:null } working &&
                direct.Url.OriginalString==working.Url.OriginalString &&
                direct.ConnectAddress==working.ConnectAddress && direct.TrustRootPem==working.TrustRootPem &&
                IPAddress.TryParse(direct.SourceAddress,out var source) && !IPAddress.IsLoopback(source) &&
                !source.Equals(IPAddress.Any) && !source.Equals(IPAddress.IPv6Any) &&
                IPAddress.TryParse(direct.ConnectAddress,out var destination) && source.AddressFamily==destination.AddressFamily &&
                IPAddress.TryParse(direct.ExpectedAddress,out var physical) && physical.AddressFamily==destination.AddressFamily &&
                IPAddress.TryParse(working.ExpectedAddress,out var system) && !physical.MapToIPv6().Equals(system.MapToIPv6()) &&
                (next with { Ssh=previous.Ssh,Direct=null })==previous;
        // A first pinned system-path probe can be added to an existing metrics
        // installation. Neither an endpoint replacement nor a proxy migration.
        return previous.Working==null && next.AwgBinding==previous.AwgBinding &&
            next.Working is { ConnectAddress:not null, InterfaceIndex:null, SourceAddress:null, SocksAddress:null } &&
            (next with { Ssh=previous.Ssh,Working=null })==previous;
    }

    internal static byte[]? BindingTransition(RuntimeState home,Settings previous,Settings next)
    {
        if (previous.DnsName==null || !IsBindingChange(previous,next))
            return null;
        ValidateTargets(next);
        var choice=Checkpoint.Current<Permission>(PathFor(home));
        if (choice==null || !HasLocalChoice(home,previous) ||
            Delivery.Participation.Load(home) is not { } link || !link.HasConsent(home) ||
            choice!=Checkpoint.Current<Permission>(PathFor(home))) return null;
        return TransitionDigest(next,choice,link);
    }

    public static async Task<IPAddress[]> ResolveAsync(RuntimeState home, Settings settings, string target,
        CancellationToken token, Func<string,CancellationToken,Task<IPAddress[]>> resolve)
    {
        if (settings.DnsName is null || settings.DnsName != target)
            throw new InvalidDataException("Изменилась цель DNS.");
        var path = home.PathFor("dns-next");
        using var lease = File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Authorize(home, settings);
        var now = DateTimeOffset.UtcNow;
        if (File.Exists(path) && (Checkpoint.Current<Reservation>(path) is not { } last || last.UntilUtc > now))
            throw new InvalidOperationException("Интервал DNS не истёк или резерв повреждён.");
        var reservation = new Reservation(now.AddSeconds(settings.ControlIntervalSeconds));
        Checkpoint.Replace(path, JsonSerializer.SerializeToUtf8Bytes(reservation, Json.Options));
        void Check()
        {
            token.ThrowIfCancellationRequested();
            Authorize(home, settings);
            if (home.Identity is not { } node || !home.CanCollect(node.NodeId))
                throw new InvalidOperationException("Сбор приостановлен.");
        }
        Check();
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pending = resolve(target, stopping.Token);
        try
        {
            while (await Task.WhenAny(pending, Task.Delay(ObservationParameters.DnsConsentPoll, token)) != pending) Check();
            Check();
            return await pending;
        }
        finally { await stopping.CancelAsync(); }
    }
}
