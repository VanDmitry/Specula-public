using System.Diagnostics;
using System.Text.Json;
using Specula.Delivery;

namespace Specula.Receiver.Tests;

public sealed class SshEvidenceTests : IDisposable
{
    readonly string root=Directory.CreateTempSubdirectory("C6-U07-").FullName;
    public void Dispose() => Directory.Delete(root,true);
    static readonly DateTimeOffset Start=DateTimeOffset.UnixEpoch.AddDays(1);
    static readonly SshPhase[] Phases=[new("tcp",9),new("ident",15),new("kexinit",23),
        new("host_verified",33),new("newkeys_both",35),new("service_accept",44)];
    static SshLeg Leg(bool control=false)
    {
        int n=control?2:1;
        return new(control?"control":"vad",Guid.NewGuid(),3,"ssh_transport_v1",
            new(n,n,n,n,12345,4,1,"physical",1,true),Start,10,1,null,Phases,
            "ssh_transport_verified",null,null,44,44,null);
    }
    static SshLeg Failed(SshLeg leg,int count,string next,string reason) => leg with
    {
        Code="ssh_transport_failed",Reason=reason,Next=next,Phases=Phases[..count],TransportMs=null,
        Binding=leg.Binding! with { PeerConfirmed=count!=0 },ResolveMs=next=="resolve"?2:null
    };

    [Fact]
    public void EveryPhaseBoundaryAndNoLoginEvenNone()
    {
        var a=Leg();
        SshEvidence.Validate(a);
        foreach (var extra in new[]{"auth_none","username","agent_offer","userauth","channel","exec"})
            Assert.Throws<InvalidDataException>(()=>SshEvidence.Validate(a with
                { Phases=[..Phases,new(extra,45)] }));
        for (int i=0;i<Phases.Length;i++)
            Assert.Throws<InvalidDataException>(()=>SshEvidence.Validate(a with { Phases=Phases[..i] }));
        Assert.Throws<InvalidDataException>(()=>SshEvidence.Validate(a with
            { Phases=[..Phases[..3],..Phases[4..]] }));
        foreach (double bad in new[]{0,-1,21,double.NaN,double.PositiveInfinity})
            Assert.Throws<InvalidDataException>(()=>SshEvidence.Validate(a with
                { Phases=[..Phases[..5],new("service_accept",bad)],TransportMs=bad }));
        string[] failures=["dns_failed timeout","refused unreachable timeout reset","timeout eof malformed reset",
            "timeout eof incompatible reset","timeout eof signature_invalid pin_mismatch reset",
            "timeout eof protocol_error reset","timeout eof wrong_service integrity_error reset"];
        for (int i=0;i<failures.Length;i++)
            foreach (var reason in failures[i].Split(' '))
                SshEvidence.Validate(Failed(a,Math.Max(0,i-1),i==0?"resolve":Phases[i-1].Name,reason));
        Assert.Throws<InvalidDataException>(()=>SshEvidence.Validate(Failed(a,1,"host_verified","pin_mismatch")));
        foreach (var reason in new[]{"no_consent","paused","unsupported","no_target","no_trust","budget","revoked"})
        {
            SshEvidence.Validate(a with { Phases=[],Binding=null,Code="skipped",Reason=reason,
                ElapsedMs=null,TransportMs=null });
            Assert.Throws<InvalidDataException>(()=>SshEvidence.Validate(a with { Code="skipped",Reason=reason }));
        }
        foreach (var bad in new[]{a with { Role="unknown" },a with { Method="ssh_sample" },
            a with { Binding=a.Binding! with { Path="relay" } },a with { Binding=a.Binding! with { Port=22 } }})
            Assert.Throws<InvalidDataException>(()=>SshEvidence.Validate(bad));
    }

