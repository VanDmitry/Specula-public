using System.Security.Cryptography;
using System.Text.Json;
using static Specula.Multinode.Contract;

namespace Specula.Multinode;

public sealed record Delivery(DateTimeOffset ReceivedAt, Guid? SenderNodeId = null, DateTimeOffset? SentAt = null);

public sealed record Receipt(Guid PackageId, DateTimeOffset SealedAt, Delivery Delivery, DateTimeOffset ImportedAt,
    string ManifestSha256, string PayloadSha256, Capture Capture, string Alias, int Added)
{
    public double? DeliverySeconds => (Delivery.ReceivedAt - Delivery.SentAt)?.TotalSeconds;
    public double AgeAtReceiptSeconds => (Delivery.ReceivedAt - SealedAt).TotalSeconds;
}

public sealed record Entry(Observation Row, Receipt Receipt, int Line, string LineSha256);
internal sealed record SourceLine(Observation Row, int Number, string Sha256);

internal sealed record Packet(Manifest Header, byte[] Metadata, byte[] Signature, byte[] Payload, List<SourceLine> Lines)
{
    internal const int Limit = 32 * 1024 * 1024;
    private const string DataFile = "observations.jsonl";
    private const string HeaderFile = "manifest.json";
    private const string SignatureFile = "manifest.sig";

    internal static byte[] Read(string path, int limit)
    {
        using var file = File.OpenRead(path);
        Require(file.Length > 0 && file.Length <= limit, $"Недопустимый размер {Path.GetFileName(path)}.");
        byte[] bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    internal static List<SourceLine> Validate(ReadOnlySpan<byte> data, DataClass dataClass, DateTimeOffset sealedAt)
    {
        Require(!data.IsEmpty && data[^1] == '\n', "Незавершённый JSONL.");
        List<SourceLine> lines = [];
        HashSet<Guid> ids = [];
        while (!data.IsEmpty)
        {
            int length = data.IndexOf((byte)'\n');
            var line = data[..length];
            data = data[(length + 1)..];
            if (line.EndsWith("\r"u8)) line = line[..^1];
            Require(line.Length is > 0 and <= 65536 && lines.Count < 100_000, "Нарушены лимиты JSONL.");
            try
            {
                var row = Parse<Observation>(line);
                Check(row, dataClass, sealedAt);
                Require(ids.Add(row.Id), $"Повтор id {row.Id} внутри пакета.");
                lines.Add(new(row, lines.Count + 1, Hash(line)));
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
                throw new InvalidDataException($"Строка {lines.Count + 1}: {ex.Message}", ex);
            }
        }
        return lines;
    }

    public static Packet Create(string journal, Capture capture, DateTimeOffset at, ECDsa signer, Guid id)
    {
        Require(id != Guid.Empty && at.Offset == TimeSpan.Zero && at.Year is >= 2 and <= 9998, "Проверьте id и UTC.");
        Check(capture);
        byte[] payload = Legacy.Read(journal).Payload;
        var lines = Validate(payload, capture.DataClass, at);
        Manifest header = new(1, id, true, capture, at, lines.Count, payload.Length, Hash(payload));
        var metadata = JsonSerializer.SerializeToUtf8Bytes(header, Json.Options);
        var signature = signer.SignData(metadata, HashAlgorithmName.SHA256);
        return new(header, metadata, signature, payload, lines);
    }

    public static Packet Open(string directory, IReadOnlyList<Participant> trust)
    {
        byte[] metadata = Read(Path.Combine(directory, HeaderFile), 16384);
        var header = Parse<Manifest>(metadata);
        Require(header.Schema == 1 && header.Complete && header.PackageId != Guid.Empty, "Неверная версия, готовность или ID пакета.");
        var c = header.Capture;
        Check(c);
        var participant = trust.SingleOrDefault(x => x.NodeId == c.NodeId && x.ProviderId == c.ProviderId
            && x.UnderlayId == c.UnderlayId && x.DataClass == c.DataClass)
            ?? throw new InvalidDataException("Происхождение отсутствует в локальном реестре.");
        byte[] signature = Read(Path.Combine(directory, SignatureFile), 64);
        using var key = ECDsa.Create();
        byte[] spki = Convert.FromBase64String(participant.PublicKeySpki);
        key.ImportSubjectPublicKeyInfo(spki, out int used);
        Require(used == spki.Length && key.ExportParameters(false).Curve.Oid.Value == ECCurve.NamedCurves.nistP256.Oid.Value
            && signature.Length == 64 && key.VerifyData(metadata, signature, HashAlgorithmName.SHA256),
            "Неверная подпись пакета.");
        byte[] payload = Read(Path.Combine(directory, DataFile), Limit);
        Require(header.Bytes == payload.Length && header.Sha256 == Hash(payload), "Длина или SHA-256 JSONL не совпадает.");
        var lines = Validate(payload, c.DataClass, header.SealedAt);
        Require(header.Count == lines.Count, "Неверное количество записей.");
        return new(header, metadata, signature, payload, lines);
    }

    public void Publish(string destination, byte[]? receipt = null)
    {
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        string temporary = path + $".{Guid.NewGuid():N}.partial";
        Directory.CreateDirectory(temporary);
        try
        {
            File.WriteAllBytes(Path.Combine(temporary, DataFile), Payload);
            File.WriteAllBytes(Path.Combine(temporary, HeaderFile), Metadata);
            File.WriteAllBytes(Path.Combine(temporary, SignatureFile), Signature);
            if (receipt is not null) File.WriteAllBytes(Path.Combine(temporary, "receipt.json"), receipt);
            Directory.Move(temporary, path);
        }
        finally
        {
            if (Directory.Exists(temporary)) Directory.Delete(temporary, recursive: true);
        }
    }
}

public static class Packages
{
    public static Manifest Seal(string journal, string destination, Capture capture, ECDsa signer,
        DateTimeOffset sealedAt, Guid? packageId = null, bool requireRuntime = false)
    {
        Require(signer.ExportParameters(false).Curve.Oid.Value == ECCurve.NamedCurves.nistP256.Oid.Value, "Требуется P-256.");
        var packet = Packet.Create(journal, capture, sealedAt, signer, packageId ?? Guid.NewGuid());
        CaptureBinding.Verify(capture, packet.Lines, requireRuntime);
        packet.Publish(destination);
        return packet.Header;
    }
}
