using System.Runtime.Versioning;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Utilities;
using Org.BouncyCastle.Security;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed class ActivationTests : IDisposable
{
    readonly RuntimeState home=new(Directory.CreateTempSubdirectory("specula-activate-").FullName);
    public void Dispose()=>Directory.Delete(home.Root,true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SwitchAndRestorePreserveLocalHistoryAndConsent(bool dns)
    {
        if(OperatingSystem.IsWindows()) await Exercise(dns);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecoverAfterPreparerExitOnlyForMatchingPausedInstallation(bool dns)
    {
        if(OperatingSystem.IsWindows()) await Exercise(dns,true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AddPhysicalControlAfterWorkingAndRestore(bool dns)
    {
        if(OperatingSystem.IsWindows()) await Exercise(dns,true,true);
    }

    // Optional integration pass uses the actual Release CLI in two separate
    // processes. Do not allow this test to select a working profile or binary.
    async Task RunCli(string action)
    {
        string cli=Path.GetFullPath("../../../../../src/Specula.Cli/bin/Release/net10.0-windows/win-x64/Specula.Cli.exe",
            AppContext.BaseDirectory);
        Assert.True(File.Exists(cli));
        var start=new ProcessStartInfo(cli) { WorkingDirectory=home.Root, UseShellExecute=false,
            CreateNoWindow=true, RedirectStandardOutput=true,RedirectStandardError=true,
            StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8,
            ArgumentList={"runtime",action} };
        start.Environment["SPECULA_D01_HOME"]=home.Root;
        using var child=Process.Start(start)!;
        try
        {
            var output=child.StandardOutput.ReadToEndAsync();
            var error=child.StandardError.ReadToEndAsync();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(0,child.ExitCode);
            Assert.Empty(await error);
            Assert.Contains(action=="check-rollback"?"Изменений нет":"Пауза сохранена",await output);
            Assert.DoesNotContain(home.Root,await output);
        }
        finally { if(!child.HasExited) {child.Kill();await child.WaitForExitAsync();} }
    }

    [SupportedOSPlatform("windows")]
    async Task Exercise(bool dns,bool restart=false,bool addDirect=false)
    {
        var node=home.Initialize();
        home.EnsureProfile();
        home.Decide(node,"accepted");
        var old=new Settings{DnsName=dns?"example.invalid":null,
            Direct=addDirect?null:new(new Uri("https://control.invalid/check"),"192.0.2.2","192.0.2.3",17,"192.0.2.4")};
        RuntimeState.SaveConfig(home.Config,old);
        if(dns) LocalObservation.SaveChoice(home,old,true);
        var decision=home.Consent!;
        var key=new Ed25519PrivateKeyParameters(new SecureRandom());
        var bytes=OpenSshPrivateKeyUtilities.EncodePrivateKey(key);
        var pem=Encoding.ASCII.GetBytes("-----BEGIN OPENSSH PRIVATE KEY-----\n"+
            Convert.ToBase64String(bytes,Base64FormattingOptions.InsertLineBreaks)+"\n-----END OPENSSH PRIVATE KEY-----\n");
        CryptographicOperations.ZeroMemory(bytes);
        var binding=new RestrictedMetrics.Binding(1,node,decision.AcceptedAtUtc!.Value,"192.0.2.1",
            [.."\0\0\0\u000bssh-ed25519\0\0\0 "u8,..RandomNumberGenerator.GetBytes(32)],
            OpenSshPublicKeyUtilities.EncodePublicKey(key.GeneratePublicKey()),pem);
        try
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>LocalActivation.PrepareAsync(home,
                binding with {Node=Guid.NewGuid()},null,default));
            using var plan=await LocalActivation.PrepareAsync(home,binding,null,default);
            Assert.Equal(dns,plan.NeedsDnsChoice);
            var proposed=plan.Preview(1,12);
            Assert.NotNull(proposed.Ssh);
            Assert.False(proposed.Awg);
            var legacy=RestrictedMetrics.FileName(home);
            File.WriteAllBytes(legacy,[42]);
            Assert.Throws<InvalidOperationException>(plan.ApplyPaused);
            Assert.Equal(old,Settings.Load(home.Config));
            home.SetMode("paused");
            Participation.Record(home,new Uri("https://127.0.0.1/"),"test-only");
            var link=Participation.Load(home);
            Assert.False(plan.NeedsDnsChoice);
            var choice=home.PathFor("dns-choice");
            var granted=dns?File.ReadAllBytes(choice):null;
            var pending=new Proposal(node,proposed);
            Checkpoint.Replace(home.PathFor("proposal"),JsonSerializer.SerializeToUtf8Bytes(pending,Wire.Options));
            Assert.Throws<InvalidOperationException>(plan.ApplyPaused);
            Checkpoint.Replace(home.PathFor("evaluated"),JsonSerializer.SerializeToUtf8Bytes(pending,Wire.Options));
            using(var lease=File.Open(Path.Combine(home.JournalPath,"collector.lock"),FileMode.CreateNew,
                FileAccess.ReadWrite,FileShare.None))
                Assert.Throws<InvalidOperationException>(plan.ApplyPaused);
            var changed=old with {TimeoutSeconds=21};
            RuntimeState.SaveConfig(home.Config,changed);
            Assert.Throws<InvalidOperationException>(plan.ApplyPaused);
            Assert.Throws<InvalidOperationException>(()=>RuntimeState.SaveConfig(home.Config,old,old));
            RuntimeState.SaveConfig(home.Config,old,changed);
            Assert.Single(Directory.GetFiles(Path.GetDirectoryName(legacy)!,"*.dpapi"));
            using(var busy=File.Open(home.Config+".lock",FileMode.OpenOrCreate,FileAccess.Write,FileShare.None))
                Assert.Throws<IOException>(plan.ApplyPaused);
            Assert.Equal(old,Settings.Load(home.Config));
            var slotFile=Assert.Single(Directory.GetFiles(Path.GetDirectoryName(legacy)!,"metrics-v1-*.dpapi"));
            var intact=File.ReadAllBytes(slotFile);
            File.WriteAllBytes(slotFile,[1,2,3]);
            Assert.Throws<InvalidDataException>(plan.ApplyPaused);
            Assert.Equal(old,Settings.Load(home.Config));
            Assert.Equal(new byte[]{1,2,3},File.ReadAllBytes(slotFile));
            File.WriteAllBytes(slotFile,intact);
            plan.ApplyPaused();
            var active=Settings.Load(home.Config);
            var slot=active.Ssh!.MetricsSlot!.Value;
            Assert.Equal(slotFile,RestrictedMetrics.FileName(home,slot));
            Assert.Equal(old,active with {Ssh=null});
            Assert.Equal(old,Settings.Load(home.Config+".1"));
            Assert.Contains("dpapi:metrics-v1",File.ReadAllText(home.Config));
            Assert.DoesNotContain("PRIVATE KEY",File.ReadAllText(home.Config));
            Assert.DoesNotContain(slot.ToString(),JsonSerializer.Serialize(proposed,Wire.Options));
            Assert.Throws<CryptographicException>(()=>RestrictedMetrics.Open(intact,node,Guid.NewGuid()));
            var opened=RestrictedMetrics.Open(intact,node,slot);
            try { Assert.True(CryptographicOperations.FixedTimeEquals(pem,opened.PrivateKey)); }
            finally { CryptographicOperations.ZeroMemory(opened.PrivateKey); }
            var probe=Assert.IsType<RestrictedMetrics>(RestrictedMetrics.Probes(home,active).Single(p=>p.Id==Channel.Server));
            Assert.Equal("ssh_known_hosts_missing",(await probe.MeasureAsync(Guid.NewGuid(),default)).Code);
            Assert.Equal(dns,LocalObservation.HasDnsPermission(home,active));
            Assert.False(plan.NeedsDnsChoice);
            Assert.Equal(granted,File.Exists(choice)?File.ReadAllBytes(choice):null);
            var proof=LocalObservation.TransitionPath(home,slot);
            Assert.Equal(dns,File.Exists(proof));
            var reopened=new RuntimeState(home.Root);
            LocalObservation.Authorize(reopened,Participation.ForResume(reopened));
            if(dns)
            {
                var previous=File.ReadAllBytes(proof);
                Assert.Equal(32,previous.Length);
                File.WriteAllBytes(proof,[1,2,3]);
                Assert.False(LocalObservation.HasDnsPermission(reopened,active));
                File.WriteAllBytes(proof,previous);
                Assert.True(LocalObservation.HasDnsPermission(reopened,active));
                var recipient=link! with { Receiver=new Uri("https://127.0.0.1:8443/") };
                Checkpoint.Replace(home.PathFor("participation"),JsonSerializer.SerializeToUtf8Bytes(recipient,Json.Options));
                Assert.False(LocalObservation.HasDnsPermission(reopened,active));
                Checkpoint.Replace(home.PathFor("participation"),JsonSerializer.SerializeToUtf8Bytes(link,Json.Options));
                var changedName=active with { DnsName="other.invalid" };
                RuntimeState.SaveConfig(home.Config,changedName);
                Assert.False(LocalObservation.HasDnsPermission(reopened,changedName));
                RuntimeState.SaveConfig(home.Config,active);
                Assert.True(LocalObservation.HasDnsPermission(reopened,active));
                Assert.Null(LocalObservation.BindingTransition(home,active,
                    changedName with { Ssh=active.Ssh with { MetricsSlot=Guid.NewGuid() } }));
            }
            Assert.Equal(old.Direct,active.Direct);
            if(restart)
            {
                var target=new HttpsTarget(new Uri("https://control.invalid/check"),"192.0.2.1","192.0.2.3");
                if(addDirect)
                {
                    // A first Working target may arrive after an isolated AWG slot.
                    // Keep the pre-existing opaque reference and the original local choice.
                    var withAwg=active with {AwgBinding=Guid.NewGuid()};
                    var next=withAwg with {Working=target,Ssh=withAwg.Ssh! with {MetricsSlot=Guid.NewGuid()}};
                    Assert.True(LocalObservation.IsBindingChange(withAwg,next));
                    Assert.False(LocalObservation.IsBindingChange(withAwg,next with {AwgBinding=null}));
                    Assert.False(LocalObservation.IsBindingChange(withAwg,next with {AwgBinding=Guid.NewGuid()}));
                    Assert.False(LocalObservation.IsBindingChange(withAwg,next with {FreshIntervalSeconds=900}));
                    if(!dns)
                    {
                        var sentinel=AwgSession.FileName(home,withAwg.AwgBinding!.Value);
                        File.WriteAllBytes(sentinel,[51,12]);
                        RuntimeState.SaveConfig(home.Config,withAwg,active);
                        await Assert.ThrowsAsync<InvalidOperationException>(()=>LocalActivation.PrepareAsync(home,binding,null,default));
                        using var firstWorking=await LocalActivation.PrepareWorkingAsync(home,target,default);
                        Assert.True(firstWorking.Preview(2,12).Awg);
                        firstWorking.ApplyPaused();
                        var combined=Settings.Load(home.Config);
                        Assert.Equal(withAwg,combined with {Working=null,Ssh=withAwg.Ssh});
                        Assert.Equal(target,combined.Working);
                        Assert.False(LocalObservation.HasDnsPermission(reopened,combined));
                        LocalActivation.RecoverPaused(reopened,true);
                        Assert.Equal(withAwg,Settings.Load(home.Config));
                        Assert.Equal(new byte[]{51,12},File.ReadAllBytes(sentinel));
                        RuntimeState.SaveConfig(home.Config,active,withAwg);
                    }
                }
                await Assert.ThrowsAsync<InvalidDataException>(()=>LocalActivation.PrepareWorkingAsync(home,
                    target with { ConnectAddress=null },default));
                using var working=await LocalActivation.PrepareWorkingAsync(home,target,default);
                Assert.False(working.NeedsDnsChoice);
                Assert.NotNull(working.Preview(2,12).Working);
                working.ApplyPaused();
                var actual=Settings.Load(home.Config);
                Assert.Equal(active,actual with { Working=null,Ssh=active.Ssh });
                Assert.Equal(target,actual.Working);
                Assert.Equal(dns,LocalObservation.HasDnsPermission(reopened,actual));
                Assert.Equal(granted,File.Exists(choice)?File.ReadAllBytes(choice):null);
                Assert.False(LocalObservation.IsBindingChange(active,actual with { DnsName="other.invalid" }));
                if (!addDirect) Assert.False(LocalObservation.IsBindingChange(active,actual with { Direct=null }));
                Assert.False(LocalObservation.IsBindingChange(active,actual with { Ssh=actual.Ssh! with { Host="192.0.2.19" } }));
                // AWG is added after Working. Its credential slot rotates, the two
                // HTTPS bindings and the local DNS decision must survive unchanged.
                var paired=actual with {
                    Ssh=actual.Ssh! with { MetricsSlot=Guid.NewGuid() }, AwgBinding=Guid.NewGuid()
                };
                LocalObservation.ValidateTargets(paired);
                Assert.True(LocalObservation.IsBindingChange(actual,paired));
                Assert.False(LocalObservation.IsBindingChange(actual,paired with { Working=null }));
                if (!addDirect) Assert.False(LocalObservation.IsBindingChange(actual,paired with { Direct=null }));
                Assert.Equal(dns,LocalObservation.BindingTransition(home,actual,paired)!=null);
                var policy=Policy.FromLocal(paired,3,DateTimeOffset.UtcNow,12);
                Assert.True(policy.Awg);
                Assert.Equal(paired,policy.Bind(paired) with { Configuration=paired.Configuration });
                Assert.Equal(target,paired.Working);
                if(addDirect)
                {
                    var direct=target with { ExpectedAddress="192.0.2.2",SourceAddress="192.0.2.4",InterfaceIndex=17 };
                    foreach(var bad in new[]{direct with { InterfaceIndex=0 },direct with { SourceAddress=null },
                        direct with { ConnectAddress="192.0.2.8" },direct with { ExpectedAddress=target.ExpectedAddress },
                        direct with { Url=new Uri("https://other.invalid/check") },direct with { SourceAddress="::1" },
                        direct with { TrustRootPem=home.Config }})
                        await Assert.ThrowsAsync<InvalidDataException>(()=>LocalActivation.PrepareDirectAsync(home,bad,default));
                    var full=paired with {Direct=direct,Ssh=paired.Ssh! with {MetricsSlot=Guid.NewGuid()}};
                    Assert.True(LocalObservation.IsBindingChange(paired,full));
                    Assert.False(LocalObservation.IsBindingChange(paired,full with {AwgBinding=null}));
                    Assert.False(LocalObservation.IsBindingChange(paired,full with {AwgBinding=Guid.NewGuid()}));
                    Assert.False(LocalObservation.IsBindingChange(paired,full with {Working=null}));
                    // This transition does not issue, decrypt or renew an AWG permit.
                    // Exercise the real config switch with an opaque slot on the DNS-off fixture.
                    var baseline=dns?actual:actual with {AwgBinding=Guid.NewGuid()};
                    var sentinel=AwgSession.FileName(home,baseline.AwgBinding??Guid.NewGuid());
                    if(!dns)
                    {
                        File.WriteAllBytes(sentinel,[42,17]);
                        RuntimeState.SaveConfig(home.Config,baseline,actual);
                    }
                    using var control=await LocalActivation.PrepareDirectAsync(home,direct,default);
                    Assert.False(control.NeedsDnsChoice);
                    Assert.Equal(!dns,control.Preview(4,12).Awg);
                    control.ApplyPaused();
                    var configured=Settings.Load(home.Config);
                    Assert.Equal(baseline,configured with {Direct=null,Ssh=baseline.Ssh});
                    Assert.Equal(direct,configured.Direct);
                    Assert.IsType<HttpsProbe>(RestrictedMetrics.Probes(home,configured).Single(p=>p.Id==Channel.Internet));
                    Assert.Equal(dns,LocalObservation.HasDnsPermission(reopened,configured));
                    Assert.Equal(granted,File.Exists(choice)?File.ReadAllBytes(choice):null);
                    await Assert.ThrowsAsync<InvalidDataException>(()=>LocalActivation.PrepareDirectAsync(home,direct,default));
                    LocalActivation.RecoverPaused(reopened,true);
                    Assert.Equal(baseline,Settings.Load(home.Config));
                    if(!dns)
                    {
                        Assert.Equal(new byte[]{42,17},File.ReadAllBytes(sentinel));
                        RuntimeState.SaveConfig(home.Config,actual,baseline);
                    }
                    Assert.Equal(dns,LocalObservation.HasDnsPermission(reopened,actual));
                }
                Assert.Equal(granted,File.Exists(choice)?File.ReadAllBytes(choice):null);
                await Assert.ThrowsAsync<InvalidDataException>(()=>LocalActivation.PrepareWorkingAsync(home,target,default));
                if(Environment.GetEnvironmentVariable("SPECULA_TEST_RECOVERY_CLI")=="1")
                    await RunCli("rollback-binding");
                else LocalActivation.RecoverPaused(reopened,true);
                Assert.Equal(active,Settings.Load(home.Config));
                Assert.Equal(dns,LocalObservation.HasDnsPermission(home,active));
            }
            Assert.Throws<InvalidOperationException>(plan.ApplyPaused);
            if(!restart) plan.RestorePaused();
            else
            {
                plan.Dispose();
                void Recover()=>LocalActivation.RecoverPaused(reopened,true);
                var path=LocalActivation.RecoveryPath(home,slot);
                var saved=File.ReadAllBytes(path);
                Assert.DoesNotContain("control.invalid",Encoding.UTF8.GetString(saved));
                File.WriteAllBytes(path,saved[..^1]);
                Assert.Throws<CryptographicException>(Recover);
                File.WriteAllBytes(path,saved);
                var wrong=link! with { Receiver=new Uri("https://127.0.0.1:8443/") };
                Checkpoint.Replace(home.PathFor("participation"),JsonSerializer.SerializeToUtf8Bytes(wrong,Json.Options));
                Assert.Throws<InvalidDataException>(Recover);
                Checkpoint.Replace(home.PathFor("participation"),JsonSerializer.SerializeToUtf8Bytes(link,Json.Options));
                home.SetMode("running");
                Assert.Throws<InvalidOperationException>(Recover);
                home.SetMode("paused");
                using(var lease=File.Open(Path.Combine(home.JournalPath,"collector.lock"),FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,FileShare.None))
                    Assert.Throws<InvalidOperationException>(Recover);
                RuntimeState.SaveConfig(home.Config,active with {TimeoutSeconds=23});
                Assert.Throws<InvalidDataException>(Recover);
                RuntimeState.SaveConfig(home.Config,active);
                Assert.NotEqual(old,Settings.Load(home.Config+".1"));
                File.WriteAllBytes(slotFile,[1,2,3]);
                var snapshot=File.ReadAllBytes(home.Config);
                bool separate=Environment.GetEnvironmentVariable("SPECULA_TEST_RECOVERY_CLI")=="1";
                if(separate) await RunCli("check-rollback");
                else LocalActivation.RecoverPaused(reopened,false);
                Assert.Equal(snapshot,File.ReadAllBytes(home.Config));
                if(separate) await RunCli("rollback-binding");
                else Recover();
                Assert.Throws<InvalidOperationException>(Recover);
                Assert.Equal(old,Settings.Load(home.Config));
                Assert.Equal("paused",home.Mode);
                Assert.False(ObservationControl.HasLease(home));
                Assert.Equal(decision,home.Consent);
                Assert.Equal(link,Participation.Load(home));
                Assert.Equal(granted,File.Exists(choice)?File.ReadAllBytes(choice):null);
                Assert.Equal(new byte[]{1,2,3},File.ReadAllBytes(slotFile));
                return;
            }
            Assert.Equal(old,Settings.Load(home.Config));
            Assert.Equal(dns,LocalObservation.HasDnsPermission(home,old));
            Assert.Equal(link,Participation.Load(home));
            Assert.Equal(decision,home.Consent);
            Assert.Equal("paused",home.Mode);
            Assert.Equal(new byte[]{42},File.ReadAllBytes(legacy));
            Assert.Empty(Directory.GetFiles(home.JournalPath,"*.jsonl"));
            if(dns)
            {
                LocalObservation.SaveChoice(home,old,false);
                Assert.True(plan.NeedsDnsChoice);
                Assert.Throws<UnauthorizedAccessException>(plan.ApplyPaused);
                Assert.Equal(old,Settings.Load(home.Config));
                Assert.False(LocalObservation.HasDnsPermission(home,old));
            }
            home.Decide(node,"withdrawn");
            home.SetMode("paused");
            Assert.Throws<UnauthorizedAccessException>(plan.ApplyPaused);
        }
        finally { CryptographicOperations.ZeroMemory(pem); }
    }
}
