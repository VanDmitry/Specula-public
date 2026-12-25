using Specula;
using System.Text;
using System.Text.Json;

var folder = args.Single();
int count = 0;
foreach (var line in File.ReadLines(Path.Combine(folder, "candidate.log"))) {
    int pos = line.IndexOf("WIRE ", StringComparison.Ordinal);
    if (pos < 0) continue;
    var parts = line[(pos+5)..].Split(' ',3);
    if (parts.Length!=3 || !parts[0].All(char.IsAsciiLetter)) throw new InvalidDataException();
    var wire = Encoding.ASCII.GetBytes(parts[2]);
    int exit = int.Parse(parts[1]);
    var reply = AwgControlResult.Read(wire,exit,7);
    if (reply.RetryProof == null) throw new InvalidDataException(parts[0]);
    var at=DateTimeOffset.UtcNow.AddSeconds(-20);
    var row=Observation.Create(Guid.NewGuid(),at,ObservationKind.Measurement,Channel.Awg,"2",new Settings().Profile,
        reply.State,reply.Code,15000,reply.Metrics,reply.Evidence) with { CompletedAt=at.AddSeconds(15) };
    var journal=new Journal(Path.Combine(folder,"rounds",parts[0]),65536);
    await journal.AppendAsync(row);
    LocalAwgRetry.Append(journal,row,reply.RetryProof,TimeProvider.System);
    if(LocalAwgRetry.Read(journal.DirectoryPath,[row]).Count!=1) throw new InvalidDataException();
    Console.WriteLine($"{parts[0]} {reply.Code}");
    ++count;
}
if(count!=10) throw new InvalidDataException();
