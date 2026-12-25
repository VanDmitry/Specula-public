using System.Text;
using System.Text.Json;

namespace Specula.Delivery;

internal sealed record QueueStatus(int Confirmed,int Ready,int Held,int Redundant)
{
    internal string Display()=>
        $"Части архивов для текущего участия. Сверено местных квитанций {Confirmed}, "+
        $"готово к отправке {Ready}, требуют проверки {Held}, оставшихся копий с квитанцией {Redundant}.\n"+
        "Открытый журнал и ещё не подготовленные сегменты не включены. Хранилище центра проверяется отдельно.";
}

internal sealed partial class Outbox
{
    internal sealed record Inventory(string[] Pending,int Confirmed,int Held,int Redundant);
    [Flags] enum Pieces { Hash=1, Body=2, Ack=4 }

    internal static bool LocalFailure(Exception e)=>
        e is InvalidDataException or IOException or UnauthorizedAccessException or JsonException;

    static byte[] Small(string path,int limit)
    {
        Regular(path);
        using var file=File.OpenRead(path);
        if(file.Length<1 || file.Length>limit) throw new InvalidDataException();
        var bytes=new byte[file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    string ReadHash(string id)
    {
        string digest=Encoding.ASCII.GetString(Small(SealFile(id),64));
        if(digest.Length!=64 || !digest.All(char.IsAsciiHexDigitUpper)) throw new InvalidDataException();
        return digest;
    }

    void VerifyReceipt(string id,string digest)
    {
        var ack=Wire.Decode<StorageReceipt>(Small(Receipt(id),1024));
        if(ack!=new StorageReceipt(node,id,digest)) throw new InvalidDataException("Конфликт квитанции.");
    }

    internal Upload ReadPending(string id)
    {
        var upload=Read(id);
        if(File.Exists(Receipt(id))) throw new InvalidDataException();
        return upload;
    }

    bool CheckFolders(bool create)
    {
        var directories=new Stack<DirectoryInfo>();
        for(var directory=new DirectoryInfo(_root);directory!=null;directory=directory.Parent)
            directories.Push(directory);
        foreach(var directory in directories)
        {
            try
            {
                var attributes=File.GetAttributes(directory.FullName);
                if((attributes&(FileAttributes.Directory|FileAttributes.ReparsePoint))!=FileAttributes.Directory)
                    throw new InvalidDataException();
            }
            catch(Exception e) when(e is DirectoryNotFoundException or FileNotFoundException)
            {
                if(!create) return false;
                directory.Create();
                Regular(directory.FullName);
            }
        }
        return true;
    }

    // Only the active enrolment's directory participates. Missing bodies,
    // orphan receipts and damaged records never authorize automatic resends.
    internal Inventory Scan(CancellationToken ct,bool verifyHistory) => Scan(ct,verifyHistory,true);

    Inventory Scan(CancellationToken ct,bool verifyHistory,bool refresh)
    {
        if(!CheckFolders(create:false)) return new([],0,0,0);
        var index=new Dictionary<string,Pieces>(StringComparer.Ordinal);
        int confirmed=0,held=0,redundant=0;
        foreach(var path in Directory.EnumerateFileSystemEntries(_root))
        {
            ct.ThrowIfCancellationRequested();
            var piece=Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".sha256"=>Pieces.Hash,".ack"=>Pieces.Ack,".gz"=>Pieces.Body,_=>(Pieces)0
            };
            if(piece==0) continue;
            var id=Path.GetFileNameWithoutExtension(path);
            if(id.Length!=64 || !id.All(char.IsAsciiHexDigitUpper)) { held++; continue; }
            index[id]=index.GetValueOrDefault(id)|piece;
        }
        var pending=new List<string>();
        foreach(var (id,pieces) in index)
        {
            ct.ThrowIfCancellationRequested();
            if(pieces==(Pieces.Hash|Pieces.Body)) { pending.Add(id); continue; }
            if((pieces&(Pieces.Hash|Pieces.Ack))!=(Pieces.Hash|Pieces.Ack))
            {
                if(refresh && pieces==Pieces.Hash && File.Exists(Receipt(id))) return Scan(ct,true,false);
                held++;
                continue;
            }
            bool copy=pieces.HasFlag(Pieces.Body);
            // Historical receipts are checked on explicit inspection and
            // each new batch. Check an interrupted ACK cleanup on every pass.
            if(!verifyHistory && !copy) continue;
            try
            {
                VerifyReceipt(id,ReadHash(id));
                if(copy)
                {
                    Read(id);
                    redundant++;
                }
                confirmed++;
            }
            // The body may have disappeared after enumeration. Revalidate
            // the entire inventory once, including the receipt and its seal.
            catch(FileNotFoundException) when(copy && refresh) { return Scan(ct,true,false); }
            catch(Exception e) when(LocalFailure(e)) { held++; }
        }
        pending.Sort(StringComparer.Ordinal);
        return new(pending.ToArray(),confirmed,held,redundant);
    }

    internal QueueStatus Inspect(CancellationToken ct) => Inspect(ct,true);

    QueueStatus Inspect(CancellationToken ct,bool refresh)
    {
        var index=Scan(ct,true);
        int ready=0,held=index.Held;
        foreach(var part in index.Pending)
        {
            ct.ThrowIfCancellationRequested();
            try { ReadPending(part); ready++; }
            catch(Exception e) when(LocalFailure(e))
            {
                if(refresh && File.Exists(Receipt(part))) return Inspect(ct,false);
                held++;
            }
        }
        return new(index.Confirmed,ready,held,index.Redundant);
    }
}
