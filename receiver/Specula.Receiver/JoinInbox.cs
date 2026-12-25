using System.Security.Cryptography;
using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver;

internal sealed partial class ObserverApprovals
{
    sealed record Filed(JoinRequest Request,JoinSubmission Submission,string Digest,bool Refused);
    Filed[] inbox=[];

    int RetainedCount()
    {
        var filed=inbox.Select(i=>i.Request.Choice.Application).ToHashSet();
        return inbox.Length+rows.Count(r=>!filed.Contains(r.Request.Choice.Application));
    }

    IEnumerable<Filed> Pending()
    {
        var decided=rows.Select(r=>r.Request.Choice.Application).ToHashSet();
        return inbox.Where(i=>!i.Refused && !decided.Contains(i.Request.Choice.Application));
    }

    static bool Overlap(JoinRequest x,JoinRequest y)=>
        x.Choice.Application==y.Choice.Application || x.Choice.Registration==y.Choice.Registration ||
        x.Choice.Node==y.Choice.Node || x.Choice.Reader==y.Choice.Reader ||
        x.Device.Fingerprint==y.Device.Fingerprint || x.Device.Delivery.Hash==y.Device.Delivery.Hash;

    void CheckReservation(JoinRequest request)
    {
        if (inbox.Any(i=>Overlap(request,i.Request) && (i.Refused || i.Request!=request)))
            throw new InvalidDataException();
    }

    // These are local operator methods. No endpoint can perform either decision.
    internal JoinRequest[] Waiting()
    {
        lock(gate)
            return Pending().Select(i=>i.Request).ToArray();
    }

    internal void Refuse(JoinRequest reviewed)
    {
        lock(gate)
        {
            var item=inbox.Single(i=>i.Request==reviewed);
            if (rows.Any(r=>r.Request==reviewed)) throw new InvalidOperationException();
            if (!item.Refused) Save(rows,inbox.Select(i=>i==item?item with {Refused=true}:i).ToArray());
        }
    }

    internal void ApproveFiled(JoinRequest reviewed,JoinDirectory directory,DateTimeOffset until)
    {
        lock(gate)
        {
            var item=inbox.Single(i=>i.Request==reviewed);
            if (item.Refused) throw new InvalidOperationException();
            Approve(reviewed.Choice.Participant,item.Submission,directory,until,request=>request==reviewed);
        }
    }

    Filed VerifySubmission(JoinSubmission submission,DateTimeOffset now)
    {
        if (submission.SignedChoice is not {Length:>64 and <=PinWire.Limit} ||
            submission.SignedRequest is not {Length:>64 and <=PinWire.Limit}) throw new InvalidDataException();
        var participant=Wire.Decode<JoinChoice>(submission.SignedChoice[64..]).Participant;
        var trusted=participantKey(participant)??throw new UnauthorizedAccessException();
        if (trusted.SequenceEqual(authority)) throw new InvalidDataException();
        var choice=ObserverJoin.Consent(submission.SignedChoice,participant,recipient,trusted,now);
        if (choice.Centre!=centre) throw new InvalidDataException();
        var reader=ObserverJoin.Key(choice.Reader);
        if (reader.SequenceEqual(authority)) throw new InvalidDataException();
        var request=PinWire.Verify<JoinRequest>(submission.SignedRequest,reader);
        ObserverJoin.Match(choice,request);
        if (!Store.ValidId(request.Device.Fingerprint) || !Store.ValidId(request.Device.Delivery.Hash))
            throw new InvalidDataException();
        return new(request,submission,JoinExchange.Hash(submission),false);
    }

