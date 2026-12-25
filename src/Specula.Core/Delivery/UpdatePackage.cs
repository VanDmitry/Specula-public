using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;

namespace Specula.Delivery;

// Config, relay certificates and delivery tokens have no signing authority.
// Two independent local pins authenticate the exact metadata and package bytes.
internal sealed record UpdateManifest(int Schema,string Product,string Platform,string Group,
    string From,string Target,int ReceiverProtocol,long Revision,DateTimeOffset IssuedUtc,
    DateTimeOffset ExpiresUtc,string File,long Length,string Sha256);

internal sealed record UpdateBaseline(string Group,string Installed,int ReceiverProtocol,long LastRevision);

internal sealed class UpdatePackage
{
    const long Limit=512L*1024*1024;
    readonly byte[] metadataPin,packagePin;
    readonly TimeProvider clock;

    static ECDsa Import(byte[] pin)
    {
        var key=ECDsa.Create();
        try
        {
            key.ImportSubjectPublicKeyInfo(pin,out int used);
            if(used!=pin.Length || key.ExportParameters(false).Curve.Oid.Value!=ECCurve.NamedCurves.nistP256.Oid.Value)
                throw new CryptographicException();
            return key;
        }
        catch { key.Dispose(); throw; }
    }

    internal UpdatePackage(byte[] metadataPin,byte[] packagePin,TimeProvider clock)
    {
        using var a=Import(metadataPin);
        using var b=Import(packagePin);
        this.metadataPin=a.ExportSubjectPublicKeyInfo();
        this.packagePin=b.ExportSubjectPublicKeyInfo();
        if(this.metadataPin.AsSpan().SequenceEqual(this.packagePin)) throw new CryptographicException();
        this.clock=clock;
    }

    static Version Parse(string value)
    {
        if(!Version.TryParse(value,out var v) || v.Build<0 || v.Revision!=-1 ||
            v.Major>255 || v.Minor>255 || v.Build>65535 || v.ToString(3)!=value)
            throw new InvalidDataException();
        return v;
    }

    void Validate(UpdateManifest m,UpdateBaseline local)
    {
        var now=clock.GetUtcNow();
        if(m.Schema!=1 || m.Product!="SPECULA" || m.Platform!="win-x64" ||
            m.Group is not ("NodeA" or "StationB" or "Pilot" or "Stable") || m.Group!=local.Group ||
            local.LastRevision<0 || m.Revision<=local.LastRevision || m.ReceiverProtocol<1 ||
            m.ReceiverProtocol!=local.ReceiverProtocol || m.From!=local.Installed || Parse(m.Target)<=Parse(m.From) ||
            m.IssuedUtc.Offset!=TimeSpan.Zero || m.ExpiresUtc.Offset!=TimeSpan.Zero ||
            m.IssuedUtc<=DateTimeOffset.UnixEpoch || m.IssuedUtc>now || now>=m.ExpiresUtc ||
            m.File!=$"SPECULA-Partner-Setup-{m.Target}.exe" || m.Length is <1 or >Limit ||
            m.Sha256 is not {Length:64} || !m.Sha256.All(char.IsAsciiHexDigitUpper))
            throw new InvalidDataException();
    }

    // A correctly signed older executable must not become an upgrade by
    // relabelling or renaming it. Use a held, read-only local file.
    internal static void CheckIdentity(FileStream local,string target)
    {
        if(local.CanWrite || local.Position!=0) throw new InvalidDataException();
        try
        {
            using var pe=new PEReader(local,PEStreamOptions.LeaveOpen);
            if(pe.PEHeaders.CoffHeader.Machine!=Machine.Amd64 ||
                pe.PEHeaders.PEHeader?.Subsystem!=Subsystem.WindowsGui ||
                pe.PEHeaders.IsDll) throw new InvalidDataException();
        }
        catch(BadImageFormatException ex) { throw new InvalidDataException("Неверный формат установщика.",ex); }
        var version=FileVersionInfo.GetVersionInfo(local.Name);
        if(version.ProductName!="SPECULA-Setup" || version.ProductVersion!=target ||
            version.OriginalFilename!="SPECULA-Setup.dll" || version.FileVersion!=target+".0")
            throw new InvalidDataException();
    }

