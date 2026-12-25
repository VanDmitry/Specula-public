using Specula.Delivery;

namespace Specula.Tests;

public sealed class OutboxReaderTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InspectionAllowsAcknowledgementButOnlyAValidReceiptConfirms(bool acknowledge)
    {
        var root=Directory.CreateTempSubdirectory("outbox-");
        try
        {
            var node=Guid.NewGuid();
            var start=new DateTimeOffset(2026,1,1,0,0,0,TimeSpan.Zero);
            var home=new RuntimeState(root.FullName);
            var journal=new Journal(home.JournalPath,5000000);
            var row=Observation.Create(Guid.NewGuid(),start,ObservationKind.Measurement,
                Channel.Network,"1",new Settings().Profile,ProbeState.Healthy,"interfaces_up",
                metrics:new(){["interfaces_up"]=1},evidence:new(){["nodeId"]=node.ToString(),
                    ["collectionSessionId"]=Guid.NewGuid().ToString()}) with { CompletedAt=start.AddSeconds(1) };
            await journal.AppendAsync(row);
            await journal.CompressAsync(new(2026,1,1),true,default);
            var box=new Outbox(home,node,start);
            box.Enqueue("specula-2026-01-01.jsonl.gz",default);
            var upload=box.ReadPending(Assert.Single(box.Parts()));
            using(var inspection=box.OpenBody(upload.Part))
            {
                if(acknowledge) box.Acknowledge(upload,new(node,upload.Part,upload.Sha256));
                else File.Delete(inspection.Name);
                var snapshot=new byte[upload.Body.Length];
                inspection.ReadExactly(snapshot);
                Assert.Equal(upload.Body,snapshot);
            }
            Assert.Equal(acknowledge ? new QueueStatus(1,0,0,0) : new QueueStatus(0,0,1,0),box.Inspect(default));
            if(acknowledge)
            {
                var ack=Assert.Single(root.GetFiles("*.ack",SearchOption.AllDirectories));
                File.WriteAllBytes(ack.FullName,System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                    new StorageReceipt(node,upload.Part,FieldArchive.Digest([42])),Json.Options));
                Assert.Equal(new QueueStatus(0,0,1,0),box.Inspect(default));
            }
        }
        finally {root.Delete(true);}
    }
}
