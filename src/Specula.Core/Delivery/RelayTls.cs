using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Specula.Delivery;

// The inventory is scoped to one origin. During a scheduled handover admit
// exactly the two approved leaves, still requiring a valid chain and SAN.
internal sealed class RelayTls
{
    internal const string ServerAuth="1.3.6.1.5.5.7.3.1",ClientAuth="1.3.6.1.5.5.7.3.2";
    readonly Uri origin;
    readonly X509Certificate2? labRoot;
    readonly RelayPinBook? managed;
    readonly Lock gate=new();
    string active;
    string? next;
    bool verified;

    internal RelayTls(RelayPinBook managed,X509Certificate2? labRoot=null)
    {
        origin=managed.Origin;
        if (labRoot!=null && !origin.IsLoopback) throw new InvalidDataException();
        this.managed=managed;
        this.labRoot=labRoot;
        active="";
    }

    internal RelayTls(Uri origin,X509Certificate2 leaf,X509Certificate2? labRoot=null)
    {
        if (origin.Scheme!="https" || origin.AbsolutePath!="/" || origin.Query!="" || origin.Fragment!="" ||
            origin.UserInfo!="" || labRoot!=null && !origin.IsLoopback) throw new InvalidDataException();
        this.origin=origin;
        this.labRoot=labRoot;
        active=Fingerprint(leaf);
    }

    internal static string Fingerprint(X509Certificate certificate)=>certificate.GetCertHashString(HashAlgorithmName.SHA256);
    internal bool BootstrapFor(Uri target)=>managed==null && origin==target;

    internal static X509ChainPolicy Policy(string usage,X509Certificate2? labRoot)
    {
        var policy=new X509ChainPolicy();
        policy.ApplicationPolicy.Add(new Oid(usage));
        if (labRoot!=null)
        {
            // The synthetic loopback CA publishes neither AIA nor CRLs.
            policy.TrustMode=X509ChainTrustMode.CustomRootTrust;
            policy.CustomTrustStore.Add(labRoot);
            policy.RevocationMode=X509RevocationMode.NoCheck;
            policy.DisableCertificateDownloads=true;
        }
        return policy;
    }

    internal void Stage(X509Certificate2 leaf)
    {
        if (managed!=null) throw new InvalidOperationException();
        string pin=Fingerprint(leaf);
        lock(gate)
        {
            if (pin==active || next!=null && next!=pin) throw new InvalidDataException();
            next=pin;
        }
    }

    internal void Authenticated(X509Certificate peer)
    {
        var pin=Fingerprint(peer);
        if (managed!=null)
        {
            if (!managed.Allows(pin,true)) throw new InvalidDataException();
            return;
        }
        lock(gate)
        {
            if (next==pin) verified=true;
            else if (active!=pin) throw new InvalidDataException();
        }
    }

    internal void Cancel(X509Certificate2 expected)
    {
        if (managed!=null) throw new InvalidOperationException();
        lock(gate)
        {
            if (next!=Fingerprint(expected)) throw new InvalidDataException();
            next=null;
            verified=false;
        }
    }

    internal void Complete(X509Certificate2 expected)
    {
        if (managed!=null) throw new InvalidOperationException();
        string pin=Fingerprint(expected);
        lock(gate)
        {
            if (next!=pin || !verified) throw new InvalidDataException();
            active=pin;
            next=null;
            verified=false;
        }
    }

    internal SslClientAuthenticationOptions Options(Uri target,X509Certificate2? client)
    {
        if (origin!=target) throw new InvalidDataException();
        var options=new SslClientAuthenticationOptions
        {
            TargetHost=origin.IdnHost,
            CertificateChainPolicy=Policy(ServerAuth,labRoot),
            RemoteCertificateValidationCallback=(_,peer,_,errors)=>
            {
                if (errors!=SslPolicyErrors.None || peer is not X509Certificate2 leaf ||
                    !leaf.MatchesHostname(origin.IdnHost,allowWildcards:false,allowCommonName:false)) return false;
                string pin=Fingerprint(leaf);
                if (managed!=null) return managed.Allows(pin,false);
                lock(gate) return active==pin || next==pin;
            }
        };
        if (client!=null)
        {
            if (!client.HasPrivateKey) throw new InvalidDataException();
            options.ClientCertificates=new X509CertificateCollection{client};
            options.LocalCertificateSelectionCallback=(_,_,_,_,_)=>client;
        }
        return options;
    }
}
