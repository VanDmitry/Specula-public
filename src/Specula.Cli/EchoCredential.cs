using System.Net;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Specula;

[SupportedOSPlatform("windows")]
internal static class EchoCredential
{
    internal static string FileFor(RuntimeState home) => home.PathFor("echo-v1")+".dpapi";

    internal static byte[] Scope(Guid node,Uri url,string? ip,byte[] der)
    {
        if(node==Guid.Empty || url is not {IsAbsoluteUri:true,Scheme:"https",HostNameType:UriHostNameType.Dns,
            Port:8443,AbsolutePath:"/echo",Query:"",Fragment:"",UserInfo:""} ||
            !IPAddress.TryParse(ip,out var destination) || destination.AddressFamily!=System.Net.Sockets.AddressFamily.InterNetwork ||
            ip!=destination.ToString() || der.Length==0) throw new CryptographicException();
        return Encoding.ASCII.GetBytes($"Specula/echo-v1/{node:N}/{url.IdnHost.ToLowerInvariant()}/{ip}/{Convert.ToHexString(SHA256.HashData(der))}");
    }

    // Only the registered endpoint and its actual TLS pin can unlock this node's credential.
    internal static Func<Uri,byte[],string>? For(RuntimeState home,string? ip)
    {
        var path=FileFor(home);
        if(!File.Exists(path)) return null; // Legacy deployments before server migration.
        return (url,der) =>
        {
            var scope=Scope(home.Identity?.NodeId??Guid.Empty,url,ip,der);
            byte[] raw;
            try { raw=ProtectedData.Unprotect(File.ReadAllBytes(path),scope,DataProtectionScope.CurrentUser); }
            catch(Exception e) when(e is IOException or UnauthorizedAccessException) { throw new CryptographicException(); }
            try
            {
                if(raw.Length!=32) throw new CryptographicException();
                return Convert.ToHexStringLower(raw);
            }
            finally { CryptographicOperations.ZeroMemory(raw); }
        };
    }

    internal static async Task WriteAwg(RuntimeState home,byte[] original,Guid round,Stream input,CancellationToken token)
    {
        if(round==Guid.Empty || !File.Exists(FileFor(home))) { await input.WriteAsync(original,token); return; }
        using var doc=JsonDocument.Parse(original);
        var r=doc.RootElement;
        var url=new UriBuilder("https",r.GetProperty("Host").GetString()!,8443,"/echo").Uri;
        var read=For(home,r.GetProperty("Echo").GetString())??throw new CryptographicException();
        var bearer=read(url,r.GetProperty("Certificate").GetBytesFromBase64());
        using var buffer=new MemoryStream(original.Length*2+1024);
        try
        {
            using(var output=new Utf8JsonWriter(buffer))
            {
                output.WriteStartObject();
                foreach(var field in r.EnumerateObject()) field.WriteTo(output);
                output.WriteString("Bearer",bearer);
                output.WriteString("Round",round.ToString("N"));
                output.WriteEndObject();
            }
            await input.WriteAsync(buffer.GetBuffer().AsMemory(0,(int)buffer.Length),token);
        }
        finally { CryptographicOperations.ZeroMemory(buffer.GetBuffer()); }
    }
}
