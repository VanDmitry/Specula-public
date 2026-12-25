using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed partial class DeliveryTests
{
    // Keep an actual HTTPS response open at the first chunk, independent of OS buffer sizes.
    sealed class StalledBody(Stream output,TaskCompletionSource started) : MemoryStream
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,CancellationToken cancel=default)
        {
            await output.WriteAsync(buffer,cancel);
            await output.FlushAsync(cancel);
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite,cancel);
        }
    }

    [Fact]
    public async Task ReleaseDownloadDeadlineReclaimsSlot()
    {
        var quota=new ReleaseDownloads(2,128,TimeSpan.FromMilliseconds(100));
        Assert.False(quota.Fits(129));
        Assert.True(quota.TryBegin(node,64));
        Assert.False(quota.TryBegin(node,64));
        var other=Guid.NewGuid();
        Assert.True(quota.TryBegin(other,64));
        Assert.Equal((2,128L),quota.Usage);
        var context=new DefaultHttpContext();
        context.Response.Body=new StalledBody(Stream.Null,new());
        await quota.Write(context,node,new byte[64]).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((1,64L),quota.Usage);
        await quota.Write(new DefaultHttpContext(),other,new byte[64]);
        Assert.Equal((0,0L),quota.Usage);
    }

    [Theory]
    [InlineData(1,3)]
    [InlineData(3,1)]
    public async Task ReleaseDownloadSaturationKeepsControlAndArchive(int slots,int capacity)
    {
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct=limit.Token;
        var clock=new Clock(start);
        var other=Guid.NewGuid();
        var queue=await Queue();
        var part=queue.Read(Assert.Single(queue.Parts()));
        using var publisher=RSA.Create(2048);
        using var slowDevice=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var fastDevice=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var roster=Enum.GetValues<ReleaseGroup>().ToDictionary(g=>g==ReleaseGroup.NodeA?node:Guid.NewGuid());
        roster.Add(other,ReleaseGroup.NodeA);
        var policy=new Policy(1,1,start,180,15,3,5000000,12,null,null,null,null);
        var bytes=RandomNumberGenerator.GetBytes(2*1024*1024);
        var quota=new ReleaseDownloads(slots,capacity*bytes.Length);
        ReleaseRollout Open(Version v)=>new(Path.Combine(folder,"wave-"+v),v,roster);
        byte[]? Approved(Guid id)=>id==node?fastDevice.ExportSubjectPublicKeyInfo():
            id==other?slowDevice.ExportSubjectPublicKeyInfo():null;
        var feed=new ReleaseFeed(Path.Combine(folder,"history"),publisher,Open,Approved,quota);
        string Publish(Version version)
        {
            var manifest=new ReleaseManifest(2,version,new(1,0,0),"win-x64",bytes.Length,FieldArchive.Digest(bytes),
                ReleaseGroup.NodeA,start.AddDays(1),ReleaseQuery.Digest(policy));
            var metadata=JsonSerializer.SerializeToUtf8Bytes(manifest,Wire.Options);
            byte[] Sign(byte[] data)=>publisher.SignData(data,HashAlgorithmName.SHA256,RSASignaturePadding.Pss);
            feed.Load(new(metadata,Sign(metadata),Sign(bytes)),bytes);
            return FieldArchive.Digest(metadata);
        }
        Version previous=new(1,0,1),current=new(1,0,2);
        var oldId=Publish(previous);
        using var store=new Store(Hub,isCentre:true){ Releases=feed };
        using var leaf=TemporaryLeaf();
        var builder=WebApplication.CreateSlimBuilder();
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k=>k.Listen(IPAddress.Loopback,0,o=>o.UseHttps(leaf)));
        await using var app=builder.Build();
        var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Use(async (HttpContext context,RequestDelegate next)=>
        {
            if (context.Request.Path.Value!=$"/v1/{other:D}/release/package")
            {
                await next(context);
                return;
            }
            var output=context.Response.Body;
            using var slow=new StalledBody(output,started);
            context.Response.Body=slow;
            try { await next(context); }
            finally
            {
                context.Response.Body=output;
                closed.TrySetResult();
            }
        });
        Endpoint.Configure(app,store,clock);
        await app.StartAsync(ct);
        var url=new Uri(app.Urls.Single());
        File.WriteAllBytes(Path.Combine(folder,$"{url.Host}-{url.Port}.cer"),leaf.RawData);
        Exchange Connect(Guid id)
        {
            var credential=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            File.WriteAllText(Path.Combine(Hub,id.ToString("N")+".sha256"),FieldArchive.Digest(Encoding.ASCII.GetBytes(credential)));
            var handler=LanTls.Handler(url,folder);
            handler.MaxResponseDrainSize=0;
            return new(url,id,()=>true,()=>credential,handler);
        }
        using var slow=Connect(other);
        using var fast=Connect(node);
        Heartbeat Beat(Guid id)=>new(id,Guid.NewGuid(),start,null,1,start,"observing");
        foreach (var id in new[]{other,node})
        {
            await (id==node?fast:slow).Beat(Beat(id),ct);
            store.Publish(id,policy,start);
        }
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending=slow.Package(new(other,oldId,start.AddSeconds(30)),slowDevice,stop.Token);
        try
        {
            await started.Task.WaitAsync(ct);
            Assert.Equal((1,(long)bytes.Length),quota.Usage);
            var id=Publish(current);
            PackageQuery query=new(node,id,start.AddSeconds(30));
            using var control=CancellationTokenSource.CreateLinkedTokenSource(ct);
            control.CancelAfter(TimeSpan.FromSeconds(8));
            var busy=await Assert.ThrowsAsync<HttpRequestException>(()=>fast.Package(query,fastDevice,control.Token));
            Assert.Equal(HttpStatusCode.TooManyRequests,busy.StatusCode);
            clock.Now=start.AddSeconds(1);
            var beat=Beat(node) with { SentUtc=clock.Now };
            Assert.Equal(beat.Beat,(await fast.Beat(beat,control.Token)).Centre!.Beat);
            var report=new UpdateState(previous,previous,ReleaseGroup.NodeA,start,"verified",ManifestId:oldId,Observer:node);
            var ack=await fast.Poll(new(node,Guid.NewGuid(),null,report,start.AddSeconds(30)),fastDevice,control.Token);
            Assert.Equal(report,ack.Accepted);
            Assert.Equal(report,Open(previous).Status(node));
            Assert.Null(Open(current).Status(node));
            Assert.Single(queue.Parts());
            queue.Acknowledge(part,await fast.Push(part,control.Token));
            Assert.Empty(queue.Parts());
            Assert.Single(store.List(node));
            Assert.False(pending.IsCompleted);
            Assert.Equal((1,(long)bytes.Length),quota.Usage);
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>pending);
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(8),ct);
            Assert.Equal((0,0L),quota.Usage);
            Assert.Equal(bytes,await fast.Package(query,fastDevice,ct));
            Assert.Equal((0,0L),quota.Usage);
        }
        finally
        {
            stop.Cancel();
            await app.StopAsync(ct);
        }
    }
}
