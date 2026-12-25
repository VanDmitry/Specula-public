namespace Specula.Delivery;

// C6 ec3325b, shared by the independent relay check and failover policy.
internal sealed record RouteSample(DateTimeOffset At, bool Reachable, bool CentreReady, TimeSpan Elapsed,
    string? Error = null);
