using System.Runtime.Versioning;
using System.Security.Cryptography;
using Specula.Delivery;

namespace Specula;

// The local provisioner supplies already verified, observer-specific bindings in
// memory. No parser for remote Config, delivery credentials or command lines.
[SupportedOSPlatform("windows")]
internal sealed partial class LocalActivation : IDisposable
{
    readonly RuntimeState home;
    readonly Guid node;
    readonly DateTimeOffset consent;
    readonly Settings previous;
    readonly Settings next;
    readonly byte[] metrics;
    readonly byte[]? awg;
    byte[]? xray;
    bool disposed;
    bool installed;
    internal bool NeedsDnsChoice => next.DnsName!=null && (installed
        ? !LocalObservation.HasLocalChoice(home,next)
        : LocalObservation.BindingTransition(home,previous,next)==null);
    internal Policy Preview(int version,int uploadHours) =>
        Policy.FromLocal(next,version,DateTimeOffset.UtcNow,uploadHours);

    LocalActivation(RuntimeState home,RestrictedMetrics.Binding keys,Settings previous,Settings next,
        byte[] metrics,byte[]? awg)
    {
        this.home=home;
        node=keys.Node;
        consent=keys.ConsentUtc;
        this.previous=previous;
        this.next=next;
        this.metrics=metrics;
        this.awg=awg;
    }

    static void CheckOwner(RuntimeState home,Guid node,DateTimeOffset consent)
    {
        var decision=home.Consent;
        if (home.Identity?.NodeId!=node || !RuntimeState.Permitted(decision,node,DateTimeOffset.UtcNow) ||
            decision!.AcceptedAtUtc!=consent) throw new UnauthorizedAccessException();
    }

    internal static Task<LocalActivation> PrepareAsync(RuntimeState home,RestrictedMetrics.Binding keys,
        AwgSession.Permit? permit,CancellationToken token) => PrepareCore(home,keys,permit,null,token);

    internal static Task<LocalActivation> PrepareWorkingAsync(RuntimeState home,HttpsTarget target,
        CancellationToken token) => PrepareHttpsAsync(home,target,false,token);

    internal static Task<LocalActivation> PrepareDirectAsync(RuntimeState home,HttpsTarget target,
        CancellationToken token) => PrepareHttpsAsync(home,target,true,token);

