using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Specula.Delivery;

namespace Specula;

[SupportedOSPlatform("windows")]
internal sealed class XraySession(RuntimeState home,Guid slot,HttpsTarget control,string? fixedServer=null) : IProbe
{
    internal sealed record Permit(Guid Node,Guid Slot,DateTimeOffset ConsentUtc,DateTimeOffset IssuedUtc,
        DateTimeOffset UntilUtc,Guid Adapter,int Index,string Source,string Destination,int Port,
        string Expected,Uri Echo,string EchoAddress,string CertificateDigest,Guid Client,string Name,
        byte[] Server,byte[] ShortId)
    {
        public override string ToString()=>"Xray permit";
    }

    public string Id=>Channel.Xray;
    public string Version=>"2";
    internal const string Digest="26DDE5B626FBE04E4328C13CA553F3DD52D8808EBA0E7393873A0859B6E1B48A";
    internal static string FileName(RuntimeState home,Guid id)=>home.PathFor("xray-"+id.ToString("N"))+".dpapi";
    static byte[] Entropy(Guid node,Guid id)=>Encoding.ASCII.GetBytes($"Specula/G4/1/{node:N}/{id:N}");
    static bool Address(string value)=>IPAddress.TryParse(value,out var ip) && ip.AddressFamily==AddressFamily.InterNetwork &&
        ip.ToString()==value && !IPAddress.IsLoopback(ip) && ip.GetAddressBytes()[0] is >0 and <224;

    internal static bool Valid(Permit p,HttpsTarget target,DateTimeOffset now)=>
        p.Node!=Guid.Empty && p.Slot!=Guid.Empty && p.Adapter!=Guid.Empty && p.Client!=Guid.Empty &&
        p.Index>0 && p.Port is >0 and <=65535 && Address(p.Source) && Address(p.Destination) &&
        Address(p.Expected) && p.Source!=p.Destination && p.ConsentUtc>DateTimeOffset.UnixEpoch &&
        p.IssuedUtc>=p.ConsentUtc && p.IssuedUtc<=now && p.UntilUtc>now.AddSeconds(15) &&
        p.UntilUtc.Offset==TimeSpan.Zero && p.IssuedUtc.Offset==TimeSpan.Zero &&
        p.Server is {Length:32} && p.Server.Any(x=>x!=0) && p.ShortId is {Length:8} &&
        p.Name.Length is >0 and <=253 && p.Name.All(char.IsAscii) && Uri.CheckHostName(p.Name)==UriHostNameType.Dns &&
        target is {TrustRootPem:not null,SocksAddress:null,InterfaceIndex:null,SourceAddress:null} &&
        p.Echo is {IsAbsoluteUri:true,Scheme:"https",Port:8443,AbsolutePath:"/echo",Query:"",Fragment:"",UserInfo:""} &&
        p.Echo.OriginalString==target.Url.OriginalString && p.EchoAddress==target.ConnectAddress &&
        Address(p.EchoAddress) && p.CertificateDigest.Length==64 && p.CertificateDigest.All(char.IsAsciiHexDigit);

