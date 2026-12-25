using System.Net;
using System.Net.Sockets;
using Specula;

namespace Specula.Tests;

public sealed class ObservatoryTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-12-01T22:00:00Z");
    private static readonly ProfileKey Profile = new("wifi", "lab", "initial");

    [Fact]
    public async Task JournalRecoversAfterTrailingDamageAndRollsOver()
    {
        using var temp = new Temporary();
        var journal = new Journal(temp.Path, 1_000_000);
        var healthy = Row(119, Channel.Working);
        var failure = Row(121, Channel.Awg, ProbeState.Failed);
        Assert.True(await journal.AppendAsync(healthy));
        string first = System.IO.Path.Combine(temp.Path, "specula-2026-12-01.jsonl");
        await File.AppendAllTextAsync(first, "{\"partial\":");
        Assert.True(await journal.AppendAsync(Row(119, Channel.Xray)));
        Assert.True(await journal.AppendAsync(failure));
        int damaged = 0;
        var rows = await HistoryTools.LoadAsync(journal, Start, Start.AddHours(3), (_, _) => damaged++);
        Assert.Equal(1, damaged);
        Assert.Equal(3, rows.Count);
        Assert.Contains(rows, row => row.Id == failure.Id);
    }

    [Fact]
    public async Task ArchivesAndProtectsPinnedAndUnpinnedDays()
    {
        using var temp = new Temporary();
        var journal = new Journal(temp.Path, 1_000_000);
        await journal.AppendAsync(Row(0, Channel.Working));
        await journal.AppendAsync(Row(1500, Channel.Working));
        journal.Pin(new(2026, 12, 1));
        await journal.MaintainAsync(new(2026, 12, 4), 1, 2, default);
        Assert.Equal(2, Directory.GetFiles(temp.Path, "*.gz").Length);
        var rows = await HistoryTools.LoadAsync(journal, Start, Start.AddDays(3));
        Assert.Equal(new[] { Start, Start.AddMinutes(1500) }, rows.Select(r => r.At));
    }

    [Fact]
    public async Task CollectorRecordsOnlyOneFreshRoundAcrossImmediateRestarts()
    {
        using var temp = new Temporary();
        var settings = new Settings();
        var journal = new Journal(temp.Path, settings.DailyLogBytes);
        var fake = new CountingAgent();
        var collector = new Collector(settings, journal, [fake]);
        await collector.RunAsync(true, null, default);
        await new Collector(settings, journal, [fake]).RunAsync(true, null, default);
        Assert.Equal(1, fake.Calls);
        var rows = await HistoryTools.LoadAsync(journal, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddSeconds(1));
        Assert.Single(rows, row => row.Code == "fresh_reserved");
        Assert.Single(rows, row => row.Kind == ObservationKind.Measurement && row.State != ProbeState.Skipped);
        var skipped = Assert.Single(rows, row => row.Code == "fresh_not_due");
        Assert.Equal(ProbeState.Skipped, skipped.State);
        Assert.Null(skipped.DurationMs);
    }

    [Theory]
    [InlineData("fresh_not_due", ProbeState.Skipped)]
    [InlineData("unconfigured", ProbeState.Unavailable)]
    public async Task EmptySlotCannotHideGapOnRestart(string code, ProbeState state)
    {
        using var temp = new Temporary();
        var settings = new Settings();
        var journal = new Journal(temp.Path, settings.DailyLogBytes);
        var now = DateTimeOffset.UtcNow;
        var before = now - ObservationParameters.For(settings).Gap - TimeSpan.FromMinutes(1);
        await journal.AppendAsync(Observation.Create(Guid.NewGuid(), before, ObservationKind.Measurement,
            Channel.Network, "1", settings.Profile, ProbeState.Healthy, "interfaces_up") with { CompletedAt = before });
        await journal.AppendAsync(Observation.Create(Guid.NewGuid(), now, ObservationKind.Measurement,
            Channel.Awg, "1", settings.Profile, state, code) with { CompletedAt = now });
        await new Collector(settings, journal, [new CountingAgent()]).RunAsync(true, null, default);
        var rows = await HistoryTools.LoadAsync(journal, before, DateTimeOffset.UtcNow.AddSeconds(1));
        var gap = Assert.Single(rows, row => row.Code == "observation_gap");
        Assert.True(gap.Metrics!["gap_seconds"] >= (now - before).TotalSeconds);
    }

    [Fact]
    public async Task VolumeThresholdDoesNotStopOrDropProbesEvenAfterRestart()
    {
        using var temp = new Temporary();
        var journal = new Journal(temp.Path, 10_000);
        var settings = new Settings { DailyLogBytes = 10_000 };
        var now = DateTimeOffset.UtcNow;
        await journal.AppendAsync(Observation.Create(Guid.Empty, now, ObservationKind.Event,
            "journal", "1", settings.Profile, ProbeState.Skipped, "daily_log_budget"));
        for (int i = 0; i < 2; i++)
            await new Collector(settings, journal, [new LargeSample()]).RunAsync(true, null, default);
        var rows = await HistoryTools.LoadAsync(journal, now.AddMinutes(-1), now.AddMinutes(1));
        Assert.DoesNotContain(rows, r => r.Code == "daily_log_threshold");
        Assert.Equal(3, Directory.GetFiles(temp.Path, "specula-*.jsonl*").Length);
        Assert.Equal(2, rows.Count(r => r.Kind == ObservationKind.Measurement &&
            r.State == ProbeState.Failed && r.Evidence!["detail"].Length == 12000 && r.CompletedAt != null));
        Assert.DoesNotContain(rows, r => r.Kind is ObservationKind.Forecast or ObservationKind.Diagnostic);
    }

    private sealed class LargeSample : IProbe
    {
        public string Id => Channel.Network;
        public Task<ProbeResult> MeasureAsync(Guid round, CancellationToken token) =>
            Task.FromResult(new ProbeResult(ProbeState.Failed, "fake", Evidence: new() { ["detail"] = new string('x', 12000) }));
    }

    [Fact]
    public async Task ArchiveRequiresExactByteMatchIncludingDamagedTail()
    {
        using var temp = new Temporary();
        var journal = new Journal(temp.Path, 10_000);
        await journal.AppendAsync(Row(1, Channel.Internet));
        string path = Assert.Single(Directory.GetFiles(temp.Path, "*.jsonl"));
        await File.AppendAllTextAsync(path, "{unfinished");
        byte[] raw = await File.ReadAllBytesAsync(path);
        await journal.MaintainAsync(new(2026, 12, 4), 1, 2, default);
        using var archive = File.OpenRead(path + ".gz");
        using var input = new MemoryStream(raw);
        await Journal.VerifyArchiveAsync(input, archive, default);
        raw[^1] ^= 1;
        archive.Position = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => Journal.VerifyArchiveAsync(input, archive, default));
    }

    [Fact]
    public async Task InterruptedRotationKeepsBothCopiesAndLateAppend()
    {
        using var temp = new Temporary();
        var journal = new Journal(temp.Path, 10_000);
        await journal.AppendAsync(Row(1, Channel.Internet));
        string path = Assert.Single(Directory.GetFiles(temp.Path, "*.jsonl"));
        byte[] raw = await File.ReadAllBytesAsync(path);
        await journal.MaintainAsync(new(2026, 12, 4), 1, 2, default);
        await File.WriteAllBytesAsync(path, raw);
        await journal.AppendAsync(Row(2, Channel.Internet));
        await journal.MaintainAsync(new(2027, 12, 4), 1, 2, default);
        Assert.True(File.Exists(path) && File.Exists(path + ".gz"));
        Assert.Equal(2, (await HistoryTools.LoadAsync(journal, Start, Start.AddDays(1))).Count);
    }

    [Fact]
    public void NormalAndMissingSamplesDoNotCreateIncidents()
    {
        var tracker = Research.Replay([Row(0, Channel.Awg), Row(0, Channel.Xray), Row(5, Channel.Awg, ProbeState.Skipped),
            Row(6, Channel.Server, ProbeState.Unavailable), Row(10, Channel.Awg), Row(10, Channel.Xray)]);
        Assert.Empty(tracker.Incidents);
    }

    [Fact]
    public void RequiresIndependentControlsToLocalizeNewFailure()
    {
        var awg = Row(5, Channel.Awg, ProbeState.Failed);
        var ssh = Row(5, Channel.Server);
        var working = Row(5, Channel.Working);
        var direct = Row(5, Channel.Internet);
        var initial = DiagnosticTracker.Localize([awg, ssh, working, direct]);
        Assert.Equal("new_flow_without_independent_controls", initial?.Code);
        var confirmed = DiagnosticTracker.Localize([awg, ssh with { Evidence = new() { ["path"] = "physical" } }, working, direct]);
        Assert.Equal("new_flow_divergence", confirmed?.Code);
        Assert.Equal("multiple_paths_failed", DiagnosticTracker.Localize([
            working with { State = ProbeState.Failed }, direct with { State = ProbeState.Failed }
        ])?.Code);
    }

    [Fact]
    public void TracksPartialStableAndRecoveredWithoutAssigningAnInventedDeviation()
    {
        var raw = new[]
        {
            Row(0, Channel.Awg), Row(5, Channel.Awg, ProbeState.Failed),
            Row(10, Channel.Awg, ProbeState.Failed), Row(15, Channel.Awg, ProbeState.Unavailable),
            Row(20, Channel.Awg, ProbeState.Failed), Row(25, Channel.Awg, ProbeState.Failed),
            Row(30, Channel.Awg, ProbeState.Failed), Row(35, Channel.Awg)
        };
        var incident = Assert.Single(Research.Replay(raw.Reverse()).Incidents);
        Assert.Equal(Start, incident.LastSuccess);
        Assert.Null(incident.FirstDeviation);
        Assert.Equal(Start.AddMinutes(5), incident.FirstFailure);
        Assert.Equal(Start.AddMinutes(30), incident.SustainedFailure);
        Assert.Equal(Start.AddMinutes(35), incident.Recovered);
    }

    [Fact]
    public void SeparatesNewProfileAndProtocol()
    {
        var tracker = new DiagnosticTracker();
        for (int i = 0; i < 12; i++) Assert.Empty(tracker.Accept(Row(i * 5, Channel.Awg)));
        var other = Row(65, Channel.Awg, latency: 600) with { Profile = Profile with { Network = "mobile" } };
        Assert.Empty(tracker.Accept(other));
        Assert.Empty(tracker.Accept(Row(65, Channel.Xray, latency: 600)));
        var warning = Assert.Single(tracker.Accept(Row(65, Channel.Awg, latency: 600)), row => row.Kind == ObservationKind.Forecast);
        Assert.Equal(12, warning.Metrics!["prior_samples"]);
        Assert.Equal(100, warning.Metrics["baseline_median_ms"]);
    }

    [Fact]
    public void ForecastScoresOnlyRecordedWarningsBeforeFirstFailure()
    {
        var tracker = new DiagnosticTracker();
        var raw = Enumerable.Range(0, 12).Select(i => Row(i * 5, Channel.Awg)).ToList();
        raw.ForEach(row => tracker.Accept(row));
        var anomaly = Row(60, Channel.Awg, latency: 580);
        var failure = Row(65, Channel.Awg, ProbeState.Failed);
        var findings = tracker.Accept(anomaly);
        raw.AddRange([anomaly, failure, Row(70, Channel.Awg), Row(120, Channel.Awg)]);
        Assert.Equal(0, Research.Score(raw, Start, Start.AddHours(4)).Warned);
        var forecast = Assert.Single(findings, row => row.Kind == ObservationKind.Forecast);
        Assert.Equal(0, Research.Score(raw.Append(forecast with { At = failure.At }), Start, Start.AddHours(4)).Warned);
        var score = Research.Score(raw.Append(forecast with { At = anomaly.At.AddMinutes(1) }), Start.AddMinutes(58), Start.AddHours(4));
        Assert.Equal(1, score.Warned);
        Assert.Equal(4, score.MedianLeadMinutes);
    }

    [Fact]
    public void FalseWarningsRequireFollowUp()
    {
        var tracker = new DiagnosticTracker();
        var samples = Enumerable.Range(0, 12).Select(i => Row(i * 5, Channel.Awg)).ToList();
        samples.ForEach(row => tracker.Accept(row));
        var slow = Row(60, Channel.Awg, latency: 510);
        samples.Add(slow);
        samples.AddRange(tracker.Accept(slow));
        var terminal = Start.AddHours(3);
        Assert.Equal(1, Research.Score(samples, Start, terminal).UnevaluableWarnings);
        samples.Add(Row(95, Channel.Awg));
        var score = Research.Score(samples, Start, terminal);
        Assert.Equal(1, score.FalseWarnings);
        Assert.Equal(1, score.FalseWarningsPerObservedDay);
    }

    [Theory]
    [InlineData(Channel.Awg, "handshake_timeout")]
    [InlineData(Channel.Xray, "proxy_no_data")]
    public void LiveFailureRequiresEvidenceOfAnIsolatedAttempt(string channel, string code)
    {
        var request = new AgentRequest(1, Guid.NewGuid(), channel, "192.0.2.10", 2, "198.51.100.4", 443, "198.51.100.4");
        var response = new AgentReply(1, request.Nonce, channel, "1", "failed", code, request.SourceAddress, 2,
            request.Destination, 443, true, true, true, null, null, 24, 0, 1,
            channel == Channel.Awg ? "udp_attempt" : "outer_tcp_connected");
        Assert.Equal(ProbeState.Failed, AgentProbe.Interpret(request, response).State);
        Assert.Equal(code, AgentProbe.Interpret(request, response).Code);
        Assert.Equal(ProbeState.Unavailable, AgentProbe.Interpret(request, response with { FreshFlow = false }).State);
        Assert.Equal(ProbeState.Unavailable, AgentProbe.Interpret(request, response with { Nonce = Guid.NewGuid() }).State);
        var good = response with { Status = "ok", Code=null, Stage="https_verified", HttpStatus=200,
            ObservedAddress = request.ExpectedAddress, ReceivedBytes = 120, HttpsMs = 100 };
        Assert.Equal(ProbeState.Healthy, AgentProbe.Interpret(request, good).State);
        Assert.Equal("unexpected_egress", AgentProbe.Interpret(request, good with { ObservedAddress = "192.0.2.45" }).Code);
        Assert.Equal(ProbeState.Unavailable, AgentProbe.Interpret(request, good with { ReceivedBytes = 0 }).State);
    }

    [Fact]
    public async Task DistinguishesAcceptedTcpFromFailedTls()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var server = Task.Run(async () =>
        {
            using var connection = await listener.AcceptTcpClientAsync(stop.Token);
            await using var stream = connection.GetStream();
            await stream.ReadExactlyAsync(new byte[5], stop.Token);
            await stream.WriteAsync("HTTP/1.1 200 OK\r\n\r\n"u8.ToArray(), stop.Token);
        }, stop.Token);
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var probe = new HttpsProbe(Channel.Working, new(new($"https://localhost:{port}"), "127.0.0.1", "127.0.0.1"));
            var result = await probe.MeasureAsync(Guid.NewGuid(), stop.Token);
            Assert.Equal(ProbeState.Failed, result.State);
            Assert.Equal("tls_failed", result.Code);
            Assert.True(result.Metrics?.ContainsKey("tcp_ms"));
            await server;
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task ExportPreservesRawRowsAndEscapesSpreadsheetFormulas()
    {
        using var temp = new Temporary();
        var journal = new Journal(temp.Path, 1_000_000);
        var row = Row(10, Channel.Working) with { Profile = Profile with { Network = "=1+2" } };
        await journal.AppendAsync(row);
        string csv = System.IO.Path.Combine(temp.Path, "result.csv");
        string jsonl = System.IO.Path.Combine(temp.Path, "result.jsonl");
        Assert.Equal(1, await HistoryTools.ExportAsync(journal, Start, Start.AddHours(1), csv));
        Assert.Contains("\"'=1+2\"", await File.ReadAllTextAsync(csv));
        Assert.Equal(1, await HistoryTools.ExportAsync(journal, Start, Start.AddHours(1), jsonl));
        Assert.Contains(row.Id.ToString(), await File.ReadAllTextAsync(jsonl));
    }

    [Fact]
    public void SettingsRequireAnExplicitBoundDirectRoute()
    {
        var settings = new Settings { Direct = new(new("https://control.example/echo"), "192.0.2.1") };
        Assert.Throws<InvalidDataException>(settings.Validate);
        var correctlyBound = settings with { Direct = new(new("https://control.example/echo"), "192.0.2.1",
            "198.51.100.5", 12, "192.168.240.3") };
        correctlyBound.Validate();
        Assert.NotEqual(new Settings().Profile.Configuration, correctlyBound.Profile.Configuration);
    }

    [Fact]
    public void SupportsOneFactorAndReturnToBaseline()
    {
        var plan = new Experiment(Guid.NewGuid(), "compare", "H01", "interval", "A", "B",
            "conditions", 30, "criteria", "max one run", true);
        Assert.Equal(new[] { "A", "B", "A" }, plan.Phases);
        Assert.Equal(plan.Id, plan.Register(Profile, Start).ExperimentId);
        Assert.Throws<InvalidDataException>((plan with { VariantB = "A" }).Validate);
    }

    private static Observation Row(int minute, string channel, ProbeState state = ProbeState.Healthy, double latency = 100) =>
        Observation.Create(Guid.NewGuid(), Start.AddMinutes(minute), ObservationKind.Measurement, channel, "test",
            Profile, state, "sample", latency, new() { ["https_ms"] = latency });

    private sealed class CountingAgent : IProbe
    {
        public string Id => Channel.Awg;
        public int Calls { get; private set; }
        public Task<ProbeResult> MeasureAsync(Guid round, CancellationToken token)
        {
            Calls++;
            return Task.FromResult(new ProbeResult(ProbeState.Healthy, "fake"));
        }
    }

    private sealed class Temporary : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("specula-tests-").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
