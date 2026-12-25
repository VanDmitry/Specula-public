using System.Reflection;
using System.Runtime.Loader;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed partial class DeliveryTests
{
    [Fact]
    public async Task LegacyReceiverPreservesStoredAndPendingMixedParts()
    {
        var directory=Environment.GetEnvironmentVariable("SPECULA_RECEIVER_019");
        Assert.True(Path.IsPathFullyQualified(directory!));
        var context=new AssemblyLoadContext("receiver-019",isCollectible:true);
        Assembly Load(string name,string digest)
        {
            var bytes=File.ReadAllBytes(Path.Combine(directory!,name));
            Assert.Equal(digest,FieldArchive.Digest(bytes));
            return context.LoadFromStream(new MemoryStream(bytes,false));
        }
        try
        {
            var core=Load("Specula.Core.dll","04D86B90E3AFB80B9CC87C2AD95160C4517EC0E49B99893188BF8A1EF2319CC0");
            var old=Load("Specula.Receiver.dll","786C9FC1F999F7FDB06DAF080908C5EC5E11B03DE0FD34907EF9929DC9512358");
            var type=old.GetType(typeof(Store).FullName!,true)!;
            Assert.NotEqual(typeof(Store),type);
            Assert.Equal(core,type.GetMethod("Put")!.ReturnType.Assembly);
            var queue=new Outbox(Home,node,start);
            var journal=new Journal(Home.JournalPath,5000000);
            async Task<Upload> Stage(int day,string? source)
            {
                var at=start.AddDays(day);
                var first=Row(0) with {At=at,CompletedAt=at.AddSeconds(1)};
                await journal.AppendAsync(first);
                if (source!=null)
                {
                    var second=Row(1) with {At=at.AddSeconds(1),CompletedAt=at.AddSeconds(16),
                        Source=source,Version="2",DurationMs=15000,State=ProbeState.Unavailable,
                        Code="probe_timeout_unclassified",Metrics=null};
                    second.Evidence!["timeout_phase"]=source==Channel.Server?"ssh_connect":"awg_idle";
                    await journal.AppendAsync(second);
                }
                await journal.CompressAsync(DateOnly.FromDateTime(at.UtcDateTime),true,default);
                var name=FormattableString.Invariant($"specula-{at:yyyy-MM-dd}.jsonl.gz");
                queue.Enqueue(name,default);
                return queue.Read(FieldArchive.PartId(node,name,0));
            }
            var saved=await Stage(0,Channel.Server);
            var pending=await Stage(1,Channel.Awg);
            var plain=await Stage(2,null);
            var now=start.AddDays(3);
            Dictionary<string,string> Originals()=>Directory.GetFiles(Home.JournalPath,"*.gz")
                .ToDictionary(f=>f,f=>FieldArchive.Digest(File.ReadAllBytes(f)));
            var before=Originals();
            Assert.Equal(3,before.Count);
            using (var current=new Store(Hub,isCentre:true))
            {
                current.Receive(new(node,Guid.NewGuid(),now,null,0,null,"observing"),now);
                Assert.NotNull(current.Put(node,saved.Part,saved.Body,saved.Sha256,now));
                // The observer never received this response.
            }
            using (var legacy=(IDisposable)Activator.CreateInstance(type,Hub,null,null,true)!)
            {
                StorageReceipt Send(Upload upload)
                {
                    var ack=type.GetMethod("Put")!.Invoke(legacy,[node,upload.Part,upload.Body,upload.Sha256,now]);
                    Assert.NotNull(ack);
                    return Wire.Decode<StorageReceipt>(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                        ack,ack.GetType(),Wire.Options));
                }
                var failure=Assert.Throws<TargetInvocationException>(()=>Send(pending));
                Assert.IsType<InvalidDataException>(failure.InnerException);
                Assert.Null(type.GetMethod("Get")!.Invoke(legacy,[node,pending.Part]));
                Assert.Equal(3,queue.Parts().Count());
                queue.Acknowledge(saved,Send(saved));
                queue.Acknowledge(plain,Send(plain));
                Assert.Equal(2,((Array)type.GetMethod("List")!.Invoke(legacy,[node])!).Length);
                Assert.Equal(pending.Part,Assert.Single(queue.Parts()));
            }
            using var restored=new Store(Hub,isCentre:true);
            Assert.False(restored.AdvertiseTimeoutPhase());
            var retry=queue.Read(Assert.Single(queue.Parts()));
            Assert.Equal(pending.Body,retry.Body);
            queue.Acknowledge(retry,restored.Put(node,retry.Part,retry.Body,retry.Sha256,now)!);
            Assert.Empty(queue.Parts());
            Assert.Equal(3,restored.List(node).Length);
            foreach (var part in new[]{saved,pending,plain})
            {
                var bytes=restored.Get(node,part.Part)!;
                Assert.Equal(part.Body,bytes);
                Assert.Equal(part==plain?1:2,FieldArchive.Verify(bytes,node).Count);
            }
            Assert.Equal(before,Originals());
        }
        finally { context.Unload(); }
    }
}
