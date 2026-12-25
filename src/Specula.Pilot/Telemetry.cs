using System;
using System.Collections.Generic;
using System.Linq;
using Specula.Delivery;
using Channel = global::Specula.Channel;

namespace Specula.UiLab;

public enum ReadingState { Normal, Anomaly, Failed, Measuring, Recovered, NoData, Stale, Skipped, Disabled }
public sealed record Reading(ReadingState State, double? Value, DateTimeOffset? MeasuredAt, string Detail,
    bool SourceUnavailable = false)
{
    internal string ExtraDetail {get;init;}="";
    internal string Explanation=>ExtraDetail.Length==0?Detail:Detail+"\n"+ExtraDetail;
    internal double? DurationMs { get; init; }
    internal DateTimeOffset? Started { get; init; }
    internal DateTimeOffset? Completed { get; init; }
    internal bool Scheduled { get; init; }
    internal bool LocalConnectDenied { get; init; }
    internal IReadOnlyDictionary<string,double>? Metrics { get; init; }
}
public sealed record Sample(DateTimeOffset At, Reading[] Readings)
{
    internal bool StartsSession { get; init; }
    internal bool Incomplete { get; init; }
}
public sealed record Marker(int Index, string Title);
public sealed record Scene(string Title, string Facts, string Diagnosis, string Warning, Sample[] Samples, Marker[] Events)
{
    public override string ToString() => Title;
}

internal enum ReadingFreshness { NeverMeasured, Fresh, Stale }
internal sealed record PrecisionReading(Reading Display, Reading? SlotObservation, Reading? LastCompleted,
    ReadingFreshness Freshness)
{
    public bool HasCurrentResult => Freshness == ReadingFreshness.Fresh && SlotObservation is { } r && IsCompleted(r);
    internal static bool IsCompleted(Reading r) => !r.SourceUnavailable && r.State is
        ReadingState.Normal or ReadingState.Anomaly or ReadingState.Failed or ReadingState.Recovered;
}

// Overview only. Counts refer to actual probes, never to the carried colour.
internal readonly record struct LampStability(int Success,int Failed,int Uncertain,
    DateTimeOffset WindowEnd,DateTimeOffset CoveredFrom,bool Gaps=false)
{
    internal const int Minimum=5;
    internal bool Suppressed {get;init;}
    internal int Defined=>Success+Failed;
    internal int? Level=>Suppressed || Defined<Minimum?null:Success==Defined?6:
        100L*Success>=95L*Defined?5:100L*Success>=85L*Defined?4:
        100L*Success>=70L*Defined?3:100L*Success>=50L*Defined?2:1;
}

internal sealed partial class PrecisionSeries
{
    private static readonly string[] Sources =
        [Channel.Network, Channel.Internet, Channel.Server, Channel.Working, Channel.Awg, Channel.Xray];
    private static readonly Reading Missing = new(ReadingState.NoData, null, null, "Нет измерения.");
    private static readonly ObservationParameters PreviewScale = ObservationParameters.For(new Settings());
    internal ObservationParameters? Parameters { get; }
    internal DateTimeOffset? ConfirmedRound { get; private init; }
    // Presentation only. Preserve the journal slot and every graph/analysis input.
    internal readonly record struct Planned(Reading? Source,int Minutes=0,string? Reason=null);
    readonly DateTimeOffset[] ends;
    readonly bool[] applicable;
    readonly Round[] lampRounds;
    readonly int hidden;
    readonly DateTimeOffset observedAt;
    readonly bool historical;
    internal bool Expired(int slot,int lane,bool archive,DateTimeOffset? tick)=>
        !archive && !historical && slot==Scene.Samples.Length-1 &&
        Latest(slot,lane).SlotObservation is {MeasuredAt:{} at} r && PrecisionReading.IsCompleted(r) &&
        (tick??observedAt)-at>(Parameters??PreviewScale).CoverageWindow;
    DateTimeOffset? confirmedFresh;

