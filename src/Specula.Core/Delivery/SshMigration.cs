namespace Specula.Delivery;

// The caller supplies one independent directory per store (centre or sender).
// Initial enrollment is explicit. Never reseed a missing witness on open.
public sealed class SshHistoryGuard(string directory,long reserveBytes=128L*1024*1024)
{
    internal Func<string,long> Available { get; init; } =
        path=>new DriveInfo(Path.GetPathRoot(path)!).AvailableFreeSpace;

    internal static void Separate(string a,string b)
    {
        if (!Path.IsPathFullyQualified(a) || !Path.IsPathFullyQualified(b)) throw new InvalidDataException();
        static string Tree(string s)=>Path.TrimEndingDirectorySeparator(Path.GetFullPath(s))+Path.DirectorySeparatorChar;
        var left=Tree(a);
        var right=Tree(b);
        if (left.StartsWith(right,StringComparison.OrdinalIgnoreCase) ||
            right.StartsWith(left,StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
        foreach (var path in new[]{a,b})
            for (var dir=new DirectoryInfo(path);dir!=null;dir=dir.Parent)
                if (dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
    }

    internal string Witness(string store,SshSource source,bool create=false)
    {
        Separate(store,directory);
        if (create) Directory.CreateDirectory(directory);
        return Path.Combine(directory,FormattableString.Invariant($"{source.Id}-{source.Epoch}.witness"));
    }

    internal void RequireGenerations(string store,SshSource owner)
    {
        if (!Directory.Exists(directory)) return;
        string prefix=FormattableString.Invariant($"{owner.Id}-");
        foreach (var mark in Directory.EnumerateFiles(directory,prefix+"*.witness"))
        {
            var name=Path.GetFileNameWithoutExtension(mark);
            if (!long.TryParse(name.AsSpan(prefix.Length),out _) ||
                !File.Exists(Path.Combine(store,name,"history.guarded"))) throw new InvalidDataException();
        }
    }

    internal bool Low(string store,long extra=0)
    {
        if (reserveBytes<0 || extra<0) throw new InvalidDataException();
        long needed=checked(reserveBytes+1024*1024+extra);
        return Available(store)<needed || Available(directory)<needed;
    }
}

public sealed partial class SshReports
{
    readonly SshHistoryGuard? guard;
    readonly string? witness;
    string Guarded=>Path.Combine(root,"history.guarded");
    Head? verified;
    long sequence;

    void CheckWitness(Head? prior,Change? op=null)
    {
        if (witness==null)
        {
            if (File.Exists(Guarded) || prior is { Revision: not 0 }) throw new InvalidDataException();
            return;
        }
        if (prior==null || !File.Exists(Guarded) || Checkpoint.StrictHead<Head>(witness) is not { } mark ||
            (op==null ? mark!=prior : mark!=op.Before && mark!=op.After))
            throw new InvalidDataException();
    }

    void Space(long extra=0)
    {
        if (guard?.Low(parent,extra)==true) throw new SshCapacityException();
    }

    public sealed record Inventory(SshSource Owner,int Records,int Conflicts,string Digest);
    sealed record Legacy(Inventory Manifest,List<(SshReport Report,bool Hold)> Rows);

    static string Generation(string directory,SshSource owner)
    {
        if (!Path.IsPathFullyQualified(directory) || owner.Id<=0 || owner.Epoch<=0 || owner.Endpoint<=0 ||
            owner.Role is not ("vad" or "control")) throw new InvalidDataException();
        return Path.Combine(directory,FormattableString.Invariant($"{owner.Id}-{owner.Epoch}"));
    }

    static FileStream Freeze(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) ||
            File.GetAttributes(Path.Combine(path,"writer.lock")).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException();
        return File.Open(Path.Combine(path,"writer.lock"),FileMode.Open,FileAccess.Read,FileShare.None);
    }

    static Legacy Inspect(string path,SshSource owner)
    {
        List<(SshReport,bool)> rows=[];
        var originals=new HashSet<Guid>();
        var holds=new HashSet<Guid>();
        var digests=new SortedDictionary<string,string>(StringComparer.Ordinal);
        foreach (string file in Directory.EnumerateFileSystemEntries(path))
        {
            string name=Path.GetFileName(file);
            if ((File.GetAttributes(file)&(FileAttributes.ReparsePoint|FileAttributes.Directory))!=0)
                throw new InvalidDataException();
            if (name is "writer.lock" or "history.head" or "history.head.1" or "history.head.2" or "history.head.3") continue;
            bool hold=name.EndsWith(".report.hold",StringComparison.Ordinal);
            if (rows.Count>=131072 || !hold && !name.EndsWith(".report",StringComparison.Ordinal) ||
                new FileInfo(file).Length>32768 || Checkpoint.Head<SshReport>(file) is not { } report ||
                name!=$"{report.Id:N}.report"+(hold?".hold":"")) throw new InvalidDataException();
            var ack=report.Verify(owner);
            (hold?holds:originals).Add(report.Id);
            digests.Add(report.Id.ToString("N")+(hold?"H":"R"),ack.Digest);
            rows.Add((report,hold));
        }
        if (!holds.IsSubsetOf(originals)) throw new InvalidDataException();
        var digest=HashEntries(digests);
        var head=Checkpoint.StrictHead<Head>(Path.Combine(path,"history.head"));
        if (head!=null && head!=new Head(owner,originals.Count,digest)) throw new InvalidDataException();
        return new(new(owner,originals.Count,holds.Count,digest),rows);
    }

    // Obtain and retain this inventory independently BEFORE transport.
    public static Inventory InventoryLegacy(string directory,SshSource owner)
    {
        var path=Generation(directory,owner);
        using var frozen=Freeze(path);
        return Inspect(path,owner).Manifest;
    }

    // Explicit creation only. Opening a lost directory is never provisioning.
    public static void Provision(string destination,SshSource owner,SshHistoryGuard guard)
    {
        var target=Generation(destination,owner);
        var mark=guard.Witness(destination,owner);
        guard.RequireGenerations(destination,owner);
        if (Directory.Exists(target) || File.Exists(mark) || Checkpoint.StrictHead<Head>(mark)!=null)
            throw new InvalidDataException();
        if (guard.Low(destination)) throw new SshCapacityException();
        using var stage=new SshReports(destination,owner);
        using var gate=stage.Gate();
        stage.Ensure();
        if (stage.count!=0 || File.Exists(mark)) throw new InvalidDataException();
        guard.Witness(destination,owner,true);
        Checkpoint.Replace(stage.Guarded,[1]);
        Checkpoint.SaveStrict(mark,stage.Snapshot());
    }

    public static void MigrateLegacy(string legacy,string destination,Inventory approved,
        SshHistoryGuard guard,int capacity=512,int totalLimit=8192)
    {
        SshHistoryGuard.Separate(legacy,destination);
        var owner=approved.Owner;
        var path=Generation(legacy,owner);
        var target=Generation(destination,owner);
        var mark=guard.Witness(destination,owner);
        SshHistoryGuard.Separate(legacy,Path.GetDirectoryName(mark)!);
        using var frozen=Freeze(path);
        var data=Inspect(path,owner);
        if (data.Manifest!=approved || Directory.Exists(target) || File.Exists(mark) ||
            Checkpoint.StrictHead<Head>(mark)!=null) throw new InvalidDataException();
        if (guard.Low(destination,32768L*data.Rows.Count)) throw new SshCapacityException();
        using var stage=new SshReports(destination,owner,capacity,totalLimit);
        using var gate=stage.Gate();
        if (stage.count!=0 || stage.failure!=null || approved.Records>capacity ||
            stage.Total(guard)+approved.Records>totalLimit) throw new SshCapacityException();
        guard.Witness(destination,owner,true);
        // No consumer can open the incomplete stage, even without the guard.
        Checkpoint.Replace(stage.Guarded,[1]);
        foreach (var (value,hold) in data.Rows)
        {
            stage.GuardedWrite(guard,value,hold);
        }
        var actual=stage.Snapshot();
        if (actual.Digest!=approved.Digest || actual.Used!=approved.Records ||
            stage.disputed.Count!=approved.Conflicts || Inspect(path,owner).Manifest!=approved)
            throw new InvalidDataException();
        if (guard.Low(destination)) throw new SshCapacityException();
        Checkpoint.Save(stage.HeadPath,actual);
        if (Checkpoint.StrictHead<Head>(stage.HeadPath)!=actual) throw new InvalidDataException();
        Checkpoint.SaveStrict(mark,actual);
    }

    void GuardedWrite(SshHistoryGuard policy,SshReport value,bool hold)
    {
        if (policy.Low(parent)) throw new SshCapacityException();
        var path=PathFor(value.Id)+(hold?".hold":"");
        Checkpoint.Save(path,value);
        Index(Read(path),hold,false);
    }

    // Offline selection only. No overwrite or deletion of either tree.
    public static string RollbackLegacy(string legacy,string destination,Inventory approved,SshHistoryGuard guard)
    {
        SshHistoryGuard.Separate(legacy,destination);
        var path=Generation(legacy,approved.Owner);
        using var frozen=Freeze(path);
        using var stage=new SshReports(destination,approved.Owner,guard:guard);
        stage.Ensure();
        var head=stage.Snapshot();
        if (stage.sequence!=0 || head.Digest!=approved.Digest || head.Used!=approved.Records ||
            stage.disputed.Count!=approved.Conflicts || Inspect(path,approved.Owner).Manifest!=approved)
            throw new InvalidDataException();
        return legacy;
    }
}