    [Fact]
    public void PerProtocolAddressAndControlIndependenceAreCheckedAgainAtEvaluation()
    {
        var a=Leg();
        var b=Leg(true);
        var pair=new SshPair("ssh_pair_v1",a,b);
        string Compare(SshLeg control) => SshComparison.Pair(pair with { Control=control },1,3,8);
        Assert.Equal("both_verified",Compare(b));
        Assert.Equal("target_unverified",SshComparison.Pair(pair,2,3,8));
        Assert.Equal("target_unverified",SshComparison.Pair(pair,null,3,8));
        Assert.Equal("target_unverified",SshComparison.Pair(pair,1,4,8));
        Assert.Equal("target_unverified",Compare(b with { Epoch=4 }));
        Assert.Throws<InvalidDataException>(()=>Compare(b with { Role="vad" }));
        Assert.Throws<InvalidDataException>(()=>Compare(b with { Attempt=a.Attempt }));
        Assert.Equal("unpaired",Compare(b with { OffsetMs=30 }));
        var y=b.Binding!;
        foreach (var binding in new[]{y with { Host=1 },y with { Trust=1 },y with { Endpoint=1 },y with { Target=1 }})
            Assert.Equal("control_invalid",Compare(b with { Binding=binding }));
        foreach (var binding in new[]{y with { Port=12346 },y with { Family=6 },y with { Path="system" },
            y with { Route=2 },y with { Conditions=3 }})
            Assert.Equal("different_conditions",Compare(b with { Binding=binding }));
        var failed=Failed(b,0,"tcp","timeout");
        Assert.Equal("control_only_failed",Compare(failed));
        Assert.Equal("both_failed",SshComparison.Pair(pair with
            { Vad=Failed(a,0,"tcp","timeout"),Control=failed },1,3,8));
        Assert.Equal("inconclusive",Compare(Failed(b,3,"host_verified","pin_mismatch")));
        Assert.Equal("partial",Compare(b with { Code="skipped",Reason="budget",Phases=[],
            ElapsedMs=null,TransportMs=null,Binding=null }));
    }

    [Fact]
    public void MissingCoverageCountersAndTimingAreNotZero()
    {
        var coverage=new SshCoverage(1,"vad",3,Guid.NewGuid(),1,Start,Start.AddSeconds(1),true,0,0,0,0,false);
        var node=JsonSerializer.SerializeToNode(coverage,Wire.Options)!.AsObject();
        foreach (var name in new[]{"ready","restarts","limited","missing","queued","ingressObserved"})
        {
            var incomplete=node.DeepClone().AsObject();
            Assert.True(incomplete.Remove(name));
            Assert.Throws<JsonException>(()=>incomplete.Deserialize<SshCoverage>(Wire.Options));
        }
        Assert.Throws<JsonException>(()=>Wire.Decode<SshPhase>("""{"name":"tcp"}"""u8.ToArray()));
    }

    [Fact]
    public void SshSourceStatusIsIndependentAndNeverFillsGapsWithZeroes()
    {
        var a=new SshSource(1,"vad",3,1);
        var b=new SshSource(2,"control",3,2);
        bool enabled=true;
        using var inbox=new SshInbox(root,new(a,new string('A',64)),new(b,new string('B',64)),s=>s==b || enabled);
        SshSourceHealth[] Read(int second)=>inbox.Status(Start.AddSeconds(second),TimeSpan.FromSeconds(10));
        Assert.All(Read(0),x=>Assert.True(x.State=="absent" && x.Missing==null && x.Queued==null));
        var c=new SshCoverage(1,"vad",3,Guid.NewGuid(),1,Start,Start.AddSeconds(1),true,0,0,0,0,false);
        var first=new SshReport(Guid.NewGuid(),null,c);
        Assert.NotNull(inbox.For(a).Accept(a,first));
        Assert.Equal("clock_unknown",Read(0)[0].State);
        Assert.Equal("ready",Read(1)[0].State);
        Assert.NotNull(inbox.For(b).Accept(b,new(Guid.NewGuid(),null,c with {
            Role=b.Role,Source=b.Id,Boot=Guid.NewGuid(),ThroughUtc=Start.AddSeconds(10),Limited=1 })));
        var aged=Read(11);
        Assert.Equal(("stale","partial",1),(aged[0].State,aged[1].State,aged[1].Limited));
        Assert.Null(inbox.For(a).Accept(a,first with { Coverage=c with { Missing=1 } }));
        Assert.Equal("conflict",Read(1)[0].State);
        enabled=false;
        Assert.Equal("disabled",Read(11)[0].State);
        enabled=true;
        Assert.NotNull(inbox.For(a).Accept(a,new(Guid.NewGuid(),null,c)));
        var path=Assert.Single(Directory.GetFiles(Path.Combine(root,"1-3"),"*.report"),p=>!File.Exists(p+".hold"));
        File.WriteAllText(path,"{}");
        var damaged=Read(11);
        Assert.Equal(("unreadable","partial"),(damaged[0].State,damaged[1].State));
    }

