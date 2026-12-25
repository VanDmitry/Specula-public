using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Specula.Delivery;

namespace Specula;

internal sealed partial class LocalActivation
{
    // The slot in settings is the commit marker. Uncommitted records are
    // unreachable. Never search backups, load a caller-selected file, or
    // recover a credential, decision, contact clock or transmission token.
    sealed record Recovery(int Schema,Guid Node,DateTimeOffset ConsentUtc,Guid Slot,
        string? ParticipationHash,string ActiveHash,Settings Previous);

    static readonly JsonSerializerOptions RecordOptions=new(Wire.Options){IgnoreReadOnlyProperties=true};
    // Anonymous recipient descriptors have read-only properties. The storage
    // serializer would omit all of them and hash the same empty object.
    static string Digest<T>(T value)=>Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(value,Wire.Options)));
    static string? Membership(RuntimeState home)=>Participation.Load(home) is { } member
        ? Digest(new {member.Node,member.Receiver,member.Terms,member.ConsentUtc,member.RegisteredUtc,member.JoinedUtc})
        : null;
    internal static string RecoveryPath(RuntimeState home,Guid slot) =>
        Path.ChangeExtension(home.PathFor("binding-rollback-"+slot.ToString("N")),".dpapi");
    static byte[] RecoveryEntropy(Guid node,Guid slot) =>
        Encoding.ASCII.GetBytes($"Specula/binding-rollback-1/{node:N}/{slot:N}");

    static Recovery DecodeRecovery(FileStream input,Guid node,Guid slot)
    {
        if(input.Length is <1 or >131072) throw new InvalidDataException();
        byte[] cipher=new byte[input.Length];
        input.Position=0;
        input.ReadExactly(cipher);
        var plain=ProtectedData.Unprotect(cipher,RecoveryEntropy(node,slot),DataProtectionScope.CurrentUser);
        try { return Wire.Decode<Recovery>(plain); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    static FileStream OpenRecovery(string path)
    {
        if(File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        return File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read);
    }

    static FileStream HoldRecovery(RuntimeState home,Guid node,DateTimeOffset consent,
        Settings previous,Settings next,bool create)
    {
        Guid slot=next.Ssh?.MetricsSlot ?? throw new InvalidDataException();
        var path=RecoveryPath(home,slot);
        var record=new Recovery(1,node,consent,slot,Membership(home),Digest(next),previous);
        FileStream input;
        if(create && !File.Exists(path))
        {
            var plain=JsonSerializer.SerializeToUtf8Bytes(record,RecordOptions);
            try
            {
                var cipher=ProtectedData.Protect(plain,RecoveryEntropy(node,slot),DataProtectionScope.CurrentUser);
                input=Hold(path,cipher);
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        else input=OpenRecovery(path);
        try
        {
            if(DecodeRecovery(input,node,slot)!=record) throw new InvalidDataException();
            return input;
        }
        catch { input.Dispose(); throw; }
    }

    // Local operator only. A damaged new credential must not prevent rollback.
    // The same checks cover inspection and restoration after the preparer exits.
    internal static void RecoverPaused(RuntimeState home,bool apply)
    {
        foreach(var path in new[]{home.Root,Path.GetDirectoryName(home.ConsentPath)!,home.Config})
            if(File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        using var control=File.OpenRead(home.PathFor("control"));
        using var terms=File.OpenRead(home.ConsentPath);
        using var membership=File.Exists(home.PathFor("participation"))?File.OpenRead(home.PathFor("participation")):null;
        var node=home.Identity?.NodeId ?? throw new InvalidDataException();
        var consent=home.Consent?.AcceptedAtUtc ?? throw new UnauthorizedAccessException();
        CheckOwner(home,node,consent);
        var current=Settings.Load(home.Config);
        LocalObservation.ValidateTargets(current);
        if(current.Ssh is not { Restricted:true,MetricsSlot:{ } slot }) throw new InvalidOperationException();
        using var input=OpenRecovery(RecoveryPath(home,slot));
        var record=DecodeRecovery(input,node,slot);
        var previous=record.Previous;
        if(record.Schema!=1 || record.Node!=node || record.ConsentUtc!=consent || record.Slot!=slot ||
            record.ParticipationHash!=Membership(home) || record.ActiveHash!=Digest(current) || previous==null ||
            !LocalObservation.IsBindingChange(previous,current))
            throw new InvalidDataException();
        LocalObservation.ValidateTargets(previous);
        CheckPaused(home,node,consent,current,previous);
        if(apply) RuntimeState.SaveConfig(home.Config,previous,current);
    }
}
