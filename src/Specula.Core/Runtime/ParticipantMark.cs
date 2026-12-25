using System.Text.Json;

namespace Specula;

// The GUI submits a typed note. Only the existing collector writes to the journal.
internal sealed record ParticipantMark(Guid Id, Guid Node, DateTimeOffset At, string Code)
{
    internal static string FileName(RuntimeState home) => home.PathFor("participant-mark");
    internal static void Record(RuntimeState home, string code)
    {
        if (home.Identity is not { } identity || !home.CanCollect(identity.NodeId) ||
            code is not ("interruption_noticed" or "recovery_noticed" or "marker") ||
            Delivery.Participation.Active(home) is { } member && member.Clock(home).Load().Evaluate(DateTimeOffset.UtcNow).Expired)
            throw new InvalidOperationException();
        var note=new ParticipantMark(Guid.NewGuid(),identity.NodeId,DateTimeOffset.UtcNow,code);
        string file=FileName(home);
        string temp=file+"."+note.Id.ToString("N")+".tmp";
        try
        {
            Checkpoint.Replace(temp,JsonSerializer.SerializeToUtf8Bytes(note,Json.Options));
            File.Move(temp,file);
        }
        finally { File.Delete(temp); }
    }
}
