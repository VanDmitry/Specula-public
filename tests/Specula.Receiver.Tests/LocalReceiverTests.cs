using System.Net;
using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed partial class DeliveryTests
{
    Site LocalSite()
    {
        var access=Directory.CreateDirectory(Path.Combine(folder,"access")).FullName;
        Directory.CreateDirectory(Hub);
        return new(Hub,"192.168.240.8",8443,["192.168.240.9"],new string('A',64),access);
    }

    [Fact]
    public void ListenerMustMatchAndSurviveTheLeaseCheck()
    {
        var site=LocalSite();
        var output=new List<string>();
        var endpoint=new IPEndPoint(IPAddress.Parse(site.Address),site.Port);
        int Probe(params IPEndPoint[] tcp)=>LocalReceiver.Inspect(site,output.Add,()=>tcp);
        Assert.Equal(3,Probe(new IPEndPoint(IPAddress.Any,site.Port),new IPEndPoint(endpoint.Address,8444)));
        Assert.Empty(Directory.GetFileSystemEntries(Hub));
        var root=Path.Combine(Hub,"Data","Observations");
        using(var store=new Store(root))
        {
            if(OperatingSystem.IsWindows())
            {
                Assert.Equal(0,Probe(endpoint));
                int calls=0;
                Assert.Equal(3,LocalReceiver.Inspect(site,output.Add,()=>++calls==1?[endpoint]:[]));
                Assert.Equal(2,calls);
                Assert.Contains("исчез",output[^1]);
            }
            Assert.Throws<IOException>(()=>new Store(root));
        }
        Assert.Equal(3,Probe(endpoint));
        Assert.Contains("свободен",output[^1]);
        Assert.DoesNotContain(output,s=>s.Contains(folder) || s.Contains(site.Address) || s.Contains(site.CertificateSha256));
        Assert.Empty(Directory.GetFileSystemEntries(site.AccessDirectory));
        Assert.Single(Directory.GetFileSystemEntries(root));
    }

    [Fact]
    public async Task LocalCheckDoesNotRequestTokensOrCreateState()
    {
        var site=LocalSite();
        var path=Path.Combine(folder,"site.json");
        var output=new List<string>();
        async Task<int> Test(Site value)
        {
            File.WriteAllBytes(path,JsonSerializer.SerializeToUtf8Bytes(value,Wire.Options));
            using var held=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read);
            return await Operator.Execute(["status-local",path],_=>throw new InvalidOperationException(),output:output.Add);
        }
        await Assert.ThrowsAsync<InvalidDataException>(()=>Test(site with {Address="0.0.0.0"}));
        await Assert.ThrowsAsync<InvalidDataException>(()=>Test(site with {AccessDirectory=site.Root}));
        Assert.Equal(3,await Test(site));
        Assert.Contains("отсутствует",Assert.Single(output));
        Assert.Empty(Directory.GetFileSystemEntries(Hub));
    }

    [Fact]
    public void MoscowTimeAndReadAreBoundToTheSpecificHeartbeat()
    {
        var sent=start.AddHours(21);
        var beat=new Heartbeat(node,Guid.NewGuid(),sent,null,0,null,"observing");
        var received=sent.AddSeconds(1);
        var now=sent.AddSeconds(2);
        var read=new CentreReceipt(node,beat.Beat,received);
        string Describe(CentreReceipt? receipt)=>Operator.Describe(new(beat,received,receipt,null,null,null),now);
        Assert.Contains("02.01.2026 00:00:00",Describe(read));
        Assert.Contains("последний маяк прочитан 02.01.2026 00:00:01",Describe(read));
        Assert.Contains("приём архива —",Describe(read));
        Assert.Contains("нет отметки",Describe(null));
        Assert.Contains("другой маяк",Describe(read with { Beat=Guid.NewGuid() }));
        Assert.Contains("ошибка привязки",Describe(read with { Node=Guid.NewGuid() }));
        Assert.Contains("сверить часы",Describe(read with { ReadUtc=sent }));
        Assert.Contains("сверить часы",Describe(read with { ReadUtc=now.AddSeconds(1) }));
    }
}
