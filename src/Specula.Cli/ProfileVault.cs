using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;

namespace Specula.Delivery;

// A dedicated, per-user directory. One self-contained atomic image per slot.
// No checkpoint rotation here: retired ciphertext must not be copied to backups.
[SupportedOSPlatform("windows")]
internal sealed class ProfileVault : IProfileVault, IDisposable
{
    sealed record Entry(Grant Order, byte[] Cipher);
    sealed record Image(long Floor, Entry? Selected, Entry? Candidate, bool Activating,
        ProfileStatus? Last=null,long Highest=0,bool RequireDecision=false);
    sealed record Launch(Grant Order,long Started,DateTimeOffset Deadline,TimeSpan Duration);
    readonly Dictionary<Method,Launch> launches=[];
    readonly TimeProvider? awgClock,xrayClock;
    TimeProvider? Clock(Method protocol) => protocol==Method.Awg ? awgClock : xrayClock;
    static readonly TimeSpan launchWindow=TimeSpan.FromSeconds(30);
    readonly string root;
    readonly Guid registration;
    readonly FileStream writer;

    internal ProfileVault(string directory, Guid registration,TimeProvider? awgClock=null,TimeProvider? xrayClock=null)
    {
        if (!Path.IsPathFullyQualified(directory) || registration==Guid.Empty) throw new InvalidDataException();
        this.registration=registration;
        this.awgClock=awgClock;
        this.xrayClock=xrayClock;
        root=Path.Combine(directory,registration.ToString("N"));
        using var identity=WindowsIdentity.GetCurrent();
        var user=identity.User ?? throw new UnauthorizedAccessException();
        var acl=new DirectorySecurity();
        acl.SetAccessRuleProtection(true,false);
        acl.AddAccessRule(new FileSystemAccessRule(user,FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
        var folder=new DirectoryInfo(root);
        folder.Create(acl);
        if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            !user.Equals(folder.GetAccessControl().GetOwner(typeof(SecurityIdentifier))))
            throw new UnauthorizedAccessException();
        folder.SetAccessControl(acl);
        writer=File.Open(Path.Combine(root,"vault.lock"),FileMode.OpenOrCreate,FileAccess.Write,FileShare.None);
        try { if (File.Exists(WithdrawalFile)) ClearOwnedSecrets(); }
        catch { writer.Dispose(); throw; }
    }

    public void Dispose() => writer.Dispose();

    sealed record Identity(Enrollment Device, byte[] Proof, byte[] Token, long Version, byte[]? Pending);
    string IdentityFile => Path.Combine(root,"device.dpapi");
    string WithdrawalFile => Path.Combine(root,"withdrawn");

    void EnsureActive()
    {
        ObjectDisposedException.ThrowIf(writer.SafeFileHandle.IsClosed,this);
        if (File.Exists(WithdrawalFile)) throw new UnauthorizedAccessException();
    }

    void ClearPendingKeys()
    {
        foreach (var path in Directory.EnumerateFiles(root,"*.pending"))
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(path),"N",out _)) File.Delete(path);
    }

    void ClearOwnedSecrets()
    {
        File.Delete(IdentityFile);
        ClearPendingKeys();
        foreach (var path in Directory.EnumerateFiles(root,"*.dpapi"))
        {
            var pair=Path.GetFileNameWithoutExtension(path).Split('-');
            if (pair.Length==2 && int.TryParse(pair[0],out var target) && target>0 &&
                pair[1] is "Awg" or "Xray") File.Delete(path);
        }
    }

    // Called after stopping this registration's sessions. Keep the durable local
    // decision even when no network is available for the optional notification.
    internal void Withdraw()
    {
        ObjectDisposedException.ThrowIf(writer.SafeFileHandle.IsClosed,this);
        Checkpoint.Replace(WithdrawalFile,[1]);
        ClearOwnedSecrets();
    }

    // A receipt may describe only the open, exclusively owned registration.
    // Enumeration failures must propagate to the supervisor as uncertainty.
    internal bool WithdrawAndVerify(Guid expected)
    {
        if (registration!=expected) return false;
        Withdraw();
        if (File.ReadAllBytes(WithdrawalFile) is not [1]) return false;
        foreach (var path in Directory.EnumerateFiles(root))
        {
            var name=Path.GetFileName(path);
            if (name.Equals("device.dpapi",StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".pending",StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith("-Awg.dpapi",StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith("-Xray.dpapi",StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    void StoreIdentity(Identity state)
    {
        EnsureActive();
        var plain=JsonSerializer.SerializeToUtf8Bytes(state,Wire.Options);
        try
        {
            Checkpoint.Replace(IdentityFile,ProtectedData.Protect(plain,registration.ToByteArray(),
                DataProtectionScope.CurrentUser));
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    Identity LoadIdentity()
    {
        EnsureActive();
        if (writer.SafeFileHandle.IsClosed || new FileInfo(IdentityFile).Length>16384 ||
            File.GetAttributes(IdentityFile).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        var plain=ProtectedData.Unprotect(File.ReadAllBytes(IdentityFile),registration.ToByteArray(),
            DataProtectionScope.CurrentUser);
        try
        {
            var state=Wire.Decode<Identity>(plain);
            if (state.Device.Registration!=registration || state.Proof.Length!=32 || state.Token.Length!=32 ||
                state.Pending is { Length:not 32 }) throw new InvalidDataException();
            return state;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    static DeliveryKey Key(long version,byte[] token) => new(version,
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(Convert.ToHexString(token)))));

    internal Enrollment Enroll(Guid node,Guid recipient,int terms,DateTimeOffset acceptedUtc,
        bool participation,bool transfer,bool awg,bool xray)
    {
        EnsureActive();
        if (!participation || !transfer || node==Guid.Empty || recipient==Guid.Empty || terms<1 ||
            acceptedUtc.Offset!=TimeSpan.Zero || acceptedUtc<=DateTimeOffset.UnixEpoch)
            throw new UnauthorizedAccessException();
        if (File.Exists(IdentityFile))
        {
            var saved=LoadIdentity().Device;
            if (saved.Node!=node || saved.Recipient!=recipient || saved.Terms!=terms || saved.AcceptedUtc!=acceptedUtc ||
                saved.Awg!=awg || saved.Xray!=xray) throw new InvalidDataException();
            return saved;
        }
        var proof=RandomNumberGenerator.GetBytes(32);
        var token=RandomNumberGenerator.GetBytes(32);
        var device=new Enrollment(node,registration,Convert.ToHexString(SHA256.HashData(proof)),awg,xray,
            acceptedUtc,recipient,terms,Key(1,token));
        StoreIdentity(new(device,proof,token,1,null));
        return device;
    }

    internal byte[] Proof() => LoadIdentity().Proof;
    internal string DeliveryToken() => Convert.ToHexString(LoadIdentity().Token);

    // Persist before sending. A retry after a lost response commits the same token.
    internal bool Rotate(ProfileChannel link)
    {
        var state=LoadIdentity();
        var pending=state.Pending??RandomNumberGenerator.GetBytes(32);
        if (state.Pending==null) StoreIdentity(state with { Pending=pending });
        var next=Key(checked(state.Version+1),pending);
        if (!link.Rotate(next)) return false;
        StoreIdentity(state with { Version=next.Version, Token=pending, Pending=null });
        return true;
    }

    string FileFor(Assignment slot)
    {
        EnsureActive();
        if (writer.SafeFileHandle.IsClosed || slot.Registration!=registration || slot.Target<=0 || !Enum.IsDefined(slot.Protocol))
            throw new InvalidDataException();
        return Path.Combine(root,FormattableString.Invariant($"{slot.Target}-{slot.Protocol}.dpapi"));
    }

    Image Read(Assignment slot)
    {
        var path=FileFor(slot);
        try
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
            using var file=File.OpenRead(path);
            if (file.Length is <1 or >524288) throw new InvalidDataException();
            var bytes=new byte[file.Length];
            file.ReadExactly(bytes);
            return Wire.Decode<Image>(ProtectedData.Unprotect(bytes,JsonSerializer.SerializeToUtf8Bytes(slot),
                DataProtectionScope.CurrentUser));
        }
        catch (FileNotFoundException) { return new(0,null,null,false); }
    }

    void Save(Assignment slot, Image image)
    {
        // Encrypt the selection and revocation floor as well as the individual entries.
        if (Clock(slot.Protocol)!=null)
            image=image with {RequireDecision=true};
        var bytes=JsonSerializer.SerializeToUtf8Bytes(image,Wire.Options);
        var cipher=ProtectedData.Protect(bytes,JsonSerializer.SerializeToUtf8Bytes(slot),DataProtectionScope.CurrentUser);
        Checkpoint.Replace(FileFor(slot),cipher);
    }

    static byte[] Open(Entry entry) => ProtectedData.Unprotect(entry.Cipher,
        JsonSerializer.SerializeToUtf8Bytes(entry.Order),DataProtectionScope.CurrentUser);

    public void Prepare(Grant order,ReadOnlySpan<byte> material)
    {
        var state=Read(order.Slot);
        if (material.Length is <1 or >65536 || order.Generation<=state.Floor ||
            order.Generation is <1 or >9007199254740991 || order.Operation==Guid.Empty ||
            order.UntilUtc.Offset!=TimeSpan.Zero || order.UntilUtc<=DateTimeOffset.UnixEpoch ||
            state.Selected?.Order.Generation>=order.Generation && state.Selected.Order!=order ||
            state.Candidate?.Order.Generation>=order.Generation && state.Candidate.Order!=order)
            throw new InvalidDataException();
        // A retry over a different path cannot replace bytes under the same grant.
        var existing=state.Candidate?.Order==order ? state.Candidate :
            state.Selected?.Order==order ? state.Selected : null;
        if (existing!=null)
        {
            var stored=Open(existing);
            try
            {
                if (!CryptographicOperations.FixedTimeEquals(stored,material)) throw new InvalidDataException();
                return;
            }
            finally { CryptographicOperations.ZeroMemory(stored); }
        }
        var raw=material.ToArray();
        try
        {
            var entry=new Entry(order,ProtectedData.Protect(raw,JsonSerializer.SerializeToUtf8Bytes(order),
                DataProtectionScope.CurrentUser));
            var check=Open(entry);
            try { if (!CryptographicOperations.FixedTimeEquals(raw,check)) throw new InvalidDataException(); }
            finally { CryptographicOperations.ZeroMemory(check); }
            Save(order.Slot,state with { Candidate=entry });
        }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    public void Activate(Grant order)
    {
        var state=Read(order.Slot);
        if (state.Selected?.Order==order)
        {
            // Only explicit reconciliation of the pending operation may clear the latch.
            if (state.Activating) throw new InvalidDataException();
            return;
        }
        if (state.Candidate?.Order!=order || order.Generation<=state.Floor) throw new InvalidDataException();
        Save(order.Slot,state with { Activating=true });
    }

    public void Confirm(Grant order)
    {
        var state=Read(order.Slot);
        if (state.Selected?.Order==order && !state.Activating) return;
        if (!state.Activating || state.Candidate?.Order!=order) throw new InvalidDataException();
        Save(order.Slot,state with { Floor=order.Generation-1,Selected=state.Candidate,Candidate=null,Activating=false });
    }

    public bool Installed(Grant order)
    {
        var s=Read(order.Slot);
        return (s.Activating?s.Candidate:s.Selected)?.Order==order;
    }

    public Grant? Candidate(Assignment slot) => Read(slot).Candidate?.Order;

    public void Discard(Grant order)
    {
        var s=Read(order.Slot);
        if (s.Candidate?.Order==order) Save(order.Slot,s with { Candidate=null, Activating=false });
    }

    public bool Usable(Grant order)
    {
        var s=Read(order.Slot);
        return !s.Activating && s.Selected?.Order==order && s.Floor<order.Generation && Fresh(order,s);
    }

    internal byte[] ForProbe(Grant order, ProfileChecks checks, TimeProvider time)
    {
        var s=Read(order.Slot);
        if (!checks.Permitted || !Fresh(order,s) || s.Activating || s.Selected?.Order!=order ||
            order.Generation<=s.Floor || order.UntilUtc<=time.GetUtcNow()) throw new UnauthorizedAccessException();
        return Open(s.Selected);
    }

    public void Erase(Assignment slot,long through)
    {
        var s=Read(slot);
        if (through<=s.Floor) return;
        var keep=s.Selected?.Order.Generation>through;
        Save(slot,s with { Floor=through,Selected=keep?s.Selected:null,
            Candidate=s.Candidate?.Order.Generation>through?s.Candidate:null,
            Activating=s.Candidate?.Order.Generation>through && s.Activating });
    }

    bool Fresh(Grant g,Image image)
    {
        var clock=Clock(g.Slot.Protocol);
        if (clock==null) return !image.RequireDecision && image.Last==null;
        return launches.TryGetValue(g.Slot.Protocol,out var launch) && launch.Order==g &&
            image.Candidate==null && image.Highest==g.Generation && image.Last?.Gate=="ready" &&
            clock.GetUtcNow()<launch.Deadline && clock.GetElapsedTime(launch.Started)<launch.Duration;
    }

    internal Grant? LocalAwg() => Local(Method.Awg);
    internal Grant? LocalXray() => Local(Method.Xray);
    Grant? Local(Method protocol)
    {
        EnsureActive();
        string? only=null;
        foreach (var path in Directory.EnumerateFiles(root,$"*-{protocol}.dpapi"))
        {
            if (only!=null) throw new InvalidDataException();
            only=Path.GetFileName(path);
        }
        if (only==null) return null;
        if (!int.TryParse(only.Split('-')[0],out var target)) throw new InvalidDataException();
        var image=Read(new(registration,target,protocol));
        return (image.Candidate??image.Selected)?.Order;
    }

    // Serialized worker only. No persisted positive authorization. Even a successful
    // Bound reply merely commits local state until a new authenticated read succeeds.
    internal Grant? ResumeAwg(Guid recipient,Func<ProfileChecks> checks,IAwgRecoveryLink channel)
        => Resume(Method.Awg,recipient,checks,channel,channel.CurrentAwg);

    internal Grant? ResumeXray(Guid recipient,Func<ProfileChecks> checks,ProfileChannel channel)
        => Resume(Method.Xray,recipient,checks,channel,channel.CurrentXray);

    Grant? Resume(Method protocol,Guid recipient,Func<ProfileChecks> checks,IProfileLink channel,
        Func<ProfileOffer> read)
    {
        launches.Remove(protocol);
        var clock=Clock(protocol) ?? throw new InvalidOperationException();
        var device=LoadIdentity().Device;
        bool Allowed()=>checks() is {Permitted:true,RoundBoundary:true};
        if (!(protocol==Method.Awg ? device.Awg : device.Xray) || recipient!=device.Recipient || !Allowed()) return null;
        var agent=new ProfileAgent(registration,this,checks,clock);
        for (int pass=0;pass<2;pass++)
        {
            var started=clock.GetTimestamp();
            var began=clock.GetUtcNow();
            var offer=read();
            var status=offer.Status;
            if (status.Protocol!=protocol) throw new InvalidDataException();
            var slot=new Assignment(registration,status.Target,protocol);
            var state=Read(slot);
            status.Validate(state.Last);
            if (offer.Highest<state.Highest || offer.Highest<state.Floor ||
                status.Revision==state.Last?.Revision && offer.Highest!=state.Highest)
                throw new InvalidDataException();
            if (Local(protocol) is { } local)
            {
                if (local.Slot!=slot || local.Generation>offer.Highest) throw new InvalidDataException();
                // Prepare already owns the seed. An interrupted Staged can leave its temporary copy.
                if (protocol==Method.Awg) File.Delete(Path.Combine(root,local.Operation.ToString("N")+".pending"));
            }
            if (state.Last!=status || state.Highest!=offer.Highest)
                Save(slot,state with {Last=status,Highest=offer.Highest});
            var floor=offer.EraseThrough;
            if (status.Gate=="expired" || status.Server=="none" && offer.Pending==null)
                floor=offer.Highest;
            else if (status.Generation==offer.Highest && status.Generation>0)
                floor=Math.Max(floor,status.Generation-1);
            if (floor>0) Erase(slot,floor);
            if (protocol==Method.Awg && floor>0 && floor==offer.Highest) ClearPendingKeys();
            if (offer.EraseThrough>0)
            {
                if (!channel.Erased(slot,offer.EraseThrough)) throw new IOException();
                return null;
            }
            if (offer.Grant is not { } g || g.Generation!=offer.Highest || g!=Local(protocol)) return null;
            var deadline=g.UntilUtc<began+launchWindow ? g.UntilUtc : began+launchWindow;
            var duration=deadline-began;
            if (!Allowed() || clock.GetUtcNow()>=deadline || clock.GetElapsedTime(started)>=duration) return null;
            if (status.Gate=="ready" && offer.Pending==null && Installed(g))
            {
                Confirm(g);
                launches[protocol]=new(g,started,deadline,duration);
                if (agent.Usable(g)) return g;
                launches.Remove(protocol);
                return null;
            }
            if (pass!=0 || offer.Pending!=g.Generation || status.Gate!="waiting" ||
                Candidate(slot)!=g || !agent.Install(g,channel)) return null;
        }
        return null;
    }
}
