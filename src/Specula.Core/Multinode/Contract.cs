using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Specula.Multinode;

public enum DataClass { Synthetic, Experimental, Field }

public sealed record Participant(Guid NodeId, string Alias, string ProviderId, string UnderlayId,
    DataClass DataClass, string PublicKeySpki);

public sealed record Capture(Guid NodeId, string ProviderId, string UnderlayId, DataClass DataClass,
    Guid CollectionSessionId, string ConditionsId, [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? ClockErrorMs,
    int ControlIntervalSeconds, int FreshIntervalSeconds);

public sealed record Manifest(int Schema, Guid PackageId, bool Complete, Capture Capture,
    DateTimeOffset SealedAt, int Count, long Bytes, string Sha256);

public static class Contract
{
    // Do not inherit the forgiving settings used for reading a live, possibly damaged journal.
    private static readonly JsonSerializerOptions Strict = new(Json.Options)
    {
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver().WithAddedModifier(info =>
        {
            if (info.Type == typeof(Observation))
                info.Properties.Single(p => p.Name == "appVersion").IsRequired = true;
        }),
        Converters = { new UtcConverter() }
    };

    private sealed class UtcConverter : JsonConverter<DateTimeOffset>
    {
        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.String) throw new JsonException("Ожидается строка UTC.");
            string? value = reader.GetString();
            if (value is null || !(value.EndsWith('Z') || value.EndsWith("+00:00", StringComparison.Ordinal))
                || !reader.TryGetDateTimeOffset(out var at) || at.Offset != TimeSpan.Zero || at.Year is < 2 or > 9998)
                throw new JsonException("Требуется явное время UTC.");
            return at;
        }

        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToUniversalTime());
    }

    public static T Parse<T>(ReadOnlySpan<byte> bytes) =>
        JsonSerializer.Deserialize<T>(bytes, Strict) ?? throw new JsonException("Пустой JSON.");

    internal static string Hash(ReadOnlySpan<byte> data) =>
        Convert.ToHexStringLower(SHA256.HashData(data));

    internal static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidDataException(message);
    }

    internal static bool Label(string? value) => !string.IsNullOrWhiteSpace(value)
        && value.Length <= 128 && value == value.Trim() && !value.Any(char.IsControl);

    internal static void Check(Capture c)
    {
        Require(c.NodeId != Guid.Empty
            && Label(c.ProviderId) && Label(c.UnderlayId) && Label(c.ConditionsId)
            && c.CollectionSessionId != Guid.Empty && Enum.IsDefined(c.DataClass)
            && c.ClockErrorMs is null or >= 0 and <= 86_400_000
            && c.ControlIntervalSeconds is >= 1 and <= 86400 && c.FreshIntervalSeconds is >= 1 and <= 86400,
            "Недопустимый контекст сеанса.");
    }

    internal static void Check(Observation row, DataClass dataClass, DateTimeOffset sealedAt)
    {
        Require(row.Schema == 1 && row.Id != Guid.Empty && row.ExperimentId != Guid.Empty
            && (row.Kind != ObservationKind.Measurement || row.Round != Guid.Empty)
            && Label(row.Source) && Label(row.Version) && Label(row.AppVersion) && Label(row.Code)
            && Label(row.Profile.Network) && Label(row.Profile.Server) && Label(row.Profile.Configuration)
            && (row.DurationMs is not double duration || double.IsFinite(duration) && duration >= 0)
            && row.Metrics?.Values.All(double.IsFinite) != false
            && (row.CompletedAt is null || row.CompletedAt >= row.At) && row.AvailableAt <= sealedAt,
            $"Некорректная запись {row.Id}.");
        bool simulation = row.Profile.Configuration == "synthetic" || row.Version.StartsWith("synthetic", StringComparison.OrdinalIgnoreCase)
            || row.Evidence?.GetValueOrDefault("origin") == "simulation" || row.Code == "synthetic_sample";
        Require(!simulation || dataClass == DataClass.Synthetic, "Симуляция в несинтетическом пакете.");
        Require(dataClass != DataClass.Field || (row.ExperimentId is null && row.Kind != ObservationKind.Experiment),
            "Эксперимент в полевом пакете.");
        Require(dataClass != DataClass.Experimental || row.Kind != ObservationKind.Measurement
            || row.ExperimentId is not null, "У экспериментальной пробы нет experimentId.");
    }
}
