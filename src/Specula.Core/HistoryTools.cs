using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Specula;

public sealed record Experiment(Guid Id, string Goal, string Hypothesis, string Factor, string VariantA, string VariantB,
    string InitialConditions, int MinutesPerPhase, string SuccessCriteria, string Constraints, bool RepeatA)
{
    public string[] Phases => RepeatA ? ["A", "B", "A"] : ["A", "B"];

    public void Validate()
    {
        string[] fields = [Goal, Hypothesis, Factor, VariantA, VariantB, InitialConditions, SuccessCriteria, Constraints];
        if (Id == Guid.Empty || MinutesPerPhase is < 1 or > 10_080 || VariantA == VariantB ||
            fields.Any(field => string.IsNullOrWhiteSpace(field) || field.Length > 500 || field.Any(char.IsControl)))
            throw new InvalidDataException("Проверьте параметры, варианты и длительность эксперимента.");
    }

    public Observation Register(ProfileKey profile, DateTimeOffset at)
    {
        Validate();
        return Observation.Create(Guid.Empty, at, ObservationKind.Experiment, "lab", "1",
            profile, ProbeState.Healthy, "experiment_registered", evidence: new()
            {
                ["goal"] = Goal, ["hypothesis"] = Hypothesis, ["factor"] = Factor, ["variant_a"] = VariantA,
                ["variant_b"] = VariantB, ["conditions"] = InitialConditions, ["criteria"] = SuccessCriteria,
                ["constraints"] = Constraints, ["design"] = string.Join("/", Phases)
            }, metrics: new() { ["minutes_per_phase"] = MinutesPerPhase }, experimentId: Id);
    }
}

public static class HistoryTools
{
    public static async Task<List<Observation>> LoadAsync(Journal journal, DateTimeOffset from, DateTimeOffset until,
        Action<string, int>? onDamagedLine = null, CancellationToken token = default)
    {
        List<Observation> rows = [];
        await foreach (var row in journal.ReadAsync(from, until, onDamagedLine, token)) rows.Add(row);
        rows.Sort((first, second) => first.At.CompareTo(second.At));
        return rows;
    }

    public static async Task<int> ExportAsync(Journal journal, DateTimeOffset from, DateTimeOffset until,
        string destination, CancellationToken token = default)
    {
        bool csv = Path.GetExtension(destination).Equals(".csv", StringComparison.OrdinalIgnoreCase);
        if (!csv && !Path.GetExtension(destination).Equals(".jsonl", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Выберите формат CSV или JSONL.");
        destination = Path.GetFullPath(destination);
        string temporary = destination + $".{Guid.NewGuid():N}.tmp";
        int count = 0;
        try
        {
            await using (var output = new StreamWriter(new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None), new UTF8Encoding(encoderShouldEmitUTF8Identifier: csv)))
            {
                if (csv)
                    await output.WriteLineAsync("schema,id,round,utc,completed_utc,kind,source,module_version,app_version,network,server,configuration,state,code,duration_ms,experiment_id,metrics_json,evidence_json");
                await foreach (var row in journal.ReadAsync(from, until, token: token))
                {
                    string line = csv ? ToCsv(row) : JsonSerializer.Serialize(row, Json.Options);
                    await output.WriteLineAsync(line.AsMemory(), token);
                    count++;
                }
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, destination);
            return count;
        }
        finally { File.Delete(temporary); }
    }

    public static Observation Event(ProfileKey profile, string type, string note, DateTimeOffset at, Guid? experiment = null)
    {
        if (type is not ("ip_changed" or "configuration_changed" or "operator_changed" or "software_updated"
            or "vps_restarted" or "experiment_phase" or "note"))
            throw new InvalidDataException("Неизвестный тип отметки.");
        if (note.Length > 500 || note.Any(char.IsControl))
            throw new InvalidDataException("Допустимо до 500 символов без переносов строк.");
        return Observation.Create(Guid.Empty, at, ObservationKind.Event, "operator", "1", profile, ProbeState.Healthy,
            type, evidence: new() { ["note"] = note }, experimentId: experiment);
    }

    private static string ToCsv(Observation row) => string.Join(",", new[]
    {
        row.Schema.ToString(CultureInfo.InvariantCulture), row.Id.ToString(), row.Round.ToString(),
        row.At.ToString("O", CultureInfo.InvariantCulture), row.CompletedAt?.ToString("O", CultureInfo.InvariantCulture) ?? "",
        row.Kind.ToString(), row.Source, row.Version, row.AppVersion,
        row.Profile.Network, row.Profile.Server, row.Profile.Configuration, row.State.ToString(), row.Code,
        row.DurationMs?.ToString("G17", CultureInfo.InvariantCulture) ?? "", row.ExperimentId?.ToString() ?? "",
        JsonSerializer.Serialize(row.Metrics, Json.Options), JsonSerializer.Serialize(row.Evidence, Json.Options)
    }.Select(value =>
    {
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r') value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }));
}
