namespace Specula;

// Snapshot of the effective profile, without targets, paths or identities. A field in
// a profile is not consent, proof of activity or permission to launch a lab probe.
public sealed record ObservationParameters(
    MonitorMode Mode, TimeSpan ConfiguredControl, TimeSpan ProbeTimeout, TimeSpan FreshInterval,
    int FreshLimit, int Parallelism, long VolumeNotice, int CompressAfterDays, bool Dns, bool Ssh)
{
    public bool Linked { get; init; }
    public int ConfigVersion { get; init; }
    public int UploadHours { get; init; } = 12;
    public bool Direct { get; init; }
    public bool Working { get; init; }
    public bool Awg { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Xray { get; init; }
    public bool RestrictedSsh { get; init; }
    public static ObservationParameters For(Settings s) => new(s.Mode, TimeSpan.FromSeconds(s.ControlIntervalSeconds),
        TimeSpan.FromSeconds(s.TimeoutSeconds), TimeSpan.FromSeconds(s.FreshIntervalSeconds),
        0, s.Parallelism, s.DailyLogBytes, 1, s.DnsName != null, s.Ssh != null)
        { Direct = s.Direct != null, Working = s.Working != null, Awg = s.AwgBinding != null,
            Xray = s.XrayBinding != null, RestrictedSsh = s.Ssh?.Restricted == true };

    [System.Text.Json.Serialization.JsonIgnore]
    public TimeSpan Control => ConfiguredControl;
    [System.Text.Json.Serialization.JsonIgnore]
    public TimeSpan Gap => Control * 2;
    [System.Text.Json.Serialization.JsonIgnore]
    public TimeSpan CoverageWindow => TimeSpan.FromSeconds(Math.Max(240, ConfiguredControl.TotalSeconds * 3 + 30));
    [System.Text.Json.Serialization.JsonIgnore]
    public TimeSpan PlotGap => Control * 1.5;

    public const int DnsMinimumSeconds = 180, SshConnectSeconds = 6, SshAliveSeconds = 4, SshAliveCount = 1;
    public const int CheckpointSeconds = 60, RecordBytes = 65_536;
    public const int FeedRounds = 48, DisplayRounds = 37, FeedBytes = 16 * 1024 * 1024, FeedFiles = 1024, FeedRows = 2048;
    public const int WatcherLogBytes = 1_000_000;
    public static readonly TimeSpan ColdRecovery = TimeSpan.FromDays(7);
    public static readonly TimeSpan DnsConsentPoll = TimeSpan.FromMilliseconds(200);
    public static readonly TimeSpan PermissionPoll = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(8);
    public static readonly TimeSpan FutureTolerance = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan SuspectDelay = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan WatchPoll = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan WatchStop = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan ResumeGap = TimeSpan.FromSeconds(120);
    public static readonly TimeSpan PulsePeriod = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan WatchExit = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan PulseLifetime = TimeSpan.FromSeconds(50);
    public static readonly TimeSpan RestartReset = TimeSpan.FromMinutes(10);
    public static int RestartSeconds(int attempt) => Math.Min(90, 5 << Math.Clamp(attempt, 0, 5));
    public static readonly TimeSpan TrayPoll = TimeSpan.FromMilliseconds(250);
    public static readonly TimeSpan WatchLaunchRetry = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan UiPoll = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan Playback = TimeSpan.FromMilliseconds(1500);
    public static readonly TimeSpan GuiStop = TimeSpan.FromSeconds(35);
}
