using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Serialization;
using Specula.Delivery;

namespace Specula.Receiver;

internal sealed record SshPeriod(DateTimeOffset FromUtc,DateTimeOffset UntilUtc,DateTimeOffset RetainUntilUtc,
    long RevisionBase=0);
internal sealed record SshReviewBatch(long Revision,IReadOnlyList<SshClientRound> Plans,
    IReadOnlyList<StorageReceipt> Expected,IReadOnlyList<SshRoundKey> Cancelled)
{
    internal IReadOnlySet<SshRoundKey> Expired { get; init; }=new HashSet<SshRoundKey>();
    internal IReadOnlyDictionary<(Guid Node,string Part),StorageReceipt> Historical { get; init; }
        =FrozenDictionary<(Guid,string),StorageReceipt>.Empty;
    internal IReadOnlyDictionary<SshRoundKey,(long Revision,DateTimeOffset Scheduled)> Assignments { get; init; }
        =FrozenDictionary<SshRoundKey,(long,DateTimeOffset)>.Empty;
    internal IReadOnlyDictionary<StorageReceipt,(long Revision,DateTimeOffset Accepted)> Admissions { get; init; }
        =FrozenDictionary<StorageReceipt,(long,DateTimeOffset)>.Empty;

    // Both timestamps belong to the centre. Replays and restores must never
    // replace the first receipt with one issued after a backfilled plan.
    internal bool PlannedBeforeReceipt(SshRoundKey key,StorageReceipt receipt) =>
        key.Node==receipt.Node && Assignments.TryGetValue(key,out var plan) &&
        Admissions.TryGetValue(receipt,out var part) && plan.Revision<part.Revision &&
        plan.Scheduled<=part.Accepted;

    // Identity comes from the actual archive path, ACK from its sidecar.
    internal bool MatchesHistorical(Guid node,string part,StorageReceipt? ack,ReadOnlySpan<byte> compressed)=>
        Historical.TryGetValue((node,part),out var saved) && saved==ack &&
        saved.Sha256==FieldArchive.Digest(compressed);

    // Apply after verifying the entire archive and before joining slots to the plans.
    // Unknown keys still reach the strict reader. Do not silently drop them.
    internal bool Include(SshRoundKey key)=>!Expired.Contains(key);
}

// Centre-only. The independent head commits a chain of local planning decisions and
// verified receipts. Neither observer input nor an archive enumeration defines that set.
internal sealed class SshReviewLedger : IDisposable
{
    sealed record Head(Guid Id,SshPeriod Period,long Revision,long Length,string Digest,DateTimeOffset Time,int Generation=0);
    sealed record Mark(Head Committed,byte[]? Intent);
    sealed record Change(long Revision,string Parent,DateTimeOffset Time,string Kind,
        SshClientRound? Plan=null,DateTimeOffset? Scheduled=null,StorageReceipt? Receipt=null,SshRoundKey? Cancel=null,
        SshPeriod? Successor=null,DateTimeOffset? KeepThrough=null,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
        int? StartsGeneration=null);
    readonly Lock gate=new();
    readonly List<SshPeriod> periods=[];
    readonly Dictionary<(Guid,string),DateTimeOffset> keep=[];
    readonly Dictionary<SshRoundKey,(long,DateTimeOffset)> assignments=[];
    readonly Dictionary<StorageReceipt,(long,DateTimeOffset)> admissions=[];
    SshPeriod PeriodAt(DateTimeOffset time)=>periods.Last(p=>p.FromUtc<=time);
    bool Retained(DateTimeOffset at,DateTimeOffset now)=>now<PeriodAt(at).RetainUntilUtc;
    readonly Dictionary<SshRoundKey,(SshClientRound Row,DateTimeOffset Scheduled)> plans=[];
    readonly Dictionary<(Guid,string),StorageReceipt> expected=[];
    readonly HashSet<SshRoundKey> cancelled=[];
    readonly Dictionary<long,SshInventory> epochs=[];
    static SshInventory Identity(SshInventory inventory)
    {
        // Local route references may differ between observers of the same generation.
        static SshInventoryTarget Common(SshInventoryTarget t)=>t with {Expected=t.Expected with {Path="system",Route=null}};
        return inventory with {Vad=Common(inventory.Vad),Control=Common(inventory.Control)};
    }
    readonly List<FileStream> streams=[];
    FileStream log=>streams[^1];
    readonly string directory;
    readonly int maxGenerations;
    readonly string witness;
    readonly TimeProvider clock;
    readonly long capacity;
    Head head;
    bool faulted;
    const int FrameLimit=8192;
    internal Action<int>? Interrupt { get; init; }

