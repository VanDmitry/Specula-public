namespace Specula;

public sealed record Incident(Guid Id, ProfileKey Profile, string Channel, DateTimeOffset? LastSuccess,
    DateTimeOffset? FirstDeviation, DateTimeOffset FirstFailure, DateTimeOffset? SustainedFailure,
    DateTimeOffset? Recovered);

public sealed class DiagnosticTracker
{
    public const string AlgorithmVersion = "1.1-h07-attempts";
    private readonly Dictionary<(ProfileKey, string), SignalState> _signals = new();
    private readonly List<Incident> _incidents = [];
    public IReadOnlyList<Incident> Incidents => _incidents;

    // Retrospective only. The streaming bench uses the actual schedule.
    readonly HashSet<Guid> seen = new();
    readonly Dictionary<string, (ProfileKey, Guid?, string?, string?, string?, string?)> contexts = new();
    readonly Dictionary<string, (DateTimeOffset At, TimeSpan? Interval)> cadence = new();

    internal bool ExplicitSchedule { get; init; }

    internal void BreakStreak(Observation row)
    {
        if (_signals.TryGetValue((row.Profile, row.Source), out var signal))
            signal.Consecutive = 0;
    }

    public IReadOnlyList<Observation> Accept(Observation row)
    {
        List<Observation> findings = [];
        if (row.Kind == ObservationKind.Event && row.Code is "stop" or "sleep" or "observation_gap" or "storage_low_stop")
        {
            foreach (var signalState in _signals.Values) signalState.Consecutive = 0;
            cadence.Clear();
            return findings;
        }
        if (row.Kind != ObservationKind.Measurement || !Channel.IsFreshVpn(row.Source) || !seen.Add(row.Id))
            return findings;
        string? Field(string key) => row.Evidence?.GetValueOrDefault(key);
        var context = (row.Profile,row.ExperimentId,Field("nodeId"),Field("collectionSessionId"),
            Field("configVersion"),Field("role"));
        var key = (row.Profile, row.Source);
        if (!contexts.TryGetValue(row.Source, out var previous) || previous != context)
        {
            contexts[row.Source] = context;
            cadence.Remove(row.Source);
            // Keep only the latency baseline for the same profile and period.
            // A profile switch must never transfer or reopen an incident.
            var scope = (context.Item2, context.Item3, context.Item4, context.Item5, context.Item6);
            if (!_signals.TryGetValue(key, out var saved) || !Equals(saved.Scope, scope))
                _signals[key] = new() { Scope = scope };
            else
            {
                saved.OpenIncident = null;
                saved.LastSuccess = saved.Deviation = null;
                saved.Consecutive = 0;
            }
        }
        var signal = _signals[key];
        // Without schedule metadata a long silence is only a conservative
        // interruption, never evidence of another attempt or a recovery.
        bool planned = row is { State: ProbeState.Skipped, Code: "fresh_not_due" };
        if (cadence.TryGetValue(row.Source, out var last))
        {
            var elapsed = row.At - last.At;
            if (elapsed <= TimeSpan.Zero) return findings;
            if (!ExplicitSchedule && last.Interval is {} interval && elapsed > 1.5 * interval)
                signal.Consecutive = 0;
            if (!planned) cadence[row.Source] = (row.At,elapsed);
        }
        else if (!planned) cadence[row.Source] = (row.At,null);
        if (planned) return findings;
        if (row.State == ProbeState.Healthy && row.Code is not ("https_verified" or "sample" or "synthetic_sample"))
        {
            signal.Consecutive = 0;
            return findings;
        }
        if (row.State is ProbeState.Unavailable or ProbeState.Skipped)
        {
            signal.Consecutive = 0;
            return findings;
        }

        if (row.State == ProbeState.Healthy)
        {
            if (signal.OpenIncident is int index)
            {
                var incident = _incidents[index];
                _incidents[index] = incident with { Recovered = row.At };
                findings.Add(Finding(row, "recovered", ProbeState.Healthy, incident.Id));
                signal.OpenIncident = null;
                signal.Deviation = null;
            }
            if (row.Metrics?.GetValueOrDefault("https_ms") is double latency && latency > 0)
                ObserveLatency(row, latency, signal, findings);
            signal.LastSuccess = row.At;
            signal.Consecutive = 0;
            return findings;
        }

        signal.Consecutive++;
        if (signal.OpenIncident is null)
        {
            var incident = new Incident(row.Id, row.Profile, row.Source, signal.LastSuccess, signal.Deviation,
                row.At, null, null);
            signal.OpenIncident = _incidents.Count;
            _incidents.Add(incident);
            findings.Add(Finding(row, "partial_failure", ProbeState.Failed, incident.Id));
        }
        else if (signal.Consecutive >= 3)
        {
            int current = signal.OpenIncident.Value;
            var incident = _incidents[current];
            if (incident.SustainedFailure is null)
            {
                _incidents[current] = incident with { SustainedFailure = row.At };
                findings.Add(Finding(row, "sustained_failure", ProbeState.Failed, incident.Id));
            }
        }
        return findings;
    }

