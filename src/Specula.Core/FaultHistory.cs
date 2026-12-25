using System.Security.Cryptography;
using System.Text.Json;

namespace Specula;

public static partial class LocalFaults
{
    // One writer, local only. Read before any enrichment of the primary row.
    const int Limit=4*1024*1024;
    sealed record Stamp(int Version,string Digest,FaultTrace Trace);
    static string FileFor(string directory,Observation row)=>Path.Combine(directory,
        FormattableString.Invariant($"faults-{row.At.UtcDateTime:yyyy-MM-dd}.log"));
    static string Digest(Observation row)=>Convert.ToHexString(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(row,Json.Options)));
    static bool Optional(Exception e)=>e is IOException or UnauthorizedAccessException or JsonException or
        ArgumentException or NotSupportedException or System.Security.SecurityException or System.ComponentModel.Win32Exception;
    static bool Eligible(Observation row)=>row.Kind==ObservationKind.Measurement &&
        Known(row.Source) && row.Id!=Guid.Empty && (row.State!=ProbeState.Healthy ||
        row.Source==Channel.Network && (row.Code=="interfaces_partial" ||
        row.Evidence?.GetValueOrDefault("dns_status") is "resolver_error" or "blocked" or "cancelled" or "empty"));
    static bool Safe(string path)=>(File.GetAttributes(path)&(FileAttributes.ReparsePoint|FileAttributes.Offline))==0;

    internal static void Append(Journal journal,Observation row,FaultTrace trace)
    {
        try
        {
            if(!Eligible(row) || !Valid(row,trace) || !Safe(journal.DirectoryPath) ||
                journal.FreeBytes(journal.DirectoryPath)<Journal.WriteReserve+4096) return;
            var path=FileFor(journal.DirectoryPath,row);
            if(File.Exists(path) && !Safe(path)) return;
            byte[] line=JsonSerializer.SerializeToUtf8Bytes(new Stamp(1,Digest(row),trace),Json.Options);
            if(line.Length>512) return;
            using var stream=File.Open(path,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.Read);
            if(stream.Length>Limit-line.Length-3) return;
            if(stream.Length>0)
            {
                stream.Position=stream.Length-1;
                // Do not turn a torn final entry into a valid stamp.
                if(stream.ReadByte()!=10) stream.Write("\0\n"u8);
            }
            stream.Write(line);
            stream.WriteByte(10);
        }
        catch(Exception ex) when(Optional(ex)) { /* Never block the primary writer or delivery. */ }
    }

    public static void Attach(string directory,Observation[] rows)
    {
        foreach(var day in rows.Select((row,i)=>(row,i)).Where(x=>Eligible(x.row)).GroupBy(x=>x.row.At.UtcDateTime.Date))
        {
            try
            {
                var path=FileFor(directory,day.First().row);
                if(!File.Exists(path) || !Safe(directory) || !Safe(path)) continue;
                using var input=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
                if(input.Length>Limit) continue;
                var buffer=new byte[(int)input.Length];
                input.ReadExactly(buffer);
                var stamps=new Dictionary<string,FaultTrace?>();
                var rest=buffer.AsSpan();
                while(rest.IndexOf((byte)10) is int size && size>=0)
                {
                    var line=rest[..size];
                    rest=rest[(size+1)..];
                    if(size is 0 or >512) continue;
                    try
                    {
                        var stamp=JsonSerializer.Deserialize<Stamp>(line,Json.Options);
                        if(stamp is not {Version:1,Digest:{Length:64} id,Trace:not null} ||
                            !line.SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(stamp,Json.Options))) continue;
                        if(!stamps.TryAdd(id,stamp.Trace) && stamps[id]!=stamp.Trace) stamps[id]=null;
                    }
                    catch(JsonException) { }
                }
                foreach(var (row,i) in day)
                    if(stamps.GetValueOrDefault(Digest(row)) is {} t && Valid(row,t)) rows[i]=row with {Trace=t};
            }
            catch(Exception e) when(Optional(e)) { }
        }
    }
}
