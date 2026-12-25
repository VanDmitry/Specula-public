namespace Specula;

public enum Health { Starting, Current, Suspect, Stalled, Budget }

public sealed class Freshness(Settings settings, DateTimeOffset started)
{
    private readonly Dictionary<string, DateTimeOffset> _last = [];
    public static TimeSpan Window(Settings profile) => ObservationParameters.For(profile).CoverageWindow;
    private readonly TimeSpan _threshold = Window(settings);
    private DateTimeOffset _grace = started;
    private DateTimeOffset? _suspect;
    private DateOnly? _budget;
    private DateTimeOffset _budgetGrace;

    // The oldest required completion determines how long full coverage remains current.
    private readonly string[] _required = new[] { Channel.Network, settings.Ssh == null ? null : Channel.Server,
        settings.Direct == null ? null : Channel.Internet, settings.Working == null ? null : Channel.Working }
        .OfType<string>().ToArray();
    public DateTimeOffset? Coverage => _required.All(_last.ContainsKey) ? _required.Min(id => _last[id]) : null;
    public DateTimeOffset? ValidUntil => Coverage + _threshold;

    public void Resume(DateTimeOffset now)
    {
        _grace = now;
        _suspect = null;
        _last.Clear();
    }

    public void Record(Observation row, DateTimeOffset now)
    {
        if (row.Schema != 1 || row.Id == Guid.Empty || row.Profile != settings.Profile) return;
        if (row is { Kind: ObservationKind.Event, Source: "journal", Code: "daily_log_budget" })
            _budget = DateOnly.FromDateTime(row.At.UtcDateTime);
        if (row.Kind != ObservationKind.Measurement || !_required.Contains(row.Source)
            || row.Code == "unconfigured" || row.State == ProbeState.Skipped || row.CompletedAt is not { } at ||
            at < _grace || at > now + ObservationParameters.FutureTolerance || at < row.At) return;
        if (at > _last.GetValueOrDefault(row.Source)) _last[row.Source] = at;
    }

    public Health Evaluate(DateTimeOffset now)
    {
        if (_budget is { } day)
        {
            if (DateOnly.FromDateTime(now.UtcDateTime) <= day) return Health.Budget;
            _budget = null;
            Resume(now);
            _budgetGrace = now.AddMinutes(5);
        }
        bool Fresh(string source) => _last.TryGetValue(source, out var at) && now - at <= _threshold;
        if (_required.All(Fresh))
        {
            _suspect = null;
            return Health.Current;
        }
        if (now - _grace <= _threshold || now <= _budgetGrace) return Health.Starting;
        _suspect ??= now;
        return now - _suspect >= ObservationParameters.SuspectDelay ? Health.Stalled : Health.Suspect;
    }
}
