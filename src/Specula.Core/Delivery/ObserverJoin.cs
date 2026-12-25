using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Specula.Delivery;

// The decision is supplied by the participant's trusted consent adapter.
// Never infer either permission, terms or protocol selection from defaults.
internal sealed record JoinChoice(int Schema,Guid Participant,Guid Application,Guid Recipient,Guid Centre,Guid Node,
    Guid Registration,string Reader,int Terms,DateTimeOffset AcceptedUtc,bool Participation,bool Transfer,
    bool Awg,bool Xray);
internal sealed record JoinRequest(JoinChoice Choice,Enrollment Device);
internal sealed record JoinSubmission(byte[] SignedChoice,byte[] SignedRequest);
internal sealed record JoinRoute(Relay Route,string Origin,string Publisher,string Rescue,string RescueLeaf);
internal sealed record JoinDirectory(Guid Centre,string Service,string CentreLeaf,JoinRoute A,JoinRoute B);
internal sealed record JoinPermit(int Schema,JoinRequest Request,string DirectoryHash,DateTimeOffset UntilUtc);
internal sealed record JoinPackage(JoinDirectory Directory,byte[] Permit);
internal sealed record JoinProbe(int Schema,Guid Application,Guid Registration,Guid Recipient,string DirectoryHash,
    Guid Challenge,DateTimeOffset Deadline);

internal static class ObserverJoin
{
    internal const string Path="/c6/v3/admit";

    internal static string Hash(JoinDirectory directory)=>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(directory,Wire.Options)));

    internal static byte[] Key(string encoded)
    {
        if (encoded is not {Length:124}) throw new InvalidDataException();
        var bytes=Convert.FromBase64String(encoded);
        using var key=ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(bytes,out var read);
        if (read!=bytes.Length || key.ExportParameters(false).Curve.Oid.Value!=ECCurve.NamedCurves.nistP256.Oid.Value ||
            Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())!=encoded) throw new InvalidDataException();
        return bytes;
    }

    internal static JoinChoice Consent(byte[] signed,Guid participant,Guid recipient,byte[] trusted,DateTimeOffset now)
    {
        var c=PinWire.Verify<JoinChoice>(signed,trusted);
        if (!c.Participation || !c.Transfer || c.Schema!=1 || c.Participant==Guid.Empty || c.Participant!=participant ||
            c.Recipient==Guid.Empty || c.Recipient!=recipient || c.Application==Guid.Empty || c.Node==Guid.Empty ||
            c.Centre==Guid.Empty ||
            c.Registration==Guid.Empty || c.Terms<1 || c.AcceptedUtc.Offset!=TimeSpan.Zero ||
            c.AcceptedUtc<=DateTimeOffset.UnixEpoch || c.AcceptedUtc>now || Key(c.Reader).SequenceEqual(trusted))
            throw new UnauthorizedAccessException();
        return c;
    }

    internal static void Match(JoinChoice choice,JoinRequest request)
    {
        var e=request.Device;
        if (request.Choice!=choice || e==null || e.Schema!=1 || e.Registration!=choice.Registration ||
            e.Node!=choice.Node || e.Recipient!=choice.Recipient || e.Terms!=choice.Terms ||
            e.AcceptedUtc!=choice.AcceptedUtc || e.Awg!=choice.Awg || e.Xray!=choice.Xray ||
            e.Fingerprint is not {Length:64} || e.Delivery is not {Version:1,Hash.Length:64} ||
            e.Delivery.Hash==e.Fingerprint) throw new InvalidDataException();
    }

    internal static X509Certificate2 Leaf(string der)
    {
        if (der is not {Length:>0 and <=24000}) throw new InvalidDataException();
        return X509CertificateLoader.LoadCertificate(Convert.FromBase64String(der));
    }

    internal static void Validate(JoinDirectory directory,string reader,string approval)
    {
        if (directory.Centre==Guid.Empty || directory.A is not {Route:Relay.Primary} a ||
            directory.B is not {Route:Relay.Standby} b ||
            new[]{a.RescueLeaf,b.RescueLeaf,directory.CentreLeaf}.Distinct().Count()!=3 ||
            new[]{a.Publisher,b.Publisher,reader,approval}.Distinct().Count()!=4) throw new InvalidDataException();
        static Uri Origin(string address)
        {
            var uri=new Uri(address,UriKind.Absolute);
            if (uri.AbsoluteUri!=address || uri.Scheme!="https" || uri.AbsolutePath!="/" ||
                uri.UserInfo!="" || uri.Fragment!="" || uri.Query!="") throw new InvalidDataException();
            return uri;
        }
        var service=Origin(directory.Service);
        using var inner=Leaf(directory.CentreLeaf);
        if (!Participation.IsLocalService(service) || !inner.MatchesHostname(service.Host,false,false) ||
            new[]{service,Origin(a.Origin),Origin(b.Origin),Origin(a.Rescue),Origin(b.Rescue)}.Distinct().Count()!=5)
            throw new InvalidDataException();
        foreach (var route in new[]{a,b})
        {
            Key(route.Publisher);
            var publicOrigin=Origin(route.Origin);
            var rescue=Origin(route.Rescue);
            if (!publicOrigin.IsLoopback && publicOrigin!=(route.Route==Relay.Primary?
                RelayTransport.Primary:RelayTransport.Standby) || publicOrigin.IdnHost!=rescue.IdnHost)
                throw new InvalidDataException();
            using var cert=Leaf(route.RescueLeaf);
            if (!cert.MatchesHostname(rescue.IdnHost,false,false)) throw new InvalidDataException();
            RelayTransport.Recovery(route.Route,rescue,new RelayTls(rescue,cert));
        }
    }

    internal static JoinPermit Verify(JoinPackage package,JoinRequest expected,byte[] approval)
    {
        var permit=PinWire.Verify<JoinPermit>(package.Permit,approval);
        if (permit.Schema!=1 || permit.Request!=expected || package.Directory.Centre!=expected.Choice.Centre ||
            permit.DirectoryHash!=Hash(package.Directory) ||
            permit.UntilUtc.Offset!=TimeSpan.Zero || permit.UntilUtc<=expected.Choice.AcceptedUtc)
            throw new InvalidDataException();
        Validate(package.Directory,expected.Choice.Reader,Convert.ToBase64String(approval));
        return permit;
    }
}