    static async Task<LocalActivation> PrepareHttpsAsync(RuntimeState home,HttpsTarget target,bool direct,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(target);
        token.ThrowIfCancellationRequested();
        var prior=Settings.Load(home.Config);
        if (prior.Ssh is not { Restricted:true, MetricsSlot:{ } slot } ||
            target.ConnectAddress==null || target.SocksAddress!=null ||
            (direct ? prior.Direct!=null || prior.Working==null || target.InterfaceIndex is not >0 || target.SourceAddress==null
                    : prior.Working!=null || target.InterfaceIndex!=null || target.SourceAddress!=null))
            throw new InvalidDataException();
        var node=home.Identity?.NodeId ?? throw new UnauthorizedAccessException();
        var file=RestrictedMetrics.FileName(home,slot);
        if(File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        var keys=RestrictedMetrics.Open(File.ReadAllBytes(file),node,slot);
        try
        {
            var plan=await PrepareCore(home,keys,null,direct?null:target,token,direct?target:null);
            if(plan.previous==prior) return plan;
            plan.Dispose();
            throw new InvalidDataException();
        }
        finally { CryptographicOperations.ZeroMemory(keys.PrivateKey); }
    }

    internal static async Task<LocalActivation> PrepareXrayAsync(RuntimeState home,XraySession.Permit permit,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var prior=Settings.Load(home.Config);
        CheckOwner(home,permit.Node,permit.ConsentUtc);
        if(prior.Ssh is not { Restricted:true,MetricsSlot:{ } slot } || prior.Working==null ||
            !XraySession.Valid(permit,prior.Working,DateTimeOffset.UtcNow) || !XraySession.Physical(permit) ||
            File.Exists(XraySession.FileName(home,permit.Slot))) throw new InvalidDataException();
        var file=RestrictedMetrics.FileName(home,slot);
        if(File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        var keys=RestrictedMetrics.Open(File.ReadAllBytes(file),permit.Node,slot);
        try
        {
            var plan=await PrepareCore(home,keys,null,null,token,xraySlot:permit.Slot);
            try
            {
                if(plan.previous!=prior) throw new InvalidDataException();
                plan.xray=XraySession.Seal(permit);
                plan.CheckPermit();
                return plan;
            }
            catch { plan.Dispose(); throw; }
        }
        finally { CryptographicOperations.ZeroMemory(keys.PrivateKey); }
    }

    static async Task<LocalActivation> PrepareCore(RuntimeState home,RestrictedMetrics.Binding keys,
        AwgSession.Permit? permit,HttpsTarget? working,CancellationToken token,HttpsTarget? direct=null,Guid? xraySlot=null)
    {
        token.ThrowIfCancellationRequested();
        CheckOwner(home,keys.Node,keys.ConsentUtc);
        if (!File.Exists(home.Config)) throw new InvalidDataException();
        var previous=Settings.Load(home.Config);
        LocalObservation.ValidateTargets(previous);
        // Installing SSH alone must not silently discard a working AWG binding.
        if (previous.AwgBinding!=null && permit==null && direct==null && working==null && xraySlot==null)
            throw new InvalidOperationException();
        var slot=Guid.NewGuid();
        var next=previous with {
            Ssh=new SshTarget(keys.Host,"specula-metrics",SshTarget.MetricsStore){MetricsSlot=slot},
            AwgBinding=permit?.Binding ?? previous.AwgBinding,
            XrayBinding=xraySlot ?? previous.XrayBinding,
            Direct=direct ?? previous.Direct,
            Working=working ?? previous.Working
        };
        LocalObservation.ValidateTargets(next);
        if (!LocalObservation.IsBindingChange(previous,next)) throw new InvalidDataException();
        var encrypted=RestrictedMetrics.Seal(keys,slot);
        byte[]? awg=null;
        try
        {
            var check=RestrictedMetrics.Open(encrypted,keys.Node,slot);
            try
            {
                if(check.Node!=keys.Node || check.ConsentUtc!=keys.ConsentUtc || check.Host!=keys.Host ||
                    !check.Client.AsSpan().SequenceEqual(keys.Client) || !check.Server.AsSpan().SequenceEqual(keys.Server) ||
                    !CryptographicOperations.FixedTimeEquals(check.PrivateKey,keys.PrivateKey))
                    throw new InvalidDataException();
            }
            finally { CryptographicOperations.ZeroMemory(check.PrivateKey); }
            if (permit!=null)
            {
                var pair=await AwgSession.PrepareAsync(home,keys,permit,token);
                CryptographicOperations.ZeroMemory(pair.Metrics);
                awg=pair.Awg;
            }
            token.ThrowIfCancellationRequested();
            CheckOwner(home,keys.Node,keys.ConsentUtc);
            if (!File.Exists(home.Config) || Settings.Load(home.Config)!=previous) throw new InvalidDataException();
            return new(home,keys,previous,next,encrypted,awg);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(encrypted);
            if(awg!=null) CryptographicOperations.ZeroMemory(awg);
            throw;
        }
    }

    static void CheckPaused(RuntimeState home,Guid node,DateTimeOffset consent,Settings expected,Settings proposed)
    {
        CheckOwner(home,node,consent);
        if (home.Mode!="paused" || ObservationControl.HasLease(home) ||
            !File.Exists(home.Config) || Settings.Load(home.Config)!=expected ||
            PendingProposal(home,node)) throw new InvalidOperationException();
        var policy=new PolicyFile(home,node);
        if (Participation.Load(home) is { } member)
        {
            if (!member.HasConsent(home)) throw new UnauthorizedAccessException();
            var effective=policy.Effective(proposed);
            if ((effective with {Configuration=proposed.Configuration})!=proposed)
                throw new InvalidDataException("Сначала согласуйте полный состав профиля с политикой центра.");
        }
    }

    static bool PendingProposal(RuntimeState home,Guid node)
    {
        var path=home.PathFor("proposal");
        if (!File.Exists(path)) return false;
        var proposal=Checkpoint.Current<Proposal>(path);
        return proposal?.Node!=node || proposal.Config==null ||
            proposal!=Checkpoint.Current<Proposal>(home.PathFor("evaluated"));
    }

    void CheckPermit()
    {
        if (xray!=null)
        {
            var p=XraySession.Open(xray,node,next.XrayBinding!.Value);
            if(p.ConsentUtc!=consent || !XraySession.Valid(p,next.Working!,DateTimeOffset.UtcNow) ||
               !XraySession.Physical(p)) throw new InvalidDataException();
        }
        if (awg==null) return;
        var id=next.AwgBinding!.Value;
        var permit=AwgSession.Open(awg,node,id);
        try
        {
            var now=DateTimeOffset.UtcNow;
            if (permit.Node!=node || permit.Binding!=id || permit.ConsentUtc!=consent ||
                permit.MetricsHost!=next.Ssh!.Host || permit.IssuedUtc>now || permit.UntilUtc<=now.AddSeconds(15) ||
                !AwgSession.Valid(permit) || !AwgSession.Physical(permit) || File.Exists(home.PathFor("awg-unresolved")))
                throw new InvalidDataException();
        }
        finally { CryptographicOperations.ZeroMemory(permit.Request); }
    }

    // A settings replacement is the only commit point. New encrypted blobs have
    // immutable unique names. A retry may reuse only identical, complete bytes.
    static FileStream Hold(string path,byte[] cipher)
    {
        if(!File.Exists(path))
        {
            string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            using(var output=File.Open(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                output.Write(cipher);
                output.Flush(true);
            }
            File.Move(temp,path,false);
        }
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        var input=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        try
        {
            if (input.Length!=cipher.Length ||
                !CryptographicOperations.FixedTimeEquals(SHA256.HashData(input),SHA256.HashData(cipher)))
                throw new InvalidDataException();
            return input;
        }
        catch { input.Dispose(); throw; }
    }

    internal void ApplyPaused() => Change(false);
    internal void RestorePaused() => Change(true);

    void Change(bool restore)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        if (installed!=restore) throw new InvalidOperationException();
        var expected=restore?next:previous;
        var proposed=restore?previous:next;
        foreach(var path in new[]{home.Root,Path.GetDirectoryName(home.ConsentPath)!,home.Config})
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        // Hold both decisions against replacement until after the atomic switch.
        // No control/consent file is written, and no collection is started here.
        using var control=File.OpenRead(home.PathFor("control"));
        using var terms=File.OpenRead(home.ConsentPath);
        CheckPaused(home,node,consent,expected,proposed);
        if (!restore) CheckPermit();
        bool retain=!restore && previous.DnsName!=null;
        using var choice=retain?File.OpenRead(home.PathFor("dns-choice")):null;
        using var membership=File.Exists(home.PathFor("participation"))?File.OpenRead(home.PathFor("participation")):null;
        var digest=retain ? LocalObservation.BindingTransition(home,previous,next)
            ?? throw new UnauthorizedAccessException() : null;
        using var ssh=restore?null:Hold(RestrictedMetrics.FileName(home,next.Ssh!.MetricsSlot),metrics);
        using var fresh=restore || awg==null?null:Hold(AwgSession.FileName(home,next.AwgBinding!.Value),awg);
        using var proxy=restore || xray==null?null:Hold(XraySession.FileName(home,next.XrayBinding!.Value),xray);
        using var transition=digest==null?null:Hold(LocalObservation.TransitionPath(home,next.Ssh!.MetricsSlot!.Value),digest);
        using var recovery=HoldRecovery(home,node,consent,previous,next,create:!restore);
        CheckPaused(home,node,consent,expected,proposed);
        if (!restore) CheckPermit();
        if (digest!=null && (LocalObservation.BindingTransition(home,previous,next) is not { } verified ||
            !CryptographicOperations.FixedTimeEquals(digest,verified))) throw new UnauthorizedAccessException();
        RuntimeState.SaveConfig(home.Config,proposed,expected);
        installed=!restore;
    }

    public void Dispose()
    {
        disposed=true;
        if(xray!=null) CryptographicOperations.ZeroMemory(xray);
        CryptographicOperations.ZeroMemory(metrics);
        if(awg!=null) CryptographicOperations.ZeroMemory(awg);
    }
}