    private static void ObserveLatency(Observation row, double latency, SignalState signal, List<Observation> findings)
    {
        if (signal.Latencies.Count >= 12)
        {
            double median = Percentile(signal.Latencies, 0.5);
            double mad = Percentile(signal.Latencies.Select(x => Math.Abs(x - median)), 0.5);
            double threshold = median + Math.Max(25, 6 * 1.4826 * mad);
            if (latency > threshold)
            {
                var metrics = new Dictionary<string, double>
                {
                    ["https_ms"] = latency, ["baseline_median_ms"] = median, ["baseline_mad_ms"] = mad,
                    ["threshold_ms"] = threshold, ["prior_samples"] = signal.Latencies.Count
                };
                signal.Deviation ??= row.At;
                if (row.At >= signal.LastWarning + TimeSpan.FromMinutes(30))
                {
                    signal.LastWarning = row.At;
                    findings.Add(Observation.Create(row.Round, row.At, ObservationKind.Diagnostic, row.Source,
                        AlgorithmVersion, row.Profile, ProbeState.Healthy, "latency_outlier", metrics: metrics,
                        evidence: new() { ["measurement_id"] = row.Id.ToString() }, experimentId: row.ExperimentId));
                    findings.Add(Observation.Create(row.Round, row.At, ObservationKind.Forecast, row.Source,
                        AlgorithmVersion, row.Profile, ProbeState.Healthy, "experimental_first_failure_warning",
                        metrics: new(metrics) { ["horizon_minutes"] = 30 },
                        evidence: new() { ["measurement_id"] = row.Id.ToString() }, experimentId: row.ExperimentId));
                }
                return;
            }
            signal.Deviation = null;
        }
        signal.Latencies.Enqueue(latency);
        if (signal.Latencies.Count > 72) signal.Latencies.Dequeue();
    }

    public static double Percentile(IEnumerable<double> values, double fraction)
    {
        double[] ordered = values.Order().ToArray();
        if (ordered.Length == 0) return double.NaN;
        double position = Math.Clamp(fraction, 0, 1) * (ordered.Length - 1);
        int lower = (int)position;
        return ordered[lower] + (ordered[(int)Math.Ceiling(position)] - ordered[lower]) * (position - lower);
    }

    private static Observation Finding(Observation source, string code, ProbeState status, Guid incidentId) =>
        Observation.Create(source.Round, source.At, ObservationKind.Diagnostic, source.Source, AlgorithmVersion,
            source.Profile, status, code, evidence: new() { ["incident_id"] = incidentId.ToString(),
                ["measurement_id"] = source.Id.ToString() }, experimentId: source.ExperimentId);

    public static Observation? Localize(IEnumerable<Observation> measurements)
    {
        var rows = measurements.ToArray();
        if (rows.Length == 0) return null;
        ProbeState? State(string channel) => rows.FirstOrDefault(row => row.Source == channel)?.State;
        bool newFailure = rows.Any(row => Channel.IsFreshVpn(row.Source) && row.State == ProbeState.Failed);
        bool controlsHealthy = State(Channel.Internet) == ProbeState.Healthy && rows.Any(row =>
            row is { Source: Channel.Server, State: ProbeState.Healthy }
            && row.Evidence?.GetValueOrDefault("path") == "physical");
        string? code = (newFailure, controlsHealthy, State(Channel.Working), State(Channel.Internet)) switch
        {
            (true, true, ProbeState.Healthy, _) => "new_flow_divergence",
            (true, _, ProbeState.Healthy, _) => "new_flow_without_independent_controls",
            (_, _, ProbeState.Failed, ProbeState.Failed) => "multiple_paths_failed",
            (true, _, _, _) => "vpn_failure_unlocalized",
            _ => null
        };
        if (code is null) return null;
        var first = rows[0];
        return Observation.Create(first.Round, rows.Max(r => r.At), ObservationKind.Diagnostic, "correlation",
            AlgorithmVersion, first.Profile, ProbeState.Failed, code,
            evidence: rows.ToDictionary(r => r.Source, r => r.Id.ToString()), experimentId: first.ExperimentId);
    }

