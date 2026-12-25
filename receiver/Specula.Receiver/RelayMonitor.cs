using System.Net;
using System.Net.Sockets;
using Specula.Delivery;

namespace Specula.Receiver;

internal sealed record PathView(Relay Route,RouteSample? Last,bool Stale,int Users);
internal sealed record RelayReport(DateTimeOffset AsOf,PathView Primary,PathView Standby,
    Incident Incident,int Stations,int Receipts,int AwaitingReturn);
internal sealed record Incident(DateTimeOffset? Failure=null,DateTimeOffset? Attempt=null,
    DateTimeOffset? Use=null,DateTimeOffset? Archive=null,int Peak=0,
    DateTimeOffset? Recovered=null,DateTimeOffset? Returned=null);

// Only the local outgoing bridge knows which relay supplied an authenticated
// request. Route identity is never read from a forwarded HTTP header.
internal sealed class RelayMonitor(string file,TimeProvider clock)
{
    sealed record Visit(Guid Node,Relay Route,DateTimeOffset At,bool EarlyPrimary=false);
    static bool Pending(Visit visit)=>visit.Route==Relay.Standby || visit.EarlyPrimary;
    sealed record State(RouteSample? Primary,RouteSample? Standby,Visit[] Visits,Incident Incident,
        DateTimeOffset? Recovering=null);
    readonly Lock sync=new();
    readonly Dictionary<IPEndPoint,Relay> peers=[];
    State state=Checkpoint.StrictHead<State>(file)??new(null,null,[],new());

    internal async Task Forward(Relay route,Stream remote,IPEndPoint centre,CancellationToken ct)
    {
        if (!IPAddress.IsLoopback(centre.Address)) throw new InvalidDataException();
        using var socket=new TcpClient(centre.AddressFamily);
        await socket.ConnectAsync(centre,ct);
        var key=(IPEndPoint)socket.Client.LocalEndPoint!;
        lock(sync) peers.Add(key,route);
        try { await OpaqueBridge.Join(remote,socket.GetStream(),ct); }
        finally { lock(sync) peers.Remove(key); }
    }

    bool Fresh(DateTimeOffset at) => at<=clock.GetUtcNow() && clock.GetUtcNow()-at<RoutedExchange.Freshness;
    internal Relay? Via(HttpContext context)
    {
        if (context.Connection.RemoteIpAddress is not { } address) return null;
        lock(sync) return peers.TryGetValue(new(address,context.Connection.RemotePort),out var route) ? route : null;
    }
    // On-demand inventory only. A retry of an already committed part is not another receipt.
    internal RelayReport Report(Store store)
    {
        var stations=store.Stations();
        int receipts=stations.Sum(s=>store.List(s.Last.Node).Length);
        lock(sync)
        {
            var snapshot=View();
            return new(clock.GetUtcNow(),snapshot.Primary,snapshot.Standby,snapshot.Incident,stations.Length,
                receipts,state.Visits.Count(Pending));
        }
    }

    internal (PathView Primary,PathView Standby,Incident Incident) View()
    {
        lock(sync)
        {
            PathView Read(Relay route,RouteSample? sample) => new(route,sample,sample==null || !Fresh(sample.At),
                state.Visits.Count(v=>v.Route==route && Fresh(v.At)));
            return (Read(Relay.Primary,state.Primary),Read(Relay.Standby,state.Standby),state.Incident);
        }
    }

    void Commit(State next)
    {
        Checkpoint.SaveStrict(file,next);
        state=next;
    }

    internal void Observe(Relay route,RouteSample sample)
    {
        lock(sync)
        {
            var previous=route==Relay.Primary?state.Primary:state.Standby;
            if (!Enum.IsDefined(route) || !Fresh(sample.At) || sample.At<=previous?.At ||
                sample.Elapsed<TimeSpan.Zero || sample.CentreReady && !sample.Reachable ||
                sample.Error is not (null or "timeout" or "centre_rejected" or "centre_unavailable" or "relay_unavailable"))
                throw new InvalidDataException();
            if (route==Relay.Standby) { Commit(state with { Standby=sample }); return; }
            var incident=state.Incident;
            var since=state.Recovering;
            if (!sample.CentreReady)
            {
                if (incident.Returned!=null) incident=new();
                incident=incident with { Failure=incident.Failure??sample.At, Recovered=null };
                since=null;
            }
            else if (incident.Failure!=null && incident.Returned==null)
            {
                if (previous==null || !Fresh(previous.At))
                {
                    since=null;
                    incident=incident with { Recovered=null };
                }
                since??=sample.At;
                if (sample.At-since>=DeliveryCycle.Cadence)
                    incident=incident with { Recovered=incident.Recovered??sample.At };
            }
            Commit(state with { Primary=sample,Incident=incident,Recovering=since });
        }
    }

    internal async Task Check(RelayTransport a,RelayTransport b,Uri centre,string pins,CancellationToken ct)
    {
        var samples=await Task.WhenAll(a.Check(centre,pins,clock,ct),b.Check(centre,pins,clock,ct));
        Observe(Relay.Primary,samples[0]);
        Observe(Relay.Standby,samples[1]);
    }

    internal void Received(HttpContext context,Guid node,bool archive)
    {
        if (context.Connection.RemoteIpAddress is not { } address) return;
        lock(sync)
        {
            if (!peers.TryGetValue(new(address,context.Connection.RemotePort),out var route)) return;
            DateTimeOffset? Read(string key) => DateTimeOffset.TryParseExact(context.Request.Headers[key].ToString(),
                "O",System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.None,
                out var timestamp) && timestamp.Offset==TimeSpan.Zero && timestamp<=clock.GetUtcNow()?timestamp:null;
            Record(node,route,archive,Read("X-Specula-Failure"),Read("X-Specula-Attempt"));
        }
    }

    internal void Record(Guid node,Relay route,bool archive,DateTimeOffset? failure=null,DateTimeOffset? attempt=null)
    {
        lock(sync)
        {
            var now=clock.GetUtcNow();
            // An offline observer is no longer active, but its last use of standby
            // remains unresolved. A different station cannot prove its return.
            var incident=state.Incident;
            bool returning=route==Relay.Primary && state.Visits.Any(v=>v.Node==node && Pending(v));
            bool stable=incident.Recovered!=null && state.Primary is { CentreReady:true } last && Fresh(last.At);
            var visits=state.Visits.Where(v=>v.Node!=node && (Pending(v) || Fresh(v.At)))
                .Append(new(node,route,now,returning && !stable)).ToArray();
            var since=state.Recovering;
            if (route==Relay.Standby)
            {
                if (incident.Returned!=null) { incident=new(); since=null; }
                if (failure>=DateTimeOffset.UnixEpoch && failure<=attempt && attempt<=now)
                    incident=incident with { Failure=incident.Failure??failure, Attempt=incident.Attempt??attempt };
                incident=incident with { Use=incident.Use??now, Archive=archive?incident.Archive??now:incident.Archive,
                    Peak=Math.Max(incident.Peak,visits.Count(v=>v.Route==Relay.Standby && Fresh(v.At))) };
            }
            else if (returning && stable && !visits.Any(Pending))
                incident=incident with { Returned=incident.Returned??now };
            Commit(state with { Visits=visits, Incident=incident, Recovering=since });
        }
    }
}
