using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Specula.Delivery;

namespace Specula.Receiver;

// Lab policy. The pending budget and the retained history budget are distinct.
// Only new applications consume either budget. A full history requires an
// operator decision, never automatic deletion of a refusal or a revocation.
internal sealed record JoinLimits(int Pending=32,int Retained=256)
{
    internal const int FileLimit=32*1024*1024;

    internal void Validate()
    {
        if (Pending<1 || Pending>Retained || Retained>256) throw new ArgumentOutOfRangeException();
    }
}

internal sealed class JoinBusyException : IOException;

// Install only on the dedicated registration/recovery listener. Never put
// a connection lifetime on a delivery or VPN listener.
internal sealed class JoinIngress
{
    readonly SemaphoreSlim submissions,queries;
    readonly int maximum;
    readonly TimeSpan timeout;
    int connections;
    internal int Connections=>Volatile.Read(ref connections);
    internal int ConnectionLimit=>maximum+8;
    internal int Active=>maximum-submissions.CurrentCount-queries.CurrentCount;

    internal JoinIngress(int filings=4,int polls=4,TimeSpan? budget=null)
    {
        timeout=budget??TimeSpan.FromSeconds(3);
        if (filings is <1 or >32 || polls is <1 or >32 ||
            timeout<TimeSpan.FromMilliseconds(100) || timeout>TimeSpan.FromSeconds(10))
            throw new ArgumentOutOfRangeException();
        submissions=new(filings,filings);
        queries=new(polls,polls);
        maximum=filings+polls;
    }

    internal void Configure(KestrelServerOptions options)
    {
        var limits=options.Limits;
        limits.MaxConcurrentConnections=ConnectionLimit;
        limits.MaxRequestBodySize=JoinExchange.Limit;
        limits.RequestHeadersTimeout=TimeSpan.FromSeconds(3);
        limits.KeepAliveTimeout=TimeSpan.FromSeconds(3);
        limits.MaxRequestLineSize=1024;
        limits.MaxRequestHeadersTotalSize=8192;
        limits.MaxRequestHeaderCount=32;
    }

    // Register before UseHttps. Includes handshakes and slow/incomplete
    // headers, which do not yet have an HttpContext.
    internal void Bound(ListenOptions listener)
    {
        listener.Protocols=HttpProtocols.Http1;
        listener.Use(next=>async connection=>
        {
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var abort=deadline.Token.Register(()=>connection.Abort());
            Interlocked.Increment(ref connections);
            try { await next(connection); }
            finally { Interlocked.Decrement(ref connections); }
        });
    }

    internal async Task Handle(HttpContext context,RequestDelegate handle)
    {
        var request=context.Request;
        var response=context.Response;
        response.Headers.CacheControl="no-store";
        if (!request.IsHttps || request.QueryString.HasValue || request.Headers.ContainsKey("Authorization") ||
            request.ContentType!="application/octet-stream" || request.ContentLength is not (>0 and <=JoinExchange.Limit))
        {
            response.StatusCode=request.ContentLength>JoinExchange.Limit?413:400;
            return;
        }
        // A compact status request has its own slots. Size is only a
        // scheduling hint. Both lanes require the complete signature checks.
        var lane=request.ContentLength<=1024?queries:submissions;
        if (!lane.Wait(0))
        {
            response.StatusCode=429;
            response.Headers.RetryAfter="60";
            return;
        }
        try
        {
            using var deadline=new CancellationTokenSource(timeout);
            using var abort=deadline.Token.Register(context.Abort);
            await handle(context);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
        finally { lane.Release(); }
    }
}
