using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver;

// Independent sender credentials. Neither an observer nor a delivery token
// can select an event's source, epoch or role in the body.
internal sealed partial class SshInbox : IDisposable
{
    internal sealed record Sender(SshSource Source,string Digest);
    readonly Sender[] senders;
    readonly SshReports[] stores;
    readonly Func<SshSource,bool> enabled;
    readonly SemaphoreSlim capacity=new(8);

    internal SshInbox(string directory,Sender vad,Sender control,Func<SshSource,bool> enabled,int historyLimit=4096,int totalLimit=8192,SshHistoryGuard? guard=null)
    {
        if (vad.Source.Role!="vad" || control.Source.Role!="control" ||
            vad.Source.Id==control.Source.Id || vad.Source.Epoch!=control.Source.Epoch ||
            vad.Source.Endpoint==control.Source.Endpoint || !Store.ValidId(vad.Digest) ||
            !Store.ValidId(control.Digest) || vad.Digest==control.Digest) throw new InvalidDataException();
        this.enabled=enabled;
        senders=[vad,control];
        var first=new SshReports(directory,vad.Source,historyLimit,totalLimit,guard);
        try { stores=[first,new SshReports(directory,control.Source,historyLimit,totalLimit,guard)]; }
        catch { first.Dispose(); throw; }
    }

    internal SshReports For(SshSource source)=>stores[Array.FindIndex(senders,s=>s.Source==source) switch
    {
        -1=>throw new UnauthorizedAccessException(),
        var index=>index
    }];

    internal SshSourceHealth[] Status(DateTimeOffset now,TimeSpan freshness)
    {
        SshSourceHealth Inspect(Sender sender)
        {
            var source=sender.Source;
            SshSourceHealth Unknown(string reason)=>new(source.Role,reason,null,null,null,null,null,null,null);
            if (!enabled(source)) return Unknown("disabled");
            try { return For(source).Health(now,freshness); }
            catch (SshCapacityException) { return Unknown("full"); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
            { return Unknown("unreadable"); }
        }
        return senders.Select(Inspect).ToArray();
    }

    int Identify(string header)
    {
        if (header.Length!=71 || !header.StartsWith("Bearer ",StringComparison.Ordinal) ||
            !header[7..].All(char.IsAsciiHexDigit)) return -1;
        var bytes=Encoding.ASCII.GetBytes(header[7..]);
        try
        {
            var digest=SHA256.HashData(bytes);
            int found=-1;
            for (int i=0;i<senders.Length;i++)
                if (CryptographicOperations.FixedTimeEquals(digest,Convert.FromHexString(senders[i].Digest))) found=i;
            return found;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal void Configure(WebApplication app)
    {
        app.Use(async (HttpContext context,RequestDelegate next)=>
        {
            var r=context.Request;
            if (r.Path!="/c6/v1/ssh-evidence") { await next(context); return; }
            var response=context.Response;
            response.Headers.CacheControl="no-store";
            if (!r.IsHttps || !HttpMethods.IsPost(r.Method) || r.QueryString.HasValue ||
                r.ContentType!="application/json" || r.ContentLength is not (>=1 and <=8192))
            { response.StatusCode=400; return; }
            int i=Identify(r.Headers.Authorization.ToString());
            if (i<0 || !enabled(senders[i].Source)) { response.StatusCode=401; return; }
            if (!capacity.Wait(0)) { response.StatusCode=429; return; }
            try
            {
                using var deadline=CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                var bytes=new byte[r.ContentLength.Value];
                await r.Body.ReadExactlyAsync(bytes,deadline.Token);
                var report=Wire.Decode<SshReport>(bytes)??throw new InvalidDataException();
                var source=senders[i].Source;
                if (!enabled(source)) { response.StatusCode=401; return; }
                var ack=stores[i].Accept(source,report);
                if (ack==null) { response.StatusCode=409; return; }
                await response.WriteAsJsonAsync(ack,Wire.Options,deadline.Token);
            }
            catch (SshCapacityException) { response.StatusCode=429; }
            catch (UnauthorizedAccessException) { response.StatusCode=403; }
            catch (Exception ex) when (ex is InvalidDataException or JsonException)
            { if (!response.HasStarted) response.StatusCode=422; else context.Abort(); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            { if (!response.HasStarted) response.StatusCode=503; else context.Abort(); }
            finally { capacity.Release(); }
        });
    }

    public void Dispose()
    {
        foreach (var store in stores) store.Dispose();
        capacity.Dispose();
    }
}
