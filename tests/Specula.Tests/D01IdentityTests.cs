using System.Security.Cryptography;
using System.Text.Json;
using Specula.Multinode;

namespace Specula.Tests;

public sealed class D01IdentityTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("d01-capture-").FullName;
    public void Dispose() => Directory.Delete(_root, true);
    private readonly Capture _capture = new(Guid.NewGuid(), "isp", "lan", DataClass.Synthetic,
        Guid.NewGuid(), "normal", 50, 180, 300);

    private Observation Sample(Capture c) =>
        Observation.Create(Guid.NewGuid(), DateTimeOffset.UtcNow.AddSeconds(-2), ObservationKind.Measurement,
            Channel.Network, "synthetic-1", new("lab", "lab", "synthetic"), ProbeState.Healthy, "synthetic_sample",
            evidence: new() { ["nodeId"] = c.NodeId.ToString(), ["collectionSessionId"] = c.CollectionSessionId.ToString() })
        with { CompletedAt = DateTimeOffset.UtcNow.AddSeconds(-1) };

    [Theory]
    [InlineData("node")]
    [InlineData("session")]
    [InlineData("missing")]
    [InlineData("legacy-mixed")]
    public void RejectsMismatchedCapture(string kind)
    {
        var row = Sample(_capture);
        if (kind == "node") row.Evidence!["nodeId"] = Guid.NewGuid().ToString();
        if (kind == "session") row.Evidence!["collectionSessionId"] = Guid.NewGuid().ToString();
        if (kind == "missing") row.Evidence!.Remove("nodeId");
        if (kind == "legacy-mixed") row = row with { Evidence = null };
        var file = Path.Combine(_root, "day.jsonl");
        File.WriteAllLines(file, new[] { Sample(_capture), row }.Select(r => JsonSerializer.Serialize(r, Json.Options)));
        byte[] before = File.ReadAllBytes(file);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Throws<InvalidDataException>(() => Packages.Seal(file, Path.Combine(_root, "bad"),
            _capture, key, DateTimeOffset.UtcNow));
        Assert.False(Directory.Exists(Path.Combine(_root, "bad")));
        Assert.Equal(before, File.ReadAllBytes(file));
    }

    [Fact]
    public void ValidSignatureDoesNotOverrideWrongSession()
    {
        var file = Path.Combine(_root, "source.jsonl");
        File.WriteAllLines(file, [JsonSerializer.Serialize(Sample(_capture), Json.Options)]);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var package = Path.Combine(_root, "package");
        var header = Packages.Seal(file, package, _capture, key, DateTimeOffset.UtcNow);
        var altered = header with { Capture = _capture with { CollectionSessionId = Guid.NewGuid() } };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(altered, Json.Options);
        File.WriteAllBytes(Path.Combine(package, "manifest.json"), bytes);
        File.WriteAllBytes(Path.Combine(package, "manifest.sig"), key.SignData(bytes, HashAlgorithmName.SHA256));
        var archive = new Archive(Path.Combine(_root, "archive"),
            [new(_capture.NodeId, "A", "isp", "lan", DataClass.Synthetic, Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()))]);
        Assert.Throws<InvalidDataException>(() => archive.Import(package));
        Assert.Empty(archive.Load().Entries);
    }

    [Fact]
    public void StrictBoundaryKeepsUnattributedHistoryInLegacy()
    {
        var field = _capture with { DataClass = DataClass.Field };
        var file = Path.Combine(_root, "legacy.jsonl");
        var row = Sample(field) with { Evidence = null, Version = "1", Code = "interfaces_up",
            Profile = new("local", "lab", "normal") };
        File.WriteAllLines(file, [JsonSerializer.Serialize(row, Json.Options)]);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Equal(1, Legacy.Inspect(file, DataClass.Field).Count);
        Assert.Throws<InvalidDataException>(() => Packages.Seal(file, Path.Combine(_root, "bad"),
            field, key, DateTimeOffset.UtcNow, requireRuntime: true));
        var external = Path.Combine(_root, "signed");
        Packages.Seal(file, external, field, key, DateTimeOffset.UtcNow);
        var archive = new Archive(Path.Combine(_root, "strict"),
            [new(field.NodeId, "A", "isp", "lan", DataClass.Field, Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()))],
            requireRuntime: true);
        Assert.Throws<InvalidDataException>(() => archive.Import(external));
        Assert.Empty(archive.Load().Entries);
    }
}
