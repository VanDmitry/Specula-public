using System.Net.Security;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Specula.Delivery;

namespace Specula.Receiver;

// Each relay independently verifies the collector. No node secrets, storage,
// routing names or application acknowledgement logic at this layer.
internal sealed class RelayHost
{
    readonly Func<X509Certificate2> certificate;
    readonly byte[]? collectorDigest;
    readonly RelayAdmission? admission;
    readonly SslStreamCertificateContext? context;

    internal RelayHost(X509Certificate2 certificate,byte[] collectorDigest)
    {
        this.certificate=()=>certificate;
        this.collectorDigest=collectorDigest;
    }

    internal RelayHost(Func<X509Certificate2> certificate,RelayAdmission admission,SslStreamCertificateContext? context=null)
    {
        this.certificate=certificate;
        this.admission=admission;
        this.context=context;
    }

    sealed class Waiting(Stream socket)
    {
        internal readonly Stream Socket=socket;
        internal readonly TaskCompletionSource Paired=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Ready=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Closed=new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    Waiting? waiting;
    readonly Lock handoff=new();
    TaskCompletionSource available=new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal bool Available => Volatile.Read(ref waiting)!=null;

    // A health check may have just consumed the idle connection. Wait within
    // the existing handshake deadline for the replacement instead of failing
    // the immediately following delivery or attempting it twice.
    async Task<Waiting> Pair(CancellationToken ct)
    {
        while (true)
        {
            Task signal;
            lock(handoff)
            {
                if (Interlocked.Exchange(ref waiting,null) is { } pair)
                {
                    available=new(TaskCreationOptions.RunContinuationsAsynchronously);
                    return pair;
                }
                signal=available.Task;
            }
            await signal.WaitAsync(ct);
        }
    }

    internal async Task Serve(TcpListener listener,CancellationToken stop,bool collectors=false)
    {
        if (collectors && admission==null) throw new InvalidDataException();
        bool loopback=IPAddress.IsLoopback(((IPEndPoint)listener.LocalEndpoint).Address);
        var connections=new List<Task>();
        try
        {
            while (!stop.IsCancellationRequested)
            {
                connections.RemoveAll(x=>x.IsCompletedSuccessfully);
                if (connections.Count>=128) { await await Task.WhenAny(connections); continue; }
                var client=await listener.AcceptTcpClientAsync(stop);
                connections.Add(Handle(client,stop,collectors,loopback));
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { await Task.WhenAll(connections); }
    }

    async Task Handle(TcpClient client,CancellationToken stop,bool collectors,bool loopback)
    {
        using var owned=client;
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var ct=deadline.Token;
        try
        {
            await using var tls=new SslStream(client.GetStream());
            var options=collectors?admission!.Server(certificate(),loopback):
                new SslServerAuthenticationOptions { ServerCertificate=certificate(),AllowTlsResume=admission==null };
            if (context!=null)
            {
                options.ServerCertificate=null;
                options.ServerCertificateContext=context;
            }
            await tls.AuthenticateAsServerAsync(options,ct);
            var role=new byte[1];
            await tls.ReadExactlyAsync(role,ct);
            if (collectors || role[0]==1)
            {
                RelayPermit? permit=null;
                if (collectors)
                {
                    if (role[0] is not (3 or 4) || !tls.IsMutuallyAuthenticated || tls.RemoteCertificate==null ||
                        (permit=admission!.Find(tls.RemoteCertificate))==null) return;
                    if (role[0]==3)
                    {
                        await tls.WriteAsync(new byte[]{admission.Read().Active==permit?(byte)5:(byte)4},ct);
                        return;
                    }
                }
                else
                {
                    if (collectorDigest==null) return;
                    var proof=new byte[32];
                    try
                    {
                        await tls.ReadExactlyAsync(proof,ct);
                        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(proof),collectorDigest)) return;
                    }
                    finally { CryptographicOperations.ZeroMemory(proof); }
                }
                var entry=new Waiting(tls);
                lock(handoff)
                {
                    if (permit!=null)
                    {
                        // Recheck inside the same lock as Pair. An old TLS handshake
                        // may have completed before another connection committed.
                        admission!.Confirm(permit);
                        if (Interlocked.Exchange(ref waiting,entry) is { } old)
                        {
                            old.Paired.TrySetCanceled();
                            old.Closed.TrySetResult();
                        }
                    }
                    else if (Interlocked.CompareExchange(ref waiting,entry,null)!=null) return;
                    available.TrySetResult();
                }
                try
                {
                    if (permit!=null) await tls.WriteAsync(new byte[]{5},ct);
                    deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                    // Keep the idle path open across cadence boundaries. Only this
                    // writer may send control bytes until the bridge takes ownership.
                    while (!entry.Paired.Task.IsCompleted)
                    {
                        try { await entry.Paired.Task.WaitAsync(DeliveryCycle.Cadence/3,stop); }
                        catch (TimeoutException)
                        {
                            deadline.CancelAfter(TimeSpan.FromSeconds(15));
                            await tls.WriteAsync(new byte[]{2},ct);
                            deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                        }
                    }
                    await entry.Paired.Task; // a displaced idle stream must never start forwarding
                    deadline.CancelAfter(TimeSpan.FromSeconds(15));
                    await tls.WriteAsync(new byte[]{1},ct);
                    entry.Ready.TrySetResult();
                }
                finally
                {
                    entry.Ready.TrySetCanceled();
                    bool paired;
                    lock(handoff)
                    {
                        paired=Interlocked.CompareExchange(ref waiting,null,entry)!=entry;
                        if (!paired) available=new(TaskCreationOptions.RunContinuationsAsynchronously);
                    }
                    if (paired) await entry.Closed.Task;
                }
            }
            else if (role[0]==0)
            {
                var pair=await Pair(ct);
                pair.Paired.TrySetResult();
                try
                {
                    await pair.Ready.Task.WaitAsync(ct);
                    await tls.WriteAsync(new byte[]{1},ct);
                    deadline.CancelAfter(DeliveryCycle.Cadence*2);
                    await OpaqueBridge.Join(pair.Socket,tls,ct);
                }
                finally { pair.Closed.TrySetResult(); }
            }
        }
        catch (Exception ex) when (ex is IOException or AuthenticationException or SocketException
            or InvalidDataException or CryptographicException or System.Text.Json.JsonException or UnauthorizedAccessException
            or OperationCanceledException or ObjectDisposedException) { }
    }
}

internal sealed class OutboundCollector
{
    readonly Func<CancellationToken,Action,Task<SslStream>> open;
    long tcpTimeouts,handshakeTimeouts;
    internal long TcpTimeouts=>Interlocked.Read(ref tcpTimeouts);
    internal long HandshakeTimeouts=>Interlocked.Read(ref handshakeTimeouts);
    readonly Func<bool> enabled;
    readonly Func<Stream,CancellationToken,Task> forward;
    readonly TimeSpan backoff;
    // Independent of the delay between attempts and the long-lived idle stream.
    internal TimeSpan AttachTimeout { get; init; }=TimeSpan.FromSeconds(15);