    internal Planned? Waiting(int slot,int lane,bool archive,DateTimeOffset? tick=null)
    {
        if(lane is not (4 or 5) || Latest(slot,lane).SlotObservation is not {Scheduled:true}) return null;
        static Planned Unknown(string reason)=>new(null,Reason:reason);
        if(Parameters is not { } p || p.Control<=TimeSpan.Zero || p.FreshInterval<=TimeSpan.Zero)
            return Unknown("Не подтверждено расписание сеанса.");
        if(!(lane==4?p.Awg:p.Xray))return Unknown("Канал не включён в текущий профиль.");
        bool live=!archive && !historical && slot==Scene.Samples.Length-1;
        int selected=slot+hidden;
        var reference=live?tick??observedAt:ends[selected];
        for(int i=selected;i>=0;i--)
        {
            if(lampRounds[i].Incomplete)return Unknown("Незавершённый раунд.");
            if(LampRow(i,lane) is not { } row)return Unknown("Нет записи канала в раунде.");
            if(!applicable[i])return Unknown("Профиль или версия настроек не совпадает.");
            if(row.Scheduled)
            {
                if(row.Completed==null)return Unknown("Ожидание не подтверждено завершённой записью.");
                if(i==0 || lampRounds[i].Scope!=lampRounds[i-1].Scope)return Unknown("Нет предыдущей пробы в этом сеансе.");
                var gap=lampRounds[i].At-ends[i-1];
                if(gap<=TimeSpan.Zero || gap<p.Control-ObservationParameters.PermissionPoll || gap>p.PlotGap)
                    return Unknown("Разрыв между раундами или изменение расписания.");
                continue;
            }
            // Never search beyond an inconclusive, denied, skipped or disabled probe.
            if(!PrecisionReading.IsCompleted(row) || row.LocalConnectDenied) return new Planned(row);
            // Collector starts the fresh interval after ALL probes finish. A check
            // becomes due only at a subsequent round start, not mid-interval.
            var elapsed=lampRounds[selected].At-ends[i];
            if(live && confirmedFresh is {} due && (due-ends[i]-p.FreshInterval).Duration()>p.ProbeTimeout)
                return Unknown("Срок следующей пробы не соответствует расписанию.");
            if(elapsed>=p.FreshInterval || live && confirmedFresh is {} next && lampRounds[selected].At>=next ||
                live && reference-ends[selected]>p.Control+p.ProbeTimeout)
                return new Planned(new Reading(ReadingState.Stale,null,null,"Срок действия предыдущей пробы истёк."));
            return new Planned(row,(int)Math.Max(0,(reference-row.MeasuredAt!.Value).TotalMinutes));
        }
        return new Planned(null);
    }

    Reading? LampRow(int i,int lane)
    {
        if(i>=hidden)return Latest(i-hidden,lane).SlotObservation;
        var matches=lampRounds[i].Rows.Where(r=>r.Source==Sources[lane]).Take(2).ToArray();
        return matches is [var row] && Project(row,observedAt) is {} source
            ?source with {Completed=row.CompletedAt,Started=row.At}:null;
    }

    internal LampStability Stability(int slot,int lane,bool archive,DateTimeOffset? tick)
    {
        if(lampRounds.Length==0)return default;
        int at=slot+hidden;
        var selected=lampRounds[at];
        var wait=Waiting(slot,lane,archive,tick);
        var readingAtEnd=wait?.Source??LampRow(at,lane);
        // Freeze the estimate at this channel's actual completion, not the
        // latest timestamp of another lane or a repaint's wall clock.
        var end=readingAtEnd?.MeasuredAt??ends[at];
        var start=end-DateTimeOffset.MinValue>TimeSpan.FromHours(1)?end.AddHours(-1):DateTimeOffset.MinValue;
        var covered=end;
        int ok=0,bad=0,unknown=0;
        bool gaps=false;
        if(selected.Scope?.Session==null || selected.Revision==null ||
            selected.Scope==lampRounds[^1].Scope && Parameters!=null && !applicable[at])
            return new LampStability(0,0,0,end,end,true){Suppressed=true};
        for(int i=at;i>=0;i--)
        {
            var round=lampRounds[i];
            if(round.Scope!=selected.Scope || round.Revision!=selected.Revision)break;
            if(round.At>end)continue;
            if(ends[i]<=start)
            {
                if(i<at && lampRounds[i+1].At-ends[i]<=plotGap)covered=start;
                continue;
            }
            if(i<at && lampRounds[i+1].At-ends[i]>plotGap)gaps=true;
            if(round.Incomplete)gaps=true;
            covered=round.At<start?start:round.At;
            var rows=round.Rows.Where(r=>r.Source==Sources[lane]).Take(2).ToArray();
            if(rows is not [var raw]) {gaps=true;continue;}
            if(raw.AvailableAt<=start || raw.AvailableAt>end)continue;
            var reading=LampRow(i,lane);
            if(reading is {State:ReadingState.Skipped or ReadingState.Disabled})continue;
            if(reading==null || !PrecisionReading.IsCompleted(reading) || reading.LocalConnectDenied)
            {
                unknown++;
                continue;
            }
            if(raw.State==ProbeState.Failed && reading.State==ReadingState.Failed)bad++;
            else if(raw.State==ProbeState.Healthy && (reading.State is ReadingState.Normal or ReadingState.Recovered ||
                reading.State==ReadingState.Anomaly && raw.Source==Channel.Network &&
                raw.Metrics?.GetValueOrDefault("interfaces_up") is >0 and <double.PositiveInfinity))ok++;
            else unknown++;
        }
        return new(ok,bad,unknown,end,covered,gaps);
    }

