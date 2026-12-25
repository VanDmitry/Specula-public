namespace Specula;

internal static class AwgTiming
{
    internal const string Begin="awg_write_begin_us", Sent="awg_write_end_us", End="awg_control_end_us";
    internal const string Handshake="awg_handshake_us";
    internal static bool Key(string k) => k is Begin or Sent or End or Handshake;
    internal static long Us(DateTimeOffset t) => (t.UtcTicks-DateTimeOffset.UnixEpoch.Ticks)/10;
    internal static bool Bounds(double a,double b,double c) =>
        double.IsInteger(a) && double.IsInteger(b) && double.IsInteger(c) &&
        a>0 && a<=b && b<=c && c<=9007199254740991 && c-a<=120000000;

    internal static bool Valid(Observation row) =>
        row.Metrics is not { } m || !m.Keys.Any(Key) ||
        row is { Source:Channel.Awg, Kind:ObservationKind.Measurement, Version:"2",
            DurationMs: { } duration, CompletedAt: { } completed, Pair:null } &&
        m.GetValueOrDefault("tx_bytes")>0 && m.GetValueOrDefault("attempts")==1 &&
        m.TryGetValue(Begin,out var a) && m.TryGetValue(Sent,out var b) &&
        m.TryGetValue(End,out var c) && Bounds(a,b,c) && a>=Us(row.At) && c<=Us(completed) &&
        c-a<=duration*1000+1000 && c-a<=(completed-row.At).TotalMilliseconds*1000+1 &&
        (!m.TryGetValue(Handshake,out var h) ||
            double.IsInteger(h) && b<=h && h<=c && m.GetValueOrDefault("rx_bytes")>0 &&
            row.Evidence?.GetValueOrDefault("stage") is "awg_handshake_confirmed" or "https_verified");
}
