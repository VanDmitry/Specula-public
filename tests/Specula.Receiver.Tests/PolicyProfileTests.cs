using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed class PolicyProfileTests : IDisposable
{
    readonly RuntimeState home=new(Directory.CreateTempSubdirectory("specula-local-policy-").FullName);
    public void Dispose()=>Directory.Delete(home.Root,true);

    static Settings Profile()=>new(){
        Ssh=new("192.0.2.1","specula-metrics",SshTarget.MetricsStore),
        AwgBinding=Guid.NewGuid(),
        Direct=new(new Uri("https://control.invalid/check"),"192.0.2.2","192.0.2.3",17,"192.0.2.4"),
        Working=new(new Uri("https://control.invalid/check"),"192.0.2.5",SocksAddress:"socks5://127.0.0.1:8080")
    };

    [Fact]
    public void LegacySshDoesNotSelectAwgAndTheNewFlagCannotProvisionIt()
    {
        var local=Profile();
        var now=DateTimeOffset.UtcNow;
        var both=Policy.FromLocal(local,4,now,12);
        var previous=both with { Awg=false };
        var json=JsonSerializer.SerializeToUtf8Bytes(previous,Wire.Options);
        Assert.False(JsonDocument.Parse(json).RootElement.TryGetProperty("awg",out _));
        var legacy=Wire.Decode<Policy>(json).Bind(local);
        Assert.Equal(local.Ssh,legacy.Ssh);
        Assert.Null(legacy.AwgBinding);
        Assert.Equal(local.AwgBinding,both.Bind(local).AwgBinding);
        Assert.Throws<InvalidDataException>(()=>both.Bind(local with {AwgBinding=null}));
        Assert.Throws<InvalidDataException>(()=>(both with {Ssh=null}).Bind(local));
        Assert.Throws<InvalidDataException>(()=>(both with {Ssh=null}).Validate(now));
        Assert.Throws<InvalidDataException>(()=>(both with {TimeoutSeconds=14}).Validate(now));
        Assert.Throws<InvalidDataException>(()=>both.CheckNext(previous,now));
    }

    [Fact]
    public async Task OfflineDraftPreservesChannelsWithoutCopyingLocalBindings()
    {
        var local=Profile() with {DnsName="resolver.invalid"};
        RuntimeState.SaveConfig(home.Config,local);
        var original=File.ReadAllBytes(home.Config);
        var path=Path.Combine(home.Root,"proposal.json");
        var lines=new List<string>();
        Assert.Equal(0,await Operator.Execute(["check-local",home.Config,"2","24"],
            _=>throw new InvalidOperationException(),output:lines.Add));
        Assert.False(File.Exists(path));
        Assert.Contains("совместим",Assert.Single(lines));
        lines.Clear();
        Task<int> Draft()=>Operator.Execute(["draft-local",home.Config,"2","24",path],
            _=>throw new InvalidOperationException(),output:lines.Add);
        Assert.Equal(0,await Draft());
        var proposal=Operator.ReadDraft(path,DateTimeOffset.UtcNow);
        Assert.Equal(24,proposal.UploadHours);
        Assert.Equal(local,proposal.Bind(local) with {Configuration=local.Configuration});
        var contents=File.ReadAllText(path);
        foreach(var value in new[]{local.AwgBinding!.Value.ToString(),local.Ssh!.User,local.Ssh.KnownHosts,
            local.Direct!.ExpectedAddress,local.Direct.SourceAddress!,local.Working!.ExpectedAddress,
            local.Working.SocksAddress!,"/check"})
            Assert.DoesNotContain(value,contents);
        var line=Assert.Single(lines);
        Assert.DoesNotContain("192.0.2.",line);
        Assert.DoesNotContain(".invalid",line);
        Assert.False(File.Exists(home.PathFor("dns-choice")));
        Assert.False(File.Exists(home.PathFor("applied-policy")));
        await Assert.ThrowsAsync<IOException>(()=>Draft());
        Assert.Equal(original,File.ReadAllBytes(home.Config));
    }

    [Fact]
    public async Task BrokenLocalHeadNeverFallsBackOrWritesAPartialDraft()
    {
        var path=Path.Combine(home.Root,"draft.json");
        RuntimeState.SaveConfig(home.Config,Profile());
        File.Copy(home.Config,home.Config+".1");
        File.WriteAllText(home.Config,"{\"unexpected\":true}");
        await Assert.ThrowsAsync<JsonException>(()=>Operator.Execute(["draft-local",home.Config,"1","12",path]));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void NewBindingNeedsItsOwnDnsChoiceAndAnInvalidDraftKeepsTheLastVersion()
    {
        var node=home.Initialize();
        home.Decide(node,"accepted");
        home.SetMode("paused");
        var next=Profile() with {DnsName="resolver.invalid"};
        var file=new PolicyFile(home,node,(index,address)=>
            index==next.Direct!.InterfaceIndex && address.ToString()==next.Direct.SourceAddress);
        var old=next with { AwgBinding=null };
        RuntimeState.SaveConfig(home.Config,old);
        LocalObservation.SaveChoice(home,old,true);
        var now=DateTimeOffset.UtcNow;
        var first=Policy.FromLocal(old,1,now,12);
        Assert.Equal(ApplyResult.Applied,file.Apply(first,old,now));
        RuntimeState.SaveConfig(home.Config,next);
        var second=Policy.FromLocal(next,2,now,12);
        Assert.Equal(ApplyResult.Rejected,file.Apply(second,next,now));
        Assert.Equal("dns_choice",file.Rejected(file.Current())!.Code);
        Assert.Equal(first,file.Current()!.Policy);
        LocalObservation.SaveChoice(home,next,true);
        Assert.Equal(ApplyResult.Applied,file.Apply(second,next,now));
        Assert.Equal(next,file.Effective(next));
        LocalObservation.Authorize(home,file.Effective(next));
        Assert.Equal(ApplyResult.Rejected,file.Apply(second with {Version=3,IntervalSeconds=600},next,now));
        Assert.Equal(second,file.Current()!.Policy);
        Assert.Equal("paused",home.Mode);
    }
}
