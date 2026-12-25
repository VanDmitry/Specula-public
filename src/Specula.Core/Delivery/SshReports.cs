using System.Text.Json;

namespace Specula.Delivery;

public sealed class SshCapacityException : IOException { }
public sealed record SshAck(Guid Id,int Source,string Digest);
public sealed record SshAssessment(SshLink Link,string Coverage,bool IngressObserved);
public sealed record SshSourceHealth(string Role,string State,DateTimeOffset? ThroughUtc,int? Restarts,
    int? Limited,int? Missing,int? Queued,bool? IngressObserved,int? Conflicts)
{
    public int? Version { get; init; }
}
public sealed record SshReport(Guid Id,SshServerEvent? Event,SshCoverage? Coverage)
{
    public SshAck Verify(SshSource authenticated)
    {
        if (Id==Guid.Empty || (Event==null)==(Coverage==null)) throw new InvalidDataException();
        if (Event is { } e)
        {
            SshEvidence.Validate(e);
            if (e.EventId!=Id || authenticated!=new SshSource(e.Source,e.Role,e.Epoch,e.Endpoint))
                throw new UnauthorizedAccessException();
        }
        else
        {
            var c=Coverage!;
            SshEvidence.Validate(c);
            if (authenticated.Id!=c.Source || authenticated.Role!=c.Role || authenticated.Epoch!=c.Epoch)
                throw new UnauthorizedAccessException();
        }
        return new(Id,authenticated.Id,FieldArchive.Digest(JsonSerializer.SerializeToUtf8Bytes(this,Wire.Options)));
    }
}

