using System.Security.Cryptography;
using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver;

internal sealed record SshClientRound(SshRoundKey Key,string Observer,SshInventory Inventory,SshSlot? Slot);

// Build once from a consistent centre read across ALL authenticated observers.
// No per-network partition: two different observers can claim the same event.
// Publish only after the whole snapshot has passed identity checks.
internal sealed class SshAttemptIndex
{
    internal sealed record Row(string Observer,SshInventory Inventory,SshSlot? Slot,string? Digest);
    readonly Dictionary<SshRoundKey,Row> rows=[];
    readonly Dictionary<(SshSource Source,string Tag),List<SshLeg>> clients=[];
    internal long Revision { get; }
    internal bool Complete { get; }
    internal string Digest { get; }
    internal IEnumerable<SshRoundKey> Keys=>rows.Keys;

    static SshSlot Freeze(SshSlot s)
    {
        var p=s.Pair;
        return s with { Pair=p with
        {
            Vad=p.Vad with {Phases=p.Vad.Phases.ToArray()},
            Control=p.Control with {Phases=p.Control.Phases.ToArray()}
        }};
    }

    internal Row Find(SshRoundKey key)
    {
        if (!rows.TryGetValue(key,out var row)) throw new InvalidDataException();
        return row.Slot==null?row:row with {Slot=Freeze(row.Slot)};
    }

    internal SshAttemptIndex(long revision,bool complete,IEnumerable<SshClientRound> rounds)
    {
        if (revision<=0) throw new InvalidDataException();
        Revision=revision;
        Complete=complete;
        var attempts=new HashSet<Guid>();
        var records=new HashSet<Guid>();
        foreach (var entry in rounds)
        {
            var (key,observer,catalog,slot)=entry;
            var plan=catalog.Plan;
            if (observer is not ("external" or "reference") ||
                key.Node==Guid.Empty || key.Session==Guid.Empty || key.Round==Guid.Empty ||
                plan.Epoch<=0 || plan.FromUtc.Offset!=TimeSpan.Zero || plan.UntilUtc.Offset!=TimeSpan.Zero ||
                plan.FromUtc>=plan.UntilUtc) throw new InvalidDataException();
            string? digest=null;
            if (slot!=null)
            {
                if (slot.Key!=key || slot.RecordId==Guid.Empty) throw new InvalidDataException();
                SshEvidence.Validate(slot.Pair);
                slot=Freeze(slot);
                digest=FieldArchive.Digest(JsonSerializer.SerializeToUtf8Bytes(slot,Wire.Options));
            }
            if (rows.TryGetValue(key,out var prior))
            {
                if (prior.Inventory!=catalog || prior.Observer!=observer ||
                    prior.Slot!=null && slot!=null && prior.Digest!=digest) throw new InvalidDataException();
                if (prior.Slot!=null || slot==null) continue;
            }
            rows[key]=new(observer,catalog,slot,digest);
            if (slot==null) continue;
            if (!records.Add(slot.RecordId)) throw new InvalidDataException();
            void Add(int index,SshInventoryTarget target,SshLeg leg)
            {
                if (!attempts.Add(leg.Attempt)) throw new InvalidDataException();
                var source=target.Source;
                if (leg.Tag==null || source.Role!=leg.Role || source.Id<=0 ||
                    SshInbox.Binding(index,source,plan,target,leg)!="verified") return;
                var bucket=(source,leg.Tag);
                if (!clients.TryGetValue(bucket,out var list)) clients.Add(bucket,list=[]);
                list.Add(leg);
            }
            Add(0,catalog.Vad,slot.Pair.Vad);
            Add(1,catalog.Control,slot.Pair.Control);
        }
        // Stable across replay order and identical retries. A revision must
        // designate exactly one set, including expected rounds without a pair.
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(complete?"complete"u8:"partial"u8);
        foreach (var (key,row) in rows.OrderBy(x=>x.Key.Node).ThenBy(x=>x.Key.Session).ThenBy(x=>x.Key.Round))
            hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(
                new {key,row.Observer,row.Inventory,row.Digest},Wire.Options));
        Digest=Convert.ToHexString(hash.GetHashAndReset());
    }

    // Only the distinction 0 / 1 / multiple matters. An uncertain competitor
    // vetoes uniqueness without asserting a second confirmed match.
    internal int Candidates(SshLeg current,SshSource source,SshServerEvent e,double toleranceMs)
    {
        if (!Complete || e.Tag==null || e.Tag!=current.Tag || source.Id!=e.Source || source.Role!=e.Role ||
            source.Epoch!=e.Epoch || source.Endpoint!=e.Endpoint ||
            !clients.TryGetValue((source,e.Tag),out var bucket)) return 0;
        bool found=false,uncertain=false;
        int count=0;
        foreach (var leg in bucket)
        {
            var fits=SshComparison.EventWindow(leg,e,toleranceMs);
            if (fits==null) uncertain=true;
            if (fits!=true) continue;
            if (current.Attempt==leg.Attempt) found=true;
            if (++count==2) return 2;
        }
        return found && !uncertain?1:0;
    }
}
