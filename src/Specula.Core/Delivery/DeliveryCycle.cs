using System.Text.Json;

namespace Specula.Delivery;

internal sealed record BeatStamp(Guid Beat, DateTimeOffset SentUtc);
internal sealed record Flight(Guid Node, BeatStamp[] Recent, DateTimeOffset? NextBatch = null, Guid? Request = null);
internal sealed record Seal(Guid Node, Guid Request, DateTimeOffset Utc);
internal sealed record Proposal(Guid Node, Policy Config);

internal sealed class DeliveryCycle(RuntimeState home, Guid node, DateTimeOffset registeredUtc, DateTimeOffset consentUtc,
    IExchange receiver, TimeProvider clock)
{
    readonly string file=home.PathFor("flight");
    readonly ContactClock contact=new(home,node,registeredUtc);
    readonly PolicyFile config=new(home,node);
    readonly Outbox queue=new(home,node,consentUtc);
    static readonly TimeSpan Interval=TimeSpan.FromSeconds(300);
    internal static TimeSpan Cadence => Interval;

    Flight Load()
    {
        if (!File.Exists(file)) return new(node,[]);
        var state=Checkpoint.Current<Flight>(file);
        return state is { Recent: not null } && state.Node==node ? state : throw new InvalidDataException();
    }

    // Serialized on the headless observer. Never hold the journal lease during HTTP.
    // Report the deadline of the persisted stamp, including after a restart.
    // A caller which woke early must not reserve another whole period.
    internal async Task<(DateTimeOffset Due,bool Sent)> Tick(DateTimeOffset? latest, CancellationToken ct)
    {
        DateTimeOffset now=clock.GetUtcNow();
        var state=contact.Change(c=>c.Evaluate(now));
        var flight=Load();
        if (flight.Recent.LastOrDefault() is { } last && now-last.SentUtc < Interval)
            return (last.SentUtc>now ? now+Interval : last.SentUtc+Interval,false);
        var applied=config.Current();
        var stamp=new BeatStamp(Guid.NewGuid(),now);
        var beat=new Heartbeat(node,stamp.Beat,now,latest>=consentUtc ? latest : null,applied?.Policy.Version ?? 0,applied?.AppliedUtc,
            state.Restored ? "restored" : state.Expired ? "expired" : "observing")
        {
            Fault=config.Feedback(applied,()=>RuntimeState.ReadConfig(home.Config))
        };
        // Persist before sending. Losing a response or rebooting must not lose the nonce
        // or generate a burst of catch-up requests.
        flight=flight with { Recent=flight.Recent.Append(stamp).TakeLast(288).ToArray() };
        Checkpoint.Replace(file,JsonSerializer.SerializeToUtf8Bytes(flight,Json.Options));
        // A missing reply must not keep an entire outage in one open
        // segment. The writer still seals only at a measurement boundary.
        bool due=flight.NextBatch==null || now>=flight.NextBatch;
        void Schedule(Guid? request)
        {
            Checkpoint.Replace(home.PathFor("seal"),JsonSerializer.SerializeToUtf8Bytes(
                new Seal(node,stamp.Beat,now),Json.Options));
            flight=flight with { NextBatch=now.AddHours(applied?.Policy.UploadHours ?? 12), Request=request };
            Checkpoint.Replace(file,JsonSerializer.SerializeToUtf8Bytes(flight,Json.Options));
        }
        HeartbeatReply reply;
        bool fresh;
        try { (reply,fresh)=await receiver.BeatWithCapabilities(beat,ct); }
        catch(Exception ex) when(!ct.IsCancellationRequested && ex is HttpRequestException or
            IOException or OperationCanceledException)
        {
            if(due) Schedule(flight.Request);
            throw;
        }
        ct.ThrowIfCancellationRequested();
        contact.Change(c=>
        {
            var confirmed=reply.Centre is { } ack && flight.Recent.FirstOrDefault(b=>b.Beat==ack.Beat) is { } read
                ? c.Confirm(ack,read.Beat,read.SentUtc,clock.GetUtcNow()) : c;
            // Headers alone, delayed centre acknowledgements and relays cannot
            // enable the extended archive format. A legacy reply clears it.
            Guid? current=fresh && confirmed.LastReceipt?.Beat==beat.Beat &&
                confirmed.ConfirmedBeatSentUtc==now && c.LastReceipt?.Beat!=beat.Beat ? beat.Beat : null;
            return confirmed with { FreshArchiveBeat=current, SshDetailsBeat=reply.SshDetails ? current : null,
                TimeoutPhaseBeat=reply.TimeoutPhase ? current : null,
                AwgTimingBeat=reply.Timing ? current : null, AwgHandshakeBeat=reply.HandshakeTiming ? current : null };
        });
        if (reply.Config != null && reply.Config != applied?.Policy)
            Checkpoint.Replace(home.PathFor("proposal"),JsonSerializer.SerializeToUtf8Bytes(new Proposal(node,reply.Config),Wire.Options));

        if (due || reply.Request != null && flight.Request != reply.Request) Schedule(reply.Request);
        return (stamp.SentUtc+Interval,true);
    }

    internal static async Task SealAtBoundary(RuntimeState runtime, Guid node, Journal journal, DateTimeOffset now, CancellationToken ct)
    {
        var seal=Checkpoint.Current<Seal>(runtime.PathFor("seal"));
        if (seal == null || seal.Node != node || seal == Checkpoint.Current<Seal>(runtime.PathFor("sealed"))) return;
        await journal.CompressAsync(DateOnly.FromDateTime(now.UtcDateTime),true,ct);
        Checkpoint.Replace(runtime.PathFor("sealed"),JsonSerializer.SerializeToUtf8Bytes(seal,Json.Options));
    }

    (bool Available,bool NewBatch,bool Deferred) Prepare(CancellationToken ct)
    {
        var completed=Checkpoint.Current<Seal>(home.PathFor("sealed"));
        if(completed == null || completed.Node != node) return (false,false,false);
        var staged=home.PathFor("staged");
        bool deferred=false;
        bool newBatch=completed!=Checkpoint.Current<Seal>(staged);
        if(newBatch)
        {
            foreach(var path in Directory.EnumerateFiles(home.JournalPath,"specula-*.jsonl.gz").Order(StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                var name=Path.GetFileName(path);
                if (!Journal.TrySegment(name,out var day,out _,out _) || day < DateOnly.FromDateTime(consentUtc.UtcDateTime))
                    continue;
                try { queue.Enqueue(name,ct); }
                catch(Exception e) when(Outbox.LocalFailure(e)) { deferred=true; }
            }
            if(!deferred) Checkpoint.Replace(staged,JsonSerializer.SerializeToUtf8Bytes(completed,Json.Options));
        }
        return (true,newBatch,deferred);
    }

    internal void StageOffline(CancellationToken ct)
    {
        if(Prepare(ct).Deferred) throw new InvalidDataException("Нужна проверка локальных сегментов.");
    }

    internal async Task Drain(CancellationToken ct)
    {
        var (available,newBatch,deferred)=Prepare(ct);
        if(!available) return;
        var index=queue.Scan(ct,newBatch);
        deferred|=index.Held!=0;
        foreach(string part in index.Pending)
        {
            ct.ThrowIfCancellationRequested();
            Upload data;
            try { data=queue.ReadPending(part); }
            catch(Exception e) when(Outbox.LocalFailure(e)) { deferred=true; continue; }
            // A transport failure still ends this attempt. Never turn an
            // outage, rejection or invalid remote receipt into a retry loop.
            var ack=await receiver.Push(data,ct);
            queue.Acknowledge(data,ack);
        }
        if(deferred) throw new InvalidDataException("Нужна проверка локальных сегментов.");
    }
}
