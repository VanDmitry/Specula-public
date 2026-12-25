using System.Net.Http.Headers;
using System.Text.Json;

namespace Specula.Delivery;

internal enum EvidenceDelivery { Empty,Confirmed,Conflict }

// The unprivileged reporter owns its token and spool. The responder never sees
// the token. Retry via another instance only on a later delivery opportunity.
internal sealed class SshReportSender : IDisposable
{
    readonly HttpClient http;
    readonly SshSource source;
    readonly Func<string> token;

    internal SshReportSender(Uri centre,string pins,Func<CancellationToken,ValueTask<Stream>> connect,
        SshSource source,Func<string> token)
    {
        this.source=source;
        this.token=token;
        http=new HttpClient(OpaqueBridge.Through(centre,pins,connect))
        {
            BaseAddress=centre,Timeout=TimeSpan.FromSeconds(30),MaxResponseContentBufferSize=1024
        };
    }

    internal async Task<SshAck> Send(SshReport report,CancellationToken ct)
    {
        var expected=report.Verify(source);
        using var request=new HttpRequestMessage(HttpMethod.Post,"c6/v1/ssh-evidence")
        {
            Content=new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(report,Wire.Options))
        };
        request.Content.Headers.ContentType=new("application/json");
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token());
        using var response=await http.SendAsync(request,ct);
        response.EnsureSuccessStatusCode();
        var ack=Wire.Decode<SshAck>(await response.Content.ReadAsByteArrayAsync(ct));
        if (ack!=expected) throw new InvalidDataException();
        return ack;
    }

    // The scheduler picks the route and serializes opportunities for one spool.
    // Only the pinned receiver's conflict response takes a record out of rotation.
    internal Task<EvidenceDelivery> DeliverOne(SshReports queue,CancellationToken ct) =>
        DeliverOne(queue,source,Send,ct);

    internal static async Task<EvidenceDelivery> DeliverOne(SshReports queue,SshSource source,
        Func<SshReport,CancellationToken,Task<SshAck>> send,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (queue.Next(source) is not { } report) return EvidenceDelivery.Empty;
        SshAck ack;
        try { ack=await send(report,ct); }
        catch (HttpRequestException ex) when (ex.StatusCode==System.Net.HttpStatusCode.Conflict)
        {
            queue.Quarantine(report);
            return EvidenceDelivery.Conflict;
        }
        ct.ThrowIfCancellationRequested();
        queue.Acknowledge(ack);
        return EvidenceDelivery.Confirmed;
    }

    public void Dispose()=>http.Dispose();
}
