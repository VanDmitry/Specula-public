namespace Specula.Delivery;

internal static class PairedMeasurement
{
    internal static ProbeResult Create(SshPair pair)
    {
        SshEvidence.Validate(pair);
        return new(State(pair),"ssh_pair_v1") { Pair=pair };
    }

    // A partial pair is still useful. Only the complete pair can be green.
    private static ProbeState State(SshPair pair) => (pair.Vad.Code,pair.Control.Code) switch
    {
        ("ssh_transport_verified","ssh_transport_verified")=>ProbeState.Healthy,
        ("skipped","skipped")=>ProbeState.Skipped,
        ("ssh_transport_failed",_) or (_,"ssh_transport_failed")=>ProbeState.Failed,
        _=>ProbeState.Unavailable
    };

    internal static void Validate(Observation row)
    {
        if (row is not { Source:Channel.Server, Kind:ObservationKind.Measurement, Version:"2",
            Code:"ssh_pair_v1", Pair:{ } pair, Metrics:null, CompletedAt:{ } end } ||
            row.State!=StateChecked(pair) || row.DurationMs is double d && (!double.IsFinite(d) || d<0) ||
            row.State==ProbeState.Skipped && row.DurationMs!=null ||
            row.Evidence?.Keys.Any(k=>k is not ("configVersion" or "nodeId" or "collectionSessionId"))==true)
            throw new InvalidDataException("Invalid pair envelope");
        foreach (var leg in new[]{pair.Vad,pair.Control})
            if (leg.StartUtc<row.At || leg.StartUtc>end)
                throw new InvalidDataException("Attempt outside the recorded slot");
    }

    private static ProbeState StateChecked(SshPair pair)
    {
        SshEvidence.Validate(pair);
        return State(pair);
    }

    internal static bool Comparable(SshPair pair,int vpnEndpoint,long trustedEpoch,TimeSpan maxSkew)
    {
        string comparison=SshComparison.Pair(pair,vpnEndpoint,trustedEpoch,maxSkew.TotalMilliseconds);
        return comparison is "both_verified" or "vad_only_failed" or "control_only_failed" or "both_failed" &&
            pair.Vad.Binding?.Path=="physical" && pair.Vad.Reason!="integrity_error" &&
            pair.Control.Reason!="integrity_error" &&
            (pair.Vad.StartUtc-pair.Control.StartUtc).Duration()<=maxSkew;
    }
}
