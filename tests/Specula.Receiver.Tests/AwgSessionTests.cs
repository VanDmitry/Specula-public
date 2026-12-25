using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Org.BouncyCastle.Crypto.Parameters;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed class AwgSessionTests
{
    const string Report="SPECULA-1\n1770000000000\n123.45\n0.14\n123456\n103\n4096\n";
    static readonly string Digest=new('A',64);

    [Theory]
    [InlineData("299","peer_busy")]
    [InlineData("300",null)]
    [InlineData("86400",null)]
    [InlineData("-100","peer_state_unverified")]
    [InlineData("301\nextra","peer_state_unverified")]
    [InlineData("2147483648","peer_state_unverified")]
    public async Task PeerReceiptOnlyAuthorizesItsOwnRoundAndKey(string seconds,string? reason)
    {
        var peer=new PeerCheck();
        var round=Guid.NewGuid();
        var pending=peer.Begin(round);
        var waiting=peer.Blocked(round,Digest,300,default);
        Assert.False(waiting.IsCompleted);
        PeerCheck.Proof? proof=null;
        var sample=PeerCheck.Parse(Report+$"SPECULA-AWG-2 {Digest} {seconds}\n",
            DateTimeOffset.UtcNow,50,[],p=>proof=p);
        Assert.Equal("ssh_sample",sample.Code);
        Assert.DoesNotContain(Digest,JsonSerializer.Serialize(sample));
        pending.SetResult(proof);
        Assert.Equal(reason,await waiting);
        Assert.Equal("peer_state_unverified",await peer.Blocked(Guid.NewGuid(),Digest,300,default));
        Assert.Equal("peer_state_unverified",await peer.Blocked(round,new string('B',64),300,default));
        if (seconds=="300") Assert.Equal("peer_busy",await peer.Blocked(round,Digest,600,default));
    }

    [Fact]
    public async Task IdleWaitCancellationDoesNotAssertAnAttempt()
    {
        var peer=new PeerCheck();
        var round=Guid.NewGuid();
        peer.Begin(round);
        using var limit=new CancellationTokenSource();
        var wait=peer.Blocked(round,Digest,300,limit.Token);
        Assert.False(wait.IsCompleted);
        limit.Cancel();
        var stopped=await Assert.ThrowsAsync<ProbeCancellation>(()=>wait);
        Assert.Equal("awg_idle",stopped.Phase);
        Assert.Equal(limit.Token,stopped.CancellationToken);
        Assert.Equal("peer_state_unverified",peer.CheckNow(round,Digest,300));
    }

    [Fact]
    public async Task RecheckAtLaunchRejectsStaleOrReplacedProof()
    {
        var peer=new PeerCheck();
        var round=Guid.NewGuid();
        var first=peer.Begin(round);
        Assert.Equal("peer_state_unverified",peer.CheckNow(round,Digest,300));
        first.SetResult(new(Digest,450,Stopwatch.GetTimestamp()));
        Assert.Null(await peer.Blocked(round,Digest,300,default));
        Assert.Null(peer.CheckNow(round,Digest,300));
        Assert.Equal("peer_busy",peer.CheckNow(round,Digest,600));
        Assert.Equal("peer_state_unverified",peer.CheckNow(round,string.Empty,300));
        var next=Guid.NewGuid();
        var second=peer.Begin(next);
        Assert.Equal("peer_state_unverified",peer.CheckNow(round,Digest,300));
        second.SetResult(new(Digest,450,Stopwatch.GetTimestamp()-16*Stopwatch.Frequency));
        Assert.Equal("peer_state_unverified",peer.CheckNow(next,Digest,300));
        peer.Begin(next).SetCanceled();
        Assert.Equal("peer_state_unverified",peer.CheckNow(next,Digest,300));
    }

    [Fact]
    public async Task LostSupersededOrExpiredProofCannotLaunch()
    {
        var peer=new PeerCheck();
        var r=Guid.NewGuid();
        var first=peer.Begin(r);
        var check=peer.Blocked(r,Digest,300,default);
        var next=Guid.NewGuid();
        var pending=peer.Begin(next);
        first.SetResult(new(Digest,850,Stopwatch.GetTimestamp()));
        Assert.Equal("peer_state_unverified",await check);
        pending.SetResult(new(Digest,850,Stopwatch.GetTimestamp()-16*Stopwatch.Frequency));
        Assert.Equal("peer_state_unverified",await peer.Blocked(next,Digest,300,default));
        Assert.Equal("ssh_sample",PeerCheck.Parse(Report,DateTimeOffset.UtcNow,100,[],
            _=>Assert.Fail("seven lines cannot authorize AWG")).Code);
        Assert.Equal("ssh_invalid_sample",PeerCheck.Parse(Report.Replace("123.45","-1")+
            $"SPECULA-AWG-2 {Digest} 800\n",DateTimeOffset.UtcNow,100,[],
            _=>Assert.Fail("invalid metrics cannot authorize AWG")).Code);
    }

    [Fact]
    public async Task OnlyAnExplicitUnexpiredLocalBindingCanReachPreflight()
    {
        if (!OperatingSystem.IsWindows()) return;
        var home=new RuntimeState(Directory.CreateTempSubdirectory("specula-awg-").FullName);
        try { await Exercise(home); }
        finally { Directory.Delete(home.Root,true); }
    }

    [SupportedOSPlatform("windows")]
    private static async Task Exercise(RuntimeState home)
    {
        var node=home.Initialize();
        home.Decide(node,"accepted");
        var id=Guid.NewGuid();
        var target=new SshTarget("192.0.2.1","specula-metrics",SshTarget.MetricsStore);
        var settings=new Settings { Ssh=target,AwgBinding=id };
        var without=settings with {AwgBinding=null};
        var disabled=RestrictedMetrics.Probes(home,without);
        Assert.False(Assert.Single(disabled,p=>p.Id==Channel.Awg).Available);
        Assert.NotEqual(settings.Profile,without.Profile);
        Assert.Throws<InvalidDataException>(()=>(settings with {Ssh=null}).Validate());
        Assert.Throws<InvalidDataException>(()=>(settings with {TimeoutSeconds=5}).Validate());
        var policy=new Policy(1,1,DateTimeOffset.UtcNow,180,15,3,100000,12,null,null,null,null);
        Assert.Null(policy.Bind(settings).AwgBinding);
        var probes=RestrictedMetrics.Probes(home,settings);
        var ssh=Assert.IsType<RestrictedMetrics>(Assert.Single(probes,p=>p.Id==Channel.Server));
        var awg=Assert.IsType<AwgSession>(Assert.Single(probes,p=>p.Id==Channel.Awg));
        var round=Guid.NewGuid();
        Assert.Equal("agent_configuration",(await awg.MeasureAsync(round,default)).Code);
        byte[] key=RandomNumberGenerator.GetBytes(32);
        var pub=new X25519PrivateKeyParameters(key,0).GeneratePublicKey().GetEncoded();
        var request=JsonSerializer.SerializeToUtf8Bytes(new {
            Source="192.0.2.2",Interface=5000,Endpoint="192.0.2.1:10000",
            Address="10.0.0.2",Allowed="198.51.100.1/32",Echo="198.51.100.1",
            Expected="192.0.2.1",Host="test.invalid",Certificate=Array.Empty<byte>(),
            Private=key,Server=RandomNumberGenerator.GetBytes(32),PSK=RandomNumberGenerator.GetBytes(32),
            Options=new { }
        });
        var now=DateTimeOffset.UtcNow;
        var permit=new AwgSession.Permit(1,node,id,home.Consent!.AcceptedAtUtc!.Value,now,now.AddHours(1),
            target.Host,Guid.NewGuid(),"192.0.2.2",5000,pub,request);
        Assert.False(AwgSession.Valid(permit with {ClientPublic=RandomNumberGenerator.GetBytes(32)}));
        Assert.False(AwgSession.Valid(permit with {PhysicalIndex=5001}));
        var metrics=new RestrictedMetrics.Binding(1,node,permit.ConsentUtc,target.Host,[],[],[]);
        using var cancelled=new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>
            AwgSession.PrepareAsync(home,metrics,permit,cancelled.Token));
        foreach (var other in new[] {metrics, metrics with {Node=Guid.NewGuid()},
            metrics with {ConsentUtc=now.AddDays(-1)},metrics with {Host="192.0.2.3"}})
            await Assert.ThrowsAsync<InvalidDataException>(()=>AwgSession.PrepareAsync(home,other,permit,default));
        Assert.False(File.Exists(AwgSession.FileName(home,id)));
        Assert.False(File.Exists(RestrictedMetrics.FileName(home)));
        Assert.False(File.Exists(home.PathFor("awg-unresolved")));
        var path=AwgSession.FileName(home,id);
        File.WriteAllBytes(path,AwgSession.Seal(permit with {UntilUtc=now.AddSeconds(1)}));
        Assert.Equal("agent_configuration",(await awg.MeasureAsync(round,default)).Code);
        File.WriteAllBytes(path,AwgSession.Seal(permit));
        Assert.Equal("peer_state_unverified",(await awg.MeasureAsync(round,default)).Code);
        var digest=Convert.ToHexString(SHA256.HashData(pub));
        ssh.Peer.Begin(round).SetResult(new(digest,12,Stopwatch.GetTimestamp()));
        var busy=await awg.MeasureAsync(round,default);
        Assert.Equal(ProbeState.Skipped,busy.State);
        Assert.Equal("peer_busy",busy.Code);
        Assert.Null(busy.Metrics);
        ssh.Peer.Begin(round).SetResult(new(digest,500,Stopwatch.GetTimestamp()));
        Assert.Equal("interface_mismatch",(await awg.MeasureAsync(round,default)).Code);
        home.SetMode("paused");
        Assert.Equal("agent_configuration",(await awg.MeasureAsync(round,default)).Code);
        CryptographicOperations.ZeroMemory(key);
        CryptographicOperations.ZeroMemory(request);
    }
}
