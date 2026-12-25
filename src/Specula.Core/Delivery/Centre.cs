using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Specula.Delivery;

// The centre always initiates HTTPS. Storage and credentials are independent of the GUI.
internal sealed class Centre : IDisposable
{
    readonly HttpClient http;
    readonly string? root;
    readonly Func<string> token;
    readonly FileStream? lease;

    internal Centre(string? path, Uri service, Func<string> token, HttpMessageHandler? adapter = null)
    {
        if (path != null && !Path.IsPathFullyQualified(path) || !Participation.IsLocalService(service) || service.Scheme != "https" || service.AbsolutePath != "/" ||
            service.UserInfo != "" || service.Fragment != "" || service.Query != "") throw new InvalidDataException();
        if (path != null)
        {
            root = Path.GetFullPath(path);
            Directory.CreateDirectory(root);
            if (File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
            lease = File.Open(Path.Combine(root,"centre.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        }
        this.token = token;
        http = new HttpClient(adapter ?? LanTls.Handler(service))
        {
            BaseAddress=service, Timeout=TimeSpan.FromSeconds(60), MaxResponseContentBufferSize=FieldArchive.MaxWire
        };
    }

    async Task<byte[]> Send(HttpMethod method, string path, HttpContent? payload, CancellationToken ct, bool verify=false, Func<string>? publisher=null)
    {
        using var request=new HttpRequestMessage(method,"v1/centre"+path){Content=payload};
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",(publisher ?? token)());
        using var response=await http.SendAsync(request,ct);
        response.EnsureSuccessStatusCode();
        var data=await response.Content.ReadAsByteArrayAsync(ct);
        if (verify && (!response.Headers.TryGetValues("X-Specula-SHA256",out var values) ||
            values.SingleOrDefault()!=FieldArchive.Digest(data))) throw new InvalidDataException();
        return data;
    }

    // NodeA can inspect station metadata without mirroring the HDD or making a read ACK.
    internal async Task<Station[]> Inspect(CancellationToken ct) =>
        Wire.Decode<Station[]>(await Send(HttpMethod.Get,"",null,ct));

    // Legacy receivers ignore the opt-in header and return the original array.
    // Inspection never writes a read receipt or triggers a second request.
    internal async Task<StationStatus[]> InspectStatus(CancellationToken ct)
    {
        using var request=new HttpRequestMessage(HttpMethod.Get,"v1/centre");
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token());
        request.Headers.Add(UpdateStatus.Header,"1");
        request.Headers.Add(PolicyFault.Header,"1");
        using var response=await http.SendAsync(request,ct);
        response.EnsureSuccessStatusCode();
        var bytes=await response.Content.ReadAsByteArrayAsync(ct);
        if(!response.Headers.TryGetValues(UpdateStatus.Header,out var values))
            return Wire.Decode<Station[]>(bytes).Select(s=>new StationStatus(s,null)).ToArray();
        if(!values.SequenceEqual(["1"])) throw new InvalidDataException();
        var list=Wire.Decode<StationStatus[]>(bytes);
        foreach(var item in list)
            if(item?.Station?.Last==null || item.Build?.Valid(item.Station.Last.SentUtc)==false ||
                item.Fault is { } report && (report.Node!=item.Station.Last.Node ||
                    report.Beat!=item.Station.Last.Beat || report.Fault?.Matches(item.Station.Config)!=true))
                throw new InvalidDataException();
        return list;
    }

    internal async Task<StationFault[]> Faults(CancellationToken ct)
    {
        try { return Wire.Decode<StationFault[]>(await Send(HttpMethod.Get,"/policy-faults",null,ct)); }
        catch (HttpRequestException ex) when (ex.StatusCode==System.Net.HttpStatusCode.NotFound) { return []; }
    }

    internal async Task RequestArchive(Guid node, CancellationToken ct)
    {
        var station=(await Inspect(ct)).Single(s=>s.Last.Node==node);
        if(station.Centre?.Beat!=station.Last.Beat || station.Centre.Node!=node) throw new InvalidDataException();
        await Send(HttpMethod.Post,$"/{node:D}/read",JsonContent.Create(new ReadBeat(station.Last.Beat,true)),ct);
    }

    internal async Task<Station[]> Read(bool requestArchive, CancellationToken ct)
    {
        if (root == null) throw new InvalidOperationException();
        var stations=await Inspect(ct);
        foreach(var station in stations)
        {
            var id=station.Last.Node;
            if(id==Guid.Empty || station.Last.Beat==Guid.Empty) throw new InvalidDataException();
            var folder=Path.Combine(root,id.ToString("N"));
            Directory.CreateDirectory(folder);
            if(File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
            // The archive ACK at the HTTPS receiver does not renew the contact clock.
            // Report the read only after this PC has durably saved the observed heartbeat.
            Checkpoint.Replace(Path.Combine(folder,"station.json"),JsonSerializer.SerializeToUtf8Bytes(station,Wire.Options));
            await Send(HttpMethod.Post,$"/{id:D}/read",JsonContent.Create(new ReadBeat(station.Last.Beat,requestArchive)),ct);
        }
        return stations;
    }

    internal async Task<int> Pull(Guid node, CancellationToken ct)
    {
        if (root == null) throw new InvalidOperationException();
        string folder=Path.Combine(root,node.ToString("N"));
        if (!Directory.Exists(folder) || File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException();
        string url=$"/{node:D}/archives";
        var parts=Wire.Decode<StorageReceipt[]>(await Send(HttpMethod.Get,url,null,ct));
        int imported=0;
        foreach(var part in parts)
        {
            if(part.Node != node || part.Part.Length!=64 || !part.Part.All(char.IsAsciiHexDigit))
                throw new InvalidDataException();
            string path=Path.Combine(folder,part.Part+".gz");
            if(File.Exists(path))
            {
                if(File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) ||
                    new FileInfo(path).Length>FieldArchive.MaxWire || FieldArchive.Digest(File.ReadAllBytes(path))!=part.Sha256)
                    throw new InvalidDataException("Конфликт архива центра.");
                continue;
            }
            var body=await Send(HttpMethod.Get,url+"/"+part.Part,null,ct,true);
            if(FieldArchive.Digest(body)!=part.Sha256) throw new InvalidDataException();
            FieldArchive.Verify(body,node);
            if(new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace < Journal.WriteReserve+body.Length)
                throw new IOException("Недостаточно места для архива.");
            Checkpoint.Replace(path,body);
            imported++;
        }
        return imported;
    }

    internal async Task Publish(Guid node, Policy policy, Func<string> publisher, CancellationToken ct)
    {
        policy.Validate(DateTimeOffset.UtcNow);
        await Send(HttpMethod.Put,$"/{node:D}/config",JsonContent.Create(policy,options:Wire.Options),ct,publisher:publisher);
    }

    public void Dispose() { http.Dispose(); lease?.Dispose(); }
}
