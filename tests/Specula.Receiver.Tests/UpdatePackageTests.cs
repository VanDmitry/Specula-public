using System.Security.Cryptography;
using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed class UpdatePackageTests : IDisposable
{
    readonly ECDsa publisher=ECDsa.Create(ECCurve.NamedCurves.nistP256);
    readonly ECDsa release=ECDsa.Create(ECCurve.NamedCurves.nistP256);
    readonly DirectoryInfo root=Directory.CreateTempSubdirectory("specula-update-");
    readonly byte[] payload=RandomNumberGenerator.GetBytes(139201);
    readonly UpdateBaseline local=new("NodeA","0.1.16",1,7);
    readonly Clock clock=new();
    readonly UpdatePackage verifier;
    readonly UpdateManifest candidate;
    sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now=DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow()=>Now;
    }

    public UpdatePackageTests()
    {
        // Deliberately invalid executable, independent of the random body.
        Array.Clear(payload,0,64);
        verifier=new(publisher.ExportSubjectPublicKeyInfo(),release.ExportSubjectPublicKeyInfo(),clock);
        candidate=new(1,"SPECULA","win-x64","NodeA",local.Installed,"0.1.18",1,8,clock.Now,clock.Now.AddHours(1),
            "SPECULA-Partner-Setup-0.1.18.exe",payload.Length,Convert.ToHexString(SHA256.HashData(payload)));
    }

    public void Dispose()
    {
        publisher.Dispose();
        release.Dispose();
        root.Delete(true);
    }

    Task<UpdateManifest> Check(UpdateManifest m,Stream input,long free=300000,byte[]? signature=null,
        byte[]? body=null,byte[]? author=null,CancellationToken cancel=default)
    {
        byte[] bytes=JsonSerializer.SerializeToUtf8Bytes(m,Wire.Options);
        return verifier.CheckSignaturesAsync(local,body??bytes,author??publisher.SignData(bytes,HashAlgorithmName.SHA256),
            signature??release.SignData(payload,HashAlgorithmName.SHA256),input,root.FullName,free,100000,cancel);
    }

    [Fact]
    public async Task ValidBytesAreCheckedAndNoLaunchableFileRemains()
    {
        using var source=new MemoryStream(payload);
        Assert.Equal(candidate,await Check(candidate,source,payload.Length+100000));
        Assert.Equal(source.Length,source.Position);
        Assert.Empty(root.EnumerateFileSystemInfos());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValidSignaturesOnNonSetupDoNotAuthorizeAnUpdate(bool brokenHeader)
    {
        if(!OperatingSystem.IsWindows()) return;
        if(brokenHeader)
        {
            payload[0]=(byte)'M';
            payload[1]=(byte)'Z';
            Array.Fill(payload,(byte)255,60,4);
        }
        string file=Path.Combine(root.FullName,candidate.File);
        File.WriteAllBytes(file,payload);
        var m=candidate with{Sha256=Convert.ToHexString(SHA256.HashData(payload))};
        byte[] body=JsonSerializer.SerializeToUtf8Bytes(m,Wire.Options);
        await Assert.ThrowsAsync<InvalidDataException>(()=>verifier.CheckLocalAsync(local,body,
            publisher.SignData(body,HashAlgorithmName.SHA256),release.SignData(payload,HashAlgorithmName.SHA256),
            file,root.FullName,300000,100000,default));
        Assert.Single(root.EnumerateFiles());
    }

    [Fact]
    public void OnlyLocalRegularSetupFilesAreAccepted()
    {
        if(!OperatingSystem.IsWindows()) return;
        foreach(var path in new[]{@"\\unavailable.invalid\share\file", @"\\?\C:\file", @"C:\file:stream",
            "relative.exe",root.FullName})
            Assert.Throws<InvalidDataException>(()=>UpdatePackage.LocalPath(path,false));
        string file=Path.Combine(root.FullName,candidate.File);
        File.WriteAllBytes(file,payload);
        Assert.Equal(file,UpdatePackage.LocalPath(file,false));
        Assert.Throws<InvalidDataException>(()=>UpdatePackage.LocalPath(file,true));
    }

    [Fact]
    public async Task WrongScopeOrReplayRejectedBeforeReadingPayload()
    {
        using var source=new MemoryStream(payload);
        foreach(var m in new[]{
            candidate with{Product="other"},candidate with{Platform="win-arm64"},
            candidate with{Group="StationB"},candidate with{From="0.1.15"},candidate with{ReceiverProtocol=2},
            candidate with{Revision=7},candidate with{Revision=6},candidate with{Schema=2},
            candidate with{Target="0.1.16",File="SPECULA-Partner-Setup-0.1.16.exe"},
            candidate with{Target="0.1.15",File="SPECULA-Partner-Setup-0.1.15.exe"},
            candidate with{Target="0.1.018",File="SPECULA-Partner-Setup-0.1.018.exe"},
            candidate with{IssuedUtc=clock.Now.AddSeconds(1)},candidate with{ExpiresUtc=clock.Now},
            candidate with{File="../setup.exe"},candidate with{Length=0},candidate with{Length=long.MaxValue},
            candidate with{Sha256=new string('Z',64)}
        }) await Assert.ThrowsAsync<InvalidDataException>(()=>Check(m,source));
        await Assert.ThrowsAsync<IOException>(()=>Check(candidate,source,payload.Length+99999));
        Assert.Equal(0,source.Position);
        Assert.Empty(root.EnumerateFileSystemInfos());
    }

    [Fact]
    public async Task MetadataAndPackageCannotSubstituteForOneAnother()
    {
        using var source=new MemoryStream(payload);
        byte[] bytes=JsonSerializer.SerializeToUtf8Bytes(candidate,Wire.Options);
        var pin=release.ExportSubjectPublicKeyInfo();
        Assert.Throws<CryptographicException>(()=>new UpdatePackage(pin,pin,clock));
        await Assert.ThrowsAsync<CryptographicException>(()=>Check(candidate,source,body:[..bytes,32]));
        await Assert.ThrowsAsync<CryptographicException>(()=>Check(candidate,source,
            author:release.SignData(bytes,HashAlgorithmName.SHA256)));
        await Assert.ThrowsAsync<InvalidDataException>(()=>Check(candidate,source,signature:[]));
        Assert.Equal(0,source.Position);
        await Assert.ThrowsAsync<CryptographicException>(()=>Check(candidate,source,
            signature:publisher.SignData(payload,HashAlgorithmName.SHA256)));
        var changed=payload.ToArray();
        changed[^1]^=1;
        using var corrupt=new MemoryStream(changed);
        await Assert.ThrowsAsync<CryptographicException>(()=>Check(candidate,corrupt));
        corrupt.Position=0;
        var replacement=candidate with{Sha256=Convert.ToHexString(SHA256.HashData(changed))};
        await Assert.ThrowsAsync<CryptographicException>(()=>Check(replacement,corrupt));
        Assert.Empty(root.EnumerateFileSystemInfos());
    }

    sealed class Interrupt(byte[] data,Action interrupt) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken cancellationToken=default)
        {
            if(Position>0) interrupt();
            return base.ReadAsync(buffer,cancellationToken);
        }
    }

    [Fact]
    public async Task InterruptedExcessAndExpiredDownloadsLeaveNoCandidate()
    {
        using var cut=new MemoryStream(payload[..^1]);
        using var extra=new MemoryStream([..payload,0]);
        await Assert.ThrowsAsync<EndOfStreamException>(()=>Check(candidate,cut));
        await Assert.ThrowsAsync<InvalidDataException>(()=>Check(candidate,extra));
        using var stop=new CancellationTokenSource();
        using var interrupted=new Interrupt(payload,stop.Cancel);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>Check(candidate,interrupted,cancel:stop.Token));
        using var stale=new Interrupt(payload,()=>clock.Now=candidate.ExpiresUtc);
        await Assert.ThrowsAsync<InvalidDataException>(()=>Check(candidate,stale));
        Assert.Empty(root.EnumerateFileSystemInfos());
    }
}
