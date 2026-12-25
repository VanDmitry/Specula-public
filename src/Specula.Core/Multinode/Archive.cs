using System.Text.Json;
using static Specula.Multinode.Contract;

namespace Specula.Multinode;

public sealed class Snapshot
{
    private readonly Dictionary<(Guid Node, Guid Id), Entry> _entries = [];
    private readonly Dictionary<Guid, Receipt> _receipts = [];
    private readonly Dictionary<(Guid Node, Guid Session), Capture> _sessions = [];

    public IReadOnlyCollection<Entry> Entries => _entries.Values;
    public IReadOnlyCollection<Receipt> Receipts => _receipts.Values;

    internal Receipt Add(Packet packet, Delivery delivery, DateTimeOffset imported, string alias)
    {
        var header = packet.Header;
        var c = header.Capture;
        string digest = Hash(packet.Metadata);
        if (_receipts.TryGetValue(header.PackageId, out var previous))
        {
            Require(previous.ManifestSha256 == digest, "Конфликт packageId.");
            return previous with { Added = 0 };
        }
        var sessionKey = (c.NodeId, c.CollectionSessionId);
        Require(!_sessions.TryGetValue(sessionKey, out var session) || session == c, "Конфликт collectionSessionId.");
        _sessions[sessionKey] = c;
        List<SourceLine> additions = [];
        foreach (var line in packet.Lines)
        {
            if (_entries.TryGetValue((c.NodeId, line.Row.Id), out var existing))
                Require(existing.Receipt.Capture == c && existing.LineSha256 == line.Sha256,
                    $"Конфликт observation.id {line.Row.Id}.");
            else additions.Add(line);
        }
        Receipt receipt = new(header.PackageId, header.SealedAt, delivery, imported, digest, header.Sha256, c, alias, additions.Count);
        foreach (var line in additions)
            _entries.Add((c.NodeId, line.Row.Id), new(line.Row, receipt, line.Number, line.Sha256));
        _receipts.Add(header.PackageId, receipt);
        return receipt;
    }
}

// One atomic directory per accepted package. Rebuild the in-memory index from signed originals.
public sealed class Archive
{
    private readonly string _root;
    private readonly Participant[] _trust;
    private readonly TimeProvider _clock;

    private readonly bool _requireRuntime;

    public Archive(string directory, IEnumerable<Participant> trust, TimeProvider? clock = null, bool requireRuntime = false)
    {
        _requireRuntime = requireRuntime;
        _root = Path.GetFullPath(directory);
        _clock = clock ?? TimeProvider.System;
        _trust = trust.ToArray();
        Require(_trust.Length > 0 && _trust.All(x => x is not null && x.NodeId != Guid.Empty && Label(x.Alias)
            && Label(x.ProviderId) && Label(x.UnderlayId)), "Неверный реестр.");
        Require(_trust.GroupBy(x => (x.NodeId, x.ProviderId, x.UnderlayId, x.DataClass)).All(g => g.Count() == 1)
            && _trust.GroupBy(x => x.NodeId).All(g => g.Select(x => x.Alias).Distinct().Count() == 1)
            && _trust.GroupBy(x => (x.DataClass, x.Alias.ToUpperInvariant())).All(g => g.Select(x => x.NodeId).Distinct().Count() == 1)
            && _trust.GroupBy(x => Convert.ToBase64String(Convert.FromBase64String(x.PublicKeySpki)))
                .All(g => g.Select(x => (x.NodeId, x.DataClass)).Distinct().Count() == 1),
            "Повтор участника или общий ключ разных узлов/классов.");
        foreach (var group in _trust.GroupBy(x => x.DataClass))
        {
            var local = group.Where(x => x.Alias.ToUpperInvariant() is "NODEA" or "NODEB");
            Require(local.Select(x => (x.ProviderId, x.UnderlayId)).Distinct().Count() <= 1,
                "NodeA и NodeB должны иметь общую внешнюю сеть и провайдера.");
        }
    }

    private sealed record Acceptance(Delivery Delivery, DateTimeOffset ImportedAt, string ManifestSha256);

    private string Alias(Packet packet) => _trust.First(p => p.NodeId == packet.Header.Capture.NodeId).Alias;
    private static string Name(DateTimeOffset imported, byte[] metadata) =>
        FormattableString.Invariant($"{imported.UtcTicks:D19}-{Hash(metadata)}.accepted");

    public Snapshot Load()
    {
        Snapshot snapshot = new();
        if (!Directory.Exists(_root)) return snapshot;
        foreach (string path in Directory.EnumerateDirectories(_root, "*.accepted").Order(StringComparer.Ordinal))
        {
            string name = Path.GetFileName(path);
            byte[] metadata = File.ReadAllBytes(Path.Combine(path, "receipt.json"));
            var record = Parse<Acceptance>(metadata);
            Require(name == Name(record.ImportedAt, metadata), "Нарушена целостность квитанции.");
            var packet = Packet.Open(path, _trust);
            CaptureBinding.Verify(packet.Header.Capture, packet.Lines, _requireRuntime);
            var receipt = snapshot.Add(packet, record.Delivery, record.ImportedAt, Alias(packet));
            Require(receipt.ManifestSha256 == record.ManifestSha256 && receipt.ImportedAt == record.ImportedAt,
                "Не совпадают квитанция и манифест.");
        }
        return snapshot;
    }

    public Receipt Import(string source, Delivery? delivery = null)
    {
        Require(!Path.TrimEndingDirectorySeparator(source).EndsWith(".partial", StringComparison.OrdinalIgnoreCase),
            "Пакет ещё не опубликован.");
        delivery ??= new(_clock.GetUtcNow());
        var packet = Packet.Open(source, _trust);
        CaptureBinding.Verify(packet.Header.Capture, packet.Lines, _requireRuntime);
        Directory.CreateDirectory(_root);
        using var lease = File.Open(Path.Combine(_root, "import.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var snapshot = Load();
        int before = snapshot.Receipts.Count;
        var imported = _clock.GetUtcNow();
        Require(delivery.ReceivedAt.Offset == TimeSpan.Zero && delivery.ReceivedAt <= imported
            && delivery.ReceivedAt.Year is >= 2 and <= 9998 && delivery.SenderNodeId != Guid.Empty
            && (delivery.SentAt is null || delivery.SentAt.Value.Offset == TimeSpan.Zero
                && delivery.SentAt.Value.Year is >= 2 and <= 9998), "Проверьте квитанцию доставки.");
        Receipt receipt;
        try { receipt = snapshot.Add(packet, delivery, imported, Alias(packet)); }
        catch (InvalidDataException ex)
        {
            var conflict = new { imported, packet.Header.PackageId, packet.Header.Capture.NodeId,
                manifestSha256 = Hash(packet.Metadata), reason = ex.Message };
            File.AppendAllText(Path.Combine(_root, "conflicts.jsonl"), JsonSerializer.Serialize(conflict, Json.Options) + "\n");
            throw;
        }
        if (snapshot.Receipts.Count > before)
        {
            Require(!snapshot.Receipts.Any(r => r != receipt && r.ImportedAt >= imported),
                "Часы приёмника не продвинулись. Проверьте UTC и повторите импорт.");
            byte[] metadata = JsonSerializer.SerializeToUtf8Bytes(
                new Acceptance(delivery, imported, receipt.ManifestSha256), Json.Options);
            packet.Publish(Path.Combine(_root, Name(imported, metadata)), metadata);
        }
        return receipt;
    }
}