    private readonly TimeSpan plotGap;
    private readonly PrecisionReading[][] timeline;
    public Scene Scene { get; }
    public PrecisionReading Latest(int slot, int lane) => timeline[slot][lane];
    public bool HasRecord(int slot, int lane) => Latest(slot, lane).SlotObservation != null;
    public int Cadence(int lane) => 1;

    // Round IDs do not form a sequence. Also break a line across a missed control interval.
    internal bool Connect(int earlier, int slot) =>
        earlier >= 0 && slot == earlier + 1 && slot < Scene.Samples.Length &&
        !Scene.Samples[slot].StartsSession && Scene.Samples[slot].At > Scene.Samples[earlier].At &&
        Scene.Samples[slot].At - Scene.Samples[earlier].At <= plotGap;

    // Match evidence in memory only. Do not copy route identifiers to tooltips or settings.
    static readonly string[] PathKeys=["path","interface_index","socket_interface","agent_version",
        "target","target_ip","remote_ip","port","address_source"];
    static bool Comparable(Observation a,Observation b)
    {
        if(a.Version!=b.Version || (a.Pair!=null)!=(b.Pair!=null))return false;
        foreach(string key in PathKeys)
            if(a.Evidence?.GetValueOrDefault(key)!=b.Evidence?.GetValueOrDefault(key))return false;
        return true;
    }
    static Observation? UniqueRow(Round round,int lane)
    {
        Observation? match=null;
        foreach(var row in round.Rows)if(row.Source==Sources[lane]){
            if(match!=null)return null;
            match=row;
        }
        return match;
    }

    internal bool ConnectMeasured(int earlier,int slot,int lane)
    {
        if(earlier<0 || slot<=earlier || slot>=Scene.Samples.Length || Scene.Samples[earlier].Incomplete ||
            Scene.Samples[slot].Incomplete || lampRounds[earlier+hidden].Revision!=lampRounds[slot+hidden].Revision)return false;
        if(lane!=0 && (UniqueRow(lampRounds[earlier+hidden],lane) is not {} a ||
            UniqueRow(lampRounds[slot+hidden],lane) is not {} b || !Comparable(a,b)))return false;
        if(lane is not (4 or 5))return Connect(earlier,slot);
        for(int i=earlier;i<=slot;i++) {
            if(Scene.Samples[i].Incomplete || lampRounds[i+hidden].Revision!=lampRounds[slot+hidden].Revision ||
                i>earlier && !Connect(i-1,i))return false;
            var r=Latest(i,lane).SlotObservation;
            if(i==earlier || i==slot) {
                if(r is not {State:ReadingState.Normal or ReadingState.Anomaly or ReadingState.Recovered,
                    SourceUnavailable:false,LocalConnectDenied:false})return false;
            } else if(r is not {State:ReadingState.Skipped,Scheduled:true,LocalConnectDenied:false})return false;
        }
        return true;
    }

