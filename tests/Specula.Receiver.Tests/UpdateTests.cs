using System.Security.Cryptography;
using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed partial class DeliveryTests
{
    sealed class StagedHost : IUpdateHost
    {
        public long AvailableBytes { get; set; }=long.MaxValue;
        internal int Starts,Restores;
        internal bool Fail,MissingDelivery;
        internal Version? Staged;
        internal Action? AfterStage;
        public void Stage(Stream verified,Version target)
        {
            Assert.True(verified.Length>0 && verified.Position==0);
            Staged=target;
            AfterStage?.Invoke();
        }
        public LaunchEvidence StartStaged()
        {
            Starts++;
            if (Fail) throw new IOException();
            return new(Staged!,true,true,!MissingDelivery,true);
        }
        public bool RestorePrevious(Version expected) { Restores++; return true; }
    }

    [Theory]
    [InlineData("metadata")]
    [InlineData("unsigned")]
    [InlineData("damaged")]
    [InlineData("truncated")]
    [InlineData("space")]
    [InlineData("launch")]
    [InlineData("delivery")]
    [InlineData("ok")]
    [InlineData("paused")]
    [InlineData("expired")]
    [InlineData("cancelled")]
    public void OnlyVerifiedUpdateCanStartAndFailureNeverLoops(string scenario)
    {
        var clock=new Clock(start);
        var host=new StagedHost { Fail=scenario=="launch", MissingDelivery=scenario=="delivery" };
        using var signer=RSA.Create(2048);
        var body=RandomNumberGenerator.GetBytes(256);
        Version current=new(0,1,17), target=new(0,1,18);
        var manifest=new ReleaseManifest(1,target,current,"win-x64",body.Length,FieldArchive.Digest(body),
            ReleaseGroup.NodeA,start.AddDays(1));
        var metadata=JsonSerializer.SerializeToUtf8Bytes(manifest,Wire.Options);
        byte[] Sign(byte[] bytes) => signer.SignData(bytes,HashAlgorithmName.SHA256,RSASignaturePadding.Pss);
        var release=new SignedRelease(metadata,Sign(metadata),Sign(body));
        if (scenario=="unsigned") release=release with { PackageSignature=[] };
        if (scenario=="metadata") metadata[0]^=1;
        if (scenario=="damaged") body[0]^=1;
        if (scenario=="truncated") body=body[..^1];
        if (scenario=="space") host.AvailableBytes=0;
        var worker=new SignedUpdate(folder,signer,clock,host);
        using var stop=new CancellationTokenSource();
        bool active=true;
        host.AfterStage=()=>
        {
            if (scenario=="paused") active=false;
            if (scenario=="expired") clock.Now=manifest.UntilUtc;
            if (scenario=="cancelled") stop.Cancel();
        };
        UpdateState Apply(bool allowed=true) => worker.Apply(release,new MemoryStream(body),current,
            ReleaseGroup.NodeA,()=>allowed && active,stop.Token);
        Assert.Throws<UnauthorizedAccessException>(()=>Apply(false));
        if (scenario=="metadata")
        {
            Assert.Throws<InvalidDataException>(()=>Apply());
            Assert.Null(host.Staged);
            return;
        }
        var state=Apply();
        bool launched=scenario is "launch" or "delivery" or "ok";
        Assert.Equal(launched?1:0,host.Starts);
        Assert.Equal(scenario=="ok"?"verified":launched?"restored":"blocked",state.Phase);
        Assert.Equal(scenario=="ok"?target:current,state.Current);
        Assert.Equal(state,new SignedUpdate(folder,signer,clock,host).Recover());
        if (scenario is "paused" or "expired" or "cancelled")
        {
            Assert.Equal(target,host.Staged);
            Assert.Equal("ineligible",state.Error);
            Assert.Throws<InvalidDataException>(()=>worker.Apply(release,new MemoryStream(body),
                current,ReleaseGroup.NodeA,()=>true,default));
        }
        else Assert.Throws<InvalidDataException>(()=>Apply());
        Assert.Equal(launched && scenario!="ok"?1:0,host.Restores);
        Assert.Empty(Directory.GetFiles(folder,"*.part"));
    }

    [Fact]
    public void BrokenHeadDoesNotErasePendingReturnOrRestartRollout()
    {
        var clock=new Clock(start);
        var monitorFile=Path.Combine(folder,"routes");
        new RelayMonitor(monitorFile,clock).Record(node,Relay.Standby,false,start,start);
        var roster=Enum.GetValues<ReleaseGroup>().ToDictionary(_=>Guid.NewGuid());
        var path=Path.Combine(folder,"rollout");
        Version version=new(1,2,3);
        var rollout=new ReleaseRollout(path,version,roster);
        Assert.True(rollout.Report(roster.Single(r=>r.Value==ReleaseGroup.NodeA).Key,
            new(new Version(1,2,2),version,ReleaseGroup.NodeA,start,"blocked","package")));
        var state=Path.Combine(folder,"update.state");
        var host=new StagedHost();
        using var key=RSA.Create(2048);
        var updater=new SignedUpdate(folder,key,clock,host);
        Checkpoint.SaveStrict(state,new UpdateState(new Version(1,2,2),version,ReleaseGroup.NodeA,start,"starting"));
        void Reject(string file,Action open)
        {
            var original=File.ReadAllBytes(file);
            Assert.False(File.Exists(file+".1"));
            File.WriteAllText(file,"{}");
            Assert.Throws<InvalidDataException>(open);
            File.Delete(file);
            Assert.Throws<InvalidDataException>(open);
            File.WriteAllBytes(file,original);
        }
        Reject(monitorFile,()=>new RelayMonitor(monitorFile,clock));
        Reject(path,()=>new ReleaseRollout(path,version,roster));
        Reject(state,()=>updater.Recover());
        Assert.Equal((0,0),(host.Starts,host.Restores));
        Assert.Null(new ReleaseRollout(path,version,roster).Open);
        Assert.Equal(start,new RelayMonitor(monitorFile,clock).View().Incident.Use);
        Assert.Equal("restored",updater.Recover()?.Phase);
        Assert.Equal("restored",updater.Recover()?.Phase);
        Assert.Equal(1,host.Restores);
    }

    [Fact]
    public void RolloutHonorsRosterAndHaltsOnFailedVerificationAcrossRestart()
    {
        var roster=Enum.GetValues<ReleaseGroup>().ToDictionary(_=>Guid.NewGuid());
        var path=Path.Combine(folder,"rollout");
        Version version=new(1,2,3);
        var rollout=new ReleaseRollout(path,version,roster);
        foreach (var (id,group) in roster)
        {
            Assert.Equal(group,rollout.Open);
            var report=new UpdateState(version,version,group,start,"verified");
            Assert.False(rollout.Report(Guid.NewGuid(),report));
            if (group==ReleaseGroup.Pilot)
            {
                Assert.True(rollout.Report(id,report with { Current=new Version(1,2,2),Phase="restored",Error="launch" }));
                var restarted=new ReleaseRollout(path,version,roster);
                Assert.Null(restarted.Open);
                Assert.Equal("launch",restarted.Status(id)?.Error);
                Assert.False(restarted.Report(id,report));
                break;
            }
            Assert.True(rollout.Report(id,report));
        }
    }
}
