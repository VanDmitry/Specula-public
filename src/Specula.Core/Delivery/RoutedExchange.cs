namespace Specula.Delivery;

internal interface IExchange
{
    Task<HeartbeatReply> Beat(Heartbeat message, CancellationToken ct);
    async Task<(HeartbeatReply Reply,bool Fresh)> BeatWithCapabilities(Heartbeat message,CancellationToken ct)
        => (await Beat(message,ct),false);
    Task<StorageReceipt> Push(Upload upload, CancellationToken ct);
}

internal enum Relay { Primary, Standby }
// One instance per observer. Control probes never send a heartbeat, consume a part or refresh contact.
// A failed request may already have reached the centre. Leave retries to the durable delivery cycle.
internal abstract class RelaySchedule
{
    sealed record Choice(int Version,Relay Selected);
    readonly string? state;
    readonly TimeProvider time;

    protected RelaySchedule(TimeProvider time,string? state)
    {
        this.time=time;
        this.state=state;
        if (state!=null && Checkpoint.StrictHead<Choice>(state) is { } saved)
        {
            if (saved.Version!=1 || !Enum.IsDefined(saved.Selected)) throw new InvalidDataException();
            Selected=saved.Selected;
            // Do not restore control successes or infer a historical failure time.
        }
    }

    void Select(Relay route)
    {
        if (state!=null) Checkpoint.SaveStrict(state,new Choice(1,route));
        Selected=route;
    }
    internal static readonly TimeSpan Freshness = DeliveryCycle.Cadence * 2;
    readonly RouteSample?[] checks = new RouteSample?[2];
    DateTimeOffset? recovering;
    int sending;
    internal Relay Selected { get; private set; }
    internal DateTimeOffset? FirstFailure { get; private set; }
    internal DateTimeOffset? FirstStandbyAttempt { get; private set; }
    internal DateTimeOffset? FirstStandbyReply { get; private set; }
    internal DateTimeOffset? FirstStandbyArchive { get; private set; }
    internal DateTimeOffset? StablePrimary { get; private set; }
    internal DateTimeOffset? Returned { get; private set; }

    DateTimeOffset? checkedAt;

    internal async Task CheckRecovery(Func<CancellationToken,Task<RouteSample>> checkPrimary,CancellationToken ct)
    {
        var now=time.GetUtcNow();
        if (Selected!=Relay.Standby || now-checkedAt<DeliveryCycle.Cadence ||
            Current(Relay.Primary) is { } recent && now-recent.At<DeliveryCycle.Cadence) return;
        checkedAt=now;
        // A control request is neither a heartbeat nor a contact receipt. A primary
        // outage must not delay the next attempt until another delivery period.
        RouteSample sample;
        try { sample=await checkPrimary(ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
        {
            sample=new(time.GetUtcNow(),false,false,TimeSpan.Zero,"relay_unavailable");
        }
        Observe(Relay.Primary,sample);
    }

    internal RouteSample? Current(Relay route)
    {
        var sample = checks[(int)route];
        var now = time.GetUtcNow();
        return sample != null && sample.At <= now && now - sample.At < Freshness ? sample : null;
    }

    // Called by the same serialized owner between deliveries. Require two spaced, fresh
    // end-to-end checks before moving back. A reachable relay alone does not count.
    internal void Observe(Relay route, RouteSample sample)
    {
        var previous = checks[(int)route];
        if (sample.At > time.GetUtcNow() || sample.Elapsed < TimeSpan.Zero ||
            sample.CentreReady && !sample.Reachable || previous != null && sample.At <= previous.At)
            throw new InvalidDataException();
        checks[(int)route] = sample;
        if (route != Relay.Primary || Selected != Relay.Standby) return;
        if (!sample.CentreReady || Current(route) == null)
        {
            recovering = StablePrimary = null;
            return;
        }
        if (previous == null || sample.At - previous.At >= Freshness)
        {
            recovering = null;
            StablePrimary = null;
        }
        recovering ??= sample.At;
        if (sample.At - recovering >= DeliveryCycle.Cadence) StablePrimary ??= sample.At;
    }

    protected async Task<T> Send<T>(Func<Relay,Task<T>> send, bool archive, CancellationToken ct,
        Func<T,bool>? accepted=null)
    {
        ct.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref sending,1) != 0) throw new InvalidOperationException();
        try
        {
            var now = time.GetUtcNow();
            var returning=Selected==Relay.Standby && StablePrimary!=null && Current(Relay.Primary)?.CentreReady==true;
            var route=returning?Relay.Primary:Selected;
            if (route == Relay.Standby)
            {
                FirstStandbyAttempt ??= now;
                OnStandby();
            }
            try
            {
                var response = await send(route);
                if (accepted!=null && !accepted(response)) return response;
                var received = time.GetUtcNow();
                if (route == Relay.Standby)
                {
                    FirstStandbyReply ??= received;
                    if (archive) FirstStandbyArchive ??= received;
                }
                else if (returning)
                {
                    Select(Relay.Primary);
                    Returned=received;
                }
                return response;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is
                HttpRequestException { StatusCode: null or System.Net.HttpStatusCode.BadGateway or
                    System.Net.HttpStatusCode.GatewayTimeout or System.Net.HttpStatusCode.ServiceUnavailable }
                or IOException or OperationCanceledException)
            {
                Failed(route);
                // Losing standby is not a second end-to-end check of primary.
                // The next send still uses the stability gate above.
                throw;
            }
        }
        finally { Volatile.Write(ref sending,0); }
    }

    internal void Failed(Relay route)
    {
        if (route!=Relay.Primary) return;
        if (Returned!=null)
            FirstFailure=FirstStandbyAttempt=FirstStandbyReply=FirstStandbyArchive=Returned=null;
        FirstFailure??=time.GetUtcNow();
        recovering=StablePrimary=null;
        if (Selected!=Relay.Standby) Select(Relay.Standby);
    }

    protected virtual void OnStandby() { }
}

internal sealed partial class RoutedExchange(IExchange primary,IExchange standby,TimeProvider time,string? state=null)
    : RelaySchedule(time,state), IExchange
{
    protected override void OnStandby()
    {
        if (standby is Exchange path) path.Incident=()=>(FirstFailure,FirstStandbyAttempt);
    }

    internal Task<bool> Register(Func<Relay,bool> join,CancellationToken ct) =>
        Send(route=>Task.FromResult(join(route)),false,ct,confirmed=>confirmed);

    internal long? ProfileNotice => (Selected==Relay.Primary?primary:standby) is Exchange path ?
        path.ProfileRevision:null;

    public Task<HeartbeatReply> Beat(Heartbeat message, CancellationToken ct) =>
        Send(x => (x==Relay.Primary?primary:standby).Beat(message,ct),false,ct);

    public Task<(HeartbeatReply Reply,bool Fresh)> BeatWithCapabilities(Heartbeat message,CancellationToken ct) =>
        Send(x => (x==Relay.Primary?primary:standby).BeatWithCapabilities(message,ct),false,ct);

    public Task<StorageReceipt> Push(Upload upload, CancellationToken ct) =>
        Send(x => (x==Relay.Primary?primary:standby).Push(upload,ct),true,ct);
}
