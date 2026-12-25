namespace Specula.Tests;

public sealed class C1RuntimeTests : IDisposable
{
    private sealed record LegacyPhase(Experiment? Plan, int Phase, DateTimeOffset StartedUtc);
    private readonly RuntimeState _runtime = new(Directory.CreateTempSubdirectory("specula-c1-").FullName);
    private Journal Log => new(_runtime.JournalPath, 500_000);
    public void Dispose() => Directory.Delete(_runtime.Root, true);

    [Fact]
    public void HangRequiresConfirmationAndResumeRestartsGrace()
    {
        var settings = new Settings();
        var now = DateTimeOffset.UtcNow;
        var health = new Freshness(settings, now);
        var row = Observation.Create(Guid.NewGuid(), now, ObservationKind.Measurement, Channel.Network,
            "test", settings.Profile, ProbeState.Healthy, "synthetic");
        health.Record(row, now);
        Assert.Equal(Health.Starting, health.Evaluate(now));
        health.Record(row with { CompletedAt = now }, now);
        Assert.Equal(Health.Current, health.Evaluate(now));
        Assert.Equal(Health.Suspect, health.Evaluate(now.AddSeconds(571)));
        Assert.Equal(Health.Suspect, health.Evaluate(now.AddSeconds(600)));
        health.Resume(now.AddHours(1));
        Assert.Equal(Health.Starting, health.Evaluate(now.AddHours(1)));
        Assert.Equal(Health.Suspect, health.Evaluate(now.AddHours(2)));
        Assert.Equal(Health.Stalled, health.Evaluate(now.AddHours(2).AddSeconds(30)));
    }

    [Fact]
    public void UnavailableSshIsAnAttemptAndBudgetIsNotAHang()
    {
        var settings = new Settings { Ssh = new("test", "test", "test") };
        var now = DateTimeOffset.UtcNow;
        var health = new Freshness(settings, now);
        var row = Observation.Create(Guid.NewGuid(), now, ObservationKind.Measurement, Channel.Network,
            "test", settings.Profile, ProbeState.Healthy, "synthetic") with { CompletedAt = now };
        health.Record(row, now);
        Assert.Equal(Health.Starting, health.Evaluate(now));
        health.Record(row with { Source = Channel.Server, State = ProbeState.Unavailable, Code = "ssh_unavailable" }, now);
        Assert.Equal(Health.Current, health.Evaluate(now));
        health.Record(row with { Source = "journal", Kind = ObservationKind.Event, Code = "daily_log_budget" }, now);
        Assert.Equal(Health.Budget, health.Evaluate(now));
    }

    [Fact]
    public void DamagedDecisionCannotRestoreEarlierAcceptance()
    {
        Guid id = _runtime.Initialize();
        Assert.False(_runtime.CanCollect(id));
        _runtime.Decide(id, "declined");
        Assert.False(_runtime.CanCollect(id));
        Assert.Throws<InvalidOperationException>(() => _runtime.SetMode("running"));
        _runtime.Decide(id, "accepted");
        Assert.True(_runtime.CanCollect(id));
        Assert.False(_runtime.CanCollect(Guid.NewGuid()));
        var accepted = _runtime.Consent!;
        Assert.False(RuntimeState.Permitted(accepted with { TermsVersion = "earlier" }, id, DateTimeOffset.UtcNow));
        Assert.False(RuntimeState.Permitted(accepted with { AcceptedAtUtc = DateTimeOffset.UtcNow.AddDays(1) }, id, DateTimeOffset.UtcNow));
        _runtime.SetMode("paused");
        Assert.False(_runtime.CanCollect(id));
        _runtime.SetMode("running");
        _runtime.Decide(id, "withdrawn");
        Assert.False(_runtime.CanCollect(id));
        File.WriteAllText(_runtime.ConsentPath, "{");
        Assert.Throws<InvalidOperationException>(() => _runtime.SetMode("running"));
        Assert.False(_runtime.CanTransmit);
    }

    [Fact]
    public void ValidHistorySurvivesCorruptHeadAndAnotherWrite()
    {
        var id = _runtime.Initialize();
        File.WriteAllText(_runtime.PathFor("node"), "bad");
        Assert.Equal(id, _runtime.Initialize());
        string file = _runtime.PathFor("phase");
        for (int i = 0; i < 4; i++) Checkpoint.Save(file, new LegacyPhase(null, i, DateTimeOffset.UtcNow));
        File.WriteAllText(file, File.ReadAllText(file).Replace("\"phase\":3", "\"phase\":9"));
        Assert.Equal(2, Checkpoint.Load<LegacyPhase>(file)!.Phase);
        Checkpoint.Save(file, new LegacyPhase(null, 4, DateTimeOffset.UtcNow));
        File.WriteAllText(file, "bad");
        File.WriteAllText(file + ".1", "bad");
        Assert.Equal(1, Checkpoint.Load<LegacyPhase>(file)!.Phase);
        RuntimeState.SaveConfig(_runtime.Config, new() { Network = "тест" });
        RuntimeState.SaveConfig(_runtime.Config, new() { Network = "второй" });
        File.WriteAllText(_runtime.Config, "{");
        Assert.Equal("тест", RuntimeState.ReadConfig(_runtime.Config).Network);
    }

