using System.Security.Cryptography;
using System.Text.Json;

namespace Specula.Receiver.Tests;

public sealed class EchoCredentialTests
{
    [Fact]
    public async Task TokenBoundToNodeAddressTlsAndExactOriginOnly()
    {
        if(!OperatingSystem.IsWindows())return;
        var temp=Directory.CreateTempSubdirectory();
        try
        {
            var home=new RuntimeState(temp.FullName);
            var node=home.Initialize();
            var url=new Uri("https://control.invalid:8443/echo");
            const string ip="192.0.2.1";
            var der=RandomNumberGenerator.GetBytes(128);
            var random=RandomNumberGenerator.GetBytes(32);
            var scope=EchoCredential.Scope(node,url,ip,der);
            Assert.Null(EchoCredential.For(home,ip));
            File.WriteAllBytes(EchoCredential.FileFor(home),ProtectedData.Protect(random,scope,DataProtectionScope.CurrentUser));
            var read=EchoCredential.For(home,ip)!;
            Assert.True(read(url,der)==Convert.ToHexStringLower(random));
            Assert.Throws<CryptographicException>(()=>read(url,[1]));
            var otherAddress=EchoCredential.For(home,"192.0.2.2")!;
            Assert.Throws<CryptographicException>(()=>otherAddress(url,der));
            foreach(string other in new[]{"http://control.invalid:8443/echo","https://control.invalid/echo",
                    "https://control.invalid:8443/echo?x","https://control.invalid:8443/admin","https://other.invalid:8443/echo"})
                Assert.Throws<CryptographicException>(()=>read(new Uri(other),der));
            var round=Guid.NewGuid();
            var raw=JsonSerializer.SerializeToUtf8Bytes(new {Host=url.Host,Echo=ip,Certificate=der});
            using var stream=new MemoryStream();
            await EchoCredential.WriteAwg(home,raw,round,stream,CancellationToken.None);
            using var payload=JsonDocument.Parse(stream.ToArray());
            Assert.True(payload.RootElement.GetProperty("Bearer").GetString()==read(url,der));
            Assert.Equal(round.ToString("N"),payload.RootElement.GetProperty("Round").GetString());
            stream.SetLength(0);
            await EchoCredential.WriteAwg(home,raw,Guid.Empty,stream,CancellationToken.None);
            Assert.True(stream.ToArray().SequenceEqual(raw));
            Checkpoint.Save(home.PathFor("node"),new Node(Guid.NewGuid()));
            Assert.Throws<CryptographicException>(()=>read(url,der));
        }
        finally { temp.Delete(true); }
    }
}
