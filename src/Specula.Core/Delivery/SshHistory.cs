using System.Security.Cryptography;

namespace Specula.Delivery;

public sealed partial class SshReports
{
    // One writer per generation, short interprocess gate per source. A slot
    // reserves both the immutable original and its possible disputed version.
    sealed record Head(SshSource Owner,int Used,string Digest,long Revision=0);
    sealed record Change(Head Before,Head After,SshReport Value,bool Hold,bool Delete);
    readonly int totalLimit;
    readonly string parent;
    string HeadPath=>Path.Combine(root,"history.head");
    string Intent=>Path.Combine(root,"history.intent");
    readonly Dictionary<Guid,SshReport> originals=[];
    readonly Dictionary<Guid,SshReport> disputed=[];
    readonly SortedDictionary<string,string> fingerprints=new(StringComparer.Ordinal);
    string? failure;
    internal Action<int>? Interrupt { get; set; }
    internal string? RecoveryError=>failure;

    FileStream Gate()=>File.Open(Path.Combine(parent,FormattableString.Invariant($"ssh-{source.Id}.gate")),
        FileMode.OpenOrCreate,FileAccess.Write,FileShare.None);

    const int MaxGenerations=64;
    IEnumerable<string> Generations()
    {
        var prefix=FormattableString.Invariant($"{source.Id}-");
        return Directory.EnumerateDirectories(parent,prefix+"*")
            .Where(d=>long.TryParse(Path.GetFileName(d).AsSpan(prefix.Length),out _));
    }

