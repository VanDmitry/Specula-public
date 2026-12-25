using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Runtime.Versioning;

namespace Specula;

// Enrolled locally, never obtained from a centre or supplied on the command line.
[SupportedOSPlatform("windows")]
internal sealed class PhysicalPermit : IDisposable
{
    internal sealed record Request(Guid Round,string Channel);
    internal sealed record Reply(Request Request,ProbeResult Result,XrayPhase? Phase);
    internal static readonly string Folder=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Programs","Specula-Partner","CLI");
    internal static readonly string Worker=Path.Combine(Folder,"Specula.Physical.exe");
    internal static string FileFor(RuntimeState home)=>home.PathFor("physical-v1")+".dpapi";
    readonly List<FileStream> held=[];
    FileStream Hold(string path)
    {
        if(File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))throw new InvalidDataException();
        var stream=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        held.Add(stream);
        return stream;
    }
    static string Hash(Stream input)=>Convert.ToHexString(SHA256.HashData(input));
    public void Dispose(){foreach(var f in held)f.Dispose();}
    internal void Verify(RuntimeState home,bool worker)
    {
        string exe=worker?Worker:Path.Combine(Folder,"Specula.Cli.exe");
        if(!string.Equals(Environment.ProcessPath,exe,StringComparison.OrdinalIgnoreCase) ||
           !string.Equals(home.Root,RuntimePaths.Root,StringComparison.OrdinalIgnoreCase) ||
           home.Identity is not {} id || !home.CanCollect(id.NodeId) ||
           File.GetAttributes(Folder).HasFlag(FileAttributes.ReparsePoint))throw new InvalidDataException();
        var entropy=Encoding.ASCII.GetBytes("Specula/physical-v1/"+id.NodeId.ToString("N"));
        using var input=Hold(FileFor(home));
        if(input.Length is <1 or >2048)throw new InvalidDataException();
        byte[] cipher=new byte[input.Length];
        input.ReadExactly(cipher);
        var pin=ProtectedData.Unprotect(cipher,entropy,DataProtectionScope.CurrentUser);
        var manifest=Hold(Path.Combine(Path.GetDirectoryName(Folder)!,"installed.json"));
        if(manifest.Length>1024*1024 || !CryptographicOperations.FixedTimeEquals(pin,
          SHA256.HashData(Encoding.ASCII.GetBytes(Hash(manifest)+Hash(Hold(home.Config))))))throw new InvalidDataException();
        manifest.Position=0;
        using var json=JsonDocument.Parse(manifest);
        var inventory=json.RootElement.GetProperty("Files").EnumerateArray()
            .ToDictionary(f=>f.GetProperty("Path").GetString()!,f=>f.GetProperty("Sha256").GetString());
        foreach(var name in new[]{"Specula.Physical.exe","Specula.Physical.dll","Specula.Physical.runtimeconfig.json",
                "Specula.Physical.deps.json","Specula.Core.dll","Specula.Cli.exe","Specula.Cli.dll",
                "System.Security.Cryptography.ProtectedData.dll"})
            if(!inventory.TryGetValue(Path.Combine("CLI",name),out var expected) ||
                Hash(Hold(Path.Combine(Folder,name)))!=expected)throw new InvalidDataException();
    }
}
