namespace Specula.Delivery;

// One serialized owner per authenticated source and epoch. Caller supplies the
// existing cadence. No second queue, background retry loop or heartbeat.
internal sealed class SshDeliveryCycle(TimeProvider clock,string state,SshReports spool,SshSource source,
    SshReportSender primary,SshReportSender standby,Func<CancellationToken,Task<RouteSample>> checkPrimary)
    : RelaySchedule(clock,state)
{
    int busy;
    internal async Task<EvidenceDelivery> Tick(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref busy,1)!=0) throw new InvalidOperationException();
        try
        {
            await CheckRecovery(checkPrimary,ct);
            return await SshReportSender.DeliverOne(spool,source,(report,token)=>
                Send(route=>(route==Relay.Primary?primary:standby).Send(report,token),false,token),ct);
        }
        finally { Volatile.Write(ref busy,0); }
    }
}