    [Fact]
    public void SshAssessmentRejectsOverlapsAndConflictingWindows()
    {
        var source=new SshSource(1,"vad",3,1);
        var leg=Leg() with { Tag=new string('A',64) };
        var c=new SshCoverage(1,"vad",3,Guid.NewGuid(),1,Start.AddSeconds(-1),Start.AddSeconds(1),
            true,0,0,0,0,false);
        foreach (var bad in new[]{ c with { Ready=false },c with { Restarts=1 },c with { Missing=1 },
            c with { Limited=1 },c with { Queued=1 },c with { Boot=Guid.NewGuid() },c with { Version=2 } })
        {
            using var store=new SshReports(Path.Combine(root,Guid.NewGuid().ToString("N")),source);
            var report=new SshReport(Guid.NewGuid(),null,c);
            Assert.NotNull(store.Accept(source,report));
            Assert.Equal("no_match",store.Assess(leg,50).Link.State);
            Assert.NotNull(store.Accept(source,new(Guid.NewGuid(),null,bad)));
            Assert.Equal("no_coverage",store.Assess(leg,50).Link.State);
            Assert.Null(store.Accept(source,report with { Coverage=c with { SinceUtc=Start.AddSeconds(-2) }}));
            Assert.Equal("conflict",store.Assess(leg,50).Link.State);
        }
    }

    [Fact]
    public void SshClockAndCapacityNeverProveAbsence()
    {
        var source=new SshSource(1,"vad",3,1);
        var leg=Leg() with { Tag=new string('A',64) };
        var c=new SshCoverage(1,"vad",3,Guid.NewGuid(),1,Start.AddSeconds(-1),Start.AddSeconds(1),
            true,0,0,0,0,false);
        using var store=new SshReports(root,source,2);
        Assert.NotNull(store.Accept(source,new(Guid.NewGuid(),null,c)));
        Assert.Equal("no_match",store.Assess(leg,50).Link.State);
        Assert.Equal("unknown",store.Assess(leg,0).Link.State);
        var e=new SshServerEvent(Guid.NewGuid(),1,"vad",3,1,Start,null,
            [new("accepted",1),new("ident",2),new("kexinit",3),new("newkeys_both",4)],
            "newkeys_both","eof",leg.Tag);
        Assert.Equal("unknown",SshComparison.Correlate(leg,source,[e],c,50).State);
        Assert.Equal("unknown",SshComparison.Correlate(leg,source,[e with { ClockErrorMs=50 }],c,50).State);
        Assert.NotNull(store.Accept(source,new(Guid.NewGuid(),null,c)));
        var full=store.Assess(leg,50);
        Assert.Equal(("full","no_coverage"),(full.Coverage,full.Link.State));
    }

    [Fact]
    public void CrossNetworkComparisonUsesClockBoundsNotReceiptTime()
    {
        var a=Leg();
        string Compare(SshLeg other,int? network=2) =>
            SshComparison.Networks(new(a,1),new(other,network),5);
        Assert.Equal("comparable",Compare(Leg()));
        Assert.Equal("same_network",Compare(Leg(),1));
        Assert.Equal("unknown_path",Compare(Leg(),null));
        Assert.Equal("different_series",Compare(Leg(true)));
        Assert.Equal("different_series",Compare(a with { Binding=a.Binding! with { Path="system" } }));
        Assert.Equal("uncertain",Compare(a with { ClockErrorMs=null }));
        Assert.Equal("unpaired",Compare(a with { ClockErrorMs=8 }));
        Assert.Equal("unpaired",Compare(a with { StartUtc=Start.AddSeconds(1) }));
    }

    sealed class LiveLabAttribute : FactAttribute
    {
        public LiveLabAttribute()
        {
            if (Environment.GetEnvironmentVariable("SPECULA_U07_LAB")!="1")
                Skip="Requires isolated Python dependencies and loopback";
        }
    }

    internal sealed record Example(string Case,SshPair Pair,SshServerEvent[] Events,SshCoverage[] Coverage);
    static readonly Lazy<Task<Example[]>> Lab=new(Load);
    internal static Task<Example[]> Cases()=>Lab.Value;

