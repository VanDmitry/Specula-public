using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Utilities;
using Org.BouncyCastle.Security;

namespace Specula.Receiver.Tests;

public sealed class MetricsTests
{
    static SshTarget Target => new("192.0.2.1","specula-metrics",SshTarget.MetricsStore);
    const string Valid="SPECULA-1\n1770000000000\n123.45\n0.14\n123456\n103\n4096\n";

    [Theory]
    [InlineData("123.45","NA")]
    [InlineData("123.45","")]
    [InlineData("0.14","NaN")]
    [InlineData("123456","1,222")]
    [InlineData("123456","-1")]
    [InlineData("103","1.2")]
    [InlineData("4096","4096\nunknown")]
    [InlineData("4096","4096\n")]
    [InlineData("1770000000000","0")]
    [InlineData("SPECULA-1","SPECULA-2")]
    public void MalformedFrameCannotProduceMetrics(string from,string to)
    {
        var result=SshProbe.ParseSample(Valid.Replace(from,to),DateTimeOffset.UtcNow,42,new());
        Assert.Equal(ProbeState.Unavailable,result.State);
        Assert.Equal("ssh_invalid_sample",result.Code);
        Assert.Null(result.Metrics);
    }

    [Fact]
    public void OptionalCountersDoNotInvalidateRequiredReadings()
    {
        var result=SshProbe.ParseSample(Valid.Replace("103\n4096","NA\nNA"),DateTimeOffset.UtcNow,42,new());
        Assert.Equal(ProbeState.Healthy,result.State);
        Assert.Equal(123.45,result.Metrics!["uptime_seconds"]);
        Assert.False(result.Metrics.ContainsKey("conntrack_max"));
        Assert.Equal(42,result.Metrics["ssh_ms"]);
    }

    [Fact]
    public void NoDowngradeToFilesystemOrArbitraryDestination()
    {
        var settings = new Settings { Ssh=Target };
        settings.Validate();
        Assert.NotEqual(settings.Profile, (settings with { Ssh=Target with {KnownHosts=Path.GetFullPath("known")} }).Profile);
        foreach (var bad in new[] { Target with {Host="localhost"},Target with {Host="127.0.0.1"},
            Target with {Port=2022},Target with {User="other"},Target with {HostKeyAlias="alias"},
            Target with {IdentityFile=Path.GetFullPath("file")},Target with { SourceAddress="192.0.2.5" } })
            Assert.Throws<InvalidDataException>(() => (settings with { Ssh=bad }).Validate());
        Assert.False(Assert.Single(RuntimePaths.CreateProbes(settings,true),p=>p.Id==Channel.Server).Available);
    }

    [Fact]
    public async Task ExactNodeConsentPinAndRuntimeAreRequired()
    {
        if (!OperatingSystem.IsWindows()) return;
        var home=new RuntimeState(Directory.CreateTempSubdirectory("specula-metrics-").FullName);
        try { await Check(home); }
        finally { Directory.Delete(home.Root,true); }
    }

    [SupportedOSPlatform("windows")]
    static async Task Check(RuntimeState home)
    {
        var node=home.Initialize();
        home.Decide(node,"accepted");
        var settings=new Settings { Ssh=Target,DnsName="example.invalid" };
        var legacy=settings with { Ssh=Target with {KnownHosts=Path.Combine(home.Root,"known")} };
        LocalObservation.SaveChoice(home,legacy,true);
        Assert.False(LocalObservation.HasDnsPermission(home,settings));
        var probes=RestrictedMetrics.Probes(home,settings with {DnsName=null});
        Assert.Equal(6,probes.Count);
        var probe=Assert.IsType<RestrictedMetrics>(Assert.Single(probes,p=>p.Id==Channel.Server));
        async Task Denied()
        {
            var r=await probe.MeasureAsync(Guid.NewGuid(),default);
            Assert.Equal("ssh_known_hosts_missing",r.Code);
            Assert.Null(r.Metrics);
            Assert.Null(r.Evidence);
        }
        await Denied();
        byte[] pin=[.."\0\0\0\u000bssh-ed25519\0\0\0 "u8,..RandomNumberGenerator.GetBytes(32)];
        Assert.True(RestrictedMetrics.Matches(pin,"ssh-ed25519",pin.ToArray()));
        Assert.False(RestrictedMetrics.Matches(pin,"rsa",pin));
        Assert.False(RestrictedMetrics.Matches(pin,"ssh-ed25519",pin[..^1]));
        var order=new RestrictedMetrics.Binding(1,node,home.Consent!.AcceptedAtUtc!.Value,Target.Host,
            pin,pin,RandomNumberGenerator.GetBytes(256));
        Assert.Throws<InvalidDataException>(()=>RestrictedMetrics.Seal(order));
        File.WriteAllBytes(RestrictedMetrics.FileName(home),RandomNumberGenerator.GetBytes(256));
        await Denied();
        // A valid encrypted file makes the subsequent denial tests meaningful.
        // Never dial a network endpoint in these tests.
        var client = new Ed25519PrivateKeyParameters(new SecureRandom());
        var binary = OpenSshPrivateKeyUtilities.EncodePrivateKey(client);
        var pem = Encoding.ASCII.GetBytes("-----BEGIN OPENSSH PRIVATE KEY-----\n"+
            Convert.ToBase64String(binary,Base64FormattingOptions.InsertLineBreaks)+"\n-----END OPENSSH PRIVATE KEY-----\n");
        var valid = order with {
            Client=OpenSshPublicKeyUtilities.EncodePublicKey(client.GeneratePublicKey()),
            PrivateKey=pem
        };
        try
        {
            var sealedBytes=RestrictedMetrics.Seal(valid);
            Assert.Equal(-1,sealedBytes.AsSpan().IndexOf(pem.AsSpan()));
            var restored=RestrictedMetrics.Open(sealedBytes,node);
            try { Assert.True(CryptographicOperations.FixedTimeEquals(pem,restored.PrivateKey)); }
            finally { CryptographicOperations.ZeroMemory(restored.PrivateKey); }
            Assert.Throws<CryptographicException>(()=>RestrictedMetrics.Open(sealedBytes,Guid.NewGuid()));
            File.WriteAllBytes(RestrictedMetrics.FileName(home),RestrictedMetrics.Seal(
                valid with {ConsentUtc=valid.ConsentUtc.AddMinutes(-1)}));
            await Denied();
            File.WriteAllBytes(RestrictedMetrics.FileName(home),RestrictedMetrics.Seal(
                valid with {Host="192.0.2.2"}));
            await Denied();
            File.WriteAllBytes(RestrictedMetrics.FileName(home),sealedBytes);
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>probe.MeasureAsync(Guid.NewGuid(),cancel.Token));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(binary);
            CryptographicOperations.ZeroMemory(pem);
        }
        home.SetMode("paused");
        await Denied();
        home.Decide(node,"withdrawn");
        await Denied();
    }
}
