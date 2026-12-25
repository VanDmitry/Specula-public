using System.Security.Cryptography;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Specula.Multinode;

namespace Specula.Tests;

public sealed class C4MultinodeTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly ProfileKey Profile = new("wifi", "lab", "cfg-1");
    private readonly Capture _nodeA = new(Guid.NewGuid(), "isp", "home", DataClass.Synthetic, Guid.NewGuid(), "normal", 100, 60, 300);
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly ECDsa _other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly string _root = Directory.CreateTempSubdirectory("specula-c4-").FullName;
    private readonly TestClock _clock = new();

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _time = Start.AddDays(1);
        public override DateTimeOffset GetUtcNow() => _time = _time.AddSeconds(1);
    }

    private string PathFor(string name) => Path.Combine(_root, name);
    private Participant Trust(Capture c) => new(c.NodeId, c.NodeId == _nodeA.NodeId ? "NodeA" : c.UnderlayId == "home" ? "NodeB" : "Guest",
        c.ProviderId, c.UnderlayId, c.DataClass,
        Convert.ToBase64String((c.NodeId == _nodeA.NodeId ? _key : _other).ExportSubjectPublicKeyInfo()));
    private Archive Store(params Capture[] additional) =>
        new(PathFor("store"), new[] { _nodeA }.Concat(additional).Select(Trust), _clock);

    private static Observation Row(int n, ProbeState state = ProbeState.Healthy, double latency = 90)
    {
        var at = Start.AddMinutes(n * 5);
        return Observation.Create(Guid.NewGuid(), at, ObservationKind.Measurement, Channel.Awg, "1",
            Profile, state, "sample", metrics: state == ProbeState.Healthy ? new() { ["https_ms"] = latency } : null)
            with { CompletedAt = at.AddSeconds(1) };
    }

    private string Pack(IEnumerable<Observation> rows, Capture? capture = null, Guid? id = null)
    {
        var c = capture ?? _nodeA;
        var path = PathFor(Guid.NewGuid().ToString());
        File.WriteAllLines(path + ".jsonl", rows.Select(r => JsonSerializer.Serialize(r, Json.Options)), new UTF8Encoding(false));
        Packages.Seal(path + ".jsonl", path, c, c.NodeId == _nodeA.NodeId ? _key : _other, Start.AddHours(12), id);
        return path;
    }

    private Timeline View(Archive archive) => Replay.At(archive.Load(), DataClass.Synthetic, Start.AddHours(4));

    [Fact]
    public async Task OriginalJournalBytesSurviveRebuildRepeatOverlapAndConflicts()
    {
        var a = Row(1);
        var b = Row(2);
        var journal = new Journal(PathFor("journal"), 100_000);
        Assert.True(await journal.AppendAsync(a));
        string original = Directory.GetFiles(journal.DirectoryPath, "*.jsonl").Single();
        byte[] before = File.ReadAllBytes(original);
        string first = PathFor("first");
        var package = Packages.Seal(original, first, _nodeA, _key, Start.AddHours(1));
        var store = Store();
        var receipt = store.Import(first);
        Assert.Equal(1, receipt.Added);
        Assert.Equal(receipt with { Added = 0 }, Store().Import(first));
        Assert.Equal(1, store.Import(Pack([a, b])).Added);
        Assert.Throws<InvalidDataException>(() => store.Import(Pack([Row(4), a with { Code = "changed" }])));
        Assert.Throws<InvalidDataException>(() => store.Import(Pack([Row(3)], id: package.PackageId)));
        Assert.Throws<InvalidDataException>(() => store.Import(Pack([Row(4)], _nodeA with { ConditionsId = "other" })));
        Assert.Throws<InvalidDataException>(() => Pack([a, a]));
        var snapshot = Store().Load();
        Assert.Equal(2, snapshot.Entries.Count);
        Assert.Equal(2, snapshot.Receipts.Count);
        Assert.Equal(3, File.ReadAllLines(PathFor("store/conflicts.jsonl")).Length);
        Assert.Equal(receipt, snapshot.Entries.Single(e => e.Row.Id == a.Id).Receipt);
        Assert.Equal(before, File.ReadAllBytes(original));
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(first, "observations.jsonl")));
    }

    [Theory]
    [InlineData("manifest.sig")]
    [InlineData("observations.jsonl")]
    [InlineData("manifest.json")]
    public void CorruptionIsRejectedIncludingOnRebuild(string target)
    {
        var store = Store();
        var path = Pack([Row(1)]);
        store.Import(path);
        foreach (var directory in new[] { path, Directory.GetDirectories(PathFor("store")).Single() })
        {
            string file = Path.Combine(directory, target);
            byte[] data = File.ReadAllBytes(file);
            data[^2] ^= 1;
            File.WriteAllBytes(file, data);
        }
        Assert.ThrowsAny<Exception>(() => store.Import(path));
        Assert.ThrowsAny<Exception>(() => Store().Load());
    }

    [Theory]
    [InlineData("schema")]
    [InlineData("complete")]
    [InlineData("count")]
    [InlineData("packageId")]
    [InlineData("sha256")]
    public void SignedButInvalidManifestIsRejected(string field)
    {
        var path = Pack([Row(1)]);
        var file = Path.Combine(path, "manifest.json");
        var m = Contract.Parse<Manifest>(File.ReadAllBytes(file));
        m = field switch
        {
            "schema" => m with { Schema = 2 },
            "complete" => m with { Complete = false },
            "count" => m with { Count = 2 },
            "packageId" => m with { PackageId = Guid.Empty },
            _ => m with { Sha256 = new string('0', 64) }
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(m, Json.Options);
        File.WriteAllBytes(file, bytes);
        File.WriteAllBytes(Path.Combine(path, "manifest.sig"), _key.SignData(bytes, HashAlgorithmName.SHA256));
        Assert.Throws<InvalidDataException>(() => Store().Import(path));
        Assert.Empty(Store().Load().Entries);
    }

    [Fact]
    public void TrustIsLocalAndSharedNetworkCannotBeSplit()
    {
        var iron = _nodeA with { NodeId = Guid.NewGuid(), CollectionSessionId = Guid.NewGuid() };
        Assert.Throws<InvalidDataException>(() => Store(iron with { ProviderId = "isp2" }));
        Assert.Throws<InvalidDataException>(() => Store().Import(Pack([Row(1)], iron)));
        var impostor = Trust(_nodeA) with { PublicKeySpki = Trust(iron).PublicKeySpki };
        var wrong = new Archive(PathFor("other"), [impostor]);
        Assert.Throws<InvalidDataException>(() => wrong.Import(Pack([Row(0)])));
        Assert.Throws<InvalidDataException>(() => Store(iron).Import(Pack([Row(0)], iron with { UnderlayId = "lie" })));
        Assert.Throws<InvalidDataException>(() => Store().Import(Pack([Row(0)], _nodeA with { DataClass = DataClass.Field })));
    }

    [Fact]
    public void BadFramingMissingIdentifiersInvalidTimesAndMixedClassesFailClosed()
    {
        var row = Row(1);
        foreach (var bad in new[] { row with { Schema = 2 }, row with { Id = Guid.Empty }, row with { Round = Guid.Empty },
            row with { CompletedAt = Start }, row with { Version = " " }, row with { ExperimentId = Guid.Empty } })
            Assert.Throws<InvalidDataException>(() => Pack([bad]));
        var field = _nodeA with { DataClass = DataClass.Field };
        Assert.Throws<InvalidDataException>(() => Pack([row with { ExperimentId = Guid.NewGuid() }], field));
        Assert.Throws<InvalidDataException>(() => Pack([row with { Evidence = new() { ["origin"] = "simulation" } }], field));
        Assert.Throws<InvalidDataException>(() => Pack([row], _nodeA with { DataClass = DataClass.Experimental }));
        string json = JsonSerializer.Serialize(row, Json.Options);
        foreach (string bad in new[] { json, json + "\n\n", json.Replace("+00:00", "") + "\n",
            json.Replace("+00:00", "+01:00") + "\n", json.Replace("\"schema\":1", "\"schema\":1,\"schema\":1") + "\n",
            json.Replace("\"state\":\"healthy\",", "") + "\n", json.Replace("\"schema\":1", "\"schema\":1,\"extra\":0") + "\n" })
        {
            File.WriteAllText(PathFor("bad"), bad);
            Assert.Throws<InvalidDataException>(() => Packages.Seal(PathFor("bad"), PathFor("out"), _nodeA, _key, Start.AddHours(1)));
        }
    }

    [Fact]
    public void ReceiverDoesNotKnowUndeliveredDataAndDeliveryDoesNotAffectSignals()
    {
        var rows = Enumerable.Range(0, 12).Select(i => Row(i, latency: 90 + i % 2)).Append(Row(12, latency: 500)).ToArray();
        var store = Store();
        var receipt = store.Import(Pack(rows));
        var snapshot = store.Load();
        Assert.Empty(Replay.At(snapshot, DataClass.Field, Start.AddDays(2)).Series);
        Assert.Empty(Replay.At(snapshot, DataClass.Synthetic, receipt.ImportedAt, Perspective.Receiver).Series);
        var before = Replay.At(snapshot, DataClass.Synthetic, rows[^1].AvailableAt);
        Assert.Empty(before.Series.Single().SimulatedSignals);
        var source = View(store).Series.Single();
        var warning = Assert.Single(source.SimulatedSignals);
        Assert.Equal(12, warning.PriorSamples);
        Assert.Equal(90.5, warning.MedianMs);
        Assert.Equal(0.5, warning.MadMs);
        Assert.Equal(rows[^1].AvailableAt, warning.AvailableAt);
        Assert.Empty(Replay.At(snapshot, DataClass.Synthetic, receipt.ImportedAt.AddSeconds(1),
            Perspective.Receiver).Series.Single().SimulatedSignals);
        Assert.Empty(source.Incidents);
        store.Import(Pack([Row(13, ProbeState.Failed), Row(14, ProbeState.Failed)]));
        Assert.Equal(warning, Assert.Single(View(store).Series.Single().SimulatedSignals));
        Assert.Empty(Replay.At(store.Load(), DataClass.Synthetic, rows[^1].AvailableAt.AddTicks(1)).Series.Single().Incidents);
    }

    [Fact]
    public void SilenceBreaksRunAndMissingCompletionIsNotReconstructed()
    {
        var store = Store();
        var failure = ProbeState.Failed;
        store.Import(Pack([Row(0), Row(1, failure), Row(2, failure), Row(6, failure), Row(7, failure),
            Row(8, failure) with { CompletedAt = null }, Row(9, failure), Row(10, failure), Row(11, failure), Row(12)]));
        var series = View(store).Series.Single();
        var incident = Assert.Single(series.Incidents);
        Assert.Equal(Start.AddMinutes(5), incident.FirstFailure);
        Assert.Equal(Start.AddMinutes(55), incident.SustainedFailure);
        Assert.Equal(Start.AddHours(1), incident.Recovered);
        Assert.Contains(series.Gaps, g => g.Reason == "cadence_gap");
        Assert.Contains(series.Gaps, g => g.Reason == "unknown_completion");
        Assert.Equal(1200, series.Points[3].StartDeltaSeconds);
        Assert.Equal(10, series.Points.Length);
        Assert.Equal(1, series.Statistics!.Missing);
    }

    [Theory]
    [InlineData("planned", 15)]
    [InlineData("observation_gap", 25)]
    [InlineData("cadence_gap", 40)]
    [InlineData("unavailable", 25)]
    public void OnlyAPlannedWaitWithoutInterruptionPreservesTheStreak(string reason, int sustainedMinute)
    {
        var store = Store();
        var failed = ProbeState.Failed;
        var rows = new List<Observation> { Row(0, failed), Row(1, failed) };
        if (reason == "observation_gap")
            rows.Add(Observation.Create(Guid.Empty, Start.AddMinutes(7), ObservationKind.Event, "scheduler", "1",
                Profile, ProbeState.Skipped, "observation_gap"));
        int slot = reason == "cadence_gap" ? 5 : 2;
        rows.Add(Row(slot, reason == "unavailable" ? ProbeState.Unavailable : ProbeState.Skipped)
            with { Code = "fresh_not_due" });
        rows.AddRange([Row(slot + 1, failed), Row(slot + 2, failed), Row(slot + 3, failed), Row(slot + 4)]);
        store.Import(Pack(rows));
        var series = Assert.Single(View(store).Series);
        var incident = Assert.Single(series.Incidents);
        Assert.Equal(Start, incident.FirstFailure);
        Assert.Equal(Start.AddMinutes(sustainedMinute), incident.SustainedFailure);
        Assert.Equal(Start.AddMinutes((slot + 4) * 5), incident.Recovered);
        Assert.Equal(5, series.Statistics!.Failed);
        Assert.Equal(1, series.Statistics.Missing);
    }

    [Fact]
    public void ExplicitSchedulerGapBreaksConsecutiveFailures()
    {
        var marker = Observation.Create(Guid.Empty, Start.AddMinutes(7), ObservationKind.Event, "scheduler", "1",
            Profile, ProbeState.Skipped, "observation_gap");
        var store = Store();
        store.Import(Pack([Row(0, ProbeState.Failed), Row(1, ProbeState.Failed), marker, Row(2, ProbeState.Failed)]));
        var series = View(store).Series.Single();
        Assert.Null(Assert.Single(series.Incidents).SustainedFailure);
        Assert.Contains(series.Gaps, g => g.EvidenceId == marker.Id);
    }

    [Fact]
    public void BaselineIsPartitionedBySessionVersionConditionsProfileProtocolAndExperiment()
    {
        var store = Store();
        store.Import(Pack(Enumerable.Range(0, 12).Select(i => Row(i))));
        store.Import(Pack([Row(12, latency: 500) with { Version = "2" }, Row(13, latency: 500) with { Source = Channel.Xray },
            Row(14, latency: 500) with { ExperimentId = Guid.NewGuid() },
            Row(15, latency: 500) with { Profile = Profile with { Configuration = "cfg2" } }]));
        store.Import(Pack([Row(16, latency: 500)], _nodeA with { CollectionSessionId = Guid.NewGuid(), ConditionsId = "other" }));
        var series = View(store).Series;
        Assert.Equal(6, series.Length);
        Assert.All(series, s => Assert.Empty(s.SimulatedSignals));
    }

    [Theory]
    [InlineData("NodeB", 100, false, 1)]
    [InlineData("Guest", 100, true, 1)]
    [InlineData("Guest", null, true, 0)]
    public void PairingUsesIntervalsClocksAndActualNetwork(string node, int? clock, bool different, int expected)
    {
        var remote = _nodeA with { NodeId = Guid.NewGuid(), CollectionSessionId = Guid.NewGuid(), ClockErrorMs = clock,
            UnderlayId = different ? "wan-b" : "home", ProviderId = different ? "isp-b" : "isp" };
        var store = Store(remote);
        Assert.Equal(node, Trust(remote).Alias);
        store.Import(Pack([Row(0, ProbeState.Failed), Row(1)]));
        store.Import(Pack([Row(0, ProbeState.Failed) with { At = Start.AddMilliseconds(1120), CompletedAt = Start.AddSeconds(2) },
            Row(1, ProbeState.Unavailable)], remote));
        var series = View(store).Series;
        var comparison = Compare.Channels(series[0], series[1], 0);
        Assert.Equal(!different, comparison.SharedUnderlay);
        Assert.Equal(different, comparison.DifferentProvider);
        Assert.Equal(expected, comparison.FirstFailures.Length);
        Assert.Equal(expected, comparison.Measurements.Length);
        Assert.Equal(2 - expected, comparison.UnmatchedLeft.Length);
        if (clock.HasValue)
        {
            Assert.False(comparison.Measurements.Single().WithinTolerance);
            Assert.True(Compare.Channels(series[0], series[1], 320).Measurements.Single().WithinTolerance);
        }
    }

    [Theory]
    [InlineData("valid", 1)]
    [InlineData("future", 0)]
    [InlineData("unrelated", 0)]
    [InlineData("missing", 0)]
    public void NewIndependentCaseNeedsPreviouslyIssuedLinkedWarning(string variant, int hits)
    {
        var store = Store();
        var spike = Row(12, latency: 500);
        var failure = Row(14, ProbeState.Failed);
        var rows = Enumerable.Range(0, 12).Select(i => Row(i)).Append(spike).Append(Row(13)).Append(failure).ToList();
        if (variant != "missing")
            rows.Add(Observation.Create(spike.Round, variant == "future" ? failure.At : spike.AvailableAt,
                ObservationKind.Forecast, Channel.Awg, DiagnosticTracker.AlgorithmVersion, Profile, ProbeState.Healthy,
                "experimental_first_failure_warning", metrics: new() { ["horizon_minutes"] = 30 },
                evidence: new() { ["measurement_id"] = (variant == "unrelated" ? Guid.NewGuid() : spike.Id).ToString() }));
        store.Import(Pack(rows));
        var view = View(store);
        Study plan = new("demo", DiagnosticTracker.AlgorithmVersion, "synthetic-review", Start, Start,
            DataClass.Synthetic, [new("case", _nodeA.NodeId, failure.Id)]);
        var result = Validation.Evaluate(view, plan);
        Assert.Equal(hits, result.HoldoutHits);
        Assert.Equal(1 - hits, result.HoldoutMisses);
        Assert.Equal(1, Validation.Evaluate(view, plan with { HoldoutFrom = Start.AddHours(2) }).HistoricalHits);
        Assert.Throws<InvalidDataException>(() => Validation.Evaluate(view, plan with { Algorithm = "unknown" }));
        Assert.Throws<InvalidDataException>(() => Validation.Evaluate(view, plan with { Cases = [plan.Cases[0], plan.Cases[0]] }));
    }

    [Fact]
    public void SameRecordIdOnDifferentNodesIsNotADuplicateAndIndependentCasesCannotReuseHomeFailure()
    {
        var iron = _nodeA with { NodeId = Guid.NewGuid() };
        var store = Store(iron);
        var failure = Row(14, ProbeState.Failed);
        store.Import(Pack([Row(13), failure]));
        store.Import(Pack([Row(13), failure with { Code = "other" }], iron));
        Assert.Equal(4, store.Load().Entries.Count);
        var view = View(store);
        Study plan = new("demo", DiagnosticTracker.AlgorithmVersion, "synthetic-review", Start, Start,
            DataClass.Synthetic, [new("node-a", _nodeA.NodeId, failure.Id), new("node-b", iron.NodeId, failure.Id)]);
        Assert.Throws<InvalidDataException>(() => Validation.Evaluate(view, plan));
    }

    [Fact]
    public void ReceiverSeparatesRelayTransportImportAndProbeTimes()
    {
        var relay = Guid.NewGuid();
        var store = Store();
        var sent = Start.AddHours(13);
        var received = Start.AddHours(17);
        var delivery = new Specula.Multinode.Delivery(received, relay, sent);
        var receipt = store.Import(Pack([Row(1)]), delivery);
        Assert.Equal(14400, receipt.DeliverySeconds);
        Assert.Equal(delivery, Store().Load().Receipts.Single().Delivery);
        Assert.NotEqual(receipt.Capture.NodeId, relay);
        var snapshot = store.Load();
        Assert.Empty(Replay.At(snapshot, DataClass.Synthetic, received.AddHours(1), Perspective.Receiver).Series);
        var visible = Replay.At(snapshot, DataClass.Synthetic, receipt.ImportedAt.AddTicks(1), Perspective.Receiver);
        Assert.Empty(visible.Series.Single().Incidents);
        Assert.Equal(90, visible.Series.Single().Statistics!.MedianMs);
    }

    [Fact]
    public void LegacyJsonAndGzipHaveOnePayloadIdentityAndNoInventedEnd()
    {
        var row = Row(0) with { CompletedAt = null };
        var path = Pack([row]) + ".jsonl";
        string gzip = path + ".gz";
        byte[] before = File.ReadAllBytes(path);
        using (var stream = new GZipStream(File.Create(gzip), CompressionLevel.Optimal))
            stream.Write(before);
        byte[] compressed = File.ReadAllBytes(gzip);
        var first = Legacy.Inspect(path, DataClass.Synthetic);
        var second = Legacy.Inspect(gzip, DataClass.Synthetic);
        Assert.Equal(first.PayloadSha256, second.PayloadSha256);
        Assert.Equal(1, second.UnknownCompletion);
        Assert.Equal(row.Id, Assert.Single(second.RecordIds));
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal(compressed, File.ReadAllBytes(gzip));
        File.WriteAllBytes(PathFor("truncated.gz"), compressed[..^3]);
        Assert.Throws<InvalidDataException>(() => Legacy.Inspect(PathFor("truncated.gz"), DataClass.Synthetic));
    }

    [Fact]
    public void ExperimentalAndFieldSeriesAreSeparatedEvenForSameProfile()
    {
        var field = _nodeA with { DataClass = DataClass.Field };
        var lab = _nodeA with { NodeId = Guid.NewGuid(), DataClass = DataClass.Experimental };
        var store = new Archive(PathFor("store"), [Trust(field), Trust(lab)], _clock);
        store.Import(Pack([Row(0)], field));
        var experiment = Guid.NewGuid();
        store.Import(Pack([Row(0) with { ExperimentId = experiment }], lab));
        var data = store.Load();
        var a = Replay.At(data, DataClass.Field, Start.AddHours(1)).Series.Single();
        var b = Replay.At(data, DataClass.Experimental, Start.AddHours(1)).Series.Single();
        Assert.Equal(experiment, b.Key.ExperimentId);
        Assert.Throws<InvalidDataException>(() => Compare.Channels(a, b, 1000));
        Assert.Empty(View(store).Series);
    }

    [Fact]
    public void OneAbsentSlotDoesNotBecomeAThirdFailure()
    {
        var store = Store();
        store.Import(Pack([Row(1, ProbeState.Failed), Row(2, ProbeState.Failed), Row(4, ProbeState.Failed)]));
        var series = View(store).Series.Single();
        Assert.Null(Assert.Single(series.Incidents).SustainedFailure);
        Assert.Equal(3, series.Points.Length);
        Assert.True(series.Stale);
    }

    public void Dispose()
    {
        _key.Dispose();
        _other.Dispose();
        Directory.Delete(_root, true);
    }
}
