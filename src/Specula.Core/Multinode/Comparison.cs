namespace Specula.Multinode;

public sealed record Match(Guid LeftId, Guid RightId, double StartDeltaMs, double IntervalDistanceMs,
    long ClockBoundMs, bool WithinTolerance, ProbeState LeftState, ProbeState RightState,
    double? LatencyDeltaMs);

public sealed record Comparison(SeriesKey Left, SeriesKey Right, int ToleranceMs,
    bool SharedUnderlay, bool DifferentProvider, bool ClocksKnown,
    Match[] Measurements, Match[] FirstFailures, Guid[] UnmatchedLeft, Guid[] UnmatchedRight);

public static class Compare
{
    // Earliest compatible pair in chronological order, no reuse. A possible match is not a confirmed match.
    public static Comparison Channels(Series left, Series right, int toleranceMs)
    {
        var a = left.Key.Capture;
        var b = right.Key.Capture;
        Contract.Require(left.Key != right.Key && a.DataClass == b.DataClass && toleranceMs is >= 0 and <= 86400000,
            "Нужны разные ряды одного класса и допустимое окно.");
        bool shared = a.UnderlayId == b.UnderlayId;
        long? error = (long?)a.ClockErrorMs + b.ClockErrorMs;
        var x = Observed(left);
        var y = Observed(right);
        var pairs = Pair(x, y, error, toleranceMs);
        var failures = Pair(Failures(left, x), Failures(right, y), error, toleranceMs);
        return new(left.Key, right.Key, toleranceMs, shared, !shared && a.ProviderId != b.ProviderId,
            error.HasValue, pairs, failures,
            x.Select(r => r.Id).Except(pairs.Select(p => p.LeftId)).ToArray(),
            y.Select(r => r.Id).Except(pairs.Select(p => p.RightId)).ToArray());
    }

    private static Observation[] Observed(Series series) =>
        series.Points.Where(p => p.Observed).Select(p => p.Entry.Row).OrderBy(r => r.At).ToArray();

    private static Observation[] Failures(Series series, Observation[] rows)
    {
        var ids = series.Incidents.Select(i => i.Id).ToHashSet();
        return rows.Where(r => ids.Contains(r.Id)).ToArray();
    }

    private static Match[] Pair(Observation[] x, Observation[] y, long? bound, int tolerance)
    {
        if (bound is not long error) return [];
        List<Match> result = [];
        int i = 0, j = 0;
        while (i < x.Length && j < y.Length)
        {
            var a = x[i];
            var b = y[j];
            double gap = Math.Max(0, Math.Max((b.At - a.AvailableAt).TotalMilliseconds,
                (a.At - b.AvailableAt).TotalMilliseconds));
            if (gap > tolerance + error)
            {
                if (a.AvailableAt < b.At) i++; else j++;
                continue;
            }
            double worst = Math.Max((b.At - a.AvailableAt).TotalMilliseconds,
                (a.At - b.AvailableAt).TotalMilliseconds) + error;
            result.Add(new(a.Id, b.Id, (b.At - a.At).TotalMilliseconds, gap, error,
                worst <= tolerance, a.State, b.State, Latency(b) - Latency(a)));
            i++;
            j++;
        }
        return result.ToArray();
    }

    private static double? Latency(Observation row) => row.State == ProbeState.Healthy
        && row.Metrics?.GetValueOrDefault("https_ms") is > 0 ? row.Metrics["https_ms"] : null;
}
