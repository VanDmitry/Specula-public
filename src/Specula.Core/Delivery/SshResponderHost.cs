using System.Diagnostics;

namespace Specula.Delivery;

// Single owner per role. One caller schedules ticks and drains the spool
// independently via SshReportSender. No process discovery or PID recovery.
internal sealed class SshResponderHost(string root,SshSource source,SshReports spool,TimeProvider? clock=null)
    : IAsyncDisposable
{
    Process? worker;
    SshResponderFeed? feed;
    internal string State { get; private set; }="stopped";

    internal async Task<SshResponderFeed.Ready> Start(int port,int? errorMs,CancellationToken ct)
    {
        if (worker!=null || !Path.IsPathFullyQualified(root)) throw new InvalidOperationException();
        ct.ThrowIfCancellationRequested();
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        worker=Process.Start(new ProcessStartInfo("python")
        {
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,
            RedirectStandardOutput=true,WorkingDirectory=root,
            ArgumentList={"-I","-S","-B","tools/c6/u07/responder.py"}
        })??throw new IOException();
        try
        {
            feed=new(worker.StandardOutput.BaseStream,worker.StandardInput.BaseStream,source,spool,clock);
            var ready=await feed.Begin(port,errorMs,null,limit.Token);
            State="running";
            return ready;
        }
        catch { await Abort(); throw; }
    }

    // At most one ring per tick. Full means no producer ACK and no eviction.
    internal async Task<bool> Tick(CancellationToken ct)
    {
        if (State is not ("running" or "full")) throw new InvalidOperationException();
        try
        {
            for (int i=0;i<64 && await feed!.Collect(false,ct)!=null;i++) { }
            var report=await feed!.Collect(true,ct);
            State=spool.Usage is var (n,max) && n>=max ? "full":"running";
            return report!.Coverage!.Ready && State=="running";
        }
        catch (SshCapacityException) { State="full"; return false; }
        catch { await Abort(); throw; }
    }

    // Refuse to discard the ring on quota pressure. Drain confirmed records
    // and call Stop again. Emergency abort never produces a clean stop.
    internal async Task<bool> Stop(CancellationToken ct)
    {
        if (worker==null) return State=="stopped";
        try
        {
            if (State!="draining")
            {
                await feed!.Pause(ct);
                State="draining";
            }
            while (await feed!.Collect(false,ct)!=null) { }
            worker.StandardInput.Close();
            await worker.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(6),ct);
            if (worker.ExitCode!=0) throw new IOException();
            worker.Dispose();
            worker=null;
            feed=null;
            State="stopped";
            return true;
        }
        catch (SshCapacityException) { return false; }
        catch { await Abort(); throw; }
    }

    async Task Abort()
    {
        State="interrupted";
        if (worker==null) return;
        if (!worker.HasExited)
        {
            worker.Kill();
            await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(6));
        }
        worker.Dispose();
        worker=null;
        feed=null;
    }

    public async ValueTask DisposeAsync()
    {
        if (worker!=null) await Abort();
    }
}
