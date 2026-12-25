namespace Specula;

public enum ProbeState { Healthy, Failed, Unavailable, Skipped }
public enum ObservationKind { Measurement, Event, Diagnostic, Forecast, Experiment }

public static class Channel
{
    public const string Network = "windows";
    public const string Internet = "direct";
    public const string Server = "server";
    public const string Working = "working";
    public const string Awg = "awg-new";
    public const string Xray = "xray-new";

    public static bool IsFreshVpn(string channel) => channel is Awg or Xray;
}

public sealed record ProfileKey(string Network, string Server, string Configuration);

public sealed record Observation(
    int Schema, Guid Id, Guid Round, DateTimeOffset At, ObservationKind Kind,
    string Source, string Version, ProfileKey Profile, ProbeState State, string Code,
    double? DurationMs = null, Dictionary<string, double>? Metrics = null,
    Dictionary<string, string>? Evidence = null, Guid? ExperimentId = null)
{
    public string AppVersion { get; init; } =
        typeof(Observation).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";
    public DateTimeOffset? CompletedAt { get; init; }
    public Delivery.SshPair? Pair { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTimeOffset AvailableAt => CompletedAt ?? At;

    [System.Text.Json.Serialization.JsonIgnore]
    internal FaultTrace? Trace { get; init; }

    public static Observation Create(Guid round, DateTimeOffset at, ObservationKind kind,
        string source, string version, ProfileKey profile, ProbeState state, string code,
        double? durationMs = null, Dictionary<string, double>? metrics = null,
        Dictionary<string, string>? evidence = null, Guid? experimentId = null) =>
        new(1, Guid.NewGuid(), round, at, kind, source, version, profile, state, code,
            durationMs, metrics, evidence, experimentId);
}

public sealed record ProbeResult(
    ProbeState State, string Code, Dictionary<string, double>? Metrics = null,
    Dictionary<string, string>? Evidence = null)
{
    public Delivery.SshPair? Pair { get; init; }
    internal XrayPhase? XrayPhase { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? RetryProof { get; init; }
    // Local physical helper IPC only. Never copied into the field v1 payload.
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public FaultTrace? LocalFault { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? LocalHttpStatus { get; init; }
}

public interface IProbe
{
    string Id { get; }
    string Version => "1";
    bool Available => true;
    Task<ProbeResult> MeasureAsync(Guid round, CancellationToken token);
}

public sealed class UnconfiguredProbe(string id) : IProbe
{
    public string Id => id;
    public bool Available => false;
    public Task<ProbeResult> MeasureAsync(Guid round, CancellationToken token) =>
        Task.FromResult(new ProbeResult(ProbeState.Unavailable, "unconfigured"));
}