    internal SshReviewLedger(string directory,string guard,SshPeriod period,TimeProvider clock,
        long capacity,bool create=false,CancellationToken cancel=default,long minimumRevision=0,int maxGenerations=1)
    {
        cancel.ThrowIfCancellationRequested();
        SshHistoryGuard.Separate(directory,guard);
        if (period.FromUtc.Offset!=TimeSpan.Zero || period.UntilUtc.Offset!=TimeSpan.Zero ||
            period.RetainUntilUtc.Offset!=TimeSpan.Zero || period.FromUtc<=DateTimeOffset.UnixEpoch ||
            period.FromUtc>=period.UntilUtc || period.UntilUtc>period.RetainUntilUtc ||
            period.RevisionBase<0 || minimumRevision<0 || create && minimumRevision>period.RevisionBase ||
            capacity<FrameLimit || maxGenerations is <1 or >128) throw new InvalidDataException();
        periods.Add(period);
        this.capacity=capacity;
        this.directory=Path.GetFullPath(directory);
        this.maxGenerations=maxGenerations;
        this.clock=clock;
        witness=Path.Combine(guard,"review.head");
        var path=Path.Combine(directory,"review.bin");
        foreach (var file in new[]{path,witness})
            if (File.Exists(file) && File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException();
        if (create)
        {
            if (Checkpoint.StrictHead<Mark>(witness)!=null) throw new InvalidDataException();
            Directory.CreateDirectory(directory);
            Directory.CreateDirectory(guard);
        }
        if (create) CheckFiles(-1);
        streams.Add(new FileStream(path,create?FileMode.CreateNew:FileMode.Open,FileAccess.ReadWrite,FileShare.None));
        try
        {
            if (create)
            {
                head=Initial(Guid.NewGuid(),period);
                Checkpoint.SaveStrict(witness,new Mark(head,null));
            }
            else
            {
                var mark=Checkpoint.StrictHead<Mark>(witness)??throw new InvalidDataException();
                var saved=mark.Committed;
                if (saved.Revision<minimumRevision || saved.Period!=period || saved.Id==Guid.Empty ||
                    saved.Generation<0 || saved.Generation>=maxGenerations || saved.Length<0 || saved.Length>capacity ||
                    mark.Intent is {Length:0 or >FrameLimit}) throw new InvalidDataException();
                var target=mark.Intent==null?null:Wire.Decode<Change>(mark.Intent).StartsGeneration;
                if (target!=null && target!=saved.Generation+1) throw new InvalidDataException();
                var rotating=target!=null;
                CheckFiles(saved.Generation+(rotating?1:0));
                head=Initial(saved.Id,period);
                for (int i=0;i<=saved.Generation;i++)
                {
                    if (i>0) Advance(false);
                    var last=i==saved.Generation;
                    var length=last?saved.Length:log.Length;
                    var pending=last && !rotating && mark.Intent!=null?4+mark.Intent.Length:0;
                    if (length>capacity || length==0 && saved.Generation!=0 ||
                        log.Length<length || log.Length-length>pending) throw new InvalidDataException();
                    ReadFrames(length,cancel);
                }
                if (head!=saved) throw new InvalidDataException();
                cancel.ThrowIfCancellationRequested();
                if (mark.Intent!=null) Finish(mark.Intent,rotating,true);
            }
        }
        catch (JsonException ex) { Dispose(); throw new InvalidDataException("Повреждён реестр U07.",ex); }
        catch { Dispose(); throw; }
    }

    static string Name(int index)=>index==0?"review.bin":FormattableString.Invariant($"review.{index:D4}.bin");

    void CheckFiles(int last)
    {
        if (last>=maxGenerations) throw new InvalidDataException();
        var allowed=Enumerable.Range(0,last+1).Select(Name).ToHashSet(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(directory,"review*.bin"))
            if (!allowed.Contains(Path.GetFileName(file))) throw new InvalidDataException();
    }

    void Advance(bool create)
    {
        int next=head.Generation+1;
        if (next>=maxGenerations || head.Length==0 || log.Length!=head.Length) throw new InvalidDataException();
        var path=Path.Combine(directory,Name(next));
        if (!create && (!File.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)))
            throw new InvalidDataException();
        streams.Add(new FileStream(path,create?FileMode.CreateNew:FileMode.Open,FileAccess.ReadWrite,FileShare.None));
        head=head with {Generation=next,Length=0};
    }

