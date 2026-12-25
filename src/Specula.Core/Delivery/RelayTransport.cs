using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Specula.Delivery;

// The caller supplies one fixed coordination origin per route. Never accept a
// destination from an observer. The second TLS layer still terminates at the centre.
internal sealed class RelayTransport(Uri origin,string? localTestPins=null,RelayTls? tls=null)
{
    internal static readonly Uri Primary=new("https://primary.invalid/");
    internal static readonly Uri Standby=new("https://standby.invalid/");

    internal ValueTask<Stream> Connect(CancellationToken ct) => Connect(ct,null);
    internal bool Pinned=>tls!=null || origin.IsLoopback && localTestPins!=null;

    // Supplied only by the trusted bootstrap inventory. Neither the signed
    // snapshot nor Config contains a redirect or an alternate destination.
    bool recovery;
    internal static RelayTransport Recovery(Relay route,Uri service,RelayTls pins)
    {
        var known=route switch
        {
            Relay.Primary=>Primary,Relay.Standby=>Standby,_=>throw new InvalidDataException()
        };
        if (service.Scheme!="https" || service.AbsolutePath!="/" || service.Query!="" || service.Fragment!="" ||
            service.UserInfo!="" || service.Port<=0 || service.Port==known.Port ||
            !service.IsLoopback && service.IdnHost!=known.IdnHost || !pins.BootstrapFor(service))
            throw new InvalidDataException();
        return new(service,tls:pins) { recovery=true };
    }

    async ValueTask<Stream> Connect(CancellationToken ct,Action? reached)
    {
        var stream=await Open(ct);
        try
        {
            reached?.Invoke();
            await stream.WriteAsync(new byte[]{0},ct);
            var ready=new byte[1];
            await stream.ReadExactlyAsync(ready,ct);
            if (ready[0]!=1) throw new IOException("Нет соединения с центром.");
            return stream;
        }
        catch { await stream.DisposeAsync(); throw; }
    }

    internal async Task<RouteSample> Check(Uri centre,string pins,TimeProvider clock,CancellationToken ct)
    {
        var start=clock.GetTimestamp();
        bool reached=false;
        using var http=new HttpClient(OpaqueBridge.Through(centre,pins,
            token=>Connect(token,()=>reached=true))) { Timeout=TimeSpan.FromSeconds(15) };
        using var request=new HttpRequestMessage(HttpMethod.Head,new Uri(centre,"c6/v1/path"));
        try
        {
            using var reply=await http.SendAsync(request,ct);
            var ready=reply.StatusCode==System.Net.HttpStatusCode.NoContent;
            return new(clock.GetUtcNow(),reached,ready,clock.GetElapsedTime(start),ready?null:"centre_rejected");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is HttpRequestException or IOException or OperationCanceledException)
        {
            return new(clock.GetUtcNow(),reached,false,clock.GetElapsedTime(start),
                ex is OperationCanceledException?"timeout":reached?"centre_unavailable":"relay_unavailable");
        }
    }

    internal async Task<SslStream> Open(CancellationToken ct,X509Certificate2? credential=null,Action? connected=null)
    {
        if (!recovery && origin!=Primary && origin!=Standby &&
            !(origin.IsLoopback && origin.Scheme=="https" && (localTestPins!=null || tls!=null)) &&
            !(tls!=null && credential!=null && origin.Scheme=="https" &&
                (origin.IdnHost==Primary.IdnHost || origin.IdnHost==Standby.IdnHost)))
            throw new InvalidDataException();
        if (credential!=null && tls==null) throw new InvalidDataException();
        using var handler=tls!=null ? null : origin.IsLoopback ? LanTls.Handler(origin,localTestPins) : new SocketsHttpHandler();
        var options=tls?.Options(origin,credential)??handler!.SslOptions;
        if (origin.IsLoopback && options.RemoteCertificateValidationCallback==null)
            throw new InvalidDataException();
        options.TargetHost=origin.IdnHost;
        var socket=new Socket(SocketType.Stream,ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(origin.IdnHost,origin.Port,ct);
            connected?.Invoke();
            var stream=new SslStream(new NetworkStream(socket,true));
            try
            {
                await stream.AuthenticateAsClientAsync(options,ct);
                if (credential!=null && !stream.IsMutuallyAuthenticated)
                    throw new System.Security.Authentication.AuthenticationException();
                tls?.Authenticated(stream.RemoteCertificate??throw new InvalidDataException());
                return stream;
            }
            catch { await stream.DisposeAsync(); throw; }
        }
        catch { socket.Dispose(); throw; }
    }
}