    internal static byte[] Seal(Permit p)
    {
        var plain=JsonSerializer.SerializeToUtf8Bytes(p,Wire.Options);
        try { return ProtectedData.Protect(plain,Entropy(p.Node,p.Slot),DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal static Permit Open(byte[] cipher,Guid node,Guid id)
    {
        var plain=ProtectedData.Unprotect(cipher,Entropy(node,id),DataProtectionScope.CurrentUser);
        try
        {
            var p=Wire.Decode<Permit>(plain);
            if(p.Node!=node || p.Slot!=id) throw new InvalidDataException();
            return p;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    // Only the typed, local assignment can supply values. No imported routing or arbitrary outbound options.
    internal static byte[] Profile(Permit p)=>JsonSerializer.SerializeToUtf8Bytes(new {
        outbounds=new[]{new {protocol="vless",
            settings=new {vnext=new[]{new {address=p.Destination,port=p.Port,
                users=new[]{new {id=p.Client.ToString("D"),encryption="none"}}}}},
            streamSettings=new {network="tcp",security="reality",realitySettings=new {
                serverName=p.Name,publicKey=Convert.ToBase64String(p.Server).TrimEnd('=').Replace('+','-').Replace('/','_'),
                shortId=Convert.ToHexString(p.ShortId).ToLowerInvariant(),fingerprint="chrome"}}
        }}
    });

    internal static bool Physical(Permit p)=>BoundNetwork.IsAvailable(p.Index,IPAddress.Parse(p.Source)) &&
        NetworkInterface.GetAllNetworkInterfaces().Any(n=>Guid.TryParse(n.Id,out var id) && id==p.Adapter &&
            n.OperationalStatus==OperationalStatus.Up && n.Supports(NetworkInterfaceComponent.IPv4) &&
            n.GetIPProperties().GetIPv4Properties()?.Index==p.Index);

    static FileStream Hold(string path,string digest)
    {
        if(File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        var input=File.OpenRead(path);
        try
        {
            if(Convert.ToHexString(SHA256.HashData(input))!=digest) throw new InvalidDataException();
            return input;
        }
        catch { input.Dispose(); throw; }
    }

    public async Task<ProbeResult> MeasureAsync(Guid round,CancellationToken token)
    {
        static ProbeResult Skip(string code="agent_configuration")=>new(ProbeState.Skipped,code);
        try
        {
            if(home.Identity is not { } identity || !home.CanCollect(identity.NodeId)) return Skip();
            var file=FileName(home,slot);
            if(File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint)) return Skip();
            using var input=File.OpenRead(file);
            if(input.Length is <=0 or >32768) return Skip();
            var cipher=new byte[input.Length];
            await input.ReadExactlyAsync(cipher,token);
            var p=Open(cipher,identity.NodeId,slot);
            if(fixedServer!=null && (p.Destination!=fixedServer || p.Port!=28443))return Skip();
            if(!Valid(p,control,DateTimeOffset.UtcNow) || home.Consent?.AcceptedAtUtc!=p.ConsentUtc) return Skip();
            if(!Physical(p)) return Skip("interface_mismatch");
            var binary=Path.Combine(home.Root,"operations","xray","xray.exe");
            using var engine=Hold(binary,Digest);
            using var root=Hold(control.TrustRootPem!,p.CertificateDigest);
            var request=new AgentRequest(1,Guid.NewGuid(),Id,p.Source,p.Index,p.Destination,p.Port,p.Expected);
            var profile=Profile(p);
            try
            {
                token.ThrowIfCancellationRequested();
                if(!home.CanCollect(p.Node) || home.Consent?.AcceptedAtUtc!=p.ConsentUtc ||
                    !Valid(p,control,DateTimeOffset.UtcNow) || !Physical(p)) return Skip();
                var reply=await XrayAgent.RunAsync(request,new(binary,file,p.Echo,"25.8.3",12,control.TrustRootPem),
                    profile,token,EchoCredential.For(home,p.EchoAddress),round);
                if(reply.DeniedEndpoint is {} bound && reply.Phase is {Connected:null} phase)
                    HttpsProbe.RecordDenial(home.PathFor("xray-denial"),round,
                        DateTimeOffset.UnixEpoch.AddTicks(phase.Begin*10),bound,IPAddress.Parse(p.Destination),p.Port,p.Index,xray:true);
                return AgentProbe.Interpret(request,reply) with { XrayPhase = reply.Phase,LocalFault=reply.LocalFault };
            }
            finally { CryptographicOperations.ZeroMemory(profile); }
        }
        catch(Exception ex) when(ex is CryptographicException or JsonException or InvalidDataException or
            IOException or UnauthorizedAccessException or NetworkInformationException or System.ComponentModel.Win32Exception)
        { return Skip("agent_preflight") with {LocalFault=FaultTrace.Capture("probe",ex)}; }
    }
}
