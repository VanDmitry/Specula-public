namespace Specula.Delivery;

// The relay has no HTTP parser, station token or centre credential. Both streams are
// already authenticated by the transport owner. Never accept a destination from a peer.
internal static class OpaqueBridge
{
    internal static async Task Join(Stream left, Stream right, CancellationToken token)
    {
        // Own both ends. Propagate EOF to the next bridge before its owner waits for us.
        await using var closeLeft = left;
        await using var closeRight = right;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var forward = left.CopyToAsync(right,32768,stop.Token);
        var reverse = right.CopyToAsync(left,32768,stop.Token);
        var ended = await Task.WhenAny(forward,reverse);
        await stop.CancelAsync();
        try { await Task.WhenAll(forward,reverse); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && ended.IsCompletedSuccessfully) { }
        token.ThrowIfCancellationRequested();
    }

    sealed class Tunnel(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanWrite => inner.CanWrite;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get=>throw new NotSupportedException(); set=>throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
        public override long Seek(long offset,SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override int Read(byte[] buffer,int offset,int count) => inner.Read(buffer,offset,count);
        public override void Write(byte[] buffer,int offset,int count) => inner.Write(buffer,offset,count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken ct=default) =>
            inner.ReadAsync(buffer,ct);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,CancellationToken ct=default) =>
            inner.WriteAsync(buffer,ct);
        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    // The logical HTTPS origin always remains the centre. The relay provides only an
    // opaque byte stream. SocketsHttpHandler completes the inner TLS handshake itself.
    internal static SocketsHttpHandler Through(Uri centre, string pins,
        Func<CancellationToken,ValueTask<Stream>> connect)
    {
        if (!Participation.IsLocalService(centre) || centre.Scheme != "https" ||
            centre.AbsolutePath != "/" || centre.Query != "" || centre.Fragment != "" || centre.UserInfo != "")
            throw new InvalidDataException();
        var handler = LanTls.Handler(centre,pins);
        if (handler.SslOptions.RemoteCertificateValidationCallback == null)
        {
            handler.Dispose();
            throw new InvalidDataException("Для сквозного TLS требуется привязка центра.");
        }
        // Never expose the outer SslStream as an already authenticated HTTP origin.
        handler.ConnectCallback = async (context,ct) =>
            context.DnsEndPoint.Host == centre.Host && context.DnsEndPoint.Port == centre.Port
                ? new Tunnel(await connect(ct)) : throw new InvalidDataException();
        return handler;
    }
}
