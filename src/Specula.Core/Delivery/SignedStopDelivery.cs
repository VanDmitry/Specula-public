namespace Specula.Delivery;

internal sealed class SignedStopDelivery(StopIdentity identity,Uri owner,string pins,
    RelayTransport primary,RelayTransport standby,TimeSpan attempt,TimeProvider clock)
    : StopRoutes(owner,pins,primary,standby,attempt,clock),IOfflineRetirement
{
    internal Task<bool> Maintain(TimeSpan interval,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        identity.Schedule(UtcNow,interval);
        return Synchronize(cancel);
    }

    // One coordinator per pair. Repeat after any unknown result, including
    // startup with a staged local key or a missing commit acknowledgement.
    internal async Task<bool> Synchronize(CancellationToken cancel)
    {
        for (int step=0;step<2;step++)
        {
            var result=await Exchange(StopIdentity.Keys,deadline=>
            {
                var call=identity.Start(deadline);
                return (call.Body,(data,now)=>
                {
                    identity.Confirm(call.Request,data,now);
                    return call.Request.Prepare?Progress.Prepared:Progress.Confirmed;
                });
            },Progress.Unknown,cancel).ConfigureAwait(false);
            if (result!=Progress.Prepared) return result==Progress.Confirmed;
        }
        return false;
    }

    enum Progress { Unknown,Prepared,Confirmed }

    public Task<StopState> RequestStop(StopNotice notice,bool verify,CancellationToken cancel)=>
        Exchange(StopIdentity.Path,deadline=>
        {
            var q=new StopQuery(3,identity.Epoch,notice,verify,Guid.NewGuid(),deadline);
            return (identity.Request(q),(data,now)=>identity.ReadAnswer(data,q,now));
        },StopState.Unknown,cancel);
}
