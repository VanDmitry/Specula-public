using System.Security.Cryptography;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class ClientVaultTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "specula-local-" + Guid.NewGuid().ToString("N"));
    readonly Guid registration = Guid.NewGuid();
    static readonly ProfileChecks Ready = new(true,false,false,true,true,true);

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }

    Grant Order(Method method = Method.Awg, long generation = 1) =>
        new(new(registration,1,method),generation,Guid.NewGuid(),DateTimeOffset.UtcNow.AddMinutes(2));

    [Fact]
    public void DuplicateGrantMustHaveSameBytesEvenAfterRestart()
    {
        if (!OperatingSystem.IsWindows()) return;
        var order = Order();
        var material = RandomNumberGenerator.GetBytes(64);
        using (var vault = new ProfileVault(root,registration))
        {
            vault.Prepare(order,material);
            vault.Prepare(order,material);
            Assert.Throws<InvalidDataException>(() => vault.Prepare(order,[1]));
            vault.Activate(order);
            Assert.False(vault.Usable(order));
            vault.Confirm(order);
        }
        using var reopened = new ProfileVault(root,registration);
        reopened.Prepare(order,material);
        Assert.Throws<InvalidDataException>(() => reopened.Prepare(order,[2]));
        Assert.Throws<InvalidDataException>(() => reopened.Prepare(order with { Operation=Guid.NewGuid() },material));
        Assert.Null(reopened.Candidate(order.Slot));
        var active = reopened.ForProbe(order,Ready,TimeProvider.System);
        try { Assert.True(CryptographicOperations.FixedTimeEquals(material,active)); }
        finally { CryptographicOperations.ZeroMemory(active); }
        foreach (var file in Directory.EnumerateFiles(root,"*.dpapi",SearchOption.AllDirectories))
            Assert.Equal(-1,File.ReadAllBytes(file).AsSpan().IndexOf(material.AsSpan()));
    }

    [Fact]
    public void OlderConfirmationCannotUndoPendingSwitchOrRevocation()
    {
        if (!OperatingSystem.IsWindows()) return;
        var old = Order();
        var next = Order(generation:2);
        var other = Order(Method.Xray);
        using (var vault = new ProfileVault(root,registration))
        {
            foreach (var grant in new[] { old, other })
            {
                vault.Prepare(grant,[1]);
                vault.Activate(grant);
                vault.Confirm(grant);
            }
            vault.Prepare(next,[2]);
            vault.Activate(next);
        }
        using var reopened = new ProfileVault(root,registration);
        Assert.Throws<InvalidDataException>(() => reopened.Activate(old));
        Assert.Throws<InvalidDataException>(() => reopened.Confirm(old));
        Assert.False(reopened.Usable(old));
        Assert.False(reopened.Usable(next));
        Assert.True(reopened.Usable(other));
        reopened.Confirm(next);
        reopened.Erase(old.Slot,1);
        Assert.True(reopened.Usable(next));
        reopened.Erase(next.Slot,2);
        Assert.Throws<InvalidDataException>(() => reopened.Prepare(next,[2]));
        Assert.False(reopened.Usable(next));
        Assert.True(reopened.Usable(other));
    }

    [Fact]
    public void CleanupDoesNotReportLockedFilesOrAffectAnotherRegistration()
    {
        if(!OperatingSystem.IsWindows()) return;
        var sibling=Guid.NewGuid();
        using var other=new ProfileVault(root,sibling);
        var neighbor=new Grant(new(sibling,1,Method.Awg),1,Guid.NewGuid(),DateTimeOffset.UtcNow.AddMinutes(2));
        other.Prepare(neighbor,[3]);
        other.Activate(neighbor);
        other.Confirm(neighbor);
        var grant=Order();
        var path=Path.Combine(root,registration.ToString("N"));
        string history=Path.Combine(root,"history-test");
        File.WriteAllBytes(history,[7,8,9]);
        using(var vault=new ProfileVault(root,registration))
        {
            vault.Prepare(grant,[1]);
            vault.Activate(grant);
            vault.Confirm(grant);
            vault.Prepare(Order(Method.Xray),[2]);
            Assert.False(vault.WithdrawAndVerify(sibling));
            Assert.True(vault.Usable(grant));
            var file=Assert.Single(Directory.EnumerateFiles(path,"*-Awg.dpapi"));
            using(var lease=File.Open(file,FileMode.Open,FileAccess.Read,FileShare.None))
                Assert.Throws<IOException>(()=>vault.WithdrawAndVerify(registration));
            Assert.Throws<UnauthorizedAccessException>(()=>vault.ForProbe(grant,Ready,TimeProvider.System));
        }
        using var recovered=new ProfileVault(root,registration);
        Assert.True(recovered.WithdrawAndVerify(registration));
        Assert.Empty(Directory.EnumerateFiles(path,"*.dpapi"));
        Assert.True(other.Usable(neighbor));
        Assert.Equal(new byte[]{7,8,9},File.ReadAllBytes(history));
    }

    [Fact]
    public void OnlyCurrentConsentAndUnexpiredIsolatedGenerationMayBeRead()
    {
        if (!OperatingSystem.IsWindows()) return;
        var grant = Order();
        using var vault = new ProfileVault(root,registration);
        vault.Prepare(grant,[1]);
        vault.Activate(grant);
        vault.Confirm(grant);
        foreach (var denied in new[] { Ready with { Paused=true }, Ready with { Stopped=true },
            Ready with { Isolated=false }, Ready with { Compatible=false }, Ready with { Accepted=false } })
            Assert.Throws<UnauthorizedAccessException>(() => vault.ForProbe(grant,denied,TimeProvider.System));
        Assert.Throws<UnauthorizedAccessException>(() => vault.ForProbe(grant,Ready,new Clock(grant.UntilUtc)));
        vault.Withdraw();
        Assert.Throws<UnauthorizedAccessException>(() => vault.ForProbe(grant,Ready,TimeProvider.System));
        Assert.Empty(Directory.EnumerateFiles(root,"*.dpapi",SearchOption.AllDirectories));
    }

    sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