    private sealed record Scope(ProfileKey Profile, Guid? Node, Guid? Session, Guid? Experiment);
    private sealed record Round(DateTimeOffset At, Scope? Scope, Observation[] Rows, bool Incomplete)
    {
        internal readonly string? Revision=Rows.Select(r=>r.Evidence?.GetValueOrDefault("configVersion")??"0")
            .Distinct().Take(2).ToArray() is [var version]?version:null;
    }
    internal bool LatestIncomplete => Scene.Samples[^1].Incomplete;

    internal static bool Synthetic(Observation row) =>
        row.Profile?.Configuration == "synthetic" || row.Code is "synthetic_sample" or "synthetic_job" ||
        row.Version?.StartsWith("synthetic", StringComparison.OrdinalIgnoreCase) == true ||
        row.Evidence?.GetValueOrDefault("origin") == "simulation";

    internal static bool IncompleteMarker(Observation row) =>
        row.Kind == ObservationKind.Event && row.Code == "fin01_incomplete";

    private static Scope? Context(Observation row)
    {
        if (row.Profile == null || string.IsNullOrWhiteSpace(row.Profile.Network) ||
            string.IsNullOrWhiteSpace(row.Profile.Server) || string.IsNullOrWhiteSpace(row.Profile.Configuration))
            return null;
        var evidence = row.Evidence;
        if (evidence == null || !evidence.ContainsKey("nodeId") && !evidence.ContainsKey("collectionSessionId"))
            return new(row.Profile, null, null, row.ExperimentId); // Legacy journal, never joined to a named session.
        return Guid.TryParse(evidence.GetValueOrDefault("nodeId"), out var node) && node != Guid.Empty &&
            Guid.TryParse(evidence.GetValueOrDefault("collectionSessionId"), out var session) && session != Guid.Empty
            ? new(row.Profile, node, session, row.ExperimentId) : null;
    }

    private static bool SameMap<T>(Dictionary<string,T>? a, Dictionary<string,T>? b) =>
        a == b || a != null && b != null && a.Count == b.Count &&
        a.All(p => b.TryGetValue(p.Key, out var value) && EqualityComparer<T>.Default.Equals(value, p.Value));

    private static bool Equivalent(Observation a, Observation b) =>
        (a with { Evidence = null, Metrics = null, Pair=null }) == (b with { Evidence = null, Metrics = null, Pair=null })
        && (a.Pair==b.Pair || a.Pair!=null && b.Pair!=null &&
            System.Text.Json.JsonSerializer.Serialize(a.Pair,Json.Options)==System.Text.Json.JsonSerializer.Serialize(b.Pair,Json.Options))
        && SameMap(a.Evidence, b.Evidence) && SameMap(a.Metrics, b.Metrics);

    static Round[] ProjectRounds(IEnumerable<Observation> rows,DateTimeOffset now)
    {
        var candidates = rows.Where(r => r is { Schema: 1 } && r.Round != Guid.Empty).ToArray();
        // A substitute can share a round with ordinary-looking control records.
        var excluded = candidates.Where(Synthetic).Select(r => r.Round).ToHashSet();
        var input = candidates.Where(r => !excluded.Contains(r.Round) && r.At > DateTimeOffset.MinValue &&
            r.At <= now && (r.Kind == ObservationKind.Measurement && Sources.Contains(r.Source) ||
                IncompleteMarker(r))).ToArray();
        // Keep the slot even when all its readings conflict. Never silently reuse an older round.
        var conflicts = input.GroupBy(x => x.Id).Where(g => g.Key == Guid.Empty ||
            g.Skip(1).Any(x => !Equivalent(g.First(), x))).Select(g => g.Key).ToHashSet();
        return input.GroupBy(r => r.Round).Select(group =>
        {
            var facts = group.Where(r => r.Kind == ObservationKind.Measurement).ToArray();
            var basis = facts.Length == 0 ? group.AsEnumerable() : facts;
            var contexts = basis.Select(Context).Distinct().Take(2).ToArray();
            return new Round(basis.Min(r => r.At), contexts.Length == 1 ? contexts[0] : null,
                facts.GroupBy(x => x.Source).Where(g => !g.Any(x => conflicts.Contains(x.Id)))
                    .SelectMany(g => g.DistinctBy(x => x.Id)).ToArray(), group.Any(IncompleteMarker));
        }).OrderByDescending(r => r.At).ToArray();
    }

