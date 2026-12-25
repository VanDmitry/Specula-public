using Specula.Delivery;

namespace Specula.Receiver;

internal sealed record SshArchiveReview(SshAttemptIndex Index,SshReviewBatch Batch,
    long ArchiveRevision,object Owner)
{
    internal IReadOnlyList<SshRoundKey> Cancelled=>Batch.Cancelled;
}

public sealed partial class Store
{
    long archiveRevision;
    readonly object reviewOwner=new();
    internal SshReviewLedger? ReviewLedger
    {
        get;
        init
        {
            if (value!=null && !central) throw new InvalidOperationException();
            value?.SeparateArchive(root);
            field=value;
        }
    }

    internal SshArchiveReview ReviewSshArchive(CancellationToken cancel=default)
    {
        var ledger=ReviewLedger??throw new InvalidOperationException();
        var batch=ledger.Capture(cancel);
        long stamp;
        lock (write) stamp=archiveRevision;
        var index=RebuildSshIndex(batch.Revision,batch.Plans,batch.Expected,cancel,batch);
        var review=new SshArchiveReview(index,batch,stamp,reviewOwner);
        if (!IsCurrent(review)) throw new IOException("SSH review changed during rebuild.");
        return review;
    }

    internal bool IsCurrent(SshArchiveReview review)
    {
        lock (write)
            return !lease.SafeFileHandle.IsClosed && ReferenceEquals(review.Owner,reviewOwner) && archiveRevision==review.ArchiveRevision &&
                ReviewLedger?.IsCurrent(review.Index.Revision)==true;
    }

    internal bool VerifyReview(SshArchiveReview review,CancellationToken cancel)
    {
        if (!IsCurrent(review)) return false;
        var b=review.Batch;
        var actual=RebuildSshIndex(b.Revision,b.Plans,b.Expected,cancel,b);
        return actual.Digest==review.Index.Digest && IsCurrent(review);
    }

    // The control plane supplies a historical schedule and an independent manifest.
    // Reconstructing the expected set from surviving files would hide deletions.
    internal SshAttemptIndex RebuildSshIndex(long revision,IEnumerable<SshClientRound> plans,
        IEnumerable<StorageReceipt> expected,CancellationToken cancel=default)
        =>RebuildSshIndex(revision,plans,expected,cancel,null);

    private SshAttemptIndex RebuildSshIndex(long revision,IEnumerable<SshClientRound> plans,
        IEnumerable<StorageReceipt> expected,CancellationToken cancel,SshReviewBatch? batch)
    {
        if (!central) throw new InvalidOperationException();
        cancel.ThrowIfCancellationRequested();
        long stamp;
        lock (write) stamp=archiveRevision;
        var schedule=new Dictionary<SshRoundKey,SshClientRound>();
        foreach (var plan in plans)
            if (plan.Slot!=null || !schedule.TryAdd(plan.Key,plan)) throw new InvalidDataException();
        var manifest=new Dictionary<(Guid Node,string Part),StorageReceipt>();
        foreach (var receipt in expected)
        {
            if (receipt.Node==Guid.Empty || !ValidId(receipt.Part) || !ValidId(receipt.Sha256))
                throw new InvalidDataException();
            var key=(receipt.Node,receipt.Part);
            if (!manifest.TryAdd(key,receipt) && manifest[key]!=receipt) throw new InvalidDataException();
        }

        bool complete=true;
        var historical=new HashSet<(Guid Node,string Part)>();
        // An omitted observer could contest a supposedly unique server event.
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            cancel.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(Path.GetFileName(dir),"N",out var node)) continue;
            if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
            foreach (var file in Directory.EnumerateFiles(dir,"*.gz*"))
            {
                cancel.ThrowIfCancellationRequested();
                var name=Path.GetFileName(file);
                if (name.Length<64 || name[64..] is not (".gz" or ".gz.ack"))
                {
                    complete=false;
                    continue;
                }
                var part=name[..64];
                if (manifest.ContainsKey((node,part))) continue;
                if (batch==null || !batch.Historical.ContainsKey((node,part))) complete=false;
                else historical.Add((node,part));
            }
        }

        // An expired part may be absent. Any remaining file must still match
        // its own receipt. Never decompress expired observations for analysis.
        foreach (var (node,part) in historical)
        {
            cancel.ThrowIfCancellationRequested();
            var path=Blob(node,part);
            if (!File.Exists(path) || !File.Exists(path+".ack") || File.Exists(path+".hold"))
            {
                complete=false;
                continue;
            }
            var ack=Wire.Decode<StorageReceipt>(Read(path+".ack",65536));
            if (!batch!.MatchesHistorical(node,part,ack,Read(path,FieldArchive.MaxWire)))
                throw new InvalidDataException();
        }

        var rows=schedule.Values.ToList();
        var seen=new HashSet<Guid>();
        foreach (var receipt in manifest.Values)
        {
            cancel.ThrowIfCancellationRequested();
            var path=Blob(receipt.Node,receipt.Part);
            if (!File.Exists(path) || !File.Exists(path+".ack") || File.Exists(path+".hold"))
            {
                complete=false;
                continue;
            }
            if (Wire.Decode<StorageReceipt>(Read(path+".ack",65536))!=receipt) throw new InvalidDataException();
            var bytes=Read(path,FieldArchive.MaxWire);
            if (FieldArchive.Digest(bytes)!=receipt.Sha256) throw new InvalidDataException();
            var slots=new List<SshSlot>();
            foreach (var id in FieldArchive.Verify(bytes,receipt.Node,slots))
                if (!seen.Add(id)) throw new InvalidDataException();
            foreach (var slot in slots)
            {
                if (batch!=null && !batch.PlannedBeforeReceipt(slot.Key,receipt)) throw new InvalidDataException();
                if (batch!=null && !batch.Include(slot.Key)) continue;
                if (!schedule.TryGetValue(slot.Key,out var plan)) throw new InvalidDataException();
                rows.Add(plan with {Slot=slot});
            }
        }
        var result=new SshAttemptIndex(revision,complete,rows);
        cancel.ThrowIfCancellationRequested();
        lock (write)
            if (stamp!=archiveRevision) throw new IOException("Archive changed during SSH review.");
        return result;

        static byte[] Read(string path,int limit)
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
            using var stream=File.OpenRead(path);
            if (stream.Length<1 || stream.Length>limit) throw new InvalidDataException();
            var buffer=new byte[(int)stream.Length];
            stream.ReadExactly(buffer);
            return buffer;
        }
    }
}
