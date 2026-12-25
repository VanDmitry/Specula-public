using Specula.Delivery;

namespace Specula.Receiver;

// The centre supplies the roster. A station cannot nominate its group or advance
// another station. No metadata or package is signed by a relay.
internal sealed class ReleaseRollout
{
    sealed record Row(Guid Node,ReleaseGroup Group,UpdateState? State=null);
    sealed record Progress(Version Target,Row[] Rows,bool Halted);
    readonly Lock sync=new();
    readonly string file;
    Progress progress;

    internal ReleaseRollout(string file,Version target,IReadOnlyDictionary<Guid,ReleaseGroup> stations)
    {
        if (stations.ContainsKey(Guid.Empty) || stations.Values.Any(g=>!Enum.IsDefined(g)) ||
            Enum.GetValues<ReleaseGroup>().Any(g=>!stations.Values.Contains(g))) throw new InvalidDataException();
        this.file=file;
        progress=Checkpoint.StrictHead<Progress>(file)??new(target,stations.Select(s=>new Row(s.Key,s.Value)).ToArray(),false);
        if (progress.Target!=target || progress.Rows.Length!=stations.Count ||
            progress.Rows.Any(r=>!stations.TryGetValue(r.Node,out var group) || r.Group!=group))
            throw new InvalidDataException();
    }

    internal void Bind(Version target,bool existing)
    {
        lock(sync)
        {
            if (progress.Target!=target) throw new InvalidDataException();
            if (Checkpoint.StrictHead<Progress>(file)==null)
            {
                if (existing) throw new InvalidDataException();
                Checkpoint.SaveStrict(file,progress);
            }
        }
    }

    internal ReleaseGroup? Open
    {
        get
        {
            lock(sync) return progress.Halted?null:progress.Rows.Where(r=>r.State?.Phase!="verified")
                .Select(r=>(ReleaseGroup?)r.Group).Min();
        }
    }

    internal bool Eligible(Guid node,ReleaseManifest manifest)
    {
        lock(sync) return progress.Target==manifest.Version && Open==manifest.Group &&
            progress.Rows.Any(r=>r.Node==node && r.Group==manifest.Group && r.State==null);
    }

    internal UpdateState? Status(Guid node)
    {
        lock(sync) return progress.Rows.Single(r=>r.Node==node).State;
    }

    internal bool Report(Guid authenticatedNode,UpdateState update)
    {
        lock(sync)
        {
            var row=progress.Rows.SingleOrDefault(r=>r.Node==authenticatedNode);
            if (row==null || update.Group!=row.Group || update.Target!=progress.Target ||
                update.AtUtc.Offset!=TimeSpan.Zero || update.Phase is not
                ("staging" or "starting" or "verified" or "restoring" or "restored" or "blocked") ||
                update.Error is not (null or "launch" or "verification" or "truncated" or "package" or "space" or
                    "interrupted" or "stage" or "stage_interrupted" or "recovery_interrupted" or "ineligible") ||
                update.Phase=="verified" && (update.Current!=progress.Target || update.Error!=null)) return false;
            if (row.State==update) return true;
            if (row.State?.Phase=="verified" || row.State?.AtUtc>update.AtUtc ||
                Open!=row.Group && !(row.State?.Phase=="restoring" && update.Phase is "restored" or "blocked"))
                return false;
            var next=progress with
            {
                Rows=progress.Rows.Select(r=>r==row?r with { State=update }:r).ToArray(),
                Halted=progress.Halted || update.Phase is "blocked" or "restoring" or "restored"
            };
            Checkpoint.SaveStrict(file,next);
            progress=next;
            return true;
        }
    }
}