    private sealed record QueueCursor(Guid NodeId, long Confirmed, Guid[] Pending);
    private sealed record AnalysisCursor(Guid LastId, int Count, double Sum);

    [Fact]
    public void SyntheticQueueAndAnalysisCheckpointsAreIndependent()
    {
        Guid node = _runtime.Initialize();
        var queue = Path.Combine(_runtime.Root, "exchange", "cursor.json");
        var analysis = _runtime.PathFor("analysis");
        Guid id = Guid.NewGuid();
        Checkpoint.Save(queue, new QueueCursor(node, 21, [id]));
        Checkpoint.Save(analysis, new AnalysisCursor(id, 4, 17.5));
        Checkpoint.Save(queue, new QueueCursor(node, 22, []));
        File.WriteAllText(queue, "{");
        var restored = Checkpoint.Load<QueueCursor>(queue)!;
        Assert.Equal(21, restored.Confirmed);
        Assert.Equal(id, Assert.Single(restored.Pending));
        Assert.Equal(new AnalysisCursor(id, 4, 17.5), Checkpoint.Load<AnalysisCursor>(analysis));
        Assert.False(_runtime.CanTransmit);
    }

    [Fact]
    public void FirstProfileIsRecoverableAndContainsNoActiveTargets()
    {
        _runtime.Initialize();
        _runtime.EnsureProfile();
        File.WriteAllText(_runtime.Config, "{");
        var config = RuntimeState.ReadConfig(_runtime.Config);
        Assert.Equal(Channel.Network, Assert.Single(RuntimePaths.CreateProbes(config), p => p.Available).Id);
        string bom = Path.Combine(_runtime.Root, "input.json");
        File.WriteAllText(bom, "{\"network\":\"sample\"}", new System.Text.UTF8Encoding(true));
        Assert.Equal("sample", RuntimeState.ReadConfig(bom).Network);
    }

    private sealed class TestProbe(string source, bool block = false) : IProbe
    {
        public string Id => source;
        public int Calls;
        public async Task<ProbeResult> MeasureAsync(Guid round, CancellationToken token)
        {
            Calls++;
            if (block) await Task.Delay(Timeout.Infinite, token);
            return new(ProbeState.Healthy, "synthetic");
        }
    }

    [Fact]
    public async Task CompletedResultIsDurableBeforeBlockedPeerAndReservationSurvives()
    {
        _runtime.Decide(_runtime.Initialize(), "accepted");
        using var cancellation = new CancellationTokenSource();
        var blocked = new TestProbe(Channel.Awg, true);
        var fast = new TestProbe(Channel.Network);
        var collector = new Collector(new(), Log, [blocked, fast], runtime: _runtime);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        collector.Recorded += row => { if (row.Source == Channel.Network) ready.TrySetResult(); };
        var running = collector.RunAsync(true, null, cancellation.Token);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.False(running.IsCompleted);
        var rows = await ReadRows();
        Assert.Single(rows);
        Assert.Throws<IOException>(() => Log.LockCollector());
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        await new Collector(new(), Log, [blocked, fast], runtime: _runtime).RunAsync(true, null, default);
        Assert.Equal(1, blocked.Calls);
        var recovered = await ReadRows();
        Assert.Equal(3, recovered.Count);
        Assert.Equal(Channel.Awg, Assert.Single(recovered, r => r.Code == "fresh_not_due").Source);
        Assert.Equal(2, recovered.Select(row => row.Evidence!["collectionSessionId"]).Distinct().Count());
        Assert.Single(recovered.Select(row => row.Evidence!["nodeId"]).Distinct());
    }

    private async Task<List<Observation>> ReadRows() =>
        (await HistoryTools.LoadAsync(Log, DateTimeOffset.UtcNow.AddMinutes(-2), DateTimeOffset.UtcNow.AddSeconds(1)))
        .Where(r => r.Kind == ObservationKind.Measurement).ToList();

    [Fact]
    public async Task RestartIgnoresLegacyPhaseAndRejectsCollectionAfterWithdrawal()
    {
        var id = _runtime.Initialize();
        _runtime.Decide(id, "accepted");
        var plan = new Experiment(Guid.NewGuid(), "цель", "гипотеза", "параметр", "A", "B", "начало", 30, "успех", "лимит", true);
        var phase = _runtime.PathFor("phase");
        Checkpoint.Save(phase, new LegacyPhase(plan, 1, DateTimeOffset.UtcNow));
        byte[] before = File.ReadAllBytes(phase);
        var probe = new TestProbe(Channel.Network);
        await new Collector(new(), Log, [probe], runtime: _runtime).RunAsync(true, null, default);
        Assert.Null(Assert.Single(await ReadRows()).ExperimentId);
        Assert.Equal(before, File.ReadAllBytes(phase));
        _runtime.Decide(id, "withdrawn");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new Collector(new(), Log, [probe], runtime: _runtime).RunAsync(true, null, default));
        Assert.Equal(1, probe.Calls);
    }
}
