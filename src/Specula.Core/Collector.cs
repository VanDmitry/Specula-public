using Specula.Delivery;
using System.Diagnostics;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Specula.Tests")]

namespace Specula;

// Operation observing cancellation. No inference about packets or peer state.
internal sealed class ProbeCancellation(string phase,CancellationToken cancellation)
    : OperationCanceledException(cancellation)
{
    internal FaultTrace? Detail { get; init; }
    internal string Phase { get; }=phase;
}

public sealed class Collector(Settings settings, Journal journal, IReadOnlyList<IProbe> probes,
    TimeProvider? clock = null, RuntimeState? runtime = null)
{
    private Participation? _member;
    internal bool ReloadRequested { get; private set; }
    private ObservationParameters _parameters = ObservationParameters.For(settings);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ProfileKey _profile = settings.Profile;
    private DateTimeOffset _nextFresh = DateTimeOffset.MinValue;
    private DateOnly _budgetDay;
    private int _dailyFresh;
    private readonly SemaphoreSlim _commit = new(1, 1);
    private CollectorState? _state;
    private readonly Lock _checkpointWriter = new();
    private CollectorState? _published;
    internal Action<string, CollectorState> WriteCheckpoint { private get; init; } = Checkpoint.Save;
    internal Func<int,System.Net.IPAddress,bool> PolicyBindingAvailable { private get; init; } = BoundNetwork.IsAvailable;
    private string StatePath => Path.Combine(journal.DirectoryPath, "state", "collector.json");

    private void CheckPermission()
    {
        if (runtime is not null && settings.DnsName is not null)
            LocalObservation.Authorize(runtime, settings);
        if (runtime is not null && (_state is null || !runtime.CanCollect(_state.NodeId)))
            throw new InvalidOperationException("Сбор не разрешён.");
    }

    private void PublishCheckpoint()
    {
        lock (_checkpointWriter)
        {
            // Read after acquiring the writer so a queued tick cannot overwrite a newer round.
            var snapshot = Volatile.Read(ref _state);
            if (snapshot is null || ReferenceEquals(snapshot, _published)) return;
            WriteCheckpoint(StatePath, snapshot);
            _published = snapshot;
        }
    }

    private async Task CheckpointLoopAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Checkpoint.Seconds), _clock);
        while (await timer.WaitForNextTickAsync(token))
            PublishCheckpoint();
    }
    // Preserve the supplied provenance ID without loading experimental plans.
    private Guid? ExperimentId { get; set; }
    public event Action<Observation>? Recorded;

    public async Task RunAsync(bool once, Guid? experiment, CancellationToken token)
    {
        using var lease = journal.LockCollector();
        ExperimentId = experiment;
        var started = _clock.GetUtcNow();
        CollectorState? previous = null;
        if (runtime is not null)
        {
            var node = runtime.Identity ?? throw new InvalidDataException("Узел не зарегистрирован.");
            _member=Participation.Active(runtime);
            if (_member != null)
            {
                var policy=new PolicyFile(runtime,node.NodeId).Current();
                _parameters=_parameters with { Linked=true,ConfigVersion=policy?.Policy.Version ?? 0,UploadHours=policy?.Policy.UploadHours ?? 12 };
            }
            _state = new(node.NodeId, Guid.NewGuid(), started, Parameters: _parameters);
            CheckPermission();
            previous = Checkpoint.Load<CollectorState>(StatePath);
            if (previous is not null && previous.NodeId != node.NodeId)
                throw new InvalidDataException("Журнал принадлежит другому узлу.");
        }
        await ReloadAsync(started, previous?.LastCompletedUtc, token);
        if (previous?.NextFreshUtc is { } reserved && reserved > _nextFresh) _nextFresh = reserved;
        if (previous?.BudgetDay == _budgetDay)
        {
            _dailyFresh = Math.Max(previous.DailyFresh, _dailyFresh);
        }
        if (_state is not null)
        {
            _state = _state with
            {
                BudgetDay = _budgetDay, DailyFresh = _dailyFresh, NextFreshUtc = _nextFresh,
                BudgetExhausted = false, AnalysisWindow = null
            };
            PublishCheckpoint();
        }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var checkpoints = runtime is null ? Task.CompletedTask : CheckpointLoopAsync(lifetime.Token);
        try
        {
            await RunRoundsAsync(once, started, checkpoints, token);
        }
        finally
        {
            await lifetime.CancelAsync();
            try { await checkpoints; }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            finally { PublishCheckpoint(); }
        }
    }

    private async Task RunRoundsAsync(bool once, DateTimeOffset started, Task checkpoints, CancellationToken token)
    {
        var interval = _parameters.Control;
        var lastCompletion = _lastMeasurement ?? started;
        DateOnly? cleanedDay = null, deferred = null;
        do
        {
            if (checkpoints.IsFaulted) await checkpoints;
            if (!once && runtime != null && ObserverExit.Requested(runtime)) return;
            CheckPermission();
            var now = _clock.GetUtcNow();
            var today = DateOnly.FromDateTime(now.UtcDateTime);
            if (!journal.SpaceForRound)
            {
                if (runtime != null) runtime.SetMode("stopped");
                await SaveAsync(Observation.Create(Guid.NewGuid(), now, ObservationKind.Event, "journal", "2",
                    _profile, ProbeState.Failed, "storage_low_stop",
                    metrics: new() { ["round_reserve_bytes"] = Journal.WriteReserve }), CancellationToken.None);
                throw new IOException("Недостаточно места для раунда.");
            }
            if (cleanedDay != today || journal.RotationPending && deferred != today)
            {
                try { await journal.MaintainAsync(today, _parameters.CompressAfterDays, settings.RetentionDays, token); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    deferred = today;
                    // A locked previous segment must not prevent today's measurements.
                    await SaveAsync(Observation.Create(Guid.Empty, now, ObservationKind.Event, "journal", "1",
                        _profile, ProbeState.Unavailable, "archive_deferred",
                        evidence: new() { ["exception_type"] = ex.GetType().Name }), token);
                }
                cleanedDay = today;
            }
            if (_member != null)
            {
                await BoundaryAsync(now, token);
                if (ReloadRequested) return;
                if (_member.Clock(runtime!).Load().Evaluate(now).Expired)
                {
                    if (once) return;
                    await Task.Delay(TimeSpan.FromSeconds(5), _clock,token);
                    continue;
                }
            }
            await CommitMark(now,token);
            if (now - lastCompletion > _parameters.Gap)
                await SaveAsync(Observation.Create(Guid.Empty, now, ObservationKind.Event, "scheduler", "1",
                    _profile, ProbeState.Skipped, "observation_gap",
                    metrics: new() { ["gap_seconds"] = (now - lastCompletion).TotalSeconds }), token);
            if (_state is not null)
            {
                Volatile.Write(ref _state, _state with
                {
                    RoundStartedUtc = _clock.GetUtcNow(), NextControlUtc = null, ControlOrigin = null
                });
                PublishCheckpoint();
            }
            await RoundAsync(now, token);
            lastCompletion = _clock.GetUtcNow();
            if (_state is not null)
            {
                var completed = _clock.GetTimestamp();
                Volatile.Write(ref _state, _state with
                {
                    NextFreshUtc = _nextFresh, BudgetDay = _budgetDay, DailyFresh = _dailyFresh,
                    BudgetExhausted = false, AnalysisWindow = null,
                    ExperimentId = ExperimentId, NextControlUtc = lastCompletion + interval,
                    RoundStartedUtc = null, RoundCompletedUtc = lastCompletion,
                    ControlOrigin = !once && _clock == TimeProvider.System ? completed : null
                });
                PublishCheckpoint();
                if (!once) await WaitForControlAsync(completed, interval, token);
            }
            else if (!once) await Task.Delay(interval, _clock, token);
        } while (!once && !token.IsCancellationRequested);
    }

    private async Task CommitMark(DateTimeOffset now, CancellationToken token)
    {
        if (runtime == null || _state == null) return;
        var path = ParticipantMark.FileName(runtime);
        if (!File.Exists(path)) return;
        var mark = Checkpoint.Current<ParticipantMark>(path);
        if (mark!=null && mark.At < runtime.Consent?.AcceptedAtUtc)
        {
            File.Move(path,path+"."+mark.Id.ToString("N")+".local");
            return;
        }
        if (mark == null || mark.Node!=_state.NodeId || mark.At>now || mark.At.Offset!=TimeSpan.Zero ||
            mark.Id==Guid.Empty ||
            mark.Code is not ("interruption_noticed" or "recovery_noticed" or "marker")) return;
        await foreach (var existing in journal.ReadAsync(mark.At,mark.At.AddTicks(1),token:token))
            if (existing.Id==mark.Id) { File.Delete(path); return; }
        var record=Observation.Create(mark.Id,mark.At,ObservationKind.Event,"participant","1",_profile,
            ProbeState.Healthy,mark.Code) with { Id=mark.Id,CompletedAt=now };
        await SaveAsync(record,token);
        File.Delete(path);
    }

    private async Task BoundaryAsync(DateTimeOffset now, CancellationToken token)
    {
        var home = runtime!;
        var participant = _member!;
        if (!participant.Allowed(home)) throw new InvalidOperationException("Участие отключено.");
        var contact = participant.Clock(home).Load().Evaluate(now);
        var pauseFile=home.PathFor("paused-answer");
        if (Checkpoint.Current<Answer>(pauseFile) is { Choice:ContactChoice.Pause } paused && paused.Node==participant.Node)
        {
            await SaveAsync(Observation.Create(Guid.NewGuid(),now,ObservationKind.Event,"centre","1",_profile,
                ProbeState.Skipped,"pause") with { CompletedAt=now },token);
            File.Delete(pauseFile);
        }
        var seen = Checkpoint.Current<ContactState>(home.PathFor("contact-seen"));
        if (seen != contact)
        {
            // The first exchange after wake may confirm the read before the writer starts.
            if (contact.Pending==ContactNotice.Restored && contact.StoppedUtc!=seen?.StoppedUtc)
                await SaveAsync(Observation.Create(Guid.NewGuid(),contact.StoppedUtc!.Value,ObservationKind.Event,
                    "centre","1",_profile,ProbeState.Skipped,"stop") with { CompletedAt=now },token);
            string? status = contact.Pending switch
            {
                ContactNotice.Stopped => "stop",
                ContactNotice.Restored when seen?.Restored!=true || contact.NoticeKey!=seen.NoticeKey => "restored",
                _ => null
            };
            if (status != null)
                await SaveAsync(Observation.Create(Guid.NewGuid(),now,ObservationKind.Event,"centre","1",_profile,
                    ProbeState.Healthy,status) with { CompletedAt=now },token);
            Checkpoint.Replace(home.PathFor("contact-seen"),System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(contact,Json.Options));
        }
        try { await DeliveryCycle.SealAtBoundary(home,participant.Node,journal,now,token); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        { /* Keep the request and original bytes for the next boundary. */ }
        if (contact.Expired) return;
        var proposed=Checkpoint.Current<Proposal>(home.PathFor("proposal"));
        var file=new PolicyFile(home,participant.Node,PolicyBindingAvailable);
        if (proposed == null || proposed.Node != participant.Node ||
            proposed == Checkpoint.Current<Proposal>(home.PathFor("evaluated")) &&
            !file.RetryBinding(proposed.Config,()=>RuntimeState.ReadConfig(home.Config))) return;
        var result=file.Apply(proposed.Config,RuntimeState.ReadConfig(home.Config),now);
        if (result != ApplyResult.Unchanged)
        {
            bool accepted = result == ApplyResult.Applied;
            await SaveAsync(Observation.Create(Guid.NewGuid(),now,ObservationKind.Event,"config","1",_profile,
                accepted ? ProbeState.Healthy : ProbeState.Failed, accepted ? "applied" : "rejected",
                metrics:new(){ ["config_version"]=proposed.Config.Version }) with { CompletedAt=now },token);
            ReloadRequested = accepted;
        }
        Checkpoint.Replace(home.PathFor("evaluated"),System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(proposed,Json.Options));
    }

    private async Task WaitForControlAsync(long completed, TimeSpan interval, CancellationToken token)
    {
        // NextControlUtc is a wall-clock estimate only. Include publication in elapsed time,
        // round the delay up to whole milliseconds and recheck monotonic time on every wake.
        TimeSpan remaining;
        while ((remaining = interval - _clock.GetElapsedTime(completed)) > TimeSpan.Zero)
        {
            if (runtime != null && _clock == TimeProvider.System)
            {
                if (ObserverExit.Requested(runtime)) return;
                if (remaining > ObservationParameters.PermissionPoll) remaining = ObservationParameters.PermissionPoll;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds)), _clock, token);
        }
    }

    private DateTimeOffset? _lastMeasurement;

    private async Task ReloadAsync(DateTimeOffset now, DateTimeOffset? tail, CancellationToken token)
    {
        _nextFresh = DateTimeOffset.MinValue;
        _budgetDay = DateOnly.FromDateTime(now.UtcDateTime);
        _dailyFresh = 0;
        _lastMeasurement = null;
        DateTimeOffset midnight = new(_budgetDay.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        // A checkpoint is a lower bound, never a proof that the journal ends there.
        // On cold recovery preserve the previous gap-detection horizon. In steady state
        // read only days that may contain the last commit or an outstanding reservation.
        var from = now - ObservationParameters.ColdRecovery;
        if (tail is { } known && known > from && known <= now)
            from = new DateTimeOffset(known.UtcDateTime.Date, TimeSpan.Zero);
        if (probes.Any(p => Channel.IsFreshVpn(p.Id) && p.Available))
        {
            var reservation = now - _parameters.FreshInterval - _parameters.ProbeTimeout;
            if (reservation < from) from = reservation;
            if (midnight < from) from = midnight;
        }
        await foreach (var row in journal.ReadAsync(from, now.AddTicks(1), token: token))
        {
            if (row.At >= midnight && row is { Source: "scheduler", Code: "fresh_reserved" })
                _dailyFresh++;
            if (row is { Source: "scheduler", Code: "fresh_reserved" })
            {
                var due = row.At + _parameters.FreshInterval + _parameters.ProbeTimeout;
                if (due > _nextFresh) _nextFresh = due;
            }
            if (row.Profile == _profile && CountsForContinuity(row))
            {
                if (_lastMeasurement is null || row.AvailableAt > _lastMeasurement)
                    _lastMeasurement = row.AvailableAt;
            }
        }
    }

    private static bool CountsForContinuity(Observation row) =>
        row.Kind == ObservationKind.Measurement && row.Code is not ("unconfigured" or "fresh_not_due");

    private async Task RoundAsync(DateTimeOffset now, CancellationToken token)
    {
        DateOnly today = DateOnly.FromDateTime(now.UtcDateTime);
        if (today != _budgetDay)
        {
            _budgetDay = today;
            _dailyFresh = 0;
        }
        Guid round = Guid.NewGuid();
        List<(IProbe Probe, ProbeResult? Result)> due = [];
        foreach (var probe in probes)
        {
            if (!Channel.IsFreshVpn(probe.Id) || !probe.Available)
                due.Add((probe, null));
            else if ((probe.Id==Channel.Awg && settings.AwgBinding.HasValue ||
                      probe.Id==Channel.Xray && settings.XrayBinding.HasValue) && _member!=null &&
                !_member.Clock(runtime!).Load().Evaluate(now).AcceptsAwg(_member.JoinedUtc))
                due.Add((probe,new ProbeResult(ProbeState.Skipped,"unconfigured")));
            else if (now >= _nextFresh)
                due.Add((probe, await ReserveAsync(now, round, probe, token)));
            else
                due.Add((probe, new ProbeResult(ProbeState.Skipped, "fresh_not_due")));
        }
        // A skipped slot must not move the deadline forward on every control round.
        bool freshRound = due.Any(item => item.Result == null && Channel.IsFreshVpn(item.Probe.Id) && item.Probe.Available);
        using var limit = new SemaphoreSlim(_parameters.Parallelism, _parameters.Parallelism);
        await Task.WhenAll(due.Select(item => MeasureAsync(item.Probe, item.Result, round, limit, token)));
        if (freshRound) _nextFresh = _clock.GetUtcNow().Add(_parameters.FreshInterval);
    }

    private async Task<ProbeResult?> ReserveAsync(DateTimeOffset now, Guid round, IProbe probe, CancellationToken token)
    {
        var reservation = Observation.Create(round, now, ObservationKind.Event, "scheduler", "1", _profile,
            ProbeState.Healthy, "fresh_reserved", evidence: new() { ["channel"] = probe.Id }, experimentId: ExperimentId);
        await SaveAsync(reservation, token);
        _dailyFresh++;
        return null;
    }

    private async Task MeasureAsync(IProbe probe, ProbeResult? predetermined, Guid round,
        SemaphoreSlim limit, CancellationToken token)
    {
        await limit.WaitAsync(token);
        var at = _clock.GetUtcNow();
        Guid? experiment = ExperimentId;
        var stamp = Stopwatch.GetTimestamp();
        try
        {
            CheckPermission();
            token.ThrowIfCancellationRequested();
            if (_member!=null && (!_member.Allowed(runtime!) || _member.Clock(runtime!).Load().Evaluate(at).Expired)) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(_parameters.ProbeTimeout);
            ProbeResult result;
            try { result = predetermined ?? await probe.MeasureAsync(round, timeout.Token); }
            catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
            {
                result = new(ProbeState.Unavailable, "probe_timeout_unclassified",
                    Evidence:ex is ProbeCancellation stopped ? new(){["timeout_phase"]=stopped.Phase} : null)
                    {LocalFault=ex is ProbeCancellation p ? p.Detail ?? new(p.Phase,Reason:"timeout") : null};
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException
                or System.ComponentModel.Win32Exception or System.Net.Sockets.SocketException)
            {
                result = new(ProbeState.Unavailable, "probe_error", Evidence: new() { ["exception_type"] = ex.GetType().Name })
                    {LocalFault=FaultTrace.Capture("probe",ex)};
            }
            var trace=result.LocalFault;
            if(Channel.IsFreshVpn(probe.Id) && result.Code=="http_status" &&
                result.LocalHttpStatus is >=100 and <=599)
                trace=(trace??new FaultTrace("http")) with {HttpStatus=result.LocalHttpStatus};
            double? duration = !probe.Available || result.State == ProbeState.Skipped ||
                result.Code is "interface_mismatch" or "ssh_known_hosts_missing"
                ? null : Stopwatch.GetElapsedTime(stamp).TotalMilliseconds;
            var row = Observation.Create(round, at, ObservationKind.Measurement, probe.Id, probe.Version, _profile,
                result.State, result.Code, duration, result.Metrics, result.Evidence, experiment)
                with { CompletedAt = _clock.GetUtcNow(), Pair = result.Pair, Trace=trace };
            if (row.Pair != null || row.Code == "ssh_pair_v1") PairedMeasurement.Validate(row);
            // Commit the finished probe even if another probe stalls or cancellation arrives.
            await _commit.WaitAsync(CancellationToken.None);
            try
            {
                await SaveAsync(row, CancellationToken.None, result.XrayPhase,result.LocalHttpStatus,result.RetryProof);
                if (_state is not null && CountsForContinuity(row))
                    Volatile.Write(ref _state, _state with { LastCompletedUtc = row.CompletedAt, LastId = row.Id });
            }
            finally { _commit.Release(); }
        }
        finally { limit.Release(); }
    }

    private async Task SaveAsync(Observation row, CancellationToken token, XrayPhase? xray = null,
        int? status = null, string? retryProof = null)
    {
        if(row is not {State:ProbeState.Failed,Code:"http_status"} || status is not (>=300 and <=599))status=null;
        Dictionary<string,double>? localTiming=null;
        if (row.Metrics is { } metrics && metrics.Keys.Any(AwgTiming.Key))
        {
            var contact=_member?.Clock(runtime!).Load();
            bool valid=AwgTiming.Valid(row);
            if(valid && status!=null && _state!=null)localTiming=metrics;
            bool timing=valid && contact?.AcceptsAwgTiming(_member!.JoinedUtc)==true;
            bool handshake=timing && contact!.AcceptsAwgHandshake(_member!.JoinedUtc);
            if(!timing || !handshake && metrics.ContainsKey(AwgTiming.Handshake))
            {
                if(valid && _state!=null)localTiming=metrics;
                row=row with { Metrics=metrics.Where(p=>!AwgTiming.Key(p.Key) ||
                    timing && p.Key!=AwgTiming.Handshake).ToDictionary() };
            }
        }
        if (_state is { } session)
        {
            var evidence = row.Evidence is null ? new Dictionary<string, string>() : new(row.Evidence);
            // Legacy receivers reject an entire segment for one unknown evidence key.
            if (evidence.ContainsKey("ssh_reason") && _member!=null &&
                !_member.Clock(runtime!).Load().AcceptsSshDetails(_member.JoinedUtc))
                evidence.Remove("ssh_reason");
            if (evidence.ContainsKey("timeout_phase") && _member!=null &&
                !_member.Clock(runtime!).Load().AcceptsTimeoutPhase(_member.JoinedUtc))
                evidence.Remove("timeout_phase");
            evidence["configVersion"] = _parameters.ConfigVersion.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (row.Kind == ObservationKind.Measurement && row.Code != "unconfigured")
            {
                if (row.Source == Channel.Network && settings.DnsName!=null) evidence["dns_target"]=settings.DnsName;
                if (row.Source == Channel.Server && row.Pair == null && settings.Ssh is { } ssh)
                {
                    evidence["target"]=ssh.HostKeyAlias ?? ssh.Host;
                    evidence["port"]=ssh.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    if (System.Net.IPAddress.TryParse(ssh.Host,out var ip)) evidence["target_ip"]=ip.ToString();
                }
                var web = row.Source switch { Channel.Internet=>settings.Direct,Channel.Working=>settings.Working,_=>null };
                if (web != null)
                {
                    evidence["target"]=web.Url.IdnHost;
                    evidence["port"]=web.Url.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    if (web.ConnectAddress != null) evidence["target_ip"]=System.Net.IPAddress.Parse(web.ConnectAddress).ToString();
                }
            }
            evidence["nodeId"] = session.NodeId.ToString();
            evidence["collectionSessionId"] = session.CollectionSessionId.ToString();
            row = row with { Evidence = evidence, CompletedAt = row.CompletedAt ?? row.At };
        }
        await journal.AppendAsync(row, token);
        if(localTiming!=null && journal.SpaceForRound)
            LocalPhaseTiming.Append(journal.DirectoryPath,row,localTiming,status);
        if(xray!=null && _state!=null && journal.SpaceForRound)
            LocalPhaseTiming.AppendXray(journal.DirectoryPath,row,xray,status);
        if (retryProof != null && _state != null)
            LocalAwgRetry.Append(journal, row, retryProof, _clock);
        if(row.Trace is {} detail) LocalFaults.Append(journal,row,detail);
        Recorded?.Invoke(row);
    }
}