    internal OutboundCollector(RelayUplink uplink,Func<Stream,CancellationToken,Task> forward,TimeSpan backoff)
    {
        open=uplink.Attach;
        enabled=uplink.Enabled;
        this.forward=forward;
        this.backoff=backoff;
    }

    internal OutboundCollector(RelayTransport relay,Func<byte[]> readCredential,
        Func<Stream,CancellationToken,Task> forward,TimeSpan backoff)
    {
        enabled=()=>true;
        this.forward=forward;
        this.backoff=backoff;
        open=async (ct,connected)=>
        {
            var stream=await relay.Open(ct,connected:connected);
            try
            {
                var proof=readCredential();
                try
                {
                    if (proof.Length!=32) throw new InvalidDataException();
                    await stream.WriteAsync(new byte[]{1},ct);
                    await stream.WriteAsync(proof,ct);
                    return stream;
                }
                finally { CryptographicOperations.ZeroMemory(proof); }
            }
            catch { await stream.DisposeAsync(); throw; }
        };
    }

    internal async Task Run(CancellationToken stop)
    {
        if (backoff<=TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(backoff));
        if (AttachTimeout<=TimeSpan.Zero || AttachTimeout>TimeSpan.FromSeconds(15))
            throw new ArgumentOutOfRangeException(nameof(AttachTimeout));
        var active=new List<Task>();
        try
        {
            while (!stop.IsCancellationRequested && enabled())
            {
                active.RemoveAll(t=>t.IsCompletedSuccessfully);
                if (active.Count>=64) { await await Task.WhenAny(active); continue; }
                using var deadline=CancellationTokenSource.CreateLinkedTokenSource(stop);
                deadline.CancelAfter(AttachTimeout);
                bool connected=false;
                SslStream? stream=null;
                try
                {
                    stream=await open(deadline.Token,()=>connected=true);
                    var ready=new byte[1];
                    do
                    {
                        deadline.CancelAfter(DeliveryCycle.Cadence/2);
                        await stream.ReadExactlyAsync(ready,deadline.Token);
                    } while (ready[0]==2);
                    if (ready[0]!=1) throw new IOException();
                    active.Add(Forward(stream,stop));
                    stream=null; // paired. Immediately keep another outbound connection ready
                }
                catch (Exception ex) when (ex is AuthenticationException or SocketException or IOException or OperationCanceledException)
                {
                    if (stream==null && deadline.IsCancellationRequested && !stop.IsCancellationRequested)
                    {
                        if (connected) Interlocked.Increment(ref handshakeTimeouts);
                        else Interlocked.Increment(ref tcpTimeouts);
                    }
                    await Task.Delay(backoff,stop);
                }
                finally { if (stream!=null) await stream.DisposeAsync(); }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { await Task.WhenAll(active); }
    }

    async Task Forward(Stream stream,CancellationToken stop)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(DeliveryCycle.Cadence*2);
        await using var owned=stream;
        try { await forward(stream,deadline.Token); }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
    }
}
