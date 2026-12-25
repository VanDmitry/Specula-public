using System.Collections.Frozen;
using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver;

internal sealed record SshReviewVersion(long Version,long Revision,string Digest,bool Complete,
    IReadOnlyList<SshOperatorView> Rows,IReadOnlySet<SshRoundKey> Cancelled)
{
    // One network classification per key, supplied by the centre.
    internal SshSeriesTotals Count(Func<SshRoundKey,bool> inSeries)=>
        SshSeriesTotals.Count(Rows.Where(x=>!Cancelled.Contains(x.Key) && inSeries(x.Key)));
}

// A version covers ALL scheduled rounds of one client snapshot. Its number
// can advance even on the same index, e.g. after a late responder report.
internal sealed class SshReviewHistory : IDisposable
{
    sealed record Head(long Version,string? Hash);
    sealed record Page(long Version,string? Parent,long Revision,string Digest,bool Complete,
        SshOperatorView[] Rows,SshRoundKey[] Cancelled,string?[] Known);
    readonly string directory,witness;
    readonly long capacity;
    readonly FileStream owner;
    readonly SemaphoreSlim writer=new(1,1);
    Head head;
    long generation;
    long confirmed=-1;
    const int MaxPage=16*1024*1024;
    internal Action? BeforeCommit { get; init; }

