using System.Security.Cryptography;
using System.Text.Json;

namespace Specula.Delivery;

// The inventory authorizes the first two public keys. Neither relay can enroll
// a peer. A change identifier names one immutable successor of the current pair.
internal sealed record StopPair(Guid Epoch,Guid Recipient,long Generation,Guid Change,string Centre,string Owner);
internal sealed record StopChange(int Schema,StopPair Pair,bool Prepare,Guid Challenge,DateTimeOffset Deadline);
internal sealed record StopReceipt(StopChange Request,string Owner);
internal sealed record StopAttempt(StopChange Request,byte[] Body);

internal sealed class StopIdentity
{
    internal const string Path="/c6/v3/stop", Keys="/c6/v3/stop-keys";
    sealed record Entry(StopPair Pair,byte[] Sealed);
    sealed record Book(int Schema,Guid Epoch,Guid Recipient,bool Owner,Entry? Active,Entry? Pending,bool Revoked,
        DateTimeOffset ConfirmedUtc);
    readonly string file,anchor;
    readonly Func<byte[],byte[]> protect,unprotect;
    internal Guid Epoch { get; }
    readonly Guid recipient;
    readonly bool owner;

    internal StopIdentity(string file,string anchor,Guid epoch,Guid recipient,bool owner,
        Func<byte[],byte[]> protect,Func<byte[],byte[]> unprotect)
    {
        if (epoch==Guid.Empty || recipient==Guid.Empty ||
            string.Equals(System.IO.Path.GetFullPath(file),System.IO.Path.GetFullPath(anchor),StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        this.file=file;
        this.anchor=anchor;
        Epoch=epoch;
        this.recipient=recipient;
        this.owner=owner;
        this.protect=protect;
        this.unprotect=unprotect;
    }

    // Single writer per vault. Reopen on every operation, including the reply
    // of an in-flight call. A split write or one-sided restore fails closed.
    FileStream Lease()=>File.Open(file+".lock",FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);

    Book Load()
    {
        var bytes=File.ReadAllBytes(file);
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes),unprotect(File.ReadAllBytes(anchor))))
            throw new InvalidDataException();
        var plain=unprotect(bytes);
        try
        {
            var b=Wire.Decode<Book>(plain);
            if (b.Schema!=3 || b.Epoch!=Epoch || b.Recipient!=recipient || b.Owner!=owner || b.Revoked ||
                b.Active==null && b.Pending==null) throw new InvalidDataException();
            return b;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    void Save(Book b)
    {
        var plain=JsonSerializer.SerializeToUtf8Bytes(b,Wire.Options);
        try
        {
            var bytes=protect(plain);
            Checkpoint.Replace(file,bytes);
            Checkpoint.Replace(anchor,protect(SHA256.HashData(bytes)));
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    Entry Generate(StopPair pair)
    {
        using var key=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pin=Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        var secret=key.ExportPkcs8PrivateKey();
        try { return new(owner?pair with {Owner=pin}:pair with {Centre=pin},protect(secret)); }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    static ECDsa Public(string pin)
    {
        if (pin.Length!=124) throw new InvalidDataException();
        var key=ECDsa.Create();
        try
        {
            var bytes=Convert.FromBase64String(pin);
            key.ImportSubjectPublicKeyInfo(bytes,out var read);
            if (read!=bytes.Length || key.ExportParameters(false).Curve.Oid.Value!=ECCurve.NamedCurves.nistP256.Oid.Value ||
                Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())!=pin) throw new InvalidDataException();
            return key;
        }
        catch { key.Dispose(); throw; }
    }

    byte[] Sign(Entry entry,byte[] data)
    {
        using var key=ECDsa.Create();
        var secret=unprotect(entry.Sealed);
        try
        {
            key.ImportPkcs8PrivateKey(secret,out var read);
            if (read!=secret.Length || Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())!=
                (owner?entry.Pair.Owner:entry.Pair.Centre)) throw new InvalidDataException();
            return key.SignData(data,HashAlgorithmName.SHA256);
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    byte[] Pack<T>(T message,Entry key,Entry? previous=null)
    {
        var body=JsonSerializer.SerializeToUtf8Bytes(message,Wire.Options);
        if (body.Length>StopWire.Limit-128) throw new InvalidDataException();
        byte[] first=previous==null?[]:Sign(previous,body);
        return [..first,..Sign(key,body),..body];
    }

    static void Verify(byte[] data,string pin,int offset=0,int start=64)
    {
        using var key=Public(pin);
        if (data.Length<=start || data.Length>StopWire.Limit ||
            !key.VerifyData(data.AsSpan(start),data.AsSpan(offset,64),HashAlgorithmName.SHA256))
            throw new InvalidDataException();
    }

    // Only the trusted local provisioning adapter may call these operations.
    internal string Create()
    {
        using var lease=Lease();
        if (File.Exists(file) || File.Exists(anchor)) throw new InvalidDataException();
        var entry=Generate(new(Epoch,recipient,1,Epoch,"",""));
        Save(new(3,Epoch,recipient,owner,null,entry,false,default));
        return owner?entry.Pair.Owner:entry.Pair.Centre;
    }

    internal string EnrollmentPin()
    {
        using var lease=Lease();
        var b=Load();
        if (b.Active!=null || b.Pending is not {Pair:var pair}) throw new InvalidDataException();
        return owner?pair.Owner:pair.Centre;
    }

    internal void Pin(string peer)
    {
        using var lease=Lease();
        var b=Load();
        if (b.Active!=null || b.Pending is not { } entry) throw new InvalidDataException();
        using var validated=Public(peer);
        var pair=entry.Pair;
        if (peer==(owner?pair.Centre:pair.Owner)) return;
        if ((owner?pair.Centre:pair.Owner)!="" || peer==(owner?pair.Owner:pair.Centre)) throw new InvalidDataException();
        pair=owner?pair with {Centre=peer}:pair with {Owner=peer};
        Save(b with {Pending=entry with {Pair=pair}});
    }

    internal void Revoke()
    {
        using var lease=Lease();
        var b=Load();
        Save(b with {Active=null,Pending=null,Revoked=true});
    }

    internal StopPair? Current()
    {
        using var lease=Lease();
        return Load().Active?.Pair;
    }

    // Called at startup and on the service timer. A policy change never
    // discards pending work or extends the age by re-confirming the same pair.
    internal void Schedule(DateTimeOffset now,TimeSpan interval)
    {
        using var lease=Lease();
        var b=Load();
        if (owner || now.Offset!=TimeSpan.Zero || interval<=TimeSpan.Zero || now<b.ConfirmedUtc)
            throw new InvalidDataException();
        if (b.Pending==null && b.Active!=null && now-b.ConfirmedUtc>=interval)
            Begin(b,checked(b.Active.Pair.Generation+1),Guid.NewGuid());
    }

    // Retrying the same local operator decision must not mint another pair.
    internal void Begin(long generation,Guid change)
    {
        using var lease=Lease();
        Begin(Load(),generation,change);
    }

    void Begin(Book b,long generation,Guid change)
    {
        if (owner || change==Guid.Empty || change==Epoch || b.Active is not {Pair:var pair})
            throw new InvalidDataException();
        if (pair.Generation==generation && pair.Change==change) return;
        if (generation!=pair.Generation+1) throw new InvalidDataException();
        if (b.Pending!=null)
        {
            if (b.Pending.Pair.Change!=change) throw new InvalidDataException();
            return;
        }
        if (pair.Change==change) throw new InvalidDataException();
        Save(b with {Pending=Generate(new(Epoch,recipient,checked(pair.Generation+1),change,"",""))});
    }

    internal StopAttempt Start(DateTimeOffset deadline)
    {
        using var lease=Lease();
        var b=Load();
        if (owner || (b.Pending??b.Active) is not { } next) throw new InvalidDataException();
        bool prepare=next.Pair.Owner=="";
        if (prepare && b.Active==null) throw new InvalidDataException();
        var q=new StopChange(3,next.Pair,prepare,Guid.NewGuid(),deadline);
        return new(q,[(byte)(prepare?1:0),..Pack(q,next,prepare?b.Active:null)]);
    }

    internal byte[] Respond(byte[] data,DateTimeOffset now)
    {
        using var lease=Lease();
        var b=Load();
        if (!owner || data.Length is <=64 or >StopWire.Limit) throw new InvalidDataException();
        // The frame selects signature count only. ReadChange also checks the
        // signed operation and the full proposal before any state transition.
        bool prepare=data[0]==1;
        if (data[0]>1) throw new InvalidDataException();
        data=data[1..];
        if (prepare)
        {
            var active=b.Active ?? throw new InvalidDataException();
            Verify(data,active.Pair.Centre,0,128);
            var q=ReadChange(data[128..],true,now);
            var p=q.Pair;
            if (p.Generation!=active.Pair.Generation+1 || p.Change==active.Pair.Change || p.Change==Epoch ||
                p.Owner!="" || p.Centre==active.Pair.Centre || p.Centre==active.Pair.Owner)
                throw new InvalidDataException();
            Verify(data,p.Centre,64,128);
            var next=b.Pending??Generate(p);
            if ((next.Pair with {Owner=""})!=p) throw new InvalidDataException();
            if (b.Pending==null) Save(b with {Pending=next});
            return Pack(new StopReceipt(q,next.Pair.Owner),next,active);
        }
        var target=b.Pending??b.Active;
        if (target==null || target.Pair.Centre=="" || target.Pair.Owner=="")
            throw new InvalidDataException();
        Verify(data,target.Pair.Centre);
        var commit=ReadChange(data[64..],false,now);
        if (target.Pair!=commit.Pair) throw new InvalidDataException();
        if (target==b.Pending) Save(b with {Active=target,Pending=null,ConfirmedUtc=now});
        return Pack(new StopReceipt(commit,target.Pair.Owner),target);
    }

    StopChange ReadChange(byte[] body,bool prepare,DateTimeOffset now)
    {
        var q=Wire.Decode<StopChange>(body);
        if (q.Schema!=3 || q.Pair?.Epoch!=Epoch || q.Pair.Recipient!=recipient || q.Pair.Change==Guid.Empty ||
            q.Prepare!=prepare || q.Challenge==Guid.Empty || q.Deadline.Offset!=TimeSpan.Zero ||
            q.Deadline<=now || q.Deadline>now.AddSeconds(10)) throw new InvalidDataException();
        return q;
    }

    internal void Confirm(StopChange q,byte[] data,DateTimeOffset now)
    {
        using var lease=Lease();
        var b=Load();
        var next=b.Pending??b.Active;
        if (owner || next==null || next.Pair!=q.Pair || q.Deadline<=now) throw new InvalidDataException();
        if (q.Prepare)
        {
            var active=b.Active ?? throw new InvalidDataException();
            Verify(data,active.Pair.Owner,0,128);
            var proof=Wire.Decode<StopReceipt>(data[128..]);
            if (proof.Request!=q || proof.Owner==active.Pair.Owner || proof.Owner==active.Pair.Centre ||
                proof.Owner==q.Pair.Centre) throw new InvalidDataException();
            Verify(data,proof.Owner,64,128);
            Save(b with {Pending=next with {Pair=q.Pair with {Owner=proof.Owner}}});
            return;
        }
        Verify(data,q.Pair.Owner);
        if (Wire.Decode<StopReceipt>(data[64..])!=new StopReceipt(q,q.Pair.Owner)) throw new InvalidDataException();
        if (b.Pending!=null) Save(b with {Active=next,Pending=null,ConfirmedUtc=now});
    }

    internal byte[] Request(StopQuery query)
    {
        using var lease=Lease();
        var b=Load();
        if (owner || b.Active==null || b.Pending is {Pair.Owner.Length:>0} ||
            query.Epoch!=Epoch || query.Notice.Recipient!=recipient)
            throw new InvalidDataException();
        return Pack(query,b.Active);
    }

    internal (StopQuery Query,StopPair Pair) ReadRequest(byte[] data,DateTimeOffset now)
    {
        using var lease=Lease();
        var a=Load().Active;
        if (!owner || a==null) throw new InvalidDataException();
        Verify(data,a.Pair.Centre);
        return (StopWire.CheckRequest(Wire.Decode<StopQuery>(data[64..]),3,Epoch,recipient,now),a.Pair);
    }

    internal byte[] Answer(StopAnswer answer,StopPair pair)
    {
        using var lease=Lease();
        var a=Load().Active;
        if (!owner || a==null || a.Pair!=pair) throw new InvalidDataException();
        return Pack(answer,a);
    }

    internal StopState ReadAnswer(byte[] data,StopQuery query,DateTimeOffset now)
    {
        using var lease=Lease();
        var b=Load();
        var a=b.Active;
        if (owner || a==null || b.Pending is {Pair.Owner.Length:>0}) throw new InvalidDataException();
        Verify(data,a.Pair.Owner);
        return StopWire.CheckAnswer(Wire.Decode<StopAnswer>(data[64..]),query,now);
    }
}
