using System.Text.Json;

namespace Specula.Tests;

public sealed class C2SafetyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "c2-" + Guid.NewGuid().ToString("N"));
    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private static string Receipt(Guid id, string distro = "Lab") => JsonSerializer.Serialize(new
    {
        code = "clean",
        proof = new
        {
            run = id.ToString("N"), distro, boot = Guid.NewGuid(), device = "sp" + id.ToString("N")[..12],
            empty = true, reaped = true, ownerVerified = true, pid = 123, birth = 101, group = 22, origin = 33,
            cleanupMs = 10, elapsedMs = 120, status = 0, source = 45, target = 55,
            sourceIndex = 2, targetIndex = 2, relaySocket = 400,
            mount = 6, enginePid = 5, engineBirth = 115, targetPid = 6, targetBirth = 116,
            stages = new[] { "armed", "source", "bound", "engine", "created", "target", "moved", "arrived", "result", "done" }
        },
        result = new { handshake = true, http = 0, status = 200, seconds = "0.12", body = "192.0.2.1" }
    });

    [Fact]
    public void CrashOrConcurrentOwnerBlocksNewRunEvenAcrossProfiles()
    {
        var id = Guid.NewGuid();
        Assert.NotNull(AwgSafety.Begin(_root, id, "Lab"));
        Assert.Null(AwgSafety.Begin(_root, Guid.NewGuid(), "Other"));
        Assert.Contains("cleanup_unknown", File.ReadAllText(Path.Combine(_root, "unresolved.json")));
    }

    [Fact]
    public void MatchingReceiptReleasesOnlyItsReservationAndForbidsReuse()
    {
        var id = Guid.NewGuid();
        var run = AwgSafety.Begin(_root, id, "Lab")!;
        Assert.True(run.Complete(Receipt(id), 0, out var output));
        Assert.Contains("handshake=1", output);
        Assert.DoesNotContain("192.0.2.1", File.ReadAllText(Directory.GetFiles(_root).Single()));
        Assert.Null(AwgSafety.Begin(_root, id, "Lab"));
        Assert.Null(AwgSafety.Begin(_root, Guid.NewGuid(), "Lab"));
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("missing-target")]
    [InlineData("unverified")]
    [InlineData("other-id")]
    [InlineData("other-distro")]
    [InlineData("lost-observer")]
    [InlineData("still-live")]
    [InlineData("missing-move")]
    [InlineData("pid-reused")]
    [InlineData("late")]
    public void IncompleteProofNeverClearsLatch(string issue)
    {
        var id = Guid.NewGuid();
        var run = AwgSafety.Begin(_root, id, "Lab")!;
        var report = Receipt(id);
        report = issue switch
        {
            "partial" => "{",
            "missing-target" => report.Replace("\"targetBirth\":116,", ""),
            "unverified" => report.Replace("\"ownerVerified\":true", "\"ownerVerified\":false"),
            "other-id" => Receipt(Guid.NewGuid()),
            "other-distro" => Receipt(id, "Other"),
            "still-live" => report.Replace("\"empty\":true", "\"empty\":false"),
            "missing-move" => report.Replace("\"moved\",", ""),
            "pid-reused" => report.Replace("\"birth\":101", "\"birth\":0"),
            "late" => report.Replace("\"cleanupMs\":10", "\"cleanupMs\":5000"),
            _ => report
        };
        Assert.False(run.Complete(report, issue == "lost-observer" ? 1 : 0, out _));
        run.Dispose();
        Assert.Contains("cleanup_unknown", File.ReadAllText(Assert.Single(Directory.GetFiles(_root, "*.incident"))));
        Assert.Null(AwgSafety.Begin(_root, Guid.NewGuid(), "Lab"));
    }

    [Fact]
    public async Task ScriptIsEmbeddedAndSentBeforeConfiguration()
    {
        using var buffer = new MemoryStream();
        await AwgSafety.StartAsync(buffer, new { lab = "normal" }, CancellationToken.None);
        byte[] bytes = buffer.ToArray();
        int eol = Array.IndexOf(bytes, (byte)10);
        int size = int.Parse(System.Text.Encoding.ASCII.GetString(bytes, 0, eol));
        Assert.Equal("{\"lab\":\"normal\"}\n", System.Text.Encoding.UTF8.GetString(bytes[(eol+1+size)..]));
    }

    [Fact]
    public void PermitOnlyOneNarrowControlDestination()
    {
        string key=Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        string fixture=$"[Interface]\nPrivateKey = {key}\nJc = 4\n[Peer]\nPublicKey = {key}\nPresharedKey = {key}\nAllowedIPs = 192.0.2.1/32\n";
        string? Read(string text)=>AwgAgent.ParseConfig(System.Text.Encoding.ASCII.GetBytes(text),"192.0.2.1");
        Assert.Equal(fixture,Read(fixture));
        Assert.Null(Read(fixture.Replace("/32","/24")));
        Assert.Null(Read(fixture.Replace("192.0.2.1","192.0.2.10")));
        Assert.Null(Read(fixture+"Endpoint = local\n"));
        Assert.Null(Read(fixture+"PostUp = ignored\n"));
        Assert.Null(Read(fixture+"AllowedIPs = 192.0.2.1/32\n"));
        Assert.Null(Read(fixture.Replace(key,"none")));
    }

    [Theory]
    [InlineData(0,28,0,"","handshake_timeout")]
    [InlineData(0,127,0,"","agent_inconclusive")]
    [InlineData(1,127,0,"","agent_inconclusive")]
    [InlineData(1,0,200,"192.0.2.1","https_verified")]
    [InlineData(1,0,200,"192.0.2.2","unexpected_egress")]
    [InlineData(1,22,503,"","http_status")]
    [InlineData(1,0,302,"192.0.2.1","agent_inconclusive")]
    public void RequireRecordedHandshakeStatusAndControl(int hs,int rc,int status,string body,string expected)
    {
        var request=new AgentRequest(1,Guid.NewGuid(),Channel.Awg,"192.0.2.10",2,"192.0.2.20",443,"192.0.2.1");
        string result=$"SPECULA-AWG-1\nhandshake={hs}\nhttp={rc}\n0.25/{status}\n{body}";
        var answer=AwgAgent.InterpretOutput(request,"lab",result,20,20);
        Assert.Equal(expected,AgentProbe.Interpret(request,answer).Code);
    }
}
