using System.Text.Json;

namespace Specula.Delivery;

// A local-only decision never authorizes delivery. The participant separately binds
// this node, these terms and this recipient while the writer is stopped.
internal sealed record Participation(Guid Node, Uri Receiver, DateTimeOffset RegisteredUtc,
    DateTimeOffset ConsentUtc, DateTimeOffset JoinedUtc, string Terms, string ProtectedToken)
{
    internal const string Revision = "pilot-field-1";

    // Numeric LAN endpoint only. TLS still verifies the address in the certificate.
    internal static bool IsLocalService(Uri service) =>
        System.Net.IPAddress.TryParse(service.Host,out var ip) && ip.GetAddressBytes() is
            [10,_,_,_] or [172,>=16 and <=31,_,_] or [192,168,_,_] or [127,0,0,1];

    internal static Participation? Load(RuntimeState home)
    {
        if (!File.Exists(home.PathFor("participation"))) return null;
        var link = Checkpoint.Current<Participation>(home.PathFor("participation"));
        if (link == null || link.Node == Guid.Empty || link.Node != home.Identity?.NodeId ||
            link.Terms != Revision || link.Receiver is not { IsAbsoluteUri:true, Scheme:"https", UserInfo:"",
                AbsolutePath:"/", Query:"", Fragment:"" } || !IsLocalService(link.Receiver) || link.RegisteredUtc > link.JoinedUtc ||
            link.JoinedUtc < link.ConsentUtc || link.ProtectedToken is not { Length: >0 and <8192 })
            throw new InvalidDataException("Проверьте регистрацию участника.");
        return link;
    }

    // Pausing stops delivery, but does not invalidate the participant's decision.
    internal bool HasConsent(RuntimeState home)
    {
        var decision = home.Consent;
        var now = DateTimeOffset.UtcNow;
        return Terms == Revision && RuntimeState.Permitted(decision,Node,now)
            && decision!.AcceptedAtUtc == ConsentUtc && JoinedUtc <= now && Load(home) == this;
    }

    internal bool Allowed(RuntimeState home) => home.Mode == "running" && HasConsent(home);

    internal static Participation? Active(RuntimeState home)
    {
        var link = Load(home);
        return link != null && link.Allowed(home) ? link : null;
    }

    internal static Settings Effective(RuntimeState home)
    {
        var local=RuntimeState.ReadConfig(home.Config);
        return Active(home) is { } link ? new PolicyFile(home,link.Node).Effective(local) : local;
    }

    // At resume time the writer is still paused, so Active() cannot select
    // the policy which will actually run. Never resume or grant consent here.
    internal static Settings ForResume(RuntimeState home)
    {
        var local=RuntimeState.ReadConfig(home.Config);
        return Load(home) is { } link && link.HasConsent(home)
            ? new PolicyFile(home,link.Node).Effective(local) : local;
    }

    internal ContactClock Clock(RuntimeState home) => new(home,Node,RegisteredUtc);

    internal static void Record(RuntimeState home, Uri service, string protectedToken, Participation? replacing = null)
    {
        var now=DateTimeOffset.UtcNow;
        var decision=home.Consent;
        Guid id=home.Identity?.NodeId ?? Guid.Empty;
        if (home.Mode == "running" || ObservationControl.HasLease(home) || !RuntimeState.Permitted(decision,id,now)
            || service is not { IsAbsoluteUri:true, Scheme:"https", UserInfo:"", AbsolutePath:"/", Query:"", Fragment:"" }
            || !IsLocalService(service) || protectedToken.Length is 0 or > 8192) throw new InvalidDataException();
        var previous=Load(home);
        if (replacing != null && (previous != replacing || !replacing.HasConsent(home) ||
            decision!.AcceptedAtUtc != replacing.ConsentUtc))
            throw new InvalidOperationException("Решение участника изменилось. Откройте настройки заново.");
        if (previous != null && previous.Receiver != service)
            throw new InvalidOperationException("Смена центра требует отдельной миграции истории.");
        var local=RuntimeState.ReadConfig(home.Config);
        if (local.Network!="local" || local.Server!="default") throw new InvalidDataException("Нужны обезличенные метки профиля.");
        var record=new Participation(id,service,previous?.RegisteredUtc ?? now,decision!.AcceptedAtUtc!.Value,
            Revision == previous?.Terms && decision.AcceptedAtUtc == previous.ConsentUtc ? previous.JoinedUtc : now,
            Revision,protectedToken);
        Checkpoint.Replace(home.PathFor("participation"),JsonSerializer.SerializeToUtf8Bytes(record,Json.Options));
    }
}

internal sealed record Answer(Guid Node, DateTimeOffset Anchor, ContactChoice Choice);
internal sealed record ContactEvent(Guid Node, DateTimeOffset Utc, string Code);