    static async Task<Example[]> Load()
    {
        var repo=Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"../../../../.."));
        var start=new ProcessStartInfo("python")
        {
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,
            WorkingDirectory=repo,ArgumentList={"-I","-S","-B","tools/c6/u07/lab.py"}
        };
        using var process=Process.Start(start)!;
        // Ten sequential loopback scenarios plus process startup. Per-attempt deadlines stay in lab.py.
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var output=process.StandardOutput.ReadToEndAsync(timeout.Token);
        try { await process.WaitForExitAsync(timeout.Token); }
        finally { if (!process.HasExited) process.Kill(true); }
        Assert.Equal(0,process.ExitCode);
        return JsonSerializer.Deserialize<Example[]>(await output,Wire.Options)!;
    }

    [LiveLab]
    public async Task EncryptedSshLegsAreConsumableAndRemainIndependentOfTheEventStream()
    {
        var cases=await Cases();
        Assert.Equal(10,cases.Length);
        foreach (var test in cases)
        {
            var p=test.Pair;
            foreach (var verified in new[]{p.Vad,p.Control}.Where(x=>x.Code=="ssh_transport_verified"))
            {
                Assert.Equal(6,verified.Phases.Length);
                Assert.True(verified.Phases[^1].Ms>0);
                Assert.NotNull(verified.TransportMs);
                Assert.Equal(verified.Phases[^1].Ms,verified.TransportMs);
                Assert.Null(verified.Next);
                Assert.Null(verified.Reason);
            }
            SshEvidence.Validate(p);
            Assert.Equal(test.Case switch
            {
                "lost_a" or "early" or "silent" or "limited"=>"vad_only_failed",
                "lost_b"=>"control_only_failed",
                "wrong_pin"=>"inconclusive",
                _=>"both_verified"
            },SshComparison.Pair(p,1,3,3000));
            foreach (var leg in new[]{p.Vad,p.Control})
            {
                var info=test.Coverage.Single(x=>x.Role==leg.Role);
                SshEvidence.Validate(info);
                var source=new SshSource(info.Source,leg.Role,leg.Epoch,leg.Binding!.Endpoint);
                var link=SshComparison.Correlate(leg,source,test.Events,info,50);
                string expected=leg.Tag==null?"unknown":info.Missing>0?"no_coverage":
                    leg.Reason=="eof"?"write_failed":"both_confirmed";
                Assert.Equal(expected,link.State);
                if (leg.Tag!=null && info.Missing==0)
                    VerifyReports(test.Case,leg,source,test.Events.Single(x=>x.Role==leg.Role),info);
            }
        }
    }

    void VerifyReports(string name,SshLeg leg,SshSource source,SshServerEvent e,SshCoverage c)
    {
        var folder=Path.Combine(root,name);
        var report=new SshReport(e.EventId,e,null);
        var path=Path.Combine(folder,"inbox");
        using var queue=new SshReports(Path.Combine(folder,"sender"),source);
        Assert.NotNull(queue.Accept(source,report));
        using (var primary=new SshReports(path,source))
        {
            Assert.Throws<UnauthorizedAccessException>(()=>primary.Accept(source with { Id=9 },report));
            Assert.NotNull(primary.Accept(source,report)); // ACK lost
        }
        using var standby=new SshReports(path,source);
        var resend=Assert.Single(queue.Pending());
        var ack=standby.Accept(source,resend)!;
        Assert.Single(standby.Pending());
        Assert.Throws<InvalidDataException>(()=>queue.Acknowledge(ack with { Digest="" }));
        queue.Acknowledge(ack);
        Assert.Empty(queue.Pending());
        var missing=SshComparison.Correlate(leg,source,[],c,50);
        Assert.Equal("no_coverage",missing.State);
        var covered=c with { SinceUtc=c.SinceUtc.AddSeconds(-1),ThroughUtc=c.ThroughUtc.AddSeconds(1),Queued=0 };
        Assert.Equal("no_match",SshComparison.Correlate(leg,source,[],covered,50).State);
        var late=SshComparison.Correlate(leg,source,[e,resend.Event!],covered,50,previous:missing);
        Assert.Equal(2,late.Revision);
        Assert.Equal(late,SshComparison.Correlate(leg,source,[e],covered,50,previous:late));
        Assert.Equal("unknown",SshComparison.Correlate(leg with { Tag=null },source,[e],c,50).State);
        Assert.Equal("ambiguous",SshComparison.Correlate(leg,source,[e],c,50,candidateClients:2).State);
        Assert.Equal("ambiguous",SshComparison.Correlate(leg,source,[e,e with { EventId=Guid.NewGuid() }],c,50).State);
        foreach (var other in new[]{e with { Source=9 },e with { Epoch=99 },e with { StartUtc=e.StartUtc.AddDays(-1) },
            e with { Role=e.Role=="vad"?"control":"vad" }})
            Assert.Equal("no_match",SshComparison.Correlate(leg,source,[other],covered,50).State);
        var changed=e with { ClockErrorMs=2 };
        Assert.Equal("conflict",SshComparison.Correlate(leg,source,[e,changed],c,50).State);
        Assert.Null(standby.Accept(source,report with { Event=changed }));
        Assert.True(standby.Conflict(report.Id));
        Assert.Empty(standby.Pending());
    }
}