    internal JoinResult ExchangeApplication(JoinPost post,CancellationToken cancel=default)
    {
        if (post.Query is not {Length:>64 and <=PinWire.Limit}) throw new InvalidDataException();
        var hint=Wire.Decode<JoinQuery>(post.Query[64..]);
        cancel.ThrowIfCancellationRequested();
        // Never hold the operator/revocation lock for untrusted signature
        // checks or external key lookups. Reconcile under the lock before use.
        var proposed=post.Submission==null?null:VerifySubmission(post.Submission,clock.GetUtcNow());
        Filed? snapshot=proposed;
        if (snapshot==null)
        {
            if (!gate.TryEnter(100)) throw new JoinBusyException();
            try { snapshot=inbox.SingleOrDefault(i=>i.Request.Choice.Application==hint.Application); }
            finally { gate.Exit(); }
        }
        if (snapshot==null) throw new UnauthorizedAccessException();
        var choice=snapshot.Request.Choice;
        var query=PinWire.Verify<JoinQuery>(post.Query,ObserverJoin.Key(choice.Reader));
        if (!gate.TryEnter(100)) throw new JoinBusyException();
        try
        {
            cancel.ThrowIfCancellationRequested();
            var now=clock.GetUtcNow();
            var existing=inbox.SingleOrDefault(i=>i.Request.Choice.Application==hint.Application);
            var item=existing??proposed??throw new UnauthorizedAccessException();
            if (query.Schema!=1 || query.Centre!=centre || query.Recipient!=recipient ||
                query.Registration!=choice.Registration || query.Application!=choice.Application ||
                query.SubmissionHash!=item.Digest || query.Submit!=(proposed!=null) ||
                proposed!=null && (proposed.Digest!=item.Digest || proposed.Request!=item.Request) ||
                query.Nonce==Guid.Empty || query.Deadline.Offset!=TimeSpan.Zero ||
                query.Deadline<=now || query.Deadline>now.AddSeconds(10)) throw new InvalidDataException();

            if (existing==null)
            {
                if (rows.Any(r=>Overlap(r.Request,item.Request))) throw new InvalidDataException();
                CheckReservation(item.Request);
                if (Pending().Count()>=limits.Pending || RetainedCount()>=limits.Retained)
                    throw new JoinBusyException();
                Save(rows,[..inbox,item]);
            }
            var row=rows.SingleOrDefault(r=>r.Request==item.Request);
            JoinPackage? package=null;
            JoinProgress status;
            if (item.Refused) status=JoinProgress.Refused;
            else if (row==null) status=JoinProgress.Waiting;
            else if (row.Revoked) status=JoinProgress.Revoked;
            else if (ObserverJoin.Verify(row.Package,row.Request,authority).UntilUtc<=now) status=JoinProgress.Expired;
            else
            {
                status=JoinProgress.Installed;
                package=row.Package with {Permit=row.Package.Permit.ToArray()};
            }
            var answer=new JoinAnswer(query,status,package==null?null:JoinExchange.Hash(package));
            return new(PinWire.Sign(answer,signer),package);
        }
        finally { gate.Exit(); }
    }

    internal static void ConfigureInbox(WebApplication app,Func<ObserverApprovals> current,JoinIngress? ingress=null)
    {
        var slots=ingress??new JoinIngress();
        app.MapPost(JoinExchange.Path,(HttpContext context)=>slots.Handle(context,Process));
        async Task Process(HttpContext context)
        {
            var request=context.Request;
            var response=context.Response;
            var bytes=new byte[request.ContentLength!.Value];
            try
            {
                await request.Body.ReadExactlyAsync(bytes,context.RequestAborted);
                var result=current().ExchangeApplication(Wire.Decode<JoinPost>(bytes),context.RequestAborted);
                var answer=JsonSerializer.SerializeToUtf8Bytes(result,Wire.Options);
                if (answer.Length>JoinExchange.ReplyLimit) throw new InvalidDataException();
                response.ContentType="application/octet-stream";
                response.ContentLength=answer.Length;
                await response.Body.WriteAsync(answer,context.RequestAborted);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidDataException or
                JsonException or CryptographicException or FormatException or ArgumentException)
            { if (!response.HasStarted) response.StatusCode=403; }
            catch (JoinBusyException)
            {
                if (!response.HasStarted) { response.StatusCode=429; response.Headers.RetryAfter="60"; }
            }
            catch (IOException) { if (!response.HasStarted) response.StatusCode=503; }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
    }
}