    private sealed class SignalState
    {
        public (Guid?, string?, string?, string?, string?) Scope;
        public readonly Queue<double> Latencies = new();
        public DateTimeOffset? LastSuccess;
        public DateTimeOffset? Deviation;
        public DateTimeOffset LastWarning = DateTimeOffset.MinValue;
        public int Consecutive;
        public int? OpenIncident;
    }
}

public sealed record ForecastScore(int Incidents, int Warned, int Missed, int FalseWarnings, int UnevaluableWarnings,
    int ObservedDays, double? FalseWarningsPerObservedDay, double? MedianLeadMinutes);

public sealed record SeriesStatistics(string Channel, ProfileKey Profile, int Success, int Failed, int Missing,
    double? MedianMs, double? P95Ms, double? MadMs)
{
    public double? SuccessRate => Success + Failed > 0 ? (double)Success / (Success + Failed) : null;
}

public sealed record PairedCorrelation(ProfileKey Profile, string Left, string Right, int Pairs, double Pearson);

public sealed record ChangeCandidate(ProfileKey Profile, string Channel, DateTimeOffset At, double EarlierMedianMs,
    double LaterMedianMs, int SamplesPerSide);

public static class Research
{
    public static DiagnosticTracker Replay(IEnumerable<Observation> rows)
    {
        var tracker = new DiagnosticTracker();
        foreach (var row in rows.Where(row => row.Kind is ObservationKind.Measurement or ObservationKind.Event).OrderBy(row => row.At))
            tracker.Accept(row);
        return tracker;
    }

    public static IEnumerable<SeriesStatistics> Summarize(IEnumerable<Observation> rows) =>
        rows.Where(row => row.Kind == ObservationKind.Measurement)
            .GroupBy(row => (row.Source, row.Profile)).Select(group =>
            {
                var values = group.Where(row => row.State == ProbeState.Healthy)
                    .Select(row => row.Metrics?.GetValueOrDefault("https_ms"))
                    .OfType<double>().Where(ms => ms > 0).ToArray();
                double? median = values.Length > 0 ? DiagnosticTracker.Percentile(values, .5) : null;
                return new SeriesStatistics(group.Key.Source, group.Key.Profile,
                    group.Count(row => row.State == ProbeState.Healthy),
                    group.Count(row => row.State == ProbeState.Failed),
                    group.Count(row => row.State is ProbeState.Unavailable or ProbeState.Skipped),
                    median,
                    values.Length > 0 ? DiagnosticTracker.Percentile(values, .95) : null,
                    median.HasValue ? DiagnosticTracker.Percentile(values.Select(ms => Math.Abs(ms - median.Value)), .5) : null);
            });

    public static IEnumerable<PairedCorrelation> Correlate(IEnumerable<Observation> rows)
    {
        var usable = rows.Where(row => HttpsLatency(row) is not null).GroupBy(row => row.Profile);
        foreach (var group in usable)
        {
            string[] channels = group.Select(row => row.Source).Distinct(StringComparer.Ordinal).Order().ToArray();
            var rounds = group.Where(row => row.Round != Guid.Empty).GroupBy(row => row.Round)
                .Select(round => round.ToLookup(row => row.Source)).ToArray();
            for (int i = 0; i < channels.Length; i++)
                for (int j = i + 1; j < channels.Length; j++)
                {
                    string left = channels[i];
                    string right = channels[j];
                    var pairs = rounds.Where(round => round[left].Count() == 1 && round[right].Count() == 1)
                        .Select(round => (X: HttpsLatency(round[left].Single())!.Value,
                            Y: HttpsLatency(round[right].Single())!.Value)).ToArray();
                    if (pairs.Length < 12) continue;
                    double meanX = pairs.Average(pair => pair.X);
                    double meanY = pairs.Average(pair => pair.Y);
                    double devX = pairs.Sum(pair => Math.Pow(pair.X - meanX, 2));
                    double devY = pairs.Sum(pair => Math.Pow(pair.Y - meanY, 2));
                    double denominator = Math.Sqrt(devX * devY);
                    if (denominator > 0)
                        yield return new(group.Key, left, right, pairs.Length, Math.Clamp(
                            pairs.Sum(pair => (pair.X - meanX) * (pair.Y - meanY)) / denominator, -1, 1));
                }
        }
    }

