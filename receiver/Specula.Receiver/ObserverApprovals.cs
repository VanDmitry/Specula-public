using System.Security.Cryptography;
using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver;

// One protected local approval ledger per recipient. Only trusted local code
// can approve or withdraw. The wire exposes filing, status and possession checks.
internal sealed partial class ObserverApprovals
{
    sealed record Row(JoinRequest Request,JoinPackage Package,bool Revoked,Guid Decision=default,byte[]? Evidence=null);
    sealed record Book(int Schema,Guid Recipient,Guid Centre,Row[] Rows,Filed[]? Inbox=null);
    readonly Lock gate=new();
    readonly string file;
    readonly Guid recipient,centre;
    readonly ECDsa signer;
    readonly byte[] authority;
    readonly Func<Guid,byte[]?> participantKey;
    readonly Func<byte[],byte[]> protect;
    readonly TimeProvider clock;
    readonly ProfileCentre profiles;
    readonly JoinLimits limits;
    Row[] rows;

    internal ObserverApprovals(string file,Guid recipient,Guid centre,ECDsa signer,Func<Guid,byte[]?> participantKey,
        Func<byte[],byte[]> protect,Func<byte[],byte[]> unprotect,TimeProvider clock,ProfileCentre profiles,bool initial,
        JoinLimits? limits=null)
    {
        if (recipient==Guid.Empty || centre==Guid.Empty) throw new InvalidDataException();
        this.centre=centre;
        this.file=file;
        this.recipient=recipient;
        this.signer=signer;
        authority=signer.ExportSubjectPublicKeyInfo();
        this.participantKey=participantKey;
        this.protect=protect;
        this.clock=clock;
        this.profiles=profiles;
        this.limits=limits??new();
        this.limits.Validate();
        if (initial)
        {
            if (File.Exists(file)) throw new InvalidDataException();
            Save([]);
        }
        byte[] stored;
        using (var input=File.OpenRead(file))
        {
            if (input.Length is <=0 or >JoinLimits.FileLimit) throw new InvalidDataException();
            stored=new byte[input.Length];
            input.ReadExactly(stored);
        }
        var book=Wire.Decode<Book>(unprotect(stored));
        if (book.Schema!=1 || book.Recipient!=recipient || book.Centre!=centre || book.Rows==null)
            throw new InvalidDataException();
        rows=book.Rows;
        inbox=book.Inbox??[];
        foreach (var row in rows)
        {
            ObserverJoin.Verify(row.Package,row.Request,authority);
            if (row.Request.Choice.Recipient!=recipient || row.Request.Choice.Centre!=centre)
                throw new InvalidDataException();
            if (row.Evidence!=null)
            {
                if (!row.Revoked) throw new InvalidDataException();
                CleanupWire.Verify(row.Evidence,row.Request,row.Package,row.Decision);
            }
            if (row.Revoked) profiles.Withdraw(row.Request.Device.Registration);
        }
        // A pre-cleanup ledger already contains the operator's withdrawal.
        // Give that decision a stable receipt scope before serving requests.
        if (rows.Any(r=>r.Revoked && r.Decision==Guid.Empty))
            Save(rows.Select(r=>r.Revoked && r.Decision==Guid.Empty?r with {Decision=Guid.NewGuid()}:r).ToArray());
    }

    void Save(Row[] next,Filed[]? pending=null)
    {
        var bytes=JsonSerializer.SerializeToUtf8Bytes(new Book(1,recipient,centre,next,pending??inbox),Wire.Options);
        if (bytes.Length>JoinLimits.FileLimit) throw new JoinBusyException();
        var stored=protect(bytes);
        if (stored.Length>JoinLimits.FileLimit) throw new JoinBusyException();
        Checkpoint.Replace(file,stored);
        rows=next;
        if (pending!=null) inbox=pending;
    }

