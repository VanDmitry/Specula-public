namespace Specula.Multinode;

public enum Perspective { Source, Receiver }

public sealed record SeriesKey(Capture Capture, ProfileKey Profile, string Channel, string SourceVersion,
    string AppVersion, Guid? ExperimentId)
{
    internal static SeriesKey Of(Entry entry) => new(entry.Receipt.Capture, entry.Row.Profile,
        entry.Row.Source, entry.Row.Version, entry.Row.AppVersion, entry.Row.ExperimentId);

    public int IntervalSeconds => Specula.Channel.IsFreshVpn(Channel)
        ? Capture.FreshIntervalSeconds : Capture.ControlIntervalSeconds;
}

public sealed record Point(Entry Entry, double? StartDeltaSeconds, string? Exclusion)
{
    public bool Observed => Exclusion is null;
}

public sealed record Gap(DateTimeOffset From, DateTimeOffset Until, string Reason, Guid? EvidenceId);
public sealed record Signal(Guid MeasurementId, DateTimeOffset AvailableAt, string Algorithm,
    double MedianMs, double MadMs, double ThresholdMs, int PriorSamples);
public sealed record Series(SeriesKey Key, Point[] Points, Gap[] Gaps, SeriesStatistics? Statistics,
    Incident[] Incidents, Signal[] SimulatedSignals)
{
    public DateTimeOffset LastResultAt => Points[^1].Entry.Row.AvailableAt;
    public bool Stale => Gaps.Any(g => g.Reason == "right_censored");
}

public sealed record Timeline(DateTimeOffset AsOf, Perspective Perspective, DataClass DataClass,
    Series[] Series, Entry[] Annotations, Receipt[] Deliveries)
{
    public string Algorithm => DiagnosticTracker.AlgorithmVersion;
    public DateTimeOffset ComputedAt { get; } = DateTimeOffset.UtcNow;
}

public static class Replay
{
    // asOf is exclusive. Source replay is a retrospective reconstruction, never a receiver alert.
    public static Timeline At(Snapshot snapshot, DataClass dataClass, DateTimeOffset asOf,
        Perspective perspective = Perspective.Source)
    {
        Contract.Require(asOf.Offset == TimeSpan.Zero && Enum.IsDefined(perspective) && Enum.IsDefined(dataClass),
            "Недопустимый срез.");
        var known = snapshot.Entries.Where(e => e.Receipt.Capture.DataClass == dataClass
            && e.Row.AvailableAt < asOf && (perspective == Perspective.Source || e.Receipt.ImportedAt < asOf))
            .OrderBy(e => e.Row.AvailableAt).ThenBy(e => e.Row.At).ThenBy(e => e.Row.Id)
            .ThenBy(e => e.Receipt.Capture.NodeId).ToArray();
        var annotations = known.Where(e => e.Row.Kind != ObservationKind.Measurement).ToArray();
        var interruptions = annotations.Where(e => e.Row is { Kind: ObservationKind.Event, Source: "scheduler",
            Code: "observation_gap" }).ToLookup(e => (e.Receipt.Capture, e.Row.Profile));
        var series = known.Where(e => e.Row.Kind == ObservationKind.Measurement).GroupBy(SeriesKey.Of)
            .Select(g => Build(g.Key, g, interruptions[(g.Key.Capture, g.Key.Profile)], asOf, perspective)).ToArray();
        return new(asOf, perspective, dataClass, series, annotations,
            snapshot.Receipts.Where(r => r.Capture.DataClass == dataClass && r.ImportedAt < asOf)
                .OrderBy(r => r.ImportedAt).ToArray());
    }

    private static Series Build(SeriesKey key, IEnumerable<Entry> completed, IEnumerable<Entry> interruptions,
        DateTimeOffset asOf, Perspective perspective)
    {
        var tracker = new DiagnosticTracker { ExplicitSchedule = true };
        List<Point> points = [];
        List<Gap> gaps = [];
        List<Signal> signals = [];
        List<Observation> rows = [];
        var markers = new Queue<Entry>(interruptions.OrderBy(e => e.Row.At));
        Observation? previous = null;
        DateTimeOffset? previousAttemptEnd = null;
        var maxSilence = TimeSpan.FromSeconds(key.IntervalSeconds * 1.5);
        foreach (var entry in completed)
        {
            var row = entry.Row;
            bool interrupted = false;
            while (markers.TryPeek(out var marker) && marker.Row.At <= row.At)
            {
                markers.Dequeue();
                if (previous is null || marker.Row.At < previous.AvailableAt) continue;
                gaps.Add(new(previous.AvailableAt, marker.Row.At, "observation_gap", marker.Row.Id));
                interrupted = true;
            }
            if (previous is not null && !interrupted && row.At - previous.AvailableAt > maxSilence)
            {
                gaps.Add(new(previous.AvailableAt, row.At, "cadence_gap", row.Id));
                interrupted = true;
            }
            if (row is { State: ProbeState.Skipped, Code: "fresh_not_due" })
            {
                if (previousAttemptEnd is {} end && row.At-end >= TimeSpan.FromSeconds(key.IntervalSeconds))
                    interrupted = true;
            }
            else previousAttemptEnd = row.AvailableAt;
            // Reset the consecutive failure counter only. Never append a fabricated journal record.
            if (interrupted) tracker.BreakStreak(row);
            string? exclusion = row switch
            {
                { State: ProbeState.Skipped or ProbeState.Unavailable } => row.Code,
                { CompletedAt: null } => "unknown_completion",
                _ when previous is not null && row.At < previous.AvailableAt => "overlapping_probe",
                _ => null
            };
            points.Add(new(entry, previous is null ? null : (row.At - previous.At).TotalSeconds, exclusion));
            if (exclusion is not null)
            {
                gaps.Add(new(row.At, row.AvailableAt, exclusion, row.Id));
                rows.Add(row with { State = ProbeState.Skipped });
                // Only an actual planned skip can preserve the failure streak.
                if (row is not { State: ProbeState.Skipped, Code: "fresh_not_due" })
                    tracker.BreakStreak(row);
            }
            else
            {
                rows.Add(row);
                foreach (var warning in tracker.Accept(row).Where(f => f.Kind == ObservationKind.Forecast))
                {
                    var metrics = warning.Metrics!;
                    signals.Add(new(row.Id, row.AvailableAt, warning.Version, metrics["baseline_median_ms"],
                        metrics["baseline_mad_ms"], metrics["threshold_ms"], (int)metrics["prior_samples"]));
                }
            }
            previous = row;
        }
        if (previous is not null && asOf - previous.AvailableAt > maxSilence)
            gaps.Add(new(previous.AvailableAt, asOf, "right_censored", null));
        return new(key, points.ToArray(), gaps.ToArray(), Research.Summarize(rows).SingleOrDefault(),
            tracker.Incidents.ToArray(), perspective == Perspective.Source ? signals.ToArray() : []);
    }
}
