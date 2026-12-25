using System.Text.Json;

namespace Specula.Delivery;

// The watchdog owns network delivery, not the GUI. No token, recipient, path or
// permission can be set in a remotely published policy.
internal sealed class FieldRuntime(RuntimeState home, Participation link, Func<string> token, TimeProvider time,
    Action<string> log, HttpMessageHandler? adapter = null)
{
    internal async Task Run(CancellationToken ct)
    {
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(ct);
        var sending=Process(lifetime.Token);
        try
        {
            while(!sending.IsCompleted && !ct.IsCancellationRequested && link.Allowed(home))
            {
                await Task.WhenAny(sending,Task.Delay(TimeSpan.FromMilliseconds(500),ct));
            }
        }
        finally
        {
            await lifetime.CancelAsync();
            try { await sending; }
            catch(OperationCanceledException) when(lifetime.IsCancellationRequested) { }
        }
    }

    async Task Process(CancellationToken ct)
    {
        using var receiver=adapter == null ?
            new Exchange(link.Receiver,link.Node,()=>link.Allowed(home),token) :
            new Exchange(link.Receiver,link.Node,()=>link.Allowed(home),token,adapter);
        receiver.BuildStatus=sent=>UpdateStatus.Current(home,link,sent);
        var cycle=new DeliveryCycle(home,link.Node,link.RegisteredUtc,link.JoinedUtc,receiver,time);
        var contact=link.Clock(home);
        string? beatFailure=null,drainFailure=null;
        while (!ct.IsCancellationRequested && link.Allowed(home))
        {
            var now=time.GetUtcNow();
            // A response left by an older UI cannot lift a protective stop.
            contact.Change(c=>c.Evaluate(now));
            bool beat=now>=next,drain=now>=nextDrain;
            if (beat || drain)
            {
                bool recovering=beatFailure!=null || drainFailure!=null;
                bool sending=beat;
                if (beat) next=now+DeliveryCycle.Cadence;
                if (drain) nextDrain=now+DeliveryCycle.Cadence;
                try
                {
                    if (beat)
                    {
                        var current=Checkpoint.Load<CollectorState>(Path.Combine(home.JournalPath,"state","collector.json"));
                        var result=await cycle.Tick(current?.NodeId==link.Node ? current.LastCompletedUtc : null,ct);
                        next=result.Due;
                        if (result.Sent) beatFailure=null;
                    }
                    // A wake-up to finish an interrupted interval does not
                    // authorize a second archive retry within that interval.
                    if (drain)
                    {
                        sending=false;
                        await cycle.Drain(ct);
                        drainFailure=null;
                    }
                    if (recovering && beatFailure==null && drainFailure==null) log("delivery_recovered");
                }
                catch(Exception e) when(!ct.IsCancellationRequested && e is HttpRequestException or IOException or
                    UnauthorizedAccessException or InvalidOperationException or InvalidDataException or
                    JsonException or OperationCanceledException or System.Security.Cryptography.CryptographicException)
                {
                    string reason=e.GetType().Name;
                    if (reason != (sending ? beatFailure : drainFailure)) log("delivery_deferred_"+reason);
                    if (sending) beatFailure=reason;
                    else drainFailure=reason;
                    if(sending && drain && link.Allowed(home))
                    {
                        // Process closed segments without a second network
                        // attempt when this tick's heartbeat failed.
                        try { cycle.StageOffline(ct); }
                        catch(Exception local) when(Outbox.LocalFailure(local))
                        {
                            string failure=local.GetType().Name;
                            if(drainFailure!=failure) log("delivery_deferred_"+failure);
                            drainFailure=failure;
                        }
                    }
                }
            }
            await Task.Delay(TimeSpan.FromSeconds(2),time,ct);
        }
    }

    DateTimeOffset next,nextDrain;
}