    void ReadFrames(long length,CancellationToken cancel)
    {
        Span<byte> size=stackalloc byte[4];
        while (log.Position<length)
        {
            cancel.ThrowIfCancellationRequested();
            if (length-log.Position<4) throw new InvalidDataException();
            log.ReadExactly(size);
            int n=BinaryPrimitives.ReadInt32LittleEndian(size);
            if (n is <=0 or >FrameLimit || n>length-log.Position) throw new InvalidDataException();
            var bytes=new byte[n];
            log.ReadExactly(bytes);
            Replay(bytes);
        }
    }

    internal void SeparateArchive(string archive)
    {
        SshHistoryGuard.Separate(archive,Path.GetDirectoryName(log.Name)!);
        SshHistoryGuard.Separate(archive,Path.GetDirectoryName(witness)!);
    }

    static Head Initial(Guid id,SshPeriod period)=>new(id,period,period.RevisionBase,0,
        FieldArchive.Digest(JsonSerializer.SerializeToUtf8Bytes(new {id,period},Wire.Options)),period.FromUtc);

    static void CheckTarget(SshInventoryTarget target,string role,int id,long epoch)
    {
        var b=target.Expected;
        var source=target.Source;
        if (source.Role!=role || source.Id<=0 || source.Epoch!=epoch || source.Endpoint!=b.Endpoint ||
            b.Target!=id || b.PeerConfirmed || b.Path=="unknown") throw new InvalidDataException();
        SshEvidence.ValidateBinding(b,false);
    }

    void Validate(Change e)
    {
        var period=periods[^1];
        if ((e.Kind=="period")!=(e.Successor!=null) || e.KeepThrough!=null &&
            (e.Kind!="receipt" || !periods.Any(x=>x.RetainUntilUtc==e.KeepThrough))) throw new InvalidDataException();
        if (e.Parent!=head.Digest || e.Revision!=checked(head.Revision+1) || e.Time.Offset!=TimeSpan.Zero ||
            e.Time<head.Time || e.Time>=period.RetainUntilUtc) throw new InvalidDataException();
        switch (e.Kind,e.Plan,e.Scheduled,e.Receipt,e.Cancel)
        {
            case ("period",null,null,null,null):
                var next=e.Successor!;
                if (next.FromUtc.Offset!=TimeSpan.Zero || next.UntilUtc.Offset!=TimeSpan.Zero ||
                    next.RetainUntilUtc.Offset!=TimeSpan.Zero || next.FromUtc!=period.UntilUtc ||
                    e.Time>next.FromUtc || next.FromUtc>=next.UntilUtc || next.UntilUtc>next.RetainUntilUtc ||
                    next.RetainUntilUtc<=period.RetainUntilUtc || next.RevisionBase!=period.RevisionBase)
                    throw new InvalidDataException();
                break;
            case ("plan",{Slot:null} row,{ } at,null,null):
                var p=row.Inventory.Plan;
                var a=row.Inventory.Vad;
                var b=row.Inventory.Control;
                if (at.Offset!=TimeSpan.Zero || at<e.Time || at>=period.UntilUtc ||
                    at<p.FromUtc || at>=p.UntilUtc || plans.ContainsKey(row.Key) ||
                    a.Source.Id==b.Source.Id || a.Source.Endpoint==b.Source.Endpoint ||
                    a.Expected.Trust==b.Expected.Trust || p.Vad==p.Control ||
                    epochs.TryGetValue(p.Epoch,out var old) && old!=Identity(row.Inventory))
                    throw new InvalidDataException();
                _=new SshAttemptIndex(e.Revision,true,[row]);
                CheckTarget(a,"vad",p.Vad,p.Epoch);
                CheckTarget(b,"control",p.Control,p.Epoch);
                break;
            case ("receipt",null,null,{ } r,null):
                if (r.Node==Guid.Empty || r.Part==null || r.Sha256==null || !Store.ValidId(r.Part) ||
                    !Store.ValidId(r.Sha256) || expected.ContainsKey((r.Node,r.Part))) throw new InvalidDataException();
                break;
            case ("restored",null,null,{ } restored,null):
                if (!expected.TryGetValue((restored.Node,restored.Part),out var prior) || prior!=restored)
                    throw new InvalidDataException();
                break;
            case ("cancel",null,null,null,{ } key):
                if (!plans.TryGetValue(key,out var planned) || !Retained(planned.Scheduled,e.Time) || cancelled.Contains(key)) throw new InvalidDataException();
                break;
            case ("review",null,null,null,null): break;
            default: throw new InvalidDataException();
        }
    }

