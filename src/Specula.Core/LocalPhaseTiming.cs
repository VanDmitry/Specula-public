using System.Security.Cryptography;
using System.Text.Json;

namespace Specula;

// Local supplement only. The original, receiver-compatible line is never rewritten.
internal sealed record XrayPhase(long Begin,long? Connected,long End)
{
    internal const string StartKey="xray_tcp_begin_us", ConnectedKey="xray_tcp_connected_us", EndKey="xray_relay_end_us";
    internal bool Valid(Observation row) =>
        row is { Source:Channel.Xray, Kind:ObservationKind.Measurement, Version:"2",
            DurationMs:double duration, CompletedAt:{} completed, Metrics:{} metrics, Evidence:{} proof } &&
        proof.GetValueOrDefault("agent_version")=="1-xray" && proof.GetValueOrDefault("path")=="physical" &&
        metrics.GetValueOrDefault("attempts")==1 &&
        AwgTiming.Bounds(Begin,Connected??Begin,End) && Begin>=AwgTiming.Us(row.At) &&
        End<=AwgTiming.Us(completed) && End-Begin<=duration*1000+1000 &&
        (Connected.HasValue ? proof.GetValueOrDefault("stage") is "outer_tcp_connected" or "https_verified" :
            proof.GetValueOrDefault("stage")=="tcp_attempt" && metrics.GetValueOrDefault("tx_bytes")==0 &&
            metrics.GetValueOrDefault("rx_bytes")==0);
}

internal static class LocalPhaseTiming
{
    private sealed record Stamp(string Digest,long Begin,long? Sent,long End,long? Handshake,long? Connected=null,
        [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        int? Status=null);
    static string FileFor(string directory,Observation row)=>Path.Combine(directory,
        FormattableString.Invariant($"{(row.Source==Channel.Awg?"awg":"xray")}-phase-{row.At.UtcDateTime:yyyy-MM-dd}.jsonl"));
    static string Digest(Observation row)=>Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(row,Json.Options)));

    internal static void Append(string directory,Observation row,Dictionary<string,double> metrics,int? status=null)
    {
        if(!metrics.ContainsKey(AwgTiming.Begin) || !AwgTiming.Valid(row with {Metrics=metrics}))return;
        AppendStamp(directory,row,new Stamp(Digest(row),(long)metrics[AwgTiming.Begin],(long)metrics[AwgTiming.Sent],
            (long)metrics[AwgTiming.End],metrics.TryGetValue(AwgTiming.Handshake,out var h)?(long)h:null,Status:status));
    }

    internal static void AppendXray(string directory,Observation row,XrayPhase phase,int? status=null)
    {
        if(phase.Valid(row))AppendStamp(directory,row,new Stamp(Digest(row),phase.Begin,null,phase.End,null,phase.Connected,status));
    }

    static void AppendStamp(string directory,Observation row,Stamp stamp)
    {
        try
        {
            var path=FileFor(directory,row);
            if(File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))return;
            var bytes=JsonSerializer.SerializeToUtf8Bytes(stamp,Json.Options);
            using var stream=new FileStream(path,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.Read);
            if(stream.Length>0){
                stream.Position=stream.Length-1;
                if(stream.ReadByte()!=10)stream.WriteByte(10);
            }
            stream.Write(bytes);stream.WriteByte(10);stream.Flush(true);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
        { /* Optional local detail must not interrupt the primary journal or delivery. */ }
    }

    internal static void Attach(string directory,Observation[] rows)
    {
        foreach(var day in rows.Select((row,i)=>(row,i)).Where(x=>x.row.Source is Channel.Awg or Channel.Xray &&
            x.row.Metrics!=null && (x.row.Code=="http_status" || !x.row.Metrics.ContainsKey(AwgTiming.Handshake))).GroupBy(x=>(x.row.Source,x.row.At.UtcDateTime.Date)))
        {
            var path=FileFor(directory,day.First().row);
            try
            {
                if(!File.Exists(path) || (File.GetAttributes(path)&(FileAttributes.ReparsePoint|FileAttributes.Offline))!=0)continue;
                using var input=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
                if(input.Length>4*1024*1024)continue;
                var bytes=new byte[(int)input.Length];input.ReadExactly(bytes);
                var stamps=new Dictionary<string,Stamp?>();
                var rest=bytes.AsSpan();
                while(rest.IndexOf((byte)10) is int length && length>=0)
                {
                    var line=rest[..length];rest=rest[(length+1)..];
                    if(line.Length is 0 or >512)continue;
                    try
                    {
                        var entry=JsonSerializer.Deserialize<Stamp>(line,Json.Options);
                        if(entry?.Digest is not {Length:64} id || !line.SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(entry,Json.Options)))continue;
                        if(!stamps.TryAdd(id,entry) && stamps[id]!=entry)stamps[id]=null;
                    }
                    catch(JsonException){ }
                }
                foreach(var (row,i) in day)
                {
                    if(stamps.GetValueOrDefault(Digest(row)) is not {} stamp)continue;
                    void AddStatus(Dictionary<string,double> metrics)
                    {
                        if(stamp.Status is >=300 and <=599 && row is {State:ProbeState.Failed,Code:"http_status"})
                            metrics["local_http_status"]=stamp.Status.Value;
                    }
                    if(row.Source==Channel.Xray)
                    {
                        if(stamp.Sent!=null || stamp.Handshake!=null ||
                            !new XrayPhase(stamp.Begin,stamp.Connected,stamp.End).Valid(row))continue;
                        var timing=new Dictionary<string,double>(row.Metrics!){
                            [XrayPhase.StartKey]=stamp.Begin,[XrayPhase.EndKey]=stamp.End};
                        if(stamp.Connected is long connected)timing[XrayPhase.ConnectedKey]=connected;
                        AddStatus(timing);
                        rows[i]=row with {Metrics=timing};
                        continue;
                    }
                    if(stamp.Connected!=null || stamp.Sent is not long sent)continue;
                    var m=new Dictionary<string,double>(row.Metrics!){
                        [AwgTiming.Begin]=stamp.Begin,[AwgTiming.Sent]=sent,[AwgTiming.End]=stamp.End};
                    if(stamp.Handshake is long h)m[AwgTiming.Handshake]=h;
                    if(row.Metrics!.Any(pair=>m[pair.Key]!=pair.Value))continue;
                    var enriched=row with {Metrics=m};
                    if(AwgTiming.Valid(enriched)){ AddStatus(m);rows[i]=enriched; }
                }
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){ }
        }
    }
}
