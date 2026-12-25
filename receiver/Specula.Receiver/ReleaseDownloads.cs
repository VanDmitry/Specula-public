namespace Specula.Receiver;

// Charge the full package to each response, including responses from retired feeds.
// No waiting list. A client cannot reserve a second slot by changing relays.
internal sealed class ReleaseDownloads
{
    readonly Lock gate=new();
    readonly HashSet<Guid> active=[];
    readonly int count;
    readonly long budget;
    readonly TimeSpan timeout;
    long held;

    internal ReleaseDownloads(int count=4,long budget=128L*1024*1024,TimeSpan? timeout=null)
    {
        this.timeout=timeout??TimeSpan.FromMinutes(2);
        if (count<1 || budget<1 || this.timeout<=TimeSpan.Zero || this.timeout>TimeSpan.FromMinutes(10))
            throw new ArgumentOutOfRangeException();
        this.count=count;
        this.budget=budget;
    }

    internal (int Active,long Bytes) Usage { get { lock(gate) return (active.Count,held); } }
    internal bool Fits(long bytes)=>bytes>0 && bytes<=budget;

    internal bool TryBegin(Guid node,int bytes)
    {
        lock(gate)
        {
            if (active.Count>=count || bytes<=0 || bytes>budget-held || !active.Add(node)) return false;
            held+=bytes;
            return true;
        }
    }

    // Called immediately after reservation, outside the feed lock.
    internal async Task Write(HttpContext context,Guid node,byte[] package)
    {
        try
        {
            using var limit=CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            limit.CancelAfter(timeout);
            var response=context.Response;
            response.ContentType="application/octet-stream";
            response.ContentLength=package.Length;
            const int chunk=64*1024;
            for (int offset=0;offset<package.Length;offset+=chunk)
            {
                limit.Token.ThrowIfCancellationRequested();
                await response.Body.WriteAsync(package.AsMemory(offset,Math.Min(chunk,package.Length-offset)),limit.Token);
            }
            await response.Body.FlushAsync(limit.Token);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            context.Abort();
        }
        finally
        {
            lock(gate)
            {
                active.Remove(node);
                held-=package.Length;
            }
        }
    }
}