    void Replay(byte[] bytes)
    {
        var e=Wire.Decode<Change>(bytes);
        if (e.StartsGeneration!=(head.Length==0 && head.Generation>0?(int?)head.Generation:null))
            throw new InvalidDataException();
        Validate(e);
        if (e.Plan is { } row)
        {
            var c=row.Inventory;
            epochs[c.Plan.Epoch]=Identity(c);
            plans.Add(row.Key,(row,e.Scheduled!.Value));
            assignments.Add(row.Key,(e.Revision,e.Scheduled.Value));
        }
        if (e.Successor!=null) periods.Add(e.Successor);
        if (e.Kind=="receipt" && e.Receipt is { } r)
        {
            expected.Add((r.Node,r.Part),r);
            admissions.Add(r,(e.Revision,e.Time));
            keep.Add((r.Node,r.Part),e.KeepThrough??PeriodAt(e.Time).RetainUntilUtc);
        }
        if (e.Cancel is { } key) cancelled.Add(key);
        head=head with {Revision=e.Revision,Length=checked(head.Length+4+bytes.Length),
            Digest=FieldArchive.Digest(bytes),Time=e.Time};
    }

    void Finish(byte[] bytes,bool rotate,bool recovering=false)
    {
        if (rotate)
        {
            Advance(!recovering || !File.Exists(Path.Combine(directory,Name(head.Generation+1))));
            Interrupt?.Invoke(3);
        }
        if (log.Length<head.Length || log.Length-head.Length>bytes.Length+4) throw new InvalidDataException();
        if (bytes.Length is 0 or >FrameLimit || head.Length>capacity-4-bytes.Length) throw new InvalidDataException();
        var frame=new byte[bytes.Length+4];
        BinaryPrimitives.WriteInt32LittleEndian(frame,bytes.Length);
        bytes.CopyTo(frame,4);
        var prefix=new byte[checked((int)(log.Length-head.Length))];
        log.Position=head.Length;
        log.ReadExactly(prefix);
        if (!frame.AsSpan().StartsWith(prefix)) throw new InvalidDataException();
        Replay(bytes);
        log.Write(frame.AsSpan(prefix.Length));
        log.Flush(true);
        Interrupt?.Invoke(2);
        Checkpoint.SaveStrict(witness,new Mark(head,null));
    }

    Change Next(string kind,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (faulted || log.Length!=head.Length || Checkpoint.StrictHead<Mark>(witness)!=new Mark(head,null))
            throw new InvalidDataException();
        var now=clock.GetUtcNow();
        if (now<head.Time || now>=periods[^1].RetainUntilUtc) throw new InvalidDataException();
        return new(checked(head.Revision+1),head.Digest,now,kind);
    }

    void Commit(Change change,CancellationToken cancel)
    {
        Validate(change);
        var bytes=JsonSerializer.SerializeToUtf8Bytes(change,Wire.Options);
        var rotate=head.Length>capacity-4-bytes.Length;
        if (rotate && head.Generation+1<maxGenerations && head.Length>0)
        {
            CheckFiles(head.Generation);
            bytes=JsonSerializer.SerializeToUtf8Bytes(change with { StartsGeneration=head.Generation+1 },Wire.Options);
        }
        else if (rotate) throw new IOException("Исчерпана квота поколений U07.");
        if (bytes.Length>FrameLimit || bytes.Length+4>capacity)
            throw new IOException("Недостаточно места в реестре U07.");
        cancel.ThrowIfCancellationRequested();
        faulted=true;
        // Once the intent is durable, finish it even if the request disconnects.
        Checkpoint.SaveStrict(witness,new Mark(head,bytes));
        Interrupt?.Invoke(1);
        Finish(bytes,rotate);
        faulted=false;
    }

    // Authorize contiguous windows explicitly before their first scheduled rounds.
    // This does not authorize an observer or issue a plan.
    internal void PrepareNext(SshPeriod successor,CancellationToken cancel=default)
    {
        lock(gate)
        {
            var change=Next("period",cancel);
            if (periods.Contains(successor)) return;
            Commit(change with { Successor=successor },cancel);
        }
    }

