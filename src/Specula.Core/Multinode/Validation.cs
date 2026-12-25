namespace Specula.Multinode;

// A reviewer selects one representative incident for each independently adjudicated event.
// This file is input to scoring only. The detector never sees case labels.
public sealed record IndependentCase(string EventId, Guid NodeId, Guid FirstFailureId);
public sealed record Study(string HypothesisId, string Algorithm, string ApprovedBy, DateTimeOffset ApprovedAt,
    DateTimeOffset HoldoutFrom, DataClass DataClass, IndependentCase[] Cases);

public sealed record CaseResult(string EventId, Guid NodeId, Guid FirstFailureId, string Cohort, string Outcome,
    Guid? MeasurementId, Guid? ForecastId, DateTimeOffset? IssuedAt, double? LeadSeconds);
public sealed record ValidationReport(string HypothesisId, string Algorithm, CaseResult[] Cases,
    int HistoricalHits, int HistoricalMisses, int HoldoutHits, int HoldoutMisses, int Censored);

public static class Validation
{
    private static readonly TimeSpan Horizon = TimeSpan.FromMinutes(30);

    public static ValidationReport Evaluate(Timeline timeline, Study study)
    {
        Contract.Require(timeline.Perspective == Perspective.Source,
            "Оценка относится к предупреждениям на исходном узле. Укажите source.");
        Contract.Require(Contract.Label(study.HypothesisId) && Contract.Label(study.ApprovedBy)
            && study.Algorithm == DiagnosticTracker.AlgorithmVersion && study.DataClass == timeline.DataClass
            && study.ApprovedAt.Offset == TimeSpan.Zero && study.HoldoutFrom.Offset == TimeSpan.Zero
            && study.ApprovedAt <= study.HoldoutFrom && study.ApprovedAt < timeline.AsOf,
            "Проверьте утверждение гипотезы, версию и границу новой выборки.");
        Contract.Require(study.Cases.Length > 0 && study.Cases.All(c => c != null && Contract.Label(c.EventId))
            && study.Cases.DistinctBy(c => c.EventId).Count() == study.Cases.Length
            && study.Cases.DistinctBy(c => (c.NodeId, c.FirstFailureId)).Count() == study.Cases.Length,
            "Повтор или отсутствие независимого события.");
        var incidents = timeline.Series.SelectMany(s => s.Incidents.Select(i => (Series: s, Incident: i)))
            .ToDictionary(x => (x.Series.Key.Capture.NodeId, x.Incident.Id));
        List<CaseResult> results = [];
        List<(string Underlay, DateTimeOffset From, DateTimeOffset Until)> windows = [];
        foreach (var sample in study.Cases)
        {
            if (!incidents.TryGetValue((sample.NodeId, sample.FirstFailureId), out var item))
                throw new InvalidDataException($"Нет первого отказа в выбранном срезе: {sample.EventId}.");
            var (series, incident) = item;
            var failure = incident.FirstFailure;
            var start = failure - Horizon;
            var end = incident.Recovered ?? timeline.AsOf;
            var capture = series.Key.Capture;
            Contract.Require(!windows.Any(w => w.Underlay == capture.UnderlayId && w.From < end && start < w.Until),
                "Пересекающиеся события общей сети не считаются независимыми.");
            windows.Add((capture.UnderlayId, start, end));

            bool holdout = failure >= study.HoldoutFrom;
            string cohort = holdout ? "holdout" : "historical";
            var last = incident.LastSuccess;
            if (last is null || capture.ClockErrorMs is null || (holdout && start < study.HoldoutFrom)
                || series.Gaps.Any(g => g.Until >= start && g.From <= failure)
                || !series.Points.Any(p => p.Observed && p.Entry.Row.AvailableAt <= start))
            {
                results.Add(new(sample.EventId, sample.NodeId, incident.Id, cohort, "censored", null, null, null, null));
                continue;
            }

            var candidates = series.SimulatedSignals.Where(s => s.AvailableAt >= start && s.AvailableAt < failure);
            Signal? signal = null;
            Observation? saved = null;
            foreach (var candidate in candidates)
            {
                if (holdout)
                {
                    saved = StoredForecast(timeline, series, candidate, failure);
                    if (saved is null) continue;
                }
                signal = candidate;
                break;
            }
            DateTimeOffset? issued = saved?.AvailableAt ?? signal?.AvailableAt;
            results.Add(new(sample.EventId, sample.NodeId, incident.Id, cohort, issued is null ? "miss" : "hit",
                signal?.MeasurementId, saved?.Id, issued, (failure - issued)?.TotalSeconds));
        }
        int Count(string cohort, string outcome) => results.Count(x => x.Cohort == cohort && x.Outcome == outcome);
        return new(study.HypothesisId, study.Algorithm, results.ToArray(), Count("historical", "hit"),
            Count("historical", "miss"), Count("holdout", "hit"), Count("holdout", "miss"),
            results.Count(x => x.Outcome == "censored"));
    }

    private static Observation? StoredForecast(Timeline timeline, Series series, Signal signal, DateTimeOffset failure)
    {
        var measurement = series.Points.Single(p => p.Entry.Row.Id == signal.MeasurementId).Entry.Row;
        return timeline.Annotations.Where(e => e.Receipt.Capture == series.Key.Capture).Select(e => e.Row)
            .FirstOrDefault(f => f.Kind == ObservationKind.Forecast && f.Version == signal.Algorithm
                && f.Code == "experimental_first_failure_warning" && f.State == ProbeState.Healthy
                && f.Profile == measurement.Profile && f.Source == measurement.Source && f.Round == measurement.Round
                && f.AppVersion == measurement.AppVersion && f.ExperimentId == measurement.ExperimentId
                && f.Evidence?.GetValueOrDefault("measurement_id") == measurement.Id.ToString()
                && f.Metrics?.GetValueOrDefault("horizon_minutes") == 30
                && f.At >= signal.AvailableAt && f.AvailableAt < failure);
    }
}
