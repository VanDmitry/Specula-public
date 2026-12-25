namespace Specula.Delivery;

// C6 v1 is negotiated separately. These records are never sent inside a Pilot v1 heartbeat.
internal enum Method { Awg, Xray }
internal sealed record Assignment(Guid Registration, int Target, Method Protocol);
internal sealed record Grant(Assignment Slot, long Generation, Guid Operation, DateTimeOffset UntilUtc);
internal sealed record ProfileStatus(int Schema, int Target, Method Protocol, long Generation, long Revision,
    string Server, string Agent, string Gate)
{
    internal void Validate(ProfileStatus? previous=null)
    {
        if (Schema!=1 || Target<=0 || !Enum.IsDefined(Protocol) ||
            Generation is <0 or >9007199254740991 || Revision is <1 or >9007199254740991 ||
            Server is not ("none" or "provisioning" or "enabled" or "revoking" or "revoked" or "unknown") ||
            Agent is not ("unknown" or "absent" or "staged" or "bound" or "erased") ||
            Gate is not ("not_granted" or "unsupported" or "waiting" or "isolation_required" or "paused"
                or "expired" or "revoked" or "conflict" or "ready") ||
            Gate=="ready" && (Server!="enabled" || Agent!="bound" || Generation==0) ||
            Server is "revoking" or "revoked" && Gate!="revoked" ||
            Generation==0 && (Server is not ("none" or "unknown") || Agent is not ("unknown" or "absent")) ||
            previous!=null && (Target!=previous.Target || Protocol!=previous.Protocol ||
                Revision<previous.Revision || Revision==previous.Revision && this!=previous))
            throw new InvalidDataException();
    }
}

// The recipient, capability and consent checks come from the local application, never from Config.
internal sealed record ProfileChecks(bool Accepted, bool Paused, bool Stopped, bool Compatible,
    bool Isolated, bool RoundBoundary)
{
    internal bool Permitted => Accepted && !Paused && !Stopped && Compatible && Isolated;
}

internal interface IProfileVault
{
    void Prepare(Grant order, ReadOnlySpan<byte> material);
    void Activate(Grant order);
    void Confirm(Grant order);
    void Discard(Grant order);
    Grant? Candidate(Assignment slot);
    bool Usable(Grant order);
    bool Installed(Grant order);
    void Erase(Assignment slot, long through);
}

internal interface IProfileLink
{
    byte[] Fetch(Grant order);
    bool Staged(Grant order);
    bool Bound(Grant order);
    bool Erased(Assignment slot, long through);
}

// A device never accepts executable names or commands. The vault selects its own paths.
// In a split failure the newly selected binding cannot run until the centre confirms it.
internal sealed class ProfileAgent(Guid registration, IProfileVault vault, Func<ProfileChecks> checks,
    TimeProvider time)
{
    internal bool Install(Grant order, IProfileLink link)
    {
        bool Eligible() => registration == order.Slot.Registration && order.Slot.Target>0 &&
            Enum.IsDefined(order.Slot.Protocol) && order.Generation is >0 and <=9007199254740991 &&
            order.Operation!=Guid.Empty && order.UntilUtc.Offset==TimeSpan.Zero && order.UntilUtc > time.GetUtcNow()
            && checks().Permitted;
        if (!Eligible()) return false;
        // A crash after Prepare leaves an encrypted candidate. Reuse only the exact grant.
        if (!vault.Installed(order) && vault.Candidate(order.Slot)!=order)
        {
            var material = link.Fetch(order);
            try
            {
                if (!Eligible() || material.Length is < 1 or > 65536) return false;
                vault.Prepare(order,material);
            }
            finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(material); }
        }
        if (!Eligible() || !link.Staged(order) || !Eligible() || !checks().RoundBoundary) return false;
        vault.Activate(order);
        if (!Eligible() || !vault.Installed(order) || !link.Bound(order) || !Eligible()) return false;
        vault.Confirm(order);
        vault.Erase(order.Slot, order.Generation - 1);
        return true;
    }

    internal bool Usable(Grant order) => order.Slot.Registration==registration &&
        order.UntilUtc>time.GetUtcNow() && checks().Permitted && vault.Usable(order);

    // Run after a negotiated Pilot heartbeat, between rounds, on the selected route.
    // A failed sync leaves the cursor unchanged so the next normal beat reconciles it.
    readonly Dictionary<Assignment,ProfileStatus> seen=[];
    readonly Dictionary<Assignment,long> cursors=[];
    internal bool Synchronize(Assignment slot,long? notice,ProfileChannel channel)
    {
        if (slot.Registration!=registration || notice is not >0 ||
            checks() is not { Accepted:true, Paused:false, Stopped:false, RoundBoundary:true }) return false;
        if (cursors.TryGetValue(slot,out var cursor) && cursor>=notice) return cursor==notice;
        var offer=channel.Offer(slot.Protocol,slot.Target,seen.GetValueOrDefault(slot));
        seen[slot]=offer.Status;
        if (offer.EraseThrough>0)
        {
            if (!Erase(slot,offer.EraseThrough,channel)) return false;
        }
        else
        {
            if (vault.Candidate(slot) is { } abandoned && abandoned.Generation<=offer.Highest &&
                abandoned.Generation!=offer.Pending && abandoned!=offer.Grant)
                vault.Discard(abandoned);
            if (offer.Grant is { } grant)
            {
                if (!Usable(grant) && !Install(grant,channel)) return false;
            }
            else if (offer.Status.Server is "unknown" or "provisioning") return false;
        }
        cursors[slot]=notice.Value;
        return true;
    }

    internal bool Erase(Assignment slot, long through, IProfileLink link)
    {
        if (registration != slot.Registration || through < 1) return false;
        vault.Erase(slot,through);
        return checks() is { Accepted:true, Paused:false, Stopped:false } && link.Erased(slot,through);
    }
}