    // Reject network and device paths before any filesystem query. Check
    // each parent in order, never entering a redirected directory.
    internal static string LocalPath(string path,bool directory)
    {
        if(!Path.IsPathFullyQualified(path)) throw new InvalidDataException();
        if(OperatingSystem.IsWindows() &&
            (path.Length<3 || !char.IsAsciiLetter(path[0]) || path[1]!=':' ||
             path[2] is not ('\\' or '/') || path.AsSpan(2).Contains(':') ||
             new DriveInfo(path[..3]).DriveType!=DriveType.Fixed)) throw new InvalidDataException();
        var full=Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        int root=Path.GetPathRoot(full)!.Length;
        if(full.Length<=root) throw new InvalidDataException();
        for(int i=root;i<=full.Length;i++)
        {
            if(i!=full.Length && full[i]!=Path.DirectorySeparatorChar) continue;
            var attr=File.GetAttributes(full[..i]);
            if(attr.HasFlag(FileAttributes.ReparsePoint) ||
                attr.HasFlag(FileAttributes.Directory)!=(directory || i<full.Length))
                throw new InvalidDataException();
        }
        return full;
    }

    // Read-only preflight of an existing local setup. No command, URL or
    // path is accepted from the manifest. Installation requires a fresh check.
    internal async Task<UpdateManifest> CheckLocalAsync(UpdateBaseline local,byte[] metadata,byte[] metadataSignature,
        byte[] packageSignature,string setup,string privateFolder,long availableBytes,long reserveBytes,
        CancellationToken token,Action<UpdateManifest>? authenticated=null)
    {
        if(!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        setup=LocalPath(setup,false);
        await using var file=new FileStream(setup,FileMode.Open,FileAccess.Read,FileShare.Read);
        var manifest=await CheckSignaturesAsync(local,metadata,metadataSignature,packageSignature,file,
            privateFolder,availableBytes,reserveBytes,token,authenticated);
        if(Path.GetFileName(setup)!=manifest.File) throw new InvalidDataException();
        file.Position=0;
        CheckIdentity(file,manifest.Target);
        token.ThrowIfCancellationRequested();
        Validate(manifest,local);
        return manifest;
    }

    // Only a private staging file is created. Signature validation alone
    // cannot establish that the received bytes are a compatible executable.
    internal async Task<UpdateManifest> CheckSignaturesAsync(UpdateBaseline local,byte[] metadata,byte[] metadataSignature,
        byte[] packageSignature,Stream input,string privateFolder,long availableBytes,long reserveBytes,
        CancellationToken token,Action<UpdateManifest>? authenticated=null)
    {
        token.ThrowIfCancellationRequested();
        if(metadata.Length is <1 or >4096 || metadataSignature.Length!=64 || packageSignature.Length!=64)
            throw new InvalidDataException();
        byte[] signed=metadata.ToArray(),signature=packageSignature.ToArray();
        using var authority=Import(metadataPin);
        if(!authority.VerifyData(signed,metadataSignature,HashAlgorithmName.SHA256)) throw new CryptographicException();
        var manifest=Wire.Decode<UpdateManifest>(signed);
        Validate(manifest,local);
        authenticated?.Invoke(manifest);
        if(reserveBytes<0 || availableBytes<reserveBytes || availableBytes-reserveBytes<manifest.Length)
            throw new IOException("Недостаточно места для проверки и возврата.");
        privateFolder=LocalPath(privateFolder,true);
        string file=Path.Combine(privateFolder,Guid.NewGuid().ToString("N")+".part");
        await using var target=new FileStream(file,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,
            65536,FileOptions.Asynchronous|FileOptions.DeleteOnClose);
        var buffer=new byte[65536];
        long left=manifest.Length;
        while(left>0)
        {
            int read=await input.ReadAsync(buffer.AsMemory(0,(int)Math.Min(left,buffer.Length)),token);
            if(read==0) throw new EndOfStreamException();
            await target.WriteAsync(buffer.AsMemory(0,read),token);
            left-=read;
        }
        if(await input.ReadAsync(buffer.AsMemory(0,1),token)!=0) throw new InvalidDataException();
        await target.FlushAsync(token);
        if(target.Length!=manifest.Length) throw new InvalidDataException();
        target.Position=0;
        var digest=await SHA256.HashDataAsync(target,token);
        using var release=Import(packagePin);
        if(!CryptographicOperations.FixedTimeEquals(digest,Convert.FromHexString(manifest.Sha256)) ||
            !release.VerifyHash(digest,signature)) throw new CryptographicException();
        token.ThrowIfCancellationRequested();
        Validate(manifest,local);
        return manifest;
    }
}
