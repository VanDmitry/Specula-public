using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver;

internal sealed record RelayPermit(Guid Centre,Relay Route,long Generation,string Leaf,string PublicKey);
internal sealed record RelayRoster(RelayPermit Active,RelayPermit? Staged);

// One local inventory writer on each side. The private key never goes into
// this book. Only trusted local provisioning can authorize a successor.
internal sealed class RelayAdmission
{
    readonly Lock gate=new();
    readonly string file;
    readonly Guid centre;
    readonly Relay route;
    readonly bool server;
    readonly X509Certificate2? labRoot;
    readonly X509Certificate2? collectorAuthority;
    readonly RelayRoster? fixedRoster;
    readonly Func<byte[],byte[]> protect,unprotect;

    // The unprivileged service has a single approved, immutable credential
    // generation. Switching software cannot restore an older admission book.
    internal RelayAdmission(Guid centre,Relay route,long generation,X509Certificate2 peer,X509Certificate2 authority)
        :this(string.Empty,centre,route,true,_=>throw new InvalidOperationException(),
            _=>throw new InvalidOperationException())
    {
        collectorAuthority=authority;
        fixedRoster=new(Permit(peer,generation),null);
    }
    sealed record Book(int Schema,bool Server,RelayRoster Roster);

    internal RelayAdmission(string file,Guid centre,Relay route,bool server,
        Func<byte[],byte[]> protect,Func<byte[],byte[]> unprotect,X509Certificate2? loopbackRoot=null)
    {
        if (centre==Guid.Empty || !Enum.IsDefined(route)) throw new InvalidDataException();
        this.file=file;
        this.centre=centre;
        this.route=route;
        this.server=server;
        this.protect=protect;
        this.unprotect=unprotect;
        labRoot=loopbackRoot;
    }

    internal static string Name(Guid centre,Relay route,long generation)=>
        FormattableString.Invariant($"g{generation}.r{(int)route}.{centre:N}.collector.invalid");

    void Save(RelayRoster roster)=>Checkpoint.Replace(file,protect(
        JsonSerializer.SerializeToUtf8Bytes(new Book(1,server,roster),Wire.Options)));

    internal RelayRoster Read()
    {
        if (fixedRoster!=null) return fixedRoster;
        lock(gate)
        {
            // A reopened book can commit a rotation while an older uplink
            // checks its generation. Read one immutable file across replacement.
            using var input=File.Open(file,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
            if(input.Length is <1 or >1048576) throw new InvalidDataException();
            var bytes=new byte[input.Length];
            input.ReadExactly(bytes);
            var book=Wire.Decode<Book>(unprotect(bytes));
            static bool Digest(string s)=>s.Length==64 && s.All(char.IsAsciiHexDigit);
            bool Valid(RelayPermit p)=>p.Centre==centre && p.Route==route &&
                p.Generation is >0 and <=9007199254740991 && Digest(p.Leaf) && Digest(p.PublicKey);
            if (book.Schema!=1 || book.Server!=server || book.Roster?.Active is not { } active || !Valid(active) ||
                book.Roster.Staged is { } staged && (!Valid(staged) || staged.Generation!=active.Generation+1 ||
                    staged.Leaf==active.Leaf || staged.PublicKey==active.PublicKey)) throw new InvalidDataException();
            return book.Roster;
        }
    }

    RelayPermit Permit(X509Certificate2 certificate,long generation)
    {
        if (generation is <=0 or >9007199254740991 || server && certificate.HasPrivateKey ||
            certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>()
                .SelectMany(x=>x.EnumerateDnsNames()).Count()!=1 ||
            !certificate.MatchesHostname(Name(centre,route,generation),allowWildcards:false,allowCommonName:false) ||
            certificate.Extensions.OfType<X509BasicConstraintsExtension>().Any(e=>e.CertificateAuthority) ||
            !certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().Any(e=>
                e.EnhancedKeyUsages.Cast<Oid>().Any(x=>x.Value==RelayTls.ClientAuth)))
            throw new InvalidDataException();
        using var chain=new X509Chain {ChainPolicy=RelayTls.Policy(RelayTls.ClientAuth,collectorAuthority??labRoot)};
        if (!chain.Build(certificate)) throw new InvalidDataException();
        return new(centre,route,generation,RelayTls.Fingerprint(certificate),
            Convert.ToHexString(SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo())));
    }