    internal SshReviewHistory(string directory,string guard,long capacity,bool create=false,long minimumVersion=0)
    {
        SshHistoryGuard.Separate(directory,guard);
        if (capacity<=0 || minimumVersion<0 || create && minimumVersion!=0) throw new InvalidDataException();
        this.directory=directory;
        this.capacity=capacity;
        witness=Path.Combine(guard,"summary.head");
        if (create)
        {
            Directory.CreateDirectory(directory);
            Directory.CreateDirectory(guard);
        }
        var path=Path.Combine(directory,"summary.lock");
        foreach (var file in new[]{path,witness})
            if (File.Exists(file) && File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException();
        owner=new FileStream(path,create?FileMode.CreateNew:FileMode.Open,FileAccess.ReadWrite,FileShare.None);
        try
        {
            if (create)
            {
                if (Checkpoint.StrictHead<Head>(witness)!=null || Directory.EnumerateFiles(directory,"*.view").Any())
                    throw new InvalidDataException();
                Checkpoint.SaveStrict(witness,new Head(0,null));
            }
            head=Checkpoint.StrictHead<Head>(witness)??throw new InvalidDataException();
            if (head.Version<minimumVersion) throw new InvalidDataException();
            // Validate every ancestor before using the latest page.
            Read(0);
        }
        catch { owner.Dispose(); throw; }
    }

    string PathFor(string hash)=>Path.Combine(directory,hash+".view");

    Page? Read(long requested)
    {
        if (owner.SafeFileHandle.IsClosed || Checkpoint.StrictHead<Head>(witness)!=head ||
            requested<0 || requested>head.Version) throw new InvalidDataException();
        var hash=head.Hash;
        for (long n=head.Version;n>0;n--)
        {
            if (hash==null || !Store.ValidId(hash)) throw new InvalidDataException();
            var file=new FileInfo(PathFor(hash));
            if (!file.Exists || file.Length is <=0 or >MaxPage || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException();
            var bytes=File.ReadAllBytes(file.FullName);
            if (FieldArchive.Digest(bytes)!=hash) throw new InvalidDataException();
            var page=Wire.Decode<Page>(bytes);
            if (page.Version!=n || page.Known.Length!=page.Rows.Length) throw new InvalidDataException();
            if (n==requested) return page;
            hash=page.Parent;
        }
        if (hash!=null) throw new InvalidDataException();
        return null;
    }

    static SshReviewVersion? View(Page? p)=>p==null?null:new(p.Version,p.Revision,p.Digest,p.Complete,
        Array.AsReadOnly(p.Rows),p.Cancelled.ToFrozenSet());

    // Historical reads never imply freshness, including immediately after restart.
    internal SshReviewVersion? History(long? version=null)
    {
        writer.Wait();
        try { return View(Read(version??head.Version)); }
        finally { writer.Release(); }
    }

    internal void Invalidate()=>Interlocked.Increment(ref generation);

    internal SshReviewVersion? Current(Func<long,bool> current)
    {
        if (!writer.Wait(0)) return null;
        try
        {
            if (confirmed!=Volatile.Read(ref generation)) return null;
            var page=Read(head.Version);
            if (page!=null && current(page.Revision) && confirmed==Volatile.Read(ref generation))
                return View(page);
            Invalidate();
            return null;
        }
        catch { Invalidate(); throw; }
        finally { writer.Release(); }
    }

    static void CheckUnique(SshOperatorView[] rows)
    {
        var sides=rows.SelectMany(x=>new[]{x.Vad,x.Control}).ToArray();
        if (rows.Where(x=>x.Record!=null).GroupBy(x=>x.Record).Any(g=>g.Count()>1) ||
            sides.Where(s=>s.Attempt!=null).GroupBy(s=>s.Attempt).Any(g=>g.Count()>1) ||
            sides.Where(s=>s.Evidence?.Link.EventId!=null)
                .GroupBy(s=>(s.Source,s.Evidence!.Link.EventId)).Any(g=>g.Count()>1))
            throw new InvalidDataException();
    }

    internal async Task<SshReviewVersion> RefreshAsync(SshReviewBatch batch,SshAttemptIndex index,
        Func<SshRoundKey,SshOperatorView?,CancellationToken,Task<SshOperatorView>> review,
        Func<long,bool> current,CancellationToken cancel=default)
    {
        var ticket=Interlocked.Increment(ref generation);
        await writer.WaitAsync(cancel);
        try
        {
            void Check()
            {
                cancel.ThrowIfCancellationRequested();
                if (ticket!=Volatile.Read(ref generation) || !current(index.Revision) ||
                    Checkpoint.StrictHead<Head>(witness)!=head) throw new InvalidDataException();
            }
            Check();
            var prior=Read(head.Version);
            var plans=batch.Plans.ToDictionary(x=>x.Key);
            var stops=batch.Cancelled.ToHashSet();
            if (batch.Revision!=index.Revision || prior?.Revision>index.Revision ||
                prior?.Revision==index.Revision && (prior.Digest!=index.Digest || !stops.SetEquals(prior.Cancelled)) ||
                !stops.IsSubsetOf(plans.Keys) || !plans.Keys.ToHashSet().SetEquals(index.Keys) ||
                plans.Keys.Any(k=>!batch.Include(k)) ||
                prior!=null && (prior.Rows.Any(r=>!plans.ContainsKey(r.Key) && batch.Include(r.Key)) ||
                    prior.Cancelled.Any(k=>batch.Include(k) && !stops.Contains(k)))) throw new InvalidDataException();

            var previous=prior?.Rows.Select((view,i)=>(view,anchor:prior.Known[i])).ToDictionary(x=>x.view.Key)??[];
            var known=new List<string?>();
            var rows=new List<SshOperatorView>();
            foreach (var plan in plans.Values.OrderBy(x=>x.Key.Node).ThenBy(x=>x.Key.Session).ThenBy(x=>x.Key.Round))
            {
                cancel.ThrowIfCancellationRequested();
                var key=plan.Key;
                var row=index.Find(key);
                var (old,anchor)=previous.GetValueOrDefault(key);
                if (plan.Slot!=null || plan.Observer!=row.Observer || plan.Inventory!=row.Inventory ||
                    anchor!=null && (row.Digest!=null || index.Complete) && anchor!=row.Digest)
                    throw new InvalidDataException();
                // A missing archive is not a new identity. Keep its digest as
                // a restoration constraint, never carry forward positive evidence.
                if (old!=null && row.Slot==null && old.ClientDigest!=null)
                    old=old with {Record=null,ClientDigest=null,Vad=old.Vad with {Attempt=null},
                        Control=old.Control with {Attempt=null}};
                var value=await review(key,old,cancel);
                if (value.Key!=key || value.IndexRevision!=index.Revision || value.IndexDigest!=index.Digest ||
                    value.ClientDigest!=row.Digest || value.Record!=row.Slot?.RecordId ||
                    value.Observer!=row.Observer || value.Inventory!=row.Inventory ||
                    value.Vad.Source!=row.Inventory.Vad.Source || value.Control.Source!=row.Inventory.Control.Source)
                    throw new InvalidDataException();
                rows.Add(value);
                known.Add(row.Digest??anchor);
            }
            var page=new Page(checked(head.Version+1),head.Hash,index.Revision,index.Digest,index.Complete,
                rows.ToArray(),rows.Where(r=>stops.Contains(r.Key)).Select(r=>r.Key).ToArray(),known.ToArray());
            CheckUnique(page.Rows);
            Check();
            if (prior!=null && prior.Revision==page.Revision && prior.Rows.SequenceEqual(page.Rows))
            {
                confirmed=ticket;
                return View(prior)!;
            }
            var bytes=JsonSerializer.SerializeToUtf8Bytes(page,Wire.Options);
            if (bytes.Length>MaxPage) throw new SshCapacityException();
            var hash=FieldArchive.Digest(bytes);
            var path=PathFor(hash);
            if (!File.Exists(path))
            {
                var remaining=capacity-bytes.Length;
                foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*.view"))
                {
                    if (remaining<file.Length) throw new SshCapacityException();
                    remaining-=file.Length;
                }
                if (remaining<0) throw new SshCapacityException();
                Checkpoint.Replace(path,bytes);
            }
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) ||
                new FileInfo(path).Length!=bytes.Length || !File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
                throw new InvalidDataException();
            BeforeCommit?.Invoke();
            Check();
            var next=new Head(page.Version,hash);
            Checkpoint.SaveStrict(witness,next);
            head=next;
            Check();
            confirmed=ticket;
            return View(page)!;
        }
        finally { writer.Release(); }
    }

    public void Dispose()
    {
        Invalidate();
        owner.Dispose();
    }
}
