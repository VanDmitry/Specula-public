using System.Security.Cryptography;
using System.Text.Json;

namespace Specula.Delivery;

internal sealed record PinScope(Guid Centre,Relay Route,string Origin);
internal sealed record PinQuery(int Schema,PinScope Scope,Guid Observer,Guid Challenge,DateTimeOffset Deadline);
internal sealed record PinSet(long Revision,long Generation,string Leaf,string? Previous,
    DateTimeOffset FromUtc,DateTimeOffset UntilUtc);
internal sealed record PinReply(PinQuery Query,PinSet Set);

// A dedicated signing key per route. Only the publisher owns the reply key.
// Neither the distribution path nor the envelope can change the origin or CA.
internal static class PinWire
{
    internal const string Path="/c6/v3/relay-pins";
    internal const int Limit=2048;
    internal static byte[] Sign<T>(T message,ECDsa signer)
    {
        var bytes=JsonSerializer.SerializeToUtf8Bytes(message,Wire.Options);
        if (signer.KeySize!=256 || bytes.Length>Limit-64) throw new InvalidDataException();
        lock(signer) return [..signer.SignData(bytes,HashAlgorithmName.SHA256),..bytes];
    }

    internal static T Verify<T>(byte[] data,byte[] approved) where T:class
    {
        using var key=ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(approved,out int size);
        if (size!=approved.Length || key.ExportParameters(false).Curve.Oid.Value!=ECCurve.NamedCurves.nistP256.Oid.Value ||
            data.Length is <=64 or >Limit || !key.VerifyData(data.AsSpan(64),data.AsSpan(0,64),HashAlgorithmName.SHA256))
            throw new InvalidDataException();
        return Wire.Decode<T>(data[64..]);
    }

    internal static void Check(PinQuery query,PinScope scope,Guid observer,DateTimeOffset now)
    {
        if (query.Schema!=3 || query.Scope!=scope || query.Observer!=observer || observer==Guid.Empty ||
            query.Challenge==Guid.Empty || query.Deadline.Offset!=TimeSpan.Zero ||
            query.Deadline<=now || query.Deadline>now.AddSeconds(15)) throw new InvalidDataException();
    }

    internal static void Check(PinSet set,DateTimeOffset now)
    {
        static bool Pin(string? value)=>value is {Length:64} && value.All(char.IsAsciiHexDigitUpper);
        if (set.Revision is <=0 or >9007199254740991 || set.Generation is <=0 or >9007199254740991 ||
            !Pin(set.Leaf) || set.Previous!=null && (!Pin(set.Previous) || set.Leaf==set.Previous || set.Generation==1) ||
            set.FromUtc.Offset!=TimeSpan.Zero || set.UntilUtc.Offset!=TimeSpan.Zero ||
            set.FromUtc>now || set.UntilUtc<=now || set.UntilUtc-set.FromUtc>TimeSpan.FromDays(31))
            throw new InvalidDataException();
    }
}

internal sealed class RelayPinBook
{
    sealed record Image(int Schema,PinScope Scope,Guid Observer,string Authority,byte[]? Signed,
        long Floor,Dictionary<string,long> Seen);
    readonly Lock gate=new();
    readonly string file,anchor,authority;
    readonly byte[] publisher;
    readonly Func<byte[],byte[]> protect,unprotect;
    readonly TimeProvider clock;
    internal PinScope Scope { get; }
    internal Guid Observer { get; }
    internal Uri Origin { get; }
    internal bool SamePublisher(RelayPinBook other)=>other.authority==authority;

