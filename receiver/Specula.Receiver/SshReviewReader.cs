using Specula.Delivery;

namespace Specula.Receiver;

// Resolve against the authorised history of the exact attempt, never the latest config.
internal sealed record SshReviewAssignment(SshInbox Inbox,SshVpnRevision? Awg,SshVpnRevision? Xray);

internal sealed partial class SshInbox
{
    internal sealed record SideProof(long Change,SshSourceHealth? Health);
    internal sealed record Proof(SideProof Vad,SideProof Control);

    internal async Task<Proof> ProofAsync(DateTimeOffset now,TimeSpan freshness,int budget,CancellationToken cancel)
    {
        async Task<SideProof> Read(int i)
        {
            if (!enabled(senders[i].Source)) return new(0,null);
            var (change,health)=await stores[i].ReviewStampAsync(now,freshness,budget,cancel);
            return new(change,health);
        }
        var values=await Task.WhenAll(Read(0),Read(1));
        return new(values[0],values[1]);
    }

    internal bool Unchanged(Proof proof,DateTimeOffset at,DateTimeOffset now,TimeSpan freshness)
    {
        bool Same(int i,SideProof side)
        {
            if (!enabled(senders[i].Source)) return side.Health==null;
            if (side.Health==null || stores[i].ReviewChange!=side.Change) return false;
            if (side.Health.ThroughUtc is not { } end) return true;
            return (at<end)==(now<end) && (at-end<freshness)==(now-end<freshness);
        }
        return now>=at && Same(0,proof.Vad) && Same(1,proof.Control);
    }
}

// One reader per history. CurrentAsync always rechecks physical evidence.
// A failed refresh never falls back to the last historical success.
internal sealed class SshReviewReader(Store store,SshReviewHistory history,TimeProvider clock,
    Func<bool> authorised,Func<SshRoundKey,SshReviewAssignment> assignment,
    TimeSpan freshness,double toleranceMs,double windowMs,int budgetMs)
{
    sealed record Input(SshArchiveReview Archive,DateTimeOffset At,
        Dictionary<SshRoundKey,SshReviewAssignment> Bindings,Dictionary<SshInbox,SshInbox.Proof> Sources);
    readonly SemaphoreSlim gate=new(1,1);
    Input? latest;
    SshArchiveReview? snapshot;

    bool Same(Input input,long revision)
    {
        if (!authorised() || input.Archive.Index.Revision!=revision ||
            !store.IsCurrent(input.Archive) || input.Bindings.Any(x=>assignment(x.Key)!=x.Value)) return false;
        var now=clock.GetUtcNow();
        return now>=input.At && input.Sources.All(x=>x.Key.Unchanged(x.Value,input.At,now,freshness));
    }

    async Task<bool> Verify(Input input,CancellationToken cancel)
    {
        var revision=input.Archive.Index.Revision;
        if (!Same(input,revision) || !store.VerifyReview(input.Archive,cancel)) return false;
        foreach (var (source,proof) in input.Sources)
            if (proof!=await source.ProofAsync(clock.GetUtcNow(),freshness,budgetMs,cancel)) return false;
        cancel.ThrowIfCancellationRequested();
        return Same(input,revision);
    }

    internal async Task<SshReviewVersion?> CurrentAsync(CancellationToken cancel=default)
    {
        if (!gate.Wait(0)) return null;
        try
        {
            cancel.ThrowIfCancellationRequested();
            if (latest!=null && await Verify(latest,cancel))
                return history.Current(r=>Same(latest,r));
            history.Invalidate();
            latest=null;
            return null;
        }
        catch { history.Invalidate(); latest=null; throw; }
        finally { gate.Release(); }
    }

    internal async Task<SshReviewVersion> RefreshAsync(CancellationToken cancel=default)
    {
        try { await gate.WaitAsync(cancel); }
        catch (OperationCanceledException) { history.Invalidate(); throw; }
        try
        {
            history.Invalidate();
            latest=null;
            if (!authorised()) throw new UnauthorizedAccessException();
            if (snapshot==null || !store.VerifyReview(snapshot,cancel))
                snapshot=store.ReviewSshArchive(cancel);
            var archive=snapshot;
            var at=clock.GetUtcNow();
            var bindings=archive.Index.Keys.ToDictionary(k=>k,assignment);
            var proofs=new Dictionary<SshInbox,SshInbox.Proof>();
            foreach (var source in bindings.Values.Select(v=>v.Inbox).Distinct())
                proofs.Add(source,await source.ProofAsync(at,freshness,budgetMs,cancel));
            var input=new Input(archive,at,bindings,proofs);
            Task<SshOperatorView> Review(SshRoundKey key,SshOperatorView? previous,CancellationToken ct)
            {
                var a=bindings[key];
                return a.Inbox.ReviewAsync(archive.Index,key,a.Awg,a.Xray,at,freshness,toleranceMs,
                    windowMs,budgetMs,previous,ct);
            }
            var result=await history.RefreshAsync(archive.Batch,archive.Index,Review,r=>Same(input,r),cancel);
            if (!await Verify(input,cancel)) throw new InvalidDataException();
            latest=input;
            return result;
        }
        catch { history.Invalidate(); throw; }
        finally { gate.Release(); }
    }
}