    public static IEnumerable<ChangeCandidate> FindChangeCandidates(IEnumerable<Observation> source)
    {
        const int half = 12;
        var channels = source.Where(row => row.Kind == ObservationKind.Measurement && Channel.IsFreshVpn(row.Source))
            .GroupBy(row => (row.Profile, row.Source));
        foreach (var channel in channels)
        {
            var samples = channel.OrderBy(row => row.At).ToArray();
            for (int split = half; split + half <= samples.Length; split++)
            {
                var previous = samples[(split - half)..split].Select(HttpsLatency).OfType<double>().ToArray();
                var next = samples[split..(split + half)].Select(HttpsLatency).OfType<double>().ToArray();
                if (previous.Length != half || next.Length != half) continue;
                var duration = samples[split + half - 1].At - samples[split - half].At;
                if (duration > TimeSpan.FromHours(4)) continue;
                double oldMedian = DiagnosticTracker.Percentile(previous, .5);
                double newMedian = DiagnosticTracker.Percentile(next, .5);
                double mad = DiagnosticTracker.Percentile(previous.Select(v => Math.Abs(v - oldMedian)), .5);
                if (Math.Abs(newMedian - oldMedian) <= Math.Max(25, 6 * 1.4826 * mad)) continue;
                yield return new(channel.Key.Profile, channel.Key.Source, samples[split].At, oldMedian, newMedian, half);
                split += half - 1;
            }
        }
    }

    private static double? HttpsLatency(Observation row) => row.Kind == ObservationKind.Measurement
        && row.State == ProbeState.Healthy && row.Metrics?.GetValueOrDefault("https_ms") is double latency
        && double.IsFinite(latency) && latency > 0 ? latency : null;

    public static ForecastScore Score(IEnumerable<Observation> source, DateTimeOffset evaluationFrom,
        DateTimeOffset evaluationUntil, string algorithm = DiagnosticTracker.AlgorithmVersion)
    {
        var rows = source.Where(row => row.At < evaluationUntil && row.AvailableAt < evaluationUntil)
            .OrderBy(row => row.At).ToArray();
        var observed = rows.Where(row => row.Kind == ObservationKind.Measurement && Channel.IsFreshVpn(row.Source)
            && row.State is ProbeState.Healthy or ProbeState.Failed).ToLookup(row => (row.Profile, row.Source));
        var incidents = Replay(rows).Incidents.Where(incident => incident.FirstFailure >= evaluationFrom
            && incident.LastSuccess is not null).ToArray();
        var warnings = rows.Where(row => row.At >= evaluationFrom && row.Kind == ObservationKind.Forecast
            && row.Version == algorithm && row.Code == "experimental_first_failure_warning");
        Dictionary<Guid, double> leads = [];
        int falseWarnings = 0;
        int unevaluable = 0;
        foreach (var warning in warnings)
        {
            if (warning.Metrics?.GetValueOrDefault("horizon_minutes") is not double horizon || horizon is <= 0 or > 1440)
            {
                unevaluable++;
                continue;
            }
            var end = warning.At.AddMinutes(horizon);
            var incident = incidents.FirstOrDefault(i => i.Profile == warning.Profile && i.Channel == warning.Source
                && i.FirstFailure > warning.At && i.FirstFailure <= end);
            if (incident is not null)
            {
                leads.TryAdd(incident.Id, (incident.FirstFailure - warning.At).TotalMinutes);
                continue;
            }
            // A data gap, a censored run, or an already open incident cannot establish a false warning.
            var sameChannel = observed[(warning.Profile, warning.Source)];
            bool covered = end < evaluationUntil && sameChannel.Any(row => row.At >= end
                && row.At <= end.AddMinutes(horizon) && row.State == ProbeState.Healthy)
                && sameChannel.LastOrDefault(row => row.At <= warning.At)?.State == ProbeState.Healthy;
            if (covered) falseWarnings++;
            else unevaluable++;
        }
        int days = observed.SelectMany(group => group).Where(row => row.At >= evaluationFrom)
            .Select(row => DateOnly.FromDateTime(row.At.UtcDateTime)).Distinct().Count();
        return new(incidents.Length, leads.Count, incidents.Length - leads.Count, falseWarnings, unevaluable, days,
            days == 0 ? null : (double)falseWarnings / days,
            leads.Count == 0 ? null : DiagnosticTracker.Percentile(leads.Values, .5));
    }
}
