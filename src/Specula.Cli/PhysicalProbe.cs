using System.Runtime.Versioning;
using System.Text.Json;

namespace Specula;

[SupportedOSPlatform("windows")]
internal sealed class PhysicalProbe(string channel,RuntimeState home) : IProbe
{
    public string Id=>channel;
    public string Version=>channel==Channel.Xray?"2":"1";
    public async Task<ProbeResult> MeasureAsync(Guid round,CancellationToken token)
    {
        static ProbeResult Unavailable(Exception? ex=null)=>new(ProbeState.Unavailable,"probe_error")
            {LocalFault=FaultTrace.Capture("physical_helper",ex)};
        try
        {
            if(round==Guid.Empty || channel is not (Channel.Internet or Channel.Xray))return Unavailable();
            using var permit=new PhysicalPermit();
            permit.Verify(home,false);
            var info=ChildProcess.Info(PhysicalPermit.Worker);
            info.WorkingDirectory=PhysicalPermit.Folder;
            foreach(string k in info.Environment.Keys.ToArray())
                if(k.StartsWith("DOTNET_",StringComparison.OrdinalIgnoreCase) ||
                   k.StartsWith("CORECLR_",StringComparison.OrdinalIgnoreCase) ||
                   k.StartsWith("COR_",StringComparison.OrdinalIgnoreCase) ||
                   k.StartsWith("SPECULA_",StringComparison.OrdinalIgnoreCase))info.Environment.Remove(k);
            var request=new PhysicalPermit.Request(round,channel);
            var (code,text)=await ChildProcess.RunAsync(info,16384,token,JsonSerializer.Serialize(request));
            token.ThrowIfCancellationRequested();
            if(code!=0)return Unavailable();
            var reply=JsonSerializer.Deserialize<PhysicalPermit.Reply>(text);
            if(reply?.Request!=request || reply.Result is not {Pair:null} result ||
                channel!=Channel.Xray && reply.Phase!=null)return Unavailable();
            return result with {XrayPhase=reply.Phase};
        }
        catch(OperationCanceledException){throw;}
        catch(Exception ex) when(ex is IOException or InvalidOperationException or UnauthorizedAccessException or
            InvalidDataException or System.ComponentModel.Win32Exception or JsonException or
            System.Security.Cryptography.CryptographicException or ArgumentException or KeyNotFoundException)
        {return Unavailable(ex);}
    }
}