    internal void Schedule(SshClientRound plan,DateTimeOffset at,CancellationToken cancel=default)
    {
        lock(gate)
        {
            var change=Next("plan",cancel);
            if (plans.TryGetValue(plan.Key,out var old))
            {
                if (old!=(plan,at) || cancelled.Contains(plan.Key) || !Retained(at,change.Time)) throw new InvalidDataException();
                return;
            }
            Commit(change with { Plan=plan,Scheduled=at },cancel);
        }
    }

    internal void Cancel(SshRoundKey key,CancellationToken cancel=default)
    {
        lock(gate)
        {
            var change=Next("cancel",cancel);
            if (!cancelled.Contains(key)) Commit(change with { Cancel=key },cancel);
        }
    }

    // A conflicting retry must not occupy the vacant path of a lost archive.
    internal void CheckRestore(StorageReceipt receipt)
    {
        lock(gate)
        {
            if (faulted || expected.TryGetValue((receipt.Node,receipt.Part),out var prior) && prior!=receipt)
                throw new InvalidDataException();
        }
    }

    // Only after verified storage, before the final ACK is exposed to the client.
    internal void Confirm(StorageReceipt receipt,CancellationToken cancel=default,bool restored=false)
        =>ConfirmPart(receipt,null,cancel,restored);

    internal void ConfirmPart(StorageReceipt receipt,IReadOnlySet<SshRoundKey>? rounds,
        CancellationToken cancel=default,bool restored=false)
    {
        lock(gate)
        {
            var change=Next("receipt",cancel);
            if (expected.TryGetValue((receipt.Node,receipt.Part),out var prior))
            {
                if (prior!=receipt) throw new InvalidDataException();
                if (restored) Commit(change with { Kind="restored",Receipt=receipt },cancel);
                return;
            }
            var until=PeriodAt(change.Time).RetainUntilUtc;
            if (rounds is { Count:>0 })
            {
                DateTimeOffset? last=null;
                foreach (var key in rounds)
                {
                    if (key.Node!=receipt.Node) throw new InvalidDataException();
                    // A bound round owns its original window, even on late delivery.
                    // Unplanned measurements conservatively retain the receipt
                    // through the admission window. They cannot create a plan.
                    var end=plans.TryGetValue(key,out var row)?
                        PeriodAt(row.Scheduled).RetainUntilUtc:until;
                    if (last==null || end>last) last=end;
                }
                until=last!.Value;
            }
            Commit(change with { Receipt=receipt,KeepThrough=until },cancel);
        }
    }

    // Each read may see a changed archive even when no new receipt has arrived.
    // Allocate a fresh revision before handing off to Pilot. Do not hold a lock over I/O there.
    internal SshReviewBatch Capture(CancellationToken cancel=default)
    {
        lock(gate)
        {
            var change=Next("review",cancel);
            var expired=plans.Where(x=>!Retained(x.Value.Scheduled,change.Time)).Select(x=>x.Key).ToFrozenSet();
            var rows=plans.Values.Where(x=>x.Scheduled<=change.Time && !expired.Contains(x.Row.Key))
                .Select(x=>x.Row).ToArray();
            var parts=expected.Where(x=>change.Time<keep[x.Key]).Select(x=>x.Value).ToArray();
            var stops=cancelled.Where(k=>plans[k].Scheduled<=change.Time && !expired.Contains(k)).ToArray();
            Commit(change,cancel);
            return new(head.Revision,Array.AsReadOnly(rows),Array.AsReadOnly(parts),Array.AsReadOnly(stops))
                { Expired=expired,Historical=expected.Where(x=>change.Time>=keep[x.Key]).ToFrozenDictionary(),
                    Assignments=assignments.ToFrozenDictionary(),
                    Admissions=parts.ToFrozenDictionary(r=>r,r=>admissions[r]) };
        }
    }

    internal bool IsCurrent(long revision)
    {
        lock(gate)
        {
            var now=Next("review",default).Time;
            return head.Revision==revision && PeriodAt(head.Time)==PeriodAt(now) &&
                !periods.Any(p=>p.RetainUntilUtc>head.Time && p.RetainUntilUtc<=now) &&
                !plans.Values.Any(x=>x.Scheduled>head.Time && x.Scheduled<=now);
        }
    }

    public void Dispose()
    {
        lock(gate) { faulted=true; foreach (var stream in streams) stream.Dispose(); }
    }
}
