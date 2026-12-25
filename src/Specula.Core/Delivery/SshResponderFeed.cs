using System.Text.Json;

namespace Specula.Delivery;

// One serialized reader per supervised responder. Close both pipes on timeout
// or malformed framing. Only the sender owns the durable queue and HTTPS token.
internal sealed class SshResponderFeed(Stream replies,Stream commands,SshSource source,SshReports journal,TimeProvider? time=null)
{
    internal sealed record Ready(int Port,byte[] Public);
    bool initialized,failed;
    Guid? boot;
    readonly TimeProvider clock=time??TimeProvider.System;
    DateTimeOffset initial;
    long stamp;
    int? bound;

    internal async Task Pause(CancellationToken ct)
    {
        if ((await Frame("pause",ct)).ValueKind!=JsonValueKind.True) throw new InvalidDataException();
    }

    async Task<JsonElement> Frame(object? command,CancellationToken cancel)
    {
        if (failed) throw new InvalidOperationException();
        failed=true;
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        if (command!=null)
        {
            await commands.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(command,Wire.Options),limit.Token);
            await commands.WriteAsync("\n"u8.ToArray(),limit.Token);
            await commands.FlushAsync(limit.Token);
        }
        var bytes=new byte[8193];
        int n=0;
        while (n<bytes.Length)
        {
            int read=await replies.ReadAsync(bytes.AsMemory(n),limit.Token);
            if (read==0) throw new EndOfStreamException();
            n+=read;
            if (bytes[n-1]!=10) continue;
            var frame=JsonSerializer.Deserialize<JsonElement>(bytes.AsSpan(0,n-1),Wire.Options);
            failed=false;
            return frame;
        }
        throw new InvalidDataException();
    }

    internal async Task<Ready> Begin(int port,int? clockErrorMs,byte[]? privateKey,CancellationToken ct)
    {
        if (initialized) throw new InvalidOperationException();
        initialized=true;
        initial=clock.GetUtcNow();
        stamp=clock.GetTimestamp();
        bound=clockErrorMs is >=0 and <=50 ? clockErrorMs : null;
        // The parent supplies a pre-provisioned key via the inherited pipe.
        // Null requests a fresh synthetic identity on the isolated fixture.
        var request=new { role=source.Role,source=source.Id,endpoint=source.Endpoint,
            epoch=source.Epoch,port,clockErrorMs,hostKey=privateKey };
        var bytes=JsonSerializer.SerializeToUtf8Bytes(request);
        try
        {
            await commands.WriteAsync(bytes,ct);
            await commands.WriteAsync("\n"u8.ToArray(),ct);
            await commands.FlushAsync(ct);
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); }
        var ready=(await Frame(null,ct)).Deserialize<Ready>(Wire.Options)??throw new InvalidDataException();
        if (ready.Port is <=1024 or >65535 || port!=0 && port!=ready.Port ||
            ready.Public.Length is <32 or >1024) throw new InvalidDataException();
        return ready;
    }

    internal async Task<SshReport?> Collect(bool coverage,CancellationToken ct)
    {
        if (!initialized) throw new InvalidOperationException();
        var frame=await Frame(coverage?"coverage":"next",ct);
        if (!coverage && frame.ValueKind==JsonValueKind.Null) return null;
        var report=frame.Deserialize<SshReport>(Wire.Options)??throw new InvalidDataException();
        report.Verify(source);
        if (coverage!=(report.Coverage!=null)) throw new InvalidDataException();
        var drift=(clock.GetUtcNow()-initial-clock.GetElapsedTime(stamp)).Duration();
        if (drift>TimeSpan.FromMilliseconds(bound??0)) bound=null;
        if (report.Event is { } e && (bound==null || e.ClockErrorMs!=bound))
            report=report with { Event=e with { ClockErrorMs=null } };
        if (report.Coverage is { } sample)
        {
            var margin=TimeSpan.FromMilliseconds(bound??0);
            sample=bound!=null && sample.ThroughUtc-sample.SinceUtc>=margin+margin
                ?sample with { SinceUtc=sample.SinceUtc+margin,ThroughUtc=sample.ThroughUtc-margin }
                :sample with { Ready=false };
            boot??=sample.Boot;
            if (sample.Boot!=boot) throw new InvalidDataException();
            // The producer can have an empty ring while earlier events still
            // await a centre receipt in the sender's spool.
            int pending=journal.Pending().Count(r=>r.Event!=null);
            report=report with { Coverage=sample with { Queued=checked(sample.Queued+pending) } };
        }
        if (journal.Accept(source,report)==null) throw new InvalidDataException();
        if (!coverage && (await Frame(new {ack=report.Id},ct)).ValueKind!=JsonValueKind.True)
            throw new InvalidDataException();
        return report;
    }
}
