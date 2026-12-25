using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed partial class DeliveryTests
{
    [Fact]
    public void BuildStatusSurvivesReopenWithoutOverwritingOrReplayingAnOlderSample()
    {
        var stamp=new Heartbeat(node,Guid.NewGuid(),start,null,0,null,"observing");
        var report=new UpdateStatus("0.1.16","Pilot","0.1.18",start,"signature");
        var index=Path.Combine(folder,"metadata");
        using(var store=new Store(Hub,index,null,true))
        {
            var first=store.Receive(stamp,start,report);
            Assert.Equal(stamp.Beat,first.Centre?.Beat);
            Assert.Equal(first,store.Receive(stamp,start.AddMinutes(1),new UpdateStatus("0.1.18")));
        }
        using var again=new Store(Hub,index,null,true);
        StationStatus Latest()=>again.Status(again.Find(node)!);
        Assert.Equal(report,Latest().Build);
        Assert.Equal(start,Latest().Station.ReceivedUtc);
        Assert.Contains("ошибка подписи",Operator.DescribeBuild(Latest()));
        var later=stamp with {SentUtc=start.AddMinutes(5),Beat=Guid.NewGuid()};
        Assert.Equal(later.Beat,again.Receive(later,later.SentUtc).Centre?.Beat);
        Assert.Null(Latest().Build);
        string file=Path.Combine(index,node.ToString("N"),"build.json");
        File.WriteAllText(file,"broken");
        Assert.Null(Latest().Build);
        using var lease=File.Open(file,FileMode.Open,FileAccess.Read,FileShare.None);
        var next=later with {SentUtc=start.AddMinutes(10),Beat=Guid.NewGuid()};
        Assert.Equal(next.Beat,again.Receive(next,next.SentUtc,report).Centre?.Beat);
        Assert.Null(Latest().Build);
    }

    [Fact]
    public void BuildStatusRejectsUnexpectedFieldsDuplicatesAndArbitraryOutput()
    {
        var good=new UpdateStatus("0.1.16","NodeA","0.1.18",start,"verified");
        var header=good.Encode();
        Assert.Equal(good,UpdateStatus.Decode(header,start));
        foreach(var value in new[]{header+","+header," ",null,"?",new string('a',513),
            (good with{Running="text"}).Encode(),(good with{Group="other"}).Encode(),
            (good with{Target=null}).Encode(),(good with{Target="0.1.15"}).Encode(),
            (good with{CheckedUtc=start.AddMinutes(1)}).Encode(),(good with{Result="unknown"}).Encode(),
            Convert.ToBase64String("{\"running\":\"0.1.16\",\"extra\":1}"u8),
            Convert.ToBase64String("{\"running\":\"0.1.16\",\"running\":\"0.1.18\"}"u8)})
            Assert.Null(UpdateStatus.Decode(value,start));
    }

    sealed class OldCentre(Station sample) : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            Calls++;
            Assert.Equal(HttpMethod.Get,request.Method);
            Assert.Equal("/v1/centre",request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){
                Content=new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new[]{sample},Wire.Options))});
        }
    }

    [Fact]
    public async Task BuildStatusLegacyCentreNeedsOneReadAndNoReceipt()
    {
        var handler=new OldCentre(new(new(node,Guid.NewGuid(),start,null,0,null,"observing"),start,null,null,null,null));
        using var client=new Centre(null,new Uri("https://127.0.0.1/"),()=>"test-only",handler);
        Assert.Null(Assert.Single(await client.InspectStatus(default)).Build);
        Assert.Equal(1,handler.Calls);
    }

    [Fact]
    public async Task BuildStatusOnlyReportsAuthenticatedTargetToSameParticipation()
    {
        if(!OperatingSystem.IsWindows()) return;
        var home=Home;
        var id=home.Initialize();
        home.EnsureProfile();
        home.Decide(id,"accepted");
        home.SetMode("paused");
        Participation.Record(home,new Uri("https://127.0.0.1/"),"test-only");
        var link=Participation.Load(home)!;
        UpdateStatus Current()=>UpdateStatus.Current(home,link,DateTimeOffset.UtcNow);
        Assert.Equal(new UpdateStatus(Row(1).AppVersion),Current());
        using var publisher=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var release=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var verifier=new UpdatePackage(publisher.ExportSubjectPublicKeyInfo(),release.ExportSubjectPublicKeyInfo(),TimeProvider.System);
        var now=DateTimeOffset.UtcNow;
        var baseline=new UpdateBaseline("NodeA",UpdateStatus.VersionNow,1,0);
        byte[] package=RandomNumberGenerator.GetBytes(128);
        string setup=Path.Combine(folder,"SPECULA-Partner-Setup-1.0.0.exe");
        File.WriteAllBytes(setup,package);
        var m=new UpdateManifest(1,"SPECULA","win-x64","NodeA",baseline.Installed,"1.0.0",1,1,now,now.AddHours(1),
            Path.GetFileName(setup),package.Length,Convert.ToHexString(SHA256.HashData(package)));
        var bytes=JsonSerializer.SerializeToUtf8Bytes(m,Wire.Options);
        var sig=publisher.SignData(bytes,HashAlgorithmName.SHA256);
        Task Review(byte[] auth)=>UpdateStatus.Review(home,link,verifier,baseline,bytes,auth,
            release.SignData(package,HashAlgorithmName.SHA256),setup,folder,1,0,default);
        await Assert.ThrowsAsync<CryptographicException>(()=>Review(new byte[64]));
        Assert.Null(Current().Target);
        Assert.Equal("signature",Current().Result);
        await Assert.ThrowsAsync<IOException>(()=>Review(sig));
        Assert.Equal(m.Target,Current().Target);
        Assert.Equal("storage",Current().Result);
        Assert.Null(UpdateStatus.Current(home,link with{Receiver=new Uri("https://127.0.0.1:8123/")},now.AddHours(1)).Target);
        File.WriteAllText(home.PathFor("update-review"),"broken");
        Assert.Equal(new UpdateStatus(UpdateStatus.VersionNow),Current());
        Assert.Equal("paused",home.Mode);
    }
}