// One durable spool per source/epoch. Use a separate instance and folder at the
// centre, passing only an authenticated source resolved by the receiver.
public sealed partial class SshReports : IDisposable
{
    readonly Lock sync=new();
    readonly string root;
    readonly SshSource source;
    readonly FileStream writer;
    readonly int capacity;
    int count;
    public (int Used,int Limit) Usage { get { lock(sync) return (count,capacity); } }
    public SshReports(string directory,SshSource source,int capacity=512,int totalLimit=8192,SshHistoryGuard? guard=null)
    {
        if (capacity is <1 or >65536) throw new ArgumentOutOfRangeException(nameof(capacity));
        this.capacity=capacity;
        if (totalLimit is <1 or >131072) throw new ArgumentOutOfRangeException(nameof(totalLimit));
        this.totalLimit=totalLimit;
        parent=Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!Path.IsPathFullyQualified(directory) || source.Id<=0 || source.Epoch<=0 ||
            source.Endpoint<=0 || source.Role is not ("vad" or "control")) throw new InvalidDataException();
        this.source=source;
        root=Path.Combine(parent,FormattableString.Invariant($"{source.Id}-{source.Epoch}"));
        this.guard=guard;
        witness=guard?.Witness(parent,source);
        if (guard!=null && !Directory.Exists(root)) throw new InvalidDataException();
        PrepareDirectory();
        writer=File.Open(Path.Combine(root,"writer.lock"),FileMode.OpenOrCreate,FileAccess.Write,FileShare.None);
        try { Rebuild(); }
        catch (SshCapacityException) { failure="full"; }
        catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException)
        { failure="unreadable"; }
        catch { writer.Dispose(); throw; }
    }

    string PathFor(Guid id) => Path.Combine(root,$"{id:N}.report");
    public bool Conflict(Guid id) => File.Exists(PathFor(id)+".hold");

    public SshAck? Accept(SshSource authenticated,SshReport report)
    {
        if (authenticated!=source) throw new UnauthorizedAccessException();
        var ack=report.Verify(source);
        var path=PathFor(report.Id);
        lock(sync)
        {
            Ensure();
            if (Conflict(report.Id)) return null;
            if (originals.ContainsKey(report.Id))
            {
                if (Read(path).Verify(source)==ack) return ack;
                Commit(report,hold:true);
                return null;
            }
            Commit(report);
            return ack;
        }
    }

    SshReport Read(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) ||
            Checkpoint.Head<SshReport>(path) is not { } report ||
            path!=PathFor(report.Id) && path!=PathFor(report.Id)+".hold")
            throw new InvalidDataException();
        report.Verify(source);
        return report;
    }

    public SshReport[] Pending()
    {
        lock(sync) { Ensure(); return Directory.EnumerateFiles(root,"*.report").Order(StringComparer.Ordinal)
            .Where(p=>!File.Exists(p+".hold")).Select(Read).ToArray(); }
    }

    // Freshness describes telemetry, never the reachability of the VPN.
    public SshSourceHealth Health(DateTimeOffset now,TimeSpan freshness)
    {
        if (now.Offset!=TimeSpan.Zero || freshness<=TimeSpan.Zero) throw new ArgumentOutOfRangeException();
        lock(sync)
        {
            Ensure();
            var snapshots=originals.Values.Where(x=>x.Coverage!=null && !disputed.ContainsKey(x.Id));
            int conflicts=disputed.Count;
            var latest=snapshots.MaxBy(x=>x.Coverage!.ThroughUtc);
            if (latest!=null) Check(latest);
            var sample=latest?.Coverage;
            bool full=Full();
            if (sample==null) return new(source.Role,full?"full":conflicts>0?"conflict":"absent",null,null,null,null,null,null,conflicts);
            bool ambiguous=snapshots.Any(x=>x.Coverage!.ThroughUtc==sample.ThroughUtc && x.Coverage!=sample);
            string state=full?"full":sample.ThroughUtc>now?"clock_unknown":
                now-sample.ThroughUtc>=freshness?"stale":ambiguous || conflicts>0?"conflict":
                !sample.Ready || sample.Missing+ (long)sample.Restarts+sample.Limited+sample.Queued>0?"partial":"ready";
            return new(source.Role,state,sample.ThroughUtc,sample.Restarts,sample.Limited,sample.Missing,
                sample.Queued,sample.IngressObserved,conflicts) {Version=sample.Version};
        }
    }

    // Centre only. Do not silently drop quarantined evidence when deriving a
    // link. A collision can change the tag or even the kind of the report.
    public SshAssessment Assess(SshLeg leg,double toleranceMs,int candidates=1,SshLink? previous=null,
        int budgetMs=100)
    {
        SshEvidence.Validate(leg);
        SshAssessment Unknown(string reason)=>new(SshComparison.Correlate(leg,source,[],null,
            toleranceMs,previous:previous),reason,false);
        if (budgetMs is <0 or >5000) throw new ArgumentOutOfRangeException(nameof(budgetMs));
        var elapsed=System.Diagnostics.Stopwatch.StartNew();
        if (budgetMs==0 || !sync.TryEnter(budgetMs)) return Unknown("timeout");
        try
        {
            var result=AssessCore(leg,toleranceMs,candidates,previous);
            return elapsed.ElapsedMilliseconds>=budgetMs?Unknown("timeout"):result;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        { return Unknown("unreadable"); }
        finally { sync.Exit(); }
    }

    SshAssessment AssessCore(SshLeg leg,double toleranceMs,int candidates=1,SshLink? previous=null)
    {
        SshEvidence.Validate(leg);
        if (leg.Role!=source.Role || leg.Epoch!=source.Epoch || leg.Binding?.Endpoint!=source.Endpoint)
            return new(SshComparison.Correlate(leg,source,[],null,toleranceMs,previous:previous),"unbound",false);
        // A shorter, contradictory window can cover just the handshake or
        // overlap the clock uncertainty at either edge. It still vetoes absence.
        var margin=leg.ClockErrorMs??0;
        bool Relevant(SshCoverage c)=>leg.ElapsedMs is { } duration &&
            (c.SinceUtc-leg.StartUtc).TotalMilliseconds<=duration+margin &&
            (leg.StartUtc-c.ThroughUtc).TotalMilliseconds<=margin;
        bool Related(SshReport r)=>r.Event is { Tag:{ } tag } && tag==leg.Tag ||
            r.Coverage is { } c && Relevant(c);
        lock(sync)
        {
            Ensure();
            bool conflict=disputed.Any(d=>Related(originals[d.Key]) || Related(d.Value));
            var accepted=originals.Values.Where(r=>!disputed.ContainsKey(r.Id) && Related(r)).ToArray();
            var windows=accepted.Select(x=>x.Coverage).OfType<SshCoverage>().ToArray();
            // A restart, a gap or contradictory versions must never establish
            // absence. Positive matches are evaluated separately.
            var latest=windows.MaxBy(c=>c.ThroughUtc);
            bool full=Full();
            bool complete=!full && latest!=null && leg.ClockErrorMs is { } error &&
                double.IsFinite(toleranceMs) && error<=toleranceMs &&
                windows.All(c=>c.Boot==latest.Boot && c.Version==latest.Version &&
                    c.SinceUtc==latest.SinceUtc && c.Ready && c.Restarts==0 &&
                    c.Missing==0 && c.Limited==0 && (c.ThroughUtc<latest.ThroughUtc || c.Queued==0)) &&
                (leg.StartUtc-latest.SinceUtc).TotalMilliseconds>=error &&
                (latest.ThroughUtc-leg.StartUtc).TotalMilliseconds>=leg.ElapsedMs+error;
            var coverage=complete?latest:null;
            var link=SshComparison.Correlate(leg,source,accepted.Select(x=>x.Event).OfType<SshServerEvent>(),
                coverage,toleranceMs,conflict,candidates,previous);
            if (link.EventId is { } id) Check(originals[id]);
            if (complete) Check(accepted.First(r=>r.Coverage==latest));
            return new(link,conflict?"conflict":full?"full":complete?"complete":windows.Length==0?"absent":"partial",
                !conflict && windows.Any(c=>c.IngressObserved));
        }
    }

    // Called inside ReadWithinAsync. Resolve the reverse match against the very
    // event checked by Assess, without a second unlocked lookup or a disk scan.
    internal SshAssessment AssessIndexed(SshLeg leg,double toleranceMs,SshLink? previous,int budgetMs,
        Func<SshServerEvent,int> clients,bool complete)
    {
        lock(sync)
        {
            var result=Assess(leg,toleranceMs,complete?1:0,previous,budgetMs);
            if (result.Link.EventId is not { } id) return result;
            var count=clients(originals[id].Event!);
            return count==1?result:result with { Link=SshComparison.Correlate(leg,source,[],null,
                toleranceMs,candidateClients:count,previous:previous) };
        }
    }

    // Load only one payload per scheduled opportunity. The sender and the
    // authenticated centre retain separate copies of any disputed evidence.
    internal SshReport? Next(SshSource owner)
    {
        lock(sync)
        {
            Ensure();
            if (owner!=source) throw new UnauthorizedAccessException();
            var path=Directory.EnumerateFiles(root,"*.report")
                .Where(p=>!File.Exists(p+".hold")).Min(StringComparer.Ordinal);
            return path==null?null:Read(path);
        }
    }

    internal void Quarantine(SshReport disputed)
    {
        lock(sync)
        {
            Ensure();
            string path=PathFor(disputed.Id);
            if (Read(path).Verify(source)!=disputed.Verify(source)) throw new InvalidDataException();
            if (!Conflict(disputed.Id)) Commit(disputed,hold:true);
        }
    }

    // Only the sender calls this after a validated response over the pinned centre link.
    public void Acknowledge(SshAck receipt)
    {
        lock(sync)
        {
            Ensure();
            var path=PathFor(receipt.Id);
            if (Conflict(receipt.Id) || Read(path).Verify(source)!=receipt) throw new InvalidDataException();
            Commit(Read(path),delete:true);
        }
    }

    public void Dispose() { lock(sync) { Interlocked.Increment(ref reviewChange); writer.Dispose(); } }
}