    internal RelayPinBook(string file,string anchor,PinScope scope,Guid observer,byte[] publisher,
        Func<byte[],byte[]> protect,Func<byte[],byte[]> unprotect,TimeProvider clock)
    {
        Origin=new Uri(scope.Origin,UriKind.Absolute);
        if (observer==Guid.Empty || scope.Centre==Guid.Empty || !Enum.IsDefined(scope.Route) ||
            Origin.Scheme!="https" || Origin.AbsoluteUri!=scope.Origin || Origin.AbsolutePath!="/" ||
            Origin.Fragment!="" || Origin.UserInfo!="" || Origin.Query!="" ||
            !Origin.IsLoopback && Origin!=(scope.Route==Relay.Primary?RelayTransport.Primary:RelayTransport.Standby) ||
            string.Equals(Path.GetFullPath(file),Path.GetFullPath(anchor),StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        Scope=scope;
        Observer=observer;
        this.file=file;
        this.anchor=anchor;
        this.clock=clock;
        this.publisher=publisher.ToArray();
        authority=Convert.ToHexString(SHA256.HashData(publisher));
        this.protect=protect;
        this.unprotect=unprotect;
    }

    // One writer. A missing file, torn replacement or one-sided restore
    // must not silently bootstrap a new trust history.
    FileStream Lease()=>File.Open(file+".lock",FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);

    void Save(Image image)
    {
        var bytes=protect(JsonSerializer.SerializeToUtf8Bytes(image,Wire.Options));
        Checkpoint.Replace(file,bytes);
        Checkpoint.Replace(anchor,protect(SHA256.HashData(bytes)));
    }

    internal void Provision()
    {
        lock(gate)
        {
            using var lease=Lease();
            if (File.Exists(file) || File.Exists(anchor)) throw new InvalidDataException();
            Save(new(1,Scope,Observer,authority,null,0,[]));
        }
    }

    (Image Image,PinSet? Set) Load()
    {
        var info=new FileInfo(file);
        if (info.Length is <=0 or >524288 || new FileInfo(anchor).Length is <=0 or >8192)
            throw new InvalidDataException();
        var bytes=File.ReadAllBytes(file);
        if (!CryptographicOperations.FixedTimeEquals(unprotect(File.ReadAllBytes(anchor)),SHA256.HashData(bytes)))
            throw new InvalidDataException();
        var image=Wire.Decode<Image>(unprotect(bytes));
        if (image.Schema!=1 || image.Scope!=Scope || image.Observer!=Observer || image.Authority!=authority ||
            image.Seen==null || image.Seen.Count>4096) throw new InvalidDataException();
        if (image.Signed==null)
        {
            if (image.Floor!=0 || image.Seen.Count!=0) throw new InvalidDataException();
            return (image,null);
        }
        var reply=PinWire.Verify<PinReply>(image.Signed,publisher);
        if (reply.Query?.Scope!=Scope || reply.Query.Observer!=Observer || reply.Query.Schema!=3 ||
            reply.Set==null || image.Floor<1 || image.Floor>reply.Set.Generation ||
            image.Seen.GetValueOrDefault(reply.Set.Leaf)!=reply.Set.Generation)
            throw new InvalidDataException();
        return (image,reply.Set);
    }

    internal (long Revision,long Floor) Status()
    {
        lock(gate)
        {
            using var lease=Lease();
            var (image,set)=Load();
            return (set?.Revision??0,image.Floor);
        }
    }

    internal void Apply(PinQuery query,byte[] signed)
    {
        lock(gate)
        {
            using var lease=Lease();
            var (image,current)=Load();
            var reply=PinWire.Verify<PinReply>(signed,publisher);
            var now=clock.GetUtcNow();
            PinWire.Check(query,Scope,Observer,now);
            if (reply.Query!=query || reply.Set==null) throw new InvalidDataException();
            var set=reply.Set;
            PinWire.Check(set,now);
            if (set==current) return;
            if (current!=null && (set.Revision<=current.Revision || set.Generation<current.Generation ||
                set.Generation==current.Generation && (set.Leaf!=current.Leaf ||
                    set.Previous!=null && set.Previous!=current.Previous) ||
                set.Generation==current.Generation+1 && set.Previous!=null && set.Previous!=current.Leaf))
                throw new InvalidDataException();

            void Remember(string leaf,long generation)
            {
                if (image.Seen.TryGetValue(leaf,out long known) && known!=generation)
                    throw new InvalidDataException();
                image.Seen[leaf]=generation;
                if (image.Seen.Count>4096) throw new InvalidDataException();
            }
            Remember(set.Leaf,set.Generation);
            if (set.Previous!=null) Remember(set.Previous,set.Generation-1);
            long minimum=set.Previous==null?set.Generation:set.Generation-1;
            Save(image with {Signed=signed,Floor=Math.Max(image.Floor,minimum)});
        }
    }

    // First check during normal TLS validation. Recheck under the same gate
    // after the handshake before exposing the stream to any application data.
    internal bool Allows(string leaf,bool authenticated)
    {
        lock(gate)
        {
            using var lease=Lease();
            var (image,set)=Load();
            if (set==null) return false;
            var now=clock.GetUtcNow();
            if (now<set.FromUtc || now>=set.UntilUtc) return false;
            if (leaf!=set.Leaf) return leaf==set.Previous && image.Floor<set.Generation;
            if (authenticated && image.Floor<set.Generation) Save(image with {Floor=set.Generation});
            return true;
        }
    }
}
