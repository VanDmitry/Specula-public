using System.Security.Cryptography;
using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver;

// Mount only on the dedicated owner origin. No issuer, device or activation
// methods are exposed. A status query must never create a new stop record.
internal static class StopEndpoint
{
    internal static void Configure(WebApplication app,Guid epoch,Guid recipient,
        byte[] requestKey,byte[] responseKey,TimeProvider clock,IOfflineRetirement owner)
    {
        if (epoch==Guid.Empty || recipient==Guid.Empty || requestKey.Length!=32 || responseKey.Length!=32 ||
            CryptographicOperations.FixedTimeEquals(requestKey,responseKey)) throw new InvalidDataException();
        Map(app,StopWire.Path,(body,now)=>
        {
            var q=StopWire.ReadRequest(body,requestKey,epoch,recipient,now);
            return (q,state=>StopWire.Answer(new(q,state),responseKey));
        },clock,owner);
    }

    internal static void Configure(WebApplication app,StopIdentity identity,TimeProvider clock,IOfflineRetirement owner)
    {
        Map(app,StopIdentity.Path,(body,now)=>
        {
            var (q,pair)=identity.ReadRequest(body,now);
            return (q,state=>identity.Answer(new(q,state),pair));
        },clock,owner);
        Handle(app,StopIdentity.Keys,(body,_)=>Task.FromResult<byte[]?>(identity.Respond(body,clock.GetUtcNow())));
    }

    static void Map(WebApplication app,string path,
        Func<byte[],DateTimeOffset,(StopQuery Query,Func<StopState,byte[]> Answer)> read,
        TimeProvider clock,IOfflineRetirement owner)
    {
        Handle(app,path,async (body,context)=>
        {
            var (query,answer)=read(body,clock.GetUtcNow());
            var remaining=query.Deadline-clock.GetUtcNow();
            if (remaining<=TimeSpan.Zero) { context.Response.StatusCode=408; return null; }
            using var limit=CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            limit.CancelAfter(remaining);
            var state=await owner.RequestStop(query.Notice,query.Verify,limit.Token).WaitAsync(limit.Token);
            if (state!=StopState.Accepted && !(query.Verify && state==StopState.Stopped))
            { context.Response.StatusCode=409; return null; }
            limit.Token.ThrowIfCancellationRequested();
            return answer(state);
        });
    }

    static void Handle(WebApplication app,string path,Func<byte[],HttpContext,Task<byte[]?>> process)
    {
        app.MapPost(path,async (HttpContext context)=>
        {
            var r=context.Request;
            var response=context.Response;
            response.Headers.CacheControl="no-store";
            if (!r.IsHttps || r.QueryString.HasValue || r.Headers.ContainsKey("Authorization") ||
                r.ContentType!="application/octet-stream" || r.ContentLength is not (>=33 and <=StopWire.Limit))
            { response.StatusCode=400; return; }
            var body=new byte[r.ContentLength.Value];
            try
            {
                await r.Body.ReadExactlyAsync(body,context.RequestAborted);
                var answer=await process(body,context);
                if (answer==null) return;
                response.ContentType="application/octet-stream";
                response.ContentLength=answer.Length;
                await response.Body.WriteAsync(answer,context.RequestAborted);
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException or CryptographicException or FormatException)
            { if (!response.HasStarted) response.StatusCode=403; }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException)
            { if (!response.HasStarted) response.StatusCode=503; }
            finally { CryptographicOperations.ZeroMemory(body); }
        });
    }
}