    internal JoinPackage Approve(Guid participant,JoinSubmission submission,JoinDirectory directory,
        DateTimeOffset until,Func<JoinRequest,bool> approved)
    {
        lock(gate)
        {
            var trusted=participantKey(participant)??throw new UnauthorizedAccessException();
            if (authority.SequenceEqual(trusted)) throw new InvalidDataException();
            var choice=ObserverJoin.Consent(submission.SignedChoice,participant,recipient,trusted,clock.GetUtcNow());
            if (choice.Centre!=centre || directory.Centre!=centre ||
                directory.A.Publisher==Convert.ToBase64String(trusted) ||
                directory.B.Publisher==Convert.ToBase64String(trusted)) throw new InvalidDataException();
            var request=PinWire.Verify<JoinRequest>(submission.SignedRequest,ObserverJoin.Key(choice.Reader));
            ObserverJoin.Match(choice,request);
            CheckReservation(request);
            ObserverJoin.Validate(directory,choice.Reader,Convert.ToBase64String(authority));
            if (until.Offset!=TimeSpan.Zero || until<=clock.GetUtcNow() || !approved(request))
                throw new UnauthorizedAccessException();
            foreach (var row in rows)
            {
                var old=row.Request.Choice;
                if (old.Application==choice.Application)
                {
                    if (row.Revoked || row.Request!=request || row.Package.Directory!=directory ||
                        ObserverJoin.Verify(row.Package,request,authority).UntilUtc!=until)
                        throw new InvalidDataException();
                    return row.Package with {Permit=row.Package.Permit.ToArray()};
                }
                if (old.Node==choice.Node || old.Registration==choice.Registration || old.Reader==choice.Reader ||
                    row.Request.Device.Fingerprint==request.Device.Fingerprint)
                    throw new InvalidDataException();
            }
            var permit=new JoinPermit(1,request,ObserverJoin.Hash(directory),until);
            if (!inbox.Any(i=>i.Request==request) && RetainedCount()>=limits.Retained)
                throw new JoinBusyException();
            var package=new JoinPackage(directory,PinWire.Sign(permit,signer));
            Save([..rows,new Row(request,package,false)]);
            return package with {Permit=package.Permit.ToArray()};
        }
    }

    internal byte[]? Reader(Guid registration)
    {
        lock(gate)
        {
            var row=rows.SingleOrDefault(r=>r.Request.Device.Registration==registration);
            return row is {Revoked:false} && profiles.Registered(row.Request.Device)
                ?ObserverJoin.Key(row.Request.Choice.Reader):null;
        }
    }

    internal void Revoke(Guid application)
    {
        lock(gate)
        {
            var row=rows.Single(r=>r.Request.Choice.Application==application);
            if (!row.Revoked || row.Decision==Guid.Empty)
                Save(rows.Select(r=>r==row?r with {Revoked=true,Decision=Guid.NewGuid()}:r).ToArray());
            profiles.Withdraw(row.Request.Device.Registration);
        }
    }

    internal void Admit(byte[] signed,ReadOnlySpan<byte> proof)
    {
        if (signed.Length is <=64 or >PinWire.Limit) throw new InvalidDataException();
        var hint=Wire.Decode<JoinProbe>(signed[64..]);
        lock(gate)
        {
            var row=rows.SingleOrDefault(r=>r.Request.Choice.Application==hint.Application);
            if (row is not {Revoked:false}) throw new UnauthorizedAccessException();
            var query=PinWire.Verify<JoinProbe>(signed,ObserverJoin.Key(row.Request.Choice.Reader));
            var now=clock.GetUtcNow();
            var permit=ObserverJoin.Verify(row.Package,row.Request,authority);
            if (query.Schema!=1 || query.Registration!=row.Request.Device.Registration || query.Recipient!=recipient ||
                query.DirectoryHash!=permit.DirectoryHash || query.Challenge==Guid.Empty ||
                query.Deadline.Offset!=TimeSpan.Zero || query.Deadline<=now || query.Deadline>now.AddSeconds(15) ||
                now>=permit.UntilUtc && !profiles.Registered(row.Request.Device) ||
                !profiles.Register(row.Request.Device,proof,true,true)) throw new UnauthorizedAccessException();
        }
    }

    internal static void Configure(WebApplication app,Func<ObserverApprovals> current)
    {
        app.MapPost(ObserverJoin.Path,async (HttpContext context)=>
        {
            var request=context.Request;
            var response=context.Response;
            response.Headers.CacheControl="no-store";
            if (!request.IsHttps || request.QueryString.HasValue || request.Headers.ContainsKey("Authorization") ||
                request.ContentType!="application/octet-stream" || request.ContentLength is not (>=97 and <=2080))
            { response.StatusCode=400; return; }
            var bytes=new byte[request.ContentLength.Value];
            try
            {
                await request.Body.ReadExactlyAsync(bytes,context.RequestAborted);
                current().Admit(bytes[32..],bytes.AsSpan(0,32));
                response.ContentType="application/octet-stream";
                response.ContentLength=1;
                await response.Body.WriteAsync(new byte[]{1},context.RequestAborted);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidDataException or
                JsonException or CryptographicException or FormatException)
            { if (!response.HasStarted) response.StatusCode=403; }
            catch (IOException) { if (!response.HasStarted) response.StatusCode=503; }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        });
    }
}
