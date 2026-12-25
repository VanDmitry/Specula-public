namespace Specula.Delivery;

// A local stamp is persisted before I/O. It proves neither transmission nor
// non-delivery. A confirmed heartbeat also says nothing about archive receipts.
internal sealed record ContactSummary(DateTimeOffset? AttemptUtc,DateTimeOffset? ConfirmedUtc,
    int RecentWithoutConfirmation,bool WindowLimited,bool Stale,bool LongGap,bool ProtectiveStop)
{
    internal static ContactSummary Read(RuntimeState home,Participation link,DateTimeOffset now)
    {
        var path=home.PathFor("flight");
        var clock=link.Clock(home);
        var state=clock.Load();
        var flight=File.Exists(path) ? Checkpoint.Current<Flight>(path) ??
            throw new InvalidDataException() : new Flight(link.Node,[]);
        // A receipt racing this read may belong to a newer stamp. Retry on
        // the next explicit read instead of displaying incompatible snapshots.
        if (state!=clock.Load() || Participation.Load(home)!=link) throw new InvalidDataException();
        return Describe(state,flight,now);
    }

    internal static ContactSummary Describe(ContactState contact,Flight flight,DateTimeOffset now)
    {
        var recent=flight.Recent;
        var sent=contact.ConfirmedBeatSentUtc;
        if (flight.Node==Guid.Empty || flight.Node!=contact.Node || recent==null || recent.Length>288 ||
            contact.Anchor>now || contact.StartedUtc>contact.Anchor ||
            (sent==null)!=(contact.LastReceipt==null) || (sent==null)!=(contact.ConfirmedUtc==null) ||
            sent>contact.ConfirmedUtc || sent<contact.StartedUtc ||
            contact.LastReceipt is { } receipt && (receipt.Node!=contact.Node || receipt.Beat==Guid.Empty))
            throw new InvalidDataException();
        var ids=new HashSet<Guid>();
        DateTimeOffset? attempt=null;
        foreach (var item in recent)
        {
            if (item==null || item.Beat==Guid.Empty || !ids.Add(item.Beat) ||
                item.SentUtc.Offset!=TimeSpan.Zero || item.SentUtc<contact.StartedUtc ||
                item.SentUtc>now || item.SentUtc<=attempt ||
                (item.Beat==contact.LastReceipt?.Beat)!=(item.SentUtc==sent))
                throw new InvalidDataException();
            attempt=item.SentUtc;
        }
        if (sent!=null && (attempt==null || attempt<sent ||
            sent>=recent[0].SentUtc && !ids.Contains(contact.LastReceipt!.Beat)))
            throw new InvalidDataException();
        int tail=recent.Count(x=>sent==null || x.SentUtc>sent);
        return new(attempt,contact.ConfirmedUtc,tail,tail==288,
            now-contact.Anchor>DeliveryCycle.Cadence*2,now-contact.Anchor>TimeSpan.FromDays(7),
            contact.Evaluate(now).Expired);
    }

    internal string Display()
    {
        static string Time(DateTimeOffset? value)=>value?.ToOffset(TimeSpan.FromHours(3))
            .ToString("dd.MM.yyyy HH:mm:ss",System.Globalization.CultureInfo.InvariantCulture) ?? "нет";
        return $"Последняя отметка попытки маяка {Time(AttemptUtc)}\n"+
            $"Подтверждение чтения маяка {Time(ConfirmedUtc)}\n"+
            (ConfirmedUtc==null?"Попыток без подтверждения ":"Попыток после подтверждённого маяка ")+
            $"{(WindowLimited?"не менее ":"")}{RecentWithoutConfirmation}\n"+
            (ProtectiveStop?"Действует защитная остановка измерений. ":"")+
            (LongGap?"Более 7 суток без подтверждения центра. ":Stale?"Нет свежего подтверждения. ":"")+
            "Время МСК. Квитанции архивов проверяются отдельно.";
    }
}
