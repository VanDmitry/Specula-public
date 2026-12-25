using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

[SupportedOSPlatform("windows")]
internal sealed class RelayRotationLab : IDisposable
{
    readonly List<X509Certificate2> certificates=[];
    internal readonly Guid Centre=Guid.NewGuid();
    internal readonly X509Certificate2 Root;
    readonly string folder;

    internal RelayRotationLab(string folder,X509Certificate2? sharedLabRoot=null)
    {
        this.folder=folder;
        Root=sharedLabRoot??Authority();
    }

    X509Certificate2 Keep(X509Certificate2 cert)
    {
        certificates.Add(cert);
        return cert;
    }

    internal X509Certificate2 Authority()
    {
        using var key=RSA.Create(2048);
        var req=new CertificateRequest($"CN={Guid.NewGuid():N}",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true,false,0,true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign,true));
        return Keep(req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-2),DateTimeOffset.UtcNow.AddHours(1)));
    }

    internal X509Certificate2 Issue(string? client=null,bool wrongName=false,X509Certificate2? issuer=null)
    {
        using var key=RSA.Create(2048);
        var req=new CertificateRequest("CN=synthetic",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        var names=new SubjectAlternativeNameBuilder();
        if (client!=null) names.AddDnsName(client);
        else if (wrongName) names.AddDnsName("wrong.invalid");
        else names.AddIpAddress(IPAddress.Loopback);
        req.CertificateExtensions.Add(names.Build());
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false,false,0,true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature|
            X509KeyUsageFlags.KeyEncipherment,true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection
            {new(client!=null?RelayTls.ClientAuth:RelayTls.ServerAuth)},false));
        using var leaf=req.Create(issuer??Root,DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddMinutes(20),RandomNumberGenerator.GetBytes(16));
        using var full=leaf.CopyWithPrivateKey(key);
        var pfx=full.Export(X509ContentType.Pfx);
        try { return Load(pfx); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    X509Certificate2 Load(byte[] pfx)=>Keep(X509CertificateLoader.LoadPkcs12(pfx,null,
        X509KeyStorageFlags.UserKeySet|X509KeyStorageFlags.Exportable));

    static byte[] Seal(byte[] bytes)=>ProtectedData.Protect(bytes,null,DataProtectionScope.CurrentUser);
    static byte[] Read(byte[] bytes)=>ProtectedData.Unprotect(bytes,null,DataProtectionScope.CurrentUser);

    internal RelayAdmission Book(Relay route,bool server)=>new(
        Path.Combine(folder,$"{route}-{server}.roster"),Centre,route,server,Seal,Read,Root);

    internal X509Certificate2 Client(Relay route,int number)
    {
        var cert=Issue(RelayAdmission.Name(Centre,route,number));
        var pfx=cert.Export(X509ContentType.Pfx);
        try { Checkpoint.Replace(Path.Combine(folder,$"{route}-{number}.dpapi"),Seal(pfx)); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
        return cert;
    }

    internal X509Certificate2 Reload(RelayPermit permit)
    {
        var bytes=Read(File.ReadAllBytes(Path.Combine(folder,$"{permit.Route}-{permit.Generation}.dpapi")));
        try { return Load(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public void Dispose()
    {
        foreach (var cert in certificates) cert.Dispose();
    }

    internal sealed class PathHost : IAsyncDisposable
    {
        readonly TcpListener observers=new(IPAddress.Loopback,0),collectors=new(IPAddress.Loopback,0);
        readonly RelayHost host;
        readonly CancellationTokenSource ending;
        readonly List<Task> running=[];
        internal readonly RelayAdmission Local,Remote;
        internal readonly RelayTransport Public,Private;
        internal readonly RelayTls PublicPins,PrivatePins;
        internal readonly X509Certificate2 Initial;
        internal readonly Uri Origin;
        internal volatile X509Certificate2 Leaf;
        readonly Relay route;
        readonly IPEndPoint target;
        readonly RelayMonitor monitor;

        internal PathHost(RelayRotationLab lab,Relay route,IPEndPoint target,RelayMonitor monitor,CancellationToken cancel,
            X509Certificate2? previousServer=null)
        {
            this.route=route;
            this.target=target;
            this.monitor=monitor;
            ending=CancellationTokenSource.CreateLinkedTokenSource(cancel);
            Local=lab.Book(route,false);
            Remote=lab.Book(route,true);
            if (previousServer==null)
            {
                Initial=lab.Client(route,1);
                Local.Provision(Initial);
                using var publicLeaf=X509CertificateLoader.LoadCertificate(Initial.RawData);
                Remote.Provision(publicLeaf);
            }
            else Initial=lab.Reload(Local.Read().Active);
            Leaf=previousServer??lab.Issue();
            host=new RelayHost(()=>Leaf,Remote);
            observers.Start();
            collectors.Start();
            Origin=new Uri($"https://{observers.LocalEndpoint}");
            var uplink=new Uri($"https://{collectors.LocalEndpoint}");
            PublicPins=new(Origin,Leaf,lab.Root);
            PrivatePins=new(uplink,Leaf,lab.Root);
            Public=new(Origin,tls:PublicPins);
            Private=new(uplink,tls:PrivatePins);
            running.Add(host.Serve(observers,ending.Token));
            running.Add(host.Serve(collectors,ending.Token,collectors:true));
            if (previousServer==null) Start(Link(Local,Initial));
        }

        internal RelayUplink Link(RelayAdmission book,X509Certificate2 cert)=>
            new(Private,book,book.Find(cert)??throw new InvalidDataException(),_=>cert);

        internal void Start(RelayUplink link)=>running.Add(new OutboundCollector(link,
            (stream,ct)=>monitor.Forward(route,stream,target,ct),TimeSpan.FromMilliseconds(150)).Run(ending.Token));

        internal async Task Ready(long generation)
        {
            while (!host.Available || Remote.Read().Active.Generation!=generation || Local.Read().Active.Generation!=generation)
            {
                await Task.Delay(20,ending.Token);
            }
        }

        internal async Task Denied(X509Certificate2 client)
        {
            try
            {
                await using var tls=await Private.Open(ending.Token,client);
                await tls.WriteAsync(new byte[]{3},ending.Token);
                Assert.Equal(0,await tls.ReadAsync(new byte[1],ending.Token));
            }
            catch (Exception ex) when (ex is IOException or AuthenticationException) { }
        }

        public async ValueTask DisposeAsync()
        {
            await ending.CancelAsync();
            try { await Task.WhenAll(running).WaitAsync(TimeSpan.FromSeconds(8)); }
            finally
            {
                observers.Stop();
                collectors.Stop();
                ending.Dispose();
            }
        }
    }
}
