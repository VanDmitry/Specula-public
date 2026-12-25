using System.Text.Json;

namespace Specula.Delivery;

public enum ContactNotice { None, Ask, Stopped, Restored }
public enum ContactChoice { Continue, Pause, Resume }

public sealed record CentreReceipt(Guid Node, Guid Beat, DateTimeOffset ReadUtc);
public sealed record StorageReceipt(Guid Node, string Part, string Sha256);
public sealed record ContactGap(DateTimeOffset SinceUtc,DateTimeOffset DetectedUtc);
public sealed record ContactState(Guid Node, DateTimeOffset StartedUtc, DateTimeOffset? ConfirmedUtc = null,
    bool Asked = false, bool Expired = false, bool Restored = false, ContactNotice Pending = ContactNotice.None,
    DateTimeOffset? StoppedUtc = null)
{
    public CentreReceipt? LastReceipt { get; init; }
    public ContactGap? LastGap { get; init; }
    public Guid? FreshArchiveBeat { get; init; }
    public Guid? SshDetailsBeat { get; init; }
    public Guid? TimeoutPhaseBeat { get; init; }
    public Guid? AwgTimingBeat { get; init; }
    public Guid? AwgHandshakeBeat { get; init; }
    internal bool AcceptsAwgHandshake(DateTimeOffset joined) =>
        AcceptsAwgTiming(joined) && AwgHandshakeBeat==FreshArchiveBeat;
    internal bool AcceptsAwgTiming(DateTimeOffset joined) =>
        AcceptsAwg(joined) && AwgTimingBeat==FreshArchiveBeat;
    internal bool AcceptsTimeoutPhase(DateTimeOffset joined) =>
        AcceptsAwg(joined) && TimeoutPhaseBeat==FreshArchiveBeat;
    internal bool AcceptsSshDetails(DateTimeOffset joined) =>
        AcceptsAwg(joined) && SshDetailsBeat==FreshArchiveBeat;
    internal bool AcceptsAwg(DateTimeOffset joined) => !Expired && FreshArchiveBeat is { } id &&
        id!=Guid.Empty && LastReceipt?.Beat==id && LastReceipt.Node==Node &&
        ConfirmedBeatSentUtc>=joined && ConfirmedUtc>=ConfirmedBeatSentUtc;
    public DateTimeOffset? ConfirmedBeatSentUtc { get; init; }
    public DateTimeOffset Anchor => ConfirmedUtc ?? StartedUtc;
    public DateTimeOffset NoticeKey => Expired && StoppedUtc.HasValue ? StoppedUtc.Value : Anchor;
    public static readonly TimeSpan ClockTolerance = TimeSpan.FromMinutes(2);

    // Evaluate before accepting incoming receipts as well as before starting any probe.
    // A long sleep followed by a successful exchange cannot auto-resume observation.
    public ContactState Evaluate(DateTimeOffset now)
    {
        if (now < Anchor) throw new InvalidDataException("Проверьте часы узла.");
        var age = now - Anchor;
        // Keep legacy Ask readable, but never turn an unanswered notice into
        // a participant decision. Persist the gap even on immediate reconnection.
        var current = Pending==ContactNotice.Ask ? this with { Pending=ContactNotice.None } : this;
        if (age>TimeSpan.FromDays(7) && LastGap?.SinceUtc!=Anchor)
            current=current with { LastGap=new(Anchor,now) };
        if (age > TimeSpan.FromDays(30))
            return Expired && !Restored ? current : current with { Expired = true, Restored = false,
                Pending = ContactNotice.Stopped, StoppedUtc = now };
        return current;
    }

    public ContactState Confirm(CentreReceipt receipt, Guid expectedBeat, DateTimeOffset sentUtc, DateTimeOffset now)
    {
        var current = Evaluate(now);
        if (receipt.Node != Node || receipt.Beat == Guid.Empty || receipt.Beat != expectedBeat ||
            receipt.ReadUtc.Offset != TimeSpan.Zero || sentUtc.Offset != TimeSpan.Zero || sentUtc < StartedUtc ||
            sentUtc > now || sentUtc <= ConfirmedBeatSentUtc || receipt.Beat == LastReceipt?.Beat ||
            sentUtc - receipt.ReadUtc > ClockTolerance || receipt.ReadUtc - now > ClockTolerance)
            return current;
        // A matched nonce proves the read happened between the local send and receipt.
        // Preserve the reported UTC, but never start a local timer outside that interval.
        var confirmed = receipt.ReadUtc < sentUtc ? sentUtc : receipt.ReadUtc > now ? now : receipt.ReadUtc;
        if (confirmed <= Anchor) return current;
        bool restored = current.Expired && confirmed >= current.StoppedUtc;
        return (current with { ConfirmedUtc = confirmed, LastReceipt = receipt, FreshArchiveBeat=null, SshDetailsBeat=null,
            TimeoutPhaseBeat=null,
            AwgTimingBeat=null, AwgHandshakeBeat=null,
            ConfirmedBeatSentUtc = sentUtc, Asked = false,
            Restored = restored, Pending = restored ? ContactNotice.Restored :
                current.Expired ? current.Pending : ContactNotice.None }).Evaluate(now);
    }

}

// One writer in the headless process. A corrupt file must never reset the registration date.
internal sealed class ContactClock(RuntimeState home, Guid node, DateTimeOffset registeredUtc)
{
    private readonly string _file = home.PathFor("central-contact");

    internal ContactState Load()
    {
        if (node == Guid.Empty || registeredUtc <= DateTimeOffset.UnixEpoch || registeredUtc.Offset != TimeSpan.Zero)
            throw new InvalidDataException();
        if (!File.Exists(_file)) return new(node, registeredUtc);
        var state = Checkpoint.Current<ContactState>(_file);
        if (state == null || state.Node != node || state.StartedUtc != registeredUtc ||
            state.Anchor < registeredUtc || state.Expired != (state.StoppedUtc != null) ||
            state.Restored && !state.Expired || !Enum.IsDefined(state.Pending))
            throw new InvalidDataException("Состояние связи повреждено.");
        return state;
    }

    internal ContactState Change(Func<ContactState, ContactState> apply)
    {
        var before = Load();
        var after = apply(before);
        if (before != after || !File.Exists(_file))
            Checkpoint.Replace(_file, JsonSerializer.SerializeToUtf8Bytes(after, Json.Options));
        // This local operator record is separate from the Field archive. Old
        // receivers must not be sent a fabricated "asked" or "continue" row.
        if (after.LastGap is { } gap)
        {
            var path=home.PathFor(FormattableString.Invariant($"centre-gap-{gap.SinceUtc.UtcTicks}"));
            try
            {
                if (!File.Exists(path)) Checkpoint.Replace(path,JsonSerializer.SerializeToUtf8Bytes(gap,Json.Options));
            }
            catch(Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // LastGap is already durable. Retry this secondary record on
                // the next cycle without preventing delivery or a new receipt.
            }
        }
        return after;
    }
}