    internal static PrecisionSeries FromObservations(IEnumerable<global::Specula.Observation> rows, DateTimeOffset now,
        CollectorState? snapshot = null, bool history = false,IReadOnlyList<Observation>? lampHistory=null,bool archiveTail=false)
    {
        var rounds=ProjectRounds(rows,now);
        var scope = rounds.FirstOrDefault()?.Scope;
        if (scope == null || rounds.TakeWhile(r => r.At == rounds[0].At).Any(r => r.Scope != scope))
            return new([], now, null);
        var effective = snapshot != null && snapshot.NodeId == scope.Node &&
            snapshot.CollectionSessionId == scope.Session ? snapshot.Parameters : null;
        // A restart changes the collection session, not the history of this node.
        // Anchor to the newest valid slot, including when opening an old archive.
        var window = history ? rounds.Where(r=>r.Scope is {} s && s.Node==scope.Node &&
                s.Experiment==scope.Experiment && s.Profile.Network==scope.Profile.Network &&
                s.Profile.Server==scope.Profile.Server).Reverse().ToArray()
            : rounds.TakeWhile(r => rounds[0].At-r.At <= TimeSpan.FromHours(2)
                && r.Scope is { } s && s.Node == scope.Node && s.Profile == scope.Profile
                && s.Experiment == scope.Experiment)
            .Take(ObservationParameters.DisplayRounds).Reverse().ToArray();
        // The journal can be a few seconds ahead of, or behind, the checkpoint.
        // Never attach a partial/new or cached/old series to a different completed round.
        var confirmed = effective != null && snapshot is
            { RoundStartedUtc:null, RoundCompletedUtc:{ } end, LastId:{ } id } &&
            !rounds[0].Incomplete && rounds[0].Rows.Any(r => r.Id == id) &&
            rounds[0].Rows.All(r => r.CompletedAt <= end)
            ? snapshot.RoundCompletedUtc : null;
        // Hidden predecessors support L6 and causal baselines, never the displayed range.
        var earlier=lampHistory is {Count:>0}?ProjectRounds(lampHistory,now):[];
        var preceding=(history?earlier.Where(r=>r.At<window[0].At):rounds.Skip(window.Length).Concat(earlier))
            .TakeWhile(r=>r.Scope==window[0].Scope)
            .Reverse().ToArray();
        return new(window, now, effective,history || archiveTail,preceding) { ConfirmedRound=confirmed,
            confirmedFresh=confirmed!=null?snapshot?.NextFreshUtc:null };
    }

    private PrecisionSeries(Round[] rounds, DateTimeOffset now, ObservationParameters? effective,bool history=false,Round[]? preceding=null)
    {
        var samples = new Sample[Math.Max(1, rounds.Length)];
        timeline = new PrecisionReading[samples.Length][];
        observedAt=now;
        historical=history;
        hidden=preceding?.Length??0;
        lampRounds=hidden==0?rounds:[..preceding!,..rounds];
        var revision=effective?.ConfigVersion.ToString(System.Globalization.CultureInfo.InvariantCulture);
        applicable=lampRounds.Select(r=>r.Scope!=null && r.Scope==rounds[^1].Scope &&
            revision!=null && r.Revision==revision).ToArray();
        ends=lampRounds.Select(r=>r.Rows.Where(row=>row.AvailableAt<=now).Select(row=>row.AvailableAt)
            .DefaultIfEmpty(r.At).Max()).ToArray();
        var completed = new Reading?[Sources.Length];
        Parameters = effective;
        plotGap = (effective ?? PreviewScale).PlotGap;
        var threshold = (effective ?? PreviewScale).CoverageWindow;
        for (int i = 0; i < samples.Length; ++i)
        {
            Round? round = rounds.Length == 0 ? null : rounds[i];
            var slot = timeline[i] = new PrecisionReading[Sources.Length];
            var display = new Reading[Sources.Length];
            bool boundary = i > 0 && round!.Scope != rounds[i-1].Scope;
            if (boundary) Array.Clear(completed);
            samples[i] = new(round?.At.ToLocalTime() ?? DateTimeOffset.MinValue, display)
                { StartsSession = boundary, Incomplete = round?.Incomplete == true };
            for (int lane = 0; lane < Sources.Length; ++lane)
            {
                var matches = round?.Rows.Where(r => r.Source == Sources[lane]).Take(2).ToArray();
                Reading? observation = matches is [var row] && Project(row,now) is { } projected
                    ? projected with {DurationMs=row.DurationMs,Started=row.At.ToLocalTime(),Completed=row.CompletedAt,
                        ExtraDetail=DiagnosticText.For(row),Metrics=history?row.Metrics:null} : null;
                var state = observation ?? Missing;
                var freshness = ReadingFreshness.NeverMeasured;
                if (observation != null && PrecisionReading.IsCompleted(observation))
                {
                    completed[lane] = observation;
                    // Historical slots describe the measurement at the time. Age only the live edge.
                    bool stale = !history && i == samples.Length - 1 && now - observation.MeasuredAt!.Value > threshold;
                    freshness = stale ? ReadingFreshness.Stale : ReadingFreshness.Fresh;
                    if (stale) state = new(ReadingState.Stale, null, observation.MeasuredAt, "Измерение устарело.");
                }
                if (round?.Incomplete == true)
                    state = state with { Detail = state.Detail + " Раунд отмечен как незавершённый." };
                display[lane] = state;
                slot[lane] = new(state, observation, completed[lane], freshness);
            }
        }
        Scene = new("Измерения", "", "", "", samples, []);
    }