    internal void Provision(X509Certificate2 initial)
    {
        lock(gate)
        {
            if (File.Exists(file)) throw new InvalidDataException();
            Save(new(Permit(initial,1),null));
        }
    }

    internal void Stage(X509Certificate2 approved,long generation)
    {
        var next=Permit(approved,generation);
        lock(gate)
        {
            var roster=Read();
            if (roster.Active==next || roster.Staged==next) return;
            if (generation!=roster.Active.Generation+1 || roster.Staged!=null ||
                next.Leaf==roster.Active.Leaf || next.PublicKey==roster.Active.PublicKey)
                throw new InvalidDataException();
            Save(roster with {Staged=next});
        }
    }

    // Cancel at the relay first. Its handoff and this operation serialize
    // on gate. Once committed, only a new generation may replace it.
    internal void CancelStage(RelayPermit expected)
    {
        lock(gate)
        {
            var roster=Read();
            if (roster.Staged!=expected) throw new InvalidDataException();
            Save(roster with {Staged=null});
        }
    }

    internal RelayPermit? Find(X509Certificate cert)=>Find(RelayTls.Fingerprint(cert));

    RelayPermit? Find(string leaf)
    {
        var roster=Read();
        return leaf==roster.Active.Leaf?roster.Active:leaf==roster.Staged?.Leaf?roster.Staged:null;
    }

    internal bool Enabled(RelayPermit permit)
    {
        var roster=Read();
        return !server && (roster.Active==permit || roster.Staged==permit);
    }

    internal void Confirm(RelayPermit accepted)
    {
        lock(gate)
        {
            var roster=Read();
            if (accepted==roster.Active) return;
            if (accepted!=roster.Staged) throw new InvalidDataException();
            Save(new(accepted,null));
        }
    }

    internal SslServerAuthenticationOptions Server(X509Certificate2 certificate,bool loopback)
    {
        if (!server || labRoot!=null && !loopback) throw new InvalidDataException();
        return new()
        {
            ServerCertificate=certificate,ClientCertificateRequired=true,
            AllowTlsResume=false,AllowRenegotiation=false,
            CertificateChainPolicy=RelayTls.Policy(RelayTls.ClientAuth,collectorAuthority??labRoot),
            RemoteCertificateValidationCallback=(_,peer,_,errors)=>
                errors==SslPolicyErrors.None && peer!=null && Find(peer)!=null
        };
    }
}

// Each worker owns a single generation. A retired worker stops dialing but
// keeps forwarding its already paired streams until they drain.
internal sealed class RelayUplink(RelayTransport transport,RelayAdmission local,RelayPermit permit,
    Func<RelayPermit,X509Certificate2> resolve)
{
    internal bool Enabled()=>local.Enabled(permit);
    readonly TaskCompletionSource attached=new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task FirstAttachment=>attached.Task;

    async Task<SslStream> Open(byte action,CancellationToken cancel,Action? connected=null)
    {
        if (!Enabled()) throw new IOException();
        var certificate=resolve(permit);
        if (RelayTls.Fingerprint(certificate)!=permit.Leaf) throw new InvalidDataException();
        var tls=await transport.Open(cancel,certificate,connected);
        try
        {
            await tls.WriteAsync(new byte[]{action},cancel);
            return tls;
        }
        catch { await tls.DisposeAsync(); throw; }
    }

    static async Task<bool> Active(SslStream tls,CancellationToken cancel)
    {
        byte[] response=new byte[1];
        await tls.ReadExactlyAsync(response,cancel);
        return response[0] switch { 5=>true,4=>false,_=>throw new IOException() };
    }

    // At restart probe the staged credential first. A missing response does
    // not authorize creating another generation or reverting the relay.
    internal async Task<bool> Reconcile(CancellationToken cancel)
    {
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        await using var tls=await Open(3,limit.Token);
        if (!await Active(tls,limit.Token)) return false;
        local.Confirm(permit);
        return true;
    }

    internal async Task<SslStream> Attach(CancellationToken cancel,Action? connected=null)
    {
        var tls=await Open(4,cancel,connected);
        try
        {
            if (!await Active(tls,cancel)) throw new IOException();
            local.Confirm(permit);
            attached.TrySetResult();
            return tls;
        }
        catch { await tls.DisposeAsync(); throw; }
    }
}
