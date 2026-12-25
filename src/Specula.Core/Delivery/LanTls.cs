using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Specula.Delivery;

// A local DER file pins exactly one server leaf for one LAN address and port.
// Never install it as a Windows trust anchor. No automatic enrolment.
internal static class LanTls
{
    const string ServerAuth = "1.3.6.1.5.5.7.3.1";

    static string PathFor(Uri service, string? folder)
    {
        if (!Participation.IsLocalService(service) || service.Scheme != "https")
            throw new InvalidDataException();
        folder ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Specula-Partner-LAN");
        return Path.Combine(folder,$"{service.Host}-{service.Port}.cer");
    }

    static X509Certificate2? Read(Uri service, string? folder)
    {
        var path = PathFor(service,folder);
        byte[] der;
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length is < 1 or > 16384) throw new InvalidDataException();
            der = new byte[stream.Length];
            stream.ReadExactly(der);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }

        var leaf = X509CertificateLoader.LoadCertificate(der);
        if (!leaf.RawData.AsSpan().SequenceEqual(der) ||
            !leaf.SubjectName.RawData.AsSpan().SequenceEqual(leaf.IssuerName.RawData) ||
            !leaf.MatchesHostname(service.Host,allowWildcards:false,allowCommonName:false) ||
            leaf.Extensions.OfType<X509BasicConstraintsExtension>().Any(x=>x.CertificateAuthority) ||
            !leaf.Extensions.OfType<X509EnhancedKeyUsageExtension>().Any(x=>
                x.EnhancedKeyUsages.Cast<Oid>().Any(oid=>oid.Value==ServerAuth)) ||
            DateTime.UtcNow < leaf.NotBefore.ToUniversalTime() || DateTime.UtcNow >= leaf.NotAfter.ToUniversalTime())
        {
            leaf.Dispose();
            throw new InvalidDataException("Проверьте сертификат центра SPECULA в локальной сети.");
        }
        return leaf;
    }

    static X509ChainPolicy Policy(X509Certificate2 leaf)
    {
        // The self-signed leaf has no issuer, CRL or intermediate certificates.
        var policy = new X509ChainPolicy { TrustMode=X509ChainTrustMode.CustomRootTrust,
            RevocationMode=X509RevocationMode.NoCheck, DisableCertificateDownloads=true };
        policy.ApplicationPolicy.Add(new Oid(ServerAuth));
        policy.CustomTrustStore.Add(leaf);
        return policy;
    }

    internal static bool Server(Uri service, X509Certificate2 server, string? folder=null)
    {
        if (!server.MatchesHostname(service.Host,allowWildcards:false,allowCommonName:false)) return false;
        using var leaf = Read(service,folder);
        if (leaf == null) return server.Verify();
        using var chain = new X509Chain { ChainPolicy=Policy(leaf) };
        return leaf.RawData.AsSpan().SequenceEqual(server.RawData) && chain.Build(server);
    }

    internal static SocketsHttpHandler Handler(Uri service, string? folder=null)
    {
        var leaf = Read(service,folder);
        var handler = new SocketsHttpHandler { AllowAutoRedirect=false, UseCookies=false, UseProxy=false,
            MaxResponseHeadersLength=12, ConnectTimeout=TimeSpan.FromSeconds(10),
            PooledConnectionLifetime=TimeSpan.FromMinutes(5) };
        if (leaf == null) return handler;
        var expected = leaf.GetCertHash(HashAlgorithmName.SHA256);
        handler.SslOptions.CertificateChainPolicy = Policy(leaf);
        handler.SslOptions.RemoteCertificateValidationCallback = (_,peer,_,errors) =>
            errors == SslPolicyErrors.None && peer is not null &&
            CryptographicOperations.FixedTimeEquals(expected,peer.GetCertHash(HashAlgorithmName.SHA256));
        return handler;
    }
}