    private static Reading? Project(Observation row, DateTimeOffset now)
    {
        if (row.AvailableAt < row.At || row.AvailableAt > now ||
            row.DurationMs is double d && (!double.IsFinite(d) || d < 0)) return null;
        var at = row.AvailableAt.ToLocalTime();
        if (row.Pair!=null || row.Code=="ssh_pair_v1")
        {
            try { PairedMeasurement.Validate(row); }
            catch (System.IO.InvalidDataException)
            { return new(ReadingState.NoData,null,at,"Неполные подтверждения SSH.",true); }
            static string Leg(SshLeg leg)=>leg.Code switch {
                "ssh_transport_verified"=>$"{leg.TransportMs:0.0} мс",
                "skipped"=>"пропуск",
                "ssh_transport_failed"=>$"отказ ({leg.Next}, {leg.Reason})",
                _=>"результат не установлен"
            };
            string detail=$"Транспорт SSH · A {Leg(row.Pair!.Vad)} · B {Leg(row.Pair.Control)}";
            var state=row.State switch {
                ProbeState.Healthy=>ReadingState.Normal,
                ProbeState.Failed=>ReadingState.Failed,
                ProbeState.Skipped=>ReadingState.Skipped,
                _=>ReadingState.NoData
            };
            return new(state,null,at,detail,state==ReadingState.NoData);
        }
        if (row is {Source:Channel.Awg or Channel.Xray,Version:"2",Code:"unconfigured",State:ProbeState.Skipped})
            return new(ReadingState.Skipped,null,at,"Центр ещё не подтвердил приём записей канала. Проба пропущена.");
        if (row.Code=="fresh_not_due" && row.State==ProbeState.Skipped)
            return new(ReadingState.Skipped,null,at,"Интервал до следующей пробы ещё не истёк."){Scheduled=true};
        if (row.State == ProbeState.Skipped) return new(ReadingState.Skipped, null, at, row.Code switch
        {
            "peer_state_unverified" => "Сервер не подтвердил простой профиля AWG в этом раунде.",
            "peer_busy" => "После последнего сеанса AWG прошло недостаточно времени.",
            "agent_configuration" => "Нет действующей привязки или проверенного модуля.",
            "agent_preflight" => "Не пройдена проверка перед запуском.",
            "interface_mismatch" => "Привязка физического интерфейса изменилась.",
            _ => "Пропуск."
        });
        if (row.Code == "unconfigured") return new(ReadingState.Disabled, null, at, "Проба не настроена. Состояние соединения неизвестно.", true);
        if (row.State == ProbeState.Unavailable && row.Evidence is { } ev &&
            ev.GetValueOrDefault("exception_type") == "SocketException" && ev.ContainsKey("interface_index") &&
            (row.Source == Channel.Internet && row.Code == "probe_error" && ev.GetValueOrDefault("path") == "bound" &&
                ev.GetValueOrDefault("address_source") == "pinned" ||
             row.Source == Channel.Xray && row.Code == "agent_inconclusive" && ev.GetValueOrDefault("stage") == "tcp_attempt" &&
                ev.GetValueOrDefault("agent_version") == "1-xray" && ev.GetValueOrDefault("path") == "physical" &&
                row.Metrics is { } counts && counts.GetValueOrDefault("attempts") == 1 &&
                counts.GetValueOrDefault("tx_bytes",-1) == 0 && counts.GetValueOrDefault("rx_bytes",-1) == 0 &&
                !counts.ContainsKey("https_ms") && !counts.ContainsKey("http_status")))
            return new(ReadingState.NoData, null, at,
                "Windows отклонила TCP connect после привязки интерфейса (10013). Источник ограничения не установлен.",true)
                { LocalConnectDenied=true };
        if (row.State == ProbeState.Unavailable) return new(ReadingState.NoData, null, at, row.Code switch
        {
            "ssh_unavailable" when row.Source==Channel.Server && row.Version=="2" =>
                row.Evidence?.GetValueOrDefault("ssh_reason") switch
                {
                    "host_key" => "SSH отклонил ключ сервера. Проверьте привязку.",
                    "authentication" => "Сервер SSH отклонил вход.",
                    "timeout" => "Истекло время ожидания SSH.",
                    "refused" => "Подключение TCP к SSH отклонено.",
                    "unreachable" => "Система сообщила о недоступности сети или узла SSH.",
                    "command_exit" => "Команда чтения метрик SSH завершилась с ошибкой.",
                    _ => "SSH не вернул метрики. Причина не установлена."
                },
            "ssh_unavailable" => "SSH не вернул метрики. Причина не установлена.",
            "ssh_known_hosts_missing" when row.Version=="2" => "Защищённая привязка SSH недоступна.",
            "ssh_known_hosts_missing" => "Нет файла доверенных ключей SSH.",
            "ssh_invalid_sample" => "Некорректный ответ SSH.",
            "interface_mismatch" => "Проверьте привязку интерфейса и адреса.",
            "tls_trust_unavailable" => "Недоступен сертификат контроля.",
            "cleanup_unknown" => "Завершение предыдущего сеанса не подтверждено. Запуск заблокирован.",
            "agent_inconclusive" => "Недостаточно данных для оценки нового соединения.",
            "probe_timeout_unclassified" => "Время пробы истекло. Сетевой отказ не подтверждён.",
            "agent_invalid_reply" => "Некорректный ответ диагностического модуля.",
            "agent_path_unverified" => "Путь диагностического запроса не подтверждён.",
            "probe_error" => "Локальная ошибка выполнения пробы.",
            _ => "Источник недоступен."
        }, true);
        // Only a named, successful measurement can drive the needle. DurationMs includes setup and teardown.
        double? Metric(string key) => row.Metrics != null && row.Metrics.TryGetValue(key, out var ms)
            && double.IsFinite(ms) && ms > 0 ? ms : null;
        string? Evidence(string key) => row.Evidence?.GetValueOrDefault(key);
        var path = Evidence("path");
        var fresh = Channel.IsFreshVpn(row.Source);
        var incomplete = new Reading(ReadingState.NoData, null, at, "Недостаточно подтверждений результата.", true);
        if (fresh && (row.CompletedAt == null || path != "physical" || Metric("attempts") != 1))
            return incomplete;
        if (row.State == ProbeState.Failed)
        {
            if (Evidence("egress") == "verified" || !FailureSupported(row)) return incomplete;
            return new(ReadingState.Failed, null, at, row.Code switch
            {
                "tcp_timeout" => "Истекло время установки TCP-соединения.",
                "tcp_failed" => "Не установлено соединение TCP.",
                "tls_timeout" => "Истекло время проверки TLS.",
                "tls_failed" => "Не завершена проверка TLS.",
                "handshake_timeout" => "До истечения срока не подтверждено рукопожатие AWG.",
                "http_timeout" or "https_timeout" => "Истекло время проверки HTTPS.",
                "proxy_no_data" => "TCP установлен, обмен через Xray не подтверждён.",
                "unexpected_egress" => "Выход не совпал с эталоном.",
                "dns_failed" => "Имя не разрешено.",
                "http_status" when (Metric("local_http_status")??Metric("http_status")) is double status => status switch
                {
                    401 => "HTTP 401 · токен отсутствует или отклонён.",
                    403 => "HTTP 403 · доступ запрещён сервером.",
                    429 => "HTTP 429 · превышена частота запросов.",
                    _ => $"Ответ HTTPS · HTTP {status:0}."
                },
                "http_status" or "unexpected_https_body" => "Неожиданный ответ HTTPS.",
                _ => "Отказ проверки."
            });
        }
        if (row.State != ProbeState.Healthy) return null;
        if (row.Source == Channel.Network && row.Code is "interfaces_up" or "interfaces_partial")
        {
            var dns = row.Evidence?.GetValueOrDefault("dns_status");
            var partial = row.Code == "interfaces_partial" || dns is not (null or "answered");
            var detail = row.Code == "interfaces_partial" ? "Сведения об интерфейсах Windows неполны." : "Интерфейсы Windows.";
            detail += dns switch {
                null => " DNS не измерялся.",
                "answered" => " DNS ответил.",
                "blocked" => " Запрос DNS не разрешён.",
                "cancelled" => " Запрос DNS прерван.",
                "empty" => " В ответе DNS нет адресов.",
                "resolver_error" => " Ошибка разрешения имени.",
                _ => " Результат DNS неизвестен."
            };
            return new(partial ? ReadingState.Anomaly : ReadingState.Normal,
                dns == "answered" ? Metric("dns_ms") : null, at, detail);
        }
        if (row.Source == Channel.Server)
            return row.Code == "ssh_sample" && Metric("ssh_ms") is double ssh
                ? new(ReadingState.Normal, ssh, at, "Полный вызов SSH с получением метрик сервера. Это не HTTPS и не RTT до VPN. "+
                    (path=="physical" && int.TryParse(Evidence("interface_index"),out int index) && index>0
                        ?"Подтверждена физическая привязка.":"Физическая независимость маршрута не подтверждена.")) : incomplete;
        if (row.CompletedAt == null || row.Code != "https_verified" || Evidence("egress") != "verified" ||
            Metric("https_ms") is not double https ||
            row.Source == Channel.Internet && path != "physical" ||
            row.Source == Channel.Working && path is not ("system" or "working_proxy" or "physical") ||
            fresh && (Evidence("stage") != "https_verified" || Metric("tx_bytes") == null || Metric("rx_bytes") == null))
            return incomplete;
        return new(ReadingState.Normal, https, at, "Проверка HTTPS с подтверждённым выходом.");
    }

