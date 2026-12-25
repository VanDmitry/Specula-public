using System.Security.Cryptography;
using System.Text.Json;

namespace Specula.Delivery;

// C6 composes with the existing DeliveryCycle. No timer, second heartbeat, queue,
// participant prompt or new right. Invoke Reconcile only at a local round boundary.
internal sealed class ExternalCycle(RoutedExchange routes,Enrollment device,int target,
    Func<Relay,ProfileChannel> channel,Func<bool> allowed,Func<Method,ProfileChecks> checks,
    IProfileVault vault,TimeProvider time,Func<CancellationToken,Task<RouteSample>> checkPrimary) : IExchange
{
    readonly Dictionary<Method,ProfileAgent> agents=[];
    bool registered;
    long? revision;
    Relay receivedOn;

    internal async Task<bool> Enroll(CancellationToken ct)
    {
        if (!allowed()) return false;
        if (!registered)
        {
            await routes.CheckRecovery(checkPrimary,ct);
            if (!allowed()) return false;
            registered=await routes.Register(route=>channel(route).Register(device),ct);
        }
        return registered;
    }

    public async Task<HeartbeatReply> Beat(Heartbeat message,CancellationToken ct) =>
        (await BeatWithCapabilities(message,ct)).Reply;

    public async Task<(HeartbeatReply Reply,bool Fresh)> BeatWithCapabilities(Heartbeat message,CancellationToken ct)
    {
        revision=null;
        if (message.Node!=device.Node || !allowed()) throw new UnauthorizedAccessException();
        if (registered) await routes.CheckRecovery(checkPrimary,ct);
        if (!await Enroll(ct) || !allowed()) throw new UnauthorizedAccessException();
        var (reply,fresh)=await routes.BeatWithCapabilities(message,ct);
        if (reply.Centre?.Node==device.Node && reply.Centre.Beat==message.Beat && message.State=="observing")
        {
            revision=routes.ProfileNotice;
            receivedOn=routes.Selected;
        }
        return (reply,fresh);
    }

    public Task<StorageReceipt> Push(Upload upload,CancellationToken ct)
    {
        if (!registered || upload.Node!=device.Node || !allowed()) throw new UnauthorizedAccessException();
        return routes.Push(upload,ct);
    }

    internal IReadOnlyDictionary<Method,string> Reconcile()
    {
        var results=new Dictionary<Method,string>();
        if (revision==null || !registered || !allowed()) return results;
        foreach (var method in Enum.GetValues<Method>())
        {
            if (!(method==Method.Awg?device.Awg:device.Xray)) continue;
            try
            {
                if (!allowed()) break;
                if (!agents.TryGetValue(method,out var agent))
                    agents[method]=agent=new ProfileAgent(device.Registration,vault,()=>checks(method),time);
                var slot=new Assignment(device.Registration,target,method);
                results[method]=agent.Synchronize(slot,revision,channel(receivedOn))?"synchronized":"deferred";
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or UnauthorizedAccessException
                or InvalidDataException or JsonException or CryptographicException or InvalidOperationException)
            {
                // Do not replay a possibly committed operation or move the notice
                // to another route. Only a transport failure affects the next cycle.
                if (ex is HttpRequestException { StatusCode:null or System.Net.HttpStatusCode.BadGateway
                    or System.Net.HttpStatusCode.GatewayTimeout or System.Net.HttpStatusCode.ServiceUnavailable })
                    routes.Failed(receivedOn);
                results[method]="unconfirmed";
            }
        }
        return results;
    }
}