    void PrepareDirectory()
    {
        if (Directory.CreateDirectory(parent).Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException();
        using var gate=Gate();
        if (!Directory.Exists(root) && Generations().Take(MaxGenerations).Count()>=MaxGenerations)
            throw new SshCapacityException();
        if (Directory.CreateDirectory(root).Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException();
    }

    // Caller holds Gate. Count an interrupted addition even before its file
    // is visible. Never borrow space from an unreadable generation.
    int Total(SshHistoryGuard? policy=null)
    {
        (policy??guard)?.RequireGenerations(parent,source);
        int used=count;
        int generations=0;
        foreach (var dir in Generations())
        {
            if (++generations>MaxGenerations) throw new SshCapacityException();
            if (dir==root) continue;
            if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
            var head=Checkpoint.StrictHead<Head>(Path.Combine(dir,"history.head"));
            if (head==null || head.Used<0 || head.Owner.Id!=source.Id ||
                Path.GetFileName(dir)!=FormattableString.Invariant($"{source.Id}-{head.Owner.Epoch}"))
                throw new InvalidDataException();
            var pending=Checkpoint.StrictHead<Change>(Path.Combine(dir,"history.intent"));
            if (pending!=null && head!=pending.Before && head!=pending.After) throw new InvalidDataException();
            if ((policy??guard) is { } protection)
            {
                var mark=Checkpoint.StrictHead<Head>(protection.Witness(parent,head.Owner));
                if (!File.Exists(Path.Combine(dir,"history.guarded")) || mark==null ||
                    (pending==null ? mark!=head : mark!=pending.Before && mark!=pending.After))
                    throw new InvalidDataException();
            }
            used=checked(used+Math.Max(head.Used,pending?.After.Used??0));
        }
        return used;
    }

    bool Full()=>guard?.Low(parent)==true || count>=capacity || SharedUsage.Used>=totalLimit;

    public (int Used,int Limit) SharedUsage
    {
        get { lock(sync) { Ensure(); using var gate=Gate(); return (Total(),totalLimit); } }
    }

    Head Snapshot()=>new(source,originals.Count,HashEntries(fingerprints),sequence);

    static string HashEntries(SortedDictionary<string,string> fingerprints)
    {
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> digest=stackalloc byte[32];
        foreach (var entry in fingerprints)
        {
            hash.AppendData(entry.Key.EndsWith('H')?"H"u8:"R"u8);
            Convert.FromHexString(entry.Value,digest,out _,out _);
            hash.AppendData(digest);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    void Index(SshReport record,bool hold,bool delete)
    {
        string key=record.Id.ToString("N")+(hold?"H":"R");
        if (delete)
        {
            originals.Remove(record.Id);
            fingerprints.Remove(key);
        }
        else
        {
            fingerprints[key]=record.Verify(source).Digest;
            (hold?disputed:originals)[record.Id]=record;
        }
        count=originals.Count;
    }

    void Apply(Change op)
    {
        Space();
        string path=PathFor(op.Value.Id)+(op.Hold?".hold":"");
        if (File.Exists(path))
        {
            if (Read(path).Verify(source)!=op.Value.Verify(source)) throw new InvalidDataException();
            if (op.Delete) File.Delete(path);
        }
        else if (!op.Delete) Checkpoint.Save(path,op.Value);
        if (!op.Delete)
        {
            var stored=Read(path);
            if (stored.Verify(source)!=op.Value.Verify(source)) throw new InvalidDataException();
            Index(stored,op.Hold,false);
        }
        Interrupt?.Invoke(2);
        if (Snapshot()!=op.After) throw new InvalidDataException();
        Space();
        Checkpoint.Save(HeadPath,op.After);
        Interrupt?.Invoke(3);
        if (witness!=null)
        {
            Space();
            Checkpoint.Save(witness,op.After);
            Interrupt?.Invoke(4);
            CheckWitness(op.After);
        }
        verified=op.After;
        File.Delete(Intent);
    }

    void Rebuild()
    {
        using var gate=Gate();
        foreach (var path in Directory.EnumerateFiles(root,"*.report")) Index(Read(path),false,false);
        foreach (var path in Directory.EnumerateFiles(root,"*.report.hold")) Index(Read(path),true,false);
        if (disputed.Keys.Any(id=>!originals.ContainsKey(id))) throw new InvalidDataException();
        var prior=Checkpoint.StrictHead<Head>(HeadPath);
        sequence=prior?.Revision??0;
        var actual=Snapshot();
        var op=Checkpoint.StrictHead<Change>(Intent);
        guard?.RequireGenerations(parent,source);
        CheckWitness(prior,op);
        verified=prior;
        if (prior==null)
        {
            if (count!=0 || op!=null) throw new InvalidDataException();
            Checkpoint.Save(HeadPath,actual);
        }
        else if (op==null)
        {
            if (prior!=actual) throw new InvalidDataException();
        }
        else
        {
            op.Value.Verify(source);
            if (op.Before.Owner!=source || op.After.Owner!=source ||
                prior!=op.Before && prior!=op.After ||
                op.After.Revision!=checked(op.Before.Revision+(guard==null?0:1)) ||
                (actual with { Revision=op.Before.Revision })!=op.Before &&
                (actual with { Revision=op.After.Revision })!=op.After)
                throw new InvalidDataException();
            sequence=op.After.Revision;
            Index(op.Value,op.Hold,op.Delete);
            Apply(op);
        }
    }

    void Ensure()
    {
        ObjectDisposedException.ThrowIf(writer.SafeFileHandle.IsClosed,this);
        if (failure=="full") throw new SshCapacityException();
        if (failure!=null) throw new InvalidDataException();
        if (witness!=null)
        {
            guard!.RequireGenerations(parent,source);
            CheckWitness(verified);
            if (Checkpoint.StrictHead<Head>(HeadPath)!=verified) throw new InvalidDataException();
        }
    }

    void Commit(SshReport record,bool hold=false,bool delete=false)
    {
        using var gate=Gate();
        Space();
        if (!hold && !delete && (count>=capacity || Total()>=totalLimit)) throw new SshCapacityException();
        try
        {
            var before=Snapshot();
            if (Checkpoint.StrictHead<Head>(HeadPath)!=before || File.Exists(Intent))
                throw new InvalidDataException();
            Interlocked.Increment(ref reviewChange);
            if (guard!=null) sequence=checked(sequence+1);
            Index(record,hold,delete);
            var change=new Change(before,Snapshot(),record,hold,delete);
            Checkpoint.Save(Intent,change);
            Interrupt?.Invoke(1);
            Apply(change);
        }
        catch { failure="interrupted"; throw; }
    }

    // Do not queue more disk work behind a slow read for the same source.
    int reading;
    long reviewChange;
    internal long ReviewChange=>Volatile.Read(ref reviewChange);

    // Verify files outside the writer lock. Reject concurrent changes.
    internal async Task<(long Change,SshSourceHealth Health)> ReviewStampAsync(
        DateTimeOffset now,TimeSpan freshness,int budgetMs,CancellationToken cancel)
    {
        var snapshot=await ReadWithinAsync(()=>
        {
            Ensure();
            return (Change:ReviewChange,Health:Health(now,freshness),Head:Snapshot(),
                Reports:originals.Values.ToArray(),Holds:disputed.Values.ToArray());
        },()=>throw new TimeoutException(),budgetMs,cancel);
        if (File.Exists(Intent) || Checkpoint.StrictHead<Head>(HeadPath)!=snapshot.Head ||
            Directory.EnumerateFiles(root,"*.report").Count()!=snapshot.Reports.Length ||
            Directory.EnumerateFiles(root,"*.report.hold").Count()!=snapshot.Holds.Length)
            throw new InvalidDataException();
        void Verify(SshReport[] reports,string suffix)
        {
            foreach (var report in reports)
            {
                cancel.ThrowIfCancellationRequested();
                if (ReviewChange!=snapshot.Change ||
                    Read(PathFor(report.Id)+suffix).Verify(source)!=report.Verify(source))
                    throw new InvalidDataException();
            }
        }
        Verify(snapshot.Reports,"");
        Verify(snapshot.Holds,".hold");
        if (ReviewChange!=snapshot.Change) throw new InvalidDataException();
        return (snapshot.Change,snapshot.Health);
    }
    public async Task<SshAssessment> AssessWithinAsync(SshLeg leg,double toleranceMs,int budgetMs=100,
        int candidates=1,SshLink? previous=null,CancellationToken cancel=default)
    {
        SshEvidence.Validate(leg);
        cancel.ThrowIfCancellationRequested();
        if (budgetMs is <1 or >5000) throw new ArgumentOutOfRangeException(nameof(budgetMs));
        SshAssessment Timeout()=>new(SshComparison.Correlate(leg,source,[],null,toleranceMs,
            previous:previous),"timeout",false);
        return await ReadWithinAsync(()=>Assess(leg,toleranceMs,candidates,previous,budgetMs),
            Timeout,budgetMs,cancel);
    }

    // One bounded snapshot of health and correlation under the same writer lock.
    internal async Task<T> ReadWithinAsync<T>(Func<T> read,Func<T> timeout,int budgetMs,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (budgetMs is <1 or >5000) throw new ArgumentOutOfRangeException(nameof(budgetMs));
        if (Interlocked.Exchange(ref reading,1)!=0) return timeout();
        // Include queue time. Never start a stale read when the writer finally releases.
        var started=System.Diagnostics.Stopwatch.GetTimestamp();
        bool Expired()=>System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds>=budgetMs;
        Task<T> job;
        try
        {
            // Disk reads on the healthy side must not wait for a free pool worker.
            job=Task.Factory.StartNew(()=>
            {
                try
                {
                    while (!sync.TryEnter(Math.Min(5,budgetMs)))
                    {
                        cancel.ThrowIfCancellationRequested();
                        if (Expired()) return timeout();
                    }
                    try
                    {
                        cancel.ThrowIfCancellationRequested();
                        return Expired()?timeout():read();
                    }
                    finally { sync.Exit(); }
                }
                finally { Volatile.Write(ref reading,0); }
            },CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
        }
        catch { Volatile.Write(ref reading,0); throw; }
        try { return await job.WaitAsync(TimeSpan.FromMilliseconds(budgetMs),cancel); }
        catch (TimeoutException) { return timeout(); }
    }

    // Re-check the decisive record against disk, never serve a stale positive
    // from an index whose evidence has disappeared.
    void Check(SshReport report)
    {
        if (Read(PathFor(report.Id)).Verify(source)!=report.Verify(source) || Conflict(report.Id))
            throw new InvalidDataException();
    }
}