    private static bool FailureSupported(Observation row)
    {
        if (row.CompletedAt == null || row.Source == Channel.Server) return false;
        if (row.Source == Channel.Network) return row.Code == "no_up_interfaces";
        bool response = row.Code is "tls_failed" or "http_status" or "proxy_no_data" or "unexpected_https_body";
        if (!Channel.IsFreshVpn(row.Source))
            return response || row.Code is "unexpected_egress" or "tcp_failed" or "dns_failed" or
                "tcp_timeout" or "tls_timeout" or "http_timeout" or "https_timeout";

        if (row.Metrics is not { } m || !m.TryGetValue("tx_bytes", out var tx) || !double.IsFinite(tx) || tx < 0 ||
            !m.TryGetValue("rx_bytes", out var rx) || !double.IsFinite(rx) || rx < 0) return false;
        var stage = row.Evidence?.GetValueOrDefault("stage");
        if (row.Code == "unexpected_egress" && stage == "https_verified") return tx > 0 && rx > 0;
        if (row.Source == Channel.Awg)
            return tx > 0 && (stage == "udp_attempt" && row.Code == "handshake_timeout" ||
                stage == "awg_handshake_confirmed" && (response || row.Code is "https_timeout" or "tcp_failed"));
        if (stage == "tcp_attempt")
            return tx == 0 && rx == 0 && !m.ContainsKey("https_ms") && (row.Code == "tcp_failed" ||
                row.Code is "tcp_timeout" or "tcp_refused" &&
                row.Evidence?.GetValueOrDefault("agent_version")?.StartsWith("1-xray-fin01/", StringComparison.Ordinal) == true);
        return stage == "outer_tcp_connected" && tx > 0 &&
            (row.Code == "proxy_no_data" || rx > 0 && (response || row.Code == "unexpected_egress"));
    }
}
