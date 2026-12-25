using System.Security.Cryptography;
using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver;

internal static class ProfileEndpoint
{
    // Separate opt-in route. A device can read an operator decision, never create it.
    internal static void ConfigureAssignments(WebApplication app,ProfileCentre centre,Guid recipient,
        bool allowPairing=false)
    {
        // Both operations authenticate the device proof themselves. MapPost
        // would run behind the independent archive authorization middleware.
        app.Use(async (HttpContext context,RequestDelegate next)=>
        {
            var r=context.Request;
            bool pairing=allowPairing && r.Path==ProfileChannel.KeyPath;
            if (!pairing && r.Path!="/c6/v2/awg-assignment") { await next(context); return; }
            var response=context.Response;
            response.Headers.CacheControl="no-store";
            if (!r.IsHttps || !HttpMethods.IsPost(r.Method) || r.QueryString.HasValue ||
                r.Headers.ContainsKey("Authorization") || r.ContentType!="application/octet-stream" ||
                r.ContentLength is not (>=33 and <=2048) || !pairing && r.ContentLength>1024)
            { response.StatusCode=400; return; }
            var body=new byte[r.ContentLength.Value];
            try
            {
                await r.Body.ReadExactlyAsync(body,context.RequestAborted);
                if (pairing)
                {
                    var pair=Wire.Decode<AwgPair>(body[32..]);
                    if (pair.Schema!=2 || pair.Recipient!=recipient || pair.Order?.Slot==null ||
                        pair.PublicKey is not {Length:32} || !centre.PairAwg(pair.Order,body.AsSpan(0,32),
                            new(recipient,Convert.ToHexString(pair.PublicKey))))
                    { response.StatusCode=409; return; }
                    response.StatusCode=204;
                    return;
                }
                var query=Wire.Decode<AwgInquiry>(body[32..]);
                if (query.Schema!=2 || query.Registration==Guid.Empty || query.Recipient!=recipient)
                    throw new UnauthorizedAccessException();
                var assignment=centre.AssignedAwg(query,body.AsSpan(0,32));
                if (assignment==null) { response.StatusCode=204; return; }
                var data=JsonSerializer.SerializeToUtf8Bytes(assignment,Wire.Options);
                response.ContentType="application/octet-stream";
                response.ContentLength=data.Length;
                await response.Body.WriteAsync(data,context.RequestAborted);
            }
            catch (UnauthorizedAccessException) { response.StatusCode=403; }
            catch (Exception ex) when (ex is JsonException or InvalidDataException) { response.StatusCode=422; }
            catch (IOException) when (!response.HasStarted) { response.StatusCode=503; }
            finally { CryptographicOperations.ZeroMemory(body); }
        });
    }

    // A delivery-only centre needs the same end-to-end probe without enabling enrollment.
    internal static void ConfigurePath(WebApplication app)
    {
        app.Use(async (context,next)=>
        {
            var r=context.Request;
            if (r.Path=="/c6/v1/path" && HttpMethods.IsHead(r.Method) && r.IsHttps)
            {
                context.Response.Headers.CacheControl="no-store";
                context.Response.StatusCode=204;
                return;
            }
            await next(context);
        });
    }

    // Install before Pilot's separate authorization middleware. Approval compares the
    // complete pre-authorized enrollment, including its proof digest and terms.
    internal static void Configure(WebApplication app,ProfileCentre centre,Guid recipient,
        Func<Enrollment,bool> approved)
    {
        ConfigurePath(app);
        app.Use(async (context,next)=>
        {
            var r=context.Request;
            if (r.Path!="/c6/v1/device") { await next(context); return; }
            var response=context.Response;
            response.Headers.CacheControl="no-store";
            if (!r.IsHttps || !HttpMethods.IsPost(r.Method) || r.QueryString.HasValue ||
                r.Headers.ContainsKey("Authorization") || r.ContentType!="application/octet-stream" ||
                r.ContentLength is not (>=33 and <=8192))
            { response.StatusCode=400; return; }
            var body=new byte[r.ContentLength.Value];
            byte[]? answer=null;
            try
            {
                await r.Body.ReadExactlyAsync(body,context.RequestAborted);
                var command=Wire.Decode<DeviceRequest>(body[32..]);
                answer=Dispatch(centre,recipient,approved,command,body.AsSpan(0,32));
                response.ContentType="application/octet-stream";
                response.ContentLength=answer.Length;
                await response.Body.WriteAsync(answer,context.RequestAborted);
            }
            catch (UnauthorizedAccessException) { response.StatusCode=403; }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException)
            { response.StatusCode=422; }
            catch (IOException) when (!response.HasStarted) { response.StatusCode=503; }
            finally
            {
                CryptographicOperations.ZeroMemory(body);
                if (answer!=null) CryptographicOperations.ZeroMemory(answer);
            }
        });
    }

    static byte[] Dispatch(ProfileCentre centre,Guid recipient,Func<Enrollment,bool> approved,
        DeviceRequest request,ReadOnlySpan<byte> proof)
    {
        var id=request.Registration;
        if (request.Schema!=1 || id==Guid.Empty) throw new InvalidDataException();
        if (request.Action==DeviceAction.Join)
        {
            if (request.Enrollment is not { } device || device.Registration!=id ||
                device.Recipient!=recipient || !centre.Register(device,proof,approved(device),true))
                throw new UnauthorizedAccessException();
            return [1];
        }
        if (request.Action==DeviceAction.Withdraw) return [centre.WithdrawDevice(id,proof)?(byte)1:(byte)0];
        var link=centre.Authenticate(id,proof);
        if (request.Action==DeviceAction.Offer && request.Protocol is { } method)
            return JsonSerializer.SerializeToUtf8Bytes(centre.Offer(id,proof,method),Wire.Options);
        if (request.Action==DeviceAction.Fetch && request.Order!=null) return link.Fetch(request.Order);
        bool ok=request.Action switch
        {
            DeviceAction.Staged when request.Order!=null => link.Staged(request.Order),
            DeviceAction.Bound when request.Order!=null => link.Bound(request.Order),
            DeviceAction.Erased when request.Slot!=null => link.Erased(request.Slot,request.Through),
            DeviceAction.Rotate when request.Delivery!=null => centre.Rotate(id,proof,request.Delivery),
            _=>throw new InvalidDataException()
        };
        return [ok?(byte)1:(byte)0];
    }
}
