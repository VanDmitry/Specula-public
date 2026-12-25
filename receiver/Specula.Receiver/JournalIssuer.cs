using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Specula.Delivery;

namespace Specula.Receiver;

// The engine must pin one incarnation, check exact ownership on every command,
// enforce deadlines independently and never report uncertainty as Missing.
// Only the isolated simulator currently implements this interface.
internal interface IDiagnosticEngine
{
    Guid Epoch { get; }
    bool Supports(Assignment slot);
    Presence Inspect(Grant order);
    void Install(Grant order,AwgClientKey? client);
    void Remove(Grant order);
    byte[] Material(Grant order);
    Traffic InspectTraffic(Admission admission);
    void Permit(Admission admission);
}

internal sealed record AwgClientKey(Guid Recipient,string PublicKey);

internal sealed class JournalIssuer : IProfileIssuer, IDisposable
{
    internal enum Step { Start, Plan, Installed, Deny, Removed, Allowing, Admitted, Pinned }
    // Omit null to keep the digest of journals written before admission support.
    sealed record Entry(long Index, Guid Epoch, string Previous, Step Step, Grant? Order,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] Admission? Admission=null,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] AwgClientKey? Client=null);
    readonly Lock sync = new();
    readonly Dictionary<Guid,(Grant Order,Step Step)> operations = [];
    readonly Dictionary<Assignment,long> high = [];
    readonly Dictionary<Guid,Admission> admissions = [];
    readonly Dictionary<Guid,AwgClientKey> clients = [];
    readonly IDiagnosticEngine engine;
    readonly TimeProvider clock;
    readonly string root, witness;
    readonly FileStream writer;
    Entry? head;
    bool stopped;

    // Explicit bootstrap only. A missing log after restart is not a blank server.
    internal JournalIssuer(string root, string witness, IDiagnosticEngine engine, TimeProvider clock,
        bool provision=false)
    {
        if (!Path.IsPathFullyQualified(root) || !Path.IsPathFullyQualified(witness) || engine.Epoch==Guid.Empty)
            throw new InvalidDataException();
        this.engine=engine;
        this.clock=clock;
        this.root=root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        this.witness=witness=Path.GetFullPath(witness);
        if (witness.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)
            || provision && (Directory.Exists(root) || File.Exists(witness))
            || !provision && (!Directory.Exists(root) || !File.Exists(witness)))
            throw new InvalidDataException();
        if (Directory.CreateDirectory(root).Attributes.HasFlag(FileAttributes.ReparsePoint)
            || Directory.CreateDirectory(Path.GetDirectoryName(witness)!).Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException();
        writer=File.Open(Path.Combine(root,"issuer.lock"),FileMode.OpenOrCreate,FileAccess.Write,FileShare.None);
        try
        {
            if (provision) Append(Step.Start,null);
            else Load();
            Reconcile();
        }
        catch { writer.Dispose(); throw; }
    }

    string PathFor(long index) => Path.Combine(root,FormattableString.Invariant($"{index:D16}.grant"));
    static string Digest(Entry? previous) => previous==null ? "" :
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(previous)));
    static Entry Read(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        return Checkpoint.Head<Entry>(path) ?? throw new InvalidDataException();
    }

    void Load()
    {
        var tip=Read(witness);
        foreach (var path in Directory.EnumerateFiles(root,"*.grant").Order(StringComparer.Ordinal))
        {
            if (path!=PathFor((head?.Index??0)+1)) throw new InvalidDataException();
            Apply(Read(path));
        }
        // Only a missing last file may be completed from the separate commit point.
        if (tip.Index==(head?.Index??0)+1)
        {
            Apply(tip);
            Checkpoint.Save(PathFor(tip.Index),tip);
        }
        else if (head!=tip) throw new InvalidDataException();
    }

    static bool Valid(Grant g) => g.Slot is { Target: >0 } slot && slot.Registration!=Guid.Empty &&
        Enum.IsDefined(slot.Protocol) && g.Operation!=Guid.Empty && g.Generation is >0 and <=9007199254740991 &&
        g.UntilUtc.Offset==TimeSpan.Zero && g.UntilUtc>DateTimeOffset.UnixEpoch;

    void Apply(Entry e)
    {
        if (e.Index!=checked((head?.Index??0)+1) || e.Epoch!=engine.Epoch || e.Previous!=Digest(head))
            throw new InvalidDataException();
        if ((e.Step is Step.Allowing or Step.Admitted)!=(e.Admission!=null) ||
            (e.Step==Step.Pinned)!=(e.Client!=null)) throw new InvalidDataException();
        if (head==null)
        {
            if (e.Step!=Step.Start || e.Order!=null) throw new InvalidDataException();
        }
        else
        {
            if (e.Order is not { } g || !Valid(g)) throw new InvalidDataException();
            if (operations.TryGetValue(g.Operation,out var previous))
            {
                if (previous.Order!=g || (previous.Step,e.Step) is not
                    ((Step.Pinned,Step.Plan) or (Step.Plan,Step.Installed) or (Step.Installed,Step.Allowing) or (Step.Allowing,Step.Admitted)
                    or (Step.Pinned or Step.Plan or Step.Installed or Step.Allowing or Step.Admitted,Step.Deny) or (Step.Deny,Step.Removed)))
                    throw new InvalidDataException();
                if (e.Admission is { } a)
                {
                    if (a.Order!=g || a.Recipient==Guid.Empty || a.Revision is <1 or >9007199254740991 ||
                        high[g.Slot]!=g.Generation || clients.TryGetValue(g.Operation,out var key) && key.Recipient!=a.Recipient)
                        throw new InvalidDataException();
                    if (e.Step==Step.Allowing) admissions.Add(g.Operation,a);
                    else if (admissions.GetValueOrDefault(g.Operation)!=a) throw new InvalidDataException();
                }
            }
            else
            {
                if (e.Step is not (Step.Pinned or Step.Plan or Step.Deny) || g.Generation<=high.GetValueOrDefault(g.Slot))
                    throw new InvalidDataException();
                if (e.Client is { } client)
                {
                    if (!NewKey(g,client)) throw new InvalidDataException();
                    clients.Add(g.Operation,client);
                }
                high[g.Slot]=g.Generation;
            }
            operations[g.Operation]=(g,e.Step);
        }
        head=e;
    }

    void Append(Step step, Grant? g,Admission? admission=null,AwgClientKey? client=null)
    {
        stopped=true;
        if (head!=null && (Read(witness)!=head || Read(PathFor(head.Index))!=head))
            throw new InvalidDataException();
        var e=new Entry(checked((head?.Index??0)+1),engine.Epoch,Digest(head),step,g,admission,client);
        if (File.Exists(PathFor(e.Index))) throw new InvalidDataException();
        Apply(e);
        Checkpoint.Save(witness,e);
        Checkpoint.Save(PathFor(e.Index),e);
        stopped=false;
    }

    public bool Safe(Assignment slot)
    {
        lock(sync)
        {
            if (stopped || head==null || head.Epoch!=engine.Epoch || !engine.Supports(slot)) return false;
            try
            {
                if (Read(witness)==head && Read(PathFor(head.Index))==head) return true;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException) { }
            // Do not continue from the in-memory view or a backup after losing the commit point.
            stopped=true;
            return false;
        }
    }

    bool Match(Grant g,out Step step)
    {
        step=Step.Start;
        if (!Valid(g)) return false;
        if (!operations.TryGetValue(g.Operation,out var row))
            return g.Generation>high.GetValueOrDefault(g.Slot);
        step=row.Step;
        return row.Order==g;
    }

    // An unconfirmed plan may resume only on positive evidence of absence.
    // Once Installed has been committed, disappearance never authorizes re-creation.
    public Presence Inspect(Grant g)
    {
        lock(sync)
        {
            if (!Match(g,out var step)) return Presence.Conflict;
            if (!Safe(g.Slot)) return Presence.Unknown;
            var actual=engine.Inspect(g);
            if (actual is Presence.Unknown or Presence.Conflict) return actual;
            if (step is Step.Start or Step.Pinned && actual==Presence.Enabled) return Presence.Conflict;
            if (step is Step.Deny or Step.Removed || actual==Presence.Retired || clock.GetUtcNow()>=g.UntilUtc
                || step is Step.Installed or Step.Allowing or Step.Admitted && actual==Presence.Missing)
                return FinishRemoval(g,step,actual);
            if (step==Step.Plan && actual==Presence.Enabled) Append(Step.Installed,g);
            return actual;
        }
    }

    bool NewKey(Grant g,AwgClientKey key) => g.Slot.Protocol==Method.Awg && key.Recipient!=Guid.Empty &&
        key.PublicKey is { Length:64 } hex && hex.All(char.IsAsciiHexDigit) && hex==hex.ToUpperInvariant() &&
        hex!=new string('0',64) && !clients.Values.Any(other=>other.PublicKey==hex);

    internal bool Pin(Grant g,AwgClientKey key)
    {
        lock(sync)
        {
            if (!Match(g,out var step) || !Safe(g.Slot) || g.UntilUtc<=clock.GetUtcNow() ||
                step is Step.Deny or Step.Removed) return false;
            if (step!=Step.Start) return high[g.Slot]==g.Generation && clients.GetValueOrDefault(g.Operation)==key;
            if (!NewKey(g,key) || Inspect(g)!=Presence.Missing ||
                operations.Values.Any(x=>x.Order.Slot==g.Slot && x.Step is Step.Pinned or Step.Plan or Step.Deny or Step.Allowing))
                return false;
            Append(Step.Pinned,g,client:key);
            return true;
        }
    }

    public void Create(Grant g)
    {
        lock(sync)
        {
            var presence=Inspect(g);
            if (presence==Presence.Enabled) return;
            if (presence!=Presence.Missing || !Match(g,out var step) ||
                step==Step.Plan && high[g.Slot]!=g.Generation) throw new InvalidOperationException();
            if (step is Step.Start or Step.Pinned)
            {
                if (operations.Values.Any(x=>x.Order!=g && x.Order.Slot==g.Slot && x.Step is Step.Pinned or Step.Plan or Step.Deny or Step.Allowing))
                    throw new InvalidOperationException();
                Append(Step.Plan,g);
            }
            if (clock.GetUtcNow()>=g.UntilUtc) throw new InvalidOperationException();
            engine.Install(g,clients.GetValueOrDefault(g.Operation));
            if (Inspect(g)!=Presence.Enabled) throw new IOException("Требуется сверка выдачи.");
        }
    }

    public Traffic InspectTraffic(Admission a)
    {
        lock(sync)
        {
            var g=a.Order;
            if (!Match(g,out _) || a.Recipient==Guid.Empty || a.Revision is <1 or >9007199254740991 ||
                admissions.TryGetValue(g.Operation,out var pinned) && pinned!=a) return Traffic.Conflict;
            var state=Inspect(g);
            if (state!=Presence.Enabled) return state switch
            {
                Presence.Conflict=>Traffic.Conflict,
                Presence.Unknown=>Traffic.Unknown,
                _=>Traffic.Closed
            };
            var observed=engine.InspectTraffic(a);
            if (observed!=Traffic.Open) return observed;
            if (pinned!=a) return Traffic.Conflict;
            return operations[g.Operation].Step==Step.Admitted ? Traffic.Open : Traffic.Unknown;
        }
    }

    // Reconcile never grants access on its own. Only the centre can replay
    // a still-current, authenticated device decision. Never reopen a lost gate.
    public Traffic Admit(Admission a)
    {
        lock(sync)
        {
            var g=a.Order;
            if (!Match(g,out var step) || high.GetValueOrDefault(g.Slot)!=g.Generation ||
                a.Recipient==Guid.Empty || a.Revision is <1 or >9007199254740991 ||
                clients.TryGetValue(g.Operation,out var key) && key.Recipient!=a.Recipient ||
                admissions.TryGetValue(g.Operation,out var pinned) && pinned!=a) return Traffic.Conflict;
            if (step!=Step.Installed && step!=Step.Allowing) return InspectTraffic(a);
            if (Inspect(g)!=Presence.Enabled) return Traffic.Unknown;
            var observed=engine.InspectTraffic(a);
            if (observed is Traffic.Unknown or Traffic.Conflict) return observed;
            if (step==Step.Installed)
            {
                if (observed!=Traffic.Closed) return Traffic.Conflict;
                Append(Step.Allowing,g,a);
            }
            if (observed==Traffic.Closed)
            {
                if (!Safe(g.Slot) || clock.GetUtcNow()>=g.UntilUtc) return Traffic.Closed;
                engine.Permit(a);
            }
            if (engine.InspectTraffic(a)!=Traffic.Open || Inspect(g)!=Presence.Enabled) return Traffic.Unknown;
            Append(Step.Admitted,g,a);
            return InspectTraffic(a);
        }
    }

    Presence FinishRemoval(Grant g, Step step, Presence actual)
    {
        if (step is not (Step.Deny or Step.Removed)) Append(Step.Deny,g);
        if (actual==Presence.Enabled)
        {
            engine.Remove(g);
            actual=engine.Inspect(g);
        }
        if (actual is not (Presence.Retired or Presence.Missing)) return Presence.Unknown;
        if (step!=Step.Removed) Append(Step.Removed,g);
        return Presence.Retired;
    }

    public void Retire(Grant g)
    {
        lock(sync)
        {
            if (!Match(g,out var step) || !Safe(g.Slot)) throw new InvalidOperationException();
            if (step==Step.Start && engine.Inspect(g)!=Presence.Missing) throw new InvalidOperationException();
            if (step is not (Step.Deny or Step.Removed)) Append(Step.Deny,g);
            if (Inspect(g)!=Presence.Retired) throw new IOException("Отзыв ожидает сверки.");
        }
    }

    internal void Reconcile()
    {
        lock(sync)
        {
            foreach (var (order,_) in operations.Values.ToArray()) Inspect(order);
        }
    }

    public byte[] ReadForDevice(Grant g)
    {
        lock(sync)
        {
            if (Inspect(g)!=Presence.Enabled) throw new UnauthorizedAccessException();
            var data=engine.Material(g);
            try
            {
                if (data.Length is <1 or >65536 || Inspect(g)!=Presence.Enabled)
                    throw new UnauthorizedAccessException();
                return data;
            }
            catch { CryptographicOperations.ZeroMemory(data); throw; }
        }
    }

    public void Dispose() { lock(sync) { stopped=true; writer.Dispose(); } }
}
