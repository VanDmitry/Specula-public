using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed class SshMigrationTests : IDisposable
{
    readonly string root=Directory.CreateTempSubdirectory("C6-U07-").FullName;
    public void Dispose()=>Directory.Delete(root,true);
    string Old=>Path.Combine(root,"old");
    string New=>Path.Combine(root,"new");
    string Control=>Path.Combine(root,"external");
    string Current=>Path.Combine(New,"1-3");
    static readonly SshSource Owner=new(1,"vad",3,1);
    static readonly DateTimeOffset Start=DateTimeOffset.UtcNow;
    static SshReport Sample()=>new(Guid.NewGuid(),null,new(1,"vad",3,Guid.NewGuid(),1,
        Start.AddSeconds(-1),Start.AddSeconds(1),true,0,0,0,0,false));
    long free=128L*1024*1024;
    SshHistoryGuard Policy=>new(Control,1024*1024){Available=_=>free};
    SshReports Open()=>new(New,Owner,guard:Policy);

    SshReports.Inventory Legacy(bool indexed=false)
    {
        var r=Sample();
        var pending=Sample();
        var hold=r with { Coverage=r.Coverage! with { Limited=1 } };
        if (indexed)
        {
            using var store=new SshReports(Old,Owner);
            store.Accept(Owner,r);
            Assert.Null(store.Accept(Owner,hold));
            store.Accept(Owner,pending);
        }
        else
        {
            var dir=Directory.CreateDirectory(Path.Combine(Old,"1-3")).FullName;
            File.WriteAllBytes(Path.Combine(dir,"writer.lock"),[]);
            Checkpoint.Save(Path.Combine(dir,$"{r.Id:N}.report"),r);
            Checkpoint.Save(Path.Combine(dir,$"{r.Id:N}.report.hold"),hold);
            Checkpoint.Save(Path.Combine(dir,$"{pending.Id:N}.report"),pending);
        }
        return SshReports.InventoryLegacy(Old,Owner);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LegacyBothFormatsAndSafeReturn(bool indexed)
    {
        var pin=Legacy(indexed);
        Assert.Equal((2,1),(pin.Records,pin.Conflicts));
        SshReports.MigrateLegacy(Old,New,pin,Policy);
        Assert.Equal(Old,SshReports.RollbackLegacy(Old,New,pin,Policy));
        using (var missing=new SshReports(New,Owner))
            Assert.Throws<InvalidDataException>(()=>missing.Pending());
        using (var store=Open())
        {
            Assert.Single(store.Pending());
            Assert.Equal(1,store.Health(Start.AddSeconds(1),TimeSpan.FromMinutes(1)).Conflicts);
            var receipt=store.Accept(Owner,Sample())!;
            store.Acknowledge(receipt);
        }
        Assert.Throws<InvalidDataException>(()=>SshReports.RollbackLegacy(Old,New,pin,Policy));
        Assert.Equal(pin,SshReports.InventoryLegacy(Old,Owner));
    }

    [Fact]
    public void MissingDisputeOrAlteredLegacyCannotBecomeTrusted()
    {
        var pin=Legacy();
        Assert.Throws<InvalidDataException>(()=>SshReports.MigrateLegacy(Old,New,pin,new(New)));
        var hold=Assert.Single(Directory.GetFiles(Path.Combine(Old,"1-3"),"*.hold"));
        File.Delete(hold);
        Assert.Throws<InvalidDataException>(()=>SshReports.MigrateLegacy(Old,New,pin,Policy));
        Assert.False(Directory.Exists(New));
        File.WriteAllText(Assert.Single(Directory.GetFiles(Path.Combine(Old,"1-3"),"*.report"),
            p=>p+".hold"==hold),"{}");
        Assert.Throws<InvalidDataException>(()=>SshReports.InventoryLegacy(Old,Owner));
    }

    [Fact]
    public void MissingLaterGenerationCannotReleaseQuotaOrAdmitOldState()
    {
        SshReports.Provision(New,Owner,Policy);
        var next=Owner with { Epoch=4 };
        SshReports.Provision(New,next,Policy);
        using var prior=Open();
        var later=Path.Combine(New,"1-4");
        var backup=Path.Combine(root,"held");
        Directory.Move(later,backup);
        Assert.Throws<InvalidDataException>(()=>prior.Accept(Owner,Sample()));
        Assert.Throws<InvalidDataException>(()=>SshReports.Provision(New,next,Policy));
        Directory.Move(backup,later);
        Assert.NotNull(prior.Accept(Owner,Sample()));
    }

    [Fact]
    public void LowSpaceDuringRecoveryDoesNotCloseSibling()
    {
        var b=new SshSource(2,"control",3,2);
        SshReports.Provision(New,Owner,Policy);
        SshReports.Provision(New,b,Policy);
        Assert.Throws<InvalidDataException>(()=>SshReports.Provision(New,Owner,Policy));
        var pending=Sample();
        using (var a=Open())
        {
            a.Interrupt=step=>{ if (step==1) throw new IOException(); };
            Assert.Throws<IOException>(()=>a.Accept(Owner,pending));
        }
        var original=Sample();
        var other=original with { Coverage=original.Coverage! with { Source=b.Id,Role=b.Role } };
        using (var store=new SshReports(New,b,guard:Policy)) store.Accept(b,other);
        free=0;
        using (var inbox=new SshInbox(New,new(Owner,new string('A',64)),new(b,new string('B',64)),_=>true,guard:Policy))
        {
            var status=inbox.Status(Start.AddSeconds(1),TimeSpan.FromSeconds(10));
            Assert.Equal("full",status[0].State);
            Assert.Null(status[0].ThroughUtc);
            Assert.Equal(other.Verify(b),inbox.For(b).Accept(b,other));
            free=128L*1024*1024;
            Assert.Equal("ready",inbox.Status(Start.AddSeconds(1),TimeSpan.FromSeconds(10))[1].State);
            Assert.Throws<SshCapacityException>(()=>inbox.For(Owner).Accept(Owner,pending));
        }
        using var repaired=Open();
        Assert.Equal(pending.Verify(Owner),repaired.Accept(Owner,pending));
        Assert.Single(repaired.Pending());
    }

    [Fact]
    public void LowSpacePreservesHistoryAndPendingReceipt()
    {
        var pin=Legacy();
        free=0;
        Assert.Throws<SshCapacityException>(()=>SshReports.MigrateLegacy(Old,New,pin,Policy));
        Assert.False(Directory.Exists(New));
        Assert.Equal(pin,SshReports.InventoryLegacy(Old,Owner));
        free=128L*1024*1024;
        SshReports.MigrateLegacy(Old,New,pin,Policy);
        var extra=Sample();
        using (var store=Open())
        {
            var prior=Assert.Single(store.Pending());
            free=0;
            Assert.Equal("full",store.Health(Start.AddSeconds(1),TimeSpan.FromSeconds(10)).State);
            Assert.Equal(prior.Verify(Owner),store.Accept(Owner,prior));
            Assert.Throws<SshCapacityException>(()=>store.Acknowledge(prior.Verify(Owner)));
            Assert.Throws<SshCapacityException>(()=>store.Accept(Owner,extra));
            Assert.Single(store.Pending());
            free=128L*1024*1024;
            store.Interrupt=step=>{ if (step==2) free=0; };
            Assert.Throws<SshCapacityException>(()=>store.Accept(Owner,extra));
            Assert.Throws<InvalidDataException>(()=>store.Pending());
        }
        free=128L*1024*1024;
        using var repaired=Open();
        Assert.Equal(extra.Verify(Owner),repaired.Accept(Owner,extra));
        Assert.Equal(2,repaired.Pending().Length);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void InterruptedGuardedWrite(int at)
    {
        SshReports.MigrateLegacy(Old,New,Legacy(),Policy);
        var r=Sample();
        using (var store=Open())
        {
            store.Interrupt=step=>{ if (step==at) throw new IOException(); };
            Assert.Throws<IOException>(()=>store.Accept(Owner,r));
        }
        using var next=Open();
        Assert.Equal(r.Verify(Owner),next.Accept(Owner,r));
        Assert.Equal(2,next.Pending().Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RestoredTreeCannotValidateEvenWithSamePayload(bool removeWitness)
    {
        var pin=Legacy();
        SshReports.MigrateLegacy(Old,New,pin,Policy);
        var saved=Directory.GetFiles(Current).ToDictionary(p=>p,File.ReadAllBytes);
        using (var store=Open())
        {
            var receipt=store.Accept(Owner,Sample())!;
            store.Acknowledge(receipt);
        }
        if (removeWitness) File.Delete(Assert.Single(Directory.GetFiles(Control,"*.witness")));
        else
        {
            foreach (var file in Directory.GetFiles(Current)) File.Delete(file);
            foreach (var (file,bytes) in saved) File.WriteAllBytes(file,bytes);
        }
        using var blocked=Open();
        Assert.Equal("unreadable",blocked.RecoveryError);
        Assert.Throws<InvalidDataException>(()=>blocked.Accept(Owner,Sample()));
        Assert.Throws<InvalidDataException>(()=>blocked.Health(Start,TimeSpan.FromSeconds(5)));
    }
}
