using System.Security.Cryptography;
using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver;

internal enum ServerRemoval { Unknown,Pending,Removed }
internal enum LocalRemoval { Unknown,Reported }
internal sealed record WithdrawalView(bool Revoked,ServerRemoval Server,LocalRemoval Device);

internal sealed partial class ObserverApprovals
{
    // Local operator API. A device report is a signed statement by the
    // enrolled reader, not evidence that the remote engine stopped.
    internal WithdrawalView Withdrawal(Guid application)
    {
        lock(gate)
        {
            var row=rows.Single(r=>r.Request.Choice.Application==application);
            return new(row.Revoked,row.Revoked?profiles.RemovalStatus(row.Request.Device):ServerRemoval.Unknown,
                row.Evidence==null?LocalRemoval.Unknown:LocalRemoval.Reported);
        }
    }

    internal byte[] CleanupReply(CleanupPost post)
    {
        if (post.Signed is not {Length:>64 and <=PinWire.Limit}) throw new InvalidDataException();
        if (!gate.TryEnter(100)) throw new JoinBusyException();
        try
        {
            var row=rows.SingleOrDefault(r=>r.Request.Choice.Application==post.Application);
            if (row is not {Revoked:true} || row.Decision==Guid.Empty) throw new UnauthorizedAccessException();
            if (!post.Report)
            {
                var query=PinWire.Verify<CleanupQuery>(post.Signed,ObserverJoin.Key(row.Request.Choice.Reader));
                var now=clock.GetUtcNow();
                if (query.Schema!=1 || query.Application!=post.Application ||
                    query.Binding!=CleanupWire.Binding(row.Request,row.Package) || query.Challenge==Guid.Empty ||
                    query.Deadline.Offset!=TimeSpan.Zero || query.Deadline<=now || query.Deadline>now.AddSeconds(10))
                    throw new UnauthorizedAccessException();
                return PinWire.Sign(new CleanupOrder(query,row.Decision),signer);
            }

            CleanupWire.Verify(post.Signed,row.Request,row.Package,row.Decision);
            if (row.Evidence==null)
                Save(rows.Select(r=>r==row?r with {Evidence=post.Signed.ToArray()}:r).ToArray());
            // Re-signing the same statement after a crash may produce a
            // different ECDSA signature. Keep the first verified statement.
            return PinWire.Sign(new CleanupAck(1,row.Decision,JoinExchange.Hash(post.Signed)),signer);
        }
        finally { gate.Exit(); }
    }

    internal static void ConfigureCleanup(WebApplication app,Func<ObserverApprovals> current,JoinIngress ingress)
    {
        app.MapPost(CleanupWire.Path,(HttpContext context)=>ingress.Handle(context,Process));
        async Task Process(HttpContext context)
        {
            var response=context.Response;
            var bytes=new byte[context.Request.ContentLength!.Value];
            try
            {
                await context.Request.Body.ReadExactlyAsync(bytes,context.RequestAborted);
                var answer=current().CleanupReply(Wire.Decode<CleanupPost>(bytes));
                response.ContentType="application/octet-stream";
                response.ContentLength=answer.Length;
                await response.Body.WriteAsync(answer,context.RequestAborted);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidDataException or
                JsonException or CryptographicException or FormatException or ArgumentException)
            { if (!response.HasStarted) response.StatusCode=403; }
            catch (IOException) { if (!response.HasStarted) response.StatusCode=503; }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
    }
}
