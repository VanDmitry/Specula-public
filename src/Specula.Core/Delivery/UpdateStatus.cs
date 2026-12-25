using System.Security.Cryptography;
using System.Text.Json;

namespace Specula.Delivery;

// The report is self-reported telemetry, never an update instruction, a
// grant or evidence of installation. The v1 heartbeat JSON stays unchanged.
internal sealed record UpdateStatus(string Running,string? Group=null,string? Target=null,
    DateTimeOffset? CheckedUtc=null,string? Result=null)
{
    internal const string Header="X-Specula-Build";
    internal static string VersionNow=>typeof(Observation).Assembly.GetName().Version!.ToString(3);

    static bool ValidVersion(string? value)=>value is {Length:>0 and <=13} &&
        Version.TryParse(value,out var v) && v.Build>=0 && v.Revision==-1 && v.Major<=255 &&
        v.Minor<=255 && v.Build<=65535 && v.ToString(3)==value;

    internal bool Valid(DateTimeOffset sent)=>ValidVersion(Running) &&
        (Result==null ? Group==null && Target==null && CheckedUtc==null :
        Group is "NodeA" or "StationB" or "Pilot" or "Stable" &&
        CheckedUtc is { } time && time.Offset==TimeSpan.Zero && time>DateTimeOffset.UnixEpoch && time<=sent &&
        (Target==null || ValidVersion(Target) && Version.Parse(Target)>Version.Parse(Running)) &&
        (Result=="verified" ? Target!=null :
            Result is "signature" or "invalid" or "interrupted" or "storage" or "cancelled"));

    internal string Encode()=>Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(this,Wire.Options));

    internal static UpdateStatus? Decode(string? header,DateTimeOffset sent)
    {
        if(header is not {Length:>0 and <=512}) return null;
        try
        {
            var bytes=Convert.FromBase64String(header);
            if(Convert.ToBase64String(bytes)!=header) return null;
            var report=Wire.Decode<UpdateStatus>(bytes);
            return report.Valid(sent)?report:null;
        }
        catch(Exception ex) when(ex is JsonException or FormatException or InvalidDataException) { return null; }
    }

    sealed record Saved(Guid Node,Uri Receiver,DateTimeOffset Consent,DateTimeOffset Joined,UpdateStatus Report);
    internal static UpdateStatus Current(RuntimeState home,Participation link,DateTimeOffset sent)
    {
        var running=new UpdateStatus(VersionNow);
        try
        {
            var path=home.PathFor("update-review");
            if(!File.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return running;
            using var file=File.OpenRead(path);
            if(file.Length is <1 or >2048) return running;
            var bytes=new byte[file.Length];
            file.ReadExactly(bytes);
            var saved=Wire.Decode<Saved>(bytes);
            if(saved.Node==link.Node && saved.Receiver==link.Receiver && saved.Consent==link.ConsentUtc &&
                saved.Joined==link.JoinedUtc && saved.Report is { } report && report.Running==running.Running &&
                report.CheckedUtc>=link.JoinedUtc && report.Valid(sent)) return report;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException) {}
        return running;
    }

    // Only the local package verifier can supply a target. Failures before
    // authentication cannot inject fields from the candidate into the report.
    internal static async Task<UpdateManifest> Review(RuntimeState home,Participation link,
        UpdatePackage verifier,UpdateBaseline local,byte[] metadata,byte[] metadataSignature,
        byte[] packageSignature,string setup,string privateFolder,long availableBytes,long reserveBytes,
        CancellationToken token)
    {
        if(local.Installed!=VersionNow || !link.HasConsent(home)) throw new InvalidOperationException();
        string? target=null;
        void Record(string code)
        {
            var now=DateTimeOffset.UtcNow;
            var report=new UpdateStatus(VersionNow,local.Group,target,now,code);
            if(!report.Valid(now) || !link.HasConsent(home)) return;
            var saved=new Saved(link.Node,link.Receiver,link.ConsentUtc,link.JoinedUtc,report);
            Checkpoint.Replace(home.PathFor("update-review"),JsonSerializer.SerializeToUtf8Bytes(saved,Wire.Options));
        }
        UpdateManifest result;
        try
        {
            result=await verifier.CheckLocalAsync(local,metadata,metadataSignature,packageSignature,
                setup,privateFolder,availableBytes,reserveBytes,token,m=>target=m.Target);
        }
        catch(Exception ex) when(ex is CryptographicException or JsonException or InvalidDataException or
            IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            Record(ex switch {
                CryptographicException=>"signature", EndOfStreamException=>"interrupted",
                IOException or UnauthorizedAccessException=>"storage",
                OperationCanceledException=>"cancelled", _=>"invalid"
            });
            throw;
        }
        Record("verified");
        return result;
    }
}

internal sealed record StationStatus(Station Station,UpdateStatus? Build)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StationFault? Fault { get; init; }
}
