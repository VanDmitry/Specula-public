using System.Text.Json;

namespace Specula;

public sealed record Node(Guid NodeId);
public sealed record Decision(int Schema, Guid NodeId, string TermsVersion, string Status,
    DateTimeOffset? AcceptedAtUtc = null, DateTimeOffset? WithdrawnAtUtc = null);
public sealed record Control(int Schema, string Mode);
public sealed record Preferences(bool Light, bool Compact);
public sealed record CollectorState(Guid NodeId, Guid CollectionSessionId, DateTimeOffset StartedAtUtc,
    DateTimeOffset? LastCompletedUtc = null, Guid? LastId = null, DateTimeOffset? NextFreshUtc = null,
    DateOnly BudgetDay = default, int DailyFresh = 0, bool BudgetExhausted = false,
    Guid[]? AnalysisWindow = null, Guid? ExperimentId = null, DateTimeOffset? NextControlUtc = null,
    ObservationParameters? Parameters = null)
{
    // Local display only. The monotonic origin is meaningful on this boot
    // while Core holds both leases, never for replay or cold recovery.
    public DateTimeOffset? RoundStartedUtc { get; init; }
    public DateTimeOffset? RoundCompletedUtc { get; init; }
    public long? ControlOrigin { get; init; }
}

public sealed class RuntimeState(string root)
{
    public const string Terms = "pilot-local-2";
    public static RuntimeState Local => new(Environment.GetEnvironmentVariable("SPECULA_D01_HOME") ?? RuntimePaths.Root);
    public string Root { get; } = Path.GetFullPath(root);
    public string JournalPath => Path.Combine(Root, "journal");
    public string Config => Path.Combine(Root, "settings.local.json");
    public string PathFor(string name) => Path.Combine(Root, "state", name + ".json");
    public string ConsentPath => PathFor("consent");
    public string Mode => Checkpoint.Current<Control>(PathFor("control")) is
        { Schema: 1, Mode: "running" or "paused" } c ? c.Mode : "stopped";
    public Decision? Consent => Checkpoint.Current<Decision>(ConsentPath);
    public Node? Identity => Checkpoint.Load<Node>(PathFor("node"));

    public Guid Initialize()
    {
        Directory.CreateDirectory(Path.Combine(Root, "state"));
        using var lease = File.Open(PathFor("init") + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (Identity is { } existing && existing.NodeId != Guid.Empty) return existing.NodeId;
        if (File.Exists(ConsentPath) || Directory.Exists(JournalPath) && Directory.EnumerateFiles(JournalPath, "*.jsonl*").Any())
            throw new InvalidDataException("Проверьте идентификатор узла перед продолжением существующего журнала.");
        var node = new Node(Guid.NewGuid());
        Checkpoint.Save(PathFor("node"), node);
        Checkpoint.Save(PathFor("node"), node);
        return node.NodeId;
    }

    public static bool Permitted(Decision? decision, Guid id, DateTimeOffset now) =>
        id != Guid.Empty && decision is { Schema: 1, Status: "accepted", TermsVersion: Terms,
            WithdrawnAtUtc: null, AcceptedAtUtc: { } at } && decision.NodeId == id &&
        at > DateTimeOffset.UnixEpoch && at <= now;

    public bool CanCollect(Guid id) => Mode == "running" && Permitted(Consent, id, DateTimeOffset.UtcNow);
    public bool CanTransmit => Delivery.Participation.Active(this) != null;

    public void SetMode(string mode)
    {
        if (mode is not ("running" or "paused" or "stopped")) throw new ArgumentException(nameof(mode));
        if (mode == "running" && !Permitted(Consent, Identity?.NodeId ?? Guid.Empty, DateTimeOffset.UtcNow))
            throw new InvalidOperationException("Сначала примите условия участия в окне Specula.");
        Checkpoint.Replace(PathFor("control"), JsonSerializer.SerializeToUtf8Bytes(new Control(1, mode), Json.Options));
    }

    public void Decide(Guid id, string status)
    {
        if (id == Guid.Empty || Identity?.NodeId != id || status is not ("accepted" or "declined" or "withdrawn"))
            throw new InvalidOperationException("Проверьте решение и идентификатор узла.");
        var now = DateTimeOffset.UtcNow;
        var decision = new Decision(1, id, Terms, status, status switch
        {
            "accepted" => now, "withdrawn" => Consent?.AcceptedAtUtc, _ => null
        }, status == "withdrawn" ? now : null);
        Checkpoint.Replace(ConsentPath, JsonSerializer.SerializeToUtf8Bytes(decision, Json.Options));
        SetMode(status == "accepted" ? "running" : "stopped");
    }

    private static Settings? Decode(byte[] bytes)
    {
        ReadOnlySpan<byte> json = bytes;
        if (json.StartsWith(System.Text.Encoding.UTF8.Preamble)) json = json[3..];
        var settings = JsonSerializer.Deserialize<Settings>(json, Json.Options);
        settings?.Validate();
        return settings;
    }

    public static Settings ReadConfig(string path) => Checkpoint.Recover(path, Decode)
        ?? throw new InvalidDataException("Конфигурация отсутствует.");

    public static void SaveConfig(string path, Settings settings)
        => SaveConfig(path,settings,null);

    internal static void SaveConfig(string path, Settings settings, Settings? expected)
    {
        settings.Validate();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var writer=File.Open(path+".lock",FileMode.OpenOrCreate,FileAccess.Write,FileShare.None);
        if (expected!=null && (!File.Exists(path) || Settings.Load(path)!=expected))
            throw new InvalidOperationException("Профиль изменился. Откройте настройки заново.");
        var options = new JsonSerializerOptions(Json.Options) { WriteIndented = true, IgnoreReadOnlyProperties = true };
        Checkpoint.Rotate(path, JsonSerializer.SerializeToUtf8Bytes(settings, options), Decode);
    }

    public void EnsureProfile()
    {
        if (!Enumerable.Range(0, 4).Any(i => File.Exists(i == 0 ? Config : Config + "." + i)))
        {
            var initial = new Settings { Network = "local", Configuration = "passive" };
            SaveConfig(Config, initial);
            SaveConfig(Config, initial);
        }
        Directory.CreateDirectory(JournalPath);
        Directory.CreateDirectory(Path.Combine(Root, "operations"));
        Directory.CreateDirectory(Path.Combine(Root, "exchange"));
    }
}
